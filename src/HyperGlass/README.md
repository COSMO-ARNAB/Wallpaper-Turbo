# HyperGlass integration design

Minimal offers Glass, Acrylic, Mica and Solid. Settings maps legacy Glass to Acrylic and stores new Glass as HyperGlass. PresentationManager owns playback eligibility. The Minimal view owns a HyperGlassImage bound to that eligibility. It attaches the upstream renderer only while visible and restored. Unloading, hiding, minimizing or losing eligibility releases capture.

The native x64 DLL uses rustyfiles v1.3.0 rf-glass capture, window exclusion, optics, HLSL and GPU rendering. The upstream DirectComposition target would obscure WPF controls. Instead build.ps1 leaves its visual detached and publishes only the latest rendered BGRA frame. A synchronous callback copies it into a reusable WPF WriteableBitmap behind the controls. GPU readback adds bandwidth and latency. Acrylic remains underneath during startup or failure. The real shader already grades and tints, so only the two surface washes and user opacity are added. Capture can exclude the UI from screen sharing.

To rebuild the bundled DLL on Windows x64, install stable MSVC Rust, Visual Studio C++ build tools, Git and PowerShell 7. Run pwsh -File src/HyperGlass/build.ps1 from the repository root. The script uses a disposable upstream checkout in src/HyperGlass/upstream. Verify with dotnet test tests/WallpaperTurbo.Tests -c Release and dotnet test tests/WallpaperTurbo.UiTests -c Release.
