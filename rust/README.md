# Phase 1A playback prototype

Run from the repository root on an interactive Windows x64 desktop with the MSVC toolchain and Media Foundation codecs installed.

```powershell
./scripts/verify-rust-environment.ps1 -Require Engine
Push-Location rust
cargo +1.85.0 check --workspace --locked
cargo build --release --workspace --locked
Pop-Location
./rust/target/release/turbo-player.exe "C:\Media\clip.mp4" --loops 2 --layout fit --gpu auto
```

The player temporarily covers the primary wallpaper. It plays silent local H.264 or HEVC MP4 video, then exits. Defaults are one pass, Fill and Auto. Choose 1–100 passes, fill/fit/stretch and auto/integrated or a hexadecimal adapter LUID from stderr. The adapter must own the primary output. Unsupported devices and desktop changes end the run. The player leaves the installed engine, IPC, startup and settings alone.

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

A separate H.264 trial setting low latency and two worker threads on the decoder produced 281.75 MiB private working set and 328.57 MiB commit. We kept the simpler reader setting. All eight original and optimized traces passed the timestamp, decode count and DXGI checks. Windows routed a desktop hit test to the Explorer list containing 33 icons while playback was active. Physical clicks and legacy WorkerW still need testing.

A second optimized H.264 run presented all 846 frames at 30 fps with 281.39 MiB private working set. Separate 4K60 HEVC repeats presented 940 of 940 frames on each build. The initial dropped frames did not recur.

A local apitrace capture of the optimized 4K H.264 player recorded 423 decoder starts, 423 video processor blits and 423 presents. No Map or resource copy calls appeared on the captured path. The tracer warned about unsupported ID3D11VideoDevice1 queries, so this evidence cannot exclude driver-internal copies.
