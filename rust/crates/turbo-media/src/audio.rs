//! Shared-mode WASAPI audio renderer synced with Media Foundation float PCM decoding.
//!
//! Design properties:
//! - Silent or image/GIF media never spawns an active WASAPI session.
//! - While muted or paused, `IAudioClient` is stopped and released and the worker parks on a
//!   `Condvar` (0% CPU, zero polling, zero active Windows audio session).
//! - Unmuting or resuming seeks the audio reader to the current video PTS and opens the current
//!   default render endpoint (`eRender`, `eConsole`).
//! - While active, `IAudioClock::GetPosition` exports the master playback clock (`clock_100ns`),
//!   default endpoint changes (`AUDCLNT_E_DEVICE_INVALIDATED` or changed endpoint ID) reopen
//!   WASAPI at the last playback PTS, and `IAudioSessionManager2` automatically mutes
//!   `ISimpleAudioVolume` whenever another process plays active unmuted audio.

use std::{
    path::{Path, PathBuf},
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicBool, AtomicI64, AtomicU32, Ordering},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

use windows::{
    Win32::{
        Foundation::{E_FAIL, E_POINTER},
        Media::{
            Audio::{
                AUDCLNT_E_DEVICE_INVALIDATED, AUDCLNT_E_SERVICE_NOT_RUNNING,
                AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,
                AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, AudioSessionStateActive, IAudioClient,
                IAudioClock, IAudioRenderClient, IAudioSessionControl2, IAudioSessionManager2,
                IMMDevice, IMMDeviceEnumerator, ISimpleAudioVolume, MMDeviceEnumerator,
                WAVEFORMATEX, eConsole, eRender,
            },
            MediaFoundation::{
                IMFSourceReader, MF_MT_AUDIO_BITS_PER_SAMPLE, MF_MT_AUDIO_BLOCK_ALIGNMENT,
                MF_MT_AUDIO_NUM_CHANNELS, MF_MT_AUDIO_SAMPLES_PER_SECOND, MF_MT_MAJOR_TYPE,
                MF_MT_SUBTYPE, MF_SOURCE_READER_ALL_STREAMS, MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED, MF_SOURCE_READERF_ENDOFSTREAM,
                MF_SOURCE_READERF_ERROR, MF_VERSION, MFAudioFormat_Float, MFCreateMediaType,
                MFCreateSourceReaderFromURL, MFCreateWaveFormatExFromMFMediaType,
                MFMediaType_Audio, MFSTARTUP_FULL, MFShutdown, MFStartup,
            },
        },
        System::Com::{
            CLSCTX_ALL, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoTaskMemFree,
            CoUninitialize, StructuredStorage::PROPVARIANT,
        },
    },
    core::{Error, GUID, HSTRING, Interface, Result},
};

const AUDIO_STREAM: u32 = MF_SOURCE_READER_FIRST_AUDIO_STREAM.0 as u32;
const WASAPI_BUFFER_100NS: i64 = 1_000_000; // 100 ms
const ACTIVE_POLL_INTERVAL: Duration = Duration::from_millis(15);
const ENDPOINT_AND_SESSION_CHECK_INTERVAL: Duration = Duration::from_millis(250);
const NO_ENDPOINT_RETRY_INTERVAL: Duration = Duration::from_millis(500);

fn is_still_or_image_ext(path: &Path) -> bool {
    let ext = path
        .extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_ascii_lowercase();
    matches!(
        ext.as_str(),
        "jpg" | "jpeg" | "png" | "bmp" | "gif" | "tiff" | "tif" | "webp"
    )
}

struct ControlState {
    user_muted: bool,
    paused: bool,
    volume: f32,
    auto_mute_concurrent: bool,
    seek_pts: Option<i64>,
    stop: bool,
    generation: u64,
}

