using System.Collections.ObjectModel;
using WallpaperTurbo.Core.Hardware;
using WallpaperTurbo.UI.Models;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.ViewModels;

namespace WallpaperTurbo.Tests;

#pragma warning disable CS0067

public class DashboardViewModelRecentPreviewTests
{
    private sealed class FakeSettingsStore : ISettingsStore
    {
        public event EventHandler<AppSettings>? SettingsChanged;
        public AppSettings Load() => new();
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
        public Task<IReadOnlyList<WallpaperEntry>> GetWallpapersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WallpaperEntry>>(Array.Empty<WallpaperEntry>());
        public Task<WallpaperEntry> ImportWallpaperAsync(string sourceFilePath, Action<WallpaperEntry> onThumbnailCompleted, CancellationToken cancellationToken = default, IProgress<ImportProgress>? progress = null)
            => throw new NotImplementedException();
        public Task ShutdownAsync() => Task.CompletedTask;
        public Task<bool> DeleteWallpaperAsync(string guid, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> UpdateWallpaperMetadataAsync(string guid, string? title, string? author, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    [Fact]
    public void RecentPreview_IsPersistentObservableCollection_UpdatedInPlaceAcrossWallpaperChanges()
    {
        var store = new FakeSettingsStore();
        var wallpaperService = new WallpaperService(new FakeWallpaperLibraryService(), store, new FakeGpuPreferenceService())
        {
            AppRunnerProcessProbe = () => false
        };
        using var vm = new DashboardViewModel(wallpaperService, new DiagnosticsService(), store, null, _ => { });

        var preview = Assert.IsAssignableFrom<ObservableCollection<WallpaperEntry>>(vm.RecentPreview);
        for (int i = 1; i <= 6; i++)
        {
            vm.RegisterPlayedWallpaper(new WallpaperEntry { Id = $"wp-{i}", Title = $"Wallpaper {i}" });
        }

        Assert.Same(preview, vm.RecentPreview);
        Assert.Equal(5, preview.Count);
        Assert.Equal(new[] { "wp-6", "wp-5", "wp-4", "wp-3", "wp-2" }, preview.Select(w => w.Id));

        vm.RegisterPlayedWallpaper(preview[2]);
        Assert.Same(preview, vm.RecentPreview);
        Assert.Equal(new[] { "wp-4", "wp-6", "wp-5", "wp-3", "wp-2" }, preview.Select(w => w.Id));
    }
}
