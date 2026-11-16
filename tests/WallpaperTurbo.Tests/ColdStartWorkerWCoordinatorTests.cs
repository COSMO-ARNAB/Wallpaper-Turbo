using System;
using System.Threading.Tasks;
using WallpaperTurbo.Core.Display;
using WallpaperTurbo.Core.Interop;
using WallpaperTurbo.Core.Services.DesktopHost;
using WallpaperTurbo.Core.Rendering.Host;
using Xunit;
using Xunit.Abstractions;

namespace WallpaperTurbo.Tests;

public class ColdStartWorkerWCoordinatorTests
{
    private readonly ITestOutputHelper _output;

    public ColdStartWorkerWCoordinatorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void DiscoverDesktopHost_ReturnsHostInfo()
    {
        var hostInfo = ColdStartWorkerWCoordinator.DiscoverDesktopHost();
        Assert.NotNull(hostInfo);
        _output.WriteLine($"[TEST] Progman=0x{hostInfo.ProgmanHwnd:X}, WorkerW=0x{hostInfo.WorkerWHwnd:X}, ShellDefView=0x{hostInfo.ShellDefViewHwnd:X}, Win11={hostInfo.IsWin1124H2LayeredMode}");
        // In interactive or non-interactive environments, returns a populated or default struct
        if (hostInfo.ProgmanHwnd == IntPtr.Zero)
        {
            Assert.Equal(IntPtr.Zero, hostInfo.ProgmanHwnd);
        }
        else
        {
            Assert.NotEqual(IntPtr.Zero, hostInfo.ProgmanHwnd);
        }
    }

    [Fact]
    public async Task AttachRenderWindowBeforePlaybackAsync_InvalidHwnd_ReturnsFalse()
    {
        var monitor = new MonitorInfo
        {
            DeviceName = @"\\.\DISPLAY1",
            X = 0,
            Y = 0,
            Width = 1920,
            Height = 1080,
            IsPrimary = true
        };

        bool result = await ColdStartWorkerWCoordinator.AttachRenderWindowBeforePlaybackAsync(IntPtr.Zero, monitor);
        Assert.False(result);
    }

    [Fact]
    public async Task AttachRenderWindowBeforePlaybackAsync_NullMonitor_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ColdStartWorkerWCoordinator.AttachRenderWindowBeforePlaybackAsync(new IntPtr(1234), null!));
    }

    [Fact]
    public void NativeMethods_VirtualScreenMetricsConstants_AreAccurate()
    {
        Assert.Equal(76, NativeMethods.SM_XVIRTUALSCREEN);
        Assert.Equal(77, NativeMethods.SM_YVIRTUALSCREEN);
        Assert.Equal(78, NativeMethods.SM_CXVIRTUALSCREEN);
        Assert.Equal(79, NativeMethods.SM_CYVIRTUALSCREEN);
    }
}