struct AudioShared {
    state: Mutex<ControlState>,
    wake: Condvar,
    has_audio: AtomicBool,
    no_audio_confirmed: AtomicBool,
    active: AtomicBool,
    clock_100ns: AtomicI64,
    concurrent_muted: AtomicBool,
    endpoint_switches: AtomicU32,
}

pub struct AudioEngine {
    path: PathBuf,
    is_audio_candidate: bool,
    shared: Arc<AudioShared>,
    worker: Option<JoinHandle<()>>,
}

impl AudioEngine {
    pub fn open(
        path: &Path,
        muted: bool,
        volume: f32,
        paused: bool,
        auto_mute_concurrent: bool,
        initial_pts_100ns: i64,
    ) -> Self {
        let clamped_volume = if volume.is_finite() {
            volume.clamp(0.0, 1.0)
        } else {
            1.0
        };
        let is_audio_candidate = path.is_file() && !is_still_or_image_ext(path);
        let shared = Arc::new(AudioShared {
            state: Mutex::new(ControlState {
                user_muted: muted,
                paused,
                volume: clamped_volume,
                auto_mute_concurrent,
                seek_pts: Some(initial_pts_100ns.max(0)),
                stop: false,
                generation: 1,
            }),
            wake: Condvar::new(),
            has_audio: AtomicBool::new(false),
            no_audio_confirmed: AtomicBool::new(!is_audio_candidate),
            active: AtomicBool::new(false),
            clock_100ns: AtomicI64::new(-1),
            concurrent_muted: AtomicBool::new(false),
            endpoint_switches: AtomicU32::new(0),
        });
        let mut engine = Self {
            path: path.to_path_buf(),
            is_audio_candidate,
            shared,
            worker: None,
        };
        if is_audio_candidate && !muted && !paused {
            engine.ensure_worker();
        }
        engine
    }

    fn ensure_worker(&mut self) {
        if !self.is_audio_candidate
            || self.worker.is_some()
            || self.shared.no_audio_confirmed.load(Ordering::Acquire)
        {
            return;
        }
        let path = self.path.clone();
        let shared = Arc::clone(&self.shared);
        if let Ok(handle) = thread::Builder::new()
            .name("turbo-audio".to_owned())
            .spawn(move || audio_worker(&path, &shared))
        {
            self.worker = Some(handle);
        }
    }

    pub fn set_muted(&mut self, muted: bool, current_pts_100ns: i64) {
        let should_spawn = {
            let mut st = self.shared.state.lock().unwrap();
            if st.user_muted == muted {
                return;
            }
            st.user_muted = muted;
            if !muted && !st.paused {
                st.seek_pts = Some(current_pts_100ns.max(0));
            }
            st.generation = st.generation.wrapping_add(1);
            !muted && !st.paused
        };
        if should_spawn {
            self.ensure_worker();
        }
        self.shared.wake.notify_all();
    }

    pub fn set_paused(&mut self, paused: bool, current_pts_100ns: i64) {
        let should_spawn = {
            let mut st = self.shared.state.lock().unwrap();
            if st.paused == paused {
                return;
            }
            st.paused = paused;
            if !paused && !st.user_muted {
                st.seek_pts = Some(current_pts_100ns.max(0));
            }
            st.generation = st.generation.wrapping_add(1);
            !paused && !st.user_muted
        };
        if should_spawn {
            self.ensure_worker();
        }
        self.shared.wake.notify_all();
    }

    pub fn set_volume(&self, volume: f32) {
        let clamped = if volume.is_finite() {
            volume.clamp(0.0, 1.0)
        } else {
            1.0
        };
        let mut st = self.shared.state.lock().unwrap();
        if (st.volume - clamped).abs() < f32::EPSILON {
            return;
        }
        st.volume = clamped;
        st.generation = st.generation.wrapping_add(1);
        drop(st);
        self.shared.wake.notify_all();
    }

