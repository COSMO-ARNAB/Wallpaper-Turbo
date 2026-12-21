# Wallpaper Turbo migration design

Phase 0 freezes two Minimal baselines and the behavior the Rust engine must preserve. Installed 2.1.0 and a Release build from repository 2.1.5 each owe 13 playback results. See [measurement and setup](BASELINE.md), [wire and state contracts](COMPATIBILITY.md) and [rendering and power](RENDERING.md). Treat sizes and latencies as targets until measured.

## Phase 1B standalone preload design

The standalone CLI owns confirmed path, timestamp, remaining passes and pending replacement. The window thread owns presentation and the protected D3D11 device. Two reusable workers each own an MTA and at most one open reader. A worker retains the current sample while preparing the next one. Only the texture lease crosses threads. Live input replaces the pending path, discards stale results and keeps the active source until a replacement can present. Keep cancellation bounded by one active and one preparing decoder. No WPF state or IPC changes.

The media layer tries GPU Media Foundation first, then a software reader with explicit NV12 upload. WIC stills use one BGRA upload. GIF playback composites one frame at a time with bounded dimensions and disposal storage. Unsupported sources return a distinct error. The renderer scales both endpoints on the GPU, retaining two output-sized BGRA textures only for the blend. Embedded shader bytecode keeps compilation out of playback. Allocation pressure permits a prepared cut.

On display or device invalidation release the worker, renderer and host before recreating them. Retry from confirmed state with a finite budget. Test failure and reset paths through the CLI, compare desktop frames across loops and cuts, and check resource counts after warm-up.

### MKV import isolation

Repeated Windows MKV source creation retained two process handles per open on the test host, even with explicit shutdown. For MKV only, a short-lived mode of the same executable copies the compressed video stream into a unique temporary MP4 with Media Foundation. It exits before playback. The slot owns the temporary file through reader teardown and removes it on drop. The original file stays intact. Unsupported streams fail before switching. The CLI is silent, so the temporary copy omits audio. The parent owns cancellation and limits import time. No persistent service or external codec tool is required.

## Phase 6 native accessibility slice

Start in the isolated native shell. The existing view owns selection, focused control, scroll offset and settings. Give each tile a named Win32 radio button inside a `BS_GROUPBOX` group container (`Wallpaper library`) and each action a named push button. Move `WS_TABSTOP` with the selected radio button so the grid exposes one semantic Tab stop while preserving native UI Automation roles, selection state, focus notifications and activation. Direct2D continues drawing the controls, a subtle scroll indicator and a separate keyboard focus ring above the child windows. Batch child bounds updates per parent with `DeferWindowPos` only when layout or scroll state changes, enforce a 760 × 520 DIP minimum client size via `WM_GETMINMAXINFO` and apply OS-suggested rects on `WM_DPICHANGED`. Keep the window hierarchy on one UI thread and let the parent destroy its children.

The grid is one Tab stop. Arrows, Home and End navigate tiles, Tab and Shift+Tab traverse the grid and visible actions, and Enter or Space activates the focused control. Keep S, P, F and Escape. Route keyboard, click and accessibility actions into the same view state, deferring edge-tile focus scrolling while the mouse button is held so partial-tile clicks do not cancel. Focus must scroll a tile into view even when it has no caption. Verify with the local fixture-only shell and UI Automation before extending the production UI. WPF, daemon ownership and startup stay unchanged.

## Phase 5 frontend comparison

Keep both candidates under a separate ui-prototypes workspace. The first slice compares a four-column library with a selected still, scrolling and a local settings panel. A shared crate reads a fixed set of 52 JPEGs, four time offsets for each of the 13 Phase 0 videos. Use opaque numbered labels and identical ordering. Generate files locally outside Git. Never expose source paths to WebView2. Native owns HWND events, DirectWrite and Direct2D drawing. Tauri owns a local webview with one read-only command for fixture data. Neither shell writes production settings or starts an engine.

