// Program.cs

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WallpaperTurbo.Core.Display;
using WallpaperTurbo.Core.Hardware;
using WallpaperTurbo.Core.Hardware.Models;
using WallpaperTurbo.Core.Interop;
using WallpaperTurbo.Core.Media;
using WallpaperTurbo.Core.Media.Pipelines;
using WallpaperTurbo.Core.Models;
using WallpaperTurbo.Core.Rendering;
using WallpaperTurbo.Core.Rendering.Host;
using WallpaperTurbo.Core.Wallpaper;
using WallpaperTurbo.Core.Services.Stability;
using WallpaperTurbo.Core.Services.Performance;
using WallpaperTurbo.Core.Services.Watchdog;
using WallpaperTurbo.Core.Services.DesktopHost;

namespace WallpaperTurbo.AppRunner;

internal static class Program
{
    private static System.IO.StreamWriter? _logWriter;
    private static int _finalWallpaperIndex = 1;
    private static PauseMode _pauseMode = PauseMode.Maximized;
    private static bool _useSoftwareDecode;
    private static string? _videoOutputModule;
    private static bool _memoryDiagnostics;
    private static WallpaperSessionManager? _sessionManager;
    private static IMediaPipeline? _activePipeline;
    private static IntPtr _hwnd = IntPtr.Zero;
    private static List<WallpaperEntry> _mergedWallpapers = new();
    private static int _uiPid = 0;
    // Explicit IPC pipe name supplied by the UI via --pipe-name. When present, both the
    // pipe server and the state file use it so the spawning UI dials a deterministic
    // rendezvous instead of racing whatever a previous run left in active_state.json.
    // Falls back to the PID-based name (previous behavior) when absent or unsafe.
    private static string? _pipeNameOverride;
    /// <summary>
    /// The pipe name this engine serves and advertises in active_state.json.
    /// </summary>
    private static string IpcPipeName
    {
        get
        {
            if (!string.IsNullOrEmpty(_pipeNameOverride) && IsSafePipeName(_pipeNameOverride))
                return _pipeNameOverride;
            return "WallpaperTurbo_IPC_" + Environment.ProcessId;
        }
    }

    private static bool IsSafePipeName(string name)
    {
        if (name.Length == 0 || name.Length > 128) return false;
        foreach (char c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.')) return false;
        }
        return true;
    }
    private static ForegroundWindowWatcher? _foregroundWatcher;
    private static bool _muteAudio = true;

    /// <summary>
    /// True while the UI has explicitly frozen playback over IPC (battery saver, or the user
    /// pressing pause), as opposed to the automatic freeze the foreground watcher performs.
    /// </summary>
    /// <remarks>
    /// The two pause sources used to be unable to collide, because battery saver killed this whole
    /// process instead of pausing it. Now that it freezes us, they overlap: closing a maximized
    /// window while on battery would fire the watcher's resume and start decoding again behind the
    /// UI's back. Volatile because the watcher raises its events off a thread of its own.
    /// </remarks>
    private static volatile bool _pausedByHost;
    private static volatile bool _pausedByBattery;
    private static volatile bool _desktopObscured;
    private static EventWaitHandle? _batteryState;
    private static EventWaitHandle? _batteryChanged;
    private static RegisteredWaitHandle? _powerRegistration;