    pub fn set_auto_mute_concurrent(&self, enabled: bool) {
        let mut st = self.shared.state.lock().unwrap();
        if st.auto_mute_concurrent == enabled {
            return;
        }
        st.auto_mute_concurrent = enabled;
        st.generation = st.generation.wrapping_add(1);
        drop(st);
        self.shared.wake.notify_all();
    }

    pub fn rewind(&self) {
        let mut st = self.shared.state.lock().unwrap();
        if !st.user_muted && !st.paused {
            st.seek_pts = Some(0);
            st.generation = st.generation.wrapping_add(1);
            drop(st);
            self.shared.wake.notify_all();
        }
    }

    pub fn clock_100ns(&self) -> Option<i64> {
        let pts = self.shared.clock_100ns.load(Ordering::Acquire);
        (pts >= 0).then_some(pts)
    }

    pub fn has_audio(&self) -> bool {
        self.shared.has_audio.load(Ordering::Acquire)
    }

    pub fn is_active(&self) -> bool {
        self.shared.active.load(Ordering::Acquire)
    }

    pub fn concurrent_muted(&self) -> bool {
        self.shared.concurrent_muted.load(Ordering::Acquire)
    }

    pub fn endpoint_switches(&self) -> u32 {
        self.shared.endpoint_switches.load(Ordering::Acquire)
    }
}

impl Drop for AudioEngine {
    fn drop(&mut self) {
        {
            let mut st = self.shared.state.lock().unwrap();
            st.stop = true;
            st.generation = st.generation.wrapping_add(1);
        }
        self.shared.wake.notify_all();
        if let Some(handle) = self.worker.take() {
            let _ = handle.join();
        }
    }
}

struct ComMfGuard;
impl ComMfGuard {
    fn start() -> Result<Self> {
        unsafe {
            CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
            if let Err(e) = MFStartup(MF_VERSION, MFSTARTUP_FULL) {
                CoUninitialize();
                return Err(e);
            }
        }
        Ok(Self)
    }
}
impl Drop for ComMfGuard {
    fn drop(&mut self) {
        unsafe {
            let _ = MFShutdown();
            CoUninitialize();
        }
    }
}

struct CoTaskMemBox<T>(*mut T);
impl<T> CoTaskMemBox<T> {
    fn as_ptr(&self) -> *const T {
        self.0
    }
}
impl<T> Drop for CoTaskMemBox<T> {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                CoTaskMemFree(Some(self.0.cast()));
            }
        }
    }
}

struct AudioReader {
    source: IMFSourceReader,
    wfx: CoTaskMemBox<WAVEFORMATEX>,
    block_align: usize,
}

