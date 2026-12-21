using System;
using System.IO;
using System.Text.Json;
using WallpaperTurbo.UI.Models;

namespace WallpaperTurbo.UI.Services;

public class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly object _lock = new();
    private AppSettings? _cachedSettings;

    public event EventHandler<AppSettings>? SettingsChanged;

    public JsonSettingsStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WallpaperTurbo", "appsettings.json"))
    {
    }

    internal JsonSettingsStore(string filePath) => _filePath = filePath;

    public AppSettings Load()
    {
        lock (_lock)
        {
            if (_cachedSettings != null)
            {
                return Clone(_cachedSettings);
            }

            try
            {
                if (File.Exists(_filePath))
                {
                    string json = File.ReadAllText(_filePath);
                    var settings = JsonSerializer.Deserialize<AppSettings>(json);
                    if (settings != null)
                    {
                        if (settings.Layout != "Minimal")
                        {
                            settings.Layout = "Minimal";
                            try
                            {
                                var backup = _filePath + ".pre-minimal.bak";
                                if (!File.Exists(backup)) File.Copy(_filePath, backup);
                                // Change just the layout key on the first read.
                                var document = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
                                document["Layout"] = "Minimal";
                                WriteAtomic(document.ToJsonString(SerializerOptions));
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                System.Diagnostics.Debug.WriteLine($"Layout migration deferred: {ex.Message}");
                            }
                        }
                        _cachedSettings = settings;
                        return Clone(settings);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to load settings: {ex.Message}");
            }

            var defaultSettings = new AppSettings();
            _cachedSettings = defaultSettings;
            return Clone(defaultSettings);
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        bool saved = false;
        lock (_lock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(Clone(settings), SerializerOptions);
                WriteAtomic(json);
                _cachedSettings = Clone(settings);
                saved = true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save settings: {ex.Message}");
            }
        }

        // Fire event outside lock to avoid deadlocks
        if (saved)
        {
            SettingsChanged?.Invoke(this, Clone(settings));
        }
    }

    private void WriteAtomic(string json)
    {
        var temp = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(json));
                stream.Flush(true);
            }
            File.Move(temp, _filePath, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static AppSettings Clone(AppSettings source)
    {
        return new AppSettings
        {
            Theme = source.Theme,
            Layout = "Minimal",
            ExtraSettings = source.ExtraSettings == null ? null : new(source.ExtraSettings),
            WallpaperVolume = source.WallpaperVolume,
            DisplayArrangement = source.DisplayArrangement,
            MonitorWallpapers = new(source.MonitorWallpapers ?? new(), StringComparer.OrdinalIgnoreCase),
            AutoMuteConcurrent = source.AutoMuteConcurrent,
            Language = source.Language,
            PerformanceMode = source.PerformanceMode,
            PauseOnMaximized = source.PauseOnMaximized,
            UseRustEngine = source.UseRustEngine,
            MuteAudio = source.MuteAudio,
            StartWithWindows = source.StartWithWindows,
            LastRunVersion = source.LastRunVersion,
            LastActiveWallpaperId = source.LastActiveWallpaperId,
            AutoStartWallpaperEngine = source.AutoStartWallpaperEngine,
            RememberLastWallpaper = source.RememberLastWallpaper,
            GpuPreference = source.GpuPreference,
            GlassBackdrop = source.GlassBackdrop,
            GlassOpacity = source.GlassOpacity,
            UseHardwareAcceleration = source.UseHardwareAcceleration,
            BatterySaverEnabled = source.BatterySaverEnabled,
            LowPowerStaticPreview = source.LowPowerStaticPreview
        };
    }
}
