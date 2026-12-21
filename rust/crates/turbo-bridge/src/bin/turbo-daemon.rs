#![windows_subsystem = "windows"]
#[path = "daemon/outputs.rs"]
mod outputs;
#[path = "daemon/pipe.rs"]
mod pipe;
use serde_json::json;
use std::{
    env, fs, process,
    sync::mpsc::Receiver,
    time::{Duration, Instant},
};
use turbo_bridge::*;
use turbo_media::{
    Runtime,
    audio::AudioEngine,
    preload::{Command, Ready as Frame, Slot, Worker},
};
use turbo_protocol::{
    Action, Failure,
    audio::{audio_sync_wait_ns, parse_audio_auto_mute_command, parse_volume_command},
    dispatch,
    display::{
        Arrangement, MonitorDescriptor, Orientation, fit_rects, parse_arrangement_command,
        span_source_crop, virtual_desktop_bounds,
    },
    policy::{
        PlaybackPolicy, Rect, VisibilityInput, WindowCandidate, evaluate_visibility,
        is_desktop_shell_class, parse_power_policy_command,
    },
};
use turbo_render::{Bounds, Gpu, Processor};
use turbo_win::{
    MonitorHost, MultiHost,
    watchdog::{
        RawRect, RawWindow, WinEventWatcher, capture_desktop_snapshot, is_session_locked,
        monotonic_us, sample_power_status,
    },
};
use windows_sys::Win32::System::{ProcessStatus::EmptyWorkingSet, Threading::GetCurrentProcess};

const GRACE_PERIOD: Duration = Duration::from_secs(3);

