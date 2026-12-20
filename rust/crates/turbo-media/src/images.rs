use super::*;
use std::{fs::File, io::BufReader, path::PathBuf};
use windows::Win32::Graphics::Imaging::*;

type Reader = gif::Decoder<BufReader<File>>;
const LIMIT: u32 = 32 * 1024 * 1024;
fn capacity(w: u32, h: u32) -> Result<usize> {
    w.checked_mul(h)
        .and_then(|n| n.checked_mul(4))
        .filter(|&n| n > 0 && n <= LIMIT)
        .map(|n| n as usize)
        .ok_or_else(|| Error::new(E_INVALIDARG, "Image exceeds 32 MiB canvas"))
}
fn invalid(e: impl std::fmt::Display) -> Error {
    Error::new(E_INVALIDARG, e.to_string())
}

pub(super) struct Images<'a> {
    device: &'a ID3D11Device,
    path: PathBuf,
    pub size: (u32, u32),
    reader: Option<Reader>,
    canvas: Vec<u8>,
    still: Option<ID3D11Texture2D>,
    pts: i64,
}
impl<'a> Images<'a> {
    pub fn open(device: &'a ID3D11Device, path: &Path, animated: bool) -> Result<Self> {
        let (size, reader, canvas) = if animated {
            let mut options = gif::DecodeOptions::new();
            options.set_color_output(gif::ColorOutput::RGBA);
            options.set_memory_limit(gif::MemoryLimit::Bytes(
                std::num::NonZeroU64::new(LIMIT as u64).unwrap(),
            ));
            options.check_frame_consistency(true);

            let reader = options
                .read_info(BufReader::new(File::open(path).map_err(invalid)?))
                .map_err(invalid)?;
            let size = (reader.width() as u32, reader.height() as u32);
            (size, Some(reader), vec![0; capacity(size.0, size.1)?])
        } else {
            unsafe {
                let factory: IWICImagingFactory =
                    CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER)?;
                let decoder = factory.CreateDecoderFromFilename(
                    &HSTRING::from(path.as_os_str()),
                    None,
                    GENERIC_READ,
                    WICDecodeMetadataCacheOnDemand,
                )?;
                let f = decoder.GetFrame(0)?;
                let (mut w, mut h) = (0, 0);
                f.GetSize(&mut w, &mut h)?;
                let mut pixels = vec![0; capacity(w, h)?];
                let source = WICConvertBitmapSource(&GUID_WICPixelFormat32bppPBGRA, &f)?;
                source.CopyPixels(std::ptr::null(), w * 4, &mut pixels)?;
                ((w, h), None, pixels)
            }
        };
        eprintln!(
            "image={} size={size:?}",
            if animated { "gif" } else { "wic" }
        );
        Ok(Self {
            device,
            path: path.into(),
            size,
            reader,
            canvas,
            pts: 0,
            still: None,
        })
    }
    pub fn rewind(&mut self) -> Result<()> {
        if self.reader.is_some() {
            *self = Self::open(self.device, &self.path, true)?;
        }
        self.pts = 0;
        Ok(())
    }
    pub fn read(&mut self) -> Result<Option<Frame>> {
        let (w, h) = self.size;
        let make = |pixels: &[u8]| {
            upload(
                self.device,
                (w, h),
                DXGI_FORMAT_B8G8R8A8_UNORM,
                pixels,
                w * 4,
            )
        };
        let (texture, duration) = if let Some(reader) = &mut self.reader {
            let Some(frame) = reader.read_next_frame().map_err(invalid)? else {
                return Ok(None);
            };
            let (x, y, fw, fh) = (
                frame.left as usize,
                frame.top as usize,
                frame.width as usize,
                frame.height as usize,
            );
            if x + fw > w as usize || y + fh > h as usize || frame.buffer.len() != fw * fh * 4 {
                return Err(invalid("Invalid GIF rectangle"));
            }
            let previous =
                (frame.dispose == gif::DisposalMethod::Previous).then(|| self.canvas.clone());
            for row in 0..fh {
                let offset = ((row + y) * w as usize + x) * 4;
                for (dst, src) in self.canvas[offset..offset + fw * 4]
                    .chunks_exact_mut(4)
                    .zip(frame.buffer[row * fw * 4..].chunks_exact(4))
                {
                    if src[3] != 0 {
                        dst.copy_from_slice(&[src[2], src[1], src[0], 255]);
                    }
                }
            }
            let texture = make(&self.canvas)?;
            if let Some(old) = previous {
                self.canvas = old;
            } else if frame.dispose == gif::DisposalMethod::Background {
                for row in 0..fh {
                    let offset = ((row + y) * w as usize + x) * 4;
                    self.canvas[offset..offset + fw * 4].fill(0);
                }
            }
            (texture, i64::from(frame.delay.max(2)) * 100_000)
        } else {
            if self.pts != 0 {
                return Ok(None);
            }
            if self.still.is_none() {
                self.still = Some(make(&self.canvas)?);
                self.canvas = Vec::new();
            }
            (
                self.still.clone().ok_or_else(|| Error::from(E_POINTER))?,
                30_000_000,
            )
        };
        let pts = self.pts;
        self.pts += duration;
        Ok(Some(Frame {
            texture,
            pts,
            duration,
            slice: 0,
            _sample: None,
        }))
    }
}
#[test]
fn bounded_canvas() {
    assert_eq!(capacity(3840, 2160).unwrap(), 33177600);
    assert!(capacity(65535, 65535).is_err());
    assert!(capacity(0, 1).is_err());
}
impl Images<'_> {
    pub fn is_still(&self) -> bool {
        self.reader.is_none()
    }
}
