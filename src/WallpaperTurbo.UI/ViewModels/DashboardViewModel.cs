using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WallpaperTurbo.Core.Display;
using WallpaperTurbo.UI.Models;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.Services.Power;

namespace WallpaperTurbo.UI.ViewModels;

public class MonitorTopologyItem
{
    public int Number { get; set; }
    public string Resolution { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string DisplayString => $"{Resolution}\n{Type}";
}

public partial class DashboardViewModel : ObservableObject, IDisposable
{
    public static string? NormalizeWallpaperId(string? id) => AppSettings.NormalizeWallpaperId(id);

    public event EventHandler<string>? ApplyRollbackError;

    private readonly System.Threading.Timer? _greetingTimer;
    private bool _disposed;

    [ObservableProperty] private bool _isPlaying = true;
    [ObservableProperty] private bool _isApplying;

    private readonly WallpaperService _wallpaperService;
    private List<WallpaperEntry> _allWallpapers = new();

    // Collection of dynamic wallpapers bound to the Library grid
    public ObservableCollection<WallpaperEntry> FilteredWallpapers { get; } = new();

    // Collection of recently used wallpapers
    public ObservableCollection<WallpaperEntry> RecentlyUsedWallpapers { get; } = new();

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedCategory = "All";

    // Dynamic Greeting Banner Properties
    [ObservableProperty] private string _greetingHeader = "Good Evening";
    [ObservableProperty] private string _greetingSubtext = "Your engine is running smoothly.";

    // Real-Time Telemetry Properties
    [ObservableProperty] private double _gpuValue;
    [ObservableProperty] private double _videoDecodeValue;
    [ObservableProperty] private double _cpuValue;
    [ObservableProperty] private string _ramValueText = "N/A";
    [ObservableProperty] private string _vramValueText = "N/A";
    [ObservableProperty] private string _ramGbText = "N/A";
    [ObservableProperty] private string _vramGbText = "N/A";

    [ObservableProperty] private double _ramPercentage;
    [ObservableProperty] private double _vramPercentage;

    // Engine Status Properties
    [ObservableProperty] private string _rendererText = "None";
    [ObservableProperty] private string _hardwareDecodeText = "Inactive";
    [ObservableProperty] private string _dwmCompositionText = "Unavailable";
    [ObservableProperty] private string _workerWText = "No";
    [ObservableProperty] private string _presentationText = "Below Icons";
    [ObservableProperty] private string _frameSyncText = "Optimized";

    private readonly ISettingsStore _settingsStore;
    private readonly IBatterySaverPolicy _batterySaverPolicy;
    private readonly Action<bool> _applyStartWithWindows;
    private bool _isSyncing = false;

    // Quick Controls properties (switches)
    [ObservableProperty] private bool _pauseOnMaximized = true;
    [ObservableProperty] private bool _muteAudio = false;
    [ObservableProperty] private bool _startWithWindows = true;
    [ObservableProperty] private bool _autoStartEngine = true;

    // Featured Hero Section Wallpapers
    [ObservableProperty] private WallpaperEntry? _heroWallpaper;
    [ObservableProperty] private WallpaperEntry? _subHero1;
    [ObservableProperty] private WallpaperEntry? _subHero2;
    [ObservableProperty] private WallpaperEntry? _subHero3;
    [ObservableProperty] private WallpaperEntry? _activeWallpaper;
    [ObservableProperty] private WallpaperEntry? _lastDisplayedWallpaper;

    public WallpaperEntry? CurrentWallpaper => ActiveWallpaper ?? LastDisplayedWallpaper ?? HeroWallpaper;

    public bool IsCurrentWallpaperPlaying => ActiveWallpaper != null && CurrentWallpaper != null && ActiveWallpaper.Id == CurrentWallpaper.Id;

    public ObservableCollection<WallpaperEntry> RecentPreview { get; } = new();

    [RelayCommand]
    private void ToggleAudio() => MuteAudio = !MuteAudio;

