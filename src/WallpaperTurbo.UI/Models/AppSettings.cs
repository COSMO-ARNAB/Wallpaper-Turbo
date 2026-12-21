using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallpaperTurbo.Core.Hardware;

namespace WallpaperTurbo.UI.Models;

public class AppSettings
{
    private string? _lastActiveWallpaperId = null;
    private double _glassOpacity = 40.0;

    public string Theme { get; set; } = "Dark";
    public string Layout { get; set; } = "Minimal";
    public string Language { get; set; } = "English";
    public string PerformanceMode { get; set; } = "Balanced";
    public bool PauseOnMaximized { get; set; } = true;
    public bool UseRustEngine { get; set; }
    private int _wallpaperVolume = 100;
    private string _arrangement = "duplicate";
    public int WallpaperVolume
    {
        get => _wallpaperVolume;
        set => _wallpaperVolume = Math.Clamp(value, 0, 100);
    }
    public bool AutoMuteConcurrent { get; set; } = true;
    public string DisplayArrangement
    {
        get => _arrangement;
        set => _arrangement = value is "span" or "per-monitor" ? value : "duplicate";
    }

    public System.Collections.Generic.Dictionary<string, string> MonitorWallpapers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, JsonElement>? ExtraSettings { get; set; }
    public bool MuteAudio { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;

    public string LastRunVersion { get; set; } = string.Empty;

    public string? LastActiveWallpaperId
    {
        get => _lastActiveWallpaperId;
        set => _lastActiveWallpaperId = NormalizeWallpaperId(value);
    }

    public bool AutoStartWallpaperEngine { get; set; } = true;

    public bool RememberLastWallpaper { get; set; } = true;

    public const string DefaultGlassBackdrop = "None"; // Solid in the settings UI.
    public string GlassBackdrop { get; set; } = DefaultGlassBackdrop;
    [JsonIgnore]
    public double GlassOpacity
    {
        get => _glassOpacity;
        set => _glassOpacity = double.IsFinite(value) ? Math.Clamp(Math.Round(value), 0.0, 90.0) : 40.0;
    }

    // Persist fractions on disk so legacy files and a round-tripped 1% stay unambiguous.
    [JsonInclude, JsonPropertyName("GlassOpacity")]
    internal double SerializedGlassOpacity
    {
        get => GlassOpacity / 100.0;
        set => GlassOpacity = NormalizeGlassOpacity(value);
    }

    public bool UseHardwareAcceleration { get; set; } = true;
    public bool BatterySaverEnabled { get; set; } = false;
    public bool LowPowerStaticPreview { get; set; } = false;

    [JsonConverter(typeof(GpuPreferenceJsonConverter))]
    public GpuPreference GpuPreference { get; set; } = GpuPreference.Auto;

    public static string? NormalizeWallpaperId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }
        return id.Trim();
    }

    public static double NormalizeGlassOpacity(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return 40.0;
        }
        var scaled = (value > 0.0 && value <= 1.0) ? Math.Round(value * 100.0) : Math.Round(value);
        return Math.Clamp(scaled, 0.0, 90.0);
    }
}

/// <summary>
/// Custom JSON converter for GpuPreference to safely handle legacy/upgrade migrations (e.g. mapping "Default" to GpuPreference.Auto).
/// </summary>
public class GpuPreferenceJsonConverter : JsonConverter<GpuPreference>
{
    public override GpuPreference Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? value = reader.GetString();
            if (string.IsNullOrEmpty(value)) return GpuPreference.Auto;
            if (string.Equals(value, "Default", StringComparison.OrdinalIgnoreCase))
                return GpuPreference.Auto;
            if (string.Equals(value, "Auto", StringComparison.OrdinalIgnoreCase))
                return GpuPreference.Auto;
            if (Enum.TryParse<GpuPreference>(value, true, out var result))
                return result;
        }
        else if (reader.TokenType == JsonTokenType.Number)
        {
            int val = reader.GetInt32();
            if (Enum.IsDefined(typeof(GpuPreference), val))
                return (GpuPreference)val;
        }
        return GpuPreference.Auto;
    }

    public override void Write(Utf8JsonWriter writer, GpuPreference value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}