#[derive(Clone)]
struct Session {
    index: i32,
    entry: Entry,
    pipe: String,
    layout: i32,
    arrangement: Arrangement,
    mute: bool,
    volume: f32,
    auto_mute_concurrent: bool,
    policy: PlaybackPolicy,
    ui: i32,
    software: bool,
    position: i64,
    monitor_count: usize,
    has_presented_once: bool,
    recoveries: u32,
    last_decision: &'static str,
    last_pause_latency_us: Option<u64>,
}
impl Session {
    fn publish(&self, ready: bool) -> Result<()> {
        save(
            &state_path(),
            &json!({
                "ProcessId": process::id(),
                "ActiveWallpaperIndex": self.index,
                "ActiveWallpaperTitle": self.entry.title,
                "IsPlaying": !self.policy.is_paused() && ready,
                "IsReady": ready,
                "IpcPipeName": self.pipe,
                "UpdatedAtUtc": now(),
                "WallpaperId": self.entry.id,
                "Layout": self.layout,
                "Arrangement": self.arrangement.as_str(),
                "Monitors": self.monitor_count,
                "Mute": self.mute,
                "Volume": (self.volume * 100.0).round() as u32,
                "AutoMuteConcurrent": self.auto_mute_concurrent,
                "PauseMode": self.policy.mode.as_wire(),
                "UiPid": self.ui,
                "SupervisorPid": env::var("WT_BRIDGE_PID").ok().and_then(|s| s.parse::<u32>().ok()),
                "PowerPolicyOwned": self.policy.power_policy_owned,
                "BatterySaverEnabled": self.policy.power.battery_saver_enabled,
                "HostPaused": self.policy.reasons.host,
                "PauseReasons": self.policy.reasons.active_names(),
            }),
        )
    }
}
fn to_rect(r: RawRect) -> Rect {
    Rect {
        left: r.left,
        top: r.top,
        right: r.right,
        bottom: r.bottom,
    }
}
fn to_bounds(r: Rect) -> Bounds {
    Bounds {
        left: r.left,
        top: r.top,
        right: r.right,
        bottom: r.bottom,
    }
}
fn to_descriptor(m: &MonitorHost) -> MonitorDescriptor {
    MonitorDescriptor {
        device_name: m.target.device_name.clone(),
        rect: to_rect(m.target.rect),
        work_rect: to_rect(m.target.work_rect),
        is_primary: m.target.is_primary,
        refresh_hz: m.target.refresh_hz,
        orientation: Orientation::from_dm_orientation(m.target.orientation),
        dpi: m.target.dpi,
    }
}
fn to_candidate(w: &RawWindow) -> WindowCandidate {
    WindowCandidate {
        pid: w.pid,
        is_visible: w.is_visible,
        is_iconic: w.is_iconic,
        is_cloaked: w.is_cloaked,
        is_transparent_overlay: w.is_transparent_overlay,
        is_zoomed: w.is_zoomed,
        is_desktop_shell: is_desktop_shell_class(&w.class_name),
        on_target_monitor: w.on_target_monitor,
        rect: w.rect.map(to_rect),
    }
}
fn monitor_crop(
    input: (u32, u32),
    output: &MonitorHost,
    descriptors: &[MonitorDescriptor],
    arrangement: Arrangement,
    fit_mode: i32,
) -> (Bounds, Bounds) {
    let out_size = (output.target.width, output.target.height);
    let (src, dst) = if arrangement == Arrangement::Span && descriptors.len() > 1 {
        virtual_desktop_bounds(descriptors)
            .and_then(|vb| span_source_crop(input, to_rect(output.target.rect), vb, fit_mode))
            .unwrap_or_else(|| fit_rects(input, out_size, fit_mode))
    } else {
        fit_rects(input, out_size, fit_mode)
    };
    (to_bounds(src), to_bounds(dst))
}
fn evaluate_and_update_visibility(
    s: &mut Session,
    host: &MultiHost,
    monitor_obscured: &mut [bool],
    in_grace_period: bool,
    first_frame_ready: bool,
) {
    let mut last_decision = "visible";
    for (idx, output) in host.outputs.iter().enumerate() {
        let snap = capture_desktop_snapshot(output.target.monitor);
        let fg = snap.foreground.as_ref().map(to_candidate);
        let z_order: Vec<WindowCandidate> = snap.z_order.iter().map(to_candidate).collect();
        let input = VisibilityInput {
            mode: s.policy.mode,
            in_grace_period,
            first_frame_ready,
            quns_fullscreen: snap.quns_fullscreen,
            own_pid: process::id(),
            excluded_pid: s.ui.max(0) as u32,
            monitor_rect: to_rect(snap.monitor_rect),
            work_rect: to_rect(snap.work_rect),
            foreground: fg,
            z_order: &z_order,
        };
        let decision = evaluate_visibility(&input);
        let obscured = decision.is_obscured();
        if let Some(slot) = monitor_obscured.get_mut(idx) {
            *slot = obscured;
        }
        if let turbo_protocol::policy::VisibilityDecision::Obscured(reason) = decision {
            last_decision = reason;
        }
    }
    s.last_decision = last_decision;
    let all_obscured = !monitor_obscured.is_empty() && monitor_obscured.iter().all(|&b| b);
    s.policy.set_visibility_obscured(all_obscured);
}
fn trim_working_set() {
    unsafe {
        EmptyWorkingSet(GetCurrentProcess());
    }
}
fn main() {
    // The remux child must never own a desktop window, engine mutex or active state.
    let mut args = env::args_os().skip(1);
    if args.next().as_deref() == Some(std::ffi::OsStr::new("--internal-remux")) {
        let (Some(input), Some(output), None) = (args.next(), args.next(), args.next()) else {
            process::exit(2)
        };
        if turbo_media::remux(input.as_ref(), output.as_ref()).is_err() {
            process::exit(42)
        }
        return;
    }
    if flag("--stop") {
        if Handle::signal(&name(STOP)).is_err() {
            process::exit(1);
        }
        return;
    }
    if let Err(e) = run() {
        let _ = fs::write(root().join("daemon-error.log"), format!("{} {e}", now()));
        process::exit(
            if e.is::<turbo_media::UnsupportedMedia>()
                || e.to_string().starts_with("unsupported_media:")
            {
                42
            } else {
                1
            },
        );
    }
}
fn run() -> Result<()> {
    turbo_win::enable_daemon_power_events();
    let _engine = Handle::unique(ENGINE, true)?;
    fs::create_dir_all(root())?;
    #[cfg(feature = "sandbox")]
    if env::var_os("WT_TEST_TIMEOUT").is_some() {
        std::thread::sleep(Duration::from_secs(30));
    }
    let (index, entry) = item(
        value("--wallpaper")
            .and_then(|s| s.parse().ok())
            .or_else(positional_index)
            .unwrap_or(1),
        value("--wallpaper-id").as_deref(),
    )?;
    let mode = value("--pause-mode").unwrap_or_default();
    let mode_wire = if flag("--pause-on-focus") {
        1
    } else {
        match mode.to_ascii_lowercase().as_str() {
            "focused" => 1,
            "none" => 2,
            _ => mode.parse().unwrap_or(0),
        }
    };
    let mut policy = PlaybackPolicy::default();
    policy.set_pause_mode(mode_wire);
    policy.set_host_paused(env::var("WT_BRIDGE_PAUSED").as_deref() == Ok("1"));
    let initial_power = sample_power_status();
    policy.update_power(initial_power.on_battery, initial_power.os_battery_saver);
    policy.set_locked(is_session_locked());
    if let Some(arg) = value("--battery-saver").or_else(|| env::var("WT_BRIDGE_BATTERY_SAVER").ok())
    {
        let enabled = arg.eq_ignore_ascii_case("true") || arg == "1";
        policy.set_battery_saver_enabled(enabled);
    }
    let arrangement = value("--arrangement")
        .or_else(|| env::var("WT_BRIDGE_ARRANGEMENT").ok())
        .and_then(|v| Arrangement::parse(&v))
        .unwrap_or(Arrangement::Duplicate);
    let volume = value("--volume")
        .or_else(|| env::var("WT_BRIDGE_VOLUME").ok())
        .and_then(|v| v.parse::<f32>().ok())
        .filter(|v| v.is_finite() && (0.0..=100.0).contains(v))
        .map(|v| v / 100.0)
        .unwrap_or(1.0);
    let auto_mute_concurrent = value("--audio-auto-mute")
        .or_else(|| env::var("WT_BRIDGE_AUDIO_AUTO_MUTE").ok())
        .is_none_or(|v| !v.eq_ignore_ascii_case("false") && v != "0");

    let mut s = Session {
        index,
        layout: env::var("WT_BRIDGE_LAYOUT")
            .ok()
            .and_then(|s| s.parse().ok())
            .unwrap_or(entry.layout),
        arrangement,
        entry,
        pipe: pipe()?,
        mute: value("--mute-audio").is_none_or(|v| !v.eq_ignore_ascii_case("false")),
        volume,
        auto_mute_concurrent,
        policy,
        ui: value("--ui-pid").and_then(|s| s.parse().ok()).unwrap_or(0),
        software: flag("--software-decode"),
        position: 0,
        monitor_count: 1,
        has_presented_once: false,
        recoveries: 0,
        last_decision: "visible",
        last_pause_latency_us: None,
    };
    s.publish(false)?;
    let runtime = Runtime::start()?;
    let requests = pipe::serve(&s.pipe)?;
    const RETRY_DELAYS_MS: [u64; 5] = [0, 100, 250, 500, 1000];
    let mut consecutive_failures = 0usize;
    loop {
        if consecutive_failures > 0 {
            let delay = RETRY_DELAYS_MS[consecutive_failures.min(RETRY_DELAYS_MS.len() - 1)];
            std::thread::sleep(Duration::from_millis(delay));
        }
        let mut reached_ready = false;
        let result = play(&runtime, &mut s, &requests, &mut reached_ready);
        if reached_ready {
            consecutive_failures = 0;
        }
        if !turbo_win::rebuild_requested()
            && result
                .as_ref()
                .err()
                .is_none_or(|e| !turbo_render::device_error(e.as_ref()))
        {
            return result;
        }
        consecutive_failures += 1;
        if consecutive_failures >= RETRY_DELAYS_MS.len() {
            return Err("desktop recovery exhausted".into());
        }
        s.publish(false)?;
    }
}
fn transition(
    host: &MultiHost,
    gpu: &Gpu,
    old: &[Processor],
    new: &[Processor],
    frames: (&Frame, &Frame),
    tracks: &outputs::Tracks,
    animate: bool,
) -> Result<()> {
    let (a, b) = frames;
    let pixels = host
        .outputs
        .iter()
        .map(|o| u64::from(o.target.width) * u64::from(o.target.height))
        .sum();
    if animate && gpu.can_fade_pixels(pixels) {
        let layers = old
            .iter()
            .zip(new)
            .zip(tracks)
            .filter_map(|(pair, track)| track.is_none().then_some(pair))
            .map(|(prev, next)| {
                next.prepare_fade(gpu, (prev, &a.texture, a.slice), (&b.texture, b.slice))
            })
            .collect::<std::result::Result<Vec<_>, _>>();
        // Shader or allocation failure falls back to a cut, never to a dead daemon.
        if let Ok(layers) = layers {
            let start = Instant::now();
            let duration = Duration::from_millis(300);
            while start.elapsed() < duration {
                let elapsed = start.elapsed();
                let alpha = elapsed.as_secs_f32() / duration.as_secs_f32();
                for layer in &layers {
                    layer.draw(gpu, alpha)?;
                }
                if !host.wait_for_command(
                    start + (elapsed + Duration::from_micros(16667)).min(duration),
                ) {
                    turbo_win::request_rebuild();
                    return Err("desktop interrupted during fade".into());
                }
                if turbo_win::has_pending_system_events() {
                    break;
                }
            }
        }
    }
    for (next, track) in new.iter().zip(tracks) {
        if track.is_none() {
            next.present(&b.texture, b.slice)?;
        }
    }
    Ok(())
}

