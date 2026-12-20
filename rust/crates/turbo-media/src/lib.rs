//! Media Foundation and bounded image readers. The sample stays alive through VideoProcessorBlt.
pub mod audio;
mod images;
use std::path::Path;

use windows::{
    Win32::{
        Foundation::*,
        Graphics::{Direct3D11::*, Dxgi::Common::*},
        Media::MediaFoundation::*,
        System::Com::{StructuredStorage::PROPVARIANT, *},
    },
    core::{Error, GUID, HSTRING, Interface, Result},
};
const VIDEO: u32 = MF_SOURCE_READER_FIRST_VIDEO_STREAM.0 as u32;

pub struct Runtime(std::marker::PhantomData<*const ()>);
impl Runtime {
    pub fn start() -> Result<Self> {
        unsafe {
            CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
            if let Err(e) = MFStartup(MF_VERSION, MFSTARTUP_FULL) {
                CoUninitialize();
                return Err(e);
            }
        }
        Ok(Self(std::marker::PhantomData))
    }
}
impl Drop for Runtime {
    fn drop(&mut self) {
        unsafe {
            let _ = MFShutdown();
            CoUninitialize();
        }
    }
}

pub struct Frame {
    pub pts: i64,
    pub duration: i64,
    pub texture: ID3D11Texture2D,
    pub slice: u32,
    _sample: Option<IMFSample>,
}
struct Video<'a> {
    traced_surface: bool,
    storage: (u32, u32),
    pitch: u32,
    source: IMFSourceReader,
    _manager: Option<IMFDXGIDeviceManager>,
    device: &'a ID3D11Device,
    _runtime: &'a Runtime,
    pub size: (u32, u32),
    pub rate: DXGI_RATIONAL,
}
impl<'a> Video<'a> {
    pub fn open(
        runtime: &'a Runtime,
        device: &'a ID3D11Device,
        path: &Path,
        software: bool,
    ) -> Result<Self> {
        unsafe {
            let mut attrs = None;
            MFCreateAttributes(&mut attrs, 3)?;
            let attrs = attrs.ok_or_else(|| Error::from(E_POINTER))?;
            let manager = if software {
                attrs.SetUINT32(&MF_SOURCE_READER_DISABLE_DXVA, 1)?;
                None
            } else {
                let mut token = 0;
                let mut manager = None;
                MFCreateDXGIDeviceManager(&mut token, &mut manager)?;
                let manager = manager.ok_or_else(|| Error::from(E_POINTER))?;
                manager.ResetDevice(device, token)?;
                attrs.SetUnknown(&MF_SOURCE_READER_D3D_MANAGER, &manager)?;
                Some(manager)
            };
            attrs.SetUINT32(
                &MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS,
                u32::from(!software),
            )?;
            // Request less decoder buffering. Let the codec choose the safe reference
            // pool for this stream, including B-frame reordering. Still pace by PTS.
            attrs.SetUINT32(&MF_LOW_LATENCY, 1)?;
            let source = MFCreateSourceReaderFromURL(&HSTRING::from(path.as_os_str()), &attrs)?;
            source.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS.0 as u32, false)?;
            source.SetStreamSelection(VIDEO, true)?;
            let native = source.GetNativeMediaType(VIDEO, 0)?;
            let subtype = native.GetGUID(&MF_MT_SUBTYPE)?;
            if subtype != MFVideoFormat_H264 && subtype != MFVideoFormat_HEVC {
                return Err(Error::new(
                    E_INVALIDARG,
                    "Video playback accepts H.264 and HEVC video",
                ));
            }
            let request = MFCreateMediaType()?;
            request.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
            request.SetGUID(&MF_MT_SUBTYPE, &MFVideoFormat_NV12)?;
            source.SetCurrentMediaType(VIDEO, None, &request)?;
            let current = source.GetCurrentMediaType(VIDEO)?;
            // Decoders may pad 2160 to 2176 rows. Scale the visible source only.
            let packed = native.GetUINT64(&MF_MT_FRAME_SIZE)?;
            let mut size = ((packed >> 32) as u32, packed as u32);
            for mt in [&native, &current] {
                for key in [MF_MT_MINIMUM_DISPLAY_APERTURE, MF_MT_GEOMETRIC_APERTURE] {
                    let mut bytes = [0u8; size_of::<MFVideoArea>()];
                    let mut len = 0;
                    if mt.GetBlob(&key, &mut bytes, Some(&mut len)).is_ok()
                        && len as usize == bytes.len()
                    {
                        // MFVideoArea is a plain C record. The blob need not have struct alignment.
                        let area = bytes.as_ptr().cast::<MFVideoArea>().read_unaligned();
                        let (w, h) = (area.Area.cx as u32, area.Area.cy as u32);
                        if area.OffsetX.value != 0 || area.OffsetY.value != 0 {
                            return Err(Error::new(
                                E_INVALIDARG,
                                "Offset apertures are unsupported",
                            ));
                        }
                        if w > 0 && h > 0 && w <= size.0 && h <= size.1 {
                            size = (w, h);
                        }
                    }
                }
            }
            let fps = current.GetUINT64(&MF_MT_FRAME_RATE)?;
            let rate = DXGI_RATIONAL {
                Numerator: (fps >> 32) as u32,
                Denominator: fps as u32,
            };
            if size.0 == 0 || size.1 == 0 || rate.Denominator == 0 || rate.Numerator == 0 {
                return Err(Error::new(E_INVALIDARG, "Invalid frame size or rate"));
            }
            eprintln!(
                "source={}x{} rate={}/{} codec={}",
                size.0,
                size.1,
                rate.Numerator,
                rate.Denominator,
                if subtype == MFVideoFormat_HEVC {
                    "hevc"
                } else {
                    "h264"
                }
            );
            Ok(Self {
                source,
                _manager: manager,
                traced_surface: false,
                storage: {
                    let n = current.GetUINT64(&MF_MT_FRAME_SIZE)?;
                    ((n >> 32) as u32, n as u32)
                },
                pitch: current
                    .GetUINT32(&MF_MT_DEFAULT_STRIDE)
                    .unwrap_or((current.GetUINT64(&MF_MT_FRAME_SIZE)? >> 32) as u32),
                device,
                _runtime: runtime,
                size,
                rate,
            })
        }
    }
    pub fn seek(&self, pts: i64) -> Result<()> {
        unsafe {
            self.source
                .SetCurrentPosition(&GUID::zeroed(), &PROPVARIANT::from(pts))
        }
    }
    pub fn read(&mut self) -> Result<Option<Frame>> {
        unsafe {
            loop {
                let (mut flags, mut pts, mut sample) = (0, 0, None);
                self.source.ReadSample(
                    VIDEO,
                    0,
                    None,
                    Some(&mut flags),
                    Some(&mut pts),
                    Some(&mut sample),
                )?;
                if flags & MF_SOURCE_READERF_ERROR.0 as u32 != 0 {
                    return Err(Error::new(E_FAIL, format!("Reader error: {flags:#x}")));
                }
                if flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED.0 as u32 != 0 {
                    let mt = self.source.GetCurrentMediaType(VIDEO)?;
                    let packed = mt.GetUINT64(&MF_MT_FRAME_SIZE)?;
                    if mt.GetGUID(&MF_MT_SUBTYPE)? != MFVideoFormat_NV12
                        || ((packed >> 32) as u32) < self.size.0
                        || (packed as u32) < self.size.1
                    {
                        return Err(Error::new(E_FAIL, "Incompatible source format change"));
                    }
                }
                let Some(sample) = sample else {
                    if flags & MF_SOURCE_READERF_ENDOFSTREAM.0 as u32 != 0 {
                        return Ok(None);
                    }
                    continue;
                };
                let duration = sample.GetSampleDuration().unwrap_or(0);
                if self._manager.is_none() {
                    let data = sample.ConvertToContiguousBuffer()?;
                    let mut ptr = std::ptr::null_mut();
                    let mut len = 0;
                    data.Lock(&mut ptr, None, Some(&mut len))?;
                    let result = if ptr.is_null() || len == 0 {
                        Err(Error::from(E_POINTER))
                    } else {
                        let bytes = std::slice::from_raw_parts(ptr, len as usize);
                        upload(
                            self.device,
                            self.storage,
                            DXGI_FORMAT_NV12,
                            bytes,
                            self.pitch,
                        )
                    };
                    data.Unlock()?;
                    return Ok(Some(Frame {
                        pts,
                        duration,
                        texture: result?,
                        slice: 0,
                        _sample: None,
                    }));
                }
                let buffer: IMFDXGIBuffer = sample
                    .GetBufferByIndex(0)?
                    .cast()
                    .map_err(|_| Error::new(E_FAIL, "No DXGI buffer. Hardware path unavailable"))?;
                let mut raw = std::ptr::null_mut();
                buffer.GetResource(&ID3D11Texture2D::IID, &mut raw)?;
                // GetResource transfers one owned COM reference on success.
                let texture = ID3D11Texture2D::from_raw(raw);
                let slice = buffer.GetSubresourceIndex()?;
                let mut desc = D3D11_TEXTURE2D_DESC::default();
                texture.GetDesc(&mut desc);
                if &texture.GetDevice()? != self.device
                    || desc.Format != DXGI_FORMAT_NV12
                    || desc.CPUAccessFlags != 0
                    || desc.BindFlags & D3D11_BIND_DECODER.0 as u32 == 0
                    || desc.Width < self.size.0
                    || desc.Height < self.size.1
                    || desc.MipLevels != 1
                    || slice >= desc.ArraySize
                {
                    return Err(Error::new(
                        E_FAIL,
                        "Expected an NV12 GPU texture on the selected adapter",
                    ));
                }
                if !self.traced_surface {
                    self.traced_surface = true;
                    eprintln!(
                        "surface=NV12 array={} slice={} bind={:#x} cpu_access={}",
                        desc.ArraySize, slice, desc.BindFlags, desc.CPUAccessFlags
                    )
                }
                return Ok(Some(Frame {
                    pts,
                    duration,
                    texture,
                    slice,
                    _sample: Some(sample),
                }));
            }
        }
    }
}

