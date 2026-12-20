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

#pragma warning disable CS0067

public class HybridEngineTests
{
    private sealed class StubSettingsStore : ISettingsStore
    {
        private AppSettings _settings;
        public StubSettingsStore(AppSettings settings) => _settings = settings;
        public event EventHandler<AppSettings>? SettingsChanged;
        public AppSettings Load() => _settings;
        public void Save(AppSettings settings) => _settings = settings;
    }

    private sealed class StubGpuPreferenceService : IGpuPreferenceService
    {
        public void SetGpuPreference(string exePath, GpuPreference mode) { }
        public GpuPreference GetGpuPreference(string exePath) => GpuPreference.Auto;
    }

    private sealed class StubLibraryService : IWallpaperLibraryService
    {
        public List<WallpaperEntry> Wallpapers { get; } = new() { new WallpaperEntry { Id = "wp-1", Title = "First", Video = "a.mp4" } };
        public event EventHandler<WallpaperEntry>? MetadataChanged;
        public Task<IReadOnlyList<WallpaperEntry>> GetWallpapersAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<WallpaperEntry>>(Wallpapers);
        public Task<WallpaperEntry> ImportWallpaperAsync(string sourceFilePath, Action<WallpaperEntry> onThumbnailCompleted, CancellationToken ct = default, IProgress<ImportProgress>? progress = null) => throw new NotImplementedException();
        public Task ShutdownAsync() => Task.CompletedTask;
        public Task<bool> DeleteWallpaperAsync(string guid, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> UpdateWallpaperMetadataAsync(string guid, string? title, string? author, CancellationToken ct = default) => Task.FromResult(false);
    }

    private static string WriteStateVariant(string path, string kind)
    {
        var map = new Dictionary<string, object>
        {
            ["ProcessId"] = 42,
            ["ActiveWallpaperIndex"] = 1,
            ["ActiveWallpaperTitle"] = "First",
            ["IsPlaying"] = true,
            ["IsReady"] = true,
            ["IpcPipeName"] = "WallpaperTurbo_IPC_42"
        };
        if (kind == "invalid") map["UpdatedAtUtc"] = "not-a-timestamp";
        else if (kind == "4m") map["UpdatedAtUtc"] = DateTimeOffset.UtcNow.AddMinutes(-4).ToString("o");
        else if (kind == "6m") map["UpdatedAtUtc"] = DateTimeOffset.UtcNow.AddMinutes(-6).ToString("o");
        else if (kind == "11m") map["UpdatedAtUtc"] = DateTimeOffset.UtcNow.AddMinutes(-11).ToString("o");
        File.WriteAllText(path, JsonSerializer.Serialize(map));
        return path;
    }

    [Theory]
    [InlineData("absent", true, false)]
    [InlineData("invalid", true, false)]
    [InlineData("4m", true, true)]
    [InlineData("6m", false, true)]
    [InlineData("11m", false, false)]
    public async Task StateFreshnessRulesRemainDistinctAcrossReaders(string variant, bool expectedCoordinatorAdopted, bool expectedServiceValid)
    {
        var path = Path.GetTempFileName();
        try
        {
            WriteStateVariant(path, variant);
            var library = new StubLibraryService();
            var store = new StubSettingsStore(new AppSettings { AutoStartWallpaperEngine = false });
            var service = new WallpaperService(library, store, new StubGpuPreferenceService())
            {
                StateFilePathProvider = () => path,
                AppRunnerProcessProbe = () => true,
                IsRunnerPid = pid => pid == 42,
                SupervisorProbe = () => false,
                IpcCommandOverride = cmd => Task.FromResult(cmd == "ping" ? "pong" : "success")
            };
            var coordinator = new WallpaperStartupCoordinator(library, service, store)
            {
                StateFilePathProvider = () => path,
                AppRunnerPidProbe = () => new HashSet<int> { 42 },
                LaunchPlayback = _ => Task.FromResult(false)
            };

            var startup = await coordinator.EnsureWallpaperRunningAsync();
            Assert.Equal(expectedCoordinatorAdopted, startup.IsEngineRunning);

            // Exercise WallpaperService.ValidateStateFile independently (10-minute rule, requires valid timestamp).
            var pollService = new WallpaperService(library, store, new StubGpuPreferenceService())
            {
                StateFilePathProvider = () => path,
                AppRunnerProcessProbe = () => true,
                IsRunnerPid = pid => pid == 42,
                SupervisorProbe = () => false
            };
            await pollService.GetInitialWallpapersAsync();
            Assert.True(pollService.IsEngineRunning());
            Assert.Equal(expectedServiceValid, pollService.IsFrameReady);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RustRequiresExplicitOptInAndSurvivesStoreCloning()
    {
        var path = Path.GetTempFileName();
        try
        {
            var store = new JsonSettingsStore(path);
            var settings = store.Load();
            Assert.False(settings.UseRustEngine);
            settings.UseRustEngine = true;
            store.Save(settings);
            Assert.True(store.Load().UseRustEngine);
            Assert.True(new JsonSettingsStore(path).Load().UseRustEngine);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(42, "unique", 2, true, true)]
    [InlineData(43, "unique", 2, true, false)]
    [InlineData(42, "stale", 2, true, false)]
    [InlineData(42, "unique", 1, true, false)]
    [InlineData(42, "unique", 2, false, false)]
    public void RequiresConsistentSnapshot(int pid, string pipe, int index, bool ready, bool expected)
    {
        var state = System.Text.Json.JsonSerializer.SerializeToElement(new {
            ProcessId = pid, IpcPipeName = pipe, ActiveWallpaperIndex = index, IsReady = ready
        });
        Assert.Equal(expected, HybridSession.Matches(state, 42, "unique", 2));
    }

    [Fact]
    public async Task PowerPolicyTransferDisablesWpfGatingOnlyAfterAckAndRestoresOnRollback()
    {
        var sent = new List<string>();
        bool daemonAlive = true;
        var library = new StubLibraryService();
        var store = new StubSettingsStore(new AppSettings { BatterySaverEnabled = true });
        var service = new WallpaperService(library, store, new StubGpuPreferenceService())
        {
            AppRunnerProcessProbe = () => true,
            SupervisorProbe = () => true,
            IpcCommandOverride = cmd =>
            {
                sent.Add(cmd);
                if (cmd.StartsWith("power-policy ", StringComparison.Ordinal))
                    return Task.FromResult(daemonAlive ? "ack: power-policy" : "error: unknown command: power-policy");
                return Task.FromResult("success");
            }
        };

        // Explicit ack transfers ownership to daemon.
        Assert.True(await service.TransferPowerPolicyAsync(true));
        Assert.True(service.IsDaemonPowerPolicyOwned);
        sent.Clear();

        using var power = new PowerManagementService(service, store)
        {
            OnBatteryProbe = () => true
        };
        power.EvaluatePowerState("on battery while daemon owns policy");
        await Task.Delay(100);
        // Must NOT send legacy pause/stop when daemon owns power policy.
        Assert.DoesNotContain("pause", sent);

        // Simulate rollback to legacy AppRunner (unknown command on power-policy sync).
        daemonAlive = false;
        store.Save(new AppSettings { BatterySaverEnabled = false });
        store.Save(new AppSettings { BatterySaverEnabled = true });
        Assert.False(await service.TransferPowerPolicyAsync(true));
        Assert.False(service.IsDaemonPowerPolicyOwned);

        sent.Clear();
        power.EvaluatePowerState("after rollback to legacy AppRunner");
        await Task.Delay(150);
        // Legacy WPF gating is restored and pauses AppRunner on battery.
        Assert.Contains("pause", sent);
    }
}
