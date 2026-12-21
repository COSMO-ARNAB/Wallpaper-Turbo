# Rust playback and the WPF bridge

## Hybrid candidate

Publish the x64 WPF project with the existing release flags to build the Rust daemon and supervisor next to AppRunner. In Settings → Playback, enable **Use Rust playback engine** and start or change the wallpaper. Disable it and start or change the wallpaper to return to unsupervised LibVLC. Performance reports the active engine separately from the preference. WPF owns settings and synchronizes audio and display options only when the engine advertises support.

The settings store maps legacy layouts to Minimal on first read and preserves the prior file as `appsettings.json.pre-minimal.bak` beside `appsettings.json`. Existing wallpaper IDs and appearance preferences are retained.

Run the following checks from the root with PowerShell 7. The payload check requires Inno Setup 6, a self-contained publish with a generated VLC cache and both baseline directories. It compiles the production installer in check-only mode, then uses its file rules in an unregistered test installer. It does not run the installed UI or exercise production startup, updater handoff or rollback.

```powershell
./rust/verify-bridge.ps1 -First .codex-build/a.mp4 -Second .codex-build/b.mp4
./scripts/verify-phase4.ps1 -PublishDir .codex-build/p4-publish -RepositoryBaseline .codex-build/rustyturbo-215
```

## Standalone Rust playback prototype

Run from the repository root on an interactive Windows x64 desktop with the MSVC toolchain and Media Foundation codecs installed.

```powershell
./scripts/verify-rust-environment.ps1 -Require Engine
Push-Location rust
cargo +1.85.0 check --workspace --locked
cargo build --release --workspace --locked
Pop-Location
./rust/target/release/turbo-player.exe "C:\Media\clip.mp4" --loops 2 --layout fit --gpu auto
```

The player temporarily covers the primary wallpaper. It plays local media without audio, then exits. Defaults are one pass, Fill and Auto. Choose 1–100 passes, fill/fit/stretch and auto/integrated or a hexadecimal adapter LUID from stderr. The adapter must own the primary output. A display change or device reset triggers bounded recovery. The player leaves the installed engine, IPC, startup and settings alone.

Add `--trace` for one CSV line per present on stdout followed by a summary. Fields are the literal `frame`, pass, source PTS and scheduled time in 100 ns units, elapsed microseconds, NV12 slice and DXGI present count. Stderr reports device, host, surface, first present and cleanup. Redirect traces to disk to avoid slow terminal output.

## Hardware verification

Use PowerShell 7.2 or newer and a new report directory. The script reads the local manifest and selects four Phase 0 fixtures by SHA-256 prefix. It requires a primary integrated GPU and Windows GPU performance counters.

```powershell
./rust/verify-playback.ps1 -ReportDirectory .codex-build/phase1a-run
```

For an A/B check, preserve the first report, rebuild the changed player and supply the original directory with `-BaselineDirectory`. Use the same desktop and adapter. The script requires lower median private working set and commit for the 4K H.264 clip. Each fixture must decode its known two-pass frame count, present frames in timestamp order and match DXGI counts. Inspect drops separately because the rate tolerance permits occasional late frames.

### Original build

On 20 December 2026 the Intel UHD primary output ran at 1920×1080 and 144 Hz. Each case ran twice in one process. The installed engine stayed running. Private working set is the median of per-process Windows counter samples. The rewind interval measures the gap between present calls across the pass boundary.

| Source | Layout | Presents / decoded | FPS | First present (ms) | Rewind (ms) | Private WS (MiB) |
|---|---|---:|---:|---:|---:|---:|
| 4K60 HEVC | Fill | 940 / 940 | 59.997 | 834 | 15.9 | 196.48 |
| 4K30 H.264 | Fit | 845 / 846 | 29.964 | 733 | 36.6 | 335.80 |
| 4K30 HEVC | Stretch | 1,252 / 1,252 | 30.000 | 278 | 34.6 | 198.87 |
| 1080p25 H.264 | Fill | 6,000 / 6,000 | 25.000 | 253 | 40.4 | 124.15 |

Every decoded frame must expose a decoder-bound NV12 texture on the selected D3D11 device with zero CPU access flags. The renderer passes that surface to the video processor. The process recorded VideoDecode activity. DXGI counts measure submissions. A DWM preview confirmed the 1080p clip behind Explorer icons on the raised desktop. Hit testing returned HTTRANSPARENT, foreground stayed unchanged on reveal and both HWNDs were destroyed on exit.

These four runs cover playback only. Use the full 13-fixture protocol for comparisons to the shipping engine.

### H.264 memory investigation

The original 4K H.264 decoder exposed 13 NV12 surfaces. One unpadded 3840×2160 NV12 frame occupies about 11.87 MiB. The decoder can retain multiple frames for reference and reordering even when the player holds only one sample. The process working set stayed high across both passes without sustained growth.

Requesting less buffering with `MF_LOW_LATENCY` reduced the array to 12 surfaces. In separate probes the largest private region shrank from 169.75 to 156.69 MiB. This explains only part of the change in process memory. Region size alone cannot establish ownership or residency. The player leaves reference counts to the decoder and continues to schedule by source timestamps.

The 20 December 2026 repeat used the same fixtures, layouts and integrated adapter. Values are medians in MiB across each two-pass run.