fn upload(
    device: &ID3D11Device,
    (w, h): (u32, u32),
    format: DXGI_FORMAT,
    bytes: &[u8],
    pitch: u32,
) -> Result<ID3D11Texture2D> {
    let nv = format == DXGI_FORMAT_NV12;
    if w == 0
        || h == 0
        || w > 16384
        || h > 16384
        || pitch < w * if nv { 1 } else { 4 }
        || (nv && (w % 2 != 0 || h % 2 != 0))
        || bytes.len() < pitch as usize * (if nv { h + h / 2 } else { h }) as usize
    {
        return Err(Error::new(
            E_INVALIDARG,
            "Invalid upload dimensions or stride",
        ));
    }
    let desc = D3D11_TEXTURE2D_DESC {
        Width: w,
        Height: h,
        MipLevels: 1,
        ArraySize: 1,
        Format: format,
        SampleDesc: DXGI_SAMPLE_DESC {
            Count: 1,
            Quality: 0,
        },
        Usage: D3D11_USAGE_DEFAULT,
        BindFlags: 0,
        ..Default::default()
    };
    let data = D3D11_SUBRESOURCE_DATA {
        pSysMem: bytes.as_ptr().cast(),
        SysMemPitch: pitch,
        SysMemSlicePitch: 0,
    };
    let mut texture = None;
    unsafe {
        device.CreateTexture2D(&desc, Some(&data), Some(&mut texture))?;
    }
    texture.ok_or_else(|| Error::from(E_POINTER))
}