impl AudioReader {
    fn open(path: &Path, preferred: Option<(u32, u32)>) -> Result<Option<Self>> {
        unsafe {
            let source = MFCreateSourceReaderFromURL(&HSTRING::from(path.as_os_str()), None)?;
            source.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS.0 as u32, false)?;
            if source.SetStreamSelection(AUDIO_STREAM, true).is_err() {
                return Ok(None);
            }
            if source.GetNativeMediaType(AUDIO_STREAM, 0).is_err() {
                return Ok(None);
            }
            let mut reader = Self {
                source,
                wfx: CoTaskMemBox(std::ptr::null_mut()),
                block_align: 8,
            };
            reader.configure_format(preferred)?;
            Ok(Some(reader))
        }
    }

    fn configure_format(&mut self, preferred: Option<(u32, u32)>) -> Result<()> {
        unsafe {
            let req = MFCreateMediaType()?;
            req.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Audio)?;
            req.SetGUID(&MF_MT_SUBTYPE, &MFAudioFormat_Float)?;
            req.SetUINT32(&MF_MT_AUDIO_BITS_PER_SAMPLE, 32)?;
            if let Some((channels, sample_rate)) = preferred {
                req.SetUINT32(&MF_MT_AUDIO_NUM_CHANNELS, channels)?;
                req.SetUINT32(&MF_MT_AUDIO_SAMPLES_PER_SECOND, sample_rate)?;
            }
            self.source.SetCurrentMediaType(AUDIO_STREAM, None, &req)?;
            let current = self.source.GetCurrentMediaType(AUDIO_STREAM)?;
            let channels = current.GetUINT32(&MF_MT_AUDIO_NUM_CHANNELS).unwrap_or(2);
            let block_align = current
                .GetUINT32(&MF_MT_AUDIO_BLOCK_ALIGNMENT)
                .unwrap_or(channels.saturating_mul(4))
                .max(1) as usize;
            let mut wfx_ptr: *mut WAVEFORMATEX = std::ptr::null_mut();
            let mut wfx_size = 0u32;
            MFCreateWaveFormatExFromMFMediaType(&current, &mut wfx_ptr, Some(&mut wfx_size), 0)?;
            if wfx_ptr.is_null() {
                return Err(Error::from(E_POINTER));
            }
            self.wfx = CoTaskMemBox(wfx_ptr);
            self.block_align = block_align;
            Ok(())
        }
    }

    fn seek(&self, pts_100ns: i64) -> Result<()> {
        unsafe {
            let _ = self.source.Flush(AUDIO_STREAM);
            self.source
                .SetCurrentPosition(&GUID::zeroed(), &PROPVARIANT::from(pts_100ns.max(0)))
        }
    }

    fn read_pcm(&mut self, out: &mut Vec<u8>) -> Result<Option<i64>> {
        unsafe {
            loop {
                let (mut flags, mut pts, mut sample) = (0u32, 0i64, None);
                self.source.ReadSample(
                    AUDIO_STREAM,
                    0,
                    None,
                    Some(&mut flags),
                    Some(&mut pts),
                    Some(&mut sample),
                )?;
                if flags & MF_SOURCE_READERF_ERROR.0 as u32 != 0 {
                    return Err(Error::new(
                        E_FAIL,
                        format!("Audio reader error: {flags:#x}"),
                    ));
                }
                if flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED.0 as u32 != 0 {
                    let current = self.source.GetCurrentMediaType(AUDIO_STREAM)?;
                    let channels = current.GetUINT32(&MF_MT_AUDIO_NUM_CHANNELS).unwrap_or(2);
                    self.block_align = current
                        .GetUINT32(&MF_MT_AUDIO_BLOCK_ALIGNMENT)
                        .unwrap_or(channels.saturating_mul(4))
                        .max(1) as usize;
                }
                let Some(sample) = sample else {
                    if flags & MF_SOURCE_READERF_ENDOFSTREAM.0 as u32 != 0 {
                        return Ok(None);
                    }
                    continue;
                };
                let buffer = sample.ConvertToContiguousBuffer()?;
                let mut ptr = std::ptr::null_mut();
                let mut len = 0u32;
                buffer.Lock(&mut ptr, None, Some(&mut len))?;
                if !ptr.is_null() && len > 0 {
                    out.extend_from_slice(std::slice::from_raw_parts(ptr, len as usize));
                }
                buffer.Unlock()?;
                return Ok(Some(pts));
            }
        }
    }
}

impl Drop for AudioReader {
    fn drop(&mut self) {
        unsafe {
            let _ = self.source.Flush(AUDIO_STREAM);
        }
    }
}

struct WasapiSink {
    endpoint_id: String,
    client: IAudioClient,
    render: IAudioRenderClient,
    clock: IAudioClock,
    clock_freq: u64,
    volume_ctl: ISimpleAudioVolume,
    session_mgr: Option<IAudioSessionManager2>,
    buffer_frames: u32,
    base_pts_100ns: i64,
    base_clock_pos: u64,
    started: bool,
    last_applied_muted: Option<bool>,
    last_applied_volume: Option<f32>,
}