For live comparisons the sandbox daemon can parent a 640 × 360 render surface to its own offscreen control window. Both shells use DWM thumbnails of that HWND and the same isolated v1 pipe. Only allow numbered fixture swaps and playback commands. Never write production settings. Keep WPF available. Record cold and warm results independently, including descendant memory. Treat native keyboard navigation and screen-reader access as separate criteria.

### Preview control and hybrid fixes

Keep HWND and DWM ownership in each shell. An isolated worker owns the sandbox pipe and serializes the latest requested fixture, layout and play state. Bound each exchange including reads, verify the server PID before writing and close the preview on failure. Only the benchmark host supplies a pipe. A dropped sender ends the worker. Keep the initial benchmark fixture muted, playing and Fill.

Import delegates to DashboardViewModel.ApplyWallpaperAsync, which already owns rollback and calls MainViewModel.RunWallpaperTransitionAsync for readiness. Use the active session when updating both playback indicators. Settings reads diagnostics from the same app data root as the bridge. The visibility watcher invalidates on window lifecycle events, while policy evaluates zoom per target output. No change to Focused mode or system presentation override.

### Completion work before Phase 6

- Share the Phase 1B MTA workers between player and daemon. Keep media samples on their owning worker, send leased textures to the compositor and acknowledge only displayed frames. Run MKV stream copy in a bounded helper before opening the decoder. A pending swap keeps the outgoing clock running. Prepare all replacement processors before presenting, restore the old surfaces on failure and publish the new ID only after commit. Use the offline shaders on output-sized textures within budget.
- Carry the saved GPU class to the daemon and verify physical output ownership, decode capability and UMA classification. Keep the native media type in the device-local HEVC cache. Use explicit device-name to wallpaper-ID overrides in per-monitor mode, defaulting unassigned outputs to the active wallpaper. Additional decoders are silent.
- The WPF per-monitor selector stores MonitorWallpapers in appsettings.json, keyed by the Windows display device name and valued by stable wallpaper ID. Re-read it on arrangement changes or topology rebuild. A disconnected display retains its assignment. Missing IDs revert to the main slot. A display name can change when Windows re-enumerates hardware. The main wallpaper remains the only audio source.
- The supervisor owns a hidden broadcast HWND during legacy fallback. A named change event wakes AppRunner to resample power. Keep battery pause independent of manual pause. Never poll on the idle path. Shutdown disarms the owner before terminating engines.
- WPF reads daemon telemetry via the existing validated IPC endpoint. Match attachment to the engine PID and actual child HWND. Scope restart notifications to balanced operations. The installer reports a failed shutdown to the user.

## Phase 4 hybrid candidate

Minimal owns the only WPF shell. Retire the alternate XAML, preview and style dictionary. Normalize saved layout choices at the JSON boundary before view models initialize. Preserve unknown JSON, backdrop opacity, history and wallpaper IDs. Keep a pre-migration backup and use atomic writes. No wallpaper assets or manifests move.

SettingsViewModel owns the playback preferences. WallpaperService supplies a bounded volume, validated arrangement and concurrent-audio flag to the supervisor on cold launch. Reconcile these preferences on Rust adoption and edits. Keep legacy v1 untouched. Engine selection applies on the next wallpaper launch. The active process, including a fallback, determines the runtime label. Minimal keeps CPU, GPU and RAM on the dashboard and shows engine, uptime, VRAM and monitor details in Performance.

Keep the existing AppId, Run value, updater assembly in WPF, supervisor and LibVLC rollback payload. Both native executables must be present in the publish directory and included in signing and artifact checks. Validate the payload separately from the production install. Exercise upgrades and uninstall in isolated environments before release.

## Phase 2 protocol boundary

The Windows-independent turbo-protocol crate handles one decoded v1 line at a time. Its caller supplies the index of the first frame actually on screen, or no index while loading. Ping and readiness queries have no side effects. Mutations are typed actions. A synchronous callback must report success or a specific command failure before a reply is written. A swap acknowledgement never changes readiness. The daemon will clear readiness when a swap starts and restore it on the matching first-frame event.

