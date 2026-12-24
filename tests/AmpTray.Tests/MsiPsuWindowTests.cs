using System.Windows;
using AmpTray.Psu;
using Xunit;

namespace AmpTray.Tests;

public sealed class MsiPsuWindowTests
{
    [Theory]
    [InlineData(2200, 150)]
    [InlineData(-1500, -700)]
    public void SavedVirtualDesktopPositionIsNotForcedOntoPrimaryBeforeMonitorSelection(double left, double top)
    {
        Sta.Run(() =>
        {
            var settings = new MsiPsuSettings { Left = left, Top = top };
            var window = new MsiPsuWindow(settings);
            Assert.Equal(left, window.Left);
            Assert.Equal(top, window.Top);
            window.CloseForDisable();
            Assert.Equal(left, settings.Left);
            Assert.Equal(top, settings.Top);
        });
    }

    [Theory]
    [InlineData(2200, 150, 1920, 0, 1920, 1040, 2200, 150)]
    [InlineData(-1500, -700, -1920, -1080, 1920, 1040, -1500, -700)]
    [InlineData(2200, 150, 0, 0, 1920, 1040, 1580, 150)] // saved monitor disconnected
    [InlineData(3700, 900, 1920, 0, 1920, 1040, 3500, 440)]
    [InlineData(0, 0, 50, 30, 300, 400, 50, 30)] // panel larger than work area
    public void PlacementFitsTheSelectedWorkAreaWithoutScalingItsDesktopOrigin(
        double left, double top, double areaLeft, double areaTop, double width, double height,
        double expectedLeft, double expectedTop)
    {
        var result = MsiPsuWindow.FitPosition(new Rect(left, top, 340, 600),
            new Rect(areaLeft, areaTop, width, height));
        Assert.Equal(new Point(expectedLeft, expectedTop), result);
    }
}