impl WasapiSink {
    fn open(enumerator: &IMMDeviceEnumerator, reader: &mut AudioReader) -> Result<Self> {
        unsafe {
            let device = enumerator.GetDefaultAudioEndpoint(eRender, eConsole)?;
            let endpoint_id = read_device_id(&device)?;
            let flags =
                AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            let client: IAudioClient = device.Activate(CLSCTX_ALL, None)?;
            let init_res = client.Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                flags,
                WASAPI_BUFFER_100NS,
                0,
                reader.wfx.as_ptr(),
                None,
            );
            let client = if init_res.is_ok() {
                client
            } else {
                // Retry after matching the endpoint's mix channel count and sample rate.
                let mix_ptr = client.GetMixFormat()?;
                let mix = CoTaskMemBox(mix_ptr);
                let (channels, sample_rate) = (
                    (*mix.as_ptr()).nChannels as u32,
                    (*mix.as_ptr()).nSamplesPerSec,
                );
                drop(mix);
                drop(client);
                reader.configure_format(Some((channels, sample_rate)))?;
                let retry: IAudioClient = device.Activate(CLSCTX_ALL, None)?;
                retry.Initialize(
                    AUDCLNT_SHAREMODE_SHARED,
                    flags,
                    WASAPI_BUFFER_100NS,
                    0,
                    reader.wfx.as_ptr(),
                    None,
                )?;
                retry
            };
            let buffer_frames = client.GetBufferSize()?;
            let render: IAudioRenderClient = client.GetService()?;
            let clock: IAudioClock = client.GetService()?;
            let clock_freq = clock.GetFrequency()?;
            let volume_ctl: ISimpleAudioVolume = client.GetService()?;
            let session_mgr: Option<IAudioSessionManager2> = device.Activate(CLSCTX_ALL, None).ok();
            Ok(Self {
                endpoint_id,
                client,
                render,
                clock,
                clock_freq,
                volume_ctl,
                session_mgr,
                buffer_frames,
                base_pts_100ns: 0,
                base_clock_pos: 0,
                started: false,
                last_applied_muted: None,
                last_applied_volume: None,
            })
        }
    }

    fn apply_gain(&mut self, effective_muted: bool, effective_volume: f32) {
        unsafe {
            if self.last_applied_muted != Some(effective_muted) {
                let _ = self.volume_ctl.SetMute(effective_muted, std::ptr::null());
                self.last_applied_muted = Some(effective_muted);
            }
            if self
                .last_applied_volume
                .is_none_or(|v| (v - effective_volume).abs() > 1e-4)
            {
                let _ = self
                    .volume_ctl
                    .SetMasterVolume(effective_volume.clamp(0.0, 1.0), std::ptr::null());
                self.last_applied_volume = Some(effective_volume);
            }
        }
    }

    fn reset(&mut self, base_pts_100ns: i64) -> Result<()> {
        unsafe {
            if self.started {
                let _ = self.client.Stop();
                self.started = false;
            }
            self.client.Reset()?;
            self.base_pts_100ns = base_pts_100ns;
            self.base_clock_pos = 0;
            Ok(())
        }
    }

    fn start_if_needed(&mut self, base_pts_100ns: i64) -> Result<()> {
        if !self.started {
            unsafe {
                let mut pos = 0u64;
                let _ = self.clock.GetPosition(&mut pos, None);
                self.base_clock_pos = pos;
                self.base_pts_100ns = base_pts_100ns;
                self.client.Start()?;
            }
            self.started = true;
        }
        Ok(())
    }

    fn current_pts_100ns(&self) -> Option<i64> {
        if !self.started || self.clock_freq == 0 {
            return None;
        }
        unsafe {
            let mut pos = 0u64;
            self.clock.GetPosition(&mut pos, None).ok()?;
            let elapsed_ticks = pos.saturating_sub(self.base_clock_pos);
            let elapsed_100ns =
                ((elapsed_ticks as u128) * 10_000_000 / (self.clock_freq as u128)) as i64;
            Some(self.base_pts_100ns.saturating_add(elapsed_100ns))
        }
    }
}