The current-user pipe adapter owns connection timeouts and serialized delivery. The engine owns sessions, manifest checks, trim calls and active_state.json. WPF retains the existing service and settings ownership. Replay captured responses against a recording callback before connecting any production pipe. Validate error strings and action arguments separately so identical success replies cannot hide a misrouted command.

### Hybrid launch and shutdown

The opt-in WPF service starts the supervisor beside AppRunner with a per-launch pipe. The supervisor holds a session mutex and manual-reset stop event. It starts each child directly without the detach bootstrap. A per-attempt readiness event is inherited by name. The child signals only after publishing the first frame to the state file. Wait on stop, process and readiness handles with the remaining launch budget, then on stop and process indefinitely. A matching child exit or stop takes priority over readiness. Disarm before killing a child and verify exit and mutex release. The legacy process receives the same pipe and the last confirmed preferences. The supervisor reads only state associated with its own child and resolves the confirmed wallpaper ID before each retry. WPF remains the sole settings writer.

The daemon uses the standalone renderer and media crates. One current-user pipe worker serializes requests and wakes the window thread. The window thread owns playback, readiness and state changes. Publish state by atomic replacement and refresh every minute even when paused. Supervised UI adoption verifies executable, session, PID, named pipe ownership and indexed readiness. Stop and update paths signal the supervisor before touching either child. The prototype uses isolated fixtures for process tests.

## Phase 3 power ownership and event-driven watchdog

`turbo-protocol::policy` owns the pure, Windows-independent pause-reason state machine and desktop-coverage rules so every transition and edge case is unit-tested without Win32 handles. Five independent pause reasons (`host`, `visibility`, `battery`, `locked`, `suspended`) gate decode and presentation; clearing any single reason never clears another. `pause-mode None` clears only `visibility`; `swap` clears only `host`.

`turbo-win` registers `WTSRegisterSessionNotification` on the hidden top-level control HWND, processes `WM_POWERBROADCAST` (`PBT_APMPOWERSTATUSCHANGE`, `PBT_APMSUSPEND`, `PBT_APMRESUMEAUTOMATIC`) and `WM_WTSSESSION_CHANGE` (`WTS_SESSION_LOCK`, `WTS_SESSION_UNLOCK`), and installs out-of-context `SetWinEventHook` watchers (`EVENT_SYSTEM_FOREGROUND`, `EVENT_SYSTEM_MOVESIZEEND`, `EVENT_SYSTEM_MINIMIZESTART`, `EVENT_SYSTEM_MINIMIZEEND`, debounced foreground `EVENT_OBJECT_LOCATIONCHANGE`) that wake the control message pump via `WM_APP + 2` with zero continuous polling. Coverage snapshots read `SHQueryUserNotificationState`, `IsZoomed`, `DWMWA_CLOAKED`, `DWMWA_EXTENDED_FRAME_BOUNDS` (fallback `GetWindowRect`), and layered/transparent overlay attributes.

**Power policy transfer.** WPF passes `--battery-saver <true|false>` when starting `turbo-supervisor.exe` and sends the v1 extension `power-policy <true|false>` over the active pipe. `turbo-daemon` samples `GetSystemPowerStatus` before steady-state playback, preserves AC/DC semantics (`BatterySaverEnabled && ACLineStatus == 0`, keeping `SystemStatusFlag` as diagnostic metadata), records `PowerPolicyOwned: true` in `active_state.json`, and replies `ack: power-policy`. `PowerManagementService` suppresses legacy pause/stop/resume actions for Rust only after receiving that acknowledgement and restores legacy gating automatically if a rollback targets `WallpaperTurbo.AppRunner.exe` (which returns `error: unknown command: power-policy`). When WPF is closed during an unattended rollback to legacy `AppRunner`, `turbo-supervisor` honors the last confirmed battery policy via `GetSystemPowerStatus` and `WM_POWERBROADCAST` so legacy playback never runs unguarded on battery.

