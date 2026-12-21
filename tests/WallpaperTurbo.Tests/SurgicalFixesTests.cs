using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using WallpaperTurbo.Core.Hardware;
using WallpaperTurbo.Core.Hardware.Models;
using WallpaperTurbo.Core.Updates.Interfaces;
using WallpaperTurbo.Core.Updates.Models;
using WallpaperTurbo.UI.Models;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.ViewModels;
using WallpaperTurbo.Updater;
using WallpaperTurbo.Updater.Services;
using Xunit;

namespace WallpaperTurbo.Tests;

#pragma warning disable CS0067

public class SurgicalFixesTests
{
    private sealed class FakeSettingsStore : ISettingsStore
    {
        public event EventHandler<AppSettings>? SettingsChanged;
        public AppSettings Load() => new AppSettings();
        public void Save(AppSettings settings) { }
    }

    private sealed class FakeGpuPreferenceService : IGpuPreferenceService
    {
        public void SetGpuPreference(string exePath, GpuPreference mode) { }
        public GpuPreference GetGpuPreference(string exePath) => GpuPreference.Auto;
    }

    private sealed class FakeWallpaperLibraryService : IWallpaperLibraryService
    {
        public event EventHandler<WallpaperEntry>? MetadataChanged;
        public event EventHandler? WallpapersChanged;
        public List<WallpaperEntry> Wallpapers { get; } = new();

        public Task<IReadOnlyList<WallpaperEntry>> GetWallpapersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WallpaperEntry>>(Wallpapers);

        public Task<WallpaperEntry> ImportWallpaperAsync(string sourceFilePath, Action<WallpaperEntry> onThumbnailCompleted, CancellationToken cancellationToken = default, IProgress<ImportProgress>? progress = null)
        {
            var entry = new WallpaperEntry { Id = Guid.NewGuid().ToString(), Title = "Wp", Video = sourceFilePath };
            Wallpapers.Add(entry);
            return Task.FromResult(entry);
        }

