using System.Windows;
using AmpTray.Psu;
using Xunit;

namespace AmpTray.Tests;

public sealed class MsiPsuWindowTests
{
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

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void CompleteOrbitAtEveryEdgeStaysReachableWithoutMovingTheAnchor(double dpi)
    {
        var area = new Rect(-1920, -1080, 1920, 1040);
        double width = 292 * dpi, height = 400 * dpi;
        foreach (double x in new[] { area.Left, area.Right - width })
        foreach (double y in new[] { area.Top, area.Bottom - height })
        {
            var anchor = new Rect(x, y, width, height);
            for (int step = 0; step < Ui.PixelOrbit.Cells; step++)
            {
                var (dx, dy) = Ui.PixelOrbit.OffsetAt(step);
                var requested = new Vector(dx * System.Math.Max(1, System.Math.Round(dpi)),
                    dy * System.Math.Max(1, System.Math.Round(dpi)));
                var shift = MsiPsuWindow.FitShift(anchor, area, requested);
                var wanted = anchor;
                wanted.Offset(requested);
                if (area.Contains(wanted)) Assert.Equal(requested, shift);
                var shown = anchor;
                shown.Offset(shift);
                Assert.True(area.Contains(shown));
                Assert.Equal(anchor.TopLeft, MsiPsuWindow.FitPosition(
                    new Rect(shown.Left - shift.X, shown.Top - shift.Y, width, height), area));
            }
        }
    }
}