#[derive(Debug)]
pub struct UnsupportedMedia(pub Error);
impl std::fmt::Display for UnsupportedMedia {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "unsupported_media: {}", self.0)
    }
}
impl std::error::Error for UnsupportedMedia {}
enum Source<'a> {
    Video(Video<'a>),
    Image(Box<images::Images<'a>>),
}
pub struct Movie<'a> {
    inner: Source<'a>,
    first: Option<Frame>,
    pub size: (u32, u32),
    pub rate: DXGI_RATIONAL,
}
impl<'a> Movie<'a> {
    pub fn open(
        rt: &'a Runtime,
        device: &'a ID3D11Device,
        path: &Path,
        software: bool,
        position: i64,
    ) -> std::result::Result<Self, UnsupportedMedia> {
        if !path.is_file() {
            return Err(UnsupportedMedia(Error::new(
                E_INVALIDARG,
                "Expected local file",
            )));
        }
        let ext = path
            .extension()
            .unwrap_or_default()
            .to_string_lossy()
            .to_ascii_lowercase();
        if matches!(
            ext.as_str(),
            "jpg" | "jpeg" | "png" | "bmp" | "gif" | "tiff" | "tif" | "webp"
        ) {
            let image =
                images::Images::open(device, path, ext == "gif").map_err(UnsupportedMedia)?;
            return Ok(Self {
                size: image.size,
                rate: DXGI_RATIONAL {
                    Numerator: 30,
                    Denominator: 1,
                },
                inner: Source::Image(Box::new(image)),
                first: None,
            });
        }
        let attempt = |sw| -> Result<Self> {
            let mut video = Video::open(rt, device, path, sw)?;
            if position > 0 {
                video.seek(position)?;
            }
            let first = loop {
                let frame = video
                    .read()?
                    .ok_or_else(|| Error::new(E_FAIL, "No video samples"))?;
                if position <= 0 || frame.pts >= position {
                    break frame;
                }
            };
            eprintln!("decode={}", if sw { "software_upload" } else { "hardware" });
            Ok(Self {
                size: video.size,
                rate: video.rate,
                inner: Source::Video(video),
                first: Some(first),
            })
        };
        if !software {
            match attempt(false) {
                Ok(m) => return Ok(m),
                Err(e) => eprintln!("hardware_unavailable={e}"),
            }
        }
        attempt(true).map_err(UnsupportedMedia)
    }
    pub fn is_still(&self) -> bool {
        matches!(&self.inner,Source::Image(i) if i.is_still())
    }
    pub fn rewind(&mut self) -> Result<()> {
        match &mut self.inner {
            Source::Video(v) => v.seek(0),
            Source::Image(i) => i.rewind(),
        }
    }
    pub fn read(&mut self) -> Result<Option<Frame>> {
        if let Some(frame) = self.first.take() {
            return Ok(Some(frame));
        }
        match &mut self.inner {
            Source::Video(v) => v.read(),
            Source::Image(i) => i.read(),
        }
    }
}
impl Drop for Video<'_> {
    fn drop(&mut self) {
        unsafe {
            let _ = self.source.Flush(VIDEO);
        }
    }
}