    [RelayCommand]
    private async Task StepWallpaperAsync(string direction)
    {
        int count = _allWallpapers.Count;
        if (count < 2 || PlayWallpaperCommand.IsRunning) return;

        int current = _allWallpapers.FindIndex(w => w.Id == CurrentWallpaper?.Id);
        int offset = direction switch
        {
            "Previous" => -1,
            "Shuffle" => Random.Shared.Next(1, count),
            _ => 1
        };
        int index = current < 0 ? 0 : (current + offset + count) % count;
        await PlayWallpaperCommand.ExecuteAsync(_allWallpapers[index]);
    }

    public bool HasWallpapers => _allWallpapers.Count > 0;

    [ObservableProperty]
    private bool _isLoading = true;

    partial void OnActiveWallpaperChanged(WallpaperEntry? value)
    {
        OnPropertyChanged(nameof(CurrentWallpaper));
        OnPropertyChanged(nameof(IsCurrentWallpaperPlaying));
        if (value != null)
        {
            LastDisplayedWallpaper = value;
            RegisterPlayedWallpaper(value);
        }
    }

    partial void OnLastDisplayedWallpaperChanged(WallpaperEntry? value)
    {
        OnPropertyChanged(nameof(CurrentWallpaper));
        OnPropertyChanged(nameof(IsCurrentWallpaperPlaying));
    }

    partial void OnHeroWallpaperChanged(WallpaperEntry? value)
    {
        OnPropertyChanged(nameof(CurrentWallpaper));
        OnPropertyChanged(nameof(IsCurrentWallpaperPlaying));
    }

    // Collection of active monitors
    public ObservableCollection<MonitorTopologyItem> Monitors { get; } = new();

    private double _lastGpu = -1;
    private double _lastVideoDecode = -1;
    private double _lastCpu = -1;
    private double _lastRam = -1;
    private double _lastVram = -1;

    public DiagnosticsService Diagnostics { get; }

    public System.Windows.Visibility DevOverlayVisibility
    {
        get
        {
#if DEBUG
            return System.Windows.Visibility.Visible;
#else
            return System.Windows.Visibility.Collapsed;
#endif
        }
    }

    public DashboardViewModel(
        WallpaperService wallpaperService,
        DiagnosticsService diagnosticsService,
        ISettingsStore settingsStore,
        IBatterySaverPolicy? batterySaverPolicy = null)
        : this(wallpaperService, diagnosticsService, settingsStore, batterySaverPolicy, ApplyStartWithWindows)
    {
    }

    internal DashboardViewModel(
        WallpaperService wallpaperService,
        DiagnosticsService diagnosticsService,
        ISettingsStore settingsStore,
        IBatterySaverPolicy? batterySaverPolicy,
        Action<bool> applyStartWithWindows)
    {
        StartupDiagnostics.Log("DashboardViewModel constructor ENTRY");
        _wallpaperService = wallpaperService;
        Diagnostics = diagnosticsService;
        RecentlyUsedWallpapers.CollectionChanged += (_, _) => SyncRecentPreview();
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _batterySaverPolicy = batterySaverPolicy ?? new BatterySaverPolicy();
        _applyStartWithWindows = applyStartWithWindows ?? throw new ArgumentNullException(nameof(applyStartWithWindows));

        // Hydrate from settings store
        var settings = _settingsStore.Load();
        _isSyncing = true;
        try
        {
            _muteAudio = settings.MuteAudio;
            _pauseOnMaximized = settings.PauseOnMaximized;
            _startWithWindows = settings.StartWithWindows;
            _autoStartEngine = settings.AutoStartWallpaperEngine;
        }
        finally
        {
            _isSyncing = false;
        }

        // Add active monitors dynamically from MonitorManager
        try
        {
            var realMonitors = MonitorManager.GetMonitors();
            for (int i = 0; i < realMonitors.Count; i++)
            {
                var m = realMonitors[i];
                Monitors.Add(new MonitorTopologyItem
                {
                    Number = i + 1,
                    Resolution = $"{m.Width} x {m.Height}",
                    Type = m.IsPrimary ? "Primary" : "Secondary"
                });
            }
        }
        catch (Exception ex)
        {
            StartupDiagnostics.Log($"Failed to get monitors in DashboardViewModel: {ex.Message}");
        }

        if (Monitors.Count == 0)
        {
            // Fallback default
            Monitors.Add(new MonitorTopologyItem { Number = 1, Resolution = "1920 x 1080", Type = "Primary" });
        }

        UpdateGreeting();
        _greetingTimer = new System.Threading.Timer(_ => RunOnUi(UpdateGreeting), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        // Listen to external settings changes
        _settingsStore.SettingsChanged += OnSettingsStoreChanged;

        // Load dynamic library
        _ = LoadLibraryAsync(initial: true).ContinueWith(t =>
        {
            if (t.IsFaulted)
                System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] LoadLibraryAsync failed: {t.Exception?.InnerException?.Message}");
        }, TaskContinuationOptions.OnlyOnFaulted);
        StartupDiagnostics.LogWithMemory("DashboardViewModel constructor EXIT");
    }