### Multi-monitor arrangements

Monitor arrangement (`PerMonitor`, `Duplicate`, `Span`) is modeled in `turbo-protocol::display` separately from per-wallpaper fit (`Fill`, `Fit`, `Stretch`) and controlled via the `arrangement` extension command without overloading v1 `layout`. `turbo-win` enumerates all displays via `EnumDisplayMonitors`, `GetMonitorInfoW`, `EnumDisplaySettingsExW` (refresh rate and portrait/landscape orientation), and `GetDpiForMonitor`, and hosts one borderless child render HWND per monitor under the desktop parent (`MapWindowPoints` translates negative origins into parent client space) alongside a single shared hidden control HWND. Each monitor owns its own flip-discard swapchain and independent visibility evaluation: an obscured monitor stops presenting while unobstructed monitors keep playing, and media decoding parks completely once every monitor is paused. In `Span` mode, `span_source_crop` slices the virtual-desktop fit rectangle per monitor so no dead-zone VRAM is allocated.

### WASAPI audio and clock synchronization

`turbo-media::audio::AudioEngine` decodes the media file's first audio stream on a dedicated MTA worker thread via `IMFSourceReader` (`MFAudioFormat_Float`) and renders through shared-mode WASAPI `IAudioClient` with `AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY`. Silent media exits the worker immediately with zero resident overhead. While muted or paused, `IAudioClient` stops and the worker parks on a condition variable; unmuting or resuming seeks cleanly to the current video PTS. While active, `IAudioClock::GetPosition` provides the master playback clock for video PTS pacing (`turbo-protocol::audio::audio_sync_wait_ns`), default endpoint changes (`GetDefaultAudioEndpoint` ID mismatch or `AUDCLNT_E_DEVICE_INVALIDATED`) reopen WASAPI at the last playback timestamp, and `IAudioSessionManager2` mutes `ISimpleAudioVolume` automatically when another process plays active audio. Mute state persists across swaps and legacy rollback.

### HEVC MFT handle-leak mitigation and Phase 3 benchmarking

Repeated `IMFSourceReader` HEVC creation on Windows 11 Build 26320 leaked one kernel `Semaphore` handle per open inside the Microsoft Store HEVC Video Extension MFT (`+103–195` handles per 100 HEVC opens; H.264, PNG, and GIF measured `0.0`). `turbo-media::Runtime` now shares one `IMFDXGIDeviceManager` and caches one hardware HEVC `IMFTransform` per D3D11 device, opening HEVC containers with a zero-attribute demuxer `IMFSourceReader` (with explicit `IMFMediaSource::Shutdown` on drop) and reusing the cached MFT across matching-dimension swaps via `MFT_MESSAGE_COMMAND_FLUSH` plus in-band `MF_MT_MPEG_SEQUENCE_HEADER` VPS/SPS/PPS injection. `turbo-render::Gpu::video_memory_usage` exports exact per-process DXGI Local/NonLocal VRAM via `IDXGIAdapter3::QueryVideoMemoryInfo` in daemon `telemetry`. `turbo-bench` drives automated `pause-latency`, `explorer-recovery`, `swap-stress` (1,000 mixed swaps with post-warmup OLS slopes), and configurable `soak` runs; `scripts/bench-baseline.ps1 -Baseline Rust` extends the Phase 0 collector to recognize `turbo-daemon.exe` and sample `turbo-supervisor.exe` separately.

## Process ownership

Today the per-user Run value WallpaperTurbo starts the UI. DashboardViewModel registers it. WallpaperStartupCoordinator adopts or starts AppRunner, which owns desktop rendering and ForegroundWindowWatcher. WPF owns PowerManagementService, library changes and settings. Do not assume a tray owner exists. Preserve the Run entry during the bridge.

