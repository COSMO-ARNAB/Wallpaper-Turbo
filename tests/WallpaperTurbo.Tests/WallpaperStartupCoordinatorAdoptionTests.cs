using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WallpaperTurbo.Core.Hardware;
using WallpaperTurbo.UI.Models;
using WallpaperTurbo.UI.Services;
using Xunit;

namespace WallpaperTurbo.Tests;

// Events declared in the fakes below implement interface contracts but are never raised by the
// fake itself.
#pragma warning disable CS0067

/// <summary>
/// Adopting an engine the UI did not launch. The engine learns which PID owns the UI only from the
/// <c>--ui-pid</c> argument on its own command line, and that is passed exactly once, by the
/// <see cref="WallpaperService"/> launch path. So an engine that outlives a UI restart keeps
/// excluding the *dead* UI's process id: the new UI's windows are no longer recognised as its own,
/// and maximizing the app pauses the wallpaper it is supposed to be showing.
/// </summary>
public class WallpaperStartupCoordinatorAdoptionTests
{
    // The isolated Windows harness supplies a live pipe. Never target the installed engine.
    [Fact]
    public async Task ReopenIsolatedBridge()
    {
        var directory = Environment.GetEnvironmentVariable("WT_TEST_BRIDGE_DIR");
        if (string.IsNullOrEmpty(directory)) return;
        var path = Path.Combine(directory, "test-state", "active_state.json");
        var store = new FakeSettingsStore(new AppSettings { UseRustEngine = true, MuteAudio = false });
        var library = new FakeWallpaperLibraryService();
        library.Wallpapers.Add(new WallpaperEntry { Id = "b", Title = "Test B", Video = "b.mp4" });
        var service = new WallpaperService(library, store, new FakeGpuPreferenceService(),
            Path.Combine(directory, "WallpaperTurbo.AppRunner.exe"))
        {
            StateFilePathProvider = () => path,
            SupervisorProbe = () => true
        };
        var coordinator = new WallpaperStartupCoordinator(library, service, store)
        {
            StateFilePathProvider = () => path,
            LaunchPlayback = _ => throw new InvalidOperationException("Unexpected relaunch")
        };
        var result = await coordinator.EnsureWallpaperRunningAsync();
        Assert.True(result.IsEngineRunning);
        Assert.Equal("b", result.ActiveWallpaper?.Id);
        Assert.True(await service.IsReadyIpcAsync(1));
        Assert.False(await service.IsReadyIpcAsync(2));
    }

    private sealed class FakeSettingsStore : ISettingsStore
    {
        private AppSettings _settings;

        public FakeSettingsStore(AppSettings settings) => _settings = settings;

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
        public List<WallpaperEntry> Wallpapers { get; } = new();

