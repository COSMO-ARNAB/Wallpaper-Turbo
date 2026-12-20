# Desktop, power and GPU design

## Desktop recovery

Use a hidden top-level control HWND on a Win32 message pump for registered TaskbarCreated, WM_DISPLAYCHANGE and WM_POWERBROADCAST broadcasts. A [message-only window cannot receive broadcasts](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features). Register WTS session notifications for lock and unlock. Recheck parent validity on wake.

Detect actual Explorer hierarchy. Handle both a raised Progman desktop and legacy WorkerW siblings. Preserve icon input, z-order and child window styles. Recreate invalid render windows on Explorer restart with bounded retry delays of 100, 250, 500 and 1000 ms, then keep static wallpaper and expose diagnostics. Recheck on the next shell event. Use per-monitor V2 DPI, physical bounds including negative origins, rotation and independent presentation clocks. Verify join, removal and changed primary monitor without orphan windows.

Prepare WS_CHILD and remove WS_POPUP explicitly before SetParent. Preserve WS_EX_TRANSPARENT and no-activation handling, with LWA_ALPHA 255 for the layered path. Translate monitor bounds into parent coordinates with MapWindowPoints. Establish the parent before CreateSwapChainForHwnd. Check MA_NOACTIVATE and the WM_WINDOWPOSCHANGING z-order guard during Explorer recovery. Validate click-through on the actual video child as well as the host.

## Ownership of pause and power

Keep AC/DC parity in the bridge. BatterySaverEnabled gates the existing PowerLineStatus.Offline rule. A change to the Windows SystemStatusFlag alone must not suppress playback. Keep it as diagnostic metadata. Exercise AC → DC → AC with the OS saver both on and off.

Today [PowerManagementService](../../src/WallpaperTurbo.UI/Services/PowerManagementService.cs) listens in WPF and the startup coordinator checks battery policy. [ForegroundWindowWatcher](../../src/WallpaperTurbo.Core/Services/Watchdog/ForegroundWindowWatcher.cs) handles foreground coverage in AppRunner.

During the bridge WPF persists preferences and keeps legacy battery behavior for AppRunner. On Rust launch pass current policy, sample AC and saver state before decode and acknowledge policy ownership. Only then disable UI power actions for Rust. The daemon owns subsequent transitions, including when the UI exits. On rollback restore the legacy handler if WPF is open. With WPF closed the supervisor must honor the last policy and use power notifications for legacy gating until reattachment. Avoid two writers or an unguarded restart on battery.

Maintain host pause, visibility, battery, lock and suspend as independent reasons. Clear only the reason that ended. Pause-mode None disables only visibility pauses. Preserve Focused, the UI exclusion PID, startup grace and first-frame readiness. Reevaluate on foreground, minimize, move, visibility, monitor and session events. Exclude shell, hidden, minimized and cloaked windows. Evaluate coverage by monitor, including nonforeground maximized windows. Do not rely on [DXGI_STATUS_OCCLUDED with flip presentation](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/dxgi-status). Park decode and presentation while paused. Verify lock → unplug → unlock remains paused when saver applies.

For v1 parity, arm the three-second startup grace and refresh ExcludedPid on UI adoption. Check IsZoomed before falling back to extended DWM frame bounds. Record activation, watcher decision, decoder freeze and last present as separate events. A paused decoder can leave the 3D engine busy.

## Playback path

1. Enumerate adapters and active output paths. Reject software and virtual adapters including MuMuPlayer using device identity, flags and topology. Preserve Integrated preference. Validate output ownership, D3D11 video support and actual decode for the source profile. Prefer an efficient display-owning adapter. Revalidate any saved LUID on every launch and device reset. Require evidence before enabling cross-adapter transfer or waking a dedicated GPU.
2. Use a multithread-protected D3D11 device, Media Foundation DXGI manager and hardware reader. Check for DXGI-backed NV12 frames and their subresource indices. Profile for CPU readback. Fall back to software MF with explicit upload, then signal legacy fallback on unsupported media. Keep WIC stills parked and GIF buffers bounded. Handle WASAPI endpoint changes and mute without losing playback position.
3. Use flip-discard BGRA swapchains. Schedule from media presentation timestamps (PTS), synchronized to the audio clock when active. Wait for frame latency and the due timestamp. Reuse the last visible frame through loops. For 30 fps on a 144 Hz panel, aim for 30 new video presents per second outside animation. Stop presenting on pause.
4. During a switch, keep A visible while B decodes its first frame. Allocate two output-sized BGRA textures lazily. Blend for 300–1000 ms, release old references and return to direct presentation. Cancel stale requests. If B fails retain A. If resources are tight use a prepared direct cut. On device loss rebuild device, readers, swapchains and layout from confirmed state.

Two BGRA intermediates cost width × height × 8 bytes per output, about 15.82 MiB at 1080p and 63.28 MiB at 4K before alignment. Budget decoder surfaces, swapchain buffers and driver allocations separately. Check available memory and concurrent decoder support before opening B. Record shared and dedicated peaks, then verify release after repeated transitions.

## Phase 5

Keep ui-prototypes outside the engine workspace and its Cargo configuration tree. Scope static CRT flags to the intended MSVC executable builds. Verify the HyperGlass cdylib independently so it cannot inherit engine-only flags.

Prototype the same Minimal grid, live preview and settings in Direct2D and Tauri v2. Evaluate the focused windows-rs crates [windows-canvas](https://crates.io/crates/windows-canvas/0.101.0), [windows-text](https://crates.io/crates/windows-text/0.101.0) and [windows-window](https://crates.io/crates/windows-window/0.101.0) at 0.101.0. Their published Rust minimums are 1.95, 1.85 and 1.95 respectively. Keep this experiment outside the engine's 1.85 dependency graph.

The [current HyperGlass build](../../src/HyperGlass/build.ps1) patches in WPF pixel readback. Test GPU-direct composition without that copy, outside the daemon. Compare Solid, Mica, Acrylic and HyperGlass on DPI changes and resize. Use identical 50+ thumbnail workloads and measure installer delta including WebView2 delivery, cold interactive time, private working set across descendants, closed-process lifetime, accessibility, visual fidelity and implementation cost. Record the decision after measurement.
