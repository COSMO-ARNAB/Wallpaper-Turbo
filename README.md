<div align="center">

<img src="src/WallpaperTurbo.UI/Assets/Branding/wallpaper-turbo.png" alt="Wallpaper Turbo" width="76" />

# Wallpaper Turbo

**A lightweight, hardware-accelerated live wallpaper engine for Windows 10 & 11.**

Built with C#, .NET 8, WPF, and an isolated LibVLC background engine — with native Windows 11 Mica/Acrylic surfaces, smart auto-pausing, and honest resource usage.

[![Latest Release](https://img.shields.io/github/v/release/COSMO-ARNAB/Wallpaper-Turbo?style=for-the-badge&color=5EE9FF&labelColor=0F172A)](https://github.com/COSMO-ARNAB/Wallpaper-Turbo/releases/latest)
[![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011%20(x64)-0078D4?style=for-the-badge&logo=windows&logoColor=white&labelColor=0F172A)](https://github.com/COSMO-ARNAB/Wallpaper-Turbo/releases/latest)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white&labelColor=0F172A)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
[![License: GPLv3](https://img.shields.io/badge/License-GPLv3-A78BFA?style=for-the-badge&labelColor=0F172A)](LICENSE)

<br />

[![Download Latest Installer](https://img.shields.io/badge/⬇_Download_Latest_Installer_(v2.1.0)-126.8_MB_Setup.exe-0EA5E9?style=for-the-badge&labelColor=0B1120)](https://github.com/COSMO-ARNAB/Wallpaper-Turbo/releases/latest/download/Wallpaper_Turbo_Setup.exe)

**[Website](https://cosmo-arnab.github.io/Wallpaper-Turbo/)** · **[All Releases](https://github.com/COSMO-ARNAB/Wallpaper-Turbo/releases)** · **[Issues](https://github.com/COSMO-ARNAB/Wallpaper-Turbo/issues)** · **[Publishing Guide](docs/PUBLISHING_GUIDE.md)**

<br />

<img src="docs/assets/hero.jpg" alt="Wallpaper Turbo Minimal dashboard on Windows 11" width="100%" />

</div>

---

## Why Wallpaper Turbo?

Most live wallpaper tools either burn through RAM with embedded browser runtimes or quietly keep your discrete GPU awake while you game. Wallpaper Turbo keeps playback simple, native, and isolated:

- **No Chromium bloat** — video playback runs on native LibVLC with `D3D11VA` hardware decoding and a prebuilt VLC plugin cache for fast startup.
- **Two-process isolation** — `WallpaperTurbo.UI.exe` handles the WPF dashboard while `WallpaperTurbo.AppRunner.exe` hosts playback behind the desktop icons over named-pipe IPC.
- **Honest GPU routing** — send the engine to your `Auto`, `Integrated`, or `Dedicated` adapter via Windows DirectX GPU preferences while keeping the UI on integrated graphics.

---

## Interface & Windows 11 Backdrops

Switch live between the **Minimal** dashboard and the **Techie** monitoring layout, paired with native Windows 11 backdrop materials and adjustable tint opacity (`0%–90%`).

<p align="center">
  <img src="docs/assets/appearance.png" alt="Wallpaper Turbo Settings Appearance showing Windows 11 Acrylic translucency, Minimal and Techie live previews, and Glass, Mica, and Solid backdrop swatches" width="100%" />
</p>

| Backdrop | Behavior |
| :--- | :--- |
| **Mica** | Native Windows Mica with a subtle, wallpaper-derived radial glow pulled from balanced neighboring hue groups. |
| **Acrylic** | Translucent Windows Acrylic surface that blurs what sits behind the dashboard during playback (legacy `Glass` setting maps here). |
| **Glass** | Opt-in live refractive glass renderer (rustyfiles GPU capture) with adjustable tint and surface washes; falls back to Acrylic while starting up or unavailable. |
| **Solid** | True opaque dark surface with zero translucency overhead. |

---

## Features

- **Media Support** — import local `.mp4`, `.webm`, `.mkv`, `.gif`, `.jpg`, `.jpeg`, and `.png` files into a searchable library with categories and live hover previews.
- **Hardware-Accelerated Decoding** — LibVLC `D3D11VA` hardware decode enabled by default, with automatic software fallback (`--avcodec-hw=none`) when needed.
- **Smart Auto-Pause** — choose when playback suspends: `Maximized` (maximized or fullscreen foreground apps), `Focused` (any non-desktop window), or `None`.
- **Power & Audio Controls** — Battery Saver policy gating, global audio mute, low-power static thumbnails, and configurable **Start with Windows** launch.
- **Windows 11 24H2+ Desktop Hosting** — supports both raised desktop composition (`DesktopCompositionStrategy`) and legacy `WorkerW`, plus automatic recovery after Explorer restarts.
- **Live Engine Telemetry** — displays real-time engine CPU, GPU, and RAM metrics alongside source video resolution and frame rate metadata.
- **Verified Auto-Updater** — checks GitHub Releases on `Stable`, `Preview`, or `Nightly` channels and verifies downloads with RSA signatures and SHA-256 digests before launching setup.
- **Zero-Telemetry & Open Source** — local settings and library manifests live in `%LOCALAPPDATA%\WallpaperTurbo`. Licensed under GNU GPLv3.

---

## Task Manager Benchmark (Honest Numbers)

No cherry-picked "0% / 5 MB" screenshots — these are direct measurements of **Wallpaper Turbo v2.1.0** running on Windows 11, using the same **Private Working Set** memory metric shown in Task Manager's *Processes* tab.

**Test machine**
- **OS:** Windows 11 Home (Build 26320.10270), 1920×1080 @ 125% scaling
- **CPU / RAM:** Intel Core i5-13450HX (10C / 16T), 23.7 GB RAM
- **GPUs:** Intel UHD Graphics *(active for Wallpaper Turbo)* · NVIDIA GeForce RTX 4050 Laptop GPU *(idle)*
- **Workload:** `1920×1080` H.264 MP4, 25 FPS (~3.88 Mbps), `--avcodec-hw=d3d11va`, *Power Saver* mode, UI minimized, 6-sample average over 31.1 s (AC power)

| Process | CPU | GPU (3D) | GPU (Video Decode) | Memory (Private WS) | Total Working Set | Dedicated VRAM | Shared GPU Mem |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| `WallpaperTurbo.AppRunner.exe` *(engine)* | 0.29% | 1.95% | 0.00%\* | 106.1 MB | 175.5 MB | 0.0 MB | 172.9 MB |
| `WallpaperTurbo.UI.exe` *(dashboard, minimized)* | 0.48% | 0.02% | 0.00% | 162.0 MB | 316.9 MB | 0.0 MB | 64.0 MB |
| **Combined total** | **0.77%** | **1.97%** | **0.00%\*** | **268.1 MB** | **492.4 MB** | **0.0 MB** | **236.9 MB** |

*\*Transparency notes:*
- During active hardware decode on the same Intel UHD iGPU, a separate sampling run measured **10.7–11.6% GPU Video Decode** on `AppRunner` (the iGPU's video-decode engine fluctuates heavily with codec, frame rate, and resolution — 4K/60 FPS uses more than 1080p/25 FPS).
- Dedicated VRAM reads `0.0 MB` because the engine was pinned to the integrated Intel UHD adapter, which uses shared system memory instead of discrete VRAM.
- Both processes stay alive during normal desktop operation; closing the window hides it to keep the engine running.
- Real-world numbers vary by GPU driver, display resolution, video bitrate, and whether `PauseOnMaximized` is active.

---

## Install

1. Download **[Wallpaper_Turbo_Setup.exe](https://github.com/COSMO-ARNAB/Wallpaper-Turbo/releases/latest/download/Wallpaper_Turbo_Setup.exe)** from the latest release.
2. Run the installer (64-bit Windows 10 or Windows 11).
3. Import any local video, GIF, or image and hit apply.

> **Note on Windows SmartScreen:** Release installers are signed with a self-signed certificate for updater integrity verification (not a paid EV certificate). Windows may show an "Unknown publisher" SmartScreen prompt on first run — click **More info → Run anyway** if you trust the download from this repository.

---

## Build from Source

**Prerequisites:** Windows 10/11 (x64), [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0), and [Inno Setup 6](https://jrsoftware.org/isinfo.php) (only needed to package the installer).

```powershell
# Run unit tests
dotnet test tests/WallpaperTurbo.Tests/WallpaperTurbo.Tests.csproj -c Release

# Run WPF UI tests
dotnet test tests/WallpaperTurbo.UiTests/WallpaperTurbo.UiTests.csproj -c Release

# Build, sign (local cert required), and validate the installer + update.json
.\build-installer.bat
```

### Repository Structure

```text
src/
├── WallpaperTurbo.UI/         # WPF dashboard, Minimal & Techie layouts, Mica/Acrylic theming
├── WallpaperTurbo.AppRunner/  # Background desktop engine process (IPC + LibVLC playback)
├── WallpaperTurbo.Core/       # Desktop hosting (24H2+ & WorkerW), decode pipeline, watchdog
├── WallpaperTurbo.Updater/    # GitHub Releases updater with RSA & SHA-256 verification
└── WallpaperTurbo.Installer/  # Inno Setup 6 installer script & Midnight Ocean assets
tests/
├── WallpaperTurbo.Tests/      # Unit tests
└── WallpaperTurbo.UiTests/    # WPF UI regression tests
scripts/                       # Signing, VLC plugin cache, manifest, and release validation
docs/                          # Publishing guide, What's New previews, and README assets
```

---

## Documentation

- [docs/PUBLISHING_GUIDE.md](docs/PUBLISHING_GUIDE.md) — local signing, release drafts, updater state machine, and troubleshooting

---

## License

Wallpaper Turbo is free software released under the [GNU General Public License v3.0](LICENSE).