    private void OnSettingsStoreChanged(object? sender, AppSettings newSettings)
    {
        if (_disposed) return;

        RunOnUiAsync(() =>
        {
            if (_disposed) return;

            bool startWithWindowsChanged = StartWithWindows != newSettings.StartWithWindows;

            _isSyncing = true;
            try
            {
                if (MuteAudio != newSettings.MuteAudio) MuteAudio = newSettings.MuteAudio;
                if (PauseOnMaximized != newSettings.PauseOnMaximized) PauseOnMaximized = newSettings.PauseOnMaximized;
                if (startWithWindowsChanged) StartWithWindows = newSettings.StartWithWindows;
                if (AutoStartEngine != newSettings.AutoStartWallpaperEngine) AutoStartEngine = newSettings.AutoStartWallpaperEngine;
            }
            finally
            {
                _isSyncing = false;
            }

            if (startWithWindowsChanged)
            {
                try
                {
                    _applyStartWithWindows(newSettings.StartWithWindows);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] Failed to sync StartWithWindows on settings change: {ex.Message}");
                }
            }
        });
    }

    partial void OnMuteAudioChanged(bool value)
    {
        if (_isSyncing) return;

        _ = _wallpaperService.SetMuteAsync(value).ContinueWith(t =>
        {
            if (t.IsFaulted)
                System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] SetMuteAsync failed: {t.Exception?.InnerException?.Message}");
        }, TaskContinuationOptions.OnlyOnFaulted);

