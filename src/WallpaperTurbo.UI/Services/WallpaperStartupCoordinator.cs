using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WallpaperTurbo.UI.Models;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.Services.Power;
using WallpaperTurbo.UI.ViewModels;

namespace WallpaperTurbo.UI.Services;

public class StartupResult
{
    public bool IsEngineRunning { get; init; }
    public WallpaperEntry? ActiveWallpaper { get; init; }
    public bool TimedOut { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// True when startup deliberately did not launch the engine because Battery Saver is on and
    /// the machine is unplugged. <see cref="ActiveWallpaper"/> still carries the wallpaper that
    /// would have been launched, so the UI can say what is deferred.
    /// </summary>
    public bool SuppressedByBatterySaver { get; init; }
}

public class WallpaperStartupCoordinator
{
    /// <summary>Gap between readiness polls while waiting for the engine to come up.</summary>
    internal const int ReadinessPollIntervalMs = 50;

    /// <summary>Number of readiness polls before giving up.</summary>
    internal const int ReadinessMaxAttempts = 200;

    /// <summary>
    /// Total readiness budget, derived from the poll interval and attempt count so the value used
    /// in logs can never drift from the value actually waited.
    /// </summary>
    internal static readonly TimeSpan ReadinessTimeout =
        TimeSpan.FromMilliseconds((long)ReadinessPollIntervalMs * ReadinessMaxAttempts);

    private readonly WallpaperService _wallpaperService;
    private readonly ISettingsStore _settingsStore;
    private readonly IBatterySaverPolicy _batterySaverPolicy;
    private readonly object _startupLock = new();
    private Task<StartupResult>? _startupTask;

    /// <summary>
    /// Reads the live AC/battery state. Overridable so the battery-saver gate can be tested
    /// without depending on whether the test machine happens to be plugged in.
    /// </summary>
    internal Func<bool> OnBatteryProbe { get; set; } = PowerManagementService.IsOnBatteryPower;

    /// <summary>
    /// Returns the PIDs of live AppRunner processes. Overridable for the same reason as
    /// <see cref="WallpaperService.AppRunnerProcessProbe"/>: a real AppRunner is usually alive on a
    /// dev machine, and adoption would then decide the outcome of tests that are about something
    /// else entirely.
    /// </summary>
    internal Func<HashSet<int>> AppRunnerPidProbe { get; set; } = HybridSession.EnginePids;

    /// <summary>
    /// Location of the engine's active-state file. Overridable because the real path is
    /// machine-global: a test exercising adoption would otherwise adopt — or fail to adopt —
    /// whichever engine happens to be running on the developer's machine.
    /// </summary>
    internal Func<string> StateFilePathProvider { get; set; } = static () => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WallpaperTurbo",
        "active_state.json");

    /// <summary>
    /// Starts playback for a 1-based AppRunner index. Overridable because the real launch path is
    /// not inert: before it checks whether the AppRunner exe exists, it sends an IPC
    /// <c>swap {index}</c> to whatever engine is live on the machine — which would change the
    /// developer's visible wallpaper while running tests that are only about the decisions taken
    /// *before* a launch.
    /// </summary>
    internal Func<int, Task<bool>> LaunchPlayback { get; set; }

    public WallpaperStartupCoordinator(
        IWallpaperLibraryService libraryService,
        WallpaperService wallpaperService,
        ISettingsStore settingsStore,
        IBatterySaverPolicy? batterySaverPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(libraryService);
        _wallpaperService = wallpaperService ?? throw new ArgumentNullException(nameof(wallpaperService));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _batterySaverPolicy = batterySaverPolicy ?? new BatterySaverPolicy();
        LaunchPlayback = index => _wallpaperService.LaunchWallpaperAsync(index);
    }

    public Task<StartupResult> EnsureWallpaperRunningAsync(CancellationToken ct = default,
        Action? onLaunchStarting = null, bool retry = false)
    {
        StartupDiagnostics.LogWithMemory("EnsureWallpaperRunningAsync START");
        lock (_startupLock)
        {
            if (_startupTask is { IsCompleted: false } ||
                (!retry && _startupTask is { IsCompletedSuccessfully: true } && _startupTask.Result.IsEngineRunning))
            {
                StartupDiagnostics.LogWithMemory("EnsureWallpaperRunningAsync returning cached task");
                return _startupTask;
            }

            _startupTask = RunStartupAsync(ct, onLaunchStarting, retry);
            return _startupTask;
        }
    }

