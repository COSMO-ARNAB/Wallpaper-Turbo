using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using WallpaperTurbo.Core.Services.Performance;
using WallpaperTurbo.Core.Services.Watchdog;
using Xunit;

namespace WallpaperTurbo.Tests;

public class ForegroundWindowWatcherTests
{
    [Theory]
    [InlineData(-1920, 0, 0, 1080, true)]
    [InlineData(-1928, -8, 8, 1088, true)]
    [InlineData(-1900, 20, -20, 1060, false)]
    [InlineData(-1820, 0, 100, 1080, false)]
    public void ScreenCoverageRequiresEveryEdge(int left, int top, int right, int bottom, bool expected)
    {
        var coversArea = typeof(ForegroundWindowWatcher).GetMethod("CoversArea", BindingFlags.NonPublic | BindingFlags.Static)!;
        var rectType = coversArea.GetParameters()[0].ParameterType;

        object CreateRectangle(int x1, int y1, int x2, int y2)
        {
            var rectangle = Activator.CreateInstance(rectType)!;
            rectType.GetField("Left")!.SetValue(rectangle, x1);
            rectType.GetField("Top")!.SetValue(rectangle, y1);
            rectType.GetField("Right")!.SetValue(rectangle, x2);
            rectType.GetField("Bottom")!.SetValue(rectangle, y2);
            return rectangle;
        }

        var window = CreateRectangle(left, top, right, bottom);
        var monitor = CreateRectangle(-1920, 0, 0, 1080);
        Assert.Equal(expected, (bool)coversArea.Invoke(null, new[] { window, monitor })!);
    }

    [Fact]
    public void InitializingWithPauseModeNone_KeepsPauseModeNone()
    {
        using var watcher = new ForegroundWindowWatcher(PauseMode.None);
        Assert.Equal(PauseMode.None, watcher.PauseMode);
    }

    [Fact]
    public void SettingPauseModeNone_WhenPaused_ImmediatelyFiresUnobscuredVisibilityChanged()
    {
        using var watcher = new ForegroundWindowWatcher(PauseMode.Maximized);

        // Simulate a paused state by setting private field _lastState = true
        var field = typeof(ForegroundWindowWatcher).GetField("_lastState", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        field.SetValue(watcher, true);

        var events = new List<bool>();
        watcher.VisibilityChanged += obscured => events.Add(obscured);

        // Switch PauseMode to None
        watcher.PauseMode = PauseMode.None;

        Assert.Equal(new[] { false }, events);
        Assert.False((bool)field.GetValue(watcher)!);
    }

    [Fact]
    public void SettingPauseModeNone_WhenAlreadyPlaying_DoesNotFireRedundantEvent()
    {
        using var watcher = new ForegroundWindowWatcher(PauseMode.Maximized);

        var field = typeof(ForegroundWindowWatcher).GetField("_lastState", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        field.SetValue(watcher, false);

        var events = new List<bool>();
        watcher.VisibilityChanged += obscured => events.Add(obscured);

        watcher.PauseMode = PauseMode.None;

        Assert.Empty(events);
    }

    [Fact]
    public void WindowPauseWaitsForFirstFrameAfterGraceAndDuringSwap()
    {
        bool ready = false;
        using var watcher = new ForegroundWindowWatcher(PauseMode.Maximized, () => ready);
        watcher.ArmGracePeriod(TimeSpan.Zero);
        Assert.False(watcher.CanPauseForWindow);
        ready = true;
        Assert.True(watcher.CanPauseForWindow);
        ready = false;
        Assert.False(watcher.CanPauseForWindow);
    }

    [Fact]
    public void ArmGracePeriod_SetsGracePeriodActive()
    {
        using var watcher = new ForegroundWindowWatcher(PauseMode.Maximized);
        watcher.ArmGracePeriod(TimeSpan.FromSeconds(5));
        Assert.True(watcher.IsInGracePeriod);
    }

    [Fact]
    public void DesktopClasses_ContainsCriticalColdStartClasses()
    {
        var field = typeof(ForegroundWindowWatcher).GetField("DesktopClasses", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(field);
        var classes = (HashSet<string>)field.GetValue(null)!;
        Assert.Contains("SHELLDLL_DefView", classes);
        Assert.Contains("Progman", classes);
        Assert.Contains("WorkerW", classes);
    }
}
