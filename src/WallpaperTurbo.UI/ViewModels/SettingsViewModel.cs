using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WallpaperTurbo.Core.Hardware;
using WallpaperTurbo.Core.Hardware.Models;
using WallpaperTurbo.Core.Updates.Models;
using WallpaperTurbo.UI.Models;
using WallpaperTurbo.UI.Services;

namespace WallpaperTurbo.UI.ViewModels;

public partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly WallpaperService _wallpaperService;
    private readonly UpdaterViewModel _updaterViewModel;
    private readonly IHardwareDetector _hardwareDetector;
    private CancellationTokenSource? _gpuSwitchCts;
    private readonly LayoutHostViewModel _layoutHostViewModel;
    private readonly ISettingsStore _settingsStore;
    private bool _suppressChannelUpdate;
    private bool _isSyncing = false;
    private int _gpuSwitchPendingCount = 0;
    private bool _disposed;

    [ObservableProperty] private bool _useRustEngine;
    [ObservableProperty] private int _wallpaperVolume = 100;
    [ObservableProperty] private bool _autoMuteConcurrent = true;
    [ObservableProperty] private string _displayArrangement = "duplicate";
    [ObservableProperty] private bool _useHardwareAcceleration = true;
    [ObservableProperty] private string _activePauseProfile = "Maximized";
    [ObservableProperty] private string _selectedLanguage = "English";
    [ObservableProperty] private string _activeAppVersion = "v1.0.0";
    [ObservableProperty] private string _engineLogsText = "No logs yet. AppRunner idle.";

    [ObservableProperty] private bool _autoUpdateEnabled = true;
    [ObservableProperty] private bool _checkOnStartup = true;
    [ObservableProperty] private string _selectedReleaseChannel = "Stable";

    [ObservableProperty] private string _selectedTheme = "System";
    [ObservableProperty] private string _selectedLayout = "Minimal";
    [ObservableProperty] private string _selectedGlassBackdrop = AppSettings.DefaultGlassBackdrop;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewTintOpacity))]
    private int _selectedGlassOpacityPercent = 40;
    public double PreviewTintOpacity => SelectedGlassOpacityPercent / 100.0;
    [ObservableProperty] private GpuPreference _selectedGpuPreference = GpuPreference.Auto;
    [ObservableProperty] private bool _isGpuSwitching = false;
    [ObservableProperty] private bool _pauseOnFullscreen = true;
    [ObservableProperty] private bool _muteWallpaperAudio = true;
    [ObservableProperty] private bool _autoStartWallpaperEngine = true;
    [ObservableProperty] private bool _rememberLastWallpaper = true;
    [ObservableProperty] private string _performanceMode = "Balanced";
    [ObservableProperty] private bool _batterySaverEnabled = false;
    [ObservableProperty] private bool _lowPowerStaticPreview = false;

    // ── Auto GPU & Driver Detection ─────────────────────────────────────────
    [ObservableProperty] private ObservableCollection<GpuInfo> _detectedGpus = new();
    [ObservableProperty] private string _gpuDetectionSummary = "Detecting GPUs...";
    [ObservableProperty] private bool _hasDetectedGpus = false;
    [ObservableProperty] private bool _isDualGpuSystem = false;
    [ObservableProperty] private string _dualGpuRecommendation = string.Empty;
    [ObservableProperty] private bool _isDetectingGpus = false;

    public UpdaterViewModel Updater => _updaterViewModel;
    public LayoutHostViewModel LayoutHost => _layoutHostViewModel;

    public SettingsViewModel(
        WallpaperService wallpaperService, 
        UpdaterViewModel updaterViewModel, 
        LayoutHostViewModel layoutHostViewModel,
        ISettingsStore settingsStore,
        IHardwareDetector? hardwareDetector = null)
    {
        _wallpaperService = wallpaperService;
        _updaterViewModel = updaterViewModel;
        _layoutHostViewModel = layoutHostViewModel;
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _hardwareDetector = hardwareDetector ?? new WindowsHardwareDetector();

        // Hydrate from settings store
        var settings = _settingsStore.Load();
        _isSyncing = true;
        try
        {
            _selectedTheme = settings.Theme;
            _selectedLayout = "Minimal";
            _selectedLanguage = string.IsNullOrWhiteSpace(settings.Language) ? "English" : settings.Language;
            _performanceMode = string.IsNullOrWhiteSpace(settings.PerformanceMode) ? "Balanced" : settings.PerformanceMode;
            _selectedGlassBackdrop = NormalizeGlassBackdrop(settings.GlassBackdrop);
            _selectedGlassOpacityPercent = (int)settings.GlassOpacity;
            _useHardwareAcceleration = settings.UseHardwareAcceleration;
            _wallpaperService.UseSoftwareDecoding = !settings.UseHardwareAcceleration;
            _pauseOnFullscreen = settings.PauseOnMaximized;
            _useRustEngine = settings.UseRustEngine;
            _wallpaperVolume = settings.WallpaperVolume;
            _autoMuteConcurrent = settings.AutoMuteConcurrent;
            _displayArrangement = settings.DisplayArrangement;
            _muteWallpaperAudio = settings.MuteAudio;
            _selectedGpuPreference = settings.GpuPreference;
            _autoStartWallpaperEngine = settings.AutoStartWallpaperEngine;
            _rememberLastWallpaper = settings.RememberLastWallpaper;
            _batterySaverEnabled = settings.BatterySaverEnabled;
            _lowPowerStaticPreview = settings.LowPowerStaticPreview;
        }
        finally
        {
            _isSyncing = false;
        }

        _activePauseProfile = _pauseOnFullscreen ? "Maximized" : "Disabled";

        // Hydrate updater-related fields from the persisted settings via the ViewModel
        var snapshot = _updaterViewModel.GetSettingsSnapshot();
        _autoUpdateEnabled = snapshot.AutoUpdateEnabled;
        _checkOnStartup = snapshot.CheckOnStartup;
        _selectedReleaseChannel = ChannelToDisplay(snapshot.ReleaseChannel);
        _activeAppVersion = "v" + _updaterViewModel.CurrentVersion;

        // Sync with settings store events
        _settingsStore.SettingsChanged += OnSettingsStoreChanged;

        _ = LoadLogsAsync();
        _ = DetectGpusAsync();
    }

    private void OnSettingsStoreChanged(object? sender, AppSettings newSettings)
    {
        if (_disposed) return;

        void Apply()
        {
            if (_disposed) return;

            _isSyncing = true;
            try
            {
                UseRustEngine = newSettings.UseRustEngine;
                WallpaperVolume = newSettings.WallpaperVolume;
                AutoMuteConcurrent = newSettings.AutoMuteConcurrent;
                DisplayArrangement = newSettings.DisplayArrangement;
                if (SelectedTheme != newSettings.Theme) SelectedTheme = newSettings.Theme;
                var normalizedLanguage = string.IsNullOrWhiteSpace(newSettings.Language) ? "English" : newSettings.Language;
                if (SelectedLanguage != normalizedLanguage) SelectedLanguage = normalizedLanguage;
                var normalizedPerformance = string.IsNullOrWhiteSpace(newSettings.PerformanceMode) ? "Balanced" : newSettings.PerformanceMode;
                if (PerformanceMode != normalizedPerformance) PerformanceMode = normalizedPerformance;
                var normalizedBackdrop = NormalizeGlassBackdrop(newSettings.GlassBackdrop);
                if (SelectedGlassBackdrop != normalizedBackdrop) SelectedGlassBackdrop = normalizedBackdrop;
                int newPercent = (int)newSettings.GlassOpacity;
                if (SelectedGlassOpacityPercent != newPercent) SelectedGlassOpacityPercent = newPercent;
                if (UseHardwareAcceleration != newSettings.UseHardwareAcceleration) UseHardwareAcceleration = newSettings.UseHardwareAcceleration;
                _wallpaperService.UseSoftwareDecoding = !newSettings.UseHardwareAcceleration;
                var expectedPauseProfile = newSettings.PauseOnMaximized ? "Maximized" : "Disabled";
                if (PauseOnFullscreen != newSettings.PauseOnMaximized) PauseOnFullscreen = newSettings.PauseOnMaximized;
                if (ActivePauseProfile != expectedPauseProfile) ActivePauseProfile = expectedPauseProfile;
                if (MuteWallpaperAudio != newSettings.MuteAudio) MuteWallpaperAudio = newSettings.MuteAudio;
                if (SelectedGpuPreference != newSettings.GpuPreference) SelectedGpuPreference = newSettings.GpuPreference;
                if (AutoStartWallpaperEngine != newSettings.AutoStartWallpaperEngine) AutoStartWallpaperEngine = newSettings.AutoStartWallpaperEngine;
                if (RememberLastWallpaper != newSettings.RememberLastWallpaper) RememberLastWallpaper = newSettings.RememberLastWallpaper;
                if (BatterySaverEnabled != newSettings.BatterySaverEnabled) BatterySaverEnabled = newSettings.BatterySaverEnabled;
                if (LowPowerStaticPreview != newSettings.LowPowerStaticPreview) LowPowerStaticPreview = newSettings.LowPowerStaticPreview;
            }
            finally
            {
                _isSyncing = false;
            }
        }

        var dispatcher = App.Current?.Dispatcher;
        if (dispatcher != null)
        {
            dispatcher.BeginInvoke(new Action(Apply));
        }
        else
        {
            Apply();
        }
    }

    private static string NormalizeGlassBackdrop(string? backdrop)
    {
        if (string.IsNullOrWhiteSpace(backdrop)) return AppSettings.DefaultGlassBackdrop;
        if (string.Equals(backdrop, "Glass", StringComparison.OrdinalIgnoreCase)) return "Acrylic";
        return string.Equals(backdrop, "HyperGlass", StringComparison.OrdinalIgnoreCase)
            ? "Glass"
            : backdrop;
    }

    partial void OnUseRustEngineChanged(bool value) => SavePlaybackOptions();
    partial void OnWallpaperVolumeChanged(int value) => SavePlaybackOptions(nameof(AppSettings.WallpaperVolume));
    partial void OnAutoMuteConcurrentChanged(bool value) => SavePlaybackOptions(nameof(AppSettings.AutoMuteConcurrent));
    partial void OnDisplayArrangementChanged(string value)
    {
        if (!string.IsNullOrEmpty(value)) SavePlaybackOptions(nameof(AppSettings.DisplayArrangement));
    }

    public sealed record WallpaperChoice(string Id, string Title);

    public sealed class MonitorRow : ObservableObject
    {
        public string Label { get; }
        public WallpaperChoice[] Choices { get; }
        private readonly Action<string> _save;
        private string _selected;

        public MonitorRow(string label, WallpaperChoice[] choices, string selected, Action<string> save)
        {
            Label = label;
            Choices = choices;
            _selected = selected;
            _save = save;
        }

        public string Selected
        {
            get => _selected;
            set
            {
                if (value != null && SetProperty(ref _selected, value)) _save(value);
            }
        }
    }

    public ObservableCollection<MonitorRow> MonitorRows { get; } = new();
    private int _monitorGeneration;

    internal async Task LoadMonitorRowsAsync()
    {
        int generation = ++_monitorGeneration;
        if (_disposed || DisplayArrangement != "per-monitor") return;
        var entries = await _wallpaperService.GetWallpapersAsync();
        if (_disposed || generation != _monitorGeneration || DisplayArrangement != "per-monitor") return;
        var choices = entries.Where(w => !string.IsNullOrWhiteSpace(w.Id))
            .Select(w => new WallpaperChoice(w.Id, w.Title))
            .Prepend(new WallpaperChoice("", "Follow main wallpaper")).ToArray();
        var saved = _settingsStore.Load().MonitorWallpapers;
        MonitorRows.Clear();
        foreach (var monitor in WallpaperTurbo.Core.Display.MonitorManager.GetMonitors())
        {
            string device = monitor.DeviceName;
            string label = $"{device.Split('\\').Last()} · {monitor.Width} × {monitor.Height}";
            string id = saved != null && saved.TryGetValue(device, out var pin) ? pin : "";
            var current = choices.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
            MonitorRows.Add(new MonitorRow(label, choices, current.Id, value =>
            {
                if (_disposed || _isSyncing || generation != _monitorGeneration) return;
                var settings = _settingsStore.Load();
                settings.MonitorWallpapers ??= new(StringComparer.OrdinalIgnoreCase);
                if (value.Length == 0) settings.MonitorWallpapers.Remove(device);
                else settings.MonitorWallpapers[device] = value;
                _settingsStore.Save(settings);
                if (UseRustEngine) _ = _wallpaperService.SyncBridgeOptionsAsync(settings, nameof(AppSettings.DisplayArrangement));
            }));
        }
    }

    private void SavePlaybackOptions(string? changed = null)
    {
        if (_isSyncing || _disposed) return;
        var settings = _settingsStore.Load();
        settings.UseRustEngine = UseRustEngine;
        settings.WallpaperVolume = WallpaperVolume;
        settings.AutoMuteConcurrent = AutoMuteConcurrent;
        settings.DisplayArrangement = DisplayArrangement;
        _settingsStore.Save(settings);
        if (UseRustEngine) _ = _wallpaperService.SyncBridgeOptionsAsync(settings, changed);
    }

    partial void OnBatterySaverEnabledChanged(bool value)
    {
        if (_isSyncing) return;

        var settings = _settingsStore.Load();
        settings.BatterySaverEnabled = value;
        _settingsStore.Save(settings);
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        if (_isSyncing || string.IsNullOrWhiteSpace(value)) return;

        var settings = _settingsStore.Load();
        settings.Language = value;
        _settingsStore.Save(settings);
    }

    partial void OnPerformanceModeChanged(string value)
    {
        if (_isSyncing || string.IsNullOrWhiteSpace(value)) return;

        var settings = _settingsStore.Load();
        settings.PerformanceMode = value;

        _isSyncing = true;
        try
        {
            if (string.Equals(value, "Power Saver", StringComparison.OrdinalIgnoreCase))
            {
                BatterySaverEnabled = true;
                LowPowerStaticPreview = true;
                settings.BatterySaverEnabled = true;
                settings.LowPowerStaticPreview = true;
            }
            else if (string.Equals(value, "High Performance", StringComparison.OrdinalIgnoreCase))
            {
                BatterySaverEnabled = false;
                LowPowerStaticPreview = false;
                UseHardwareAcceleration = true;
                _wallpaperService.UseSoftwareDecoding = false;
                settings.BatterySaverEnabled = false;
                settings.LowPowerStaticPreview = false;
                settings.UseHardwareAcceleration = true;
            }
            else if (string.Equals(value, "Balanced", StringComparison.OrdinalIgnoreCase))
            {
                BatterySaverEnabled = false;
                LowPowerStaticPreview = false;
                settings.BatterySaverEnabled = false;
                settings.LowPowerStaticPreview = false;
            }
        }
        finally
        {
            _isSyncing = false;
        }

        _settingsStore.Save(settings);
    }

    partial void OnLowPowerStaticPreviewChanged(bool value)
    {
        if (_isSyncing) return;

        var settings = _settingsStore.Load();
        settings.LowPowerStaticPreview = value;
        _settingsStore.Save(settings);
    }

    partial void OnUseHardwareAccelerationChanged(bool value)
    {
        if (_isSyncing) return;

        _wallpaperService.UseSoftwareDecoding = !value;

        var settings = _settingsStore.Load();
        settings.UseHardwareAcceleration = value;
        _settingsStore.Save(settings);
    }

    partial void OnActivePauseProfileChanged(string value)
    {
        if (_isSyncing || value == null) return;

        bool isEnabled = value != "Disabled" && value != "None";
        _isSyncing = true;
        try
        {
            PauseOnFullscreen = isEnabled;
        }
        finally
        {
            _isSyncing = false;
        }

        _wallpaperService.ActivePauseProfile = value;

        var settings = _settingsStore.Load();
        settings.PauseOnMaximized = isEnabled;
        _settingsStore.Save(settings);
    }

    partial void OnPauseOnFullscreenChanged(bool value)
    {
        if (_isSyncing) return;

        string profile = value ? "Maximized" : "Disabled";
        _isSyncing = true;
        try
        {
            ActivePauseProfile = profile;
        }
        finally
        {
            _isSyncing = false;
        }

        _wallpaperService.ActivePauseProfile = profile;
        _ = _wallpaperService.UpdatePauseProfileAsync(profile);

        var settings = _settingsStore.Load();
        settings.PauseOnMaximized = value;
        _settingsStore.Save(settings);
    }

    partial void OnMuteWallpaperAudioChanged(bool value)
    {
        if (_isSyncing) return;

        _ = _wallpaperService.SetMuteAsync(value);

        var settings = _settingsStore.Load();
        settings.MuteAudio = value;
        _settingsStore.Save(settings);
    }

    partial void OnAutoStartWallpaperEngineChanged(bool value)
    {
        if (_isSyncing) return;

        var settings = _settingsStore.Load();
        settings.AutoStartWallpaperEngine = value;
        _settingsStore.Save(settings);
    }

    partial void OnRememberLastWallpaperChanged(bool value)
    {
        if (_isSyncing) return;

        var settings = _settingsStore.Load();
        settings.RememberLastWallpaper = value;
        // If the user turns off "remember last wallpaper", drop the persisted
        // restore target so the next launch doesn't resurrect it.
        if (!value)
        {
            settings.LastActiveWallpaperId = null;
        }
        _settingsStore.Save(settings);
    }

    partial void OnSelectedThemeChanged(string value)
    {
        if (_isSyncing) return;

        if (string.Equals(value, "Light", StringComparison.OrdinalIgnoreCase))
        {
            Wpf.Ui.Appearance.ApplicationThemeManager.Apply(Wpf.Ui.Appearance.ApplicationTheme.Light);
        }
        else if (string.Equals(value, "Dark", StringComparison.OrdinalIgnoreCase))
        {
            Wpf.Ui.Appearance.ApplicationThemeManager.Apply(Wpf.Ui.Appearance.ApplicationTheme.Dark);
        }
        else
        {
            Wpf.Ui.Appearance.ApplicationThemeManager.ApplySystemTheme();
        }

        var settings = _settingsStore.Load();
        settings.Theme = value;
        _settingsStore.Save(settings);
    }

    partial void OnSelectedGlassBackdropChanged(string value)
    {
        if (_isSyncing) return;

        var settings = _settingsStore.Load();
        settings.GlassBackdrop = value == "Glass" ? "HyperGlass" : value;
        _settingsStore.Save(settings);
    }

    public double GlassOpacity
    {
        get => _settingsStore.Load().GlassOpacity;
        set
        {
            SelectedGlassOpacityPercent = (int)Math.Clamp(double.IsFinite(value) ? Math.Round(value) : 40.0, 0.0, 90.0);
        }
    }

    partial void OnSelectedGlassOpacityPercentChanged(int value)
    {
        if (_isSyncing) return;

        var settings = _settingsStore.Load();
        settings.GlassOpacity = value;
        _settingsStore.Save(settings);
    }

    partial void OnSelectedGpuPreferenceChanged(GpuPreference value)
    {
        if (_isSyncing) return;

        // Persist setting to store
        var settings = _settingsStore.Load();
        settings.GpuPreference = value;
        _settingsStore.Save(settings);

        // Cancel any in-flight switch and kick a new debounced one
        _gpuSwitchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _gpuSwitchCts = cts;
        _ = ApplyGpuPreferenceSwitchAsync(value, cts);
    }

    private async Task ApplyGpuPreferenceSwitchAsync(GpuPreference value, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        System.Threading.Interlocked.Increment(ref _gpuSwitchPendingCount);
        IsGpuSwitching = true;
        try
        {
            // Debounce: wait 600 ms so rapid clicks only trigger one restart
            await Task.Delay(600, ct);

            // Guard: if a newer selection arrived right after the debounce delay
            // completed, bail out — the new CTS will handle the apply.
            ct.ThrowIfCancellationRequested();

            // Let the WallpaperService handle registry updates and engine restart (no double saving)
            await _wallpaperService.ApplyGpuPreferenceAsync(value);
        }
        catch (OperationCanceledException)
        {
            // A newer selection arrived before the debounce fired — let the new CTS handle it
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[GpuSwitch] Failed: {ex.Message}");
        }
        finally
        {
            if (System.Threading.Interlocked.Decrement(ref _gpuSwitchPendingCount) <= 0)
            {
                IsGpuSwitching = false;
            }

            if (_gpuSwitchCts == cts)
            {
                _gpuSwitchCts = null;
            }
            cts.Dispose();
        }
    }

    partial void OnAutoUpdateEnabledChanged(bool value)
    {
        _updaterViewModel.AutoUpdateEnabled = value;
    }

    partial void OnCheckOnStartupChanged(bool value)
    {
        _updaterViewModel.CheckOnStartup = value;
    }

    partial void OnSelectedReleaseChannelChanged(string value)
    {
        if (_suppressChannelUpdate) return;
        var channel = DisplayToChannel(value);
        _updaterViewModel.ReleaseChannel = channel;
    }

    public async Task LoadLogsAsync()
    {
        var engineLogsText = await Task.Run(() => ReadEngineLogsText());
        EngineLogsText = engineLogsText;
    }

    internal static string ReadEngineLogsText(string? overrideLogDir = null)
    {
        try
        {
            string logDir = overrideLogDir ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WallpaperTurbo", "Logs");
            var root = Directory.GetParent(Path.TrimEndingDirectorySeparator(logDir))?.FullName ?? logDir;
            var sections = new System.Collections.Generic.List<string>();
            foreach (var path in new[] {
                Path.Combine(logDir, "wallpaper.log"),
                Path.Combine(root, "daemon-error.log"),
                Path.Combine(root, "bridge-fault.json")
            })
            {
                if (!File.Exists(path)) continue;
                var name = Path.GetFileName(path);
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    var tail = new System.Collections.Generic.Queue<string>(15);
                    while (reader.ReadLine() is { } line)
                    {
                        if (tail.Count == 15) tail.Dequeue();
                        tail.Enqueue(line);
                    }
                    var text = string.Join(Environment.NewLine, tail);
                    sections.Add(name == "wallpaper.log" ? text : $"[{name}]{Environment.NewLine}{text}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    sections.Add($"Error reading log file [{name}]: {ex.Message}");
                }
            }

            return sections.Count > 0
                ? string.Join(Environment.NewLine, sections)
                : "AppRunner engine log file (wallpaper.log) not generated yet. Start wallpaper to dump logs.";
        }
        catch (Exception ex)
        {
            return $"Error reading log file: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RefreshLogsAsync()
    {
        await LoadLogsAsync();
    }

    [RelayCommand]
    private async Task ResetAllSettingsAsync()
    {
        // Reset via settings store
        var defaultSettings = new AppSettings();

        _isSyncing = true;
        try
        {
            UseHardwareAcceleration = defaultSettings.UseHardwareAcceleration;
            ActivePauseProfile = defaultSettings.PauseOnMaximized ? "Maximized" : "Disabled";
            PauseOnFullscreen = defaultSettings.PauseOnMaximized;
            SelectedTheme = defaultSettings.Theme;
            SelectedLayout = defaultSettings.Layout;
            SelectedLanguage = defaultSettings.Language;
            SelectedGlassBackdrop = NormalizeGlassBackdrop(defaultSettings.GlassBackdrop);
            SelectedGlassOpacityPercent = (int)defaultSettings.GlassOpacity;
            UseRustEngine = defaultSettings.UseRustEngine;
            WallpaperVolume = defaultSettings.WallpaperVolume;
            AutoMuteConcurrent = defaultSettings.AutoMuteConcurrent;
            DisplayArrangement = defaultSettings.DisplayArrangement;
            MuteWallpaperAudio = defaultSettings.MuteAudio;
            SelectedGpuPreference = defaultSettings.GpuPreference;
            AutoStartWallpaperEngine = defaultSettings.AutoStartWallpaperEngine;
            RememberLastWallpaper = defaultSettings.RememberLastWallpaper;
            PerformanceMode = defaultSettings.PerformanceMode;
            BatterySaverEnabled = defaultSettings.BatterySaverEnabled;
            LowPowerStaticPreview = defaultSettings.LowPowerStaticPreview;
        }
        finally
        {
            _isSyncing = false;
        }

        _settingsStore.Save(defaultSettings);

        _wallpaperService.UseSoftwareDecoding = !defaultSettings.UseHardwareAcceleration;
        _wallpaperService.ActivePauseProfile = defaultSettings.PauseOnMaximized ? "Maximized" : "Disabled";
        _ = _wallpaperService.SetMuteAsync(defaultSettings.MuteAudio);
        if (Enum.TryParse<LayoutMode>(defaultSettings.Layout, out var defaultLayout))
        {
            _layoutHostViewModel.SwitchLayout(defaultLayout);
        }
        Wpf.Ui.Appearance.ApplicationThemeManager.Apply(Wpf.Ui.Appearance.ApplicationTheme.Dark);

        _gpuSwitchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _gpuSwitchCts = cts;
        _ = ApplyGpuPreferenceSwitchAsync(GpuPreference.Auto, cts);

        _suppressChannelUpdate = true;
        try
        {
            AutoUpdateEnabled = true;
            CheckOnStartup = true;
            SelectedReleaseChannel = "Stable";
        }
        finally
        {
            _suppressChannelUpdate = false;
        }
        _updaterViewModel.ApplySettings(new UpdaterSettings
        {
            AutoUpdateEnabled = true,
            CheckOnStartup = true,
            ReleaseChannel = ReleaseChannel.Stable
        });

        await Task.CompletedTask;
    }

    private static string ChannelToDisplay(ReleaseChannel channel) => channel switch
    {
        ReleaseChannel.Stable => "Stable",
        ReleaseChannel.Preview => "Beta",
        ReleaseChannel.Nightly => "Dev",
        _ => "Stable"
    };

    private static ReleaseChannel DisplayToChannel(string display) => display switch
    {
        "Beta" => ReleaseChannel.Preview,
        "Dev" => ReleaseChannel.Nightly,
        _ => ReleaseChannel.Stable
    };

    [RelayCommand]
    private void OpenUrl(string url)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to open URL: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task DetectGpusAsync()
    {
        if (IsDetectingGpus) return;
        IsDetectingGpus = true;

        try
        {
            var gpus = (await _hardwareDetector.GetGpusAsync()).ToList();

            var dispatcher = App.Current?.Dispatcher;
            Action updateAction = () =>
            {
                DetectedGpus.Clear();
                foreach (var gpu in gpus)
                {
                    DetectedGpus.Add(gpu);
                }

                HasDetectedGpus = DetectedGpus.Count > 0;
                bool hasDedicated = DetectedGpus.Any(g => g.IsDedicated);
                bool hasIntegrated = DetectedGpus.Any(g => !g.IsDedicated && g.Vendor != GpuVendor.Unknown);
                IsDualGpuSystem = hasDedicated && hasIntegrated;

                if (IsDualGpuSystem)
                {
                    DualGpuRecommendation = "Hybrid GPU system detected: Integrated GPU mode is recommended for battery savings and lower power draw.";
                }
                else if (hasDedicated)
                {
                    DualGpuRecommendation = "Dedicated GPU active with Direct3D 11 hardware decoding.";
                }
                else
                {
                    DualGpuRecommendation = "Integrated GPU active with hardware video acceleration.";
                }

                GpuDetectionSummary = DetectedGpus.Count > 0
                    ? string.Join(" • ", DetectedGpus.Select(g => g.Name))
                    : "Standard Display Adapter";
            };

            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                await dispatcher.InvokeAsync(updateAction);
            }
            else
            {
                updateAction();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] GPU Detection failed: {ex.Message}");
            GpuDetectionSummary = "Graphics hardware detection unavailable.";
        }
        finally
        {
            IsDetectingGpus = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _settingsStore.SettingsChanged -= OnSettingsStoreChanged;
        _gpuSwitchCts?.Cancel();
        _gpuSwitchCts?.Dispose();
        _gpuSwitchCts = null;
    }
}
