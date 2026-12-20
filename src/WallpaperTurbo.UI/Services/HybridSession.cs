using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace WallpaperTurbo.UI.Services;

internal static class HybridSession
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    internal static HashSet<int> EnginePids()
    {
        using var current = Process.GetCurrentProcess();
        var result = new HashSet<int>();
        foreach (var name in new[] { "WallpaperTurbo.AppRunner", "turbo-daemon" })
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try { if (process.SessionId == current.SessionId) result.Add(process.Id); }
                catch (InvalidOperationException) { }
            }
        }
        return result;
    }

    internal static bool Matches(JsonElement state, int pid, string pipe, int index) =>
        state.GetProperty("ProcessId").GetInt32() == pid &&
        state.GetProperty("IpcPipeName").GetString() == pipe &&
        state.GetProperty("ActiveWallpaperIndex").GetInt32() == index && index > 0 &&
        state.GetProperty("IsReady").GetBoolean();

    internal static bool Validate(SafePipeHandle handle, string pipe, string path, string directory, int? requested)
    {
        if (!GetNamedPipeServerProcessId(handle, out var pid)) return false;
        using var stateFile = JsonDocument.Parse(File.ReadAllText(path));
        var state = stateFile.RootElement;
        if (!Matches(state, checked((int)pid), pipe, requested ?? state.GetProperty("ActiveWallpaperIndex").GetInt32()))
            return false;
        using var statusFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, "bridge-status.json")));
        var status = statusFile.RootElement;
        var engine = status.GetProperty("engine").GetString();
        if (engine is not ("turbo-daemon.exe" or "WallpaperTurbo.AppRunner.exe") ||
            status.GetProperty("pid").GetUInt32() != pid || status.GetProperty("pipe").GetString() != pipe)
            return false;
        using var owner = Process.GetProcessById(status.GetProperty("supervisor").GetInt32());
        using var server = Process.GetProcessById((int)pid);
        using var current = Process.GetCurrentProcess();
        return owner.SessionId == current.SessionId && server.SessionId == current.SessionId &&
            string.Equals(owner.MainModule?.FileName, Path.Combine(directory, "turbo-supervisor.exe"), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(server.MainModule?.FileName, Path.Combine(directory, engine), StringComparison.OrdinalIgnoreCase);
    }
}
