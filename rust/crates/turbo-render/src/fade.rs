use super::*;
use std::time::{Duration, Instant};

pub(super) struct Shaders {
    vs: Option<ID3D11VertexShader>,
    ps: Option<ID3D11PixelShader>,
    constants: ID3D11Buffer,
}
struct Pipeline<'a>(&'a ID3D11DeviceContext);
impl Drop for Pipeline<'_> {
    fn drop(&mut self) {
        unsafe {
            self.0.PSSetShaderResources(0, Some(&[None, None]));
            self.0.OMSetRenderTargets(None, None);
            self.0.PSSetConstantBuffers(0, Some(&[None]));
            self.0.VSSetShader(None, None);
            self.0.PSSetShader(None, None);
        }
    }
}
impl Gpu {
    pub fn fade_budget(&self, host: &Host) -> bool {
        unsafe {
            let budget = (|| -> Result<_> {
                let device: IDXGIDevice = self.device.cast()?;
                let adapter: IDXGIAdapter3 = device.GetAdapter()?.cast()?;
                let mut info = DXGI_QUERY_VIDEO_MEMORY_INFO::default();
                adapter.QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mut info)?;
                Ok(info.Budget.saturating_sub(info.CurrentUsage))
            })();
            budget.map_or(true, |free| {
                free >= u64::from(host.width) * u64::from(host.height) * 8 + 32 * 1024 * 1024
            })
        }
    }
}
impl Processor {
    pub fn fade(
        &self,
        gpu: &Gpu,
        host: &Host,
        from: (&Self, &ID3D11Texture2D, u32),
        to: (&ID3D11Texture2D, u32),
        ms: u32,
        superseded: impl Fn() -> bool,
    ) -> Result<()> {
        unsafe {
            let device = &gpu.device;
            let ctx = &gpu.context;
            let target: ID3D11Texture2D = self.chain.GetBuffer(0)?;
            let mut desc = D3D11_TEXTURE2D_DESC::default();
            target.GetDesc(&mut desc);
            desc.BindFlags = D3D11_BIND_SHADER_RESOURCE.0 as u32;
            desc.MiscFlags = 0;
            let mut views = [None, None];
            for (slot, (processor, texture, slice)) in
                views.iter_mut().zip([from, (self, to.0, to.1)])
            {
                let mut snapshot = None;
                device.CreateTexture2D(&desc, None, Some(&mut snapshot))?;
                let snapshot = snapshot.ok_or_else(|| Error::from(E_POINTER))?;
                device.CreateShaderResourceView(&snapshot, None, Some(slot))?;
                processor.blit(texture, slice)?;
                ctx.CopyResource(&snapshot, &target);
            }
            let mut rtv = None;
            device.CreateRenderTargetView(&target, None, Some(&mut rtv))?;
            if gpu.shaders.get().is_none() {
                let mut vs = None;
                let mut ps = None;
                device.CreateVertexShader(include_bytes!("vertex.cso"), None, Some(&mut vs))?;
                device.CreatePixelShader(include_bytes!("pixel.cso"), None, Some(&mut ps))?;
                let mut buffer = None;
                device.CreateBuffer(
                    &D3D11_BUFFER_DESC {
                        ByteWidth: 16,
                        BindFlags: D3D11_BIND_CONSTANT_BUFFER.0 as u32,
                        ..Default::default()
                    },
                    None,
                    Some(&mut buffer),
                )?;
                let constants = buffer.ok_or_else(|| Error::from(E_POINTER))?;

                let _ = gpu.shaders.set(Shaders { vs, ps, constants });
            }
            let Shaders { vs, ps, constants } =
                gpu.shaders.get().ok_or_else(|| Error::from(E_POINTER))?;
            let _pipeline = Pipeline(ctx);
            ctx.IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx.RSSetViewports(Some(&[D3D11_VIEWPORT {
                Width: desc.Width as f32,
                Height: desc.Height as f32,
                MaxDepth: 1.,
                ..Default::default()
            }]));
            ctx.VSSetShader(vs.as_ref(), None);
            ctx.PSSetShader(ps.as_ref(), None);
            ctx.PSSetShaderResources(0, Some(&views));
            ctx.PSSetConstantBuffers(0, Some(&[Some(constants.clone())]));
            let start = Instant::now();
            let duration = Duration::from_millis(ms.into());
            let mut draws = 0;
            loop {
                let elapsed = start.elapsed();
                if superseded() {
                    return Ok(());
                }
                if elapsed >= duration {
                    break;
                }
                let data = [elapsed.as_secs_f32() / duration.as_secs_f32(), 0., 0., 0.];
                ctx.UpdateSubresource(constants, 0, None, data.as_ptr().cast(), 0, 0);
                ctx.OMSetRenderTargets(Some(std::slice::from_ref(&rtv)), None);
                ctx.Draw(3, 0);
                self.chain.Present(1, DXGI_PRESENT(0)).ok()?;
                draws += 1;
                if !host.wait_until(start + (elapsed + Duration::from_micros(16667)).min(duration))
                {
                    return Err(Error::from(E_ABORT));
                }
            }
            eprintln!(
                "fade_ms={ms} draws={draws} texture_bytes={}",
                desc.Width as u64 * desc.Height as u64 * 8
            );
            Ok(())
        }
    }
}
