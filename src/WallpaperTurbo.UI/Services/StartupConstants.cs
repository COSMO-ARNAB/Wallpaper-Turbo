using System;
using Microsoft.Win32;

namespace WallpaperTurbo.UI.Services;

public static class StartupConstants
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValueName = "WallpaperTurbo";
    public const string LegacyRunValueName = "Wallpaper Turbo";

    internal static void RemoveDuplicateRegistration()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(RunValueName) is string current && !string.IsNullOrWhiteSpace(current))
                key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            StartupDiagnostics.LogException("Checking for duplicate Windows startup entries", ex);
        }
    }
}