    private static void ObserveSupervisorPower()
    {
        var key = Environment.GetEnvironmentVariable("WT_BRIDGE_POWER_EVENT");
        if (string.IsNullOrEmpty(key)) return;
        _batteryState = EventWaitHandle.OpenExisting(key);
        _batteryChanged = EventWaitHandle.OpenExisting(key + "_changed");
        _pausedByBattery = _batteryState.WaitOne(0);
        _powerRegistration = ThreadPool.RegisterWaitForSingleObject(_batteryChanged, async (_, _) =>
        {
            await _ipcLock.WaitAsync();
            try
            {
                bool battery = _batteryState.WaitOne(0);
                if (battery == _pausedByBattery) return;
                _pausedByBattery = battery;
                if (battery) _activePipeline?.Pause();
                else if (!_pausedByHost && !_desktopObscured) _activePipeline?.Play();
                UpdateActiveStateFile(_finalWallpaperIndex, _lastStateTitle,
                    !(_pausedByHost || _pausedByBattery || _desktopObscured), _lastStateIsReady);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
            finally { _ipcLock.Release(); }
        }, null, Timeout.Infinite, false);
    }

    // Snapshot of a wallpaper session's state, captured before teardown so
    // recovery can restore per-monitor wallpaper assignments after shell restart.
    private readonly struct SessionSnapshot
    {
        public int WallpaperIndex { get; }
        public MonitorInfo Monitor { get; }
        public WallpaperLayoutMode LayoutMode { get; }

        public SessionSnapshot(int wallpaperIndex, MonitorInfo monitor, WallpaperLayoutMode layoutMode)
        {
            WallpaperIndex = wallpaperIndex;
            Monitor = monitor;
            LayoutMode = layoutMode;
        }
    }

    // Semaphore to serialize IPC command processing (prevents race conditions
    // when rapid Live Swap / pause / play / mute commands arrive concurrently)
    private static readonly SemaphoreSlim _ipcLock = new(1, 1);
    private static readonly object _stateFileLock = new();
    private static int _lastStateIndex = -1;
    private static string _lastStateTitle = "No Active Wallpaper";
    private static bool _lastStateIsPlaying = false;
    private static bool _lastStateIsReady = false;
    private static bool _pipeListening;
    private static string? _bridgeReady = Environment.GetEnvironmentVariable("WT_BRIDGE_READY");
    private static WallpaperLayoutMode? _bridgeLayout;

    private static void NotifySupervisor()
    {
        lock (_stateFileLock)
        {
            if (!_pipeListening || !_lastStateIsReady || string.IsNullOrEmpty(_bridgeReady)) return;
            if (EventWaitHandle.TryOpenExisting(_bridgeReady, out var ready))
            {
                using (ready) ready.Set();
            }
            _bridgeReady = null;
        }
    }

    // ── Idea 2: Manifest cache + FileSystemWatcher invalidation ──────────────────
    // The manifests are only re-read from disk when the watcher fires, not on every swap.
    private static volatile bool _manifestCacheValid = false;
    private static FileSystemWatcher? _defaultManifestWatcher;
    private static FileSystemWatcher? _userManifestWatcher;
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves a wallpaper video path to an absolute path.
    /// If the path is already rooted (e.g. user-imported wallpapers stored in LocalAppData),
    /// returns it as-is. Otherwise, combines it with the AppRunner base directory (default wallpapers).
    /// </summary>
    private static string ResolveWallpaperVideoPath(string video)
    {
        if (string.IsNullOrWhiteSpace(video))
            throw new InvalidOperationException("Wallpaper video path is null or empty.");

        return Path.IsPathRooted(video) ? video : Path.Combine(AppContext.BaseDirectory, video);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handler, bool add);

    private delegate bool ConsoleCtrlDelegate(int ctrlType);

    private static ConsoleCtrlDelegate? _consoleCtrlHandler;
    private static int _isDetaching = 0;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    private static bool OnConsoleCtrl(int ctrlType)
    {
        // 2: CTRL_CLOSE_EVENT, 5: CTRL_LOGOFF_EVENT, 6: CTRL_SHUTDOWN_EVENT
        if (ctrlType == 2 || ctrlType == 5 || ctrlType == 6)
        {
            try
            {
                Console.WriteLine("\n[Console Control] Terminal shutdown detected. Transitioning to detached background mode...");
            }
            catch { }
            
            TransitionToDetachedMode();
            return true;
        }
        return false;
    }

    private static void TransitionToDetachedMode()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _isDetaching, 1, 0) != 0)
        {
            return;
        }

        try
        {
            string? processPath = null;
            string candidateExe = Path.Combine(AppContext.BaseDirectory, "WallpaperTurbo.AppRunner.exe");
            if (File.Exists(candidateExe))
            {
                processPath = candidateExe;
            }
            else
            {
                processPath = Environment.ProcessPath;
            }

            string decodeArgument = _useSoftwareDecode ? " --software-decode" : string.Empty;
            string muteArgument = $" --mute-audio {_muteAudio.ToString().ToLowerInvariant()}";
            string voutArgument = !string.IsNullOrEmpty(_videoOutputModule) ? $" --vout {_videoOutputModule}" : string.Empty;
            string memArgument = _memoryDiagnostics ? " --mem-diagnostics" : string.Empty;
            // Preserve the UI-agreed rendezvous pipe across the detach respawn; without it
            // the respawned engine would fall back to a PID pipe the UI never dials.
            string pipeArgument = !string.IsNullOrEmpty(_pipeNameOverride) ? $" --pipe-name {_pipeNameOverride}" : string.Empty;
            string arguments = $"--wallpaper {_finalWallpaperIndex} --silent --pause-mode {_pauseMode}{decodeArgument}{muteArgument}{voutArgument}{memArgument}{pipeArgument}{(_uiPid > 0 ? $" --ui-pid {_uiPid}" : string.Empty)}";

            if (string.IsNullOrEmpty(processPath) || 
                processPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase) || 
                processPath.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string dllPath = Path.Combine(AppContext.BaseDirectory, "WallpaperTurbo.AppRunner.dll");
                if (File.Exists(dllPath))
                {
                    processPath = Environment.ProcessPath ?? "dotnet";
                    arguments = $"\"{dllPath}\" {arguments}";
                }
            }

            if (!string.IsNullOrEmpty(processPath))
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = processPath,
                    Arguments = arguments,
                    UseShellExecute = true,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                    WorkingDirectory = AppContext.BaseDirectory
                };

                System.Diagnostics.Process.Start(psi);
                System.Threading.Thread.Sleep(500);
            }
        }
        catch (Exception ex)
        {
            try
            {
                Console.Error.WriteLine($"[Detach] Relaunch failed: {ex.Message}");
            }
            catch { }
        }
    }

    private static string CrashLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WallpaperTurbo",
        "Logs",
        "apprunner-crash.log");

    private static void EnsureCrashLogDirectory()
    {
        try
        {
            var dir = Path.GetDirectoryName(CrashLogPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
        }
        catch { }
    }

    private static void LogCrash(Exception ex, string context)
    {
        try
        {
            EnsureCrashLogDirectory();
            string log = $"[{DateTime.Now:O}] [{context}] {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}{Environment.NewLine}";
            File.AppendAllText(CrashLogPath, log);
        }
        catch { }
    }

    private static async Task<int> Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LogCrash(ex, "UNHANDLED");
        };

        try
        {
            return await MainImpl(args);
        }
        catch (Exception ex)
        {
            LogCrash(ex, "CAUGHT");
            throw;
        }
    }

    private static async Task<int> MainImpl(
        string[] args)
    {
        try
        {
            SetProcessDpiAwarenessContext((IntPtr)(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        }
        catch
        {
            try
            {
                SetProcessDPIAware();
            }
            catch { }
        }

        using CancellationTokenSource cts =
            new();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        bool isDetach = false;
        bool isStop = false;
        bool isSilent = false;
        int? wallpaperIndex = null;
        PauseMode pauseMode = PauseMode.Maximized;
        bool pauseModeExplicitlySet = false;
        bool useSoftwareDecode = false;
        string? videoOutputModule = null;
        bool memoryDiagnostics = false;
        bool noDetachOnStdinClose = false;
        bool skipDesktopAttach = false;
        int uiPid = 0;
        bool muteAudio = true;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--detach", StringComparison.OrdinalIgnoreCase))
            {
                isDetach = true;
            }
            else if (args[i].Equals("--stop", StringComparison.OrdinalIgnoreCase))
            {
                isStop = true;
            }
            else if (args[i].Equals("--silent", StringComparison.OrdinalIgnoreCase))
            {
                isSilent = true;
            }
            else if (args[i].Equals("--software-decode", StringComparison.OrdinalIgnoreCase))
            {
                useSoftwareDecode = true;
            }
            else if (args[i].Equals("--vout", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length)
                {
                    videoOutputModule = args[i + 1];
                    i++;
                }
            }
            else if (args[i].StartsWith("--vout=", StringComparison.OrdinalIgnoreCase))
            {
                videoOutputModule = args[i]["--vout=".Length..];
            }
            else if (args[i].Equals("--mem-diagnostics", StringComparison.OrdinalIgnoreCase) ||
                     args[i].Equals("--memory-diagnostics", StringComparison.OrdinalIgnoreCase))
            {
                memoryDiagnostics = true;
            }
            else if (args[i].Equals("--no-detach-on-stdin-close", StringComparison.OrdinalIgnoreCase))
            {
                noDetachOnStdinClose = true;
            }
            else if (args[i].Equals("--skip-desktop-attach", StringComparison.OrdinalIgnoreCase))
            {
                skipDesktopAttach = true;
            }
            else if (args[i].Equals("--wallpaper", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out int index))
                {
                    wallpaperIndex = index;
                    i++;
                }
            }
            else if (args[i].Equals("--pause-mode", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && Enum.TryParse<PauseMode>(args[i + 1], true, out var mode))
                {
                    pauseMode = mode;
                    pauseModeExplicitlySet = true;
                    i++;
                }
            }
            else if (args[i].Equals("--pause-on-focus", StringComparison.OrdinalIgnoreCase))
            {
                pauseMode = PauseMode.Focused;
                pauseModeExplicitlySet = true;
            }
            else if (args[i].Equals("--ui-pid", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedUiPid))
                {
                    uiPid = parsedUiPid;
                    i++;
                }
            }
            else if (args[i].Equals("--pipe-name", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    _pipeNameOverride = args[i + 1].Trim();
                    i++;
                }
            }
            else if (args[i].StartsWith("--pipe-name=", StringComparison.OrdinalIgnoreCase))
            {
                string pipeValue = args[i]["--pipe-name=".Length..].Trim();
                if (!string.IsNullOrEmpty(pipeValue))
                {
                    _pipeNameOverride = pipeValue;
                }
            }
            else if (args[i].Equals("--mute-audio", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && bool.TryParse(args[i + 1], out bool parsedMute))
                {
                    muteAudio = parsedMute;
                    i++;
                }
                else
                {
                    muteAudio = true;
                }
            }
            else if (int.TryParse(args[i], out int index))
            {
                wallpaperIndex = index;
            }
        }

        if (isSilent)
        {
            try
            {
                string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WallpaperTurbo", "Logs");
                Directory.CreateDirectory(logDir);
                string logPath = Path.Combine(logDir, "wallpaper.log");
                var fileStream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                _logWriter = new StreamWriter(fileStream) { AutoFlush = true };
                Console.SetOut(_logWriter);
                Console.SetError(_logWriter);
                Console.WriteLine($"[Wallpaper Turbo Background Log - Started {DateTime.Now}]");
            }
            catch { }
        }

        Mutex? appRunnerMutex = null;
        if (!isStop && !isDetach)
        {
            appRunnerMutex = new Mutex(true, "WallpaperTurbo_AppRunner_Mutex", out bool createdNew);
            if (!createdNew)
            {
                if (!isSilent)
                {
                    Console.WriteLine("Wallpaper Turbo background engine is already running.");
                }
                return 0;
            }

            // Invalidate any stale active_state.json from prior sessions immediately
            UpdateActiveStateFile(wallpaperIndex ?? 1, "Starting...", isPlaying: false, isReady: false);
        }

        if (isStop)
        {
            if (!StopRunningInstances()) return 1;
            UpdateActiveStateFile(-1, "No Active Wallpaper", false);
            return 0;
        }

        string manifestPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WallpaperManifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                WallpaperManifest defaultManifest = WallpaperLibrary.Load(manifestPath);
                if (defaultManifest.Wallpapers != null)
                {
                    _mergedWallpapers.AddRange(defaultManifest.Wallpapers);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Manifest] Failed to load default manifest: {ex.Message}");
            }
        }
        else
        {
            Console.WriteLine("[Manifest] Default installation manifest not found. Proceeding with user-imported wallpapers.");
        }

        // Load user manifest from LocalAppData if present to maintain identical index offsets
        string userManifestPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WallpaperTurbo", "WallpaperManifest.json");
        if (File.Exists(userManifestPath))
        {
            try
            {
                WallpaperManifest userManifest = WallpaperLibrary.Load(userManifestPath);
                if (userManifest.Wallpapers != null)
                {
                    _mergedWallpapers.AddRange(userManifest.Wallpapers);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Manifest] Failed to merge user manifest: {ex.Message}");
            }
        }

        if (_mergedWallpapers.Count == 0)
        {
            Console.Error.WriteLine("[Error] No wallpapers found in either default assets or user-imported manifests.");
            Console.Error.WriteLine("Please import a wallpaper using the UI first, or restore default assets.");
            return 1;
        }

        int finalWallpaperIndex = 1;

        if (wallpaperIndex.HasValue)
        {
            finalWallpaperIndex = Math.Clamp(wallpaperIndex.Value, 1, _mergedWallpapers.Count);
        }
        else
        {
            if (isSilent)
            {
                finalWallpaperIndex = 1;
            }
            else
            {
                Console.WriteLine("Available Wallpapers:\n");
                for (int i = 0; i < _mergedWallpapers.Count; i++)
                {
                    WallpaperEntry item = _mergedWallpapers[i];
                    Console.WriteLine($"[{i + 1}] {item.Title}  —  {item.Author}");
                }
                Console.Write("\nSelect wallpaper number: ");
                string? input = Console.ReadLine();
                if (!int.TryParse(input, out int selection))
                {
                    selection = 1;
                }
                finalWallpaperIndex = Math.Clamp(selection, 1, _mergedWallpapers.Count);
            }
        }

        if (!pauseModeExplicitlySet && !isSilent)
        {
            Console.WriteLine("\nSelect Performance Pause Mode:");
            Console.WriteLine("[1] With Focus Mode (pauses when another window is focused)");
            Console.WriteLine("[2] Without Focus Mode (plays continuously, pauses only when maximized/fullscreen)");
            Console.Write("\nSelect option [1 or 2, default 2]: ");
            string? pauseInput = Console.ReadLine();
            if (pauseInput == "1")
            {
                pauseMode = PauseMode.Focused;
            }
            else
            {
                pauseMode = PauseMode.Maximized;
            }
        }

        if (isDetach)
        {
            if (!StopRunningInstances()) return 1;

            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(processPath))
            {
                processPath = Path.Combine(AppContext.BaseDirectory, "WallpaperTurbo.AppRunner.exe");
            }

            string decodeArg = useSoftwareDecode ? " --software-decode" : string.Empty;
            string muteArg = $" --mute-audio {muteAudio.ToString().ToLowerInvariant()}";
            string voutArg = !string.IsNullOrEmpty(videoOutputModule) ? $" --vout {videoOutputModule}" : string.Empty;
            string memArg = memoryDiagnostics ? " --mem-diagnostics" : string.Empty;
            // Carry the UI-agreed rendezvous pipe into the detached child; without it the
            // long-lived engine falls back to a PID pipe the UI never dials.
            string pipeArg = !string.IsNullOrEmpty(_pipeNameOverride) ? $" --pipe-name {_pipeNameOverride}" : string.Empty;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = processPath,
                Arguments = $"--wallpaper {finalWallpaperIndex} --silent --pause-mode {pauseMode}{decodeArg}{muteArg}{voutArg}{memArg}{pipeArg}{(uiPid > 0 ? $" --ui-pid {uiPid}" : string.Empty)}",
                UseShellExecute = true,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            };

            try
            {
                System.Diagnostics.Process.Start(psi);

                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"\nStarted Wallpaper Turbo in the background with wallpaper #{finalWallpaperIndex}.");
                Console.WriteLine("You can safely close this terminal and VS Code now!");
                Console.ResetColor();
                
                // Allow a small delay for the process to launch before parent exits
                await Task.Delay(1500);
                return 0;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"Failed to start background process: {ex.Message}");
                Console.ResetColor();
                return 1;
            }
        }

        _finalWallpaperIndex = finalWallpaperIndex;
        _pauseMode = pauseMode;
        _useSoftwareDecode = useSoftwareDecode;
        _videoOutputModule = videoOutputModule;
        _memoryDiagnostics = memoryDiagnostics;
        _uiPid = uiPid;
        _muteAudio = muteAudio;
        LogMemory("startup.after-args");

        // ── Idea 2: Start FileSystemWatchers to invalidate manifest cache on disk change ──
        SetupManifestWatchers(manifestPath, userManifestPath);
        // Mark initial load as valid (we already loaded the manifests above)
        _manifestCacheValid = true;
        // ──────────────────────────────────────────────────────────────────────────────────

        _consoleCtrlHandler = OnConsoleCtrl;
        SetConsoleCtrlHandler(_consoleCtrlHandler, true);

        ExplorerRestartMonitor? restartMonitor =
            null;

        CancellationTokenSource? displayChangeCts =
            null;

        try
        {
            if (!isSilent)
            {
                PrintBanner();
            }

            IEnumerable<GpuInfo> gpus = Array.Empty<GpuInfo>();
            if (!isSilent)
            {
                IHardwareDetector detector = new WindowsHardwareDetector();
                gpus = await detector
                    .GetGpusAsync(cts.Token)
                    .ConfigureAwait(false);
            }

            MonitorInfo monitor =
                MonitorManager.GetPrimaryMonitor();

            if (!isSilent)
            {
                PrintTopology(gpus);
            }

            WindowsWallpaperManager wallpaperManager =
                new();

            //
            // CREATE RENDER WINDOW
            //
            _hwnd =
                await NativeRenderWindow
                    .CreateAsync(monitor);
            LogMemory("render-window.created");

            if (_hwnd == IntPtr.Zero)
            {
                Console.WriteLine(
                    "Failed to create render window.");

                return 1;
            }

            if (!isSilent)
            {
                Console.WriteLine(
                    $"\nRender HWND: {PtrToString(_hwnd)}");

                DesktopWindowInspector
                    .DumpShellWindows();
            }

            if (!skipDesktopAttach)
            {
                //
                // ATTACH TO DESKTOP USING COLD START COORDINATOR
                //
                bool attached =
                    await ColdStartWorkerWCoordinator.AttachRenderWindowBeforePlaybackAsync(
                        _hwnd,
                        monitor);

                if (!attached)
                {
                    Console.WriteLine(
                        "Failed to attach wallpaper window to desktop.");

                    return 1;
                }
            }
            else
            {
                Console.WriteLine(
                    "[Diagnostics] Desktop attachment skipped; render window remains top-level.");
            }
            LogMemory("desktop.attached");

            //
            // VERY IMPORTANT:
            // Re-apply fullscreen bounds AFTER parenting.
            //
            int relativeX = monitor.X;
            int relativeY = monitor.Y;
            if (_hwnd != IntPtr.Zero && NativeMethods.IsWindow(_hwnd))
            {
                IntPtr parent = NativeMethods.GetParent(_hwnd);
                if (parent != IntPtr.Zero && NativeMethods.IsWindow(parent))
                {
                    NativeMethods.RECT prct = new NativeMethods.RECT { Left = monitor.X, Top = monitor.Y, Right = monitor.X + monitor.Width, Bottom = monitor.Y + monitor.Height };
                    NativeMethods.MapWindowPoints(IntPtr.Zero, parent, ref prct, 2);
                    relativeX = prct.Left;
                    relativeY = prct.Top;
                }
            }

            NativeMethods.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                relativeX,
                relativeY,
                monitor.Width,
                monitor.Height,
                (uint)(
                    NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                    NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW |
                    NativeMethods.SetWindowPosFlags.SWP_NOZORDER));

            //
            // INIT MEDIA PIPELINE
            //
            Console.WriteLine(
                "Initializing Hardware Decode Pipeline...");

            _activePipeline =
                new HardwareDecodePipeline(useSoftwareDecode, videoOutputModule, _muteAudio);
            _activePipeline.FirstFrameRendered += OnFirstFrameRendered;

            LogMemory("pipeline.before-initialize");
            _activePipeline.Initialize(_hwnd);
            LogMemory("pipeline.after-initialize");

            //
            // SELECT WALLPAPER
            //
            WallpaperEntry wallpaper = _mergedWallpapers[finalWallpaperIndex - 1];

            string videoPath = ResolveWallpaperVideoPath(wallpaper.Video);

            Console.WriteLine(
                $"Loaded wallpaper: {wallpaper.Title}");

            Console.WriteLine(
                $"Author: {wallpaper.Author}");

            Console.WriteLine(
                $"Video Source: {videoPath}\n");

            if (!File.Exists(videoPath))
            {
                ShowMissingWallpaperWarning(
                    videoPath);

                return 1;
            }

            Console.WriteLine(
                $"Loading media stream: {videoPath}");

            LogMemory("media.before-load");
            _activePipeline.LoadMedia(videoPath);
            LogMemory("media.after-load");

            //
            // CREATE SESSION
            //
            _sessionManager =
                new WallpaperSessionManager();

            WallpaperSession session =
                new(
                    _hwnd,
                    wallpaper,
                    _activePipeline,
                    monitor);

            _sessionManager.AddSession(
                session);

            //
            // START PLAYBACK
            //
            LogMemory("playback.before-play");
            UpdateActiveStateFile(finalWallpaperIndex, wallpaper.Title, isPlaying: true, isReady: false);
            session.Play();
            LogMemory("playback.after-play");

            //
            // STABILITY & PERFORMANCE WATCHERS
            //
            bool isRecovering = false;
            restartMonitor = new ExplorerRestartMonitor();
            restartMonitor.RestartDetected += () =>
            {
                if (isRecovering) return;
                isRecovering = true;
                
                Console.WriteLine("[Stability] Explorer restart detected! Re-attaching wallpaper in 2 seconds...");
                
                Task.Run(async () =>
                {
                    try
                    {
                        // ── SNAPSHOT: Capture per-session state before any teardown ──
                        // This preserves per-monitor wallpaper assignments, layout modes,
                        // and monitor topology so recovery can restore each session individually.
                        var sessionSnapshots = new List<SessionSnapshot>();
                        if (_sessionManager != null)
                        {
                            foreach (var session in _sessionManager.Sessions)
                            {
                                int wpIndex = _mergedWallpapers.IndexOf(session.Wallpaper) + 1;
                                if (wpIndex > 0)
                                {
                                    sessionSnapshots.Add(new SessionSnapshot(
                                        wpIndex,
                                        session.Monitor,
                                        session.Wallpaper.GetLayoutMode()));
                                }
                            }
                        }
                        // Fallback to the global finalWallpaperIndex if snapshot is empty
                        // (e.g. session manager was null or no sessions matched the wallpaper list)
                        if (sessionSnapshots.Count == 0 && finalWallpaperIndex > 0 && finalWallpaperIndex <= _mergedWallpapers.Count)
                        {
                            sessionSnapshots.Add(new SessionSnapshot(
                                finalWallpaperIndex,
                                MonitorManager.GetPrimaryMonitor(),
                                _mergedWallpapers[finalWallpaperIndex - 1].GetLayoutMode()));
                        }

                        // Capture references for non-blocking cleanup
                        var oldSessionManager = _sessionManager;
                        var oldHwnd = _hwnd;

                        // Clean up old sessions and dispose them to avoid memory leaks
                        try
                        {
                            Console.WriteLine("[Stability] Cleaning up old wallpaper session...");
                            oldSessionManager?.ShutdownAll();
                            oldSessionManager?.Dispose();
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[Stability] Session shutdown error: {ex.Message}");
                        }

                        // Wait for the old window to actually destroy before spawning a new one
                        try
                        {
                            if (oldHwnd != IntPtr.Zero)
                            {
                                NativeRenderWindow.Shutdown(oldHwnd);
                                
                                int waitAttempts = 40; // 40 * 50ms = 2s max wait
                                while (NativeMethods.IsWindow(oldHwnd) && waitAttempts > 0)
                                {
                                    await Task.Delay(50);
                                    waitAttempts--;
                                }
                                Console.WriteLine(NativeMethods.IsWindow(oldHwnd)
                                    ? "[Stability] Warning: Old render window did not shut down within 2 seconds."
                                    : "[Stability] Old render window successfully destroyed.");
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[Stability] Window shutdown error: {ex.Message}");
                        }

                        // Instantly create a new session manager for the fresh session
                        _sessionManager = new WallpaperSessionManager();
                        _hwnd = IntPtr.Zero;

                        // Wait up to 10 seconds for Explorer and Desktop shell to fully settle and recreate WorkerW
                        bool success = false;
                        int maxAttempts = 10;
                        MonitorInfo freshMonitor = MonitorManager.GetPrimaryMonitor();

                        for (int attempt = 1; attempt <= maxAttempts; attempt++)
                        {
                            try
                            {
                                Console.WriteLine($"[Stability] Recovery attempt {attempt} of {maxAttempts}...");
                                
                                // Allow Explorer and Desktop shell to settle after restarting
                                await Task.Delay(1000);

                                // Re-verify that Progman and WorkerW exist before proceeding
                                IntPtr progman = DesktopUtil.GetProgman();
                                IntPtr workerW = DesktopUtil.GetDesktopWorkerW();
                                
                                if (progman == IntPtr.Zero || workerW == IntPtr.Zero)
                                {
                                    Console.WriteLine($"[Stability] Desktop shell not fully initialized yet (Progman: {progman != IntPtr.Zero}, WorkerW: {workerW != IntPtr.Zero}). Retrying...");
                                    continue;
                                }

                                // Query monitor again (in case dimensions changed during restart)
                                freshMonitor = MonitorManager.GetPrimaryMonitor();

                                // Recreate the render window
                                if (_hwnd == IntPtr.Zero)
                                {
                                    _hwnd = await NativeRenderWindow.CreateAsync(freshMonitor);
                                }
                                
                                if (_hwnd == IntPtr.Zero)
                                {
                                    Console.Error.WriteLine("[Stability] Failed to recreate render window. Retrying...");
                                    continue;
                                }

                                // Re-attach to the new Explorer desktop shell
                                bool freshAttached = await ColdStartWorkerWCoordinator.AttachRenderWindowBeforePlaybackAsync(_hwnd, freshMonitor);
                                if (!freshAttached)
                                {
                                    Console.Error.WriteLine("[Stability] Failed to attach window to desktop. Retrying...");
                                    // Destroy _hwnd so we can recreate it fresh next attempt
                                    NativeRenderWindow.Shutdown(_hwnd);
                                    _hwnd = IntPtr.Zero;
                                    continue;
                                }

                                success = true;
                                break;
                            }
                            catch (Exception ex)
                            {
                                Console.Error.WriteLine($"[Stability] Exception during recovery attempt {attempt}: {ex.Message}");
                                if (_hwnd != IntPtr.Zero)
                                {
                                    NativeRenderWindow.Shutdown(_hwnd);
                                    _hwnd = IntPtr.Zero;
                                }
                            }
                        }

                        if (!success)
                        {
                            Console.Error.WriteLine("[Stability] Explorer restart recovery failed after maximum retries.");
                            return;
                        }

                        // Map positions and apply SetWindowPos relative to new parent
                        int relX = freshMonitor.X;
                        int relY = freshMonitor.Y;
                        if (_hwnd != IntPtr.Zero && NativeMethods.IsWindow(_hwnd))
                        {
                            IntPtr prnt = NativeMethods.GetParent(_hwnd);
                            if (prnt != IntPtr.Zero && NativeMethods.IsWindow(prnt))
                            {
                                NativeMethods.RECT prct = new NativeMethods.RECT 
                                { 
                                    Left = freshMonitor.X, 
                                    Top = freshMonitor.Y, 
                                    Right = freshMonitor.X + freshMonitor.Width, 
                                    Bottom = freshMonitor.Y + freshMonitor.Height 
                                };
                                NativeMethods.MapWindowPoints(IntPtr.Zero, prnt, ref prct, 2);
                                relX = prct.Left;
                                relY = prct.Top;
                            }
                        }

                        NativeMethods.SetWindowPos(
                            _hwnd,
                            IntPtr.Zero,
                            relX,
                            relY,
                            freshMonitor.Width,
                            freshMonitor.Height,
                            (uint)(
                                NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                                NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW |
                                NativeMethods.SetWindowPosFlags.SWP_NOZORDER));

                        // ── RESTORE SESSIONS FROM SNAPSHOT ──
                        // Use the captured sessionSnapshots to restore per-monitor wallpaper
                        // assignments. For single-monitor, this is equivalent to the old
                        // finalWallpaperIndex approach; for multi-monitor, each session is
                        // recreated with its original wallpaper, layout mode, and monitor info.
                        int restoredCount = 0;
                        foreach (var snap in sessionSnapshots)
                        {
                            restoredCount++;
                            if (snap.WallpaperIndex < 1 || snap.WallpaperIndex > _mergedWallpapers.Count)
                            {
                                Console.WriteLine($"[Stability] Skipping snapshot with out-of-range wallpaper index {snap.WallpaperIndex}.");
                                continue;
                            }

                            Console.WriteLine($"[Stability] Restoring session {restoredCount}/{sessionSnapshots.Count}: monitor '{snap.Monitor.DeviceName}', wallpaper #{snap.WallpaperIndex}, layout {snap.LayoutMode}");

                            var snapPipeline = new HardwareDecodePipeline(useSoftwareDecode, videoOutputModule, _muteAudio);
                            snapPipeline.Initialize(_hwnd);

                            var snapWallpaper = _mergedWallpapers[snap.WallpaperIndex - 1];
                            string snapVideoPath = ResolveWallpaperVideoPath(snapWallpaper.Video);
                            if (File.Exists(snapVideoPath))
                            {
                                snapPipeline.LoadMedia(snapVideoPath);

                                var snapSession = new WallpaperSession(
                                    _hwnd,
                                    snapWallpaper,
                                    snapPipeline,
                                    snap.Monitor);

                                _sessionManager?.AddSession(snapSession);
                                snapSession.Play();

                                // Reassign layout mode from snapshot
                                snapSession.MediaPipeline.ApplyLayoutMode(snap.LayoutMode);

                                // Keep the LAST pipeline as _activePipeline for safety/cleanup
                                _activePipeline = snapPipeline;
                            }
                            else
                            {
                                Console.WriteLine($"[Stability] Wallpaper video not found for snapshot: {snapVideoPath}");
                                snapPipeline.Release();
                            }
                        }

                        if (restoredCount == 0 && finalWallpaperIndex > 0 && finalWallpaperIndex <= _mergedWallpapers.Count)
                        {
                            // Fallback: use global finalWallpaperIndex if no snapshot was restored
                            Console.WriteLine($"[Stability] No snapshot restored. Falling back to finalWallpaperIndex #{finalWallpaperIndex}.");
                            var fallbackPipeline = new HardwareDecodePipeline(useSoftwareDecode, videoOutputModule, _muteAudio);
                            fallbackPipeline.Initialize(_hwnd);
                            var fallbackWallpaper = _mergedWallpapers[finalWallpaperIndex - 1];
                            string fallbackVideoPath = ResolveWallpaperVideoPath(fallbackWallpaper.Video);
                            if (File.Exists(fallbackVideoPath))
                            {
                                fallbackPipeline.LoadMedia(fallbackVideoPath);
                                var fallbackSession = new WallpaperSession(_hwnd, fallbackWallpaper, fallbackPipeline, freshMonitor);
                                _sessionManager?.AddSession(fallbackSession);
                                fallbackSession.Play();
                                _activePipeline = fallbackPipeline;
                            }
                        }

                        await Task.Delay(500);
                        // Make last created window's children transparent (single hwnd case)
                        if (_hwnd != IntPtr.Zero)
                            WindowUtil.MakeChildrenTransparent(_hwnd);

                        // Re-enforce z-order persistence exactly as in Main
                        if (DesktopUtil.IsRaisedDesktop())
                        {
                            IntPtr shellView = DesktopUtil.GetDesktopShellView();
                            IntPtr progman = DesktopUtil.GetProgman();
                            IntPtr workerW = DesktopUtil.GetDesktopWorkerW();

                            WallpaperTurbo.Core.Rendering.NativeRenderWindow.ShellViewHandle = shellView;

                            if (shellView != IntPtr.Zero)
                            {
                                NativeMethods.SetWindowPos(
                                    _hwnd,
                                    shellView,
                                    relX,
                                    relY,
                                    freshMonitor.Width,
                                    freshMonitor.Height,
                                    (uint)(
                                        NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                                        NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW));
                            }
                            else
                            {
                                NativeMethods.SetWindowPos(
                                    _hwnd,
                                    IntPtr.Zero,
                                    relX,
                                    relY,
                                    freshMonitor.Width,
                                    freshMonitor.Height,
                                    (uint)(
                                        NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                                        NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW |
                                        NativeMethods.SetWindowPosFlags.SWP_NOZORDER));
                            }

                            if (progman != IntPtr.Zero && workerW != IntPtr.Zero)
                            {
                                IntPtr lastChild = WindowUtil.GetLastChildWindow(progman);
                                if (lastChild != workerW)
                                {
                                    NativeMethods.SetWindowPos(
                                        workerW,
                                        NativeMethods.HWND_BOTTOM,
                                        0,
                                        0,
                                        0,
                                        0,
                                        (uint)(
                                            NativeMethods.SetWindowPosFlags.SWP_NOMOVE |
                                            NativeMethods.SetWindowPosFlags.SWP_NOSIZE |
                                            NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                                            NativeMethods.SetWindowPosFlags.SWP_NOOWNERZORDER |
                                            NativeMethods.SetWindowPosFlags.SWP_NOSENDCHANGING));
                                }
                            }
                        }
                        else
                        {
                            WindowUtil.SendToBottom(_hwnd);

                            NativeMethods.SetWindowPos(
                                _hwnd,
                                NativeMethods.HWND_BOTTOM,
                                relX,
                                relY,
                                freshMonitor.Width,
                                freshMonitor.Height,
                                (uint)(
                                    NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                                    NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW |
                                    NativeMethods.SetWindowPosFlags.SWP_NOOWNERZORDER |
                                    NativeMethods.SetWindowPosFlags.SWP_NOSENDCHANGING));
                        }

                        Console.WriteLine("[Stability] Re-attachment successful!");
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[Stability] Error during Explorer restart recovery: {ex.Message}");
                    }
                    finally
                    {
                        isRecovering = false;
                    }
                });
            };

            object displayChangeLock = new();

            restartMonitor.DisplaySettingsChanged += () =>
            {
                CancellationToken token;
                lock (displayChangeLock)
                {
                    displayChangeCts?.Cancel();
                    displayChangeCts?.Dispose();
                    displayChangeCts = new CancellationTokenSource();
                    token = displayChangeCts.Token;
                }

                Task.Run(async () =>
                {
                    try
                    {
                        Console.WriteLine("[Stability] Display settings change detected! Scheduling debounced layout re-adjustment...");
                        
                        // Coalesced debounce delay (500ms) to let monitor/DWM layers fully settle
                        await Task.Delay(500, token);

                        if (_hwnd == IntPtr.Zero)
                            return;

                        // Query all screens currently active (automatically handles multi-monitor, disconnects, reorders)
                        var freshMonitors = MonitorManager.GetMonitors();

                        if (_sessionManager != null)
                        {
                            foreach (var session in _sessionManager.Sessions)
                            {
                                // Find the matching monitor in the updated list by DeviceName (fallback to updated primary monitor)
                                MonitorInfo? freshMonitor = null;
                                foreach (var m in freshMonitors)
                                {
                                    if (m.DeviceName == session.Monitor.DeviceName)
                                    {
                                        freshMonitor = m;
                                        break;
                                    }
                                }

                                if (freshMonitor == null)
                                {
                                    // Fallback: target screen disconnected, fall back to updated primary monitor
                                    freshMonitor = MonitorManager.GetPrimaryMonitor();
                                }

                                Console.WriteLine($"[Stability] Re-evaluating screen layout for monitor '{freshMonitor.DeviceName}'. Bounds: {freshMonitor.Width}x{freshMonitor.Height} at ({freshMonitor.X},{freshMonitor.Y})");

                                // Re-parent mapping coordinates
                                int relX = freshMonitor.X;
                                int relY = freshMonitor.Y;
                                if (session.WindowHandle != IntPtr.Zero && NativeMethods.IsWindow(session.WindowHandle))
                                {
                                    IntPtr prnt = NativeMethods.GetParent(session.WindowHandle);
                                    if (prnt != IntPtr.Zero && NativeMethods.IsWindow(prnt))
                                    {
                                        NativeMethods.RECT prct = new NativeMethods.RECT 
                                        { 
                                            Left = freshMonitor.X, 
                                            Top = freshMonitor.Y, 
                                            Right = freshMonitor.X + freshMonitor.Width, 
                                            Bottom = freshMonitor.Y + freshMonitor.Height 
                                        };
                                        NativeMethods.MapWindowPoints(IntPtr.Zero, prnt, ref prct, 2);
                                        relX = prct.Left;
                                        relY = prct.Top;
                                    }
                                }

                                // Resize the render window. Critical: Use SWP_NOZORDER | SWP_NOACTIVATE to preserve desktop icon layering!
                                NativeMethods.SetWindowPos(
                                    session.WindowHandle,
                                    IntPtr.Zero,
                                    relX,
                                    relY,
                                    freshMonitor.Width,
                                    freshMonitor.Height,
                                    (uint)(
                                        NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                                        NativeMethods.SetWindowPosFlags.SWP_NOZORDER |
                                        NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW));

                                // Update the session's internal monitor topology reference
                                session.UpdateMonitor(freshMonitor);

                                // Dynamic re-apply layout modes using fresh bounds to flush and recalculate LibVLC scaling
                                session.MediaPipeline.ApplyLayoutMode(session.Wallpaper.GetLayoutMode());
                            }
                        }

                        Console.WriteLine("[Stability] Display re-layout complete!");
                    }
                    catch (OperationCanceledException)
                    {
                        // Safely ignored, coalesced by a subsequent display change
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[Stability] Error adjusting layout to display changes: {ex.Message}");
                    }
                });
            };

            _foregroundWatcher = new ForegroundWindowWatcher(pauseMode,
                static () => _activePipeline?.IsFirstFrameRendered == true);
            _foregroundWatcher.ArmGracePeriod(TimeSpan.FromSeconds(3));
            _foregroundWatcher.ExcludedPid = _uiPid;
            Console.WriteLine($"[Performance] Active Performance Pause Mode: {pauseMode}");
            LogMemory("watchers.started");
            _foregroundWatcher.VisibilityChanged += (isObscured) =>
            {
                _desktopObscured = isObscured && _pauseMode != PauseMode.None;
                if (isObscured)
                {
                    if (_pauseMode == PauseMode.None)
                    {
                        return;
                    }

                    string reason = _pauseMode == PauseMode.Focused 
                        ? "application focused" 
                        : "fullscreen/maximized window";
                    Console.WriteLine($"[Performance] Desktop obscured by {reason}. Suspending playback...");
                    if (_sessionManager != null)
                    {
                        foreach (var s in _sessionManager.Sessions)
                        {
                            if (_pauseMode == PauseMode.Maximized)
                            {
                                s.Suspend();
                            }
                            else
                            {
                                s.Pause();
                            }
                        }
                    }
                    TrimProcessMemory(runEmptyWorkingSet: false);
                    LogMemory("performance.paused");
                }
                else
                {
                    // A host freeze outranks the watcher: while battery saver (or the user) holds
                    // playback down, the desktop becoming visible must not start decoding again.
                    if (_pausedByHost || _pausedByBattery)
                    {
                        Console.WriteLine("[Performance] Desktop is now visible, but playback is frozen by the app. Staying paused.");
                        return;
                    }

                    Console.WriteLine("[Performance] Desktop is now visible. Resuming playback...");
                    if (_sessionManager != null)
                    {
                        foreach (var s in _sessionManager.Sessions)
                        {
                            if (_pauseMode == PauseMode.Maximized || _pauseMode == PauseMode.None)
                            {
                                s.Resume();
                            }
                            else
                            {
                                s.Play();
                            }
                        }
                    }
                    LogMemory("performance.resumed");
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(1500);
                        TrimProcessMemory(runEmptyWorkingSet: false);
                        LogMemory("performance.resumed.trimmed");
                    });
                }
            };

            //
            // VERY IMPORTANT:
            // Allow VLC/DWM to create child surfaces first.
            //
            await Task.Delay(500);

            // Make all dynamically spawned media player child windows click-through
            LogMemory("vlc-children.before-style");
            WindowUtil.MakeChildrenTransparent(_hwnd);
            LogMemory("vlc-children.after-style");

            //
            // Re-enforce z-order AFTER playback starts.
            //
            if (DesktopUtil.IsRaisedDesktop())
            {
                IntPtr shellView = DesktopUtil.GetDesktopShellView();
                IntPtr progman = DesktopUtil.GetProgman();
                IntPtr workerW = DesktopUtil.GetDesktopWorkerW();

                // Re-enforce ShellViewHandle for WndProc Z-order lock
                WallpaperTurbo.Core.Rendering.NativeRenderWindow.ShellViewHandle = shellView;

                int finalX = monitor.X;
                int finalY = monitor.Y;
                if (_hwnd != IntPtr.Zero && NativeMethods.IsWindow(_hwnd))
                {
                    IntPtr finalParent = NativeMethods.GetParent(_hwnd);
                    if (finalParent != IntPtr.Zero && NativeMethods.IsWindow(finalParent))
                    {
                        NativeMethods.RECT prct = new NativeMethods.RECT { Left = monitor.X, Top = monitor.Y, Right = monitor.X + monitor.Width, Bottom = monitor.Y + monitor.Height };
                        NativeMethods.MapWindowPoints(IntPtr.Zero, finalParent, ref prct, 2);
                        finalX = prct.Left;
                        finalY = prct.Top;
                    }
                }

                if (shellView != IntPtr.Zero)
                {
                    NativeMethods.SetWindowPos(
                        _hwnd,
                        shellView,
                        finalX,
                        finalY,
                        monitor.Width,
                        monitor.Height,
                        (uint)(
                            NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                            NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW));
                }
                else
                {
                    NativeMethods.SetWindowPos(
                        _hwnd,
                        IntPtr.Zero,
                        finalX,
                        finalY,
                        monitor.Width,
                        monitor.Height,
                        (uint)(
                            NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                            NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW |
                            NativeMethods.SetWindowPosFlags.SWP_NOZORDER));
                }

                if (progman != IntPtr.Zero && workerW != IntPtr.Zero)
                {
                    IntPtr lastChild = WindowUtil.GetLastChildWindow(progman);
                    if (lastChild != workerW)
                    {
                        NativeMethods.SetWindowPos(
                            workerW,
                            NativeMethods.HWND_BOTTOM,
                            0,
                            0,
                            0,
                            0,
                            (uint)(
                                NativeMethods.SetWindowPosFlags.SWP_NOMOVE |
                                NativeMethods.SetWindowPosFlags.SWP_NOSIZE |
                                NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                                NativeMethods.SetWindowPosFlags.SWP_NOOWNERZORDER |
                                NativeMethods.SetWindowPosFlags.SWP_NOSENDCHANGING));
                    }
                }
            }
            else
            {
                WindowUtil.SendToBottom(_hwnd);

                int finalX = monitor.X;
                int finalY = monitor.Y;
                if (_hwnd != IntPtr.Zero && NativeMethods.IsWindow(_hwnd))
                {
                    IntPtr finalParent = NativeMethods.GetParent(_hwnd);
                    if (finalParent != IntPtr.Zero && NativeMethods.IsWindow(finalParent))
                    {
                        NativeMethods.RECT prct = new NativeMethods.RECT { Left = monitor.X, Top = monitor.Y, Right = monitor.X + monitor.Width, Bottom = monitor.Y + monitor.Height };
                        NativeMethods.MapWindowPoints(IntPtr.Zero, finalParent, ref prct, 2);
                        finalX = prct.Left;
                        finalY = prct.Top;
                    }
                }

                NativeMethods.SetWindowPos(
                    _hwnd,
                    NativeMethods.HWND_BOTTOM,
                    finalX,
                    finalY,
                    monitor.Width,
                    monitor.Height,
                    (uint)(
                        NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                        NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW |
                        NativeMethods.SetWindowPosFlags.SWP_NOOWNERZORDER |
                        NativeMethods.SetWindowPosFlags.SWP_NOSENDCHANGING));
            }
            LogMemory("desktop.zorder-enforced");

            // Asynchronously wait for initial frames to settle, then aggressively reclaim startup memory
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                TrimProcessMemory();
                LogMemory("startup.trimmed");
            });

            // Start a periodic background memory trimmer (every 60 seconds) to keep physical Working Set low during active playback
            _ = Task.Run(async () =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(60000, cts.Token);
                        if (_sessionManager != null && _hwnd != IntPtr.Zero)
                        {
                            TrimProcessMemory(runEmptyWorkingSet: false);
                            LogMemory("periodic.trimmed");
                            WallpaperTurbo.Core.Services.Performance.MemoryLogger.LogMemoryStats("AppRunner");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // Safe failure
                    }
                }
            });

            // Heartbeat: rewrite active_state.json every 60 seconds so the UI's freshness
            // validation (5-minute window) keeps recognizing this healthy session during
            // long, unchanged playback sessions.
            _ = Task.Run(async () =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(60000, cts.Token);
                        UpdateActiveStateFile(_lastStateIndex, _lastStateTitle, _lastStateIsPlaying, _lastStateIsReady);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // Safe failure
                    }
                }
            });

            // Start Named Pipe IPC Server for real-time UI control
            _ = Task.Run(async () =>
            {
                int errorDelayMs = 50;
                while (!cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        string pipeName = IpcPipeName;
                        using var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
                        if (!_pipeListening)
                        {
                            _pipeListening = true;
                            NotifySupervisor();
                        }
                        await server.WaitForConnectionAsync(cts.Token);
                        using var reader = new System.IO.StreamReader(server);
                        using var writer = new System.IO.StreamWriter(server) { AutoFlush = true };

                        string? cmd = await reader.ReadLineAsync(cts.Token);
                        errorDelayMs = 50; // Reset on success
                        if (!string.IsNullOrEmpty(cmd))
                        {
                            string trimmedCmd = cmd.Trim();
                            // Process sequentially (command serialization) using the _ipcLock
                            await _ipcLock.WaitAsync(cts.Token);
                            try
                            {
                                string response = ProcessCommand(trimmedCmd, _mergedWallpapers, _sessionManager, _hwnd);
                                await writer.WriteLineAsync(response);
                            }
                            catch (Exception ex)
                            {
                                Console.Error.WriteLine($"[IPC] Error processing command '{trimmedCmd}': {ex.Message}");
                                try { await writer.WriteLineAsync($"error: {ex.Message}"); } catch { }
                            }
                            finally
                            {
                                _ipcLock.Release();
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            Console.Error.WriteLine($"[IPC] Server error: {ex.Message}. Retrying in {errorDelayMs}ms...");
                        }
                        catch { }
                        await Task.Delay(errorDelayMs, cts.Token);
                        errorDelayMs = Math.Min(1000, errorDelayMs * 2);
                    }
                }
            });

            if (isSilent)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cts.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("\nWallpaper Turbo is running in interactive mode!");
                Console.WriteLine("Available commands:");
                Console.WriteLine("  swap <index>  - Change wallpaper to manifest index (e.g., swap 2)");
                Console.WriteLine("  pause         - Pause active wallpaper playback");
                Console.WriteLine("  play          - Resume active wallpaper playback");
                Console.WriteLine("  layout <mode> - Change layout (stretch, fit, fill)");
                Console.WriteLine("  mem           - Print current memory diagnostics");
                Console.WriteLine("  exit          - Exit Wallpaper Turbo cleanly");
                Console.ResetColor();

                while (!cts.Token.IsCancellationRequested)
                {
                    Console.Write("\nTurboClient> ");
                    string? line = Console.ReadLine();
                    if (line == null)
                    {
                        try
                        {
                            Console.WriteLine(noDetachOnStdinClose
                                ? "\n[Console Closed] Standard input closed. Shutting down because detach is disabled for this run..."
                                : "\n[Console Closed] Standard input closed. Transitioning to detached background mode...");
                        }
                        catch { }

                        if (!noDetachOnStdinClose)
                        {
                            TransitionToDetachedMode();
                        }

                        break;
                    }

                    line = line.Trim();
                    if (string.IsNullOrEmpty(line))
                        continue;

                    if (string.Equals(line, "exit", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    // Acquire the IPC lock so console input and IPC commands cannot
                    // concurrently access _mergedWallpapers or other shared state.
                    await _ipcLock.WaitAsync(cts.Token);
                    try
                    {
                        ProcessCommand(line, _mergedWallpapers, _sessionManager, _hwnd);
                    }
                    finally
                    {
                        _ipcLock.Release();
                    }
                }
            }

            Console.WriteLine(
                "\nStopping wallpaper playback...");

            Console.WriteLine(
                "Releasing media pipeline...");

            _sessionManager?.ShutdownAll();
            _activePipeline = null;
            UpdateActiveStateFile(-1, "No Active Wallpaper", false);

            Console.WriteLine(
                "Shutting down render window...");

            NativeRenderWindow.Shutdown(_hwnd);
            _hwnd = IntPtr.Zero;

            Console.WriteLine(
                "Wallpaper Turbo shutdown complete.");

            // Ensure the native console control handler delegate is not collected
            // before SetConsoleCtrlHandler(handler, false) runs in the finally block.
            GC.KeepAlive(_consoleCtrlHandler);

            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine(
                "Operation cancelled.");

            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"Fatal engine error: {ex}");

            return 1;
        }
        finally
        {
            try
            {
                displayChangeCts?.Cancel();
                displayChangeCts?.Dispose();
            }
            catch
            {
            }

            try
            {
                restartMonitor?.Dispose();
            }
            catch
            {
            }

            try
            {
                _foregroundWatcher?.Dispose();
            }
            catch
            {
            }

            try
            {
                _activePipeline?.Release();
            }
            catch
            {
            }

            try
            {
                if (_hwnd != IntPtr.Zero)
                {
                    NativeRenderWindow.Shutdown(_hwnd);
                }
            }
            catch
            {
            }

            _sessionManager?.Dispose();

            try
            {
                appRunnerMutex?.Dispose();
            }
            catch { }

            if (_consoleCtrlHandler != null)
            {
                try
                {
                    SetConsoleCtrlHandler(_consoleCtrlHandler, false);
                }
                catch { }
            }
        }
    }

    private static string ProcessCommand(
        string commandLine,
        List<WallpaperEntry> wallpapers,
        WallpaperSessionManager? sessionManager,
        IntPtr hwnd)
    {
        var parts = commandLine.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "error: empty command";

        string command = parts[0].ToLowerInvariant();
        string args = parts.Length > 1 ? parts[1].Trim() : string.Empty;

        switch (command)
        {
            case "ping":
                // Liveness handshake used by the UI's startup coordinator
                return "pong";

            case "is-ready":
                if (_activePipeline?.IsFirstFrameRendered != true) return "loading";
                if (string.IsNullOrEmpty(args)) return "ready";
                return int.TryParse(args, out int expectedIndex) && expectedIndex == _finalWallpaperIndex
                    ? $"ready {expectedIndex}" : "loading";

            case "swap":
                if (int.TryParse(args, out int newIndex))
                {
                    return HandleSwapCommand(newIndex, wallpapers, sessionManager, hwnd);
                }
                else
                {
                    return "error: invalid index format";
                }

            case "pause":
                if (sessionManager != null)
                {
                    _pausedByHost = true;
                    foreach (var s in sessionManager.Sessions)
                    {
                        s.Pause();
                    }
                    Console.WriteLine("Playback paused.");
                    string activeTitle = "No Active Wallpaper";
                    if (_finalWallpaperIndex > 0 && _finalWallpaperIndex <= wallpapers.Count)
                    {
                        activeTitle = wallpapers[_finalWallpaperIndex - 1].Title;
                    }
                    UpdateActiveStateFile(_finalWallpaperIndex, activeTitle, false, _activePipeline?.IsFirstFrameRendered == true);

                    // A host pause lasts as long as the user stays on battery, so give back the
                    // working set the decoder no longer needs. Same trim the watcher's pause does.
                    TrimProcessMemory(runEmptyWorkingSet: false);
                    LogMemory("ipc.paused");
                    return "success";
                }
                return "error: session manager not initialized";

            case "play":
                if (sessionManager != null)
                {
                    _pausedByHost = false;
                    if (_pausedByBattery) return "success";
                    foreach (var s in sessionManager.Sessions)
                    {
                        s.Play();
                    }
                    Console.WriteLine("Playback resumed.");
                    string activeTitle = "No Active Wallpaper";
                    if (_finalWallpaperIndex > 0 && _finalWallpaperIndex <= wallpapers.Count)
                    {
                        activeTitle = wallpapers[_finalWallpaperIndex - 1].Title;
                    }
                    UpdateActiveStateFile(_finalWallpaperIndex, activeTitle, true, _activePipeline?.IsFirstFrameRendered == true);
                    return "success";
                }
                return "error: session manager not initialized";

            case "mem":
                TrimProcessMemory();
                LogMemory("console.mem", force: true);
                return "success";

            case "layout":
                if (Enum.TryParse<WallpaperLayoutMode>(args, true, out var mode))
                {
                    if (sessionManager != null)
                    {
                        foreach (var s in sessionManager.Sessions)
                        {
                            _bridgeLayout = mode;
                            s.MediaPipeline.ApplyLayoutMode(mode);
                        }
                        Console.WriteLine($"Layout mode updated to: {mode}");
                        return "success";
                    }
                    return "error: session manager not initialized";
                }
                else
                {
                    return "error: invalid layout mode. Use: stretch, fit, or fill";
                }

             case "pause-mode":
                if (Enum.TryParse<PauseMode>(args, true, out var newMode))
                {
                    _pauseMode = newMode;
                    if (_foregroundWatcher != null)
                    {
                        _foregroundWatcher.PauseMode = newMode;
                        Console.WriteLine($"[IPC] Performance pause mode updated in real-time to: {newMode}");
                    }
                    if (newMode == PauseMode.None && !_pausedByHost && !_pausedByBattery && sessionManager != null)
                    {
                        foreach (var s in sessionManager.Sessions)
                        {
                            s.Resume();
                        }
                    }
                    return "success";
                }
                else
                {
                    return $"error: invalid pause mode: {args}";
                }

             case "mute":
                if (bool.TryParse(args, out bool mute))
                {
                    _muteAudio = mute;
                    if (_sessionManager != null)
                    {
                        foreach (var s in _sessionManager.Sessions)
                        {
                            s.MediaPipeline.SetMute(mute);
                        }
                        Console.WriteLine($"[IPC] Audio mute status updated in real-time to: {mute}");
                    }
                    return "success";
                }
                else
                {
                    return $"error: invalid mute argument: {args}";
                }

            // Re-points the foreground watcher's own-window exclusion at a new UI process.
            // Needed because --ui-pid is only ever read from our command line: when a UI restarts
            // and adopts this already-running engine, nothing relaunches us, so without this we
            // keep excluding the dead UI's pid — and every window the live UI opens then counts as
            // obscuring the desktop and pauses the wallpaper.
            case "ui-pid":
                if (int.TryParse(args, out int announcedUiPid) && announcedUiPid > 0)
                {
                    _uiPid = announcedUiPid;
                    if (_foregroundWatcher != null)
                    {
                        _foregroundWatcher.ExcludedPid = announcedUiPid;
                    }
                    Console.WriteLine($"[IPC] UI process id updated in real-time to: {announcedUiPid}");
                    return "success";
                }
                else
                {
                    return $"error: invalid ui pid: {args}";
                }

            default:
                return $"error: unknown command: {command}";
        }
    }

    private static void OnFirstFrameRendered(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _activePipeline)) return;

        string activeTitle = "No Active Wallpaper";
        if (_finalWallpaperIndex > 0 && _finalWallpaperIndex <= _mergedWallpapers.Count)
        {
            activeTitle = _mergedWallpapers[_finalWallpaperIndex - 1].Title;
        }
        string? readyEvent = Environment.GetEnvironmentVariable("WT_BRIDGE_READY");
        if (!string.IsNullOrEmpty(readyEvent))
        {
            Environment.SetEnvironmentVariable("WT_BRIDGE_READY", null);
            if (Enum.TryParse<WallpaperLayoutMode>(Environment.GetEnvironmentVariable("WT_BRIDGE_LAYOUT"), true, out var layout))
            {
                _bridgeLayout = layout;
                _activePipeline?.ApplyLayoutMode(layout);
            }
            _pausedByHost = Environment.GetEnvironmentVariable("WT_BRIDGE_PAUSED") == "1";
            ObserveSupervisorPower();
            if (_pausedByHost || _pausedByBattery)
            {
                _activePipeline?.Pause();
            }
        }
        UpdateActiveStateFile(_finalWallpaperIndex, activeTitle, isPlaying: !_pausedByHost && !_pausedByBattery, isReady: true);
        NotifySupervisor();
        Console.WriteLine($"[State] First frame displayed by the desktop-hosted video output for wallpaper #{_finalWallpaperIndex}.");
    }

    private static string HandleSwapCommand(
        int newIndex,
        List<WallpaperEntry> wallpapers,
        WallpaperSessionManager? sessionManager,
        IntPtr hwnd)
    {
        // Arm 3-second grace period inside AppRunner to suppress false-positive pauses during wallpaper switch
        _foregroundWatcher?.ArmGracePeriod(TimeSpan.FromSeconds(3));

        if (sessionManager == null || hwnd == IntPtr.Zero)
        {
            return "error: session manager or window handle not initialized";
        }

        // Reload manifests so newly imported wallpapers are visible without restarting AppRunner
        if (!ReloadMergedWallpapers(wallpapers))
        {
            return "error: manifest reload failed";
        }

        if (newIndex < 1 || newIndex > wallpapers.Count)
        {
            return $"error: invalid wallpaper index. Must be between 1 and {wallpapers.Count}";
        }

        WallpaperEntry newWallpaper = wallpapers[newIndex - 1];
        string videoPath = ResolveWallpaperVideoPath(newWallpaper.Video);

        if (!File.Exists(videoPath))
        {
            return $"error: video file not found: {videoPath}";
        }

        Console.WriteLine($"\n[HotSwap] Initiating swap to wallpaper #{newIndex}: '{newWallpaper.Title}'...");

        var sessions = sessionManager.Sessions;
        if (sessions.Count == 0)
        {
            return "error: no active wallpaper sessions found";
        }

        var oldSession = sessions[0];
        var activePipeline = oldSession.MediaPipeline;

        // Idea 1: Kick off preload for the NEW wallpaper before we even pause the old one.
        // By the time we call LoadMedia() below, the Media object may already be built.
        try { activePipeline.PreloadMedia(videoPath); } catch { }

        try
        {
            // 1. Gracefully pause old session first
            try
            {
                oldSession.Pause();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HotSwap] Warning during pause: {ex.Message}");
            }

            activePipeline.LoadMedia(videoPath);

            var newSession = new WallpaperSession(
                hwnd,
                newWallpaper,
                activePipeline,
                oldSession.Monitor);

            sessionManager.ReplaceSession(oldSession, newSession);

            _bridgeLayout = null;
            _activePipeline = activePipeline;
            _finalWallpaperIndex = newIndex;

            UpdateActiveStateFile(newIndex, newWallpaper.Title, isPlaying: true, isReady: false);
            newSession.Play();
            _pausedByHost = false;
            if (_pausedByBattery) newSession.Pause();

            // Run post-swap transparency and trimming in background without blocking IPC acknowledgement response
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500);
                    WindowUtil.MakeChildrenTransparent(hwnd);
                    TrimProcessMemory(runEmptyWorkingSet: false);
                    LogMemory("hotswap.trimmed");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[HotSwap] Warning during post-swap tasks: {ex.Message}");
                }
            });

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[HotSwap] Playback started for '{newWallpaper.Title}'.");
            Console.ResetColor();
            return "success";
        }
        catch (Exception ex)
        {
            return $"error: failed to complete hot-swap: {ex.Message}";
        }
    }

    private static bool ReloadMergedWallpapers(List<WallpaperEntry> wallpapers)
    {
        // Idea 2: Cache hit — manifests haven't changed on disk; skip disk I/O entirely.
        if (_manifestCacheValid && wallpapers.Count > 0)
        {
            return true;
        }

        try
        {
            var fresh = new List<WallpaperEntry>();

            // Default manifest
            string manifestPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WallpaperManifest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    var defaultManifest = WallpaperLibrary.Load(manifestPath);
                    if (defaultManifest.Wallpapers != null)
                        fresh.AddRange(defaultManifest.Wallpapers);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Manifest] Failed to reload default manifest: {ex.Message}");
                }
            }

            // User manifest
            string userManifestPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WallpaperTurbo", "WallpaperManifest.json");
            if (File.Exists(userManifestPath))
            {
                try
                {
                    var userManifest = WallpaperLibrary.Load(userManifestPath);
                    if (userManifest.Wallpapers != null)
                        fresh.AddRange(userManifest.Wallpapers);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Manifest] Failed to reload user manifest: {ex.Message}");
                }
            }

            if (fresh.Count == 0)
            {
                Console.Error.WriteLine("[Manifest] Reload yielded zero wallpapers; keeping previous list.");
                return false;
            }

            wallpapers.Clear();
            wallpapers.AddRange(fresh);
            _manifestCacheValid = true;
            Console.WriteLine($"[Manifest] Reloaded {fresh.Count} wallpapers from disk.");
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Manifest] Reload failed, keeping stale list: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Idea 2: Starts FileSystemWatchers on both manifest paths.
    /// On any change (Created/Changed/Deleted/Renamed), the cache is invalidated so the next swap
    /// re-reads from disk. Between changes, zero disk I/O happens during swaps.
    /// </summary>
    private static void SetupManifestWatchers(string defaultManifestPath, string userManifestPath)
    {
        void StartWatcher(string path, ref FileSystemWatcher? watcher)
        {
            try
            {
                string? dir = Path.GetDirectoryName(path);
                string? file = Path.GetFileName(path);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file)) return;

                // Don't crash if the directory doesn't exist yet
                if (!Directory.Exists(dir)) return;

                watcher = new FileSystemWatcher(dir, file)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };

                void Invalidate(object? s, FileSystemEventArgs e)
                {
                    _manifestCacheValid = false;
                    Console.WriteLine($"[Manifest] Cache invalidated: '{e.Name}' changed on disk.");
                }

                watcher.Changed += Invalidate;
                watcher.Created += Invalidate;
                watcher.Deleted += Invalidate;
                watcher.Renamed += (s, e) => { _manifestCacheValid = false; Console.WriteLine($"[Manifest] Cache invalidated: '{e.OldName}' renamed."); };
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Manifest] Warning: FileSystemWatcher setup failed for '{path}': {ex.Message}");
            }
        }

        StartWatcher(defaultManifestPath, ref _defaultManifestWatcher);
        StartWatcher(userManifestPath, ref _userManifestWatcher);
    }

    private static void ShowMissingWallpaperWarning(
        string videoPath)
    {
        Console.ForegroundColor =
            ConsoleColor.Yellow;

        Console.WriteLine(
            "\n==========================================================");

        Console.WriteLine(
            "WARNING: Video file not found!");

        Console.WriteLine(
            $"Current target: {videoPath}");

        Console.WriteLine(
            "==========================================================\n");

        Console.ResetColor();
    }

    private static void PrintBanner()
    {
        Console.Title =
            "Wallpaper Turbo";
    }

    private static void PrintTopology(
        IEnumerable<GpuInfo> gpus)
    {
        Console.WriteLine(
            "=== Wallpaper Turbo — Detected GPU Topology ===\n");

        List<GpuInfo> list =
            new(gpus);

        if (list.Count == 0)
        {
            Console.WriteLine(
                "No GPUs detected.");

            return;
        }

        for (int i = 0;
             i < list.Count;
             i++)
        {
            GpuInfo gpu =
                list[i];

            Console.WriteLine(
                $"GPU #{i + 1}: {gpu.Name}");

            Console.WriteLine(
                $"  Vendor     : {gpu.Vendor}");

            Console.WriteLine(
                $"  Type       : {gpu.TypeLabel}");

            if (!string.IsNullOrWhiteSpace(gpu.DriverVersion))
            {
                Console.WriteLine(
                    $"  Driver     : {gpu.DriverVersion}{(string.IsNullOrWhiteSpace(gpu.DriverDate) ? "" : $" ({gpu.DriverDate})")}");
            }

            Console.WriteLine(
                $"  VRAM       : {FormatBytes(gpu.VramBytes)}");

            Console.WriteLine();
        }

        MonitorInfo monitor =
            MonitorManager.GetPrimaryMonitor();

        Console.WriteLine(
            $"{monitor.DeviceName} | {monitor.Width}x{monitor.Height} | Primary: {monitor.IsPrimary}");
    }

    private static string FormatBytes(
        ulong bytes)
    {
        if (bytes == 0)
            return "Unknown";

        string[] units =
        {
            "B",
            "KB",
            "MB",
            "GB",
            "TB"
        };

        double value =
            bytes;

        int unit =
            0;

        while (value >= 1024 &&
               unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Format(
            "{0:0.##} {1}",
            value,
            units[unit]);
    }

    private static string FormatBytes(
        long bytes)
    {
        if (bytes <= 0)
            return "0 B";

        string[] units =
        {
            "B",
            "KB",
            "MB",
            "GB",
            "TB"
        };

        double value =
            bytes;

        int unit =
            0;

        while (value >= 1024 &&
               unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Format(
            "{0:0.##} {1}",
            value,
            units[unit]);
    }

    public static void TrimProcessMemory(bool runEmptyWorkingSet = true)
    {
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            if (runEmptyWorkingSet)
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                WallpaperTurbo.Core.Interop.NativeMethods.EmptyWorkingSet(process.Handle);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Memory] Trim failed: {ex.Message}");
        }
    }

    private static void LogMemory(
        string checkpoint,
        bool force = false)
    {
        if (!_memoryDiagnostics && !force)
            return;

        try
        {
            using var process =
                System.Diagnostics.Process.GetCurrentProcess();

            process.Refresh();

            GCMemoryInfo gcInfo =
                GC.GetGCMemoryInfo();

            Console.WriteLine(
                $"[Memory:{checkpoint}] " +
                $"Private={FormatBytes(process.PrivateMemorySize64)}, " +
                $"WorkingSet={FormatBytes(process.WorkingSet64)}, " +
                $"Virtual={FormatBytes(process.VirtualMemorySize64)}, " +
                $"Managed={FormatBytes(GC.GetTotalMemory(false))}, " +
                $"GCHeap={FormatBytes(gcInfo.HeapSizeBytes)}, " +
                $"Committed={FormatBytes(gcInfo.TotalCommittedBytes)}, " +
                $"Handles={process.HandleCount}, " +
                $"Threads={process.Threads.Count}");
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"[Memory:{checkpoint}] Failed to read process memory: {ex.Message}");
        }
    }

    private static string PtrToString(
        IntPtr p)
    {
        if (p == IntPtr.Zero)
            return "0x0";

        return IntPtr.Size == 8
            ? $"0x{p.ToInt64():X}"
            : $"0x{p.ToInt32():X}";
    }

    private static bool StopRunningInstances()
    {
        uint currentId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        var targetPids = new System.Collections.Generic.HashSet<uint>();

        try
        {
            // Enumerate all windows to find WallpaperTurbo render windows
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder(256);
                if (NativeMethods.GetClassName(hwnd, sb, sb.Capacity) > 0)
                {
                    string className = sb.ToString();
                    if (className.StartsWith("WallpaperTurbo_RenderWindow_Class", StringComparison.OrdinalIgnoreCase))
                    {
                        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                        if (pid != 0 && pid != currentId)
                        {
                            targetPids.Add(pid);
                        }
                    }
                }

                // Also check children
                NativeMethods.EnumChildWindows(hwnd, (childHwnd, __) =>
                {
                    System.Text.StringBuilder sbChild = new System.Text.StringBuilder(256);
                    if (NativeMethods.GetClassName(childHwnd, sbChild, sbChild.Capacity) > 0)
                    {
                        string className = sbChild.ToString();
                        if (className.StartsWith("WallpaperTurbo_RenderWindow_Class", StringComparison.OrdinalIgnoreCase))
                        {
                            NativeMethods.GetWindowThreadProcessId(childHwnd, out uint pid);
                            if (pid != 0 && pid != currentId)
                            {
                                targetPids.Add(pid);
                            }
                        }
                    }
                    return true;
                }, IntPtr.Zero);

                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Stop] Warning: Error enumerating windows: {ex.Message}");
        }

        string currentName = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
        var candidateNames = new System.Collections.Generic.List<string> { "dotnet", "WallpaperTurbo.AppRunner", currentName };

        try
        {
            // Add process-name-based candidates as fallback
            foreach (string processName in candidateNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var processes = System.Diagnostics.Process.GetProcessesByName(processName);
                foreach (var process in processes)
                {
                    if (process.Id == (int)currentId)
                        continue;

                    bool isWallpaperProcess = false;

                    if (processName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            foreach (System.Diagnostics.ProcessModule module in process.Modules)
                            {
                                if (module.ModuleName.Contains("WallpaperTurbo", StringComparison.OrdinalIgnoreCase) ||
                                    module.ModuleName.Contains("LibVLCSharp", StringComparison.OrdinalIgnoreCase))
                                {
                                    isWallpaperProcess = true;
                                    break;
                                }
                            }
                        }
                        catch
                        {
                            // Protect against access-denied or architecture mismatch
                        }
                    }
                    else
                    {
                        try
                        {
                            string exePath = process.MainModule?.FileName ?? string.Empty;
                            if (exePath.Contains("WallpaperTurbo", StringComparison.OrdinalIgnoreCase))
                            {
                                isWallpaperProcess = true;
                            }
                        }
                        catch
                        {
                            // Fallback to true if access is denied to read process main module
                            isWallpaperProcess = true;
                        }
                    }

                    if (isWallpaperProcess)
                    {
                        targetPids.Add((uint)process.Id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Stop] Warning: Error checking process names: {ex.Message}");
        }

        try
        {
            int stoppedCount = 0;
            bool allStopped = true;
            foreach (uint pid in targetPids)
            {
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                    process.Kill(true); // Kill process and its children recursively
                    // Driver teardown can outlast Kill even when the stop request succeeds.
                    if (process.WaitForExit(8000))
                    {
                        stoppedCount++;
                        Console.WriteLine($"Successfully terminated Wallpaper Turbo process (PID: {pid}).");
                    }
                    else
                    {
                        allStopped = false;
                        Console.WriteLine($"Timed out stopping Wallpaper Turbo process (PID: {pid}).");
                    }
                }
                catch (ArgumentException)
                {
                    // The process exited after discovery.
                }
                catch (Exception ex)
                {
                    allStopped = false;
                    Console.WriteLine($"Failed to stop process {pid}: {ex.Message}");
                }
            }

            if (stoppedCount > 0)
            {
                Console.WriteLine($"Stopped {stoppedCount} running instance(s) of Wallpaper Turbo.");
            }
            else if (allStopped)
            {
                Console.WriteLine("No other running instances of Wallpaper Turbo found.");
            }

            return allStopped;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error terminating processes: {ex.Message}");
            return false;
        }
    }

    private static void UpdateActiveStateFile(int index, string title, bool isPlaying, bool isReady = false)
    {
        lock (_stateFileLock)
        {
            // Remember the last written state so the heartbeat can refresh the timestamp
            _lastStateIndex = index;
            _lastStateTitle = title;
            _lastStateIsPlaying = isPlaying;
            _lastStateIsReady = isReady;

            try
            {
                string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WallpaperTurbo");
                Directory.CreateDirectory(appDataDir);
                string stateFilePath = Path.Combine(appDataDir, "active_state.json");

                var state = new Dictionary<string, object>
                {
                    { "ProcessId", Environment.ProcessId },
                    { "ActiveWallpaperIndex", index },
                    { "ActiveWallpaperTitle", title },
                    { "IsPlaying", isPlaying },
                    { "IsReady", isReady },
                    { "IpcPipeName", IpcPipeName },
                    { "UpdatedAtUtc", DateTime.UtcNow.ToString("o") }
                };

                if (int.TryParse(Environment.GetEnvironmentVariable("WT_BRIDGE_PID"), out var owner))
                {
                    state["SupervisorPid"] = owner;
                    state["Mute"] = _muteAudio;
                    if (_bridgeLayout.HasValue) state["Layout"] = (int)_bridgeLayout.Value;
                }
                string json = System.Text.Json.JsonSerializer.Serialize(state);
                string tempFilePath = stateFilePath + ".tmp";
                File.WriteAllText(tempFilePath, json);
                File.Move(tempFilePath, stateFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[State] Failed to write active state file: {ex.Message}");
            }
        }
    }
}
