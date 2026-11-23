using System.Windows;
using WallpaperTurbo.UI.Views.Minimal;
using Xunit;

namespace WallpaperTurbo.Tests;

public class MicaGlowMotionTests
{
    private static readonly Size WindowSize = new(1000, 800);
    private static readonly Point Home = new(0.89, 0.87);
    private static readonly Point BottomLeft = new(0.11, 0.87);
    private const double FrameSeconds = 1.0 / 60;

    [Theory]
    [InlineData(0, 400, 0.11, 0.50)]
    [InlineData(500, 0, 0.50, 0.13)]
    [InlineData(1000, 400, 0.89, 0.50)]
    [InlineData(500, 800, 0.50, 0.87)]
    public void PointerSelectsAnAnchor(double x, double y, double expectedX, double expectedY)
    {
        var target = MinimalLayoutView.SelectMicaAnchor(new Point(x, y), WindowSize, Home);
        Assert.Equal(expectedX, target.X, 8);
        Assert.Equal(expectedY, target.Y, 8);
    }

    [Fact]
    public void PointerMovingInwardPullsTheGlowTowardTheCenter()
    {
        var target = MinimalLayoutView.SelectMicaAnchor(new Point(750, 600), WindowSize, Home);
        Assert.Equal(0.695, target.X, 8);
        Assert.Equal(0.685, target.Y, 8);
    }

    [Fact]
    public void AbsentCursorRetainsThePreviousTarget()
    {
        Assert.Equal(BottomLeft, MinimalLayoutView.SelectMicaAnchor(null, WindowSize, BottomLeft));
    }

    [Fact]
    public void ReentryNearTheCenterKeepsTheHeldTargetUntilThePointerMovesAway()
    {
        var held = MinimalLayoutView.SelectMicaAnchor(null, WindowSize, BottomLeft);
        Assert.Equal(held, MinimalLayoutView.SelectMicaAnchor(new Point(510, 400), WindowSize, held));

        var target = MinimalLayoutView.SelectMicaAnchor(new Point(1000, 800), WindowSize, held);
        var firstFrame = MinimalLayoutView.AdvanceMicaAnchor(held, target, FrameSeconds);
        Assert.InRange(firstFrame.X, held.X + 0.0001, held.X + 0.010001);
        Assert.Equal(held.Y, firstFrame.Y, 8);
    }

    [Fact]
    public void ReentryFromBottomLeftToBottomRightStaysAlongTheBottom()
    {
        var target = MinimalLayoutView.SelectMicaAnchor(new Point(1000, 800), WindowSize, BottomLeft);
        var current = BottomLeft;
        for (int frame = 0; frame < 39; frame++)
        {
            var next = MinimalLayoutView.AdvanceMicaAnchor(current, target, FrameSeconds);
            Assert.InRange(next.X - current.X, 0, 0.010001);
            Assert.Equal(target.Y, next.Y, 8);
            current = next;
        }

        Assert.Equal(0.50, current.X, 8);
    }

    [Theory]
    [InlineData(0, 0, 1000, 800)]
    [InlineData(1000, 0, 0, 800)]
    [InlineData(1000, 800, 0, 0)]
    [InlineData(0, 800, 1000, 0)]
    public void OppositeCornersGlideThroughTheCenter(double startX, double startY, double endX, double endY)
    {
        var start = MinimalLayoutView.SelectMicaAnchor(new Point(startX, startY), WindowSize, Home);
        var target = MinimalLayoutView.SelectMicaAnchor(new Point(endX, endY), WindowSize, start);
        var current = start;

        for (int frame = 0; frame < 54; frame++)
        {
            var next = MinimalLayoutView.AdvanceMicaAnchor(current, target, FrameSeconds);
            Assert.InRange((next - current).Length, 0, 0.010001);
            Assert.Equal((next.X - start.X) / (target.X - start.X),
                         (next.Y - start.Y) / (target.Y - start.Y), 8);
            current = next;
        }

        Assert.InRange(current.X, 0.49, 0.51);
        Assert.InRange(current.Y, 0.49, 0.51);
    }
}
