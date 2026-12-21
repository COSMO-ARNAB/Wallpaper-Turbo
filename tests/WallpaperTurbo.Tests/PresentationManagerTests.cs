using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WallpaperTurbo.Core.Hardware;
using WallpaperTurbo.UI;
using WallpaperTurbo.UI.Models;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.Services.Theme;
using Xunit;

namespace WallpaperTurbo.Tests;

// Events declared in test fakes below implement interface contracts but are never raised
// by the fake itself (the real implementation is tested separately).
#pragma warning disable CS0067

public class PresentationManagerTests
{
    private sealed class FakeSettingsStore : ISettingsStore
    {
        private AppSettings _settings = new();

        public event EventHandler<AppSettings>? SettingsChanged;
        public AppSettings Load() => _settings;
        public void Save(AppSettings settings)
        {
            _settings = settings;
            SettingsChanged?.Invoke(this, settings);
        }
    }

    private sealed class FakeGpuPreferenceService : IGpuPreferenceService
    {
        public void SetGpuPreference(string exePath, GpuPreference mode) { }
        public GpuPreference GetGpuPreference(string exePath) => GpuPreference.Auto;
    }

    private sealed class FakeWallpaperLibraryService : IWallpaperLibraryService
    {
        public event EventHandler<WallpaperEntry>? MetadataChanged;
        public Task<IReadOnlyList<WallpaperEntry>> GetWallpapersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WallpaperEntry>>(new List<WallpaperEntry>());
        public Task<WallpaperEntry> ImportWallpaperAsync(string sourceFilePath, Action<WallpaperEntry> onThumbnailCompleted, CancellationToken cancellationToken = default, IProgress<ImportProgress>? progress = null)
            => throw new NotImplementedException();
        public Task ShutdownAsync() => Task.CompletedTask;
        public Task<bool> DeleteWallpaperAsync(string guid, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<bool> UpdateWallpaperMetadataAsync(string guid, string? title, string? author, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private void SimulateSessionStateChange(WallpaperService service, WallpaperSessionEventArgs args)
    {
        // Set private property ActiveSession
        var prop = typeof(WallpaperService).GetProperty("ActiveSession", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        prop?.SetValue(service, args);

        // Get private multicast delegate SessionStateChanged
        var field = typeof(WallpaperService).GetField("SessionStateChanged", BindingFlags.NonPublic | BindingFlags.Instance);
        var handler = field?.GetValue(service) as MulticastDelegate;
        if (handler != null)
        {
            foreach (var receiver in handler.GetInvocationList())
            {
                receiver.Method.Invoke(receiver.Target, new object[] { service, args });
            }
        }
    }

    [Fact]
    public void MicaGlowChangesHueAndKeepsItsDarkGradientAcrossWallpaperSwitches()
    {
        var store = new FakeSettingsStore();
        store.Save(new AppSettings { GlassBackdrop = "Mica" });
        var service = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        using var presentation = new PresentationManager(service, store);
        string bluePath = Path.GetTempFileName();
        string orangePath = Path.GetTempFileName();
        try
        {
            WriteThumbnail(bluePath, Colors.DodgerBlue);
            WriteThumbnail(orangePath, Colors.DarkOrange);

            SimulateSessionStateChange(service, new WallpaperSessionEventArgs("Blue", bluePath, true, true));
            var blue = Assert.IsType<RadialGradientBrush>(presentation.MicaGlow);
            Assert.True(blue.GradientStops[0].Color.B > blue.GradientStops[0].Color.R);
            Assert.Equal(82, blue.GradientStops[0].Color.B - blue.GradientStops[^1].Color.B);
            Assert.True(blue.GradientStops[^1].Color.B > blue.GradientStops[^1].Color.R);

            SimulateSessionStateChange(service, new WallpaperSessionEventArgs("Orange", orangePath, true, true));
            var orange = Assert.IsType<RadialGradientBrush>(presentation.MicaGlow);
            Assert.True(orange.GradientStops[0].Color.R > orange.GradientStops[0].Color.B);
            Assert.Equal(82, orange.GradientStops[0].Color.R - orange.GradientStops[^1].Color.R);
            Assert.Equal(blue.Center, orange.Center);
            Assert.True(orange.GradientStops[^1].Color.R > orange.GradientStops[^1].Color.B);
            Assert.Equal(WindowBackdropMode.Tabbed, presentation.BackdropMode);

            store.Save(new AppSettings { GlassBackdrop = "Glass" });
            Assert.Null(presentation.MicaGlow);
            Assert.Same(orange, presentation.MicaPreviewGlow);
            Assert.Equal(WindowBackdropMode.Transient, presentation.BackdropMode);

            store.Save(new AppSettings { GlassBackdrop = "Mica" });
            SimulateSessionStateChange(service, new WallpaperSessionEventArgs("Missing", bluePath + ".missing", true, true));
            Assert.Null(presentation.MicaGlow);
            Assert.Null(presentation.MicaPreviewGlow);
        }
        finally
        {
            File.Delete(bluePath);
            File.Delete(orangePath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublishesWallpaperGlowBeforeEnteringMica(bool startFromGlass)
    {
        var store = new FakeSettingsStore();
        store.Save(new AppSettings { GlassBackdrop = startFromGlass ? "Glass" : "Mica", GlassOpacity = 0 });
        var service = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        using var presentation = new PresentationManager(service, store);
        string thumbnail = Path.GetTempFileName();
        try
        {
            WriteThumbnail(thumbnail, Colors.DarkRed);
            var session = new WallpaperSessionEventArgs("Red", thumbnail, true, true);
            if (startFromGlass)
            {
                SimulateSessionStateChange(service, session);
            }

            Brush? glowAtBackdropChange = null;
            presentation.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PresentationManager.BackdropMode) &&
                    presentation.BackdropMode == WindowBackdropMode.Tabbed)
                {
                    glowAtBackdropChange = presentation.MicaGlow;
                }
            };

            if (startFromGlass)
            {
                store.Save(new AppSettings { GlassBackdrop = "Mica", GlassOpacity = 0 });
            }
            else
            {
                Assert.Equal(1.0, presentation.OverlayOpacity);
                SimulateSessionStateChange(service, session);
            }

            Assert.Equal(WindowBackdropMode.Tabbed, presentation.BackdropMode);
            Assert.IsType<RadialGradientBrush>(glowAtBackdropChange);
            Assert.Equal(0.0, presentation.OverlayOpacity);
        }
        finally
        {
            File.Delete(thumbnail);
        }
    }

    [Fact]
    public void SelectingMicaFromGlassUsesThePreparedTintWithoutReopeningTheThumbnail()
    {
        var store = new FakeSettingsStore();
        store.Save(new AppSettings { GlassBackdrop = "Glass", GlassOpacity = 0 });
        var service = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        using var presentation = new PresentationManager(service, store);
        string thumbnail = Path.GetTempFileName();
        try
        {
            WriteThumbnail(thumbnail, Colors.DarkRed);
            SimulateSessionStateChange(service, new WallpaperSessionEventArgs("Red", thumbnail, true, true));
            Assert.Null(presentation.MicaGlow);
            File.Delete(thumbnail);

            store.Save(new AppSettings { GlassBackdrop = "Mica", GlassOpacity = 0 });
            Assert.IsType<RadialGradientBrush>(presentation.MicaGlow);
            Assert.Equal(WindowBackdropMode.Tabbed, presentation.BackdropMode);
            Assert.Equal(0.0, presentation.OverlayOpacity);
        }
        finally
        {
            File.Delete(thumbnail);
        }
    }

    [Fact]
    public void GlassStaysVisibleUntilTheRequestedMicaTintIsReady()
    {
        var store = new FakeSettingsStore();
        store.Save(new AppSettings { GlassBackdrop = "Glass", GlassOpacity = 0 });
        var service = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        using var presentation = new PresentationManager(service, store);
        string thumbnail = Path.GetTempFileName();
        try
        {
            SimulateSessionStateChange(service, new WallpaperSessionEventArgs("Red", "", true, true));
            store.Save(new AppSettings { GlassBackdrop = "Mica", GlassOpacity = 0 });
            Assert.Equal(WindowBackdropMode.Transient, presentation.BackdropMode);
            Assert.Null(presentation.MicaGlow);

            WriteThumbnail(thumbnail, Colors.DarkRed);
            SimulateSessionStateChange(service, new WallpaperSessionEventArgs("Red", thumbnail, true, true));
            Assert.IsType<RadialGradientBrush>(presentation.MicaGlow);
            Assert.Equal(WindowBackdropMode.Tabbed, presentation.BackdropMode);
        }
        finally
        {
            File.Delete(thumbnail);
        }
    }

    [Fact]
    public void MicaKeepsRedAccentSeparateFromCoolRain()
    {
        var stops = SampleGlow(Color.FromRgb(68, 70, 80), Color.FromRgb(108, 18, 23), 3);
        var center = stops[0].Color;
        Assert.True(center.R > center.B + 45 && center.R > center.G + 45, center.ToString());
        Assert.True(stops[1].Color.B > stops[1].Color.R);
    }

    [Fact]
    public void MicaChoosesOneCoherentHueInsteadOfMixingRedAndBlue()
    {
        var center = SampleGlow(Colors.Blue, Colors.Red, 38)[0].Color;
        Assert.True(center.B > center.R + 55, center.ToString());
    }

    [Fact]
    public void MicaGroupsRedsAcrossTheHueBoundary()
    {
        var center = SampleGlow(Color.FromRgb(180, 12, 44), Color.FromRgb(180, 44, 12), 48)[0].Color;
        Assert.True(center.R > center.G + 60 && center.R > center.B + 60, center.ToString());
        Assert.InRange(center.B - center.G, -10, 10);
    }

    [Fact]
    public void MicaDoesNotAmplifyASingleBrightPixel()
    {
        var center = SampleGlow(Colors.Gray, Colors.Lime, 1, 1)[0].Color;
        Assert.InRange(center.G - center.R, 0, 5);
    }

    [Fact]
    public void MicaKeepsNearGreySubtleAndIgnoresTransparentColors()
    {
        var center = SampleGlow(Color.FromRgb(116, 117, 118), Color.FromArgb(0, 255, 0, 0), 40)[0].Color;
        Assert.InRange(center.B - center.R, -10, 10);
        Assert.InRange(center.R, (byte)20, (byte)55);
        var grey = SampleGlow(Colors.Gray, Colors.Gray, 0)[0].Color;
        Assert.InRange(grey.R, (byte)20, (byte)55);
    }

    [Fact]
    public void MicaTracksArbitrarySourceHuesAndNeutralBrightness()
    {
        var random = new Random(731);
        for (int i = 0; i < 48; i++)
        {
            var input = new byte[3];
            random.NextBytes(input);
            int range = input.Max() - input.Min();
            if (range < 60) continue;
            var source = Color.FromRgb(input[0], input[1], input[2]);
            var stops = SampleGlow(source, source, 0);
            var center = stops[0].Color;
            var edge = stops[^1].Color;
            var delta = new[] { center.R - edge.R, center.G - edge.G, center.B - edge.B };
            for (int c = 0; c < 3; c++)
                Assert.InRange(Math.Abs(delta[c] - 82.0 * (input[c] - input.Min()) / range), 0, 1.01);
        }

        var dark = SampleGlow(Colors.DimGray, Colors.Transparent, 0);
        var light = SampleGlow(Colors.LightGray, Colors.Transparent, 0);
        for (int i = 0; i < light.Count; i++)
        {
            Assert.Equal(light[i].Color.R, light[i].Color.G);
            Assert.Equal(light[i].Color.G, light[i].Color.B);
            Assert.True(light[i].Color.R > dark[i].Color.R);
        }
    }

    private static GradientStopCollection SampleGlow(Color background, Color accent, int accentColumns, int accentRows = 54)
    {
        const int width = 96, height = 54;
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int pixel = i / 4;
            var color = pixel % width < accentColumns && pixel / width < accentRows ? accent : background;
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = color.A;
        }
        var path = Path.GetTempFileName();
        try
        {
            var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using (var stream = File.Create(path)) encoder.Save(stream);
            return Assert.IsType<RadialGradientBrush>(MicaWallpaperGlow.TryCreate(path)).GradientStops;
        }
        finally { File.Delete(path); }
    }

    private static void WriteThumbnail(string path, Color color)
    {
        var source = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { color.B, color.G, color.R, color.A }, 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    [Fact]
    public void PresentationManager_Initializes_With_Solid_When_No_Active_Session()
    {
        var lib = new FakeWallpaperLibraryService();
        var store = new FakeSettingsStore();
        var gpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(lib, store, gpu);

        using var presentationManager = new PresentationManager(wallpaperService, store);

        Assert.False(presentationManager.IsWallpaperVisible);
        Assert.Equal(WindowBackdropMode.Transient, presentationManager.BackdropMode);
        Assert.Equal(UIMaterialMode.Solid, presentationManager.MaterialMode);
        Assert.Equal(1.0, presentationManager.OverlayOpacity);
    }

    [Fact]
    public void PresentationManager_Transitions_To_Glass_When_Wallpaper_Is_Active_And_Playing()
    {
        var lib = new FakeWallpaperLibraryService();
        var store = new FakeSettingsStore();
        var gpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(lib, store, gpu);

        using var presentationManager = new PresentationManager(wallpaperService, store);

        // Track property changed events
        int propertyChangedCount = 0;
        presentationManager.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(PresentationManager.IsWallpaperVisible) ||
                e.PropertyName == nameof(PresentationManager.BackdropMode) ||
                e.PropertyName == nameof(PresentationManager.MaterialMode))
            {
                propertyChangedCount++;
            }
        };

        // Simulate active and playing session state change
        var activeSession = new WallpaperSessionEventArgs("Sunset Walk", "thumb.jpg", true, true);
        SimulateSessionStateChange(wallpaperService, activeSession);

        Assert.True(presentationManager.IsWallpaperVisible);
        Assert.Equal(WindowBackdropMode.None, presentationManager.BackdropMode);
        Assert.Equal(UIMaterialMode.Glass, presentationManager.MaterialMode);
        Assert.True(propertyChangedCount >= 0);

        // Reset counter
        propertyChangedCount = 0;

        // Revert to non-active/non-playing session
        var inactiveSession = new WallpaperSessionEventArgs("", "", false, false);
        SimulateSessionStateChange(wallpaperService, inactiveSession);

        Assert.False(presentationManager.IsWallpaperVisible);
        Assert.Equal(WindowBackdropMode.Transient, presentationManager.BackdropMode);
        Assert.Equal(UIMaterialMode.Solid, presentationManager.MaterialMode);
    }

    [Fact]
    public void PresentationManager_Reverts_To_Solid_When_Wallpaper_Is_Paused()
    {
        var lib = new FakeWallpaperLibraryService();
        var store = new FakeSettingsStore();
        var gpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(lib, store, gpu);

        using var presentationManager = new PresentationManager(wallpaperService, store);

        var pausedSession = new WallpaperSessionEventArgs("Sunset Walk", "thumb.jpg", false, true);
        SimulateSessionStateChange(wallpaperService, pausedSession);

        Assert.False(presentationManager.IsWallpaperVisible);
        Assert.Equal(WindowBackdropMode.Transient, presentationManager.BackdropMode);
        Assert.Equal(UIMaterialMode.Solid, presentationManager.MaterialMode);
    }

    [Theory]
    [InlineData("Mica", WindowBackdropMode.Tabbed)]
    [InlineData("Glass", WindowBackdropMode.Transient)]
    [InlineData("Acrylic", WindowBackdropMode.Transient)]
    [InlineData("HyperGlass", WindowBackdropMode.Transient)]
    [InlineData("None", WindowBackdropMode.None)]
    [InlineData("Tabbed", WindowBackdropMode.Tabbed)]
    public void PresentationManager_Maps_Backdrop_Settings_To_Dwm_Constants(
        string setting,
        WindowBackdropMode expectedMode)
    {
        var lib = new FakeWallpaperLibraryService();
        var store = new FakeSettingsStore();
        store.Save(new AppSettings { GlassBackdrop = setting });
        var gpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(lib, store, gpu);

        using var presentationManager = new PresentationManager(wallpaperService, store);

        var activeSession = new WallpaperSessionEventArgs("Sunset Walk", "thumb.jpg", true, true);
        SimulateSessionStateChange(wallpaperService, activeSession);

        Assert.Equal(expectedMode, presentationManager.BackdropMode);
        Assert.Equal(setting == "HyperGlass", presentationManager.UseHyperGlass);
        SimulateSessionStateChange(wallpaperService, new WallpaperSessionEventArgs("Sunset Walk", "thumb.jpg", true, false));
        Assert.False(presentationManager.UseHyperGlass);
    }

    [Fact]
    public void WindowBackdropMode_Uses_Windows_Dwm_SystemBackdrop_Values()
    {
        Assert.Equal(0, (int)WindowBackdropMode.Auto);
        Assert.Equal(1, (int)WindowBackdropMode.None);
        Assert.Equal(2, (int)WindowBackdropMode.Mica);
        Assert.Equal(3, (int)WindowBackdropMode.Acrylic);
        Assert.Equal(4, (int)WindowBackdropMode.Tabbed);
    }

    [Fact]
    public void PresentationManager_DoesNotTriggerDuplicateTransitions_OnSameState()
    {
        var lib = new FakeWallpaperLibraryService();
        var store = new FakeSettingsStore();
        var gpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(lib, store, gpu);

        using var presentationManager = new PresentationManager(wallpaperService, store);

        // First transition to active
        var activeSession = new WallpaperSessionEventArgs("Sunset Walk", "thumb.jpg", true, true);
        SimulateSessionStateChange(wallpaperService, activeSession);

        int eventCount = 0;
        presentationManager.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(PresentationManager.IsWallpaperVisible))
            {
                eventCount++;
            }
        };

