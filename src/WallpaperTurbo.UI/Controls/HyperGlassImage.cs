using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WallpaperTurbo.UI.Controls;

public sealed class HyperGlassImage : Image
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private readonly Draw _draw;
    private Window? _window;
    private IntPtr _handle;
    private long _started;

    public HyperGlassImage()
    {
        _draw = DrawFrame;
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += Poll;
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            if (_window != null) _window.StateChanged -= UpdateCapture;
            _window = null;
            Stop();
        };
        IsVisibleChanged += (_, _) => UpdateCapture(this, EventArgs.Empty);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _window = Window.GetWindow(this);
        if (_window != null) _window.StateChanged += UpdateCapture;
        UpdateCapture(this, EventArgs.Empty);
    }

    private void UpdateCapture(object? sender, EventArgs e)
    {
        if (_window == null || !IsVisible || _window.WindowState == WindowState.Minimized)
        {
            Stop();
            return;
        }
        if (_handle != IntPtr.Zero) return;
        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int started = start_glass(hwnd);
            _handle = hwnd;
            if (started == 0) { Stop(); return; }
            _started = Environment.TickCount64;
            _timer.Start();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            Trace.TraceWarning($"Glass unavailable: {ex.Message}");
        }
    }

    private void Poll(object? sender, EventArgs e)
    {
        if (_handle == IntPtr.Zero) return;
        int state = poll_glass(_handle, _draw);
        if (state < 0 || (Source == null && Environment.TickCount64 - _started > 8000))
            Stop();
    }

    private void DrawFrame(IntPtr pixels, int width, int height)
    {
        try
        {
            if (Source is not WriteableBitmap frame || frame.PixelWidth != width || frame.PixelHeight != height)
            {
                frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
                Source = frame;
            }
            frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, checked(width * height * 4), width * 4);
        }
        catch (Exception ex)
        {
            // Never unwind across the native callback.
            Trace.TraceWarning($"Glass frame failed: {ex.Message}");
            Dispatcher.BeginInvoke(new Action(Stop));
        }
    }

    private void Stop()
    {
        _timer.Stop();
        if (_handle != IntPtr.Zero) stop_glass(_handle);
        _handle = IntPtr.Zero;
        Source = null;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Draw(IntPtr pixels, int width, int height);

    [DllImport("wt_glass.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int start_glass(IntPtr hwnd);
    [DllImport("wt_glass.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int poll_glass(IntPtr hwnd, Draw draw);
    [DllImport("wt_glass.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void stop_glass(IntPtr hwnd);
}