impl Drop for WasapiSink {
    fn drop(&mut self) {
        if self.started {
            unsafe {
                let _ = self.client.Stop();
            }
        }
    }
}

fn read_device_id(device: &IMMDevice) -> Result<String> {
    unsafe {
        let raw = device.GetId()?;
        let converted = raw.to_string().map_err(|_| Error::from(E_FAIL));
        CoTaskMemFree(Some(raw.0.cast()));
        converted
    }
}

fn current_default_endpoint_id(enumerator: &IMMDeviceEnumerator) -> Option<String> {
    unsafe {
        let dev = enumerator.GetDefaultAudioEndpoint(eRender, eConsole).ok()?;
        read_device_id(&dev).ok()
    }
}

fn is_device_lost(err: &Error) -> bool {
    let code = err.code();
    code == AUDCLNT_E_DEVICE_INVALIDATED || code == AUDCLNT_E_SERVICE_NOT_RUNNING
}

fn has_other_active_audio_session(mgr: &IAudioSessionManager2, own_pid: u32) -> bool {
    unsafe {
        let Ok(enumerator) = mgr.GetSessionEnumerator() else {
            return false;
        };
        let Ok(count) = enumerator.GetCount() else {
            return false;
        };
        for i in 0..count {
            let Ok(ctrl) = enumerator.GetSession(i) else {
                continue;
            };
            if ctrl.GetState().ok() != Some(AudioSessionStateActive) {
                continue;
            }
            let Ok(ctrl2) = ctrl.cast::<IAudioSessionControl2>() else {
                continue;
            };
            let Ok(pid) = ctrl2.GetProcessId() else {
                continue;
            };
            if pid == 0 || pid == own_pid {
                continue;
            }
            if let Ok(vol) = ctrl.cast::<ISimpleAudioVolume>() {
                let muted = vol.GetMute().map(|b| b.as_bool()).unwrap_or(false);
                let level = vol.GetMasterVolume().unwrap_or(1.0);
                if muted || level <= 0.001 {
                    continue;
                }
            }
            return true;
        }
        false
    }
}

/// Diagnostic helper used by unit tests to confirm default WASAPI endpoint discovery works
/// cleanly without leaking COM state.
pub fn probe_default_endpoint_id() -> Result<Option<String>> {
    let _guard = ComMfGuard::start()?;
    let enumerator: IMMDeviceEnumerator =
        unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)? };
    Ok(current_default_endpoint_id(&enumerator))
}

