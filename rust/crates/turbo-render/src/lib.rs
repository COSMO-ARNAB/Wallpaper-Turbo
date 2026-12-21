mod fade;
pub use fade::FadeLayer;
use turbo_win::{Host, MonitorHost, MultiHost};
use windows::{
    Win32::{
        Foundation::*,
        Graphics::{
            Direct3D::*,
            Direct3D11::*,
            Dxgi::{Common::*, *},
        },
    },
    core::{Error, Interface, Result},
};

#[test]
fn output_layout() {
    let (src, dst) = rects((1920, 1080), (1024, 768), Layout::Fill);
    assert_eq!((src.left, src.right, dst.bottom), (240, 1680, 768));
    let (_, dst) = rects((1920, 1080), (1024, 768), Layout::Fit);
    assert_eq!((dst.top, dst.bottom), (96, 672));
    let (src, dst) = rects((1080, 1920), (1920, 1080), Layout::Stretch);
    assert_eq!((src.bottom, dst.bottom), (1920, 1080));
}
#[test]
fn reject_virtual_and_foreign_outputs() {
    assert!(!eligible("MuMuPlayer Virtual Display Adapter", 0, true));
    assert!(!eligible("NVIDIA", 0, false));
    assert!(!eligible("Basic", 2, true));
    assert!(eligible("Intel UHD", 0, true));
}

#[derive(Clone, Copy, Debug)]
pub enum Layout {
    Fill,
    Fit,
    Stretch,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Bounds {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}
impl From<Bounds> for RECT {
    fn from(b: Bounds) -> Self {
        RECT {
            left: b.left,
            top: b.top,
            right: b.right,
            bottom: b.bottom,
        }
    }
}
type Size = (u32, u32);
fn rects(input: Size, output: Size, layout: Layout) -> (RECT, RECT) {
    fn whole((w, h): Size) -> RECT {
        RECT {
            left: 0,
            top: 0,
            right: w as i32,
            bottom: h as i32,
        }
    }
    fn inside((w, h): Size, (a, b): Size) -> RECT {
        let scale = (w as f64 / a as f64).min(h as f64 / b as f64);
        let x = (w - (a as f64 * scale).round() as u32) / 2;
        let y = (h - (b as f64 * scale).round() as u32) / 2;
        RECT {
            left: x as i32,
            top: y as i32,
            right: (w - x) as i32,
            bottom: (h - y) as i32,
        }
    }
    match layout {
        Layout::Fit => (whole(input), inside(output, input)),
        Layout::Fill => (inside(input, output), whole(output)),
        Layout::Stretch => (whole(input), whole(output)),
    }
}
fn eligible(name: &str, flags: u32, owns: bool) -> bool {
    let lower = name.to_lowercase();
    owns && flags & (DXGI_ADAPTER_FLAG_SOFTWARE.0 as u32 | DXGI_ADAPTER_FLAG_REMOTE.0 as u32) == 0
        && !["virtual", "mumup", "indirect display", "basic render"]
            .iter()
            .any(|s| lower.contains(s))
}

pub struct Gpu {
    pub device: ID3D11Device,
    pub luid: String,
    pub unified_memory: bool,
    context: ID3D11DeviceContext,
    factory: IDXGIFactory2,
    shaders: std::cell::OnceCell<fade::Shaders>,
}
impl Gpu {
    pub fn open(host: &Host, preference: &str) -> Result<Self> {
        Self::open_for_monitor(host.monitor, preference)
    }

    pub fn open_for_multi(host: &MultiHost, preference: &str) -> Result<Self> {
        Self::open_for_monitor(host.primary_monitor(), preference)
    }

