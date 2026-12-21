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

    [Fact]
    public void LegacyLayoutMigratesWithoutLosingAppearanceOrUnknownData()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"Layout":"Techie","GlassBackdrop":"Acrylic","GlassOpacity":0.23,"LastActiveWallpaperId":"abc","future":{"nested":42}}""", new System.Text.UTF8Encoding(true));
            var store = new JsonSettingsStore(path);
            var settings = store.Load();
            Assert.Equal("Minimal", settings.Layout);
            Assert.Equal("Acrylic", settings.GlassBackdrop);
            Assert.Equal(23, settings.GlassOpacity);
            Assert.Equal("abc", settings.LastActiveWallpaperId);
            Assert.Contains("Techie", File.ReadAllText(path + ".pre-minimal.bak"));
            store.Save(settings);
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(42, json.RootElement.GetProperty("future").GetProperty("nested").GetInt32());
            Assert.Equal("Minimal", json.RootElement.GetProperty("Layout").GetString());
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".pre-minimal.bak");
        }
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
    public void MonitorAssignmentsPersistByDeviceWithoutSharingMutableSettings()
    {
        var path = Path.GetTempFileName();
        try
        {
            var store = new JsonSettingsStore(path);
            var settings = store.Load();
            settings.DisplayArrangement = "per-monitor";
            settings.MonitorWallpapers[@"\\.\DISPLAY2"] = "wallpaper-b";
            store.Save(settings);
            settings.MonitorWallpapers.Clear();
            Assert.Equal("wallpaper-b", store.Load().MonitorWallpapers[@"\\.\display2"]);
            var saved = new JsonSettingsStore(path).Load();
            Assert.Equal("per-monitor", saved.DisplayArrangement);
            Assert.Equal("wallpaper-b", saved.MonitorWallpapers[@"\\.\DISPLAY2"]);
        }
        finally { File.Delete(path); }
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

    [Fact]
    public async Task HybridPreferencesAreBoundedAndRequireCapabilities()
    {
        var prefs = new AppSettings { WallpaperVolume = 150, DisplayArrangement = "span --bad", AutoMuteConcurrent = false };
        Assert.Equal(" --volume 100 --audio-auto-mute false --arrangement duplicate", WallpaperService.BridgeOptions(prefs));
        var sent = new List<string>();
        var service = new WallpaperService(new StubLibraryService(), new StubSettingsStore(prefs), new StubGpuPreferenceService())
        {
            SupervisorProbe = () => true,
            IpcCommandOverride = cmd =>
            {
                sent.Add(cmd);
                return Task.FromResult(cmd == "capabilities" ? "v1 telemetry arrangement audio" : "success");
            }
        };
        prefs.DisplayArrangement = "span";
        prefs.WallpaperVolume = 34;
        await service.SyncBridgeOptionsAsync(prefs);
        Assert.Equal(new[] { "capabilities", "volume 34", "audio-auto-mute false", "arrangement span" }, sent);
        sent.Clear();
        await service.SyncBridgeOptionsAsync(prefs, nameof(AppSettings.WallpaperVolume));
        Assert.Equal(new[] { "capabilities", "volume 34" }, sent);
        sent.Clear();
        service.IpcCommandOverride = cmd => { sent.Add(cmd); return Task.FromResult("error: unknown command"); };
        await service.SyncBridgeOptionsAsync(prefs);
        Assert.Equal(new[] { "capabilities" }, sent);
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