fn receive(slot: &Slot) -> Result<Option<Frame>> {
    Ok(slot.frames.recv_timeout(Duration::from_secs(8))??)
}

struct Pending {
    slot: Slot,
    entry: Entry,
    request: pipe::Request,
    expires: Instant,
}

fn play(
    _rt: &Runtime,
    s: &mut Session,
    requests: &Receiver<pipe::Request>,
    reached_ready: &mut bool,
) -> Result<()> {
    let host = MultiHost::new()?;
    #[cfg(feature = "sandbox")]
    if env::var("WT_PHASE5_PREVIEW").as_deref() == Ok("1") {
        std::fs::write(
            root().join("preview-hwnd"),
            host.control_handle().to_string(),
        )?;
    }
    let _win_events = WinEventWatcher::install();
    let descriptors: Vec<MonitorDescriptor> = host.outputs.iter().map(to_descriptor).collect();
    s.monitor_count = host.outputs.len();
    let preference = value("--gpu")
        .or_else(|| env::var("WT_BRIDGE_GPU").ok())
        .unwrap_or_else(|| "auto".into())
        .to_ascii_lowercase();
    let gpu = Gpu::open_for_multi(&host, &preference)?;
    let workers = [
        Worker::start(gpu.device.clone(), s.software),
        Worker::start(gpu.device.clone(), s.software),
    ];
    let mut active = 0;
    let mut movie = workers[active].open(s.index as usize, s.entry.path.clone(), s.position)?;
    let mut visible = receive(&movie)?.ok_or("unsupported_media: empty source")?;
    let mut renderers: Vec<Processor> = host
        .outputs
        .iter()
        .map(|output| {
            let (src, dst) =
                monitor_crop(visible.size, output, &descriptors, s.arrangement, s.layout);
            Processor::new_for_output(&gpu, output, visible.size, visible.rate, src, dst)
        })
        .collect::<std::result::Result<Vec<_>, _>>()?;
    let mut monitor_obscured = vec![false; renderers.len()];

    let mut tracks = outputs::prepare(&gpu, &host, &descriptors, &renderers, s, s.arrangement)?;
    outputs::present(&renderers, &tracks, &visible)?;
    movie.request(Command::Presented)?;
    host.reveal_all()?;
    let mut audio = AudioEngine::open(
        &s.entry.path,
        s.mute,
        s.volume,
        s.policy.is_paused(),
        s.auto_mute_concurrent,
        visible.pts,
    );
    if s.policy.is_paused() {
        trim_working_set();
    }
    if s.has_presented_once {
        s.recoveries = s.recoveries.saturating_add(1);
    } else {
        s.has_presented_once = true;
    }
    *reached_ready = true;
    s.publish(true)?;
    if let Ok(event) = env::var("WT_BRIDGE_READY") {
        Handle::signal(&event)?;
    }
    let mut heartbeat = Instant::now() + Duration::from_secs(60);
    let mut deadline = Instant::now();
    let mut grace_until = Instant::now() + GRACE_PERIOD;
    let mut grace_checked = false;
    let mut queued: Option<Frame> = None;
    let mut sleep_at_end = false;
    let mut pending: Option<Pending> = None;
    loop {
        // The pipe holds one reply open. Keep pumping A and system events while B decodes.
        let mut prepared = None;
        let request = if let Some(job) = pending.as_ref() {
            match job.slot.frames.try_recv() {
                Err(std::sync::mpsc::TryRecvError::Empty) if Instant::now() < job.expires => None,
                result => {
                    let job = pending.take().unwrap();
                    match result {
                        Ok(Ok(Some(first))) if Instant::now() < job.expires => {
                            prepared = Some((job.slot, job.entry, first));
                            Some(job.request)
                        }
                        _ => {
                            let _ = job
                                .request
                                .reply
                                .send(Some("error: failed to preload wallpaper\r\n".into()));
                            None
                        }
                    }
                }
            }
        } else {
            requests.try_recv().ok()
        };
        if let Some(request) = request {
            let line = request.line.trim();
            let mut loading = None;
            let response = if line.eq_ignore_ascii_case("capabilities") {
                Some("v1 telemetry power-policy arrangement audio\r\n".to_owned())
            } else if line.eq_ignore_ascii_case("telemetry") {
                let presented = renderers
                    .iter()
                    .map(|r| r.count())
                    .collect::<std::result::Result<Vec<_>, _>>()?
                    .into_iter()
                    .max()
                    .unwrap_or(0);
                let (vram_local_bytes, vram_shared_bytes) = gpu.video_memory_usage();
                Some(format!(
                    "{}\r\n",
                    json!({
                        "engine": "rust",
                        "pid": process::id(),
                        "adapter_luid":gpu.luid,
                        "unified_memory":gpu.unified_memory,
                        "attached": host.is_parent_valid() && env::var_os("WT_PHASE5_PREVIEW").is_none(),
                        "presented": presented,
                        "position": s.position,
                        "paused": s.policy.is_paused(),
                        "pause_reasons": s.policy.reasons.active_names(),
                        "pause_mode": s.policy.mode.as_wire(),
                        "arrangement": s.arrangement.as_str(),
                        "monitors": host.outputs.len(),
                        "assignments": descriptors.iter().zip(&tracks).map(|(out,track)|json!({"device":out.device_name,"id":track.as_ref().map_or(&s.entry.id,|t|&t.id)})).collect::<Vec<_>>(),
                        "monitors_obscured": monitor_obscured.iter().filter(|&&b| b).count(),
                        "recoveries": s.recoveries,
                        "vram_local_bytes": vram_local_bytes,
                        "vram_shared_bytes": vram_shared_bytes,
                        "mute": s.mute,
                        "volume": (s.volume * 100.0).round() as u32,
                        "audio_auto_mute": s.auto_mute_concurrent,
                        "audio_has_stream": audio.has_audio(),
                        "audio_active": audio.is_active(),
                        "audio_concurrent_muted": audio.concurrent_muted(),
                        "audio_endpoint_switches": audio.endpoint_switches(),
                        "power_policy_owned": s.policy.power_policy_owned,
                        "battery_saver_enabled": s.policy.power.battery_saver_enabled,
                        "on_battery": s.policy.power.on_battery,
                        "os_battery_saver": s.policy.power.os_battery_saver,
                        "last_decision": s.last_decision,
                        "last_pause_latency_us": s.last_pause_latency_us,
                    })
                ))
            } else if let Some(parsed) = parse_power_policy_command(line) {
                match parsed {
                    Ok(enabled) => {
                        let was_paused = s.policy.is_paused();
                        let pwr = sample_power_status();
                        s.policy.set_battery_saver_enabled(enabled);
                        s.policy.update_power(pwr.on_battery, pwr.os_battery_saver);
                        if !was_paused && s.policy.is_paused() {
                            audio.set_paused(true, s.position);
                            trim_working_set();
                        } else if was_paused && !s.policy.is_paused() {
                            audio.set_paused(false, s.position);
                            deadline = Instant::now();
                        }
                        let _ = s.publish(true);
                        Some("ack: power-policy\r\n".to_owned())
                    }
                    Err(bad) => Some(format!("error: invalid power policy argument: {bad}\r\n")),
                }
            } else if let Some(parsed) = parse_volume_command(line) {
                match parsed {
                    Ok(vol) => {
                        s.volume = vol;
                        audio.set_volume(vol);
                        let _ = s.publish(true);
                        Some("success\r\n".to_owned())
                    }
                    Err(bad) => Some(format!("error: invalid volume: {bad}\r\n")),
                }
            } else if let Some(parsed) = parse_audio_auto_mute_command(line) {
                match parsed {
                    Ok(enabled) => {
                        s.auto_mute_concurrent = enabled;
                        audio.set_auto_mute_concurrent(enabled);
                        let _ = s.publish(true);
                        Some("success\r\n".to_owned())
                    }
                    Err(bad) => Some(format!("error: invalid audio-auto-mute: {bad}\r\n")),
                }
            } else if let Some(parsed) = parse_arrangement_command(line) {
                match parsed {
                    Ok(arr) => {
                        let result = (|| -> Result<()> {
                            let mut rebuilt = Vec::with_capacity(renderers.len());
                            for (renderer, output) in renderers.iter().zip(&host.outputs) {
                                let (src, dst) =
                                    monitor_crop(visible.size, output, &descriptors, arr, s.layout);
                                rebuilt.push(renderer.replacement_bounds(
                                    &gpu,
                                    (output.target.width, output.target.height),
                                    visible.size,
                                    visible.rate,
                                    src,
                                    dst,
                                )?);
                            }
                            let next =
                                outputs::prepare(&gpu, &host, &descriptors, &rebuilt, s, arr)?;
                            if let Err(e) = outputs::present(&rebuilt, &next, &visible) {
                                let _ = outputs::present(&renderers, &tracks, &visible);
                                return Err(e);
                            }
                            tracks = next;
                            renderers = rebuilt;
                            s.arrangement = arr;
                            s.publish(true)
                        })();
                        Some(match result {
                            Ok(()) => "success\r\n".to_owned(),
                            Err(e) => format!("error: {e}\r\n"),
                        })
                    }
                    Err(bad) => Some(format!("error: invalid arrangement: {bad}\r\n")),
                }
            } else {
                dispatch(&request.line, Some(s.index), |action| {
                    let was_paused = s.policy.is_paused();
                    match action {
                        Action::Trim => {
                            trim_working_set();
                            return Ok(());
                        }
                        Action::Pause => {
                            s.policy.set_host_paused(true);

                            trim_working_set();
                        }
                        Action::Play => {
                            s.policy.set_host_paused(false);
                            if !s.policy.is_paused() {
                                deadline = Instant::now();
                            }
                        }
                        Action::UiPid(pid) => {
                            s.ui = pid;
                            evaluate_and_update_visibility(
                                s,
                                &host,
                                &mut monitor_obscured,
                                Instant::now() < grace_until,
                                true,
                            );
                        }
                        Action::Mute(v) => {
                            s.mute = v;
                            audio.set_muted(v, s.position);
                        }
                        Action::PauseMode(v) => {
                            s.policy.set_pause_mode(v);
                            evaluate_and_update_visibility(
                                s,
                                &host,
                                &mut monitor_obscured,
                                Instant::now() < grace_until,
                                true,
                            );
                            if was_paused && !s.policy.is_paused() {
                                deadline = Instant::now();
                            }
                        }
                        Action::Layout(v) => {
                            let mut rebuilt = Vec::with_capacity(renderers.len());
                            for (renderer, output) in renderers.iter().zip(host.outputs.iter()) {
                                let (src, dst) = monitor_crop(
                                    visible.size,
                                    output,
                                    &descriptors,
                                    s.arrangement,
                                    v,
                                );
                                let replacement = renderer
                                    .replacement_bounds(
                                        &gpu,
                                        (output.target.width, output.target.height),
                                        visible.size,
                                        visible.rate,
                                        src,
                                        dst,
                                    )
                                    .map_err(|e| Failure::Other(e.to_string()))?;
                                rebuilt.push(replacement);
                            }
                            outputs::present(&rebuilt, &tracks, &visible)
                                .map_err(|e| Failure::Other(e.to_string()))?;
                            renderers = rebuilt;
                            s.layout = v;
                        }
                        Action::Swap(n) => {
                            let Some((incoming, entry, first)) = prepared.take() else {
                                let list = library().map_err(|_| Failure::ManifestReload)?;
                                if n < 1 || n as usize > list.len() {
                                    return Err(Failure::IndexRange(list.len()));
                                }
                                let entry = list.into_iter().nth(n as usize - 1).unwrap();
                                if !entry.path.is_file() {
                                    return Err(Failure::MissingVideo(
                                        entry.path.display().to_string(),
                                    ));
                                }
                                let tid = unsafe {
                                    windows_sys::Win32::System::Threading::GetCurrentThreadId()
                                };
                                let wake = Box::new(move || unsafe {
                                    use windows_sys::Win32::UI::WindowsAndMessaging::*;
                                    PostThreadMessageW(tid, WM_APP + 1, 0, 0);
                                });
                                let slot = workers[1 - active]
                                    .open_notified(n as usize, entry.path.clone(), 0, Some(wake))
                                    .map_err(|e| Failure::Swap(e.into()))?;
                                loading = Some((slot, entry));
                                return Ok(());
                            };
                            let mut rebuilt = Vec::with_capacity(renderers.len());
                            for (renderer, output) in renderers.iter().zip(host.outputs.iter()) {
                                let (src, dst) = monitor_crop(
                                    first.size,
                                    output,
                                    &descriptors,
                                    s.arrangement,
                                    entry.layout,
                                );
                                let next = renderer
                                    .replacement_bounds(
                                        &gpu,
                                        (output.target.width, output.target.height),
                                        first.size,
                                        first.rate,
                                        src,
                                        dst,
                                    )
                                    .map_err(|e| Failure::Swap(e.to_string()))?;
                                rebuilt.push(next);
                            }
                            let mut candidate = s.clone();
                            candidate.index = n;
                            candidate.entry = entry;
                            candidate.layout = candidate.entry.layout;
                            candidate.policy.on_swap_started();
                            candidate.position = first.pts;
                            if let Err(err) = transition(
                                &host,
                                &gpu,
                                &renderers,
                                &rebuilt,
                                (&visible, &first),
                                &tracks,
                                !s.policy.is_paused(),
                            )
                            .and_then(|_| {
                                incoming.request(Command::Presented)?;
                                candidate.publish(true)
                            }) {
                                let _ = outputs::present(&renderers, &tracks, &visible);
                                return Err(Failure::Swap(err.to_string()));
                            }
                            active = 1 - active;
                            *s = candidate;
                            monitor_obscured.fill(false);
                            grace_until = Instant::now() + GRACE_PERIOD;
                            grace_checked = false;
                            visible = first;

                            queued = None;
                            movie = incoming;
                            renderers = rebuilt;
                            audio = AudioEngine::open(
                                &s.entry.path,
                                s.mute,
                                s.volume,
                                s.policy.is_paused(),
                                s.auto_mute_concurrent,
                                s.position,
                            );
                            deadline = Instant::now();
                            sleep_at_end = false;
                            return Ok(());
                        }
                    }
                    if was_paused != s.policy.is_paused() {
                        audio.set_paused(s.policy.is_paused(), s.position);
                    }
                    if !was_paused && s.policy.is_paused() {
                        trim_working_set();
                    }
                    s.publish(true).map_err(|e| Failure::Other(e.to_string()))
                })
            };
            if let Some((slot, entry)) = loading {
                pending = Some(Pending {
                    slot,
                    entry,
                    request,
                    expires: Instant::now() + Duration::from_secs(8),
                });
                continue;
            }
            let _ = request.reply.send(response);
            continue;
        }

        let events = turbo_win::take_system_events();
        let grace_expired = !grace_checked && Instant::now() >= grace_until;
        if events.resumed
            || events.suspended
            || events.power_changed
            || events.session_changed
            || events.visibility_dirty
            || grace_expired
        {
            let was_paused = s.policy.is_paused();
            if events.resumed {
                s.policy.set_suspended(false);
                if !host.is_parent_valid() {
                    turbo_win::request_rebuild();
                    return Err("desktop parent invalid after resume".into());
                }
            } else if events.suspended {
                s.policy.set_suspended(true);
            }
            if events.session_changed {
                s.policy.set_locked(events.locked);
                if !events.locked {
                    let pwr = sample_power_status();
                    s.policy.update_power(pwr.on_battery, pwr.os_battery_saver);
                }
            }
            if events.power_changed || events.resumed {
                let pwr = sample_power_status();
                s.policy.update_power(pwr.on_battery, pwr.os_battery_saver);
            }
            if events.visibility_dirty
                || grace_expired
                || (events.session_changed && !events.locked)
            {
                if grace_expired {
                    grace_checked = true;
                }
                evaluate_and_update_visibility(
                    s,
                    &host,
                    &mut monitor_obscured,
                    Instant::now() < grace_until,
                    true,
                );
            }
            let now_paused = s.policy.is_paused();
            if was_paused != now_paused {
                audio.set_paused(now_paused, s.position);
                if now_paused {
                    trim_working_set();
                    if events.event_timestamp_us > 0 {
                        s.last_pause_latency_us =
                            Some(monotonic_us().saturating_sub(events.event_timestamp_us));
                    }
                    eprintln!(
                        "[Watchdog] paused reasons={:?} decision={} latency_us={:?}",
                        s.policy.reasons.active_names(),
                        s.last_decision,
                        s.last_pause_latency_us
                    );
                } else {
                    deadline = Instant::now();
                    eprintln!("[Watchdog] resumed decision={}", s.last_decision);
                }
                s.publish(true)?;
            }
        }

        if Instant::now() >= heartbeat {
            s.publish(true)?;
            heartbeat = Instant::now() + Duration::from_secs(60);
        }
        let mut extra_due = heartbeat;
        if !s.policy.is_paused() {
            for (idx, track) in tracks.iter_mut().enumerate() {
                if !monitor_obscured[idx] {
                    if let Some(track) = track {
                        if let Some(due) = track.advance()? {
                            extra_due = extra_due.min(due);
                        }
                    }
                }
            }
        }
        if !s.policy.is_paused() && !sleep_at_end && queued.is_none() {
            let mut next = receive(&movie)?;
            let looped = next.is_none();
            if looped {
                if visible.still {
                    sleep_at_end = true;
                } else {
                    movie.request(Command::Rewind)?;
                    audio.rewind();
                    next = receive(&movie)?;
                }
            }
            if let Some(frame) = next {
                if !looped && !s.mute {
                    if let Some(wait_ns) = audio
                        .clock_100ns()
                        .and_then(|apts| audio_sync_wait_ns(frame.pts, apts))
                    {
                        deadline = Instant::now() + Duration::from_nanos(wait_ns);
                    } else {
                        let delta = frame.pts.saturating_sub(visible.pts);
                        let ticks = if delta > 0 {
                            delta.min(100_000_000) as u64
                        } else {
                            10_000_000 * visible.rate.Denominator as u64
                                / visible.rate.Numerator as u64
                        };
                        deadline += Duration::from_nanos(ticks * 100);
                    }
                } else {
                    let delta = if looped {
                        visible.duration
                    } else {
                        frame.pts.saturating_sub(visible.pts)
                    };
                    let ticks = if delta > 0 {
                        delta.min(100_000_000) as u64
                    } else {
                        10_000_000 * visible.rate.Denominator as u64 / visible.rate.Numerator as u64
                    };
                    deadline += Duration::from_nanos(ticks * 100);
                }
                queued = Some(frame);
            } else if !sleep_at_end {
                return Err("empty loop".into());
            }
        }
        if !s.policy.is_paused() && queued.is_some() && Instant::now() >= deadline {
            let f = queued.take().unwrap();
            for (idx, renderer) in renderers.iter().enumerate() {
                if tracks[idx].is_none() && !monitor_obscured[idx] {
                    renderer.present(&f.texture, f.slice)?;
                }
            }
            s.position = f.pts;
            movie.request(Command::Presented)?;
            visible = f;
            if deadline.elapsed() > Duration::from_millis(100) {
                deadline = Instant::now();
            }
            continue;
        }
        let mut until = if s.policy.is_paused() || sleep_at_end {
            heartbeat
        } else {
            heartbeat.min(deadline)
        };
        if !grace_checked && !s.policy.is_paused() {
            until = until.min(grace_until);
        }
        if let Some(job) = &pending {
            until = until.min(job.expires);
        }
        until = until.min(extra_due);
        if turbo_win::rebuild_requested() || !host.wait_for_command(until) {
            return Err("window interrupted".into());
        }
    }
}