    pub fn open_for_monitor(
        monitor: windows::Win32::Graphics::Gdi::HMONITOR,
        preference: &str,
    ) -> Result<Self> {
        unsafe {
            let factory: IDXGIFactory2 = CreateDXGIFactory1()?;
            let mut candidates = Vec::new();
            let mut index = 0;
            loop {
                let a = match factory.EnumAdapters1(index) {
                    Ok(a) => a,
                    Err(e) if e.code() == DXGI_ERROR_NOT_FOUND => break,
                    Err(e) => return Err(e),
                };
                index += 1;
                let desc = a.GetDesc1()?;
                let name = String::from_utf16_lossy(&desc.Description);
                let name = name.trim_end_matches('\0');
                let mut n = 0;
                let mut owns = false;
                while let Ok(output) = a.EnumOutputs(n) {
                    let d = output.GetDesc()?;
                    owns |= d.Monitor == monitor && d.AttachedToDesktop.as_bool();
                    n += 1;
                }
                let luid = format!(
                    "{:08x}{:08x}",
                    desc.AdapterLuid.HighPart, desc.AdapterLuid.LowPart
                );
                eprintln!("adapter={name:?} luid={luid} primary={owns}");
                if eligible(name, desc.Flags, owns)
                    && (preference == "auto"
                        || matches!(preference, "integrated" | "dedicated")
                        || preference.eq_ignore_ascii_case(&luid))
                {
                    candidates.push((luid, a));
                }
            }
            let (luid, adapter) = candidates.into_iter().next().ok_or_else(|| {
                Error::new(E_FAIL, "No eligible primary-output owner for requested GPU")
            })?;
            let mut device = None;
            let mut context = None;
            D3D11CreateDevice(
                &adapter,
                D3D_DRIVER_TYPE_UNKNOWN,
                HMODULE::default(),
                D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                None,
                D3D11_SDK_VERSION,
                Some(&mut device),
                None,
                Some(&mut context),
            )?;
            let device = device.ok_or_else(|| Error::from(E_POINTER))?;
            let context = context.ok_or_else(|| Error::from(E_POINTER))?;
            let protection: ID3D11Multithread = context.cast()?;
            let _ = protection.SetMultithreadProtected(true);
            let video: ID3D11VideoDevice = device.cast()?;
            let can_decode = (0..video.GetVideoDecoderProfileCount()).any(|index| {
                video.GetVideoDecoderProfile(index).is_ok_and(|profile| {
                    (profile == D3D11_DECODER_PROFILE_H264_VLD_NOFGT
                        || profile == D3D11_DECODER_PROFILE_HEVC_VLD_MAIN)
                        && video
                            .CheckVideoDecoderFormat(&profile, DXGI_FORMAT_NV12)
                            .is_ok_and(|ok| ok.as_bool())
                })
            });
            if !can_decode {
                return Err(Error::new(
                    E_FAIL,
                    "Output owner has no H.264 or HEVC NV12 hardware profile",
                ));
            }
            let mut options = D3D11_FEATURE_DATA_D3D11_OPTIONS2::default();
            device.CheckFeatureSupport(
                D3D11_FEATURE_D3D11_OPTIONS2,
                std::ptr::from_mut(&mut options).cast(),
                size_of_val(&options) as u32,
            )?;
            let uma = options.UnifiedMemoryArchitecture.as_bool();
            if preference == "dedicated" && uma {
                return Err(Error::new(
                    E_FAIL,
                    "Primary output is not on a dedicated GPU",
                ));
            }
            if preference == "integrated" && !uma {
                return Err(Error::new(
                    E_FAIL,
                    "Primary output is not on an integrated GPU",
                ));
            }
            eprintln!("selected={luid} unified_memory={uma}");
            Ok(Self {
                luid,
                unified_memory: uma,
                device,
                context,
                factory,
                shaders: std::cell::OnceCell::new(),
            })
        }
    }

