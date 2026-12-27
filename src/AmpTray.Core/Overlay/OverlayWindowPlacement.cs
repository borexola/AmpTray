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

    /// <summary>
    /// Windows' own surfaces by window class: the desktop, the taskbar, Start, search, notifications, the task switcher.
    /// One of them in front is not a game, whatever its size.
    /// </summary>
    public static bool IsShellSurface(ReadOnlySpan<char> className) =>
        className is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow"
            or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow" or "MultitaskingViewFrame" or "ForegroundStaging";

    /// <summary>
    /// The window in front is a fullscreen program: visible, not minimized, not one of AmpTray's own (<paramref name="own"/>),
    /// not cloaked, not one of Windows' surfaces, not a maximized window with a title bar (a window, also where the
    /// taskbar hides itself), and it covers its whole monitor. The one rule for the overlay window and for holding the
    /// widgets back.
    /// </summary>
    public static bool FullScreenInFront(bool visible, bool minimized, bool own, bool cloaked, ReadOnlySpan<char> className,
        bool maximized, bool caption, (int L, int T, int R, int B) window, (int L, int T, int R, int B) monitor) =>
        visible && !minimized && !own && !cloaked && !IsShellSurface(className) && !(maximized && caption) && CoversMonitor(window, monitor);

    /// <summary>The overlay's top-left corner on a monitor with the given scaling (1.0 = 100 %).</summary>
    public static (int X, int Y) TopLeft((int L, int T, int R, int B) monitor, double scale)
    {
        int margin = (int)Math.Round(Margin * (double.IsFinite(scale) && scale > 0 ? scale : 1.0));
        return (monitor.L + margin, monitor.T + margin);
    }
}
