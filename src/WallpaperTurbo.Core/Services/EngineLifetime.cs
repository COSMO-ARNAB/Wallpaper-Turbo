using System.Diagnostics;
using System.Threading;

namespace WallpaperTurbo.Core.Services;

public static class EngineLifetime
{
    private const string Owner = "WallpaperTurbo_Supervisor_Mutex";

    private static bool Exists(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var handle)) return false;
        handle.Dispose();
        return true;
    }

    public static bool Supervised => Exists(Owner);

    public static bool DisarmAndWait(int timeoutMilliseconds)
    {
        if (!Mutex.TryOpenExisting(Owner, out var owner)) return true;
        using (owner)
        {
            if (!EventWaitHandle.TryOpenExisting("WallpaperTurbo_Supervisor_Stop", out var stop)) return false;
            using (stop) if (!stop.Set()) return false;
            try
            {
                if (!owner.WaitOne(timeoutMilliseconds)) return false;
            }
            catch (AbandonedMutexException) { /* The supervisor exited while owning the mutex. */ }
            owner.ReleaseMutex();
            return !Exists("WallpaperTurbo_AppRunner_Mutex");
        }
    }
}
