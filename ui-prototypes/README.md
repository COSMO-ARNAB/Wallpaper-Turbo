# Phase 5 frontend comparison

These Windows x64 prototypes share a read-only thumbnail workload. Neither writes application settings, changes startup registration, nor connects to the installed engine. The WPF product remains the shipping frontend.

## Build

Use PowerShell 7.2+, the stable Rust MSVC toolchain (1.95 or later), Windows SDK and WebView2 runtime. Run Cargo from this directory so the comparison stays outside the engine configuration. The Tauri frontend uses local HTML, CSS and JavaScript without a Node build step.

```powershell
cargo build --release --locked --workspace
```

## Prepare and run

Close both prototypes before preparing inputs. FFprobe and FFmpeg must be on PATH. The preparation script verifies the original 13 local fixtures through the baseline inventory and sorts by content hash. It extracts frames at 10%, 35%, 60% and 85% into the ignored `.codex-build/phase5` folder. The resulting 52 JPEGs are 640 × 360. Keep them local. Both candidates use the same files and opaque labels.

```powershell
./prepare.ps1
./target/release/minimal-native.exe
# Close the first window before opening the second.
./target/release/minimal-webview.exe
```

Choose a tile with the mouse or arrow keys. Scroll with the wheel. Press **S** for Settings, **Space** to switch title visibility while the grid has focus and **Esc** to return to the still preview. Preferences last for the current session.

## Measurement boundaries

The first slice uses an eager grid. Direct2D loads the JPEGs into device bitmaps. Tauri returns the same images as data URLs from a local command. Record the cost of that transfer and the WebView2 descendants. A grid with placeholders still visible does not count as interactive.

## Live comparison

Run from ui-prototypes after building both candidates and preparing the frames.

```powershell
./build-glass.ps1
./compare.ps1 -Rounds 3
```

The first command fetches the pinned upstream rf-glass revision and builds a local GPU composition DLL using glass/Cargo.lock. Glass uses screen capture with window exclusion. Close sensitive windows before testing. The comparison opens interactive windows and starts a muted sandbox daemon with its own manifest, pipe and offscreen HWND. No fixture paths enter the webview. Each group of four cards selects one video. Press P for pause or play and F to cycle Fill, Fit and Stretch. Playback controls need the live host. A worker coalesces rapid changes and closes the preview on a failed command or a three-second pipe timeout. Standalone launches display stills.

The CSV under .codex-build/phase5-host records readiness after decoding, a DWM thumbnail update and compositor synchronization. Glass also waits for the renderer to report Running. The clock includes process launch overhead. Private working set covers the UI process tree after a 1.5 second settle. Summed working sets can count shared pages repeatedly. Exit timing ends when the UI parent process exits. The hosted workflow checks formatting, Clippy with warnings denied, JS syntax, Rust tests and both release builds without accessing any personal videos or running engine tests.