    /// Queries the current process's WDDM Local (dedicated) and NonLocal (shared) video memory
    /// usage in bytes via `IDXGIAdapter3::QueryVideoMemoryInfo`.
    pub fn video_memory_usage(&self) -> (u64, u64) {
        unsafe {
            let Ok(dxgi_dev) = self.device.cast::<IDXGIDevice>() else {
                return (0, 0);
            };
            let Ok(adapter) = dxgi_dev.GetAdapter() else {
                return (0, 0);
            };
            let Ok(adapter3) = adapter.cast::<IDXGIAdapter3>() else {
                return (0, 0);
            };
            let mut local = DXGI_QUERY_VIDEO_MEMORY_INFO::default();
            let mut shared = DXGI_QUERY_VIDEO_MEMORY_INFO::default();
            let local_bytes = if adapter3
                .QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mut local)
                .is_ok()
            {
                local.CurrentUsage
            } else {
                0
            };
            let shared_bytes = if adapter3
                .QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &mut shared)
                .is_ok()
            {
                shared.CurrentUsage
            } else {
                0
            };
            (local_bytes, shared_bytes)
        }
    }
}

pub struct Processor {
    video: ID3D11VideoDevice,
    ctx: ID3D11VideoContext,
    vp: ID3D11VideoProcessor,
    en: ID3D11VideoProcessorEnumerator,
    output: ID3D11VideoProcessorOutputView,
    chain: IDXGISwapChain1,
}
impl Processor {
    pub fn new(
        gpu: &Gpu,
        host: &Host,
        size: Size,
        rate: DXGI_RATIONAL,
        mode: Layout,
    ) -> Result<Self> {
        let out = (host.width, host.height);
        let (src, dst) = rects(size, out, mode);
        Self::new_for_hwnd(gpu, host.hwnd(), out, size, rate, src, dst)
    }

    pub fn new_for_output(
        gpu: &Gpu,
        output: &MonitorHost,
        size: Size,
        rate: DXGI_RATIONAL,
        src: Bounds,
        dst: Bounds,
    ) -> Result<Self> {
        Self::new_for_hwnd(
            gpu,
            output.hwnd(),
            (output.target.width, output.target.height),
            size,
            rate,
            src.into(),
            dst.into(),
        )
    }

    pub fn replacement_bounds(
        &self,
        gpu: &Gpu,
        out: Size,
        size: Size,
        rate: DXGI_RATIONAL,
        src: Bounds,
        dst: Bounds,
    ) -> Result<Self> {
        self.replacement_rects(gpu, out, size, rate, src.into(), dst.into())
    }

    pub fn new_for_hwnd(
        gpu: &Gpu,
        hwnd: HWND,
        out: Size,
        size: Size,
        rate: DXGI_RATIONAL,
        src: RECT,
        dst: RECT,
    ) -> Result<Self> {
        unsafe {
            let chain = gpu.factory.CreateSwapChainForHwnd(
                &gpu.device,
                hwnd,
                &DXGI_SWAP_CHAIN_DESC1 {
                    Width: out.0,
                    Height: out.1,
                    Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc: DXGI_SAMPLE_DESC {
                        Count: 1,
                        Quality: 0,
                    },
                    BufferUsage: DXGI_USAGE_RENDER_TARGET_OUTPUT,
                    BufferCount: 2,
                    SwapEffect: DXGI_SWAP_EFFECT_FLIP_DISCARD,
                    AlphaMode: DXGI_ALPHA_MODE_IGNORE,
                    ..Default::default()
                },
                None,
                None,
            )?;
            Self::with_chain_rects(gpu, chain, out, size, rate, src, dst)
        }
    }

    pub fn replacement(
        &self,
        gpu: &Gpu,
        host: &Host,
        size: Size,
        rate: DXGI_RATIONAL,
        mode: Layout,
    ) -> Result<Self> {
        let out = (host.width, host.height);
        let (src, dst) = rects(size, out, mode);
        self.replacement_rects(gpu, out, size, rate, src, dst)
    }

    pub fn replacement_rects(
        &self,
        gpu: &Gpu,
        out: Size,
        size: Size,
        rate: DXGI_RATIONAL,
        src: RECT,
        dst: RECT,
    ) -> Result<Self> {
        Self::with_chain_rects(gpu, self.chain.clone(), out, size, rate, src, dst)
    }

