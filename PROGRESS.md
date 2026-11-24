# Wallpaper Turbo Progress

## v2.0.0

Branch `proto-v2.0.0`. The working tree contains changes for first-frame readiness, wallpaper transitions, and the version bump.

- [x] Update `AGENTS.md` to reflect updater BOM handling, local installer builds, skill loading, and design requirements.
- [x] Establish the progress tracker and maintenance rule.
- [x] Run the full test suite against the current working changes.
- [x] Smoke-test cold startup and wallpaper switching on Windows.
- [x] Directly observe the applying animation through the first visible frame during cold startup. Synchronized the applying animation lifecycle so it remains active until LibVLC decodes and presents the first frame on screen.
- [x] Review `PUBLISHING_GUIDE.md` against the current release workflow.
- [ ] Update `PUBLISHING_GUIDE.md` to use `Directory.Build.props` as the version source and explain how the build passes that version to Inno Setup.

## Work Log

- **2026-11-22** — Updated `AGENTS.md` and verified its links to the updater and publishing guide.
- **2026-11-22** — Started this tracker, added agent instructions, and enabled a Git check in this checkout. Verified in a temporary Git repository that code commits require a staged tracker update, tracker deletion is rejected alongside code changes, and docs-only commits pass. Recorded the existing first-frame and transition work as pending verification.
- **2026-11-22** — Ran both Release test projects against the current worktree. All 335 tests in `WallpaperTurbo.Tests` and both tests in `WallpaperTurbo.UiTests` passed with no failures or skips. Windows desktop smoke testing remains pending. The publishing guide still lists `installer.iss` as a version edit, although both build paths inject the version from `Directory.Build.props`.
- **2026-11-22** — Changed AppRunner to report readiness after LibVLC displays a frame in the desktop-hosted window. Cold startup and Retry wait for readiness for the selected wallpaper. Live Swap now waits for an indexed readiness reply and shows Retry on timeout. Both Release test projects passed, with 340 tests total. A fresh x64 publish on Windows 11 build 26320 showed the restored wallpaper, confirmed startup readiness in 1.83–2.59 seconds from the coordinator's launch step, and switched between two wallpapers. The dashboard reported Applying during Live Swap, and AppRunner rejected readiness queries for the previous wallpaper. Restored and verified the pre-test profile files.

- **2026-11-22** — Mapped Mica to native Windows Mica and kept its backdrop available when playback pauses or stops. Glass continues to select Desktop Acrylic during playback. All 340 Release tests passed, including a Windows test that read back both native backdrop modes. Visual review of the updated app remains pending. The inspected v1.5.2 session was left running.

- **2026-11-22** — Published a fresh local x64 v2.0.0 build and opened it in place of the v1.5.2 UI. Windows reported standard Mica (backdrop mode 2) on the running v2.0.0 window.

- **2026-11-22** — Added a thumbnail-derived tint for Mica in both layouts. The confirmed startup wallpaper supplies its thumbnail before the session cache catches up. Glass still uses the existing Acrylic and opacity path. All 341 Release tests passed. Opened the local x64 build and visually confirmed a teal tint with the David and Lucy wallpaper. Blue and orange changes were verified in the regression test. Live verification with Into Blue remains pending.

- **2026-11-22** — Restored the original Mica Alt rendering and removed the experimental thumbnail tint. All 340 Release tests passed. Opened the rebuilt v2.0.0 app, confirmed native backdrop mode 4, and visually verified the dark gradient with the blue-violet tint. The wallpaper color mismatch that prompted the investigation remains open.

- **2026-11-22** — Fixed the fixed-color glow in Minimal Mica by sampling the selected wallpaper thumbnail while keeping a dark radial falloff, the native backdrop, and the existing opacity overlay. Glass receives no glow. All 341 Release tests passed, including blue/orange hue and dark-perimeter assertions. Published and opened the local x64 build and visually confirmed the dark teal glow with the David and Lucy wallpaper. Live orange-to-blue visual comparison remains pending because the capture helper stopped responding during the switch check.

