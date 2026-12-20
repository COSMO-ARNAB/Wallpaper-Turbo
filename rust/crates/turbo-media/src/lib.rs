//! Video-only source reader. The sample stays alive through VideoProcessorBlt.
use std::path::Path;
use turbo_render::Gpu;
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
    _sample: IMFSample,
}
pub struct Movie<'a> {
    traced_surface: bool,
    source: IMFSourceReader,
    _manager: IMFDXGIDeviceManager,
    gpu: &'a Gpu,
    _runtime: &'a Runtime,
    pub size: (u32, u32),
    pub rate: DXGI_RATIONAL,
}
impl<'a> Movie<'a> {
    pub fn open(runtime: &'a Runtime, gpu: &'a Gpu, path: &Path) -> Result<Self> {
        unsafe {
            let mut token = 0;
            let mut manager = None;
            MFCreateDXGIDeviceManager(&mut token, &mut manager)?;
            let manager = manager.ok_or_else(|| Error::from(E_POINTER))?;
            manager.ResetDevice(&gpu.device, token)?;
            let mut attrs = None;
            MFCreateAttributes(&mut attrs, 3)?;
            let attrs = attrs.ok_or_else(|| Error::from(E_POINTER))?;
            attrs.SetUnknown(&MF_SOURCE_READER_D3D_MANAGER, &manager)?;
            attrs.SetUINT32(&MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1)?;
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
                    "Phase 1A accepts H.264 and HEVC video",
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
                gpu,
                _runtime: runtime,
                size,
                rate,
            })
        }
    }
    pub fn rewind(&self) -> Result<()> {
        unsafe {
            self.source
                .SetCurrentPosition(&GUID::zeroed(), &PROPVARIANT::from(0i64))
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
                if texture.GetDevice()? != self.gpu.device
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
                    _sample: sample,
                }));
            }
        }
    }
}
