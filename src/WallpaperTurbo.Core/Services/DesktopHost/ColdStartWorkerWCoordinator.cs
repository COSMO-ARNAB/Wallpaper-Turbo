using System;
using System.Threading.Tasks;
using WallpaperTurbo.Core.Display;
using WallpaperTurbo.Core.Interop;
using WallpaperTurbo.Core.Rendering;

namespace WallpaperTurbo.Core.Services.DesktopHost;

public sealed class DesktopHostInfo
{
    public IntPtr ProgmanHwnd { get; init; } = IntPtr.Zero;
    public IntPtr WorkerWHwnd { get; init; } = IntPtr.Zero;
    public IntPtr ShellDefViewHwnd { get; init; } = IntPtr.Zero;
    public bool IsWin1124H2LayeredMode { get; init; }
}

/// <summary>
/// Coordinates desktop host discovery, WorkerW creation, and render window parenting.
/// Enforces cold-start safety against swapchain destruction, screen blink timing,
/// and Windows 11 24H2 layered mode occlusion.
/// </summary>
public static class ColdStartWorkerWCoordinator
{
    private const uint WM_SPAWN_WORKER = 0x052C;

    /// <summary>
    /// Discovers current desktop topology (Progman, WorkerW, SHELLDLL_DefView, and Win11 24H2 mode).
    /// </summary>
    public static DesktopHostInfo DiscoverDesktopHost(IntPtr progman = default)
    {
        if (progman == IntPtr.Zero)
        {
            progman = NativeMethods.FindWindowW("Progman", null);
        }

        if (progman == IntPtr.Zero)
        {
            return new DesktopHostInfo();
        }

        bool isWin1124H2LayeredMode = WindowUtil.HasExtendedStyle(
            progman,
            NativeMethods.WindowStyles.WS_EX_NOREDIRECTIONBITMAP);

        IntPtr shellDefView = IntPtr.Zero;
        IntPtr workerW = IntPtr.Zero;

        // 1. Locate SHELLDLL_DefView (desktop icons)
        shellDefView = NativeMethods.FindWindowEx(
            progman,
            IntPtr.Zero,
            "SHELLDLL_DefView",
            null);

        // 2. Locate WorkerW
        if (isWin1124H2LayeredMode)
        {
            // On Win11 24H2 raised desktop, WorkerW is a child of Progman alongside SHELLDLL_DefView
            workerW = NativeMethods.FindWindowEx(
                progman,
                IntPtr.Zero,
                "WorkerW",
                null);
        }

        // If icons or WorkerW were not found under Progman, enumerate top-level windows
        if (shellDefView == IntPtr.Zero || workerW == IntPtr.Zero)
        {
            IntPtr resolvedWorker = IntPtr.Zero;
            IntPtr resolvedShellView = shellDefView;

            NativeMethods.EnumWindows((hwnd, _) =>
            {
                IntPtr shell = NativeMethods.FindWindowEx(
                    hwnd,
                    IntPtr.Zero,
                    "SHELLDLL_DefView",
                    null);

                if (shell != IntPtr.Zero)
                {
                    resolvedShellView = shell;
                    resolvedWorker = NativeMethods.FindWindowEx(
                        IntPtr.Zero,
                        hwnd,
                        "WorkerW",
                        null);
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            if (shellDefView == IntPtr.Zero)
            {
                shellDefView = resolvedShellView;
            }

            if (workerW == IntPtr.Zero)
            {
                workerW = resolvedWorker;
            }
        }

        return new DesktopHostInfo
        {
            ProgmanHwnd = progman,
            WorkerWHwnd = workerW,
            ShellDefViewHwnd = shellDefView,
            IsWin1124H2LayeredMode = isWin1124H2LayeredMode
        };
    }

    /// <summary>
    /// Attaches the render window to the desktop host BEFORE any media playback or swapchain binding occurs.
    /// Safely handles cold boot (0x052C missing-only check + 150ms settle delay), DPI/coordinate
    /// mapping via MapWindowPoints, and Win11 24H2 Z-order layering.
    /// </summary>
    public static async Task<bool> AttachRenderWindowBeforePlaybackAsync(
        IntPtr renderHwnd,
        MonitorInfo monitor)
    {
        if (renderHwnd == IntPtr.Zero)
            return false;

        ArgumentNullException.ThrowIfNull(monitor);

        IntPtr progman = NativeMethods.FindWindowW("Progman", null);
        if (progman == IntPtr.Zero)
            return false;

        // Step 1: Discover desktop host first
        var hostInfo = DiscoverDesktopHost(progman);

        // Lock shellView handle for WndProc Z-order enforcement early
        if (hostInfo.ShellDefViewHwnd != IntPtr.Zero)
        {
            NativeRenderWindow.ShellViewHandle = hostInfo.ShellDefViewHwnd;
        }

        // Subtle Bug Fix 1: Only send 0x052C and wait 150ms if WorkerW is missing (true Cold Start).
        // Avoids re-poking Progman on subsequent wallpaper switches.
        if (hostInfo.WorkerWHwnd == IntPtr.Zero)
        {
            Console.WriteLine("[ColdStartCoordinator] WorkerW missing on cold start. Dispatching WM_SPAWN_WORKER (0x052C)...");
            NativeMethods.SendMessageTimeout(
                hostInfo.ProgmanHwnd,
                WM_SPAWN_WORKER,
                new UIntPtr(0x0D),
                new IntPtr(0x01),
                0,
                1000,
                out _);

            // Wait 150ms for Explorer.exe to finish splitting desktop hierarchy and settle the screen blink
            await Task.Delay(150).ConfigureAwait(false);

            // Rediscover topology with newly spawned WorkerW
            hostInfo = DiscoverDesktopHost(hostInfo.ProgmanHwnd);
            if (hostInfo.ShellDefViewHwnd != IntPtr.Zero)
            {
                NativeRenderWindow.ShellViewHandle = hostInfo.ShellDefViewHwnd;
            }
        }

        // Step 2: Sanitize window styles to borderless child BEFORE parenting.
        WindowUtil.BorderlessWinStyle(renderHwnd);

        // First absolute fullscreen positioning (before parenting) to ensure window geometry is full display size.
        NativeMethods.SetWindowPos(
            renderHwnd,
            IntPtr.Zero,
            monitor.X,
            monitor.Y,
            monitor.Width,
            monitor.Height,
            (uint)(NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                   NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW));

        IntPtr targetParent;

        if (hostInfo.IsWin1124H2LayeredMode)
        {
            targetParent = hostInfo.ProgmanHwnd;

            // Make child window and set WS_EX_LAYERED transparency to 255 BEFORE SetParent(renderHwnd, progman)
            // so Win11 24H2's WS_EX_NOREDIRECTIONBITMAP Progman composites the child D3D11 swapchain on 1st apply.
            WindowUtil.SetWindowStyle(renderHwnd, (long)NativeMethods.WindowStyles.WS_CHILD);
            WindowUtil.SetWindowExStyle(renderHwnd, (long)(NativeMethods.WindowStyles.WS_EX_NOACTIVATE | NativeMethods.WindowStyles.WS_EX_TRANSPARENT));
            WindowUtil.SetWindowTransparency(renderHwnd, 255);

            // Compute client coordinates relative to targetParent using MapWindowPoints
            NativeMethods.RECT prct = new NativeMethods.RECT
            {
                Left = monitor.X,
                Top = monitor.Y,
                Right = monitor.X + monitor.Width,
                Bottom = monitor.Y + monitor.Height
            };
            NativeMethods.MapWindowPoints(IntPtr.Zero, targetParent, ref prct, 2);

            if (!WindowUtil.TrySetParent(renderHwnd, targetParent))
            {
                return false;
            }

            // Insert renderHwnd behind SHELLDLL_DefView (desktop icons) and set relative bounds in one atomic call
            if (hostInfo.ShellDefViewHwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    renderHwnd,
                    hostInfo.ShellDefViewHwnd,
                    prct.Left,
                    prct.Top,
                    monitor.Width,
                    monitor.Height,
                    (uint)(NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                           NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW));
            }
            else
            {
                NativeMethods.SetWindowPos(
                    renderHwnd,
                    IntPtr.Zero,
                    prct.Left,
                    prct.Top,
                    monitor.Width,
                    monitor.Height,
                    (uint)(NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                           NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW |
                           NativeMethods.SetWindowPosFlags.SWP_NOZORDER));
            }

            // Subtle Bug Fix 2 (Z-Order): Explicitly push Explorer's static child WorkerW to HWND_BOTTOM
            // so it never covers the video render surface.
            if (hostInfo.WorkerWHwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    hostInfo.WorkerWHwnd,
                    NativeMethods.HWND_BOTTOM,
                    0,
                    0,
                    0,
                    0,
                    (uint)(NativeMethods.SetWindowPosFlags.SWP_NOMOVE |
                           NativeMethods.SetWindowPosFlags.SWP_NOSIZE |
                           NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                           NativeMethods.SetWindowPosFlags.SWP_NOOWNERZORDER |
                           NativeMethods.SetWindowPosFlags.SWP_NOSENDCHANGING));
            }
        }
        else
        {
            targetParent = hostInfo.WorkerWHwnd != IntPtr.Zero ? hostInfo.WorkerWHwnd : hostInfo.ProgmanHwnd;

            // Compute client coordinates relative to targetParent using MapWindowPoints
            NativeMethods.RECT prct = new NativeMethods.RECT
            {
                Left = monitor.X,
                Top = monitor.Y,
                Right = monitor.X + monitor.Width,
                Bottom = monitor.Y + monitor.Height
            };
            NativeMethods.MapWindowPoints(IntPtr.Zero, targetParent, ref prct, 2);

            if (!WindowUtil.TrySetParent(renderHwnd, targetParent))
            {
                return false;
            }

            NativeMethods.SetWindowPos(
                renderHwnd,
                IntPtr.Zero,
                prct.Left,
                prct.Top,
                monitor.Width,
                monitor.Height,
                (uint)(NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE |
                       NativeMethods.SetWindowPosFlags.SWP_SHOWWINDOW |
                       NativeMethods.SetWindowPosFlags.SWP_NOZORDER));
        }

        IntPtr actualParent = NativeMethods.GetParent(renderHwnd);
        Console.WriteLine($"[ColdStartCoordinator] Attached render HWND=0x{renderHwnd.ToInt64():X} to Parent=0x{actualParent.ToInt64():X} (Target=0x{targetParent.ToInt64():X}, Win11={hostInfo.IsWin1124H2LayeredMode})");

        return actualParent == targetParent;
    }
}