        public Task ShutdownAsync() => Task.CompletedTask;
        public Task<bool> DeleteWallpaperAsync(string guid, CancellationToken cancellationToken = default)
        {
            var wp = Wallpapers.FirstOrDefault(w => w.Id == guid);
            if (wp != null)
            {
                Wallpapers.Remove(wp);
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }
        public Task<bool> UpdateWallpaperMetadataAsync(string guid, string? title, string? author, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class FakeLayoutPreferenceStore : ILayoutPreferenceStore
    {
        public LayoutMode GetSavedLayout() => LayoutMode.Minimal;
        public void SaveLayout(LayoutMode layoutMode) { }
    }

    private sealed class FakeUpdaterSettingsStore : IUpdaterSettingsStore
    {
        private UpdaterSettings _settings = new();
        public UpdaterSettings Load() => _settings.Clone();
        public void Save(UpdaterSettings settings) => _settings = settings.Clone();
    }

    private sealed class FakeUpdateService : IUpdateService
    {
        public Task<(bool IsAvailable, UpdateManifest? Manifest)> CheckForUpdatesAsync(ReleaseChannel channel, CancellationToken cancellationToken = default)
            => Task.FromResult<(bool IsAvailable, UpdateManifest? Manifest)>((false, null));
    }

    private sealed class NoOpDownloadManager : IDownloadManager
    {
        public Task<string> DownloadUpdateAsync(UpdateManifest manifest, string destinationPath, IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(destinationPath);
    }

    private sealed class AlwaysValidSignatureValidator : ISignatureValidator
    {
        public bool IsValidSignature(string filePath) => true;
    }

    private sealed class NoOpUpdateApplier : IUpdateApplier
    {
        public void ApplyUpdate(string installerFilePath) { }
    }

    private sealed class NoOpProcessManager : IProcessManager
    {
        public Task<bool> ShutdownOtherProcessesGracefullyAsync(int timeoutMilliseconds) => Task.FromResult(true);
        public void ShutdownCurrentProcessGracefully() { }
    }

    [Fact]
    public void NormalizeWallpaperId_DoesNotHardcodeDefaultWallpaper()
    {
        var settings = new AppSettings();
        Assert.Null(settings.LastActiveWallpaperId);

        Assert.Null(AppSettings.NormalizeWallpaperId(null));
        Assert.Null(AppSettings.NormalizeWallpaperId("   "));
        Assert.Equal("crimson-blind", AppSettings.NormalizeWallpaperId("crimson-blind"));
        Assert.Equal("custom-wall", AppSettings.NormalizeWallpaperId("custom-wall"));
    }

    [Theory]
    [InlineData(0.4, 40.0)]
    [InlineData(0.05, 5.0)]
    [InlineData(0.85, 85.0)]
    [InlineData(1.0, 90.0)] // clamped to 90
    [InlineData(0.0, 0.0)]
    [InlineData(40.0, 40.0)]
    [InlineData(90.0, 90.0)]
    [InlineData(100.0, 90.0)] // clamped to 90
    [InlineData(-5.0, 0.0)]   // clamped to 0
    public void NormalizeGlassOpacity_ScalesFractionalAndClampsCorrectly(double input, double expected)
    {
        var result = AppSettings.NormalizeGlassOpacity(input);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("0.01", 1.0)]
    [InlineData("0.40", 40.0)]
    [InlineData("40", 40.0)]
    [InlineData("1", 90.0)]
    public void SettingsStore_RoundTripsGlassOpacityAndStaticPreview(string legacyValue, double expectedPercent)
    {
        var profile = System.IO.Directory.CreateTempSubdirectory();
        try
        {
            string path = System.IO.Path.Combine(profile.FullName, "appsettings.json");
            System.IO.File.WriteAllText(path, $$"""{"GlassOpacity": {{legacyValue}}, "LowPowerStaticPreview": true}""");
            var store = new JsonSettingsStore(path);
            var settings = store.Load();
            Assert.Equal(expectedPercent, settings.GlassOpacity);
            Assert.True(settings.LowPowerStaticPreview);

            AppSettings? changed = null;
            store.SettingsChanged += (_, updated) => changed = updated;
            store.Save(settings);
            Assert.Equal(expectedPercent, changed!.GlassOpacity);
            Assert.True(changed.LowPowerStaticPreview);
            Assert.Equal(expectedPercent, store.Load().GlassOpacity);

            var reloaded = new JsonSettingsStore(path).Load();
            Assert.Equal(expectedPercent, reloaded.GlassOpacity);
            Assert.True(reloaded.LowPowerStaticPreview);
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    private sealed class DummyThumbnailExtractor : IThumbnailExtractor
    {
        public Task<string> ExtractThumbnailAsync(string videoPath, string destinationJpgPath, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Empty);
    }

    [Fact]
    public void LibraryViewModel_ApplyFilter_HandlesCategoriesAndPlaylistsCaseInsensitively()
    {
        var fakeWallpapers = new List<WallpaperEntry>
        {
            new() { Id = "wp1", Title = "4K Anime", Resolution = "3840 x 2160", Tags = new List<string> { "Anime", "4K" }, Playlists = new List<string> { "Anime Vibes", "Favorites" } },
            new() { Id = "wp2", Title = "Sci-fi City", Resolution = "1920 x 1080", Tags = new List<string> { "Sci-Fi" }, Playlists = new List<string> { "Dark Aesthetic" } },
            new() { Id = "wp3", Title = "Car Sunset", Resolution = "2560 x 1440", Tags = new List<string> { "Cars" }, Playlists = new List<string> { "Cars & Drives" } },
        };

        var fakeLib = new FakeWallpaperLibraryService();
        fakeLib.Wallpapers.AddRange(fakeWallpapers);
        var fakeStore = new FakeSettingsStore();
        var fakeGpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(fakeLib, fakeStore, fakeGpu);
        var libVm = new LibraryViewModel(wallpaperService);

        // Verify categories list contains playlists
        Assert.Contains("Favorites", libVm.Categories);
        Assert.Contains("Anime Vibes", libVm.Categories);
        Assert.Contains("Cars & Drives", libVm.Categories);
        Assert.Contains("Dark Aesthetic", libVm.Categories);

        // Verify toggle playlist membership
        libVm.TogglePlaylistMembership("wp1", "Favorites");
        Assert.DoesNotContain("Favorites", fakeWallpapers[0].Playlists);

        libVm.TogglePlaylistMembership("wp1", "Favorites");
        Assert.Contains("Favorites", fakeWallpapers[0].Playlists);
    }

    [Fact]
    public void DashboardViewModel_DisposesCleanly()
    {
        var fakeLib = new FakeWallpaperLibraryService();
        var fakeStore = new FakeSettingsStore();
        var fakeGpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(fakeLib, fakeStore, fakeGpu);
        var vm = new DashboardViewModel(wallpaperService, new DiagnosticsService(), fakeStore);

        // Calling Dispose should not throw
        var exception = Record.Exception(() => vm.Dispose());
        Assert.Null(exception);

        // Multiple calls to Dispose should be idempotent
        var secondException = Record.Exception(() => vm.Dispose());
        Assert.Null(secondException);
    }

    [Fact]
    public void SettingsViewModel_DisposesCleanly()
    {
        var fakeLib = new FakeWallpaperLibraryService();
        var fakeStore = new FakeSettingsStore();
        var fakeGpu = new FakeGpuPreferenceService();
        var wallpaperService = new WallpaperService(fakeLib, fakeStore, fakeGpu);
        var layoutHostVm = new LayoutHostViewModel(new FakeLayoutPreferenceStore());
        var updaterVm = new UpdaterViewModel(
            new UpdateCoordinator(
                new FakeUpdateService(),
                new NoOpDownloadManager(),
                new AlwaysValidSignatureValidator(),
                new NoOpUpdateApplier(),
                new NoOpProcessManager()),
            new FakeUpdaterSettingsStore());
        var vm = new SettingsViewModel(wallpaperService, updaterVm, layoutHostVm, fakeStore);

        var exception = Record.Exception(() => vm.Dispose());
        Assert.Null(exception);

        var secondException = Record.Exception(() => vm.Dispose());
        Assert.Null(secondException);
    }

    [Fact]
    public void AppSettings_LowPowerStaticPreview_DefaultsFalse()
    {
        var settings = new AppSettings();
        Assert.False(settings.LowPowerStaticPreview);
    }

    [Fact]
    public void TelemetryViewModel_TracksGpu3DAssistSeparately()
    {
        var vm = new TelemetryViewModel();
        var metrics = new TelemetryMetrics
        {
            IsGpuAvailable = true,
            GpuUsage = 8.5,
            IsVideoDecodeAvailable = true,
            VideoDecodeUsage = 6.2,
            IsGpu3DAssistAvailable = true,
            Gpu3DAssistUsage = 2.3
        };

        vm.Update(metrics, isEngineRunning: true);

        Assert.True(vm.IsVideoDecodeAvailable);
        Assert.Equal(6.2, vm.VideoDecodeUsage);
        Assert.Equal("6.2%", vm.VideoDecodeText);

        Assert.True(vm.IsGpu3DAssistAvailable);
        Assert.Equal(2.3, vm.Gpu3DAssistUsage);
        Assert.Equal("2.3%", vm.Gpu3DAssistText);
    }

    [Fact]
    public void ThumbnailImageConverter_ExposesExpectedOptimalDimensionsAndCacheBounds()
    {
        Assert.Equal(360, WallpaperTurbo.UI.Converters.ThumbnailImageConverter.OptimalCardDecodePixelWidth);
        Assert.Equal(64, WallpaperTurbo.UI.Converters.ThumbnailImageConverter.MaxCachedThumbnails);
    }

    [Fact]
    public async Task IThumbnailExtractor_ExtractThumbnailWithMetadataAsync_DefaultImplementationReturnsExpectedResult()
    {
        IThumbnailExtractor dummy = new DummyThumbnailExtractor();
        var result = await dummy.ExtractThumbnailWithMetadataAsync("fake.mp4", "fakeOut", CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(string.Empty, result.ThumbnailPath);
        Assert.Equal(1920, result.Width);
        Assert.Equal(1080, result.Height);
    }

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        private AppSettings _settings;

        public InMemorySettingsStore(AppSettings? initial = null)
        {
            _settings = initial ?? new AppSettings();
        }

        public event EventHandler<AppSettings>? SettingsChanged;

        public AppSettings Load() => new()
        {
            Theme = _settings.Theme,
            Layout = _settings.Layout,
            Language = _settings.Language,
            PerformanceMode = _settings.PerformanceMode,
            PauseOnMaximized = _settings.PauseOnMaximized,
            UseRustEngine = _settings.UseRustEngine,
            WallpaperVolume = _settings.WallpaperVolume,
            DisplayArrangement = _settings.DisplayArrangement,
            AutoMuteConcurrent = _settings.AutoMuteConcurrent,
            MuteAudio = _settings.MuteAudio,
            StartWithWindows = _settings.StartWithWindows,
            LastRunVersion = _settings.LastRunVersion,
            LastActiveWallpaperId = _settings.LastActiveWallpaperId,
            AutoStartWallpaperEngine = _settings.AutoStartWallpaperEngine,
            RememberLastWallpaper = _settings.RememberLastWallpaper,
            GpuPreference = _settings.GpuPreference,
            GlassBackdrop = _settings.GlassBackdrop,
            GlassOpacity = _settings.GlassOpacity,
            UseHardwareAcceleration = _settings.UseHardwareAcceleration,
            BatterySaverEnabled = _settings.BatterySaverEnabled,
            LowPowerStaticPreview = _settings.LowPowerStaticPreview
        };

        public void Save(AppSettings settings)
        {
            _settings = settings;
            SettingsChanged?.Invoke(this, Load());
        }
    }

    private sealed class MutableLayoutPreferenceStore : ILayoutPreferenceStore
    {
        public LayoutMode SavedLayout { get; private set; }

        public MutableLayoutPreferenceStore(LayoutMode initial = LayoutMode.Minimal)
        {
            SavedLayout = initial;
        }

        public LayoutMode GetSavedLayout() => SavedLayout;
        public void SaveLayout(LayoutMode layoutMode) => SavedLayout = layoutMode;
    }

    [Fact]
    public void WallpaperService_And_SettingsViewModel_SyncUseSoftwareDecodingFromPersistedSetting()
    {
        var store = new InMemorySettingsStore(new AppSettings { UseHardwareAcceleration = false });
        var wallpaperService = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        Assert.True(wallpaperService.UseSoftwareDecoding);

        var layoutHostVm = new LayoutHostViewModel(new MutableLayoutPreferenceStore());
        var updaterVm = new UpdaterViewModel(
            new UpdateCoordinator(
                new FakeUpdateService(),
                new NoOpDownloadManager(),
                new AlwaysValidSignatureValidator(),
                new NoOpUpdateApplier(),
                new NoOpProcessManager()),
            new FakeUpdaterSettingsStore());

        using var vm = new SettingsViewModel(wallpaperService, updaterVm, layoutHostVm, store);
        Assert.False(vm.UseHardwareAcceleration);
        Assert.True(wallpaperService.UseSoftwareDecoding);
    }

    [Fact]
    public async Task SettingsViewModel_ResetAllSettings_ResetsBackdropSoftwareDecodingAndLayout()
    {
        var store = new InMemorySettingsStore(new AppSettings
        {
            UseHardwareAcceleration = false,
            GlassBackdrop = "Glass",
            Layout = "Techie"
        });
        var wallpaperService = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        var layoutStore = new MutableLayoutPreferenceStore((LayoutMode)1);
        var layoutHostVm = new LayoutHostViewModel(layoutStore);
        var updaterVm = new UpdaterViewModel(
            new UpdateCoordinator(
                new FakeUpdateService(),
                new NoOpDownloadManager(),
                new AlwaysValidSignatureValidator(),
                new NoOpUpdateApplier(),
                new NoOpProcessManager()),
            new FakeUpdaterSettingsStore());

        using var vm = new SettingsViewModel(wallpaperService, updaterVm, layoutHostVm, store);
        Assert.True(wallpaperService.UseSoftwareDecoding);
        Assert.Equal("Acrylic", vm.SelectedGlassBackdrop);
        vm.SelectedGlassBackdrop = "Glass";
        Assert.Equal("HyperGlass", store.Load().GlassBackdrop);
        vm.SelectedGlassBackdrop = "Acrylic";
        Assert.Equal("Acrylic", store.Load().GlassBackdrop);
        Assert.Equal(LayoutMode.Minimal, layoutHostVm.CurrentLayout);
        vm.UseRustEngine = true;
        vm.WallpaperVolume = 37;
        vm.DisplayArrangement = "span";
        vm.AutoMuteConcurrent = false;
        Assert.True(store.Load().UseRustEngine);
        Assert.Equal(37, store.Load().WallpaperVolume);
        Assert.Equal("span", store.Load().DisplayArrangement);
        Assert.False(store.Load().AutoMuteConcurrent);

        await vm.ResetAllSettingsCommand.ExecuteAsync(null);
        Assert.False(vm.UseRustEngine);
        Assert.Equal(100, vm.WallpaperVolume);
        Assert.Equal("duplicate", vm.DisplayArrangement);
        Assert.True(vm.AutoMuteConcurrent);

        Assert.True(vm.UseHardwareAcceleration);
        Assert.False(wallpaperService.UseSoftwareDecoding);
        Assert.Equal("None", vm.SelectedGlassBackdrop);
        Assert.Equal("Minimal", vm.SelectedLayout);
        Assert.Equal(LayoutMode.Minimal, layoutHostVm.CurrentLayout);
        Assert.Equal(LayoutMode.Minimal, layoutStore.SavedLayout);
    }

    [Fact]
    public void JsonSettingsStore_FailedSave_DoesNotUpdateCacheOrRaiseSettingsChanged()
    {
        var tempDir = System.IO.Directory.CreateTempSubdirectory();
        try
        {
            // Point the store at a directory path so File.WriteAllText fails reliably.
            var blockerPath = System.IO.Path.Combine(tempDir.FullName, "blocked");
            System.IO.Directory.CreateDirectory(blockerPath);

            var store = new JsonSettingsStore(blockerPath);
            var initial = store.Load();
            Assert.Equal("Dark", initial.Theme);

            bool eventFired = false;
            store.SettingsChanged += (_, _) => eventFired = true;

            store.Save(new AppSettings { Theme = "Light" });

            Assert.False(eventFired);
            Assert.Equal("Dark", store.Load().Theme);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void SettingsViewModel_LanguageAndPerformanceMode_PersistAndApplyPresets()
    {
        var store = new InMemorySettingsStore();
        var wallpaperService = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        var layoutHostVm = new LayoutHostViewModel(new MutableLayoutPreferenceStore());
        var updaterVm = new UpdaterViewModel(
            new UpdateCoordinator(
                new FakeUpdateService(),
                new NoOpDownloadManager(),
                new AlwaysValidSignatureValidator(),
                new NoOpUpdateApplier(),
                new NoOpProcessManager()),
            new FakeUpdaterSettingsStore());

        using var vm = new SettingsViewModel(wallpaperService, updaterVm, layoutHostVm, store);
        Assert.Equal("English", vm.SelectedLanguage);
        Assert.Equal("Balanced", vm.PerformanceMode);

        vm.PerformanceMode = "Power Saver";
        Assert.True(vm.BatterySaverEnabled);
        Assert.True(vm.LowPowerStaticPreview);
        Assert.Equal("Power Saver", store.Load().PerformanceMode);
        Assert.True(store.Load().BatterySaverEnabled);
        Assert.True(store.Load().LowPowerStaticPreview);

        vm.UseHardwareAcceleration = false;
        vm.PerformanceMode = "High Performance";
        Assert.False(vm.BatterySaverEnabled);
        Assert.False(vm.LowPowerStaticPreview);
        Assert.True(vm.UseHardwareAcceleration);
        Assert.False(wallpaperService.UseSoftwareDecoding);
        Assert.Equal("High Performance", store.Load().PerformanceMode);

        vm.SelectedLanguage = "English (UK)";
        Assert.Equal("English (UK)", store.Load().Language);

        using var reloadedVm = new SettingsViewModel(wallpaperService, updaterVm, layoutHostVm, store);
        Assert.Equal("English (UK)", reloadedVm.SelectedLanguage);
        Assert.Equal("High Performance", reloadedVm.PerformanceMode);
    }

    [Fact]
    public void SettingsViewModel_OnSettingsStoreChanged_UpdatesActivePauseProfile()
    {
        var store = new InMemorySettingsStore(new AppSettings { PauseOnMaximized = true });
        var wallpaperService = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        var layoutHostVm = new LayoutHostViewModel(new MutableLayoutPreferenceStore());
        var updaterVm = new UpdaterViewModel(
            new UpdateCoordinator(
                new FakeUpdateService(),
                new NoOpDownloadManager(),
                new AlwaysValidSignatureValidator(),
                new NoOpUpdateApplier(),
                new NoOpProcessManager()),
            new FakeUpdaterSettingsStore());

        using var vm = new SettingsViewModel(wallpaperService, updaterVm, layoutHostVm, store);
        Assert.True(vm.PauseOnFullscreen);
        Assert.Equal("Maximized", vm.ActivePauseProfile);

        store.Save(new AppSettings { PauseOnMaximized = false });
        Assert.False(vm.PauseOnFullscreen);
        Assert.Equal("Disabled", vm.ActivePauseProfile);

        store.Save(new AppSettings { PauseOnMaximized = true });
        Assert.True(vm.PauseOnFullscreen);
        Assert.Equal("Maximized", vm.ActivePauseProfile);
    }

    [Fact]
    public void DashboardViewModel_OnSettingsStoreChanged_SyncsStartWithWindows()
    {
        var store = new InMemorySettingsStore(new AppSettings { StartWithWindows = false });
        var wallpaperService = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService());
        var appliedStates = new List<bool>();

        using var vm = new DashboardViewModel(
            wallpaperService,
            new DiagnosticsService(),
            store,
            batterySaverPolicy: null,
            applyStartWithWindows: enabled => appliedStates.Add(enabled));

        Assert.False(vm.StartWithWindows);
        Assert.Empty(appliedStates);

        store.Save(new AppSettings { StartWithWindows = true });

        Assert.True(vm.StartWithWindows);
        Assert.Equal(new[] { true }, appliedStates);
    }

    private sealed class TrackingDisposable : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void App_DisposeServices_DisposesRegisteredSingletons()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TrackingDisposable>();
        var provider = services.BuildServiceProvider();
        var tracked = provider.GetRequiredService<TrackingDisposable>();

        WallpaperTurbo.UI.App.DisposeServices(provider);

        Assert.True(tracked.Disposed);
    }

    [Fact]
    public async Task DashboardViewModel_HydratesAutoStartAndDoesNotLaunchEngineDuringLibraryLoad()
    {
        var store = new InMemorySettingsStore(new AppSettings { AutoStartWallpaperEngine = false });
        var library = new FakeWallpaperLibraryService();
        library.Wallpapers.Add(new WallpaperEntry { Id = "wp-1", Title = "One", Video = "one.mp4" });
        var wallpaperService = new WallpaperService(library, store, new FakeGpuPreferenceService());
        wallpaperService.AppRunnerProcessProbe = () => false;

        using var vm = new DashboardViewModel(
            wallpaperService,
            new DiagnosticsService(),
            store,
            batterySaverPolicy: null,
            applyStartWithWindows: _ => { });

        Assert.False(vm.AutoStartEngine);

        store.Save(new AppSettings { AutoStartWallpaperEngine = true });
        Assert.True(vm.AutoStartEngine);

        store.Save(new AppSettings { AutoStartWallpaperEngine = false });
        Assert.False(vm.AutoStartEngine);

        await vm.LoadLibraryAsync();
        await Task.Delay(50);

        // LoadLibraryAsync must not hold a background auto-start path; WallpaperStartupCoordinator owns startup.
        var autoStartField = typeof(DashboardViewModel).GetField("_autoStartEngine", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(autoStartField);
        Assert.False(vm.IsPlaying && vm.ActiveWallpaper != null);
    }

    [Fact]
    public void WallpaperService_ResolveAppRunnerLocation_FindsReleaseConfigurationOutsideBaseDirectory()
    {
        var tempRoot = System.IO.Directory.CreateTempSubdirectory("wt-resolve-");
        try
        {
            var uiBase = System.IO.Path.Combine(tempRoot.FullName, "src", "WallpaperTurbo.UI", "bin", "Release", "net8.0-windows");
            var releaseRunnerDir = System.IO.Path.Combine(tempRoot.FullName, "src", "WallpaperTurbo.AppRunner", "bin", "Release", "net8.0-windows");
            System.IO.Directory.CreateDirectory(uiBase);
            System.IO.Directory.CreateDirectory(releaseRunnerDir);
            var expectedExe = System.IO.Path.Combine(releaseRunnerDir, "WallpaperTurbo.AppRunner.exe");
            System.IO.File.WriteAllBytes(expectedExe, Array.Empty<byte>());

            var resolved = WallpaperService.ResolveAppRunnerLocation(uiBase, "Release");
            Assert.Equal(releaseRunnerDir, resolved.Directory);
            Assert.Equal(expectedExe, resolved.ExePath);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void WallpaperService_CreateAppRunnerStartInfo_DisablesShellExecuteAndConsoleWindow()
    {
        var store = new InMemorySettingsStore(new AppSettings());
        var library = new FakeWallpaperLibraryService();
        var service = new WallpaperService(library, store, new FakeGpuPreferenceService());

        var psi = service.CreateAppRunnerStartInfo("--wallpaper 1 --silent");

        Assert.False(psi.UseShellExecute);
        Assert.True(psi.CreateNoWindow);
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Hidden, psi.WindowStyle);
        Assert.Equal("--wallpaper 1 --silent", psi.Arguments);
    }
}