```text
Phases 2–4, one interactive user session
WPF Minimal ── launch / intentional stop ──► turbo-supervisor.exe
     │                                         │ wait on handles
     └── v1 pipe ───► one engine ◄─────────────┘
                      turbo-daemon.exe OR WallpaperTurbo.AppRunner.exe
                            │
                       active_state.json
```

**Temporary supervisor.** Target ≤2 MiB private working set after warm-up, measured separately from engine memory. One instance per session holds a supervisor mutex. Both engines honor the existing WallpaperTurbo_AppRunner_Mutex. Start neither if another owner is live. Reconcile state with actual PID, executable path, pipe and first frame before adopting. A second UI launch reconnects. UI exit leaves playback running.

**Zero polling.** Wait on the real engine process, control and stop events and one-shot startup deadlines. Account for the legacy detached child and never supervise only the bootstrap process. The UI's existing readiness probes and the engine's state heartbeat are separate from the supervisor. Use a launch notification for readiness without the UI. Never trim memory to pass the supervisor target.

**One recovery owner.** WPF also runs [WallpaperVisibilityWatchdog](../../src/WallpaperTurbo.Core/Services/Watchdog/WallpaperVisibilityWatchdog.cs) every second. Three consecutive losses can invoke MainViewModel.OnWallpaperLost. Before handing off, disarm SetEngineExpected, cancel pending retries and reject queued loss callbacks from the prior generation. The daemon repairs its own HWNDs. The supervisor alone handles process failure, including during legacy rollback. Rearm the WPF watchdog only after explicit return to unsupervised legacy mode. Test a queued loss during both rollback and intentional shutdown.

**Recovery policy for the bridge.** Keep the last confirmed wallpaper identity, mute, layout and pause reasons. Start the readiness deadline at spawn. Allow 10 s for a matching first frame. On timeout or unsupported media, select legacy playback. On unexpected exit, retry Rust once, then fall back after two failures within 60 s. Record reason and version. Resolve the ID against the current library before restarting. Do not retry a failing legacy engine forever. Preserve static wallpaper and report the failure on UI reopen.

**Exclusive handoff.** Stop the outgoing engine and confirm process exit and mutex release before starting the other. Reject stale pipe replies and stale state from the old PID. If exit is unconfirmed, block replacement. An explicit stop, uninstall, upgrade or battery shutdown must disarm restart before terminating playback. Extend [updater process management](../../src/WallpaperTurbo.Updater/Services/WindowsProcessManager.cs), installer mutex checks, signing and adoption probes to cover all three executables. Keep the C# updater and both engines in the hybrid package. Do not claim final installer size there.

## Component boundaries and sequence

1. **Phase 0** uses PowerShell for preflight and measurement. Freeze v1 transcripts and data fixtures. Track missing measurements explicitly.
2. **Phase 1** proves a single D3D11/MF video behind icons, then a second stream, software fallback and device recovery. Isolate Win32 and COM in turbo-win, turbo-render and turbo-media. Media borrows the renderer's device manager. The daemon coordinates them. Protocol and telemetry data types stay independent of Windows handles.
3. **Phases 2–4** introduce the supervisor, opt-in daemon, v1 parity, power handoff and unattended rollback before hybrid distribution. Keep view models behind the existing service interfaces. Migrate Techie selections to Minimal when removing Techie. Test a crash with WPF closed, an intentional stop, a supervisor restart, Explorer loss and an upgrade with no duplicate engine.
4. **Phase 5** keeps the bridge while comparing frontends on identical workloads. See [frontend criteria](RENDERING.md#phase-5).
5. **Phase 6** retires the supervisor with the bundled legacy engine once native recovery, startup, tray, updater, optional codec fallback and upgrade tests pass. Switch logon to the daemon and retest UI adoption. Target ≤3 MiB daemon and ≤5 MiB core installer. Remove .NET from the core package.
6. **Phase 7** validates distribution and publishes reproducible results. Widgets and taskbar changes stay outside core migration scope.

The repository version is a baseline identifier. This plan authorizes no release, installer changes or application migration during Phase 0.