/// Run only in the short-lived MKV importer. Pass compressed samples through
/// unchanged so the system Matroska source never lives in the playback process.
pub fn remux(input: &Path, output: &Path) -> Result<()> {
    let _runtime = Runtime::start()?;
    if !input.is_file()
        || !input
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("mkv"))
    {
        return Err(Error::from(E_INVALIDARG));
    }
    unsafe {
        let reader = MFCreateSourceReaderFromURL(&HSTRING::from(input.as_os_str()), None)?;
        reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS.0 as u32, false)?;
        reader.SetStreamSelection(VIDEO, true)?;
        let ty = reader.GetNativeMediaType(VIDEO, 0)?;
        let codec = ty.GetGUID(&MF_MT_SUBTYPE)?;
        if codec != MFVideoFormat_H264 && codec != MFVideoFormat_HEVC {
            return Err(Error::from(E_INVALIDARG));
        }
        reader.SetCurrentMediaType(VIDEO, None, &ty)?;
        let name = HSTRING::from(output.as_os_str());
        let stream = MFCreateFile(
            MF_ACCESSMODE_WRITE,
            MF_OPENMODE_FAIL_IF_EXIST,
            MF_FILEFLAGS_NONE,
            &name,
        )?;
        let writer = MFCreateSinkWriterFromURL(&name, &stream, None)?;
        let track = writer.AddStream(&ty)?;
        writer.SetInputMediaType(track, &ty, None)?;
        writer.BeginWriting()?;
        let mut count = 0;
        let mut dts = 0;
        loop {
            let (mut flags, mut sample) = (0, None);
            reader.ReadSample(VIDEO, 0, None, Some(&mut flags), None, Some(&mut sample))?;
            if flags & MF_SOURCE_READERF_ERROR.0 as u32 != 0 {
                return Err(Error::from(E_FAIL));
            }
            if let Some(s) = sample {
                let duration = s.GetSampleDuration()?;
                if duration <= 0 {
                    return Err(Error::from(E_INVALIDARG));
                }
                s.SetUINT64(&MFSampleExtension_DecodeTimestamp, dts)?;
                dts = dts
                    .checked_add(duration as u64)
                    .ok_or_else(|| Error::from(E_INVALIDARG))?;
                writer.WriteSample(track, &s)?;
                count += 1;
            }
            if flags & MF_SOURCE_READERF_ENDOFSTREAM.0 as u32 != 0 {
                break;
            }
        }
        if count == 0 {
            return Err(Error::from(E_FAIL));
        }
        writer.Finalize()
    }
}
