using System;

namespace AmpTray.Overlay;

/// <summary>Where AmpTray's overlay window goes and when it shows. Rectangles are in screen pixels: left, top, right, bottom.</summary>
public static class OverlayWindowPlacement
{
    /// <summary>Distance from the monitor's top-left corner, in pixels at 100 % scaling.</summary>
    public const int Margin = 12;

    /// <summary>
    /// The window covers its whole monitor: a game in fullscreen or borderless. A maximized window does not (it leaves
    /// the taskbar, or sticks out past the edges without reaching the bottom).
    /// </summary>
    public static bool CoversMonitor((int L, int T, int R, int B) window, (int L, int T, int R, int B) monitor) =>
        monitor.R > monitor.L && monitor.B > monitor.T
        && window.L <= monitor.L && window.T <= monitor.T && window.R >= monitor.R && window.B >= monitor.B;

    /// <summary>The overlay's top-left corner on a monitor with the given scaling (1.0 = 100 %).</summary>
    public static (int X, int Y) TopLeft((int L, int T, int R, int B) monitor, double scale)
    {
        int margin = (int)Math.Round(Margin * (double.IsFinite(scale) && scale > 0 ? scale : 1.0));
        return (monitor.L + margin, monitor.T + margin);
    }
}