- **2026-11-22** — Visually verified the live Mica glow after switching from Harley Quinn to Mandalorian Sand Storm and then Into Blue. The glow changed from burgundy to amber to blue while retaining its near-black gradient. Left Into Blue active.

- **2026-11-23** — Added 900 ms corner-to-corner movement to the Minimal Mica glow with a center buffer and lower-right return on exit. All 347 Release tests passed, including the four targets, the center buffer, and the pointer-exit target. In the running x64 build, captures showed the broad glow moving between corners and changing from amber to blue after Live Swap. Left Into Blue active.

- **2026-11-23** — Replaced Mica’s four corner targets with movement along a continuous rounded perimeter. The glow eases along the shortest arc, holds its direction near the center, and returns to the original lower-right anchor on exit. All 348 Release tests passed. Opened the local x64 build and visually confirmed the broad glow moved from near the top center to the right edge while the pointer stayed in the upper-right quadrant.

- **2026-11-23** — Removed the return-to-corner behavior on pointer exit. Mica settles at the last tracked direction and resumes easing on re-entry, with the center dead zone preserved. All 349 Release tests passed. Published and opened a fresh local x64 build. Screen captures showed the glow holding at the upper-left after the pointer crossed onto the title bar, then moving to the right after re-entry.

- **2026-11-23** — Limited Mica’s sweep speed on long moves and kept the current angle if the glow brush temporarily disappears. A bottom-left to bottom-right regression test confirmed a midpoint along the bottom edge. All 350 Release tests passed. Published and opened the x64 build. The live glow snapped while WPF reported `ClientAreaAnimation = false`. Enabled client-area animations through the Windows API with the user’s approval and confirmed WPF reported `true`. Captures then showed the tint holding on the title bar, shifting partway on re-entry, and settling at the lower-right.

- **2026-11-23** — Changed Minimal Mica to ease its glow position in two dimensions. Opposite corners now take a direct path through the center, and moves along the same edge stay near that edge. Preserved the center dead zone, exit hold, and wallpaper tint. All 353 Release tests passed, including both diagonals in both directions. Updated the code graph, published and opened a fresh x64 build, and captured the tint crossing the interior between the upper-left and lower-right.

- **2026-11-23** — Synchronized UI applying animation with first-frame render confirmation. Resolved TaskCompletionSource timeout poisoning in HardwareDecodePipeline, invalidated stale active_state.json on AppRunner startup, and added IPC is-ready query and state file verification in MainViewModel so applying feedback stays active until the wallpaper is genuinely visible on screen. All 353 unit and UI tests passed.

- **2026-11-24** — Verified that `proto-v2.0.0` contains the committed `plant-flute` work and its desktop attachment and first-frame changes. Kept proto's indexed frame confirmation for each wallpaper. Dashboard and Library now share the apply and rollback path, and update history and the saved wallpaper after display is confirmed. Engine stop checks process exit before clearing playback state. Fixed 1% Glass opacity round trips and preservation of the static preview setting. The pause watcher now rechecks other windows and ignores zero-opacity layered overlays. On Windows, confirmed cold playback, Live Swap, restoration after a forced decode failure with unchanged history, a stop and restart from the dashboard, and pause/resume with an unchanged foreground window while the idle NVIDIA overlay remained present. All 355 unit tests and both UI tests passed. A presentation timing test exceeded its 100 ms limit by 1 ms on the preceding run and passed on rerun. Updated the code graph, published the self-contained x64 build, and confirmed the saved wallpaper and Engine On on screen. Verified the four profile files against their pre-test backup before the final launch.

## Maintaining This File

After each code task, append a dated entry or update its existing entry before handing off, including work left in the working tree. Include the change, the checks actually run and their results, and any follow-up. Update the milestone checklist when its status changes. Stage the entry with the corresponding code when committing.

The local Git check requires a staged tracker change when a commit touches application code, tests, build scripts, or CI workflows. Enable it once per clone from the repository root with Git 2.55 or later.

```sh
git config --local hook.wallpaper-turbo-progress.event pre-commit
git config --local hook.wallpaper-turbo-progress.command 'test ! -f scripts/check-progress.sh || sh scripts/check-progress.sh'
```