    fn with_chain_rects(
        gpu: &Gpu,
        chain: IDXGISwapChain1,
        out: Size,
        size: Size,
        rate: DXGI_RATIONAL,
        src: RECT,
        dst: RECT,
    ) -> Result<Self> {
        unsafe {
            let video: ID3D11VideoDevice = gpu.device.cast()?;
            let ctx: ID3D11VideoContext = gpu.context.cast()?;
            let en = video.CreateVideoProcessorEnumerator(&D3D11_VIDEO_PROCESSOR_CONTENT_DESC {
                InputFrameFormat: D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
                InputFrameRate: rate,
                OutputFrameRate: rate,
                InputWidth: size.0,
                InputHeight: size.1,
                OutputWidth: out.0,
                OutputHeight: out.1,
                Usage: D3D11_VIDEO_USAGE_PLAYBACK_NORMAL,
            })?;
            let vp = video.CreateVideoProcessor(&en, 0)?;
            ctx.VideoProcessorSetStreamSourceRect(&vp, 0, true, Some(&src));
            ctx.VideoProcessorSetStreamDestRect(&vp, 0, true, Some(&dst));
            ctx.VideoProcessorSetStreamAutoProcessingMode(&vp, 0, false);
            let target: ID3D11Texture2D = chain.GetBuffer(0)?;
            let mut view = None;
            video.CreateVideoProcessorOutputView(
                &target,
                &en,
                &D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC {
                    ViewDimension: D3D11_VPOV_DIMENSION_TEXTURE2D,
                    ..Default::default()
                },
                Some(&mut view),
            )?;
            Ok(Self {
                video,
                ctx,
                vp,
                en,
                output: view.ok_or_else(|| Error::from(E_POINTER))?,
                chain,
            })
        }
    }
    pub fn present(&self, texture: &ID3D11Texture2D, slice: u32) -> Result<()> {
        self.blit(texture, slice)?;
        unsafe { self.chain.Present(1, DXGI_PRESENT(0)).ok() }
    }
    fn blit(&self, texture: &ID3D11Texture2D, slice: u32) -> Result<()> {
        unsafe {
            let mut input = None;
            self.video.CreateVideoProcessorInputView(
                texture,
                &self.en,
                &D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC {
                    FourCC: 0,
                    ViewDimension: D3D11_VPIV_DIMENSION_TEXTURE2D,
                    Anonymous: D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC_0 {
                        Texture2D: D3D11_TEX2D_VPIV {
                            MipSlice: 0,
                            ArraySlice: slice,
                        },
                    },
                },
                Some(&mut input),
            )?;
            // The D3D struct borrows a COM pointer. Release our reference even on a failed blit.
            let mut stream = D3D11_VIDEO_PROCESSOR_STREAM {
                Enable: true.into(),
                pInputSurface: std::mem::ManuallyDrop::new(input),
                ..Default::default()
            };
            let result = self.ctx.VideoProcessorBlt(
                &self.vp,
                &self.output,
                0,
                std::slice::from_ref(&stream),
            );
            std::mem::ManuallyDrop::drop(&mut stream.pInputSurface);
            result
        }
    }
    pub fn count(&self) -> Result<u32> {
        unsafe { self.chain.GetLastPresentCount() }
    }
}

pub fn device_error(e: &(dyn std::error::Error + 'static)) -> bool {
    use windows::Win32::Graphics::Dxgi::*;
    e.downcast_ref::<windows::core::Error>().is_some_and(|err| {
        matches!(
            err.code(),
            DXGI_ERROR_DEVICE_REMOVED
                | DXGI_ERROR_DEVICE_RESET
                | DXGI_ERROR_DEVICE_HUNG
                | DXGI_ERROR_DRIVER_INTERNAL_ERROR
        )
    })
}