        var settings = _settingsStore.Load();
        settings.MuteAudio = value;
        _settingsStore.Save(settings);
    }

    partial void OnPauseOnMaximizedChanged(bool value)
    {
        if (_isSyncing) return;

        string profile = value ? "Maximized" : "Disabled";
        _wallpaperService.ActivePauseProfile = profile;
        _ = _wallpaperService.UpdatePauseProfileAsync(profile);

        var settings = _settingsStore.Load();
        settings.PauseOnMaximized = value;
        _settingsStore.Save(settings);
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_isSyncing) return;

        try
        {
            _applyStartWithWindows(value);

            var settings = _settingsStore.Load();
            settings.StartWithWindows = value;
            _settingsStore.Save(settings);
        }
        catch (Exception ex)
        {
            // Revert the toggle so the UI reflects the actual registry state
            _isSyncing = true;
            try
            {
                StartWithWindows = !value;
            }
            finally
            {
                _isSyncing = false;
            }

            ShowErrorDialog($"Could not update Start with Windows setting.\n\n{ex.Message}");
        }
    }

    private void ShowErrorDialog(string message)
    {
        System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
        {
            var mainVm = App.GetService<MainViewModel>();
            mainVm.DialogTitle = "Start with Windows";
            mainVm.DialogMessage = message;
            mainVm.IsDialogCancelVisible = false;
            mainVm.DialogConfirmCommand = new RelayCommand(() => mainVm.IsDialogVisible = false);
            mainVm.IsDialogVisible = true;
        });
    }

    private const string RunKeyPath = StartupConstants.RunKeyPath;
    private const string RunValueName = StartupConstants.RunValueName;

    private static void ApplyStartWithWindows(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath))
                    throw new InvalidOperationException("Could not locate the Wallpaper Turbo executable.");

                key.SetValue(RunValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }

            key.DeleteValue(StartupConstants.LegacyRunValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to update Start with Windows registry key: {ex.Message}");
            throw; // Let the caller decide whether to revert the UI toggle
        }
    }

    public void UpdateGreeting()
    {
        var hour = DateTime.Now.Hour;
        if (hour >= 5 && hour < 12)
        {
            GreetingHeader = "Good Morning";
        }
        else if (hour >= 12 && hour < 17)
        {
            GreetingHeader = "Good Afternoon";
        }
        else
        {
            GreetingHeader = "Good Evening";
        }

        if (_wallpaperService != null)
        {
            GreetingSubtext = _wallpaperService.IsEngineRunning()
                ? "Your engine is running smoothly."
                : "Start the engine to activate live desktop.";
        }
    }

    public Task LoadLibraryAsync() => LoadLibraryAsync(initial: false);

    private async Task LoadLibraryAsync(bool initial)
    {
        try
        {
            _allWallpapers = initial
                ? await _wallpaperService.GetInitialWallpapersAsync()
                : await _wallpaperService.GetWallpapersAsync();
            await LoadFeaturedWallpapersAsync();
            await LoadRecentlyUsedHistoryAsync();
            ApplyFilter();

            if (_allWallpapers.Count == 0)
            {
                ActiveWallpaper = null;
                HeroWallpaper = null;
                LastDisplayedWallpaper = null;
                RecentlyUsedWallpapers.Clear();
                
                GpuValue = 0;
                VideoDecodeValue = 0;
                CpuValue = 0;

                TelemetryService? telemetry = null;
                try
                {
                    telemetry = App.GetService<TelemetryService>();
                }
                catch { }

                if (telemetry != null)
                {
                    RamValueText = $"0.0 / {telemetry.CurrentMetrics.RamTotalGb:0} GB";
                    VramValueText = $"0.0 / {telemetry.CurrentMetrics.VramTotalGb:0} GB";
                }
                else
                {
                    RamValueText = "0.0 / 16 GB";
                    VramValueText = "0.0 / 8 GB";
                }

                RamGbText = "0.0 GB";
                VramGbText = "0.0 GB";
                RamPercentage = 0;
                VramPercentage = 0;
                RendererText = "None";
                HardwareDecodeText = "Inactive";
                WorkerWText = "No";
                DwmCompositionText = "Disabled";
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] LoadLibraryAsync error: {ex}");
        }
        finally
        {
            OnPropertyChanged(nameof(HasWallpapers));
            IsLoading = false;
        }
    }

    public async Task LoadFeaturedWallpapersAsync()
    {
        var savedId = _settingsStore.Load().LastActiveWallpaperId;
        var defaultWallpaper = (!string.IsNullOrEmpty(savedId) ? _allWallpapers.FirstOrDefault(w => w.Id == savedId) : null)
            ?? (_allWallpapers.Count > 0 ? _allWallpapers[0] : null);

        if (_allWallpapers.Count >= 4)
        {
            HeroWallpaper = defaultWallpaper ?? _allWallpapers[0];
            SubHero1 = _allWallpapers[1];
            SubHero2 = _allWallpapers[2];
            SubHero3 = _allWallpapers[3];
        }
        else if (_allWallpapers.Count >= 3)
        {
            HeroWallpaper = defaultWallpaper ?? _allWallpapers[0];
            SubHero1 = _allWallpapers[1];
            SubHero2 = _allWallpapers[2];
            SubHero3 = _allWallpapers[0];
        }
        else if (_allWallpapers.Count > 0)
        {
            HeroWallpaper = defaultWallpaper ?? _allWallpapers[0];
            SubHero1 = _allWallpapers[0];
            SubHero2 = _allWallpapers[0];
            SubHero3 = _allWallpapers[0];
        }
        else
        {
            HeroWallpaper = null;
            SubHero1 = null;
            SubHero2 = null;
            SubHero3 = null;
        }
        await Task.CompletedTask;
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnSelectedCategoryChanged(string value) => ApplyFilter();

    [RelayCommand]
    private void SelectCategory(string category)
    {
        SelectedCategory = category;
    }

    public void ApplyFilter()
    {
        var query = _allWallpapers.AsEnumerable();

        // 1. Search text filter
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            string searchLower = SearchText.ToLowerInvariant();
            query = query.Where(w => w.Title.Contains(searchLower, StringComparison.OrdinalIgnoreCase) ||
                                     w.Author.Contains(searchLower, StringComparison.OrdinalIgnoreCase) ||
                                     w.Tags.Any(t => t.Contains(searchLower, StringComparison.OrdinalIgnoreCase)));
        }

        // 2. Selected Category filter
        if (!string.Equals(SelectedCategory, "All", StringComparison.OrdinalIgnoreCase))
        {
            string categoryLower = SelectedCategory.ToLowerInvariant();
            if (categoryLower == "4k")
            {
                query = query.Where(w => w.Resolution.Contains("3840"));
            }
            else if (categoryLower == "ultrawide")
            {
                query = query.Where(w => w.Resolution.Contains("3440"));
            }
            else
            {
                query = query.Where(w => w.Tags.Any(t => t.Equals(categoryLower, StringComparison.OrdinalIgnoreCase)));
            }
        }

        var targetList = query.ToList();

        // 3. Incremental synchronization to avoid list-level resetting
        // Remove items no longer present
        for (int i = FilteredWallpapers.Count - 1; i >= 0; i--)
        {
            if (!targetList.Contains(FilteredWallpapers[i]))
            {
                FilteredWallpapers.RemoveAt(i);
            }
        }

        // Add or move items to match targetList exactly in order
        for (int i = 0; i < targetList.Count; i++)
        {
            var targetItem = targetList[i];
            int currentIndex = FilteredWallpapers.IndexOf(targetItem);
            if (currentIndex == -1)
            {
                FilteredWallpapers.Insert(i, targetItem);
            }
            else if (currentIndex != i)
            {
                FilteredWallpapers.Move(currentIndex, i);
            }
        }
    }

    public void UpdateTelemetry(TelemetryMetrics m)
    {
        UpdateGreeting();

        // Sync ActiveWallpaper property based on running state and active title
        var mainVm = App.GetService<MainViewModel>();
        if (mainVm != null && !IsApplying && !mainVm.IsApplyingWallpaper)
        {
            if (!mainVm.IsEngineRunning)
            {
                if (ActiveWallpaper != null) ActiveWallpaper = null;
            }
            else
            {
                string activeTitle = mainVm.ActiveWallpaperTitle;
                if (ActiveWallpaper == null || ActiveWallpaper.Title != activeTitle)
                {
                    ActiveWallpaper = _allWallpapers.FirstOrDefault(w => w.Title == activeTitle);
                }
            }
        }

        // 0.5% dead-band filter to prevent layout over-refresh stutters for micro-changes
        if (Math.Abs(m.GpuUsage - _lastGpu) >= 0.5 || m.GpuUsage == 0.0)
        {
            GpuValue = m.IsGpuAvailable ? m.GpuUsage : 0;
            _lastGpu = m.GpuUsage;
        }

        if (Math.Abs(m.VideoDecodeUsage - _lastVideoDecode) >= 0.5 || m.VideoDecodeUsage == 0.0)
        {
            VideoDecodeValue = m.IsVideoDecodeAvailable ? m.VideoDecodeUsage : 0;
            _lastVideoDecode = m.VideoDecodeUsage;
        }

        if (Math.Abs(m.CpuUsage - _lastCpu) >= 0.5 || m.CpuUsage == 0.0)
        {
            CpuValue = m.IsCpuAvailable ? m.CpuUsage : 0;
            _lastCpu = m.CpuUsage;
        }
        
        // Ram formatting with 0.1 GB filter
        if (Math.Abs(m.RamUsageGb - _lastRam) >= 0.1 || m.RamUsageGb == 0.0)
        {
            RamValueText = m.IsRamAvailable ? $"{m.RamUsageGb:0.0} / {m.RamTotalGb:0} GB" : "N/A";
            RamGbText = m.IsRamAvailable ? $"{m.RamUsageGb:0.0} GB" : "N/A";
            RamPercentage = m.IsRamAvailable ? CalculatePercentage(m.RamUsageGb, m.RamTotalGb) : 0;
            _lastRam = m.RamUsageGb;
        }

        // Vram formatting with 0.05 GB filter
        if (Math.Abs(m.VramUsageGb - _lastVram) >= 0.05 || m.VramUsageGb == 0.0)
        {
            VramValueText = m.IsVramAvailable ? $"{m.VramUsageGb:0.0} / {m.VramTotalGb:0} GB" : "N/A";
            VramGbText = m.IsVramAvailable ? $"{m.VramUsageGb:0.0} GB" : "N/A";
            VramPercentage = m.IsVramAvailable ? CalculatePercentage(m.VramUsageGb, m.VramTotalGb) : 0;
            _lastVram = m.VramUsageGb;
        }

        // Engine Status Indicators (Only trigger property setters if values actually changed)
        if (RendererText != m.Renderer) RendererText = m.Renderer;
        if (HardwareDecodeText != m.HardwareDecodeStatus) HardwareDecodeText = m.HardwareDecodeStatus;
        
        string compositionState = !m.IsDwmCompositionAvailable
            ? "Unavailable"
            : m.IsDwmCompositionEnabled ? "Optimized" : "Disabled";
        if (DwmCompositionText != compositionState) DwmCompositionText = compositionState;

        string workerWState = m.IsWorkerWAttached ? "Yes" : "No";
        if (WorkerWText != workerWState) WorkerWText = workerWState;
    }

    [RelayCommand]
    private async Task PlayWallpaperAsync(WallpaperEntry? wp)
    {
        if (wp == null) return;

        var mainVm = App.GetService<MainViewModel>();

        // If the wallpaper is already active and playing, toggle it off by stopping playback
        if (ActiveWallpaper != null && wp.Id == ActiveWallpaper.Id)
        {
            if (mainVm != null)
            {
                await mainVm.StopCommand.ExecuteAsync(null);
            }
            return;
        }

        await ApplyWallpaperAsync(wp);
    }

    internal async Task<bool> ApplyWallpaperAsync(WallpaperEntry? target, bool forceFreshLaunch = false)
    {
        var mainVm = App.GetService<MainViewModel>();
        if (target == null || IsApplying || mainVm == null || mainVm.IsApplyingWallpaper)
            return false;

        var previousWallpaper = ActiveWallpaper;
        bool wasPlaying = mainVm.IsPlaying;
        bool engineWasRunning = _wallpaperService.IsEngineRunning();
        string pauseMode = PauseOnMaximized ? "Maximized" : "None";
        int previousIndex = 0;
        bool attemptedLaunch = false;
        string failureMessage = "The wallpaper could not be displayed.";

        async Task<bool> LaunchAndConfirmAsync(int index, bool fresh = false)
        {
            return await mainVm.RunWallpaperTransitionAsync(async () =>
            {
                if (fresh && _wallpaperService.IsEngineRunning() &&
                    !await _wallpaperService.StopPlaybackAsync())
                {
                    return null;
                }

                return await _wallpaperService.LaunchWallpaperAsync(index, pauseMode,
                    forceFreshLaunch: fresh, rememberWallpaper: false) ? index : null;
            });
        }

        IsApplying = true;
        try
        {
            try
            {
                var wallpapers = await _wallpaperService.GetWallpapersAsync();
                int index = wallpapers.FindIndex(w => w.Id == target.Id) + 1;
                int activeIndex = _wallpaperService.GetActiveWallpaperIndex();
                if (engineWasRunning && activeIndex > 0 && activeIndex <= wallpapers.Count)
                {
                    previousIndex = activeIndex;
                    previousWallpaper = wallpapers[activeIndex - 1];
                }
                else if (engineWasRunning && previousWallpaper != null)
                {
                    previousIndex = wallpapers.FindIndex(w => w.Id == previousWallpaper.Id) + 1;
                }

                if (index > 0)
                {
                    attemptedLaunch = true;
                    if (await LaunchAndConfirmAsync(index, forceFreshLaunch))
                    {
                        mainVm.SetActiveWallpaperInfo(target.Title, $"{target.Resolution} • {target.Fps}");
                        mainVm.UpdateEngineStatus();
                        // A ready daemon may already be paused by its power policy.
                        IsPlaying = mainVm.IsPlaying = _wallpaperService.ActiveSession?.IsPlaying ?? false;
                        ActiveWallpaper = target;
                        await _wallpaperService.PersistLastActiveWallpaperIdAsync(target.Id);
                        return true;
                    }
                }
                else
                {
                    failureMessage = "The wallpaper is no longer in the library.";
                }
            }
            catch (Exception ex)
            {
                failureMessage = ex.Message;
            }

            string recoveryMessage = string.Empty;
            if (attemptedLaunch)
            {
                bool restored = false;
                try
                {
                    if (previousIndex > 0 && previousWallpaper != null)
                    {
                        // Rejected Rust preloads keep the old slot and its pause reasons intact.
                        restored = _wallpaperService.IsSupervised &&
                            await _wallpaperService.IsReadyIpcAsync(previousIndex);
                        if (!restored)
                        {
                            restored = await LaunchAndConfirmAsync(previousIndex);
                            if (restored && !wasPlaying)
                                restored = await _wallpaperService.PausePlaybackAsync();
                        }
                    }
                    else if (!engineWasRunning)
                    {
                        if (_wallpaperService.IsEngineRunning())
                            await _wallpaperService.StopPlaybackAsync();
                        restored = !_wallpaperService.IsEngineRunning();
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] Wallpaper rollback failed: {ex.Message}");
                }

                if (restored && previousIndex > 0 && previousWallpaper != null)
                {
                    mainVm.SetActiveWallpaperInfo(previousWallpaper.Title, $"{previousWallpaper.Resolution} • {previousWallpaper.Fps}");
                    ActiveWallpaper = previousWallpaper;
                    recoveryMessage = " Restored the previous wallpaper.";
                }
                else
                {
                    mainVm.SetActiveWallpaperInfo("No Active Wallpaper", "None");
                    ActiveWallpaper = null;
                    if (!restored)
                        recoveryMessage = " The previous playback state could not be restored.";
                }

                mainVm.UpdateEngineStatus();
                mainVm.IsPlaying = restored && mainVm.IsEngineRunning && wasPlaying &&
                    (_wallpaperService.ActiveSession?.IsPlaying ?? true);
                IsPlaying = mainVm.IsPlaying;
            }

            string errorMessage = $"Failed to apply \"{target.Title}\". {failureMessage}{recoveryMessage}";
            ApplyRollbackError?.Invoke(this, errorMessage);
            mainVm.DialogTitle = "Apply Wallpaper Failed";
            mainVm.DialogMessage = errorMessage;
            mainVm.IsDialogCancelVisible = false;
            mainVm.DialogConfirmCommand = new RelayCommand(() => mainVm.IsDialogVisible = false);
            mainVm.IsDialogVisible = true;
            return false;
        }
        finally
        {
            IsApplying = false;
        }
    }

    [RelayCommand]
    public void OpenPlaylist(string playlistName)
    {
        var mainVm = App.GetService<MainViewModel>();
        if (mainVm != null)
        {
            var libraryVm = App.GetService<LibraryViewModel>();
            if (libraryVm != null)
            {
                libraryVm.SelectedCategory = playlistName;
            }
            mainVm.NavigateCommand.Execute("Library");
        }
    }

    [RelayCommand]
    private Task TripleClickPlayWallpaperAsync(WallpaperEntry? wp) =>
        ApplyWallpaperAsync(wp, forceFreshLaunch: true);

    // ── Persistent Recently Used History Engine ────────────────────────────────
    
    private const string HistoryFileName = "recent_history.json";
    
    private string GetHistoryPath()
    {
        string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WallpaperTurbo");
        return Path.Combine(appDataDir, HistoryFileName);
    }

    private async Task LoadRecentlyUsedHistoryAsync()
    {
        try
        {
            string path = GetHistoryPath();
            bool hasHistory = File.Exists(path);
            List<string> ids = new();
            if (hasHistory)
            {
                string json = await File.ReadAllTextAsync(path);
                ids = JsonSerializer.Deserialize<List<string>>(json) ?? new();
            }

            var list = new List<WallpaperEntry>();
            foreach (var id in ids)
            {
                var wp = _allWallpapers.FirstOrDefault(w => w.Id == id);
                if (wp != null)
                {
                    list.Add(wp);
                }
            }

            bool historyChanged = false;
            if (hasHistory && list.Count != ids.Count)
            {
                historyChanged = true;
            }

            // Fallback to first 5 wallpapers if history is clean/new
            if (list.Count == 0 && _allWallpapers.Count > 0)
            {
                list = _allWallpapers.Take(5).ToList();
            }

            List<string>? idsToSave = null;
            RunOnUi(() =>
            {
                RecentlyUsedWallpapers.Clear();
                foreach (var wp in list)
                {
                    RecentlyUsedWallpapers.Add(wp);
                }

                if (list.Count > 0)
                {
                    LastDisplayedWallpaper = list[0];
                }
                else
                {
                    LastDisplayedWallpaper = null;
                }

                if (historyChanged)
                {
                    idsToSave = RecentlyUsedWallpapers.Select(w => w.Id).ToList();
                }
            });

            if (idsToSave != null)
            {
                await SaveRecentlyUsedHistoryAsync(idsToSave);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] Load history error: {ex.Message}");
            // Reliable fallback
            RunOnUi(() =>
            {
                RecentlyUsedWallpapers.Clear();
                foreach (var wp in _allWallpapers.Take(5))
                {
                    RecentlyUsedWallpapers.Add(wp);
                }
            });
        }
    }

    private async Task SaveRecentlyUsedHistoryAsync(IReadOnlyList<string> ids)
    {
        try
        {
            string path = GetHistoryPath();
            string dir = Path.GetDirectoryName(path) ?? string.Empty;
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(ids);
            await File.WriteAllTextAsync(path, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] Save history error: {ex.Message}");
        }
    }

    internal static double CalculatePercentage(double value, double total)
    {
        if (total <= 0 || double.IsNaN(total) || double.IsInfinity(total))
        {
            return 0.0;
        }

        var percentage = (value / total) * 100.0;
        return double.IsFinite(percentage) ? percentage : 0.0;
    }

    public void RegisterPlayedWallpaper(WallpaperEntry wp)
    {
        if (wp == null) return;

        List<string>? snapshot = null;
        RunOnUi(() =>
        {
            var existing = RecentlyUsedWallpapers.FirstOrDefault(w => w.Id == wp.Id);
            if (existing != null)
            {
                RecentlyUsedWallpapers.Remove(existing);
            }

            RecentlyUsedWallpapers.Insert(0, wp);

            // Limit to 8 items max
            while (RecentlyUsedWallpapers.Count > 8)
            {
                RecentlyUsedWallpapers.RemoveAt(RecentlyUsedWallpapers.Count - 1);
            }

            snapshot = RecentlyUsedWallpapers.Select(w => w.Id).ToList();
        });

        if (snapshot != null)
        {
            _ = SaveRecentlyUsedHistoryAsync(snapshot).ContinueWith(t =>
            {
                if (t.IsFaulted)
                    System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] SaveRecentlyUsedHistoryAsync failed: {t.Exception?.InnerException?.Message}");
            }, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private void SyncRecentPreview()
    {
        const int maxPreviewItems = 5;
        int targetCount = Math.Min(maxPreviewItems, RecentlyUsedWallpapers.Count);

        for (int i = 0; i < targetCount; i++)
        {
            var desired = RecentlyUsedWallpapers[i];
            if (i < RecentPreview.Count)
            {
                if (!ReferenceEquals(RecentPreview[i], desired))
                {
                    int existingIndex = RecentPreview.IndexOf(desired);
                    if (existingIndex >= 0)
                    {
                        RecentPreview.Move(existingIndex, i);
                    }
                    else
                    {
                        RecentPreview.Insert(i, desired);
                    }
                }
            }
            else
            {
                RecentPreview.Add(desired);
            }
        }

        while (RecentPreview.Count > targetCount)
        {
            RecentPreview.RemoveAt(RecentPreview.Count - 1);
        }
    }

    private void RunOnUi(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher != null)
        {
            if (app.Dispatcher.CheckAccess())
                action();
            else
                app.Dispatcher.Invoke(action);
        }
        else
        {
            action();
        }
    }

    private void RunOnUiAsync(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher != null)
        {
            if (app.Dispatcher.CheckAccess())
                action();
            else
                app.Dispatcher.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _greetingTimer?.Dispose();
        _settingsStore.SettingsChanged -= OnSettingsStoreChanged;
    }
}
