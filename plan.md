# Wallpaper Turbo — Rust migration plan

**21 December 2026 · Branch `rustyturbo` · Phase 0–2 complete · Phase 3–4 remaining validation on hold · Phase 5 comparison complete**

Move Windows wallpaper playback from .NET 8 and LibVLC to a native Rust engine while keeping existing libraries, settings and startup behavior intact. Keep WPF operational until the Rust engine proves itself. Then choose the replacement for Minimal using two measured prototypes.

The first engineering decision is whether the native engine can play the user's own videos smoothly, recover from failures and reduce resource use on the same PC. A smaller installer alone does not answer that question.

## Roadmap

| Phase | Deliverable | Evidence required to advance |
|---|---|---|
| [0](#phase-0--baseline-and-contracts) | Baselines and migration contracts | 26 paired playback runs, v1 transcripts and verified toolchain |
| [1A](#phase-1a--single-monitor-playback) | Standalone native video prototype | Hardware-decoded 4K60 source behind icons with measured frame pacing |
| [1B](#phase-1b--transitions-fallback-and-recovery) | Resilient media pipeline | Crossfade, software fallback and recovery under faults |
| [2](#phase-2--wpf-bridge-and-supervisor) | Optional Rust engine under WPF | Same commands and safe unattended rollback |
| [3](#phase-3--parity-and-reliability) | Playback, power and display parity | Fixture matrix, trace evidence, 1,000 swaps and 24-hour soak |
| [4](#phase-4--hybrid-release-candidate) | Minimal-only hybrid release candidate | Upgrades preserve data and both engines remain usable |
| [5](#phase-5--frontend-comparison) | Direct2D and Tauri prototypes | Written decision based on matched measurements |
| [6](#phase-6--native-engine-and-replacement-ui) | Replacement UI and independent Rust runtime | Legacy components removed after upgrade and recovery validation |
| [7](#phase-7--distribution-and-release) | Reproducible distribution | Signed package, verified upgrades and published methodology |

Each phase depends on the preceding exit checks. The proposed hybrid and final version labels, **v2.5** and **v3.0**, remain provisional. There is no fixed release date. Shipping requires a separate release request.

## Product boundaries

- Build an original Wallpaper Turbo experience. Use published Windows APIs, our own design and measurements. Do not copy another application's code, assets or interface.
- Keep Minimal as the sole long-term layout. Retain useful diagnostics, hardware preferences, power rules and Solid, Mica, Acrylic and Glass (HyperGlass) choices. Migrate existing Techie users without resetting unrelated preferences.
- Preserve stable wallpaper IDs, imported media, thumbnails, history, audio preferences and update trust through every upgrade. Closing the UI must leave the intended wallpaper running.
- Keep taskbar customization, desktop widgets, launchers and other shell extensions outside the core migration. Reconsider them separately after the engine ships.

## Phase 0 — Baseline and contracts

The [Phase 0 commit](https://github.com/COSMO-ARNAB/Wallpaper-Turbo/commit/bbc70ed64fcb0e3ddcbba27e17c16cc586e3e8bf) records the starting point. Use the [runbook](docs/rust-migration/BASELINE.md) and [paired measurements](docs/rust-migration/measurements.csv) for subsequent comparisons.

- [x] Verify Rust 1.100.1, Cargo, rustfmt, Clippy, x64 MSVC, the Windows SDK, PowerShell 7 and FFprobe. Compile, link and run a Rust executable.
- [x] Freeze the [process design](docs/rust-migration/LLD.md), [IPC and data contract](docs/rust-migration/COMPATIBILITY.md) and [rendering design](docs/rust-migration/RENDERING.md).
- [x] Test installed 2.1.0 and Release 2.1.5 in Minimal against the same 13 local videos. Verify all ten IPC commands, UI adoption, shutdown and three launches per build. Run 90 targeted Release tests.
- [ ] Carry two evidence gaps into Phase 3. Capture foreground-to-last-present timing in exclusive fullscreen and test real AC/DC changes on a laptop. Neither blocks the standalone renderer prototype.

| Measured on the same laptop | Installed 2.1.0 | Release 2.1.5 |
|---|---:|---:|
| Fixtures completed | 13/13 | 13/13 |
| Active playback observations | 1,205 | 1,205 |
| Equal-weighted samples for pooled medians (first 90 per fixture) | 1,170 | 1,170 |
| Median private working set | 711.57 MiB | 710.85 MiB |
| Median machine CPU | 0.474% | 0.648% |
| Median GPU 3D | 4.593% | 4.672% |
| Median GPU video decode | 12.567% | 12.376% |
| Median covered working set | 699.37 MiB | 704.27 MiB |
| Median covered GPU 3D | 2.025% | 2.039% |
| Maximum covered GPU video decode | 0% | 0% |
| UI close to exit | 318 ms | 322 ms |

The laptop decoded 4K sources on a 1080p 144 Hz Intel UHD output. It also has an RTX 4050 and a virtual display adapter. Native 4K output remains a separate test. The builds ran hours apart. Installed swap readiness varied from 395 to 1,081 ms on a later retest. Interleave future comparisons before attributing timing differences to code.

## Target architecture

During the bridge, the UI controls playback over the existing named pipe. A temporary supervisor owns process restarts. Exactly one playback engine may own the desktop in a user session.

```text
WPF Minimal ── launch / stop ──► turbo-supervisor.exe
    │                                    │
    │ v1 pipe                     waits on handles
    ▼                                    ▼
active engine ◄──── turbo-daemon.exe OR WallpaperTurbo.AppRunner.exe
    │
    └── active_state.json ──► UI adoption and readiness
```

Create the workspace incrementally under `rust/`. Keep existing C# projects under `src/` during the bridge. Build only the components needed for the current phase.

| Component | Responsibility | First needed |
|---|---|---|
| `turbo-win` | Desktop hosting, monitor geometry, OS events and session state | 1A |
| `turbo-render` | D3D11 device, swapchains, video processing and transitions | 1A |
| `turbo-media` | Media Foundation readers, WIC, source timestamps and WASAPI | 1A |
| `turbo-telemetry` | Bounded diagnostics, timing and resource counters | 1A |
| `turbo-protocol` | Legacy commands, launch arguments and persistence schemas | 2 |
| `turbo-daemon` | Playback state, pipe server, desktop recovery and power decisions | 2 |
| `turbo-supervisor` | Temporary process ownership and rollback | 2–4, retained through comparison |
| `turbo-bench` | Automated transition, soak and trace measurements | 3 |
| `ui-prototypes/` | Isolated frontend experiments | 5 |
| `turbo-updater` | Trusted update verification, installation and recovery | 6 |

Keep protocol types and policy logic independent of HWNDs and GPU handles. Isolate unsafe Win32 and COM calls at the platform boundaries. The daemon coordinates the pipeline. Media borrows the renderer's device manager. The renderer never depends on the media reader. Keep the supervisor independent of media and graphics libraries.

## Phase 1A — Single-monitor playback

[Build instructions and measured results](rust/README.md) cover the local prototype. A D3D11 trace covered 423 H.264 frames. Explorer selected and deselected an icon during automated mouse input. A hidden Win32 fixture verified legacy WorkerW discovery and cleanup. A physical click and a live legacy Explorer session remain unconfirmed. The Windows workflow runs on pushes that change Rust code.

**First deliverable:** a standalone CLI that plays a selected local MP4 behind desktop icons and exits cleanly. Leave the installed application, startup registration, user data and update path unchanged.

1. [x] Run [the environment check](scripts/verify-rust-environment.ps1) with `-Require Engine`. Create the x64 MSVC workspace, lock dependencies and add format, Clippy, test and Release build checks. Run `cargo +1.85.0 check --workspace --locked` locally and in CI to verify the engine minimum. Scope Windows bindings to required features.
2. [x] Implement a hidden top-level HWND for shell, display and power broadcasts. Detect the actual Progman/WorkerW hierarchy. Support raised and legacy desktops, per-monitor DPI, correct parenting, icon clicks and no focus theft.
3. [x] Enumerate real adapters and display paths. Reject virtual and software adapters, including MuMuPlayer. Verify output ownership and hardware decode for the source. Honor Integrated, Auto and explicit GPU choices. Revalidate stale adapter IDs.
4. [x] Create the D3D11 device and Media Foundation DXGI manager. Decode supported H.264 and HEVC to GPU-backed NV12 surfaces. Convert and scale with the video processor into a flip-discard swapchain. Test Fill, Fit and Stretch.
5. [x] Present on media timestamps. Keep the last valid image across loop boundaries. Instrument first visible frame, decoded samples, presents, CPU readbacks, GPU activity, memory and dropped frames.

**Exit check:** play the 1080p25, 4K30 H.264, 4K30 HEVC and 4K60 HEVC cases through a loop. Confirm a 30 fps source produces about 30 new presents per second on the 144 Hz panel. Verify GPU surfaces and no CPU frame readback by tracing. Confirm icons work and shutdown leaves no orphan window. Record unsupported hardware explicitly.

## Phase 1B — Transitions, fallback and recovery

The [standalone prototype](rust/README.md) supports live requests via `--listen` and a prepared switch via `--next`. The [hardware suite](rust/verify-phase1b.ps1) and [compositor check](rust/verify-colors.ps1) cover Phase 1B. The player import table was checked locally. Repeat the import check on the daemon when it exists.

- [x] Keep slot A visible while slot B opens and decodes its first frame. Cancel outdated requests. A failed incoming file leaves A playing.
- [x] Allocate two output-sized BGRA textures only during a transition. Blend with HLSL over configurable 300–1,000 ms. Compile the shader offline to .cso and embed its bytecode. Verify the prototype has no d3dcompiler import. Budget about 15.82 MiB at 1080p or 63.28 MiB at 4K for those textures alone. Include decoder surfaces and output buffers in the full budget. Use a prepared direct cut under pressure.
- [x] Implement hardware MF, software MF with explicit upload, then a typed unsupported-media result. Add WIC static images and bounded GIF decoding. Test missing codecs, MKV imports, malformed files and unsupported profiles.
- [x] Recover from device removal, driver resets and changed output geometry. Rebuild resources from confirmed state and resume near the saved position.

**Exit check:** capture controlled transitions and loop boundaries to detect black frames. Test rapid switching, forced software decode, failed preload and simulated device loss. Verify old readers, textures and handles return to a steady range after warm-up.

## Phase 2 — WPF bridge and supervisor

The [v1 dispatcher](rust/crates/turbo-protocol/src/lib.rs) passed [transcript replay](rust/crates/turbo-protocol/tests/replay.rs) against both Phase 0 captures, and the [bridge crate](rust/crates/turbo-bridge/Cargo.toml) (`turbo-daemon.exe` 0.53 MiB, `turbo-supervisor.exe` 0.38 MiB) passed [isolated end-to-end verification](rust/verify-bridge.ps1) with `-Heartbeat`, WPF adoption (`ReopenIsolatedBridge`), and zero `d3dcompiler` imports.

- [x] Verify turbo-daemon.exe has no d3dcompiler import when built.

1. [x] Replay v1 transcripts against both engines. Preserve `ping`, `is-ready`, `swap`, `pause`, `play`, `mem`, `layout`, `pause-mode`, `mute` and `ui-pid`. Preserve enum values and error text. Keep `mem` as a trim command. Add separate capability and telemetry requests.
2. [x] Keep per-launch pipe names, the 150 ms connection limit, 1,500 ms response limit, 10 s first-frame budget and 60 s heartbeat. Check indexed readiness and `active_state.json` together. Handle the existing five- and ten-minute freshness rules separately.
3. [x] Put engine choice behind an opt-in WPF service setting. Validate PID, executable path, pipe, index and first frame before reconnecting. Preserve the old launch path as a rollback option.
4. [x] Implement the zero-polling supervisor using process handles, events and one-shot deadlines. Follow the real detached child. Preserve engine and UI mutexes. Target ≤2 MiB private working set after warm-up.
5. [x] Disarm WPF's visibility watchdog and pending relaunch callbacks before supervised playback. The daemon repairs windows. The supervisor alone restarts processes. WPF remains the settings writer.

| Failure or action | Required outcome |
|---|---|
| Rust misses readiness or cannot decode the requested file | Verify shutdown and mutex release, then resolve the wallpaper ID and start LibVLC |
| Unexpected Rust exit | Retry once, then roll back after two failures within 60 s |
| Stop, update, uninstall or intentional power shutdown | Disarm automatic restart first |
| Old process cannot be confirmed stopped | Block the second engine and report the fault |
| Legacy fallback also fails | Keep a static desktop, record the reason and stop retrying |

**Exit check:** with WPF closed, inject a crash and repeated failures. Verify exactly one engine, retained mute and layout, correct adoption after reopening, no restart after intentional stop and no runaway retries.

## Phase 3 — Parity and reliability

Phase 3 slices 1–4 implemented the entire Phase 3 engine & reliability feature set: 5-reason pause policy (`turbo-protocol::policy`), acknowledged power-policy handoff (`power-policy` / `ack: power-policy`), event-driven Win32 watchdog (`SetWinEventHook`, `WTSRegisterSessionNotification`, `WM_POWERBROADCAST`, `SHQueryUserNotificationState`, `DWMWA_CLOAKED`/`DWMWA_EXTENDED_FRAME_BOUNDS`), supervisor unattended battery gating, multi-monitor arrangements (`turbo-protocol::display`, `MultiHost`, per-monitor swapchains & obscuration, `arrangement` extension), shared-mode WASAPI audio (`turbo-media::audio::AudioEngine`, `volume`, `audio-auto-mute`, audio-clock video pacing, endpoint switching, concurrent-session auto-mute), reusable hardware HEVC `IMFTransform` (eliminating the Store HEVC MFT semaphore handle leak), DXGI VRAM telemetry, `turbo-bench`, `scripts/verify-phase3.ps1`, and `-Baseline Rust` support in `scripts/bench-baseline.ps1`. Automated live checks passed on Windows 11 Build 26320: pause-latency 5/5 (`73.5 ms` median / `88.5 ms` max, `0 FPS`, `0 decode`), `TaskbarCreated` Explorer recovery 3/3 (`218–284 ms`, `0` orphan HWNDs), 1,000 mixed swaps (`38.4 ms` median, `-0.589` handles/100, `-0.147` GUI/100, `-1.342` MiB VRAM/100, `0.723 MiB` max supervisor), 30 s soak 4/4, and 13/13 local fixtures (`111 ms` median ready, exact 25/30/60 fps pacing, `194.4 MiB` on 4K60 HEVC, `471.1 MiB` median WS vs `~711 MiB` in C#). Remaining Phase 3 gates are physical/long-duration runs: physical AC/DC laptop transitions, lock → unplug → unlock, sleep/wake, multi-monitor/Win10/native-4K hardware, the full 90-sample-per-fixture clean Rust baseline sweep, and the 24-hour soak.

- [ ] Transfer power policy from WPF's PowerManagementService to the daemon only after it acknowledges ownership. Preserve AC/DC semantics. Track manual pause, visibility, battery, lock and suspend independently. Keep legacy gating available during rollback. *(Core implementation + unit/bridge tests done; physical AC/DC laptop test pending.)*
- [ ] Handle foreground, minimize, coverage and session events. Preserve Focused, Maximized and None, the UI exclusion PID and three-second grace. Test lock → unplug → unlock, Explorer restart and sleep/wake. Do not rely on flip-model occlusion status. *(Event-driven watchdog, live pause-latency 5/5 `< 250 ms` (`73.5 ms` median / `88.5 ms` max, `0 FPS`, `0 decode`), and live `TaskbarCreated` Explorer recovery 3/3 (`218–284 ms`, `0` orphan HWNDs) verified; physical lock/unplug/unlock, sleep/wake, and exclusive-fullscreen ETW trace pending.)*
- [ ] Support per-monitor, duplicate and span arrangements separately from wallpaper fit. Test negative coordinates, mixed refresh rates, portrait, hot-plug, DPI changes and multiple GPUs. Validate Windows 10 and current Windows 11 shell layouts. *(Core `MultiHost`, per-monitor swapchains, `Span` source cropping, per-monitor obscuration, `arrangement` IPC, and unit/bridge tests done; multi-monitor hardware, DPI/hot-plug, and Windows 10 shell validation pending.)*
- [ ] Implement WASAPI audio, mute and volume, endpoint switching, audio clock sync and concurrent-audio policy. Verify mute persists through swaps and rollback. *(Shared-mode WASAPI `AudioEngine`, `volume`/`audio-auto-mute` extensions, `IAudioClock` pacing, `IAudioSessionManager2` auto-mute, endpoint hot-switch handling, and mute/volume persistence verified in unit & bridge tests; physical headset hot-swap validation pending.)*
- [ ] Repeat the [baseline procedure](docs/rust-migration/BASELINE.md) for all 13 sources. Extend the collector to recognize Rust and account for supervisor memory separately. Test native 4K output on suitable hardware. *(`bench-baseline.ps1 -Baseline Rust` implemented with separate supervisor accounting, and sandboxed 13/13 compatibility/telemetry pass verified (`111 ms` median ready, exact 25/30/60 fps pacing, `471.1 MiB` median WS, `0.77 MiB` max supervisor); clean full 90-sample/fixture sweep without 2.1.0 running and native 4K output hardware test pending.)*
- [ ] Run 1,000 mixed swaps and sample private memory, commit, handles and VRAM every 50 swaps. Run a 24-hour soak including session changes, display changes and Explorer restarts. *(1,000 mixed swaps — 4K H.264/HEVC, 1080p H.264, 1080p PNG, animated GIF — PASSED in 44.8 s with `-0.589` handles/100, `-0.147` GUI/100, `-1.342` MiB VRAM/100, `0.723 MiB` max supervisor, plus 30 s automated soak 4/4; full 24-hour soak via `verify-phase3.ps1 -SoakSeconds 86400` pending.)*

**Exit check:** no progressive resource growth, crashes, orphan windows or duplicate playback. Verify foreground activation to last present under 250 ms, zero steady presents and zero decoder activity while covered. Capture event traces and real battery transitions. Record any hardware gaps before claiming parity.

## Phase 4 — Hybrid release candidate

The local candidate uses Minimal only. Playback exposes the optional Rust engine, volume, auto-mute and monitor arrangement. Performance reports the active engine, resource usage, uptime and displays. AppRunner remains the default while hardware and endurance checks are open.

The self-contained x64 publish is 461.33 MiB across 432 files. AppRunner and external LibVLC account for 272.99 MiB. The daemon and supervisor together account for 1.08 MiB. These are uncompressed payload sizes before signing and installation. [Payload verification](scripts/verify-phase4.ps1) uses a disposable Inno product and skips registration and UI launch.

- [x] Remove Techie after migrating its useful controls and telemetry into Minimal. Map legacy layout selections to Minimal, preserve appearance preferences and test an empty library after deleting the last wallpaper.
- [x] Package WPF, the C# updater, supervisor, Rust daemon and legacy fallback together. Keep existing startup registration and Inno AppId. Update process discovery, GPU registry paths, shutdown, signing and installer checks.
- [x] Verify the production Inno script compiles and rejects an incomplete publish. Compare all 432 files after clean deployment and upgrades over v2.1.0 and v2.1.5 copies. Verify the test uninstaller removes each payload.
- [ ] Test clean installation, upgrades from both baselines, failed updates, rollback and uninstall in disposable environments. Verify manifests, stable IDs, history, thumbnails, settings and user media survive.

**Exit check:** repeat unattended recovery with the installed package. Confirm the UI exits within two seconds, the desktop remains live and the updater can replace files safely. Report the size of the entire hybrid install, including fallback costs.

## Phase 5 — Frontend comparison

- [x] Isolate the [frontend prototypes](ui-prototypes/README.md) from the engine workspace. Implement a shared 52-thumbnail input, four-column grid, still preview, keyboard selection and session-only title control in both candidates.
- [x] Generate the shared 52-frame fixture set and launch both release candidates against an isolated preview host.
- [x] Compare live preview, playback and layout settings, accessibility and all four backdrops. Native UI Automation failed the accessibility comparison.
- [x] Publish [measurements and decision](docs/rust-migration/FRONTEND.md). Choose native Direct2D for Phase 6 and keep WPF available.

Build the same Minimal library grid, preview and settings in native Direct2D/DirectWrite and Tauri v2. Use the same daemon, 50+ thumbnails and display conditions. Keep prototype workspaces outside engine Cargo flag inheritance. Evaluate windows-rs 0.101.0 focused crates. `windows-canvas` and `windows-window` require Rust 1.95+, while `windows-text` requires 1.85.

Compare startup to first interactive frame, complete process-tree memory, exit behavior, installer size including WebView2 delivery, keyboard access, screen-reader support, scrolling, DPI, resize quality and maintenance effort. Test Solid, Mica, Acrylic and GPU-direct HyperGlass without the WPF CPU readback path.

**Exit check:** publish the matched results and a written decision. Choose the frontend only after reviewing performance, usability and maintenance tradeoffs. Retain the working WPF bridge throughout this comparison.

## Pre-Phase 6 review follow-up

21 December 2026 · Implementation updated locally. Phase 3 and 4 execution remains on hold. Earlier benchmark values describe earlier builds. Repeat the relevant measurements before treating them as current.

- [x] Share the Phase 1B decoder workers, isolated MKV import and offline GPU shaders with the daemon. Preserve the active wallpaper on failed preload. Apply GPU preference and check the output owner and decoder profile. Compare HEVC input media types before reuse.
- [x] Add per-display wallpaper choices in Settings, independent silent playback clocks, monitor-scoped zoom checks, window lifecycle notifications and shell Z-order protection.
- [x] Add event-driven power gating to supervised legacy fallback. Pair restart notifications, validate readiness on import, expose Rust diagnostics, read validated telemetry and report installer shutdown failures.
- [x] Pin release Rust, enforce frontend Clippy, lock the glass build and keep preview commands off the UI thread. Use Solid as the default backdrop.
- [ ] After the hold lifts, verify failures and recovery on real hardware, battery fallback, display changes, per-monitor assignments, HEVC format switches, PTS pacing, swap stress and memory, telemetry, WPF settings and update/uninstall. Keep the existing physical and long-duration gates open.

## Phase 6 — Native engine and replacement UI

- [ ] Gate native UI expansion on accessible controls, keyboard traversal, Narrator and mixed-DPI checks. Keep Tauri as a fallback if the native controls fail.
- [ ] Complete Minimal in the chosen frontend. Restore import, library, history, preview, settings, display selection, GPU selection and power controls. Introduce versioned JSON IPC only if richer state needs it. Keep v1 adoption through the transition.
- [ ] Add tray controls and move logon startup to the daemon. Verify native process recovery independently before retiring the supervisor. Keep unsupported-media fallback optional and isolated.
- [ ] Port the updater. Preserve BOM-safe parsing, publisher signature verification, installer hash and size checks, safe staging and rollback. Verify upgrades from the hybrid release before removing WPF, .NET and bundled LibVLC.
- [ ] Compare release optimization profiles using size and frame pacing. Test static CRT settings on executables separately from HyperGlass. Repeat Phase 3 stress tests on the final package.

**Exit check:** target a daemon ≤3 MiB and core installer ≤5 MiB. Verify no required .NET runtime, no resident UI helpers after close, no user data loss and reliable recovery with the legacy stack absent. Disclose optional downloads and system prerequisites.

## Phase 7 — Distribution and release

1. [ ] Reproduce the Release build in CI and locally. Run the full test suite and compare the final build against both Phase 0 baselines with matching workloads.
2. [ ] Follow the [publishing guide](docs/PUBLISHING_GUIDE.md). Confirm the version and obtain approval for that version's What's New preview before implementation and packaging.
3. [ ] Build and verify the signed installer, matching update manifest, portable ZIP and checksums. Exercise clean install, upgrade, rollback and removal. Validate the proposed winget package separately.
4. [ ] After an explicit release request, tag the approved version, publish the matched assets and verify the downloaded installer and manifest. Publish the benchmark method, results and remaining limitations.

**Completion:** existing users can upgrade without rebuilding their libraries. New users can install, apply a wallpaper, close the UI and recover after a Windows shell restart. Release claims are backed by reproducible measurements.