| Source | Private WS before → after | Commit before → after | Presents / decoded | FPS |
|---|---:|---:|---:|---:|
| 4K30 H.264 | 335.80 → 277.55 | 382.88 → 324.14 | 846 / 846 | 30.000 |
| 1080p25 H.264 | 124.15 → 100.94 | 167.96 → 144.43 | 6,000 / 6,000 | 25.000 |
| 4K60 HEVC | 196.48 → 195.47 | 252.18 → 251.02 | 935 / 940 | 59.678 |
| 4K30 HEVC | 198.87 → 189.71 | 254.21 → 245.35 | 1,251 / 1,252 | 29.976 |

A separate H.264 trial setting low latency and two worker threads on the decoder produced 281.75 MiB private working set and 328.57 MiB commit. We kept the simpler reader setting. All eight original and optimized traces passed the timestamp, decode count and DXGI checks. Windows routed a desktop hit test to the Explorer list containing 33 icons while playback was active. Automated mouse messages changed the selected count from zero to one and back during playback. A hidden Win32 fixture exercised legacy WorkerW ordering, parenting and cleanup. A physical click and a real legacy shell remain unconfirmed.

A second optimized H.264 run presented all 846 frames at 30 fps with 281.39 MiB private working set. Separate 4K60 HEVC repeats presented 940 of 940 frames on each build. The initial dropped frames did not recur.

A local apitrace capture of the optimized 4K H.264 player recorded 423 decoder starts, 423 video processor blits and 423 presents. No Map or resource copy calls appeared on the captured path. The tracer warned about unsupported ID3D11VideoDevice1 queries, so this evidence cannot exclude driver-internal copies.

## Phase 1B transitions and recovery

Run these commands from the repository root after a Release build.

```powershell
./rust/target/release/turbo-player.exe "C:\Media\a.mp4" --next "C:\Media\b.mkv" --fade-ms 600
./rust/target/release/turbo-player.exe "C:\Media\a.mp4" --loops 10 --listen --fade-ms 300
```

- `--next` prepares a replacement after the first present and switches at the end of the requested passes. A failed preload retains the current file for an extra pass. Each incoming file plays once. With `--listen`, enter a local path per line on stdin during playback. The latest request supersedes unfinished work.
- Omit `--fade-ms` for a cut. Values from 300 to 1000 blend the last displayed frame and the prepared first frame. Video advances again after the blend. The two temporary BGRA textures cost 15.82 MiB on a 1080p output. The player keeps the shaders and constant buffer per device. A budget check reserves 32 MiB of headroom. A tight budget or allocation failure falls back to a cut.
- For MKV, the player launches a short-lived copy of itself to remux the compressed video into a unique temporary MP4. This isolates Windows MKV handles that accumulated during repeated imports. Allow free disk space for the video track. The slot removes its copy after playback or cancellation. A forced process kill can leave a temporary file. The importer times out after 60 seconds. Sources without usable sample durations or a compatible video track can fail.
- The reader tries H.264 and HEVC via Media Foundation, including compatible MKV streams. If hardware negotiation or first decode fails, it retries software NV12 with explicit upload. `--software` forces this path. Missing codecs and unsupported formats report `unsupported_media`. Actual support depends on the installed Windows codecs.
- WIC handles stills, including PNG, JPEG and BMP. A still holds for three seconds per CLI pass. GIF decoding streams frames with a 20 ms minimum delay and bounded restore storage. Each image canvas is limited to 32 MiB. Transparent pixels composite over black.
- The last confirmed video timestamp is used after device reset or a display change. Images reopen from the beginning. Recovery retries after 100, 250, 500 and 1000 ms. `--simulate-loss 10` injects a device reset at the tenth presented media frame. `--simulate-pressure` tests the cut path.

### Regression checks

Use PowerShell 7.2+, FFmpeg with libx264 and a new output directory. The second script samples a pixel from a temporary desktop preview on the raised Windows desktop. Keep the preview visible. The stress test also opens the generated MKV 20 times. The tests use the interactive GPU and run separately from CI.

```powershell
./rust/verify-phase1b.ps1 -ReportDirectory .codex-build/phase1b-run -Switches 60
./rust/verify-colors.ps1 -ReportDirectory .codex-build/phase1b-run
./rust/verify-preload.ps1 -Current "C:\Media\a.mp4" -Next "C:\Media\b.mp4"
```

On 20 December 2026 the Intel UHD laptop presented 940/940 4K60 HEVC frames over two passes and 423/423 4K30 H.264 frames after a 600 ms blend. The 36 blend draws brought the DXGI total to 1,399. A separate compositor run sampled 132 colors through two rewinds and a fade, including 27 mixed samples and no sampled black frames. Samples cannot exclude shorter glitches between observations.

Across 60 still-image switches, handles went from 512 at switch six to 505 at switch sixty. Committed memory ranged from 155.35 to 157.12 MiB after warm-up. A combined run of 20 still switches and 20 MKV switches ended with 560 handles versus 558 on the sixth MKV switch. Temporary video copies were cleaned up. Forced software, GIF playback, MKV, unsupported input, failed preload and simulated reset and display changes were exercised locally. The tests did not physically disconnect the display or reset the driver.

### Rebuilding the embedded shaders

From the repository root in a Windows SDK developer shell, run the following after editing the HLSL. Include both bytecode files with the source change.

```powershell
Push-Location rust/crates/turbo-render/src
fxc /T vs_4_0 /E vertex /O3 /Qstrip_debug /Qstrip_reflect /Fo vertex.cso fade.hlsl
fxc /T ps_4_0 /E pixel /O3 /Qstrip_debug /Qstrip_reflect /Fo pixel.cso fade.hlsl
Pop-Location
```