fn audio_worker(path: &Path, shared: &AudioShared) {
    let Ok(_guard) = ComMfGuard::start() else {
        shared.no_audio_confirmed.store(true, Ordering::Release);
        return;
    };
    let mut reader = match AudioReader::open(path, None) {
        Ok(Some(r)) => {
            shared.has_audio.store(true, Ordering::Release);
            r
        }
        _ => {
            shared.has_audio.store(false, Ordering::Release);
            shared.no_audio_confirmed.store(true, Ordering::Release);
            shared.clock_100ns.store(-1, Ordering::Release);
            return;
        }
    };
    let Ok(enumerator): Result<IMMDeviceEnumerator> =
        (unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) })
    else {
        shared.clock_100ns.store(-1, Ordering::Release);
        return;
    };

    let own_pid = std::process::id();
    let mut sink: Option<WasapiSink> = None;
    let mut pcm_buf: Vec<u8> = Vec::with_capacity(65_536);
    let mut pcm_offset = 0usize;
    let mut last_sample_pts = 0i64;
    let mut audio_eof = false;
    let mut next_env_check = Instant::now();
    let mut other_app_playing = false;

    loop {
        let (stop, user_muted, paused, volume, auto_mute_concurrent, seek_pts, gen_seen) = {
            let mut st = shared.state.lock().unwrap();
            while !st.stop && (st.user_muted || st.paused) {
                if sink.is_some() {
                    drop(st);
                    sink = None;
                    pcm_buf.clear();
                    pcm_offset = 0;
                    audio_eof = false;
                    other_app_playing = false;
                    shared.active.store(false, Ordering::Release);
                    shared.concurrent_muted.store(false, Ordering::Release);
                    shared.clock_100ns.store(-1, Ordering::Release);
                    st = shared.state.lock().unwrap();
                    if st.stop || (!st.user_muted && !st.paused) {
                        break;
                    }
                }
                st = shared.wake.wait(st).unwrap();
            }
            let seek = st.seek_pts.take();
            (
                st.stop,
                st.user_muted,
                st.paused,
                st.volume,
                st.auto_mute_concurrent,
                seek,
                st.generation,
            )
        };
        if stop {
            break;
        }
        if user_muted || paused {
            continue;
        }

        if let Some(target_pts) = seek_pts {
            pcm_buf.clear();
            pcm_offset = 0;
            audio_eof = false;
            last_sample_pts = target_pts;
            let _ = reader.seek(target_pts);
            if let Some(s) = sink.as_mut() {
                if let Err(e) = s.reset(target_pts) {
                    if is_device_lost(&e) {
                        sink = None;
                    }
                }
            }
            shared.clock_100ns.store(-1, Ordering::Release);
        }

        if sink.is_none() {
            match WasapiSink::open(&enumerator, &mut reader) {
                Ok(mut created) => {
                    let _ = reader.seek(last_sample_pts);
                    pcm_buf.clear();
                    pcm_offset = 0;
                    audio_eof = false;
                    other_app_playing = created
                        .session_mgr
                        .as_ref()
                        .is_some_and(|m| has_other_active_audio_session(m, own_pid));
                    shared
                        .concurrent_muted
                        .store(auto_mute_concurrent && other_app_playing, Ordering::Release);
                    let eff_muted = auto_mute_concurrent && other_app_playing;
                    created.apply_gain(eff_muted, if eff_muted { 0.0 } else { volume });
                    sink = Some(created);
                    shared.active.store(true, Ordering::Release);
                    next_env_check = Instant::now() + ENDPOINT_AND_SESSION_CHECK_INTERVAL;
                }
                Err(_) => {
                    shared.active.store(false, Ordering::Release);
                    shared.clock_100ns.store(-1, Ordering::Release);
                    let st = shared.state.lock().unwrap();
                    if st.generation == gen_seen && !st.stop {
                        let _ = shared.wake.wait_timeout(st, NO_ENDPOINT_RETRY_INTERVAL);
                    }
                    continue;
                }
            }
        }

        // Check default endpoint changes and concurrent audio sessions periodically while active.
        if Instant::now() >= next_env_check {
            next_env_check = Instant::now() + ENDPOINT_AND_SESSION_CHECK_INTERVAL;
            let mut switched = false;
            if let Some(active_sink) = sink.as_ref() {
                if let Some(latest_id) = current_default_endpoint_id(&enumerator) {
                    if latest_id != active_sink.endpoint_id {
                        if let Some(pts) = active_sink.current_pts_100ns() {
                            last_sample_pts = pts;
                        }
                        switched = true;
                    }
                }
            }
            if switched {
                sink = None;
                shared.endpoint_switches.fetch_add(1, Ordering::AcqRel);
                shared.clock_100ns.store(-1, Ordering::Release);
                continue;
            }
            if let Some(active_sink) = sink.as_ref() {
                other_app_playing = active_sink
                    .session_mgr
                    .as_ref()
                    .is_some_and(|m| has_other_active_audio_session(m, own_pid));
            }
        }

        let eff_muted = auto_mute_concurrent && other_app_playing;
        shared.concurrent_muted.store(eff_muted, Ordering::Release);

        let mut lost_device = false;
        if let Some(active_sink) = sink.as_mut() {
            active_sink.apply_gain(eff_muted, if eff_muted { 0.0 } else { volume });
            match feed_sink(
                active_sink,
                &mut reader,
                &mut pcm_buf,
                &mut pcm_offset,
                &mut last_sample_pts,
                &mut audio_eof,
            ) {
                Ok(()) => {
                    if audio_eof {
                        shared.clock_100ns.store(-1, Ordering::Release);
                    } else if let Some(pts) = active_sink.current_pts_100ns() {
                        last_sample_pts = pts;
                        shared.clock_100ns.store(pts, Ordering::Release);
                    }
                }
                Err(e) if is_device_lost(&e) => {
                    if let Some(pts) = active_sink.current_pts_100ns() {
                        last_sample_pts = pts;
                    }
                    lost_device = true;
                }
                Err(_) => {
                    shared.clock_100ns.store(-1, Ordering::Release);
                }
            }
        }
        if lost_device {
            sink = None;
            shared.endpoint_switches.fetch_add(1, Ordering::AcqRel);
            shared.clock_100ns.store(-1, Ordering::Release);
            continue;
        }

        let st = shared.state.lock().unwrap();
        if st.generation == gen_seen && !st.stop {
            let _ = shared.wake.wait_timeout(st, ACTIVE_POLL_INTERVAL);
        }
    }

    drop(sink);
    shared.active.store(false, Ordering::Release);
    shared.concurrent_muted.store(false, Ordering::Release);
    shared.clock_100ns.store(-1, Ordering::Release);
}

