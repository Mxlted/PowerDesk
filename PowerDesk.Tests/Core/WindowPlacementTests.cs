using PowerDesk.Core.Models;

namespace PowerDesk.Tests.Core;

public sealed class WindowPlacementTests
{
    // A 1920x1080 primary plus a 1920x1080 secondary to the left → virtual screen starts at -1920.
    private const double ScreenLeft = -1920, ScreenTop = 0, ScreenWidth = 3840, ScreenHeight = 1080;
    private const double MinW = 1120, MinH = 680;

    private static bool Usable(double l, double t, double w, double h) =>
        new WindowPlacement { Left = l, Top = t, Width = w, Height = h }
            .IsUsable(ScreenLeft, ScreenTop, ScreenWidth, ScreenHeight, MinW, MinH);

    [Theory]
    [InlineData(100, 50, true)]
    [InlineData(4000, 0, false)]
    [InlineData(100, -2000, false)]
    [InlineData(100, -500, false)]
    [InlineData(100, -8, true)]
    [InlineData(1920 - 200, 990, true)]
    [InlineData(1920 - 40, 0, false)]
    public void Placement_RequiresAReachableTitleBar(double left, double top, bool expected)
        => Assert.Equal(expected, Usable(left, top, 1600, 900));

    [Fact]
    public void InfiniteDimensions_AreNotUsable()
    {
        Assert.False(Usable(0, 0, double.PositiveInfinity, 900));
        Assert.False(Usable(0, 0, 1600, double.PositiveInfinity));
    }

    [Fact]
    public void SmallerThanMinimum_IsNotUsable()
    {
        Assert.False(Usable(0, 0, MinW - 1, 900));
        Assert.False(Usable(0, 0, 1600, MinH - 1));
    }

    [Fact]
    public void NaNValues_AreNotUsable()
    {
        Assert.False(Usable(double.NaN, 0, 1600, 900));
        Assert.False(Usable(0, 0, double.NaN, 900));
    }

    [Fact]
    public void MonitorUnplugged_PlacementOnMissingMonitorIsRejected()
    {
        var p = new WindowPlacement { Left = -1800, Top = 40, Width = 1500, Height = 900 };
        Assert.True(p.IsUsable(ScreenLeft, ScreenTop, ScreenWidth, ScreenHeight, MinW, MinH));
        Assert.False(p.IsUsable(0, 0, 1920, 1080, MinW, MinH));
    }

    [Fact]
    public void AppSettings_WindowDefaultsToNull() => Assert.Null(new AppSettings().Window);
}
