# Pinned upstream source. Only presentation changes, capture and HLSL stay intact.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$rev = 'e8df0b4388445d16aad6bc0143b88ce3465b6105'
if (!(Test-Path upstream/.git)) {
    git clone --depth 1 --branch v1.3.0 https://github.com/gelenmedya/rustyfiles.git upstream
}
if ((git -C upstream rev-parse HEAD) -ne $rev) { throw 'Unexpected rustyfiles revision' }
$src = 'upstream/crates/rf-glass/src'
$engine = git -C upstream show HEAD:crates/rf-glass/src/engine.rs | Out-String
$engine = $engine.Replace('target.SetRoot(&visual).map_err(|e| ctx("setting the root visual", e))?;', '// WPF owns the foreground. Leave the swap chain offscreen.')
$engine = $engine.Replace('target.sc.Present(0, DXGI_PRESENT(0)).ok().map_err(|e| ctx("Present", e))?;', 'let pixels = super::gpu::readback(&gfx.r.g, &back, target.w, target.h, 4).map_err(|e| ctx("WPF readback", e))?;
    super::publish_frame(w.hwnd, target.w, target.h, pixels);')
if (!$engine.Contains('super::publish_frame') -or $engine.Contains('target.SetRoot(&visual)')) { throw 'Renderer patch failed' }
$engine | Set-Content "$src/engine.rs" -Encoding utf8
$lib = git -C upstream show HEAD:crates/rf-glass/src/lib.rs | Out-String
($lib + (Get-Content src/frame.rs -Raw)) | Set-Content "$src/lib.rs" -Encoding utf8
cargo build --release --locked
if ($LASTEXITCODE) { throw 'Native build failed' }
Copy-Item target/release/wt_glass.dll wt_glass.dll -Force