    private async Task<StartupResult> RunStartupAsync(CancellationToken ct, Action? onLaunchStarting, bool retry)
    {
        var sw = Stopwatch.StartNew();
        Log("Startup coordinator starting");
        _wallpaperService.SetStartupReconciliationPending(true);

        try
        {
            // 1. Load library (blocking for startup)
            Log("Loading wallpaper library");
            var wallpapers = await _wallpaperService.GetInitialWallpapersAsync().WaitAsync(ct);
            Log($"Library loaded: {wallpapers.Count} wallpapers in {sw.ElapsedMilliseconds}ms");

            if (wallpapers.Count == 0)
            {
                Log("No wallpapers available");
                return new StartupResult
                {
                    IsEngineRunning = false,
                    ActiveWallpaper = null,
                    TimedOut = false,
                    ErrorMessage = "No wallpapers available"
                };
            }

            // 2. Read settings: restore target + behavior gates
            var settings = _settingsStore.Load();
            var lastActiveId = settings.LastActiveWallpaperId;
            var autoStart = settings.AutoStartWallpaperEngine;
            var rememberLast = settings.RememberLastWallpaper;
            Log($"Settings: LastActiveWallpaperId={lastActiveId ?? "(none)"}, AutoStart={autoStart}, RememberLast={rememberLast}");

            // 3. If AppRunner is already running and valid, always adopt it — reflecting a
            // genuinely-running engine is not "starting" it, so this ignores the auto-start gate.
            // H1 cold-start gate fix: instrument TryAdopt so 30s budget is measurable; already-running
            // path skips LaunchWithReadinessCheck entirely (no double 10s).
            var tryAdoptSw = Stopwatch.StartNew();
            StartupDiagnostics.LogWithMemory("TryAdoptExistingSession START");
            var existingSession = await TryAdoptExistingSessionAsync(wallpapers, ct);
            StartupDiagnostics.LogWithMemory($"TryAdoptExistingSession END in {tryAdoptSw.ElapsedMilliseconds}ms: {(existingSession != null ? "adopted " + existingSession.Title : "no session")}");
            if (existingSession != null)
            {
                Log($"Adopted existing session: {existingSession.Title} in {sw.ElapsedMilliseconds}ms");
                StartupDiagnostics.LogWithMemory($"Startup coordinator adopted existing session in {sw.ElapsedMilliseconds}ms");
                return new StartupResult
                {
                    IsEngineRunning = true,
                    ActiveWallpaper = existingSession,
                    TimedOut = false
                };
            }

            // Do not compete with unattended recovery or repeat a failed fallback on UI reopen.
            if (_wallpaperService.IsSupervised || (!retry && _wallpaperService.BridgeFailed))
                return new StartupResult
                {
                    IsEngineRunning = false,
                    TimedOut = true,
                    ErrorMessage = _wallpaperService.IsSupervised
                        ? "Wallpaper recovery is in progress. Click Retry to reconnect."
                        : "Wallpaper playback failed. The desktop is static. Click Retry to start again."
                };

            // 4. No running engine. If auto-start is disabled, stop here — do NOT launch.
            if (!autoStart)
            {
                Log("Auto-start disabled — leaving engine stopped");
                return new StartupResult
                {
                    IsEngineRunning = false,
                    ActiveWallpaper = null,
                    TimedOut = false
                };
            }

            // 5. Pick the wallpaper to launch. The recent-history fallback is the primary
            // restore signal — most-recently-used first — so restore "just works" even on a
            // first run after upgrade before LastActiveWallpaperId is trusted. The trusted
            // LastActiveWallpaperId wins when present (engine-confirmed playback), and
            // "remember last wallpaper" off disables both restore paths (first library entry).
            var wallpaperToLaunch = ResolveWallpaperToLaunch(
                wallpapers, lastActiveId, rememberLast, GetRecentHistoryPath());
            Log($"Launching wallpaper: {wallpaperToLaunch.Title} (ID: {wallpaperToLaunch.Id})");

            // 6. Battery saver: decline to launch rather than launching and immediately stopping.
            // PowerManagementService would otherwise see the session go active and stop it ~500ms
            // later, after we had already paid for a process spawn, GPU init and a decoded first
            // frame — on battery — and shown the user a visible flash of wallpaper.
            var powerInputs = new PowerInputs(
                OnBattery: OnBatteryProbe(),
                BatterySaverEnabled: settings.BatterySaverEnabled,
                EngineRunning: false,          // step 3 established there is no adoptable engine
                SuppressedByBatterySaver: false);

            if (_batterySaverPolicy.SuppressesPlayback(powerInputs))
            {
                // Hand the resolved index to the resume path: nothing will play, so
                // StopPlaybackAsync never runs and LastActiveWallpaperIndex would stay -1.
                _wallpaperService.SetDeferredWallpaperIndex(ResolveLaunchIndex(wallpapers, wallpaperToLaunch));

                Log($"Auto-start suppressed by Battery Saver (on battery) — deferring {wallpaperToLaunch.Title}");
                StartupDiagnostics.LogWithMemory("Startup coordinator suppressed launch: Battery Saver active on battery");

                return new StartupResult
                {
                    IsEngineRunning = false,
                    ActiveWallpaper = wallpaperToLaunch,
                    TimedOut = false,
                    SuppressedByBatterySaver = true,
                    ErrorMessage = "Paused by Battery Saver — the wallpaper will resume when you plug in."
                };
            }

            var launchSw = Stopwatch.StartNew();
            StartupDiagnostics.LogWithMemory($"LaunchWithReadinessCheck START: {wallpaperToLaunch.Title} (ID: {wallpaperToLaunch.Id})");
            onLaunchStarting?.Invoke();
            var launchResult = await LaunchWithReadinessCheckAsync(wallpaperToLaunch, wallpapers, ct);
            StartupDiagnostics.LogWithMemory($"LaunchWithReadinessCheck END in {launchSw.ElapsedMilliseconds}ms: running={launchResult.IsEngineRunning}, timeout={launchResult.TimedOut}");
            Log($"Launch completed in {sw.ElapsedMilliseconds}ms: running={launchResult.IsEngineRunning}, timeout={launchResult.TimedOut}");

            return launchResult;
        }
        catch (OperationCanceledException)
        {
            Log("Startup cancelled");
            return new StartupResult
            {
                IsEngineRunning = false,
                ActiveWallpaper = null,
                TimedOut = false,
                ErrorMessage = "Startup cancelled"
            };
        }
        catch (Exception ex)
        {
            Log($"Startup failed: {ex.Message}");
            return new StartupResult
            {
                IsEngineRunning = false,
                ActiveWallpaper = null,
                TimedOut = false,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            _wallpaperService.SetStartupReconciliationPending(false);
        }
    }

    private async Task<WallpaperEntry?> TryAdoptExistingSessionAsync(
        IReadOnlyList<WallpaperEntry> wallpapers,
        CancellationToken ct)
    {
        // Check if AppRunner process exists
        var runnerPids = AppRunnerPidProbe();

        if (runnerPids.Count == 0)
        {
            Log("No AppRunner process found");
            return null;
        }

        Log($"Found {runnerPids.Count} AppRunner process(es)");

        // Validate active_state.json against any running AppRunner PID
        var state = await ReadAndValidateStateFileAsync(runnerPids, ct);
        if (state == null)
        {
            Log("active_state.json validation failed — stale state");
            _wallpaperService.ClearCachedIpcPipeName();
            return null;
        }

        if (!state.IsReady)
        {
            Log("Existing engine has not confirmed a displayed frame");
            return null;
        }

        // Reuse the validated snapshot for IPC instead of reading the state file again.
        _wallpaperService.UseAdoptedEnginePipe(state.IpcPipeName);
        var ipcOk = await _wallpaperService.PingIpcAsync();
        if (!ipcOk || (_wallpaperService.IsSupervised && !await _wallpaperService.IsReadyIpcAsync(state.ActiveWallpaperIndex)))
        {
            Log("IPC ping failed — engine not responsive");
            _wallpaperService.ClearCachedIpcPipeName();
            return null;
        }

        // This engine was launched by an earlier UI, so the PID on its command line is that dead
        // UI's. Correct it now the pipe has answered, otherwise its foreground watcher stops
        // recognising our windows and maximizing the app pauses the wallpaper.
        if (!await _wallpaperService.AnnounceUiProcessIdAsync())
        {
            // Not fatal: the engine is playing and adoption should still succeed. The cost is only
            // that our own windows count as obscuring the desktop until the next relaunch.
            Log("Engine did not accept the UI process id — its own-window exclusion may be stale");
        }

        // Synchronize persisted pause and mute settings with the adopted engine in case settings changed.
        try
        {
            var currentSettings = _settingsStore.Load();
            await _wallpaperService.UpdatePauseProfileAsync(currentSettings.PauseOnMaximized ? "Maximized" : "Disabled");
            await _wallpaperService.SetMuteAsync(currentSettings.MuteAudio);
            if (_wallpaperService.IsSupervised)
            {
                await _wallpaperService.TransferPowerPolicyAsync(currentSettings.BatterySaverEnabled);
                await _wallpaperService.SyncBridgeOptionsAsync(currentSettings);
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to synchronize settings with adopted engine: {ex.Message}");
        }

        // Find the wallpaper by index from state
        if (state.ActiveWallpaperIndex > 0 && state.ActiveWallpaperIndex <= wallpapers.Count)
        {
            var wp = wallpapers[state.ActiveWallpaperIndex - 1];
            // Persist the confirmed active wallpaper ID
            _wallpaperService.PublishStartupSession(state.ActiveWallpaperIndex, wp, state.IsPlaying, state.FileWriteTimeUtc);
            await PersistLastActiveWallpaperIdAsync(wp.Id);
            return wp;
        }

        Log($"State index {state.ActiveWallpaperIndex} out of range (0-{wallpapers.Count})");
        return null;
    }

    private async Task<ActiveStateFile?> ReadAndValidateStateFileAsync(IReadOnlyCollection<int> validPids, CancellationToken ct)
    {
        try
        {
            var stateFilePath = StateFilePathProvider();

            if (!File.Exists(stateFilePath))
            {
                Log("active_state.json does not exist");
                return null;
            }

            var writeTime = File.GetLastWriteTimeUtc(stateFilePath);
            using var fs = new FileStream(stateFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = await JsonDocument.ParseAsync(fs, cancellationToken: ct);
            var root = doc.RootElement;

            // Validate ProcessId matches a running AppRunner
            int statePid;
            if (root.TryGetProperty("ProcessId", out var pidProp))
            {
                statePid = pidProp.GetInt32();
                if (!validPids.Contains(statePid))
                {
                    Log($"State PID {statePid} not among running AppRunner PIDs — stale");
                    return null;
                }
            }
            else
            {
                Log("State file missing ProcessId — stale format");
                return null;
            }

            DateTimeOffset updatedAt = default;
            // Validate UpdatedAtUtc is recent (within 5 minutes)
            if (root.TryGetProperty("UpdatedAtUtc", out var updatedProp))
            {
                if (updatedProp.TryGetDateTimeOffset(out updatedAt))
                {
                    if (DateTimeOffset.UtcNow - updatedAt > TimeSpan.FromMinutes(5))
                    {
                        Log($"State file older than 5 minutes ({updatedAt}) — stale");
                        return null;
                    }
                }
            }

            // Parse the rest
            var state = new ActiveStateFile
            {
                FileWriteTimeUtc = writeTime,
                ProcessId = statePid,
                ActiveWallpaperIndex = root.TryGetProperty("ActiveWallpaperIndex", out var idxProp)
                    ? idxProp.GetInt32()
                    : -1,
                ActiveWallpaperTitle = root.TryGetProperty("ActiveWallpaperTitle", out var titleProp)
                    ? titleProp.GetString() ?? string.Empty
                    : string.Empty,
                IsPlaying = root.TryGetProperty("IsPlaying", out var playProp) && playProp.GetBoolean(),
                IsReady = root.TryGetProperty("IsReady", out var readyProp) && readyProp.ValueKind == JsonValueKind.True,
                UpdatedAt = updatedAt,
                IpcPipeName = root.TryGetProperty("IpcPipeName", out var pipeProp)
                    ? pipeProp.GetString() ?? string.Empty
                    : string.Empty
            };

            Log($"Validated state: index={state.ActiveWallpaperIndex}, title={state.ActiveWallpaperTitle}, playing={state.IsPlaying}, pipe={state.IpcPipeName}");
            return state;
        }
        catch (Exception ex)
        {
            Log($"Failed to read/validate state file: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// AppRunner indices are 1-based. Shared by the launch path and the battery-saver deferral so
    /// the index recorded for a later resume is exactly the one that would have been launched.
    /// </summary>
    private static int ResolveLaunchIndex(IReadOnlyList<WallpaperEntry> wallpapers, WallpaperEntry wallpaper)
    {
        var index = wallpapers.ToList().IndexOf(wallpaper) + 1;
        return index > 0 ? index : 1; // fallback to first
    }

    private async Task<StartupResult> LaunchWithReadinessCheckAsync(
        WallpaperEntry wallpaperToLaunch,
        IReadOnlyList<WallpaperEntry> wallpapers,
        CancellationToken ct)
    {
        var index = ResolveLaunchIndex(wallpapers, wallpaperToLaunch);

        var launchStartedAt = DateTimeOffset.UtcNow;

        // Launch the wallpaper
        var launched = await LaunchPlayback(index);
        if (!launched)
        {
            return new StartupResult
            {
                IsEngineRunning = false,
                ActiveWallpaper = null,
                TimedOut = false,
                ErrorMessage = "Failed to launch AppRunner"
            };
        }

        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readiness.CancelAfter(ReadinessTimeout);
        try
        {
            while (true)
            {
                readiness.Token.ThrowIfCancellationRequested();
                var pids = AppRunnerPidProbe();
                var state = pids.Count > 0 ? await ReadAndValidateStateFileAsync(pids, readiness.Token) : null;
                if (state is { IsReady: true } && state.ActiveWallpaperIndex == index &&
                    state.UpdatedAt >= launchStartedAt && _wallpaperService.MatchesLaunchPipe(state.IpcPipeName) &&
                    (!_wallpaperService.IsSupervised || await _wallpaperService.IsReadyIpcAsync(index).WaitAsync(readiness.Token)))
                {
                    StartupDiagnostics.Log($"[WallpaperStartupCoordinator] First displayed frame confirmed for wallpaper #{index}, AppRunner PID {state.ProcessId}.");
                    _wallpaperService.PublishStartupSession(index, wallpaperToLaunch, state.IsPlaying, state.FileWriteTimeUtc);
                    if (_wallpaperService.IsSupervised)
                    {
                        await _wallpaperService.TransferPowerPolicyAsync(_settingsStore.Load().BatterySaverEnabled);
                    }
                    await PersistLastActiveWallpaperIdAsync(wallpaperToLaunch.Id);
                    return new StartupResult
                    {
                        IsEngineRunning = true,
                        ActiveWallpaper = wallpaperToLaunch,
                        TimedOut = false
                    };
                }

                await Task.Delay(ReadinessPollIntervalMs, readiness.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The first-frame deadline expired.
        }

        // Timeout — engine is still starting
        Log($"Readiness timeout after {ReadinessTimeout.TotalSeconds:0}s");
        StartupDiagnostics.LogWithMemory($"LaunchWithReadinessCheck TIMEOUT after {ReadinessTimeout.TotalSeconds:0}s");
        // Keep the launch pipe pinned so a late first frame must come from this launch.
        return new StartupResult
        {
            IsEngineRunning = false,
            ActiveWallpaper = wallpaperToLaunch,
            TimedOut = true,
            ErrorMessage = "Wallpaper engine is still starting. Please wait or click Retry."
        };
    }

    internal static WallpaperEntry? FindWallpaperById(IReadOnlyList<WallpaperEntry> wallpapers, string? id)
    {
        if (string.IsNullOrEmpty(id))
            return null;

        return wallpapers.FirstOrDefault(w => w.Id == id);
    }

    /// <summary>
    /// Best-effort restore from recent_history.json (most-recently-used first). Used only when
    /// there is no trusted LastActiveWallpaperId. Returns the first history entry that still
    /// resolves to a wallpaper in the current library; null if none do.
    /// </summary>
    private WallpaperEntry? FindMostRecentlyUsed(IReadOnlyList<WallpaperEntry> wallpapers)
        => FindMostRecentlyUsed(wallpapers, GetRecentHistoryPath());

    /// <summary>
    /// Testable variant: caller supplies the history file path so tests can point at a temp file.
    /// </summary>
    internal static WallpaperEntry? FindMostRecentlyUsed(IReadOnlyList<WallpaperEntry> wallpapers, string historyPath)
    {
        try
        {
            if (!File.Exists(historyPath))
            {
                LogStatic("recent_history.json does not exist");
                return null;
            }

            var json = File.ReadAllText(historyPath);
            var ids = JsonSerializer.Deserialize<List<string>>(json);
            if (ids == null || ids.Count == 0)
            {
                LogStatic("recent_history.json is empty");
                return null;
            }

            foreach (var id in ids)
            {
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }
                var wp = wallpapers.FirstOrDefault(w => w.Id == id);
                if (wp != null)
                {
                    LogStatic($"Most-recently-used wallpaper from history: {wp.Title} (ID: {wp.Id})");
                    return wp;
                }
            }

            LogStatic("No recent_history entry resolved to a library wallpaper");
            return null;
        }
        catch (Exception ex)
        {
            LogStatic($"Failed to read recent_history.json: {ex.Message}");
            return null;
        }
    }

    private string GetRecentHistoryPath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WallpaperTurbo",
            "recent_history.json");

    /// <summary>
    /// Resolves which wallpaper to auto-launch. Resolution order (when rememberLast is on):
    ///   1. Trusted LastActiveWallpaperId (written only when the engine confirmed playback)
    ///   2. Most-recently-used entry from recent_history.json (primary restore signal —
    ///      works even before LastActiveWallpaperId is trusted, e.g. first run after upgrade)
    /// When rememberLast is off, or no usage signal resolves, falls back to the first library
    /// entry — never an arbitrary hardcoded name.
    /// Extracted and made internal so the fallback logic is unit-testable in isolation.
    /// </summary>
    internal static WallpaperEntry ResolveWallpaperToLaunch(
        IReadOnlyList<WallpaperEntry> wallpapers,
        string? lastActiveId,
        bool rememberLast,
        string historyPath)
    {
        if (wallpapers.Count == 0)
        {
            throw new ArgumentException("No wallpapers available to resolve", nameof(wallpapers));
        }

        if (rememberLast)
        {
            // 1. Engine-confirmed trusted id wins when present and resolvable.
            var byId = FindWallpaperById(wallpapers, lastActiveId);
            if (byId != null)
            {
                return byId;
            }

            // 2. Most-recently-used is the primary restore signal otherwise.
            var byHistory = FindMostRecentlyUsed(wallpapers, historyPath);
            if (byHistory != null)
            {
                return byHistory;
            }
        }

        // Last resort: first library entry by position, never a hardcoded name.
        return wallpapers[0];
    }

    private static void LogStatic(string message)
    {
        Debug.WriteLine($"[WallpaperStartupCoordinator] {message}");
    }

    private async Task PersistLastActiveWallpaperIdAsync(string wallpaperId)
    {
        try
        {
            var settings = _settingsStore.Load();
            // Respect "remember last wallpaper": when off, don't persist a restore target.
            if (!settings.RememberLastWallpaper)
            {
                return;
            }
            if (settings.LastActiveWallpaperId != wallpaperId)
            {
                settings.LastActiveWallpaperId = wallpaperId;
                _settingsStore.Save(settings);
                Log($"Persisted LastActiveWallpaperId: {wallpaperId}");
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to persist LastActiveWallpaperId: {ex.Message}");
        }
        await Task.CompletedTask;
    }

    private void Log(string message)
    {
        Debug.WriteLine($"[WallpaperStartupCoordinator] {message}");
    }

    private class ActiveStateFile
    {
        public DateTime FileWriteTimeUtc { get; set; }
        public int ProcessId { get; set; }
        public int ActiveWallpaperIndex { get; set; }
        public string ActiveWallpaperTitle { get; set; } = string.Empty;
        public bool IsPlaying { get; set; }
        public bool IsReady { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string IpcPipeName { get; set; } = string.Empty;
    }
}
