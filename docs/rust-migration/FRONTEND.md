# Phase 5 · Minimal frontend decision

21 December 2026 · Windows x64 · [24 raw observations](frontend.csv) · [Reproduction](../../ui-prototypes/README.md)

## Decision

Use **native Direct2D and DirectWrite** for the next Minimal implementation. Keep shipping WPF during migration. The native shell saved about 54 MiB of median private working set while open, needed a single process and had a smaller deployment footprint. The daemon is common to both options, so these numbers say nothing about steady-state playback after closing the UI.

The biggest cost is accessibility. **The native grid exposed zero UI Automation buttons.** Before expanding it in Phase 6, implement a reusable accessible tile and settings controls with names, selection, focus events, keyboard traversal and scroll support. Require a Narrator walkthrough. If this cannot be maintained reliably, prefer Tauri, whose semantic controls already worked through Windows UI Automation. Neither prototype replaces WPF today.

## Results

Each row is the median of three release launches. Memory includes WebView2 descendants. Start and exit are milliseconds. Working set columns are MiB. Summed working sets include shared pages, so use private working set for comparisons.

| Shell | Backdrop | Start | Private | Summed working set | Parent exit |
|---|---|---:|---:|---:|---:|
| Native | Solid | 608 | 107.25 | 136.57 | 201 |
| Tauri | Solid | 743 | 157.66 | 458.52 | 134 |
| Native | Mica | 230 | 107.22 | 136.56 | 160 |
| Tauri | Mica | 712 | 161.52 | 464.04 | 77 |
| Native | Acrylic | 217 | 107.22 | 136.55 | 206 |
| Tauri | Acrylic | 797 | 161.87 | 464.08 | 81 |
| Native | HyperGlass | 337 | 149.67 | 187.78 | 155 |
| Tauri | HyperGlass | 798 | 208.79 | 544.00 | 98 |

Across 12 launches each, native reached readiness in 236.5 ms versus 751 ms. First launches in this series were 1,096 and 743 ms respectively. Both had already run during debugging. Subsequent launches had medians of 235 and 759 ms. These are **warm-machine** measurements. There was no reboot or cache eviction. Startup varied considerably, especially for Solid. Tauri closed faster at 90 ms versus 199.5 ms median. Every parent exited successfully within 240 ms. Descendant exit latency was not timed.

## Workload and checks

- One Windows 11 session at 120 DPI (125%). The isolated daemon played the first hash-ordered fixture muted in a 640 × 360 offscreen window. Both interfaces embedded the same live DWM thumbnail. All 52 JPEGs were decoded eagerly from four positions in each of 13 local videos. This measures a library workload, not 13 simultaneous decodes.
- Native used windows-canvas, windows-window and windows-text 0.101.0 with a DirectComposition swap chain. Tauri v2 used local HTML, CSS and JS, a base64 image transfer and WebView2 160.0.4443.21. The data transfer contributes to Tauri's cost. Virtualization could change both results.
- Each round ran Solid, Mica, Acrylic and Glass. The second round reversed candidate order. The launch clock includes process creation through first native present or browser decode and two animation callbacks, thumbnail setup and DWM synchronization. This approximates readiness. It does not measure input-to-photon latency. The memory sample followed a 1.5 s settle and counted one native process or seven to eight Tauri processes. The shared daemon and system compositor are excluded.
- Both accepted Mica and Acrylic through DWM. The pinned rf-glass renderer reported Running for all six Glass launches, using direct composition without the WPF readback bridge. Capture exclusion limits visual inspection. No claim of pixel parity or measured GPU cost.
- In separate Solid checks, nine sampled preview pixels changed over time in both shells at window widths 1,024 and 1,200 px. Native keyboard commands and Tauri automation changed the active fixture, layout and pause state as confirmed in sandbox state. Wheel scrolling changed the native grid and returned it to the starting view. Tauri scrolled to tile 52 (fixture 13) and back to 1. Full frame pacing and mixed-monitor DPI transitions remain unmeasured.
- Windows UI Automation found 53 Tauri buttons including all 52 named tiles. Toggle and Invoke patterns operated the grid and settings. Native drew its own controls and supported shortcuts but exposed no button semantics. Automated inspection cannot verify actual spoken feedback. Tauri simplifies focus and accessibility maintenance. Native requires explicit hit testing, layout, resource lifetime and provider code. A shutdown crash was reproduced even without the daemon and resolved by keeping COM initialized through thread-local WIC teardown.

## Delivery cost

| x64 release component | Native | Tauri |
|---|---:|---:|
| Executable | 0.235 MiB | 8.063 MiB |
| With shared glass DLL and license | 1.164 MiB | 8.992 MiB |
| LZMA compressed payload estimate | 0.345 MiB | 1.894 MiB |

The estimate uses Python lzma.compress on the executable, direct_glass.dll and license concatenated in that order. It excludes the common daemon, installer wrapper and signing. A signed installer delta belongs to packaging. The prototype reads local fixtures from its checkout.

This PC already has WebView2. For machines without it, Microsoft download headers on the test date reported 2,001,120 bytes for the [online bootstrapper](https://go.microsoft.com/fwlink/p/?LinkId=2124703) plus a runtime download, or 295,136,992 bytes for the [x64 offline installer](https://go.microsoft.com/fwlink/p/?LinkId=2124701). These sizes can change. The shared runtime is not an incremental cost on a provisioned machine.

## Verification scope

At bfe4833 all checks passed. The [frontend workflow](https://github.com/COSMO-ARNAB/Wallpaper-Turbo/actions/runs/50838562902) checks formatting, JavaScript syntax, fixture and pipe validation, native keyboard logic and both release builds. It does not exercise the local videos, optional glass DLL or Windows desktop. Phase 3 and 4 validation remains on hold.