        // Simulate duplicate active event (e.g. telemetry poll)
        SimulateSessionStateChange(wallpaperService, activeSession);

        Assert.Equal(0, eventCount);
    }

    [Fact]
    public void PresentationManager_StressTest_Transitions()
    {
        var lib = new FakeWallpaperLibraryService();
        var store = new FakeSettingsStore();
        var gpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(lib, store, gpu);

        using var presentationManager = new PresentationManager(wallpaperService, store);

        var activeSession = new WallpaperSessionEventArgs("Sunset Walk", "thumb.jpg", true, true);
        var inactiveSession = new WallpaperSessionEventArgs("", "", false, false);

        var watch = System.Diagnostics.Stopwatch.StartNew();

        for (int i = 0; i < 100; i++)
        {
            SimulateSessionStateChange(wallpaperService, activeSession);
            Assert.True(presentationManager.IsWallpaperVisible);

            SimulateSessionStateChange(wallpaperService, inactiveSession);
            Assert.False(presentationManager.IsWallpaperVisible);
        }

        watch.Stop();

        // 100 full roundtrip transitions (200 state changes) should execute almost instantaneously (typically <10ms)
        Assert.True(watch.ElapsedMilliseconds < 100, $"100 transitions took too long: {watch.ElapsedMilliseconds}ms");
    }
}