        public event EventHandler<WallpaperEntry>? MetadataChanged;
        public Task<IReadOnlyList<WallpaperEntry>> GetWallpapersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WallpaperEntry>>(Wallpapers);
        public Task<WallpaperEntry> ImportWallpaperAsync(string sourceFilePath, Action<WallpaperEntry> onThumbnailCompleted, CancellationToken cancellationToken = default, IProgress<ImportProgress>? progress = null)
            => throw new NotImplementedException();
        public Task ShutdownAsync() => Task.CompletedTask;
        public Task<bool> DeleteWallpaperAsync(string guid, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<bool> UpdateWallpaperMetadataAsync(string guid, string? title, string? author, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    /// <summary>Stands in for a live AppRunner, recording what the UI asked it to do.</summary>
    private sealed class FakeEngineIpc
    {
        public List<string> Commands { get; } = new();

        public Task<string> Handle(string command)
        {
            Commands.Add(command);
            return Task.FromResult(command == "ping" ? "pong" : "success");
        }
    }

    /// <summary>
    /// Writes a state file that names <paramref name="enginePid"/> as the live engine, stamped now
    /// so it passes the coordinator's 5-minute freshness check.
    /// </summary>
    private static string WriteStateFile(string dir, int enginePid, int wallpaperIndex, bool isReady = true)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "active_state.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            ProcessId = enginePid,
            ActiveWallpaperIndex = wallpaperIndex,
            ActiveWallpaperTitle = "First",
            IsPlaying = true,
            IsReady = isReady,
            IpcPipeName = $"WallpaperTurbo_IPC_{enginePid}",
            UpdatedAtUtc = DateTime.UtcNow
        }));
        return path;
    }

    [Fact]
    public async Task ColdStart_WaitsForTheSelectedWallpaperToDisplayAFrame()
    {
        const int enginePid = 424242;
        var dir = Path.Combine(Path.GetTempPath(), "wt-cold-start-" + Guid.NewGuid().ToString("N"));
        var statePath = WriteStateFile(dir, enginePid, wallpaperIndex: 1, isReady: false);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var library = new FakeWallpaperLibraryService();
            library.Wallpapers.Add(new WallpaperEntry { Id = "wp-1", Title = "First", Video = "a.mp4" });
            var store = new FakeSettingsStore(new AppSettings { AutoStartWallpaperEngine = true });
            var service = new WallpaperService(library, store, new FakeGpuPreferenceService());
            service.IpcCommandOverride = new FakeEngineIpc().Handle;
            bool launched = false;
            var coordinator = new WallpaperStartupCoordinator(library, service, store)
            {
                StateFilePathProvider = () => statePath,
                AppRunnerPidProbe = () => launched ? new HashSet<int> { enginePid } : new(),
                LaunchPlayback = _ => Task.FromResult(launched = true),
                OnBatteryProbe = () => false
            };

            var startup = coordinator.EnsureWallpaperRunningAsync(cancellation.Token);
            Assert.NotSame(startup, await Task.WhenAny(startup, Task.Delay(250)));
            WriteStateFile(dir, enginePid, wallpaperIndex: 2);
            Assert.NotSame(startup, await Task.WhenAny(startup, Task.Delay(250)));
            WriteStateFile(dir, enginePid + 1, wallpaperIndex: 1);
            Assert.NotSame(startup, await Task.WhenAny(startup, Task.Delay(250)));
            WriteStateFile(dir, enginePid, wallpaperIndex: 1);
            Assert.True((await startup.WaitAsync(TimeSpan.FromSeconds(3))).IsEngineRunning);
        }
        finally
        {
            cancellation.Cancel();
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// The regression: the engine is alive and gets adopted, so nothing ever passes it a fresh
    /// <c>--ui-pid</c>. Unless adoption tells it over IPC, its foreground watcher keeps excluding a
    /// process id that no longer exists.
    /// </summary>
    [Fact]
    public async Task AdoptingARunningEngine_TellsItTheCurrentUiProcessId()
    {
        const int enginePid = 424242;
        var dir = Path.Combine(Path.GetTempPath(), "wt-adopt-" + Guid.NewGuid().ToString("N"));
        var statePath = WriteStateFile(dir, enginePid, wallpaperIndex: 1);

        try
        {
            var library = new FakeWallpaperLibraryService();
            library.Wallpapers.Add(new WallpaperEntry
            {
                Id = "wp-1", Title = "First", Video = "a.mp4", Thumbnail = "first.jpg"
            });

            var store = new FakeSettingsStore(new AppSettings { RememberLastWallpaper = false });
            var ipc = new FakeEngineIpc();

            var wallpaperService = new WallpaperService(library, store, new FakeGpuPreferenceService());
            wallpaperService.IpcCommandOverride = ipc.Handle;

            var coordinator = new WallpaperStartupCoordinator(library, wallpaperService, store)
            {
                StateFilePathProvider = () => statePath,
                AppRunnerPidProbe = () => new HashSet<int> { enginePid },
                // Adoption must not need this; a launch would mean adoption failed.
                LaunchPlayback = _ => throw new InvalidOperationException("must adopt, not launch")
            };

            var result = await coordinator.EnsureWallpaperRunningAsync();

            Assert.True(result.IsEngineRunning);
            Assert.Equal("First", result.ActiveWallpaper!.Title);
            Assert.Equal("first.jpg", wallpaperService.ActiveSession?.ThumbnailPath);

            // The whole point: the adopted engine is told who the UI is now.
            Assert.Contains($"ui-pid {Environment.ProcessId}", ipc.Commands);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// The announcement is worthless if it arrives before the engine has proved it can answer:
    /// the ping is what establishes there is a pipe to talk to at all.
    /// </summary>
    [Fact]
    public async Task TheProcessIdIsAnnouncedAfterTheLivenessPing()
    {
        const int enginePid = 424243;
        var dir = Path.Combine(Path.GetTempPath(), "wt-adopt-" + Guid.NewGuid().ToString("N"));
        var statePath = WriteStateFile(dir, enginePid, wallpaperIndex: 1);

        try
        {
            var library = new FakeWallpaperLibraryService();
            library.Wallpapers.Add(new WallpaperEntry { Id = "wp-1", Title = "First", Video = "a.mp4" });

            var store = new FakeSettingsStore(new AppSettings { RememberLastWallpaper = false, PauseOnMaximized = true, MuteAudio = true });
            var ipc = new FakeEngineIpc();

            var wallpaperService = new WallpaperService(library, store, new FakeGpuPreferenceService());
            wallpaperService.IpcCommandOverride = ipc.Handle;

            var coordinator = new WallpaperStartupCoordinator(library, wallpaperService, store)
            {
                StateFilePathProvider = () => statePath,
                AppRunnerPidProbe = () => new HashSet<int> { enginePid },
                LaunchPlayback = _ => throw new InvalidOperationException("must adopt, not launch")
            };

            await coordinator.EnsureWallpaperRunningAsync();

            Assert.Equal(new[] { "ping", $"ui-pid {Environment.ProcessId}", "pause-mode Maximized", "mute true" }, ipc.Commands);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AdoptingARunningEngine_SyncsDisabledPauseModeAndUnmutedAudio()
    {
        const int enginePid = 424244;
        var dir = Path.Combine(Path.GetTempPath(), "wt-adopt-" + Guid.NewGuid().ToString("N"));
        var statePath = WriteStateFile(dir, enginePid, wallpaperIndex: 1);

        try
        {
            var library = new FakeWallpaperLibraryService();
            library.Wallpapers.Add(new WallpaperEntry { Id = "wp-1", Title = "First", Video = "a.mp4" });

            var store = new FakeSettingsStore(new AppSettings { RememberLastWallpaper = false, PauseOnMaximized = false, MuteAudio = false });
            var ipc = new FakeEngineIpc();

            var wallpaperService = new WallpaperService(library, store, new FakeGpuPreferenceService());
            wallpaperService.IpcCommandOverride = ipc.Handle;

            var coordinator = new WallpaperStartupCoordinator(library, wallpaperService, store)
            {
                StateFilePathProvider = () => statePath,
                AppRunnerPidProbe = () => new HashSet<int> { enginePid },
                LaunchPlayback = _ => throw new InvalidOperationException("must adopt, not launch")
            };

            await coordinator.EnsureWallpaperRunningAsync();

            Assert.Contains("pause-mode None", ipc.Commands);
            Assert.Contains("mute false", ipc.Commands);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
