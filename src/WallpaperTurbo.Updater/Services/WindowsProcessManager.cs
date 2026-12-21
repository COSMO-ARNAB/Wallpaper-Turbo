using System;
using System.Diagnostics;
using System.Threading.Tasks;
using WallpaperTurbo.Core.Updates.Interfaces;

namespace WallpaperTurbo.Updater.Services;

public sealed class WindowsProcessManager : IProcessManager
{
    private readonly Func<Task> _stopEngine;
    private readonly Action _closeWindow;

    public WindowsProcessManager(Func<Task> stopEngine, Action closeWindow)
    {
        _stopEngine = stopEngine;
        _closeWindow = closeWindow;
    }

    public async Task<bool> ShutdownOtherProcessesGracefullyAsync(int timeoutMilliseconds)
    {
        bool disarmed = await Task.Run(() => WallpaperTurbo.Core.Services.EngineLifetime.DisarmAndWait(timeoutMilliseconds));

        // The engine is headless. Use its existing --stop protocol first.
        try
        {
            await _stopEngine().WaitAsync(TimeSpan.FromMilliseconds(timeoutMilliseconds));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Engine stop failed: {ex.Message}");
        }

        return await Task.Run(() =>
        {
            using var current = Process.GetCurrentProcess();
            var success = true;
            foreach (var name in new[] { "turbo-supervisor", "WallpaperTurbo.AppRunner", "turbo-daemon" })
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.HasExited || process.SessionId != current.SessionId)
                            continue;

                        // Stop the owner first so a child termination cannot trigger rollback.
                        if (name == "turbo-supervisor" && !disarmed)
                            Debug.WriteLine("Graceful supervisor stop timed out.");
                        process.Kill();
                        process.WaitForExit(2000);
                        process.Refresh();
                        success &= process.HasExited;
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Engine shutdown failed: {ex.Message}");
                        success = false;
                    }
                }
            }
            return success && !WallpaperTurbo.Core.Services.EngineLifetime.Supervised;
        });
    }

    public void ShutdownCurrentProcessGracefully()
    {
        // MainWindow.OnClosing flushes library changes asynchronously. Bound a hung exit.
        _ = Task.Delay(8000).ContinueWith(_ => Environment.Exit(0), TaskScheduler.Default);
        _closeWindow();
    }

    public void Dispose() { }
}