fn feed_sink(
    sink: &mut WasapiSink,
    reader: &mut AudioReader,
    pcm_buf: &mut Vec<u8>,
    pcm_offset: &mut usize,
    last_sample_pts: &mut i64,
    audio_eof: &mut bool,
) -> Result<()> {
    let block_align = reader.block_align.max(1);
    let padding = unsafe { sink.client.GetCurrentPadding()? };
    let mut available = sink.buffer_frames.saturating_sub(padding) as usize;
    let mut start_pts = *last_sample_pts;

    while available > 0 {
        let remaining_bytes = pcm_buf.len().saturating_sub(*pcm_offset);
        let remaining_frames = remaining_bytes / block_align;
        if remaining_frames == 0 {
            if *audio_eof {
                break;
            }
            pcm_buf.clear();
            *pcm_offset = 0;
            match reader.read_pcm(pcm_buf)? {
                Some(pts) => {
                    if !sink.started {
                        start_pts = pts;
                    }
                    *last_sample_pts = pts;
                    continue;
                }
                None => {
                    *audio_eof = true;
                    break;
                }
            }
        }

        let to_write = available.min(remaining_frames);
        let byte_count = to_write * block_align;
        unsafe {
            let dst = sink.render.GetBuffer(to_write as u32)?;
            std::ptr::copy_nonoverlapping(pcm_buf.as_ptr().add(*pcm_offset), dst, byte_count);
            sink.render.ReleaseBuffer(to_write as u32, 0)?;
        }
        *pcm_offset += byte_count;
        if *pcm_offset >= pcm_buf.len() {
            pcm_buf.clear();
            *pcm_offset = 0;
        }
        available -= to_write;
        sink.start_if_needed(start_pts)?;
    }

    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn probe_default_wasapi_endpoint_succeeds() {
        let endpoint = probe_default_endpoint_id().expect("WASAPI enumerator should initialize");
        // Headless CI VMs may have no audio endpoint, whereas desktops return a non-empty ID.
        if let Some(id) = endpoint {
            assert!(!id.is_empty());
        }
    }

    #[test]
    fn audio_engine_handles_non_audio_paths_without_blocking() {
        let mut engine = AudioEngine::open(
            Path::new("nonexistent-still.png"),
            false,
            0.75,
            false,
            true,
            0,
        );
        assert!(!engine.has_audio());
        assert!(!engine.is_active());
        assert_eq!(engine.clock_100ns(), None);
        engine.set_muted(true, 0);
        engine.set_paused(true, 0);
        engine.set_volume(0.5);
        engine.set_auto_mute_concurrent(false);
        engine.rewind();
    }
}
