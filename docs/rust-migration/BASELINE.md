# Phase 0 baseline runbook

Use 64-bit PowerShell 7.2+ on Windows. Run from the repository root. Default and inventory modes only observe the machine. Sweep mode temporarily changes live playback.

```powershell
./scripts/verify-rust-environment.ps1
./scripts/bench-baseline.ps1 -InventoryOnly
./scripts/bench-baseline.ps1 -Baseline Installed -Samples 30 -OutputPath "$env:TEMP/wt-installed-01.json"
```

The verifier's default exit code covers PowerShell, Windows process counters and FFprobe on PATH. GPU counters are optional for passive collection but required for the sweep. The Build row checks for .NET SDK 8 to prepare repository binaries. Add `-Json` for machine-readable results. Exit 1 means a required check failed.

```powershell
./scripts/verify-rust-environment.ps1 -Require Engine
./scripts/verify-rust-environment.ps1 -Require Frontend
```

Engine adds x64 MSVC tools, Windows SDK, rustc ≥1.85 with x86_64-pc-windows-msvc standard library, cargo, rustfmt and Clippy. Frontend adds the Rust 1.95 floor for the focused crates. This is a prerequisite check, not a compile or link test. Install stable x64 MSVC through [rustup](https://rustup.rs/) if needed. If already installed expose the Cargo bin folder on PATH, normally `%USERPROFILE%\.cargo\bin` or `%CARGO_HOME%\bin`. Open a new shell. For a rustup-managed installation:

```powershell
rustup toolchain install stable-x86_64-pc-windows-msvc --profile default
rustup component add clippy rustfmt --toolchain stable-x86_64-pc-windows-msvc
rustup show active-toolchain
```

## Required fixture matrix

Use Minimal for both installed 2.1.0 and repository 2.1.5 Release. The collector identifies media by the first 16 hex digits of SHA-256 and probes the first video stream. These local IDs are for regression matching only. Do not commit user media, filenames or absolute paths.

| Source | Count per version |
|---|---:|
| H.264 1920×1080 25 fps | 1 |
| H.264 3840×2160 30 fps | 9 |
| HEVC 3840×2160 30 fps | 2 |
| HEVC 3840×2160 60 fps | 1 |

**26 distinct playback results are mandatory.** Inventory verifies membership only. No benchmark counts unless the intended fixture reaches a visible frame and plays through a loop. The current screen exercises 4K decode at 1080p output. Native 4K, mixed adapters, portrait, multiple displays and legacy Explorer need separate test systems.

1. Record revision, binary hashes, power source, driver versions, active display, acceleration, GPU preference and pause settings. Keep conditions fixed between runs. Use nonmaximized controls to avoid unintended pauses.
2. Run one build at a time. Match both UI and engine to the intended build. The repository collector requires an AppRunner under the checkout. Confirm the binary comes from a fresh Release build. Never reuse installed 2.1.0 or old bin outputs as 2.1.5.
3. For passive measurement select a fixture in Minimal. Let playback stabilize, confirm motion and loop, then collect a distinct file for each fixture. Repeat for the second version with `-Baseline Repository`. The script reads the active index, accounts for bundled entries and checks title, PID, version, readiness and heartbeat. Each JSON file represents only its activeKey. Keep a separate pass/fail and reason for each key. Do not overwrite earlier runs.
4. Compare matching keys and conditions. Collect idle, UI-open, UI-closed, fullscreen and battery scenarios separately. Use at least 30 samples per steady case, repeat three times and report median and p95. One second separates calls, plus collection time. Use actual UTC timestamps. Do not call mem. Include a window long enough to observe the legacy 60 s trim.

## Automated playback sweep

Start only the intended AppRunner using the normal muted, pause-on-maximized profile. Close the UI and leave the 13-item library unchanged. Use a fresh directory for each build. Run these commands separately, switching binaries in between.

```powershell
./scripts/bench-baseline.ps1 -Baseline Installed -SweepDirectory .codex-build/first/Installed
./scripts/bench-baseline.ps1 -Baseline Repository -SweepDirectory .codex-build/first/Repository
```

Each sweep sets pause-mode None temporarily, swaps by one-based manifest index, checks the indexed first frame and waits four seconds. It then takes three consecutive 30-sample windows with at least one second between observations. Long clips get extra samples to cover duration plus four seconds. These windows share one process and one media load. Readiness includes IPC and polling overhead. CPU is the process CPU-time delta divided by elapsed time and logical processor count. GPU readings are the busiest matching counter per PID and engine type.

Interrupted runs retain completed files. Use e.g. `-Indices (7..13)` for missing entries. If the original process survives, cleanup attempts to restore the initial index and Maximized mode. A competing swap invalidates that run. Confirm the current wallpaper after interruptions.

## Evidence limits

The collector records private working set and private committed bytes, handles, normalized CPU and the busiest matching per-process GPU engine for 3D and VideoDecode. Missing GPU data stays null. Directory bytes cover the engine folder, which can differ from packaged size. Installer bytes require a setup manifest matching the version and file hash. A missing UI sample means no UI was observed. Reported playing is state-file metadata.

Separate trace work remains for cold process start to first displayed frame, close request to UI process-tree exit (target ≤2 s), and foreground event to last present (<250 ms). Align event timestamps on one clock. Verify zero steady presents and decode independently with presentation and GPU traces. Check CPU readback in the hardware path and visible flash with controlled video frames. Test 1,000 swaps with private bytes, handles and VRAM sampled every 50 swaps after warm-up. Investigate sustained growth. Run 24 hours including lock, resume and Explorer recovery. These are later parity gates, beyond what passive snapshots prove.

## Measured baseline on 20 December 2026

Phase 0 checks passed for all 26 playback runs, 90 targeted Release tests and 18 Git ignore cases. The Rust workspace keeps Cargo build outputs local while allowing source files under src/bin and package manifests under ui-prototypes. Event-level fullscreen timing and physical battery testing remain open.

Both C# builds completed all 13 fixtures. [Paired results](measurements.csv) identify each source by hash prefix. Each swap reached the requested first frame within 10 seconds. All 2,410 samples showed video decode activity, including at least nine samples per run beyond the nominal duration. That supports continued playback across the loop boundary. It cannot exclude a brief flash, a repeated frame or a dropped frame.

The test host ran Windows 11 build 26320 on AC power with an i5-13450HX and a 1920×1080 144 Hz Intel UHD output (driver 32.0.101.7088). An RTX 4050 and a virtual adapter were enumerated. Both runs used Minimal, muted audio, hardware acceleration enabled and Integrated preference. The UI was closed. The sweep suppressed automatic pausing. The initial installed run for fixture 7 was discarded when the UI changed the selection. Its replacement completed in full.

| Metric | 2.1.0 median | p95 | 2.1.5 median | p95 |
|---|---:|---:|---:|---:|
| Private working set, MiB | 711.574 | 909.645 | 710.848 | 914.520 |
| Private commit, MiB | 769.646 | 988.133 | 766.684 | 990.301 |
| Machine CPU, % | 0.474 | 1.047 | 0.648 | 1.749 |
| GPU 3D, % | 4.593 | 8.744 | 4.672 | 8.755 |
| GPU decode, % | 12.567 | 15.556 | 12.376 | 16.337 |
| Handles | 739 | 789 | 728 | 777 |
| Swap to indexed ready, ms | 417 | 839 | 1,075 | 1,289 |

Use the first 90 observations per fixture for equal weighting (1,170 per version). Include all 125 samples of the two-minute fixture in the decode continuity check. The p95 uses nearest rank. Swap statistics use 13 observations per version, so p95 is the maximum. The runs were hours apart on a shared desktop. Treat the CPU and latency differences as observations under different system load.

A later 13-swap control on installed 2.1.0 measured 764 ms median and 1,081 ms p95 with four seconds between swaps. The first six took 1,040–1,081 ms and the final two took under 400 ms. The same build can show both timing ranges. Repeat with interleaved builds and matched load before attributing a regression. Two incomplete control attempts were excluded after a state-file race and a pipe timeout. The collector now waits for both indexed IPC readiness and the state file.

### Build identity

The repository build used revision `51b8782`, Release win-x64, self-contained single file, native self-extraction, ReadyToRun and external LibVLC with a regenerated plugin cache. The installed directory contained 489,021,854 bytes and the fresh publish directory contained 482,651,149 bytes. These folders have different contents. The verified 2.1.0 installer was 133,327,424 bytes. No 2.1.5 installer was built.

| AppRunner | SHA-256 |
|---|---|
| Installed 2.1.0 | `129C8A0FE85D5700268DC4F1A192F74B80184B82D0B76E2DA71E12931F48648F` |
| Repository 2.1.5 | `A86EE0DC7ACBDF0E3A8159AA2159D75EBAB6105B86C8733FA5A19F2120D62C42` |

### Control measurements

Use fixture 11 for controls. Start the engine directly with the normal muted profile and a fresh pipe. Time process launch to matching first-frame state and verify indexed readiness. Each UI then adopts the corresponding process in its own test. Disable the update check during that test, restore prior settings afterward and time CloseMainWindow to confirmed process exit. These are process restarts with warm caches possible.

| Observation | Installed 2.1.0 | Repository 2.1.5 |
|---|---:|---:|
| Engine readiness, three launches (ms) | 6433, 1536, 1370 | 2251, 1490, 1642 |
| Successful UI adoption | Yes | Yes |
| UI private working set, median of 90 observations (MiB) | 169.46 | 169.98 |
| UI close to process exit (ms) | 318 | 322 |
| Maximized watcher enabled to freeze log, three trials (ms) | 181, 251, 210 | 104, 178, 150 |
| Covered video decode, maximum of 90 observations (%) | 0 | 0 |
| Covered 3D engine, median (%) | 2.025 | 2.039 |
| Covered private working set, median (MiB) | 699.37 | 704.27 |

The coverage control re-enabled Maximized while another window covered the desktop. Measure to the pipeline freeze log, with an 8 ms requested poll interval. One installed trial took 251 ms. This proxy cannot certify the foreground-to-last-present target or zero FPS during exclusive fullscreen. Check those separately with an event trace. A physical battery discharge run was unavailable on AC. UI-open measurements followed a separate mem command, so use the UI process alone for that comparison.
