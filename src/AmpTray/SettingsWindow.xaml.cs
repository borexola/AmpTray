using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using AmpTray.Logging;
using Forms = System.Windows.Forms;

namespace AmpTray;

/// <summary>What the settings window needs from the app. Every change is applied live.</summary>
public interface ISettingsHost
{
    void ApplySettings();
    /// <summary>Switches the view and shows it, also when the widget was hidden.</summary>
    void SetView(string view, string screen);
    void TestAlert();
    void TestShutdown();
    void PreviewOpacity();
    void PreviewTextSize();
    /// <summary>What the text size of a window or full screen came to in the last layout; null in the floating widget.</summary>
    (double Gain, bool FewerPanelsHelp)? WindowTextSize { get; }
    bool ServiceInstalled { get; }
    bool ServiceRunning { get; }
    bool SetServiceInstalled(bool on);
    bool StartupEnabled { get; set; }
    string LogStatus { get; }
    /// <summary>The NVIDIA GPUs found, for the picker; empty without a driver.</summary>
    System.Collections.Generic.IReadOnlyList<Gpu.GpuInfo> Gpus { get; }
    /// <summary>The GPU a WireView's power seems to follow, when that is not its card's GPU; null when there is nothing to suggest.</summary>
    (string Serial, string GpuUuid)? PairingSuggestion { get; }
    /// <summary>The serial of the meter card 1 is reading now, "" when none: with card 1 on "Any" that meter counts as card 1's.</summary>
    string MainMeterInUse { get; }
    /// <summary>Whether a card is reading this meter now (its port is open). Asked of what the app already knows: nothing goes to a meter.</summary>
    bool MeterConnected(string serial);
    /// <summary>The key combo that shows and hides the widget.</summary>
    Ui.HotkeyController Hotkey { get; }
    /// <summary>A release found by a manual check: show it on the widget and in the tray menu as well.</summary>
    void ShowUpdate(UpdateInfo info);
    /// <summary>Whether RivaTuner Statistics Server is there for the in-game overlay, looked up now. Nothing is written for it.</summary>
    Overlay.RtssState OverlayState { get; }
    /// <summary>What AmpTray's own overlay window is doing, and the error text when it failed for a reason of its own.</summary>
    (Platform.OverlayWindowState State, string Error) OverlayWindowState { get; }
}

public partial class SettingsWindow : Window
{
    // Page keys are English; the navigation shows them translated.
    private static readonly string[] PageKeys = { "Panels", "Theme", "Alerts", "Logging", "Auto shutdown", "Window", "Logs", "About" };

    // Result of the last manual update check, kept for the life of the process so reopening Settings shows it.
    private static UpdateCheck? _lastCheck;
    private static DateTime? _lastCheckedAt;
    private static bool _checking;

    private readonly Settings _s;
    private readonly ISettingsHost _host;
    private readonly Dictionary<string, Action> _pages;
    private readonly Dictionary<string, RadioButton> _nav = new();
    private readonly List<Action> _pendingCommits = new();
    // One per switch and selector on the page that is open: sets it to what the settings say now.
    private readonly List<Action> _syncs = new();
    // What the open page has to let go of when it goes away.
    private readonly List<Action> _leave = new();
    private string _current = "Panels";
    private bool _serviceChangeFailed;

    public SettingsWindow(Settings settings, ISettingsHost host, string? page = null)
    {
        InitializeComponent();
        _s = settings;
        _host = host;

        _pages = new()
        {
            ["Panels"] = BuildPanelsPage,
            ["Theme"] = BuildThemePage,
            ["Alerts"] = BuildAlertsPage,
            ["Logging"] = BuildLoggingPage,
            ["Auto shutdown"] = BuildShutdownPage,
            ["Window"] = BuildWindowPage,
            ["Logs"] = BuildLogsPage,
            ["About"] = BuildAboutPage,
            ["PSU"] = BuildMsiPsuPage,
        };
        _current = KeyFor(page) ?? _current; // the navigation is built with the first page (SyncNav)

        InitResizing();
        TitleBar.MouseLeftButtonDown += OnTitleBarPressed;
        CloseButton.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        // A number typed but not yet confirmed with Enter/Tab must not be lost on Close or Escape.
        Closing += (_, _) => CommitPending();

        Loc.Changed += OnLanguageChanged;
        Closed += (_, _) => { Loc.Changed -= OnLanguageChanged; LeavePage(); };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            Native.RoundCorners(hwnd);
            HideSystemBorder(hwnd);
        };

        ApplyLanguage();
        ShowPage(_current);
    }

    // ===== Size: resizable from its edges (WindowChrome in the XAML), maximized by a double-click on the title bar, remembered =====
    private double _openedWidth, _openedHeight; // what the window opened with: closing at this size saves nothing

    private void InitResizing()
    {
        // Until the user resizes it this is the 640 x 640 window it always was. The screen is not known yet (the
        // window is centred on the one the mouse is on): the work area is applied once the window exists.
        Width = Settings.SettingsSideToOpen(_s.SettingsWidth, Settings.MinSettingsWidth, double.NaN);
        Height = Settings.SettingsSideToOpen(_s.SettingsHeight, Settings.MinSettingsHeight, double.NaN);
        _openedWidth = Width;
        _openedHeight = Height;
        SourceInitialized += (_, _) =>
        {
            FitToWorkArea();
            (PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource)?.AddHook(SizeHook);
        };
        StateChanged += (_, _) =>
        {
            // Maximized it fills the work area: square corners, and no resize band along the screen's edges.
            bool normal = WindowState == WindowState.Normal;
            WindowFrame.CornerRadius = new CornerRadius(normal ? 12 : 0);
            Chrome.ResizeBorderThickness = new Thickness(normal ? 6 : 0);
            if (normal) _beforeMaximize = null; // back to normal by whatever way: nothing left to put back
        };
        Closing += (_, _) => SaveSize();
    }

    /// <summary>Drags the window; a double-click maximizes it to the work area and back. While maximized a drag does nothing.</summary>
    private void OnTitleBarPressed(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximized();
            e.Handled = true;
        }
        else if (e.ButtonState == MouseButtonState.Pressed && WindowState == WindowState.Normal) DragMove();
    }

    // Where the window was when the double-click maximized it (pixels on the screen): where the next one puts it back.
    private RECT? _beforeMaximize;

    /// <summary>
    /// Maximizes to the work area, or goes back to exactly where the window was before. Windows keeps a "normal
    /// position" of its own for that, but it is not always the place the user left the window at: after a resize that
    /// reached the top or bottom of the screen (which Windows answers by stretching the window over the full height,
    /// its "vertical maximize") that position is still the one from before the resize. So the place is written into
    /// Windows' record before maximizing, and checked again after the way back.
    /// </summary>
    private void ToggleMaximized()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (WindowState == WindowState.Maximized)
        {
            var back = _beforeMaximize;
            WindowState = WindowState.Normal; // clears _beforeMaximize (StateChanged)
            if (back is { } r && hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var now) && !Same(now, r))
                Native.SetWindowPos(hwnd, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, SWP_NOZORDER | SWP_NOACTIVATE);
            return;
        }
        if (WindowState != WindowState.Normal) return;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var here))
        {
            SetNormalPosition(hwnd, here);
            WindowState = WindowState.Maximized;
            _beforeMaximize = here;
        }
        else WindowState = WindowState.Maximized;
    }

    private static bool Same(RECT a, RECT b) => a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    /// <summary>
    /// Makes Windows' record of the window's normal position (what restoring from maximized goes to, and what
    /// RestoreBounds reads) the rectangle given, when it is another one. Changes nothing on the screen.
    /// </summary>
    private static void SetNormalPosition(IntPtr hwnd, RECT screen)
    {
        try
        {
            var wp = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(hwnd, ref wp)) return;
            // The record is in workspace coordinates: the screen's, less where the primary screen's work area starts (a taskbar at the top or left).
            const uint MONITOR_DEFAULTTOPRIMARY = 1;
            var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY), ref mi)) return;
            int dx = mi.rcWork.Left - mi.rcMonitor.Left, dy = mi.rcWork.Top - mi.rcMonitor.Top;
            var want = new RECT { Left = screen.Left - dx, Top = screen.Top - dy, Right = screen.Right - dx, Bottom = screen.Bottom - dy };
            if (Same(wp.rcNormalPosition, want)) return;
            wp.rcNormalPosition = want;
            wp.flags = 0;
            // showCmd stays what it is (normal here): only the rectangle is corrected.
            SetWindowPlacement(hwnd, ref wp);
        }
        catch
        {
            // The check after restoring still puts the window back.
        }
    }

    /// <summary>
    /// Windows 11 draws a one-pixel border around a window that can be resized. This window has its own edge (and had
    /// no such border while it had a fixed size): ask for none. Rounded corners and the shadow stay. Not known to older Windows.
    /// </summary>
    private static void HideSystemBorder(IntPtr hwnd)
    {
        const int DWMWA_BORDER_COLOR = 34;
        const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;
        if (hwnd == IntPtr.Zero || Environment.OSVersion.Version.Build < 22000) return;
        int none = unchecked((int)DWMWA_COLOR_NONE);
        try { Native.DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(int)); } catch { }
    }

    /// <summary>A saved size larger than the work area of the screen the window opens on is cut to it, and the window centred again.</summary>
    private void FitToWorkArea()
    {
        if (_s.SettingsWidth == null && _s.SettingsHeight == null) return; // never resized: exactly as it always opened
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!TryGetMonitor(hwnd, out var mi)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        double roomW = (mi.rcWork.Right - mi.rcWork.Left) / dpi.DpiScaleX, roomH = (mi.rcWork.Bottom - mi.rcWork.Top) / dpi.DpiScaleY;
        double w = Settings.SettingsSideToOpen(_s.SettingsWidth, Settings.MinSettingsWidth, roomW);
        double h = Settings.SettingsSideToOpen(_s.SettingsHeight, Settings.MinSettingsHeight, roomH);
        if (w == Width && h == Height) return;
        Width = _openedWidth = w;
        Height = _openedHeight = h;
        Left = mi.rcWork.Left / dpi.DpiScaleX + Math.Max(0, (roomW - w) / 2);
        Top = mi.rcWork.Top / dpi.DpiScaleY + Math.Max(0, (roomH - h) / 2);
    }

    /// <summary>Remembers the size the user gave the window (not that it was maximized); an untouched window writes nothing.</summary>
    private void SaveSize()
    {
        double w = ActualWidth, h = ActualHeight;
        if (WindowState != WindowState.Normal)
        {
            var normal = RestoreBounds;
            if (normal.IsEmpty) return;
            w = normal.Width;
            h = normal.Height;
        }
        if (_s.KeepSettingsSize(_openedWidth, _openedHeight, w, h)) _s.Save();
    }

    /// <summary>
    /// Windows asks how large the window may be. A borderless window has no answer of its own that fits: maximized it
    /// would hang over the screen's edges or the taskbar. So: maximized is exactly the work area of the monitor it is
    /// on, and dragged by an edge it gets no larger than that (but is never forced below what it opened with).
    /// </summary>
    private IntPtr SizeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg != WM_GETMINMAXINFO) return EdgeDragHook(hwnd, msg, wParam, lParam, ref handled);
        if (!TryGetMonitor(hwnd, out var mi)) return IntPtr.Zero;
        var dpi = VisualTreeHelper.GetDpi(this);
        var info = System.Runtime.InteropServices.Marshal.PtrToStructure<MINMAXINFO>(lParam);
        int workW = mi.rcWork.Right - mi.rcWork.Left, workH = mi.rcWork.Bottom - mi.rcWork.Top;
        int minW = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX), minH = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
        info.ptMaxPosition = new POINT { X = mi.rcWork.Left - mi.rcMonitor.Left, Y = mi.rcWork.Top - mi.rcMonitor.Top };
        info.ptMaxSize = new POINT { X = workW, Y = workH };
        info.ptMinTrackSize = new POINT { X = minW, Y = minH };
        info.ptMaxTrackSize = new POINT
        {
            X = Math.Max(Math.Max(workW, minW), (int)Math.Ceiling(_openedWidth * dpi.DpiScaleX)),
            Y = Math.Max(Math.Max(workH, minH), (int)Math.Ceiling(_openedHeight * dpi.DpiScaleY)),
        };
        System.Runtime.InteropServices.Marshal.StructureToPtr(info, lParam, false);
        handled = true; // WPF's own answer would put its limits back
        return IntPtr.Zero;
    }

    // A drag of an edge or corner, from WM_ENTERSIZEMOVE to WM_EXITSIZEMOVE: the rectangle the drag asked for last.
    private bool _inSizeMove;
    private RECT? _dragged;

    /// <summary>
    /// Keeps a drag of an edge or corner to what the user dragged. Two things would otherwise happen:
    /// the edge can be pulled past the work area (under the taskbar), and when the pointer reaches the top or bottom of
    /// the screen Windows stretches the window over the screen's full height ("vertical maximize"), which moves the
    /// opposite edge too and leaves Windows with the old rectangle as the one to restore to. Here the dragged edge
    /// stops at the work area, and the window ends the drag as the rectangle it was dragged to: an edge that was not
    /// dragged never moves.
    /// </summary>
    private IntPtr EdgeDragHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SIZING = 0x0214, WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232, WM_WINDOWPOSCHANGING = 0x0046;
        const int WMSZ_LEFT = 1, WMSZ_RIGHT = 2, WMSZ_TOP = 3, WMSZ_BOTTOM = 6; // corners: TOP or BOTTOM + LEFT or RIGHT
        const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002;
        switch (msg)
        {
            case WM_ENTERSIZEMOVE:
                _inSizeMove = true;
                _dragged = null;
                break;

            case WM_SIZING:
            {
                if (!_inSizeMove || lParam == IntPtr.Zero) break;
                var r = System.Runtime.InteropServices.Marshal.PtrToStructure<RECT>(lParam);
                int edge = wParam.ToInt32();
                bool top = edge is >= WMSZ_TOP and < WMSZ_BOTTOM, bottom = edge >= WMSZ_BOTTOM;
                bool left = edge % 3 == WMSZ_LEFT, right = edge % 3 == WMSZ_RIGHT;
                if (TryGetMonitor(hwnd, out var mi) && GetWindowRect(hwnd, out var now))
                {
                    // The dragged edge stops at the work area's; one that is already beyond it (the window was moved there) may stay.
                    var w = mi.rcWork;
                    if (bottom && r.Bottom > w.Bottom) r.Bottom = Math.Max(w.Bottom, Math.Min(r.Bottom, now.Bottom));
                    if (top && r.Top < w.Top) r.Top = Math.Min(w.Top, Math.Max(r.Top, now.Top));
                    if (right && r.Right > w.Right) r.Right = Math.Max(w.Right, Math.Min(r.Right, now.Right));
                    if (left && r.Left < w.Left) r.Left = Math.Min(w.Left, Math.Max(r.Left, now.Left));
                    // Never below the smallest size (a window whose top is near the bottom of the screen has less room than that).
                    var dpi = VisualTreeHelper.GetDpi(this);
                    int minW = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX), minH = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
                    if (r.Bottom - r.Top < minH) { if (top) r.Top = r.Bottom - minH; else r.Bottom = r.Top + minH; }
                    if (r.Right - r.Left < minW) { if (left) r.Left = r.Right - minW; else r.Right = r.Left + minW; }
                    System.Runtime.InteropServices.Marshal.StructureToPtr(r, lParam, false);
                }
                _dragged = r;
                break; // not marked handled: Windows goes on with the rectangle as it is now
            }

            case WM_WINDOWPOSCHANGING:
            {
                // During the drag every change is the dragged rectangle; what differs is Windows' stretch to the full height. Keep to the drag.
                if (!_inSizeMove || _dragged is not { } r || lParam == IntPtr.Zero || WindowState != WindowState.Normal) break;
                var pos = System.Runtime.InteropServices.Marshal.PtrToStructure<WINDOWPOS>(lParam);
                bool changed = false;
                if ((pos.flags & SWP_NOMOVE) == 0 && (pos.x != r.Left || pos.y != r.Top)) { pos.x = r.Left; pos.y = r.Top; changed = true; }
                if ((pos.flags & SWP_NOSIZE) == 0 && (pos.cx != r.Right - r.Left || pos.cy != r.Bottom - r.Top)) { pos.cx = r.Right - r.Left; pos.cy = r.Bottom - r.Top; changed = true; }
                if (changed) System.Runtime.InteropServices.Marshal.StructureToPtr(pos, lParam, false);
                break;
            }

            case WM_EXITSIZEMOVE:
            {
                _inSizeMove = false;
                var dragged = _dragged;
                _dragged = null;
                // Once Windows is done with the drag (it may apply its stretch only now): the window is where it was dragged to, and that is its normal place.
                if (dragged is { } r) Dispatcher.BeginInvoke(() => SettleAfterDrag(r));
                break;
            }
        }
        return IntPtr.Zero;
    }

    private void SettleAfterDrag(RECT dragged)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _inSizeMove || WindowState != WindowState.Normal) return;
        if (GetWindowRect(hwnd, out var now) && !Same(now, dragged))
            Native.SetWindowPos(hwnd, IntPtr.Zero, dragged.Left, dragged.Top, dragged.Right - dragged.Left, dragged.Bottom - dragged.Top, SWP_NOZORDER | SWP_NOACTIVATE);
        SetNormalPosition(hwnd, dragged);
    }

    private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

    private static bool TryGetMonitor(IntPtr hwnd, out MONITORINFO mi)
    {
        const uint MONITOR_DEFAULTTONEAREST = 2;
        mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref mi);
        }
        catch
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    private void OnLanguageChanged()
    {
        ApplyLanguage();
        ShowPage(_current);
    }

    private void ApplyLanguage()
    {
        TitleText.Text = Loc.T("Settings");
        CloseButton.ToolTip = Loc.T("Close");
        foreach (var (key, item) in _nav)
            if (!IsCardKey(key)) item.Content = Loc.T(key);
    }

    private void ShowPage(string name)
    {
        CommitPending();
        LeavePage();
        ReadMsiPsus();
        ReadCards(meters: true);
        _current = name = ResolvePage(name);
        SyncNav();
        Page.Children.Clear();
        _syncs.Clear();
        if (IsCardKey(name)) BuildCardPage(CardOf(name));
        else _pages[name]();
    }

    private void LeavePage()
    {
        LeaveLogsPage();
        foreach (var leave in _leave.ToList()) leave();
        _leave.Clear();
    }

    /// <summary>
    /// Something outside this window changed a setting (the button on the panel, F11, the tray
    /// menu): the switches and selectors on the open page show the new value.
    /// </summary>
    public void SyncFromSettings()
    {
        // Cards may have come or gone (another GPU found, a card added or removed): the pages follow.
        bool mode = _cardsMode;
        bool hadMsiPsu = HasMsiPsu;
        ReadMsiPsus();
        ReadCards(meters: false);
        if (mode != _cardsMode || hadMsiPsu != HasMsiPsu || ResolvePage(_current) != _current)
        {
            ShowPage(_current);
            return;
        }
        SyncNav();
        foreach (var sync in _syncs.ToList()) sync();
    }

    private void CommitPending()
    {
        foreach (var commit in _pendingCommits.ToList()) commit();
        _pendingCommits.Clear();
    }

    private void Changed()
    {
        _host.ApplySettings();
    }

    // ===== Pages =====
    private void BuildPanelsPage()
    {
        Header(Loc.T("Panels"), Loc.T("Choose what the compact view shows. The expanded view shows every panel unless you choose otherwise below, and the header with total power is always visible."));
        Toggle(Loc.T("Wires"), Loc.T("Current and voltage on each of the six wires"), () => _s.ShowWires, v => _s.ShowWires = v);
        Toggle(Loc.T("Temperatures"), Loc.T("Onboard in/out and the two external probes"), () => _s.ShowTemps, v => _s.ShowTemps = v);
        Toggle(Loc.T("GPU"), Loc.T("NVIDIA GPU load, power and VRAM. GPU temperatures always show at the top when an NVIDIA GPU is present."),
            () => _s.ShowGpu, v => _s.ShowGpu = v);
        Toggle(Loc.T("Power graph"), Loc.T("Realtime line graph of total power draw"), () => _s.ShowGraph, v => _s.ShowGraph = v);
        Toggle(Loc.T("Faults"), Loc.T("Active and logged device faults"), () => _s.ShowFaults, v => _s.ShowFaults = v);
        Toggle(Loc.T("Use these choices in the expanded view too"), Loc.T("In a window or on a full screen. Fewer panels leave more room, so the rest is drawn larger."),
            () => _s.ExpandedUsesPanelChoices, v => _s.ExpandedUsesPanelChoices = v);
        AddCardOffer();

        Header(Loc.T("Top bar"), Loc.T("Shown in both views when an NVIDIA GPU is present."));
        Toggle(Loc.T("GPU temperature at the top"), Loc.T("Gauge with the GPU (and memory) temperature next to the GPU name"), () => _s.ShowGpuTemp, v => _s.ShowGpuTemp = v);
        FpsRows();

        Header(Loc.T("View"), null);
        Segmented(Loc.T("Layout"), new[] { (Loc.T("Compact"), false), (Loc.T("Expanded"), true) }, () => _s.Expanded, v => _s.Expanded = v);
        Note(Loc.T("Expanded adds per-wire watts and peaks, temperature maxima, GPU details, a taller graph with session stats, and a full fault table with recent events. Double-click the widget to switch.") + " " + Loc.T("The widget always starts compact.") + " " + Loc.T("A window or a full screen starts the way it was left."));

        Header(Loc.T("Power graph"), null);
        Segmented(Loc.T("Time window"), new[] { (Loc.F("{0} min", 1), 60), (Loc.F("{0} min", 5), 300), (Loc.F("{0} min", 15), 900), (Loc.F("{0} h", 1), 3600) },
            () => _s.GraphWindowSeconds, v => _s.GraphWindowSeconds = v);
    }

    // ===== Cards mode: a page per card =====
    // With more than one GPU, or any card besides card 1, the navigation lists one page per card in place of
    // "Panels": what the card is (GPU, WireView) and how its widget looks. With one card the pages are as they always were.
    // Card 1 is the settings' own GPU and meter (what the tray icon, the window and full screen follow); GPUs are kept by
    // UUID, meters by USB serial. A card always has a GPU or a meter, and no two cards have the same GPU or meter.

    /// <summary>Page keys of the cards: this prefix alone is card 1, with a card's id after it another card.</summary>
    public const string CardPrefix = "Card:";
    private const string AddCardKey = "+Card";

    private List<Gpu.GpuInfo> _gpus = new();
    private List<Platform.UsbSerialPort> _meters = new();
    private bool _cardsMode;
    private string _navShape = "\n";
    private RadioButton? _addCard;

    /// <summary>The GPUs and meters there are now (USB listing only; nothing is sent to a meter), and whether that makes several cards.</summary>
    private void ReadCards(bool meters)
    {
        _gpus = _host.Gpus.Where(g => g.Uuid.Length > 0).ToList();
        if (meters) _meters = Device.WireViewReader.Present().Where(m => m.Serial.Length > 0).ToList();
        // Not by the meters alone: they are listed by a USB ID other boards share, and Windows can remember one that is
        // gone. Two WireViews on one GPU get "Add card" on the Panels page instead (AddCardOffer).
        _cardsMode = _gpus.Count >= 2 || _s.ExtraCards.Count > 0 || (HasMsiPsu && _s.MsiPsu.CanMonitor);
    }

    private List<string> NavKeys()
    {
        var keys = PageKeys.ToList();
        if (_cardsMode)
        {
            keys = new List<string> { CardPrefix };
            keys.AddRange(_s.ExtraCards.Select(c => CardPrefix + c.Id));
            if (HasMsiPsu && _s.MsiPsu.CanMonitor) keys.Add("PSU");
            keys.Add(AddCardKey);
            keys.AddRange(PageKeys.Skip(1));
        }
        return keys;
    }

    private static bool IsCardKey(string key) => key.StartsWith(CardPrefix, StringComparison.Ordinal);

    /// <summary>The card a page key names: null for card 1.</summary>
    private CardSettings? CardOf(string key) => _s.ExtraCards.FirstOrDefault(c => CardPrefix + c.Id == key);

    /// <summary>The page to show for a key: "Panels" is card 1's page in cards mode, a card that is gone is card 1, and a card's page is "Panels" with one card.</summary>
    private string ResolvePage(string name)
    {
        if (name == "PSU" && (!HasMsiPsu || !_s.MsiPsu.CanMonitor)) name = "Window";
        if (IsCardKey(name)) return !_cardsMode ? PageKeys[0] : name == CardPrefix || CardOf(name) != null ? name : CardPrefix;
        if (!_pages.ContainsKey(name)) name = PageKeys[0];
        return _cardsMode && name == PageKeys[0] ? CardPrefix : name;
    }

    /// <summary>Opens a page from outside (a card widget's settings button): a page key, or a card's key.</summary>
    public void GoTo(string? page)
    {
        if (page != null) ShowPage(KeyFor(page) ?? _current);
    }

    private static string? KeyFor(string? page) =>
        string.Equals(page, "PSU", StringComparison.OrdinalIgnoreCase) ? "PSU"
        : page != null && IsCardKey(page) ? page
        : PageKeys.FirstOrDefault(k => k.Replace(" ", "").Equals(page?.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));

    private string NavTitle(string key) =>
        key == CardPrefix ? CardTitle(1, "", MainGpuOf(_gpus), _s.WireViewSerial, _gpus)
        : CardOf(key) is { } card ? CardTitle(card, _gpus) : "";

    /// <summary>The navigation for the pages there are now: built again when cards came or went, its texts and selection always.</summary>
    private void SyncNav()
    {
        var keys = NavKeys();
        string shape = string.Join("|", keys);
        if (shape != _navShape)
        {
            _navShape = shape;
            Nav.Children.Clear();
            _nav.Clear();
            _addCard = null;
            foreach (var key in keys)
            {
                string k = key;
                if (k == AddCardKey)
                {
                    var add = new RadioButton { GroupName = "nav-add", Style = Res("NavItem") };
                    add.Click += (_, _) => { add.IsChecked = false; AddCard(); };
                    Nav.Children.Add(add);
                    _addCard = add;
                    continue;
                }
                var item = new RadioButton { GroupName = "nav", Style = Res("NavItem"), IsChecked = k == _current };
                item.Checked += (_, _) => { if (_current != k) ShowPage(k); };
                Nav.Children.Add(item);
                _nav[k] = item;
            }
        }
        foreach (var (key, item) in _nav)
        {
            if (!IsCardKey(key)) { item.Content = Loc.T(key); continue; }
            string title = NavTitle(key);
            if (item.Content is TextBlock t) { if (t.Text != title) t.Text = title; }
            else item.Content = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis };
            item.ToolTip = title;
        }
        if (_nav.TryGetValue(_current, out var nav) && nav.IsChecked != true) nav.IsChecked = true;
        if (_addCard != null)
        {
            _addCard.Content = "+ " + Loc.T("Add card");
            _addCard.IsEnabled = _s.ExtraCards.Count < CardSettings.MaxExtra && NextCard() != null;
            _addCard.Opacity = _addCard.IsEnabled ? 1 : 0.45;
        }
    }

    /// <summary>A new card gets a GPU no card has, else a meter no card has; null when there is neither.</summary>
    private CardSettings? NextCard()
    {
        string main = MainGpuOf(_gpus);
        string? gpu = _gpus.Select(g => g.Uuid).FirstOrDefault(u => !SameId(u, main) && _s.ExtraCards.All(c => !SameId(c.GpuId, u)));
        if (gpu != null) return new CardSettings { GpuId = gpu, WireViewSerial = "" };
        // Card 1 on "Any": the meter it is reading is its own, as a chosen one would be. While it reads none, one free
        // meter stays for it.
        bool any = _s.WireViewSerial.Length == 0;
        string inUse = any ? _host.MainMeterInUse : "";
        var free = _meters.Select(m => m.Serial).Where(s => !SameId(s, _s.WireViewSerial) && !SameId(s, inUse) && !MeterTaken(s, null)).ToList();
        string? meter = free.Count > (any && inUse.Length == 0 ? 1 : 0) ? free[0] : null;
        return meter == null ? null : new CardSettings { GpuId = "", WireViewSerial = meter };
    }

    /// <summary>
    /// One GPU and two or more WireViews, no other card yet: "Add card" on the Panels page, the way in to a card for the
    /// second meter (the navigation then lists the cards). With fewer meters nothing is added to the page.
    /// </summary>
    private void AddCardOffer()
    {
        if (_cardsMode || _meters.Count < 2 || NextCard() == null) return;
        var add = new Button { Content = "+ " + Loc.T("Add card"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 6, 14, 7) };
        add.Click += (_, _) => AddCard();
        Page.Children.Add(add);
        Note(Loc.T("A card is a GPU and the WireView on its power cable. Card 1 is the one the tray icon, the window and full screen follow; every card gets the same alerts, shutdown rules and logging."));
    }

    /// <summary>"Add card" in the navigation: the new card looks like card 1 does now, and its page opens.</summary>
    private void AddCard()
    {
        if (_s.ExtraCards.Count >= CardSettings.MaxExtra || NextCard() is not { } card) return;
        // With another card, card 1 keeps its GPU by UUID: should the driver's order change, the index could land on this card's GPU.
        string main = MainGpuOf(_gpus);
        if (_s.GpuId.Length == 0 && main.Length > 0) _s.GpuId = main;
        card.Look = WidgetLook.From(_s);
        _s.ExtraCards.Add(card);
        ShowPage(CardPrefix + card.Id);
        Changed();
    }

    /// <summary>A card's page: what it is, then how its widget looks. <paramref name="card"/> is null for card 1.</summary>
    private void BuildCardPage(CardSettings? card)
    {
        var gpus = _gpus;
        var meters = _meters;
        bool first = card == null;
        Header(NavTitle(_current), Loc.T("A card is a GPU and the WireView on its power cable. Card 1 is the one the tray icon, the window and full screen follow; every card gets the same alerts, shutdown rules and logging.")
            + " " + Loc.T("A card without a WireView is watched for its GPU readings; one without a GPU for its WireView's."));
        var heading = (TextBlock)Page.Children[0];

        // The pairing note: AmpTray thinks the meter is on another card's GPU. Its pill pairs them through the swaps below.
        var pairText = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        pairText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var pair = new Button { Content = Loc.T("Pair them"), Style = Res("PillButton"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 7) };
        DockPanel.SetDock(pair, Dock.Right);
        var pairRow = new DockPanel { Margin = new Thickness(0, 2, 0, 6) };
        pairRow.Children.Add(pair);
        pairRow.Children.Add(pairText);
        Page.Children.Add(pairRow);

        // After a choice made here: the page again, since another card's rows, the titles, the navigation and the panels offered may all follow.
        void Rebuild() => ShowPage(_current);
        // After a change from outside (the tray menu's "Show" items, a new pairing suggestion): the rows in place.
        var updates = new List<Action>();
        void Refresh()
        {
            foreach (var update in updates.ToList()) update();
            string title = NavTitle(_current);
            if (heading.Text != title) heading.Text = title;
            string? pairGpu = PairingGpu(gpus);
            pairRow.Visibility = pairGpu == null ? Visibility.Collapsed : Visibility.Visible;
            if (pairGpu == null) return;
            pairText.Text = string.Format(CultureInfo.CurrentCulture, Loc.T("The WireView seems to be on {0}."), pairGpu);
            pair.IsEnabled = Pair(gpus, apply: false);
        }
        pair.Click += (_, _) =>
        {
            if (Pair(gpus, apply: true)) Changed();
            Rebuild();
        };
        _syncs.Add(Refresh);

        Page.Children.Add(card == null ? FirstCardEditor(Rebuild, updates, gpus, meters) : CardEditor(card, Rebuild, updates, gpus, meters));
        Refresh();
        // A meter plugged in, pulled out or taken up by a card shows without a change of settings: the rows are brought up
        // to date every 2 s (the dot, "not plugged in" and the chips' labels). Which rows and chips there are stays as built.
        var follow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        follow.Tick += (_, _) =>
        {
            // The USB listing again (nothing is sent to a meter): the rows say "not plugged in" from it.
            try { _meters = Device.WireViewReader.Present().Where(m => m.Serial.Length > 0).ToList(); }
            catch { /* the listing failed this time: the rows keep what they show */ }
            Refresh();
        };
        follow.Start();
        _leave.Add(follow.Stop);

        // ----- Its widget -----
        IWidgetLook look = _s.LookOf(card);
        bool meter = card == null || card.WireViewSerial.Length > 0;
        Header(Loc.T("Panels"), first
            ? Loc.T("Choose what the compact view shows. The expanded view shows every panel unless you choose otherwise below, and the header with total power is always visible.")
            : Loc.T("Choose what the compact view shows. The expanded view shows every panel."));
        if (meter) Toggle(Loc.T("Wires"), Loc.T("Current and voltage on each of the six wires"), () => look.ShowWires, v => look.ShowWires = v);
        if (meter) Toggle(Loc.T("Temperatures"), Loc.T("Onboard in/out and the two external probes"), () => look.ShowTemps, v => look.ShowTemps = v);
        Toggle(Loc.T("GPU"), Loc.T("NVIDIA GPU load, power and VRAM. GPU temperatures always show at the top when an NVIDIA GPU is present."),
            () => look.ShowGpu, v => look.ShowGpu = v);
        Toggle(Loc.T("Power graph"), Loc.T("Realtime line graph of total power draw"), () => look.ShowGraph, v => look.ShowGraph = v);
        if (meter) Toggle(Loc.T("Faults"), Loc.T("Active and logged device faults"), () => look.ShowFaults, v => look.ShowFaults = v);
        if (first)
            Toggle(Loc.T("Use these choices in the expanded view too"), Loc.T("In a window or on a full screen. Fewer panels leave more room, so the rest is drawn larger."),
                () => _s.ExpandedUsesPanelChoices, v => _s.ExpandedUsesPanelChoices = v);
        if (!meter) Note(Loc.T("No WireView on this card: its widget shows the GPU only."));

        Header(Loc.T("Top bar"), Loc.T("Shown in both views when an NVIDIA GPU is present."));
        Toggle(Loc.T("GPU temperature at the top"), Loc.T("Gauge with the GPU (and memory) temperature next to the GPU name"), () => look.ShowGpuTemp, v => look.ShowGpuTemp = v);
        // The FPS counter is the same on every widget: with several cards its switch is on the Window page.

        Header(Loc.T("View"), null);
        Segmented(Loc.T("Layout"), new[] { (Loc.T("Compact"), false), (Loc.T("Expanded"), true) },
            () => card == null ? _s.Expanded : card.Expanded, v => { if (card == null) _s.Expanded = v; else card.Expanded = v; });
        string expandedNote = Loc.T("Expanded adds per-wire watts and peaks, temperature maxima, GPU details, a taller graph with session stats, and a full fault table with recent events. Double-click the widget to switch.");
        expandedNote += " " + Loc.T("The widget always starts compact."); // every card's
        Note(first ? expandedNote + " " + Loc.T("A window or a full screen starts the way it was left.") : expandedNote);

        Header(Loc.T("Power graph"), null);
        Segmented(Loc.T("Time window"), new[] { (Loc.F("{0} min", 1), 60), (Loc.F("{0} min", 5), 300), (Loc.F("{0} min", 15), 900), (Loc.F("{0} h", 1), 3600) },
            () => look.GraphWindowSeconds, v => look.GraphWindowSeconds = v);

        Header(Loc.T("Floating widget"), null);
        WidgetRows(look, first);
    }

    /// <summary>
    /// The choices about one floating widget as a window: on top, opacity, text size, hover, pixel shift, dimming. With one
    /// card they are on the Window page (around the hotkey, as always); with several, on each card's page.
    /// </summary>
    private void WidgetRows(IWidgetLook look, bool first, Action? afterTopmost = null)
    {
        Toggle(Loc.T("Always on top"), Loc.T("Off: behaves like a normal window and goes behind others when you click elsewhere"),
            () => look.Topmost, v => look.Topmost = v);
        afterTopmost?.Invoke();
        string lose = Loc.T("At very low values the widget is easy to lose; it still responds to the mouse unless click-through is on.");
        OpacityRow(Loc.T("Opacity"), () => look.Opacity, v => look.Opacity = v,
            first ? Loc.T("Applies to the floating widget and to full screen, where the desktop shows through behind the panels. A window with a title bar is always solid.") + " " + lose : lose);
        TextSizeRow(Loc.T("Text size"), () => look.TextScale, v => look.TextScale = v,
            Loc.T("Makes the floating widget larger or smaller, with everything on it."));
        Toggle(Loc.T("Opaque on hover"), Loc.T("Fade back to full opacity while the mouse is over the widget"),
            () => look.OpaqueOnHover, v => look.OpaqueOnHover = v);
        Toggle(Loc.T("Pixel shift"), Loc.T("Moves the widget by one pixel a minute, within a few pixels, so static text wears an OLED screen evenly"),
            () => look.PixelShift, v => look.PixelShift = v);
        Toggle(Loc.T("Dim when idle"), Loc.F("After {0} minutes with everything OK and the mouse elsewhere, the widget dims to spare OLED screens. Hovering or any warning brings it back. Works with dark themes.", Ui.IdleDimmer.Delay.TotalMinutes.ToString("0")),
            () => look.DimWhenIdle, v => look.DimWhenIdle = v);
    }

    /// <summary>
    /// "Copy look from" and a pill per other card: this card's widget takes that card's panels, top bar, text size, opacity
    /// and so on. One pill sits at the right of the row; several go under it, where they have the room to wrap.
    /// </summary>
    private void CopyLookRow(Panel body, CardSettings? card, IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        var others = new List<(string Title, CardSettings? Card)>();
        if (card != null) others.Add((CardTitle(1, "", MainGpuOf(gpus), _s.WireViewSerial, gpus), null));
        others.AddRange(_s.ExtraCards.Where(c => c != card).Select(c => (CardTitle(c, gpus), (CardSettings?)c)));
        if (others.Count == 0) return;
        bool beside = others.Count == 1;
        var pills = new WrapPanel { Margin = new Thickness(0, beside ? 0 : 2, 0, 0) };
        foreach (var (title, other) in others)
        {
            var pill = new Button { Content = title, Style = Res("PillButton"), Margin = beside ? new Thickness(0) : new Thickness(0, 4, 6, 0), Padding = new Thickness(14, 6, 14, 7) };
            pill.Click += (_, _) =>
            {
                WidgetLook.Copy(_s.LookOf(other), _s.LookOf(card));
                Changed();
                ShowPage(_current);
            };
            pills.Children.Add(pill);
        }
        CardRow(body, Loc.T("Copy look from"),
            Loc.T("This card's widget takes the other one's panels, top bar, text size, opacity and the other choices below. The layout and the position stay."),
            beside ? pills : null);
        if (!beside) body.Children.Add(pills);
    }

    /// <summary>The FPS counter and the screen whose game it follows: the same for every widget.</summary>
    private void FpsRows()
    {
        Toggle(Loc.T("FPS counter at the top"), Loc.T("Frames per second of the foreground game, measured by the background service"), () => _s.ShowFps, v => _s.ShowFps = v);
        var screens = Forms.Screen.AllScreens;
        if (screens.Length > 1)
        {
            var options = new List<(string, string)> { (Loc.T("Foreground app"), "") };
            for (int i = 0; i < screens.Length; i++)
            {
                var sc = screens[i];
                options.Add(($"{i + 1}: {sc.Bounds.Width}×{sc.Bounds.Height}" + (sc.Primary ? " (" + Loc.T("primary") + ")" : ""), sc.DeviceName));
            }
            Segmented(Loc.T("FPS of the game on"), options.ToArray(), () => _s.Monitor, v => _s.Monitor = v);
            Note(Loc.T("With a monitor selected, the counter follows the app with the largest window on that screen, whatever is in the foreground."));
        }
    }

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether another card has this meter: any of the other cards, and the main card too when <paramref name="card"/>
    /// is one of the other cards (null for the main card).
    /// </summary>
    private bool MeterTaken(string serial, CardSettings? card) =>
        serial.Length > 0
        && ((card != null && SameId(serial, _s.WireViewSerial)) || _s.ExtraCards.Any(c => c != card && SameId(c.WireViewSerial, serial)));

    /// <summary>The main card's GPU: the chosen one, else the one at the chosen index.</summary>
    private string MainGpuOf(IReadOnlyList<Gpu.GpuInfo> gpus) =>
        _s.GpuId.Length > 0 ? _s.GpuId : Gpu.GpuInfo.Choose(gpus, "", _s.GpuIndex)?.Uuid ?? "";

    // Each Try* says whether the choice can be made (apply: false enables the option) and, with apply: true, makes it. The
    // card pages offer a meter or GPU only where there is no swapping to do: a GPU is offered when no card has it, and a
    // meter another card has goes through the page's warning row, whose pill calls the Try* with the same choice. The
    // choices that would move a GPU between cards are refused here, so the pairing pill takes one only when it is free.
    // A meter is still refused where the swap would leave the other card without a GPU and without a meter.

    /// <summary>Card 1's GPU, kept by UUID. The pages offer only a GPU no card has: one another card has is refused.</summary>
    private bool TryMainGpu(string v, IReadOnlyList<Gpu.GpuInfo> gpus, bool apply)
    {
        if (SameId(v, MainGpuOf(gpus))) return true;
        if (gpus.All(g => !SameId(g.Uuid, v))) return false; // only a GPU that is there
        if (_s.ExtraCards.Any(c => SameId(c.GpuId, v))) return false; // another card has it
        if (apply) _s.GpuId = v;
        return true;
    }

    /// <summary>
    /// The main card's meter ("" = Any). One another card has: that card gets the main card's meter, or none when the main
    /// card is on "Any" (refused when that card has no GPU either).
    /// </summary>
    private bool TryMainMeter(string v, bool apply)
    {
        if (SameId(v, _s.WireViewSerial)) return true;
        var holder = v.Length > 0 ? _s.ExtraCards.FirstOrDefault(c => SameId(c.WireViewSerial, v)) : null;
        if (holder != null && _s.WireViewSerial.Length == 0 && holder.GpuId.Length == 0) return false;
        if (apply)
        {
            if (holder != null) holder.WireViewSerial = _s.WireViewSerial;
            _s.WireViewSerial = v;
        }
        return true;
    }

    /// <summary>
    /// Another card's GPU ("" = none, only with a meter). The pages offer only "None" and a GPU no card has: one card 1 or
    /// another card has is refused, so these pages never swap GPUs between cards.
    /// </summary>
    private bool TryCardGpu(CardSettings card, string v, IReadOnlyList<Gpu.GpuInfo> gpus, bool apply)
    {
        if (SameId(v, card.GpuId)) return true;
        if (v.Length == 0)
        {
            if (card.WireViewSerial.Length == 0) return false;
            if (apply) card.GpuId = "";
            return true;
        }
        if (gpus.All(g => !SameId(g.Uuid, v))) return false; // only a GPU that is there
        if (SameId(v, MainGpuOf(gpus))) return false; // card 1 has it
        if (_s.ExtraCards.Any(c => c != card && SameId(c.GpuId, v))) return false; // another card has it
        if (apply) card.GpuId = v;
        return true;
    }

    /// <summary>
    /// Another card's meter ("" = none, only with a GPU). The pages offer a meter another card has only after asking,
    /// through the warning row's pill, which calls this: the main card then gets this card's meter, or "Any" when it has
    /// none; another card gets it when this card has none (refused when that leaves that card with neither a GPU nor a meter).
    /// </summary>
    private bool TryCardMeter(CardSettings card, string v, bool apply)
    {
        if (SameId(v, card.WireViewSerial)) return true;
        if (v.Length == 0)
        {
            if (card.GpuId.Length == 0) return false;
            if (apply) card.WireViewSerial = "";
            return true;
        }
        if (SameId(v, _s.WireViewSerial))
        {
            if (apply)
            {
                _s.WireViewSerial = card.WireViewSerial;
                card.WireViewSerial = v;
            }
            return true;
        }
        var other = _s.ExtraCards.FirstOrDefault(c => c != card && SameId(c.WireViewSerial, v));
        if (other != null && card.WireViewSerial.Length == 0 && other.GpuId.Length == 0) return false;
        if (apply)
        {
            if (other != null) other.WireViewSerial = card.WireViewSerial;
            card.WireViewSerial = v;
        }
        return true;
    }

    /// <summary>
    /// A row of choices. A click that <paramref name="set"/> refuses changes nothing: the previous choice stays checked.
    /// The returned action checks the chosen one again and enables only the choices <paramref name="enabled"/> allows.
    /// </summary>
    private (WrapPanel Row, Action Update) Choices((string Text, string Value)[] options, Func<string> get, Func<string, bool> set,
        Func<string, bool> enabled, Action refresh)
    {
        var row = new WrapPanel();
        string group = Guid.NewGuid().ToString();
        var buttons = new List<(RadioButton Button, string Value)>();
        foreach (var (text, value) in options)
        {
            var rb = new RadioButton { Content = text, GroupName = group, Style = Res("Segment"), IsChecked = SameId(get(), value) };
            rb.Click += (_, _) =>
            {
                if (!SameId(get(), value) && set(value)) Changed();
                refresh();
            };
            buttons.Add((rb, value));
            row.Children.Add(rb);
        }
        void Update()
        {
            foreach (var (rb, value) in buttons)
            {
                rb.IsEnabled = enabled(value);
                bool on = SameId(get(), value);
                if (rb.IsChecked != on) rb.IsChecked = on;
            }
        }
        Update();
        return (row, Update);
    }

    /// <summary>The meter card 1 has: its saved one, else, on "Any", the one it is using now ("" when none).</summary>
    private string MainMeter() => _s.WireViewSerial.Length > 0 ? _s.WireViewSerial : _host.MainMeterInUse;

    /// <summary>
    /// The number of the other card that has this meter, 0 when none has: another extra card by its saved serial, card 1
    /// by its saved serial or, on "Any", by the meter it is using now. <paramref name="card"/> is the card asking (null for card 1).
    /// </summary>
    private int MeterHolder(string serial, CardSettings? card)
    {
        if (serial.Length == 0 || (card != null && SameId(card.WireViewSerial, serial))) return 0;
        for (int i = 0; i < _s.ExtraCards.Count; i++)
            if (_s.ExtraCards[i] != card && SameId(_s.ExtraCards[i].WireViewSerial, serial)) return i + 2;
        return card != null && SameId(MainMeter(), serial) ? 1 : 0;
    }

    private string HolderTitle(int number, IReadOnlyList<Gpu.GpuInfo> gpus) =>
        number == 1 ? CardTitle(1, "", MainGpuOf(gpus), _s.WireViewSerial, gpus) : CardTitle(_s.ExtraCards[number - 2], gpus);

    private static string MeterLabel(string serial) => "WireView …" + (serial.Length > 4 ? serial[^4..] : serial);

    /// <summary>
    /// The GPU label for the pairing note: the suggested meter seems to be on a present GPU other than the one of the card
    /// holding it (another card that has it, else card 1 when it has it or is on "Any"). Null when there is nothing to suggest.
    /// </summary>
    private string? PairingGpu(IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        if (_host.PairingSuggestion is not { } p || p.Serial.Length == 0 || p.GpuUuid.Length == 0) return null;
        var gpu = gpus.FirstOrDefault(g => SameId(g.Uuid, p.GpuUuid));
        if (gpu == null) return null;
        var holder = _s.ExtraCards.FirstOrDefault(c => SameId(c.WireViewSerial, p.Serial));
        string holderGpu = holder != null ? holder.GpuId
            : _s.WireViewSerial.Length == 0 || SameId(_s.WireViewSerial, p.Serial) ? MainGpuOf(gpus) : "";
        return SameId(holderGpu, p.GpuUuid) ? null : gpu.Label;
    }

    /// <summary>
    /// Pairs the suggested meter with its GPU through the swaps: the card with that GPU takes the meter; when no card has the
    /// GPU, the card holding the meter takes the GPU. apply: false only says whether it can be done.
    /// </summary>
    private bool Pair(IReadOnlyList<Gpu.GpuInfo> gpus, bool apply)
    {
        if (_host.PairingSuggestion is not { } p || p.Serial.Length == 0 || p.GpuUuid.Length == 0) return false;
        if (SameId(MainGpuOf(gpus), p.GpuUuid)) return TryMainMeter(p.Serial, apply);
        var target = _s.ExtraCards.FirstOrDefault(c => SameId(c.GpuId, p.GpuUuid));
        if (target != null) return TryCardMeter(target, p.Serial, apply);
        var holder = _s.ExtraCards.FirstOrDefault(c => SameId(c.WireViewSerial, p.Serial));
        if (holder != null) return TryCardGpu(holder, p.GpuUuid, gpus, apply);
        if (_s.WireViewSerial.Length == 0 || SameId(_s.WireViewSerial, p.Serial)) return TryMainGpu(p.GpuUuid, gpus, apply);
        return false;
    }

    /// <summary>"Card 2 · 5080": the number, then the name, else the GPU's name, else the meter.</summary>
    private static string CardTitle(int number, string name, string gpuId, string serial, IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        string label = name.Length > 0 ? name : DefaultLabel(gpuId, serial, gpus);
        string title = Loc.F("Card {0}", number);
        return label.Length > 0 ? title + " · " + label : title;
    }

    /// <summary>What a card without a name is called: its GPU when that is present, else its meter, else nothing.</summary>
    private static string DefaultLabel(string gpuId, string serial, IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        var gpu = gpuId.Length > 0 ? gpus.FirstOrDefault(g => SameId(g.Uuid, gpuId)) : null;
        return gpu != null ? ShortName(gpu) : serial.Length > 0 ? MeterLabel(serial) : "";
    }

    /// <summary>"RTX 5090": a GPU as the cards' titles name it.</summary>
    private static string ShortName(Gpu.GpuInfo gpu) => gpu.Name.Replace("NVIDIA ", "").Replace("GeForce ", "");

    private string CardTitle(CardSettings card, IReadOnlyList<Gpu.GpuInfo> gpus) =>
        CardTitle(_s.ExtraCards.IndexOf(card) + 2, card.Name, card.GpuId, card.WireViewSerial, gpus);

    /// <summary>A card's box: the body, and the head the title goes in (last, so it fills what the head leaves).</summary>
    private static (Border Border, StackPanel Body, DockPanel Head, TextBlock Title) CardBox()
    {
        var title = new TextBlock { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var body = new StackPanel();
        var border = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 10, 0, 0), Child = body };
        border.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        body.Children.Add(head);
        return (border, body, head, title);
    }

    private static void CardNote(Panel body, string text)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        body.Children.Add(t);
    }

    /// <summary>A row's words, as on the other pages: the title, and under it what it means.</summary>
    private static (StackPanel Text, TextBlock Description) CardText(string title, string? description)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        var d = new TextBlock { Text = description ?? "", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0), Visibility = description == null ? Visibility.Collapsed : Visibility.Visible };
        d.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        text.Children.Add(d);
        return (text, d);
    }

    /// <summary>A row of a card's box: its words at the left, a value or a control at the right, 10 px under the row before it.</summary>
    private static DockPanel CardRow(Panel body, string title, string? description, FrameworkElement? right)
    {
        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        if (right != null)
        {
            right.VerticalAlignment = VerticalAlignment.Center;
            right.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
        }
        row.Children.Add(CardText(title, description).Text);
        body.Children.Add(row);
        return row;
    }

    /// <summary>
    /// The value at the right of a hardware row: text, with a small dot before it when there is a state to show. The
    /// returned action sets the text, the dot's brush (null = no dot) and the text's brush.
    /// </summary>
    private static (StackPanel Panel, Action<string, string?, string> Set) CardValue()
    {
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var text = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(dot);
        panel.Children.Add(text);
        string? dotNow = "", textNow = null;
        void Set(string value, string? dotBrush, string textBrush)
        {
            if (text.Text != value) text.Text = value;
            if (textNow != textBrush) text.SetResourceReference(TextBlock.ForegroundProperty, textNow = textBrush);
            if (dotNow == dotBrush) return;
            dotNow = dotBrush;
            dot.Visibility = dotBrush == null ? Visibility.Collapsed : Visibility.Visible;
            if (dotBrush != null) dot.SetResourceReference(Shape.FillProperty, dotBrush);
        }
        return (panel, Set);
    }

    /// <summary>A thin line between the hardware rows and the rows about the card and its widget.</summary>
    private static void CardDivider(Panel body)
    {
        // 8 px above; the next row brings 10 px of its own, so 8 px below as well.
        var line = new Border { Height = 1, Margin = new Thickness(0, 8, 0, -2), SnapsToDevicePixels = true };
        line.SetResourceReference(Border.BackgroundProperty, "PanelBorderBrush");
        body.Children.Add(line);
    }

    /// <summary>
    /// The GPU row of a card's box (<paramref name="card"/> null = card 1): "GPU" and, at the right, which one it is, "Not
    /// present" (its saved GPU is not there) or "None". Where there is a choice to make (no GPU, or one that is not present,
    /// and two or more of: "None" for a card with a meter, the present GPUs no card has, the saved one that is not
    /// present) the choices go under the row in place of a value.
    /// </summary>
    private Action GpuRow(Panel body, CardSettings? card, Action rebuild, IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        string mine = card == null ? MainGpuOf(gpus) : card.GpuId;
        var (value, setValue) = CardValue();
        if (mine.Length > 0 && gpus.FirstOrDefault(g => SameId(g.Uuid, mine)) is { } present)
        {
            setValue(ShortName(present), null, "TextPrimary");
            CardRow(body, Loc.T("GPU"), null, value);
            return () => { };
        }
        string main = MainGpuOf(gpus);
        var options = new List<(string Text, string Value)>();
        if (card != null && card.WireViewSerial.Length > 0) options.Add((Loc.T("None"), ""));
        options.AddRange(gpus.Where(g => !SameId(g.Uuid, main) && _s.ExtraCards.All(c => !SameId(c.GpuId, g.Uuid))).Select(g => (g.Label, g.Uuid)));
        if (mine.Length > 0) options.Add((Loc.T("Chosen GPU, not present"), mine));
        if (options.Count < 2)
        {
            if (mine.Length > 0) setValue(Loc.T("Not present"), null, "WarnBrush");
            else setValue(Loc.T("None"), null, "TextPrimary");
            CardRow(body, Loc.T("GPU"), null, value);
            return () => { };
        }
        CardRow(body, Loc.T("GPU"), null, null);
        var (row, update) = card == null
            ? Choices(options.ToArray(), () => MainGpuOf(gpus), v => TryMainGpu(v, gpus, apply: true), v => TryMainGpu(v, gpus, apply: false), rebuild)
            : Choices(options.ToArray(), () => card.GpuId, v => TryCardGpu(card, v, gpus, apply: true), v => TryCardGpu(card, v, gpus, apply: false), rebuild);
        row.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(row);
        return update;
    }

    /// <summary>
    /// The WireView part of a card's box (<paramref name="card"/> null = card 1): "WireView" and, at the right, the meter
    /// the card has, with a dot (green while a card is reading it, grey otherwise; "· not plugged in" when it is not
    /// there), or "None". The one meter there is, on another card: "On {card}" and "Move it here" (or why it cannot move).
    /// The chips go under the row only where there is a choice: two or more meters (the plugged-in ones and the saved
    /// one that is not), or a saved one that is not plugged in. A meter another card has is never taken at once: its
    /// chip opens the warning row, and "Move it here" there makes the swap.
    /// </summary>
    private Action MeterRows(Panel body, CardSettings? card, Action rebuild, IReadOnlyList<Gpu.GpuInfo> gpus, IReadOnlyList<Platform.UsbSerialPort> meters)
    {
        string Mine() => card == null ? _s.WireViewSerial : card.WireViewSerial;
        bool Set(string v, bool apply) => card == null ? TryMainMeter(v, apply) : TryCardMeter(card, v, apply);
        // The listing as it is now (the card page reads it again every 2 s), not the one the rows were built from.
        bool Present(string v) => _meters.Any(m => SameId(m.Serial, v));
        // What moving the meter here does to the card that has it; null when that card would be left with nothing to watch.
        string? Effect(string v, int holder)
        {
            if (!Set(v, apply: false)) return null;
            string who = HolderTitle(holder, gpus), had = Mine();
            // Card 1 takes this card's meter only when the one asked for is its saved one; on "Any" it just looks again.
            if (had.Length > 0 && (holder != 1 || SameId(_s.WireViewSerial, v))) return Loc.F("{0} gets {1}.", who, MeterLabel(had));
            return holder == 1 ? Loc.F("{0} looks for another WireView.", who) : Loc.F("{0} keeps only its GPU.", who);
        }
        string Refused(string v, int holder) =>
            Loc.F("{0} is all that {1} watches: remove that card first, or give it a GPU.", MeterLabel(v), HolderTitle(holder, gpus));

        // The fact at the right: the meter this card has (card 1 on "Any": the one it is reading), and whether it is being read.
        var (value, setValue) = CardValue();
        void ShowValue()
        {
            string has = card == null ? MainMeter() : Mine();
            if (has.Length == 0) setValue(Loc.T("None"), null, "TextPrimary");
            else if (_host.MeterConnected(has)) setValue(MeterLabel(has), "OkBrush", "TextPrimary");
            else if (Present(has)) setValue(MeterLabel(has), "IdleBrush", "TextPrimary");
            else setValue(Loc.F("{0} · not plugged in", MeterLabel(has)), "IdleBrush", "TextPrimary");
        }

        string mine = Mine();
        bool absent = mine.Length > 0 && !Present(mine);
        string only = meters.Count == 1 ? meters[0].Serial : "";
        bool own = only.Length > 0 && SameId(card == null ? MainMeter() : mine, only);
        // One meter that no card has is still offered to a card other than card 1, which could not get it otherwise.
        bool free = card != null && only.Length > 0 && !own && MeterHolder(only, card) == 0;
        if (meters.Count + (absent ? 1 : 0) < 2 && !absent && !free)
        {
            int holder = only.Length > 0 && !own ? MeterHolder(only, card) : 0;
            if (holder == 0)
            {
                // No meter at all, this card's own, or (card 1 on "Any") one it is not reading yet.
                ShowValue();
                CardRow(body, Loc.T("WireView"), null, value);
                return ShowValue;
            }
            // The one meter is on another card: where it is, and what moving it here does (or why it cannot move).
            string? effect = Effect(only, holder);
            setValue(Loc.F("On {0}", HolderTitle(holder, gpus)), null, "TextPrimary");
            value.HorizontalAlignment = HorizontalAlignment.Right;
            var right = new StackPanel();
            right.Children.Add(value);
            if (effect != null)
            {
                var here = new Button { Content = Loc.T("Move it here"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(14, 6, 14, 7) };
                here.Click += (_, _) =>
                {
                    if (Set(only, apply: true)) Changed();
                    rebuild();
                };
                right.Children.Add(here);
            }
            CardRow(body, Loc.T("WireView"), effect == null ? Refused(only, holder) : MeterLabel(only) + ". " + effect, right);
            return () => { };
        }

        ShowValue();
        CardRow(body, Loc.T("WireView"), null, value);
        var values = new List<string> { "" };
        values.AddRange(meters.Select(m => m.Serial));
        if (absent) values.Add(mine);
        string Text(string v)
        {
            if (v.Length == 0) return card == null ? Loc.T("Any") : Loc.T("None");
            if (!Present(v)) return MeterLabel(v) + " " + Loc.T("(not present)");
            int holder = MeterHolder(v, card);
            return holder > 0 ? MeterLabel(v) + " · " + Loc.F("Card {0}", holder) : MeterLabel(v);
        }

        // The warning: hidden until a meter another card has is clicked.
        var warnText = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        warnText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var move = new Button { Content = Loc.T("Move it here"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(14, 6, 14, 7) };
        var cancel = new Button { Content = Loc.T("Cancel"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0), Padding = new Thickness(14, 6, 14, 7) };
        var pills = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        pills.Children.Add(move);
        pills.Children.Add(cancel);
        DockPanel.SetDock(pills, Dock.Bottom);
        var warn = new DockPanel { Margin = new Thickness(0, 6, 0, 2), Visibility = Visibility.Collapsed };
        warn.Children.Add(pills);
        warn.Children.Add(warnText);
        string pending = "";

        var chips = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        string group = Guid.NewGuid().ToString();
        var buttons = new List<(RadioButton Button, string Value)>();
        void Update()
        {
            string now = Mine();
            foreach (var (rb, v) in buttons)
            {
                string text = Text(v);
                if (!Equals(rb.Content, text)) rb.Content = text;
                // A meter another card has is never greyed out: its click asks first, and says why when it cannot move.
                rb.IsEnabled = SameId(now, v) || MeterHolder(v, card) > 0 || Set(v, apply: false);
                bool on = SameId(now, v);
                if (rb.IsChecked != on) rb.IsChecked = on;
            }
            if (warn.Visibility == Visibility.Visible && MeterHolder(pending, card) == 0) warn.Visibility = Visibility.Collapsed; // no longer another card's
            ShowValue();
        }
        foreach (string each in values)
        {
            string v = each;
            var rb = new RadioButton { Content = Text(v), GroupName = group, Style = Res("Segment"), IsChecked = SameId(Mine(), v) };
            rb.Click += (_, _) =>
            {
                warn.Visibility = Visibility.Collapsed;
                int holder = MeterHolder(v, card);
                if (holder > 0 && !SameId(Mine(), v))
                {
                    // Nothing changes yet: the choice so far stays checked, and the warning asks.
                    pending = v;
                    string? effect = Effect(v, holder);
                    warnText.Text = effect == null ? Refused(v, holder)
                        : Loc.F("{0} is on {1}. Move it here?", MeterLabel(v), HolderTitle(holder, gpus)) + " " + effect;
                    move.Visibility = effect != null ? Visibility.Visible : Visibility.Collapsed;
                    warn.Visibility = Visibility.Visible;
                    Update();
                    return;
                }
                if (!SameId(Mine(), v) && Set(v, apply: true)) Changed();
                rebuild();
            };
            buttons.Add((rb, v));
            chips.Children.Add(rb);
        }
        move.Click += (_, _) =>
        {
            if (Set(pending, apply: true)) Changed();
            rebuild();
        };
        cancel.Click += (_, _) => warn.Visibility = Visibility.Collapsed;
        body.Children.Add(chips);
        body.Children.Add(warn);
        if (card == null) CardNote(body, Loc.T("Listed by USB ID: another board that shares it can appear here."));
        Update();
        return Update;
    }

    /// <summary>
    /// Card 1: the settings' own GPU and meter ("Any" = whichever meter no other card has). No name, no Remove, and no
    /// "Show widget": its widget is shown and hidden as always. Rows: GPU, WireView, then (with other cards) "Copy look from".
    /// </summary>
    private Border FirstCardEditor(Action rebuild, List<Action> updates, IReadOnlyList<Gpu.GpuInfo> gpus, IReadOnlyList<Platform.UsbSerialPort> meters)
    {
        var (border, body, head, title) = CardBox();
        string Title() => CardTitle(1, "", MainGpuOf(gpus), _s.WireViewSerial, gpus);
        title.Text = Title();
        head.Children.Add(title);

        Action gpuUpdate = GpuRow(body, null, rebuild, gpus);
        Action meterUpdate = MeterRows(body, null, rebuild, gpus, meters);
        Action showUpdate = () => { };
        if (_s.ExtraCards.Count > 0 || (HasMsiPsu && _s.MsiPsu.CanMonitor))
        {
            CardDivider(body);
            // Card 1's widget alone: the other cards' widgets stay. A view chosen under "Show as" switches it back on.
            // At least one widget is always on: while no other card shows one, this is on and cannot be switched off.
            var (showText, showNote) = CardText(Loc.T("Show widget"), "");
            var show = Switch(_s.MainWidgetShows, showText);
            show.Margin = new Thickness(0, 10, 0, 0);
            show.Click += (_, _) => { _s.MainWidgetShown = show.IsChecked == true; Changed(); };
            body.Children.Add(show);
            showUpdate = () =>
            {
                bool only = !_s.ExtraCards.Any(c => c.Shows) && !_s.PsuWidgetAvailable;
                bool on = _s.MainWidgetShows;
                if (show.IsChecked != on) show.IsChecked = on;
                if (show.IsEnabled == only) show.IsEnabled = !only;
                string note = only
                    ? Loc.T("Turn on another card's widget first.")
                    : Loc.T("Card 1's floating widget, window or full screen. Choosing a view under \"Show as\" in the menu turns it back on.");
                if (showNote.Text != note) showNote.Text = note;
            };
            showUpdate();
            CopyLookRow(body, null, gpus);
        }

        updates.Add(() => { gpuUpdate(); meterUpdate(); title.Text = Title(); showUpdate(); });
        return border;
    }

    /// <summary>Another card. Rows: GPU, WireView, a line, then Name, Show widget and "Copy look from".</summary>
    private Border CardEditor(CardSettings card, Action rebuild, List<Action> updates, IReadOnlyList<Gpu.GpuInfo> gpus,
        IReadOnlyList<Platform.UsbSerialPort> meters)
    {
        var (border, body, head, title) = CardBox();
        title.Text = CardTitle(card, gpus);
        Action? commit = null;

        var remove = new Button { Content = Loc.T("Remove"), Style = Res("PillButton"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 7) };
        remove.Click += (_, _) =>
        {
            if (commit != null) _pendingCommits.Remove(commit);
            _s.ExtraCards.Remove(card);
            Changed();
            ShowPage(_current); // the card is gone: card 1's page, or "Panels" when it was the last one
        };
        DockPanel.SetDock(remove, Dock.Right);
        // Only a card whose GPU is not in this PC (it has none, or its saved one is not listed) can be removed: one
        // whose GPU is there stays, and "Show widget" below is how its widget is hidden.
        if (card.GpuId.Length == 0 || gpus.All(g => !SameId(g.Uuid, card.GpuId))) head.Children.Add(remove);
        head.Children.Add(title);

        // What the card is, first.
        Action gpuUpdate = GpuRow(body, card, rebuild, gpus);
        Action meterUpdate = MeterRows(body, card, rebuild, gpus, meters);
        CardDivider(body);

        // Its name: empty, the box shows what the card is called without one.
        var name = new TextBox { Text = card.Name, Style = Res("Field"), Width = 160, MaxLength = CardSettings.MaxNameLength };
        var hint = new TextBlock { FontSize = 12, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, TextTrimming = TextTrimming.CharacterEllipsis };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        void ShowHint()
        {
            // The label the title uses for a card without a name: its GPU, else its meter.
            hint.Text = DefaultLabel(card.GpuId, card.WireViewSerial, gpus);
            hint.Visibility = name.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        name.TextChanged += (_, _) => ShowHint();
        ShowHint();
        void CommitName()
        {
            string text = name.Text.Trim();
            if (text == card.Name) return;
            card.Name = text;
            title.Text = CardTitle(card, gpus);
            Changed(); // the page's title and the navigation follow (SyncFromSettings)
        }
        name.LostFocus += (_, _) => CommitName();
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) CommitName(); };
        commit = CommitName;
        _pendingCommits.Add(commit);
        CardRow(body, Loc.T("Name"), Loc.T("Shown in Settings, alerts and the tray menu"), new Grid { Children = { name, hint } });

        // Its own widget: on by default with a meter (Shows); a click sets the choice for good.
        var show = Switch(card.Shows, CardText(Loc.T("Show widget"), Loc.T("Its own floating widget, placed and expanded on its own.")).Text);
        show.Margin = new Thickness(0, 10, 0, 0);
        show.Click += (_, _) => { card.Show = show.IsChecked == true; Changed(); };
        body.Children.Add(show);
        CopyLookRow(body, card, gpus);

        updates.Add(() =>
        {
            gpuUpdate();
            meterUpdate();
            title.Text = CardTitle(card, gpus);
            ShowHint();
            if (show.IsChecked != card.Shows) show.IsChecked = card.Shows;
        });
        return border;
    }

    private void BuildThemePage()
    {
        Header(Loc.T("Theme"), Loc.T("Pick a preset, or change any colour to make it your own."));

        var cards = new WrapPanel();
        foreach (var (name, colors) in Theme.Presets)
            cards.Children.Add(ThemeCard(name, colors));
        cards.Children.Add(ThemeCard(Theme.Custom, _s.CustomColors));
        Page.Children.Add(cards);

        Header(Loc.T("Colours"), _s.ThemeName == Theme.Custom ? null : Loc.F("Editing a colour switches from “{0}” to Custom.", _s.ThemeName));
        var current = Theme.Resolve(_s);
        foreach (var (label, get, set) in ThemeColors.Fields)
            ColorRow(Loc.T(label), get(current), hex =>
            {
                if (_s.ThemeName != Theme.Custom)
                {
                    _s.CustomColors = Theme.Resolve(_s);
                    _s.ThemeName = Theme.Custom;
                }
                set(_s.CustomColors, hex);
                Changed();
                ShowPage("Theme");
            });
    }

    private void BuildAlertsPage()
    {
        Header(Loc.T("When the device reports a fault"),
            Loc.T("Alerts run until you press Acknowledge on the widget (or in the tray menu), or the fault clears. A different new fault alerts again."));
        Toggle(Loc.T("Flash the screen"), Loc.T("Pulsing red frame and banner on every monitor (click-through)"), () => _s.FlashScreen, v => _s.FlashScreen = v);
        Toggle(Loc.T("Flash the widget"), Loc.T("Widget pulses red and shows the fault banner"), () => _s.FlashWidget, v => _s.FlashWidget = v);
        Toggle(Loc.T("Sound alarm"), Loc.T("Looping two-tone alarm"), () => _s.SoundAlarm, v => _s.SoundAlarm = v);
        Segmented(Loc.T("Alarm volume"), new[] { (Loc.T("Low"), 30), (Loc.T("Medium"), 60), (Loc.T("High"), 100) }, () => _s.AlarmVolume, v => _s.AlarmVolume = v);
        Toggle(Loc.T("Windows notification"), Loc.T("Toast from the tray icon naming the fault"), () => _s.Notify, v => _s.Notify = v);
        Toggle(Loc.T("Bring widget to front"), Loc.T("Show the widget if hidden and raise it above other windows"), () => _s.BringToFront, v => _s.BringToFront = v);

        var test = new Button { Content = Loc.T("Test alert (5 s)"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 6, 14, 7) };
        test.Click += (_, _) => _host.TestAlert();
        Page.Children.Add(test);
        Note(Loc.T("Uses your current settings. Nothing is sent to the device."));

        BuildCustomAlerts();
        BuildPsuRules(shutdown: false);
    }

    /// <summary>The user's own alerts: a card for each, added at the bottom and removed in place so the page stays where it is.</summary>
    private void BuildCustomAlerts()
    {
        Header(Loc.T("Custom alerts"),
            Loc.T("Your own limits. An alert starts when a reading stays at or beyond its limit, and flashes, sounds and notifies like a fault."));
        var list = new StackPanel();
        Page.Children.Add(list);
        var add = new Button { Content = Loc.T("Add alert"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 6, 14, 7) };
        void Refresh() => add.IsEnabled = _s.CustomAlerts.Count < AlertRule.MaxRules;
        foreach (var rule in _s.CustomAlerts) list.Children.Add(AlertCard(rule, list, Refresh));
        add.Click += (_, _) =>
        {
            if (_s.CustomAlerts.Count >= AlertRule.MaxRules) return;
            var rule = new AlertRule();
            _s.CustomAlerts.Add(rule);
            list.Children.Add(AlertCard(rule, list, Refresh));
            Refresh();
            Changed();
        };
        Page.Children.Add(add);
        Refresh();
        Note(Loc.T("Checked while the widget is running. A probe that is not plugged in never raises an alert."));
    }

    private Border AlertCard(AlertRule rule, Panel list, Action refresh,
        List<AlertRule>? source = null, AlertReading[]? choices = null, double minimumSeconds = 0)
    {
        source ??= _s.CustomAlerts;
        var title = new TextBlock { Text = rule.Describe(), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var details = new StackPanel { Opacity = rule.Enabled ? 1 : 0.45 };
        var body = new StackPanel();
        var card = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 10, 0, 0), Child = body };
        card.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        void Update()
        {
            title.Text = rule.Describe();
            Changed();
        }

        var enabled = Switch(rule.Enabled, title);
        enabled.Click += (_, _) =>
        {
            rule.Enabled = enabled.IsChecked == true;
            details.Opacity = rule.Enabled ? 1 : 0.45;
            Changed();
        };
        var remove = new Button { Content = Loc.T("Remove"), Style = Res("PillButton"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 7) };
        remove.Click += (_, _) =>
        {
            source.Remove(rule);
            list.Children.Remove(card);
            refresh();
            Changed();
        };
        DockPanel.SetDock(remove, Dock.Right);
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        head.Children.Add(remove);
        head.Children.Add(enabled);
        body.Children.Add(head);
        body.Children.Add(details);

        var name = new TextBox { Text = rule.Name, Style = Res("Field"), Width = 230, MaxLength = AlertRule.MaxNameLength };
        void CommitName()
        {
            string text = name.Text.Trim();
            if (text == rule.Name) return;
            rule.Name = text;
            Update();
        }
        name.LostFocus += (_, _) => CommitName();
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) CommitName(); };
        _pendingCommits.Add(CommitName);
        details.Children.Add(Sentence(Loc.T("Name (optional)"), name));

        // The limit's row is built again for another reading: its unit and range change.
        var limit = new StackPanel();
        void BuildLimit()
        {
            limit.Children.Clear();
            if (AlertReading.Find(rule.Reading) is not { } reading) return;
            string direction = Guid.NewGuid().ToString();
            var above = new RadioButton { Content = Loc.T("at or above"), GroupName = direction, Style = Res("Segment"), IsChecked = !rule.Below };
            var below = new RadioButton { Content = Loc.T("at or below"), GroupName = direction, Style = Res("Segment"), IsChecked = rule.Below };
            above.Click += (_, _) => { rule.Below = false; Update(); };
            below.Click += (_, _) => { rule.Below = true; Update(); };
            limit.Children.Add(Sentence(above, below,
                Number(rule.Value, reading.Min, reading.Max, v => { rule.Value = v; title.Text = rule.Describe(); }, reading.Format),
                reading.Unit, Loc.T("for"),
                Number(rule.Seconds, minimumSeconds, AlertRule.MaxSeconds, v => rule.Seconds = v, "0.#"), "s"));
            if (reading.Gpu) RuleNote(limit, Loc.T("NVIDIA only."));
        }

        var readings = new WrapPanel { Margin = new Thickness(0, 6, 0, 4) };
        string group = Guid.NewGuid().ToString();
        foreach (var reading in choices ?? AlertReading.All)
        {
            var rb = new RadioButton { Content = reading.Label, GroupName = group, Style = Res("Segment"), IsChecked = rule.Reading == reading.Key };
            rb.Click += (_, _) =>
            {
                if (rule.Reading == reading.Key) return;
                rule.SetReading(reading.Key);
                BuildLimit();
                Update();
            };
            readings.Children.Add(rb);
        }
        details.Children.Add(readings);
        details.Children.Add(limit);
        BuildLimit();
        return card;
    }

    private void BuildLoggingPage()
    {
        Header(Loc.T("CSV logging"),
            Loc.T("Writes one file per day (wireview_yyyy-MM-dd.csv) with every wire's volts, amps and watts, all temperatures, the fault registers and GPU stats."));
        Toggle(Loc.T("Log data"), null, () => _s.LogEnabled, v => _s.LogEnabled = v);
        Segmented(Loc.T("Interval"), new[] { (Loc.T("Every sample"), 0), (Loc.F("{0} s", 5), 5), (Loc.F("{0} s", 10), 10), (Loc.F("{0} min", 1), 60) },
            () => _s.LogIntervalSeconds, v => _s.LogIntervalSeconds = v);

        Label(Loc.T("Folder"));
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var box = new TextBox { Text = _s.LogFolder, Style = Res("Field") };
        box.LostFocus += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(box.Text) && box.Text != _s.LogFolder) { _s.LogFolder = box.Text.Trim(); Changed(); }
        };
        var browse = new Button { Content = Loc.T("Browse…"), Style = Res("PillButton"), Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            using var dlg = new Forms.FolderBrowserDialog { SelectedPath = _s.LogFolder, UseDescriptionForTitle = true, Description = Loc.T("Log folder") };
            if (dlg.ShowDialog() == Forms.DialogResult.OK) { _s.LogFolder = dlg.SelectedPath; box.Text = dlg.SelectedPath; Changed(); }
        };
        var open = new Button { Content = Loc.T("Open"), Style = Res("PillButton"), Margin = new Thickness(6, 0, 0, 0) };
        open.Click += (_, _) => OpenFolder(_s.LogFolder);
        Grid.SetColumn(browse, 1);
        Grid.SetColumn(open, 2);
        row.Children.Add(box);
        row.Children.Add(browse);
        row.Children.Add(open);
        Page.Children.Add(row);
        Note(_host.LogStatus);
    }

    private void BuildShutdownPage()
    {
        var c = _s.Shutdown;
        Header(Loc.T("Automatic PC shutdown"),
            Loc.T("Forces Windows to shut down (open apps are closed without saving) when a rule below holds for its duration.") + " " +
            Loc.F("Every rule also needs at least {0} s and {1} readings in a row, so one bad reading can't trigger it, and time the PC spends asleep never counts.",
                ShutdownMonitor.MinGrace.TotalSeconds.ToString("0"), ShutdownMonitor.MinConsecutive));
        Toggle(Loc.T("Armed"), Loc.T("Master switch, also in the tray menu. The widget shows ARMED while it's on."), () => c.Enabled, v => c.Enabled = v);
        Segmented(Loc.T("Before shutting down"),
            new[] { (Loc.T("Immediately"), 0), (Loc.F("{0} s countdown", 10), 10), (Loc.F("{0} s countdown", 30), 30), (Loc.F("{0} s countdown", 60), 60) },
            () => c.CountdownSeconds, v => c.CountdownSeconds = v);
        Note(Loc.T("A countdown shows a full-size Cancel button. While a rule is still timing, the widget shows an amber “PC shuts down in…” banner with Cancel, and you get a Windows notification."));

        // Temperature
        var temp = RuleCard(Loc.T("Temperature"), () => c.TempRule, v => c.TempRule = v);
        var sensors = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        string group = Guid.NewGuid().ToString();
        for (int i = 0; i < ShutdownSettings.SensorKeys.Length; i++)
        {
            int idx = i;
            var rb = new RadioButton { Content = ShutdownSettings.SensorName(i), GroupName = group, Style = Res("Segment"), IsChecked = c.TempSensor == i };
            rb.Click += (_, _) => { c.TempSensor = idx; Changed(); };
            sensors.Children.Add(rb);
        }
        temp.Children.Add(sensors);
        temp.Children.Add(Sentence(Loc.T("at or above"), Number(c.TempAboveC, -20, 150, v => c.TempAboveC = v), Loc.T("°C for"), Minutes(() => c.TempMinutes, v => c.TempMinutes = v), Loc.T("min")));

        // Wires
        var wires = RuleCard(Loc.T("Wire current"), () => c.WireRule, v => c.WireRule = v);
        wires.Children.Add(Sentence(Number(c.WireCount, 1, 6, v => c.WireCount = (int)Math.Round(v), "0", 34), Loc.T("or more wires ≥"),
            Number(c.WireAboveA, 0.5, 30, v => c.WireAboveA = v), Loc.T("A for"), Minutes(() => c.WireMinutes, v => c.WireMinutes = v), Loc.T("min")));
        RuleNote(wires, Loc.T("Each 12V-2x6 pin is rated 9.2 A."));

        // Device faults
        var faults = RuleCard(Loc.T("Device fault"), () => c.FaultRule, v => c.FaultRule = v);
        var chips = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        foreach (var f in Enum.GetValues<Device.Fault>())
        {
            ushort bit = (ushort)(1 << (int)f);
            var chip = new System.Windows.Controls.Primitives.ToggleButton
            {
                Content = Device.SensorSnapshot.Describe(f),
                Style = Res("Segment"),
                IsChecked = (c.FaultMask & bit) != 0,
            };
            chip.Click += (_, _) =>
            {
                c.FaultMask = chip.IsChecked == true ? (ushort)(c.FaultMask | bit) : (ushort)(c.FaultMask & ~bit);
                Changed();
            };
            chips.Children.Add(chip);
        }
        faults.Children.Add(chips);
        faults.Children.Add(Sentence(Loc.T("Any selected fault active for"), Minutes(() => c.FaultMinutes, v => c.FaultMinutes = v), Loc.T("min")));
        RuleNote(faults, Loc.T("Only active faults count, not ones latched in the device log."));

        // Total power
        var power = RuleCard(Loc.T("Total power"), () => c.PowerRule, v => c.PowerRule = v);
        power.Children.Add(Sentence(Loc.T("at or above"), Number(c.PowerAboveW, 10, 2000, v => c.PowerAboveW = v, "0"), Loc.T("W for"),
            Minutes(() => c.PowerMinutes, v => c.PowerMinutes = v), Loc.T("min")));

        // GPU temperature (NVIDIA)
        var gpu = RuleCard(Loc.T("GPU temperature"), () => c.GpuTempRule, v => c.GpuTempRule = v);
        gpu.Children.Add(Sentence(Loc.T("at or above"), Number(c.GpuTempAboveC, 40, 120, v => c.GpuTempAboveC = v, "0"), Loc.T("°C for"),
            Minutes(() => c.GpuTempMinutes, v => c.GpuTempMinutes = v), Loc.T("min")));
        RuleNote(gpu, Loc.T("NVIDIA only. The driver throttles the GPU itself near 90 °C; this is a last resort above that."));

        BuildPsuRules(shutdown: true);

        var test = new Button { Content = Loc.T("Dry run test"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(14, 6, 14, 7) };
        test.Click += (_, _) => _host.TestShutdown();
        Page.Children.Add(test);
        Note(Loc.T("Shows what would happen without shutting down.") + " " +
             Loc.F("Durations accept decimals (0.5 = 30 s); anything under {0} s is raised to {0} s. A dip below the threshold shorter than {1} s doesn't reset a timer; a device that stops reporting does.",
                 ShutdownMonitor.MinGrace.TotalSeconds.ToString("0"), ShutdownMonitor.ClearGrace.TotalSeconds.ToString("0")) + " " +
             Loc.F("Every countdown, cancel and shutdown is written to {0}.", PcShutdown.LogFile(_s.LogFolder)));
    }

    private void BuildWindowPage()
    {
        BuildMsiPsuEntry();
        Header(Loc.T("Show as"), null);
        Segmented(Loc.T("View"), new[] { (Loc.T("Floating widget"), Ui.ViewModes.Widget), (Loc.T("Window"), Ui.ViewModes.Window), (Loc.T("Full screen"), Ui.ViewModes.FullScreen) },
            () => _s.View, v => _host.SetView(v, _s.FullScreenMonitor));
        var monitors = Forms.Screen.AllScreens;
        if (monitors.Length > 1)
        {
            var options = new List<(string, string)> { (Loc.T("Where it is"), "") };
            for (int i = 0; i < monitors.Length; i++)
            {
                var sc = monitors[i];
                options.Add(($"{i + 1}: {sc.Bounds.Width}×{sc.Bounds.Height}" + (sc.Primary ? " (" + Loc.T("primary") + ")" : ""), sc.DeviceName));
            }
            // A screen that was chosen and is unplugged right now stays in the list, so opening this page doesn't lose it.
            if (_s.FullScreenMonitor.Length > 0 && options.All(o => o.Item2 != _s.FullScreenMonitor)) options.Add((_s.FullScreenMonitor, _s.FullScreenMonitor));
            Segmented(Loc.T("Full screen on"), options.ToArray(), () => _s.FullScreenMonitor, v => _s.FullScreenMonitor = v);
        }
        TextSizeRow(Loc.T("Text size in a window or full screen"), () => _s.WindowTextScale, v => _s.WindowTextScale = v,
            Loc.T("There the panels are scaled to fill the space, and 100 % is the largest at which they fit as designed. Smaller draws everything smaller. Larger takes room from the bars and the gaps where the width of the screen is the limit; where the height is, show fewer panels instead."), WindowTextStatus);
        Note(Loc.T("Window is an ordinary window: resize it, maximize it or snap it to a side of the screen, and the panels rearrange and scale to fit. Full screen fills one screen, for a sensor panel or a spare monitor. F11 switches full screen on and off and Esc leaves it. Panels and Layout choose what is shown.") + " " +
             Loc.T("Lock (click-through) applies to the floating widget only."));

        if (_cardsMode)
        {
            // The FPS counter is on every card's widget: with a page per card, its choices are here.
            Header(Loc.T("Top bar"), Loc.T("Shown in both views when an NVIDIA GPU is present."));
            FpsRows();
        }

        Header(Loc.T("Window"), null);
        void HotkeyAndLock()
        {
            HotkeyRow();
            Toggle(Loc.T("Lock (click-through)"), Loc.T("Clicks pass through the widget. Unlock from the tray menu."),
                () => _s.ClickThrough, v => _s.ClickThrough = v);
        }
        // Every widget, whichever card's: held back while a fullscreen program is in front (TopmostKeeper).
        void HideInGames() => Toggle(Loc.T("Hide in fullscreen games"), Loc.T("For games that return to the desktop when the widget appears. The in-game overlay still shows."),
            () => _s.HideInFullscreen, v => _s.HideInFullscreen = v);
        // With several cards, each card's page has its widget's choices (on top, opacity, text size, ...).
        if (_cardsMode) { HideInGames(); HotkeyAndLock(); }
        else WidgetRows(_s, first: true, afterTopmost: () => { HideInGames(); HotkeyAndLock(); });
        Segmented(Loc.T("Refresh rate"), new[] { (Loc.F("{0} s", 0.5.ToString(CultureInfo.CurrentCulture)), 500), (Loc.F("{0} s", 1), 1000), (Loc.F("{0} s", 2), 2000) },
            () => _s.PollMs, v => _s.PollMs = v);

        var startup = new CheckBox { Style = Res("Switch"), IsChecked = _host.StartupEnabled, Content = Labelled(Loc.T("Start with Windows"), null) };
        startup.Click += (_, _) => { _host.StartupEnabled = startup.IsChecked == true; startup.IsChecked = _host.StartupEnabled; };
        Page.Children.Add(startup);

        OverlaySection();

        Header(Loc.T("Background monitoring"), null);
        bool installed = _host.ServiceInstalled;
        var svc = new CheckBox
        {
            Style = Res("Switch"),
            IsChecked = installed,
            Content = Labelled(Loc.T("Run before anyone signs in (Windows service)"),
                Loc.T("Needed for the FPS counter. Keeps CSV logging and the auto-shutdown rules running from boot, with nobody signed in. Turning this on or off asks for administrator approval.")),
        };
        svc.Click += (_, _) =>
        {
            bool want = svc.IsChecked == true;
            _serviceChangeFailed = !_host.SetServiceInstalled(want);
            ShowPage("Window");
        };
        Page.Children.Add(svc);
        Note(installed
            ? (_host.ServiceRunning ? Loc.T("Service installed and running.") : Loc.T("Service installed but not running."))
            : Loc.T("Service not installed."));
        if (_serviceChangeFailed)
        {
            _serviceChangeFailed = false;
            Note(Loc.T("The change was not applied: administrator approval was declined or the command failed."));
        }
        Note(Loc.T("The service follows the settings above (rules, logging, refresh rate) and picks up changes within a few seconds. While it runs, it is the one that shuts the PC down; the widget shows the countdown and can still cancel."));

        Toggle(Loc.T("Check for updates at startup"), Loc.T("Asks api.github.com for the latest release once per launch; nothing about this PC is sent."),
            () => _s.CheckUpdates, v => _s.CheckUpdates = v);

        Header(Loc.T("Language"), null);
        var languages = new List<(string, string)> { (Loc.T("System"), Loc.Auto) };
        languages.AddRange(Loc.Languages.Select(l => (l.Name, l.Code)));
        Segmented(Loc.T("Language"), languages.ToArray(), () => _s.Language, v => _s.Language = v);

        Header(Loc.T("Device access"), null);
        Note(Loc.T("The widget only identifies the device and reads its sensors; it never changes device settings or touches firmware. The one exception is clearing faults, which stays off unless you allow it below.") + " " +
             Loc.T("It shares the port with the official WireView app."));

        // Clearing faults is the only request that changes anything on the device: it needs the risk accepted first.
        Note(Loc.T("Clearing sends the device a command that erases its active and logged faults and redraws its screen. A fault is the device telling you something was wrong with the cable or connector, and that record is gone once it is cleared, so check the cause first. AmpTray is unofficial software that Thermal Grizzly has not tested or endorsed: you send this command at your own risk."), bottom: 8);
        Note(Loc.T("While a fault that the device itself is set to power the PC off for is active, Clear sends nothing, so it cannot hold off the device's own shutdown. To know which faults those are, it reads the device's settings each time you press it."), bottom: 8);
        var accept = Switch(_s.ClearFaultsRiskAccepted, Labelled(Loc.T("I understand and accept this risk"), null));
        var allow = Switch(_s.CanClearFaults, Labelled(Loc.T("Allow clearing device faults"),
            Loc.T("Shows Clear in the Faults panel and in the tray menu while the device reports a fault.")));
        allow.IsEnabled = _s.ClearFaultsRiskAccepted;
        accept.Click += (_, _) =>
        {
            _s.ClearFaultsRiskAccepted = accept.IsChecked == true;
            // Taking the acceptance back also switches clearing off.
            if (!_s.ClearFaultsRiskAccepted) { _s.AllowClearFaults = false; allow.IsChecked = false; }
            allow.IsEnabled = _s.ClearFaultsRiskAccepted;
            Changed();
        };
        allow.Click += (_, _) => { _s.AllowClearFaults = allow.IsChecked == true; Changed(); };
        Page.Children.Add(accept);
        Page.Children.Add(allow);
    }

    /// <summary>
    /// The in-game overlay through RivaTuner Statistics Server (Beta): what it is, whether RivaTuner is there (looked up
    /// again every 2 s while the page is shown), the switch, and what to show while it is on. While it is on it can be
    /// drawn by AmpTray's own overlay window instead (experimental): then that window's status takes RivaTuner's place.
    /// </summary>
    private void OverlaySection()
    {
        Header(Loc.T("In-game overlay"), null, badge: Loc.T("Beta"));
        Note(Loc.T("Shows AmpTray's readings, alerts and the shutdown countdown inside games, also in exclusive fullscreen, through RivaTuner Statistics Server (RTSS). AmpTray does not include RTSS."), bottom: 6);

        var status = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var action = new Button { Style = Res("PillButton"), Padding = new Thickness(14, 6, 14, 7), VerticalAlignment = VerticalAlignment.Center };
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 4), MinHeight = 30, LastChildFill = true };
        DockPanel.SetDock(action, Dock.Right);
        row.Children.Add(action);
        row.Children.Add(status);
        Page.Children.Add(row);
        var hint = new TextBlock { Text = Loc.T("or run: winget install Guru3D.RTSS"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Page.Children.Add(hint);

        // AmpTray's own overlay window: what it is doing, in the place and look of RivaTuner's line.
        var windowStatus = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 2) };
        bool InWindow() => _s.OverlayEnabled && _s.OverlayMode == Settings.OverlayModeWindow;

        bool installed = false;
        void Refresh()
        {
            if (InWindow())
            {
                row.Visibility = hint.Visibility = Visibility.Collapsed;
                var (window, error) = _host.OverlayWindowState;
                windowStatus.Text = window switch
                {
                    Platform.OverlayWindowState.Shown => Loc.T("Shown above games"),
                    Platform.OverlayWindowState.Waiting => Loc.T("Waiting for a fullscreen game"),
                    Platform.OverlayWindowState.NotAvailable => Loc.T("Not available: install AmpTray with the installer and tick the overlay option"),
                    Platform.OverlayWindowState.Failed => error,
                    _ => "",
                };
                return;
            }
            row.Visibility = Visibility.Visible;
            var state = _host.OverlayState;
            // The registry is read only while RivaTuner is not running.
            installed = state == Overlay.RtssState.NotRunning && Platform.RtssInstall.Find() != null;
            status.Text = state switch
            {
                Overlay.RtssState.NotRunning => installed ? Loc.T("RivaTuner is installed but not running") : Loc.T("RivaTuner was not found"),
                Overlay.RtssState.TooOld => Loc.T("RivaTuner is too old: version 2.0 or newer is needed"),
                Overlay.RtssState.NoSlot => Loc.T("RivaTuner is running, but other programs use all of its overlay slots"),
                _ => Loc.T("RivaTuner is running"),
            };
            bool missing = state == Overlay.RtssState.NotRunning;
            action.Content = installed ? Loc.T("Start RivaTuner") : Loc.T("Get RivaTuner");
            action.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
            hint.Visibility = missing && !installed ? Visibility.Visible : Visibility.Collapsed;
        }
        action.Click += (_, _) =>
        {
            if (installed) Platform.RtssInstall.Start();
            else Open(Platform.RtssInstall.DownloadUrl);
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        _leave.Add(timer.Stop);
        Refresh();

        int from = Page.Children.Count, choices = 0, windowFrom = 0, windowTo = 0;
        void ShowChoices()
        {
            // Everything after the switch: only while the overlay is on.
            for (int i = from + 1; i < from + 1 + choices; i++)
                Page.Children[i].Visibility = _s.OverlayEnabled && (i < windowFrom || i >= windowTo || InWindow()) ? Visibility.Visible : Visibility.Collapsed;
            Refresh();
        }
        Toggle(Loc.T("Show in games"), Loc.T("Alerts and the shutdown countdown are always shown while this is on."),
            () => _s.OverlayEnabled, v => { _s.OverlayEnabled = v; ShowChoices(); });
        Segmented(Loc.T("Draw with"), new[] { (Loc.T("RivaTuner"), Settings.OverlayModeRtss), (Loc.T("AmpTray window (experimental)"), Settings.OverlayModeWindow) },
            () => _s.OverlayMode, v => { _s.OverlayMode = v; ShowChoices(); });
        windowFrom = Page.Children.Count;
        Page.Children.Add(windowStatus);
        Note(Loc.T("Works in borderless and most fullscreen games. For true exclusive fullscreen use RivaTuner."));
        windowTo = Page.Children.Count;
        Segmented(Loc.T("Wire current"), new[] { (Loc.T("Highest"), Settings.OverlayWiresMax), (Loc.T("All six"), Settings.OverlayWiresAll) },
            () => _s.OverlayWires, v => _s.OverlayWires = v);
        Toggle(Loc.T("Hottest WireView temperature"), null, () => _s.OverlayTemp, v => _s.OverlayTemp = v);
        Toggle(Loc.T("GPU temperature"), null, () => _s.OverlayGpuTemp, v => _s.OverlayGpuTemp = v);
        choices = Page.Children.Count - from - 1;
        _syncs.Add(ShowChoices);
        ShowChoices();
    }

    // ===== Logs page =====
    // Filter choices survive leaving the page; the readers and timer live only while it is shown.
    private static LogLevel _logMinLevel = LogLevel.Info;
    private static string _logSource = "";
    private static string _logText = "";
    private static bool _logIncludeService = true;
    private const int MaxLogRows = 3000;

    private readonly List<LogEvent> _logEvents = new();
    private EventLogReader? _widgetLog, _serviceLog;
    private DispatcherTimer? _logTimer;
    private ListBox? _logList;
    private ScrollViewer? _logScroll;
    private TextBlock? _logCount;
    private WrapPanel? _logSources;
    private bool _logAtBottom = true;
    private bool _logServiceClearFailed;
    private Action? _logWrittenHandler;

    private sealed class LogRow
    {
        public string Time { get; init; } = "";
        public string Level { get; init; } = "";
        public string Source { get; init; } = "";
        public string Message { get; init; } = "";
        public string Tip { get; init; } = "";
        public Brush LevelBrush { get; init; } = Brushes.Gray;
    }

    private void BuildLogsPage()
    {
        Header(Loc.T("Event log"), Loc.T("What the widget and the background service have been doing. New events appear at the bottom and the list follows them while you are scrolled to the end."));

        // Level and text filters on one row.
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = true };
        var levels = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        string group = Guid.NewGuid().ToString();
        foreach (var (text, level) in new[] { (Loc.T("All"), LogLevel.Debug), (Loc.T("Info"), LogLevel.Info), (Loc.T("Warnings"), LogLevel.Warning), (Loc.T("Errors"), LogLevel.Error) })
        {
            var rb = new RadioButton { Content = text, GroupName = group, Style = Res("Segment"), IsChecked = _logMinLevel == level };
            rb.Click += (_, _) => { _logMinLevel = level; RefreshLogList(); };
            levels.Children.Add(rb);
        }
        DockPanel.SetDock(levels, Dock.Left);
        row.Children.Add(levels);
        var search = new TextBox { Style = Res("Field"), Text = _logText, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MinWidth = 120, ToolTip = Loc.T("Search events") };
        search.TextChanged += (_, _) => { _logText = search.Text; RefreshLogList(); };
        row.Children.Add(search);
        Page.Children.Add(row);

        // Sources seen so far; rebuilt as new ones show up.
        _logSources = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        Page.Children.Add(_logSources);

        var service = new CheckBox { Style = Res("Switch"), IsChecked = _logIncludeService, Content = Labelled(Loc.T("Include service log"), null), Margin = new Thickness(0, 0, 0, 8) };
        service.Click += (_, _) => { _logIncludeService = service.IsChecked == true; _logServiceClearFailed = false; ReloadLogs(); };
        Page.Children.Add(service);

        // The list itself: virtualised rows, newest last.
        _logList = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ItemTemplate = LogRowTemplate(),
            ItemContainerStyle = LogItemStyle(),
            Height = LogListHeight(),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_logList, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(_logList, true);
        VirtualizingPanel.SetVirtualizationMode(_logList, VirtualizationMode.Recycling);
        // Subpixel text, as on the rest of the window (see WindowFrame in the XAML): the list's own scroll viewer drops the
        // page's hint, so it is given again here and on every row (LogItemStyle). All that is under the rows (nothing of
        // their own, the frame's faint tint) is painted on the window's opaque background.
        RenderOptions.SetClearTypeHint(_logList, ClearTypeHint.Enabled);
        _logList.Loaded += (_, _) =>
        {
            _logScroll = FindScrollViewer(_logList);
            if (_logScroll == null) return;
            _logScroll.ScrollChanged += OnLogScrolled;
            _logScroll.ScrollToEnd();
        };
        var frame = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(2), Child = _logList };
        frame.SetResourceReference(Border.BorderBrushProperty, "PanelBorderBrush");
        frame.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        Page.Children.Add(frame);
        PageScroll.SizeChanged += OnPageScrollSized;

        // Footer: count and the two actions.
        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var open = new Button { Content = Loc.T("Open log folder"), Style = Res("PillButton"), Padding = new Thickness(12, 4, 12, 5) };
        open.Click += (_, _) => Open(Settings.AppDataFolder);
        var clear = new Button { Content = Loc.T("Clear log"), Style = Res("PillButton"), Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        clear.Click += (_, _) =>
        {
            bool withService = _logIncludeService;
            bool serviceFailed = withService && !AmpTray.Logging.EventLog.TryDelete(AppLog.ServiceLogPath);
            AppLog.Current.Clear();
            AppLog.Info("app", "log-cleared", "Event log cleared from Settings", ("service log", withService ? (serviceFailed ? "not cleared" : "cleared") : "not shown"));
            _logServiceClearFailed = serviceFailed;
            ReloadLogs();
        };
        buttons.Children.Add(open);
        buttons.Children.Add(clear);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        _logCount = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _logCount.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        footer.Children.Add(_logCount);
        Page.Children.Add(footer);

        ReloadLogs();
        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _logTimer.Tick += (_, _) => PollLogs();
        _logTimer.Start();
        _logWrittenHandler = () => Dispatcher.BeginInvoke(new Action(() => PollLogs()));
        AppLog.Current.Written += _logWrittenHandler;
    }

    private void LeaveLogsPage()
    {
        if (_logTimer == null && _logList == null) return;
        _logTimer?.Stop();
        _logTimer = null;
        if (_logWrittenHandler != null) AppLog.Current.Written -= _logWrittenHandler;
        _logWrittenHandler = null;
        if (_logScroll != null) _logScroll.ScrollChanged -= OnLogScrolled;
        PageScroll.SizeChanged -= OnPageScrollSized;
        _logScroll = null;
        _logList = null;
        _logCount = null;
        _logSources = null;
        _widgetLog = null;
        _serviceLog = null;
        _logEvents.Clear();
        _logAtBottom = true;
        _logServiceClearFailed = false;
    }

    private double LogListHeight() => Math.Max(220, PageScroll.ViewportHeight - 236);

    private void OnPageScrollSized(object sender, SizeChangedEventArgs e)
    {
        if (_logList != null) _logList.Height = LogListHeight();
    }

    /// <summary>User scrolling decides whether the list keeps following new events; growth of the list does not.</summary>
    private void OnLogScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) return;
        var sv = (ScrollViewer)sender;
        _logAtBottom = sv.VerticalOffset + sv.ViewportHeight >= sv.ExtentHeight - 0.5;
    }

    private void ReloadLogs()
    {
        _widgetLog = new EventLogReader(AppLog.WidgetLogPath);
        _serviceLog = _logIncludeService ? new EventLogReader(AppLog.ServiceLogPath) : null;
        _logEvents.Clear();
        _logAtBottom = true;
        PollLogs(force: true);
    }

    private void PollLogs(bool force = false)
    {
        if (_widgetLog == null || _logList == null) return;
        bool restart = _widgetLog.Poll(out var fromWidget);
        var fromService = new List<LogEvent>();
        if (_serviceLog != null && _serviceLog.Poll(out fromService)) restart = true;
        if (restart)
        {
            // A trimmed or cleared file: read both from the start again.
            _widgetLog = new EventLogReader(AppLog.WidgetLogPath);
            _widgetLog.Poll(out fromWidget);
            if (_serviceLog != null) { _serviceLog = new EventLogReader(AppLog.ServiceLogPath); _serviceLog.Poll(out fromService); }
            _logEvents.Clear();
        }
        if (!force && !restart && fromWidget.Count == 0 && fromService.Count == 0) return;
        _logEvents.AddRange(fromWidget);
        _logEvents.AddRange(fromService);
        if (fromService.Count > 0 || restart) _logEvents.Sort((a, b) => a.Time.CompareTo(b.Time));
        RefreshSources();
        RefreshLogList();
    }

    private void RefreshSources()
    {
        if (_logSources == null) return;
        var names = _logEvents.Select(e => e.Source).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        if (_logSources.Tag is int seen && seen == names.Count) return;
        _logSources.Tag = names.Count;
        _logSources.Children.Clear();
        string group = Guid.NewGuid().ToString();
        if (!string.IsNullOrEmpty(_logSource) && !names.Contains(_logSource, StringComparer.OrdinalIgnoreCase)) _logSource = "";
        foreach (var (text, value) in new[] { (Loc.T("All sources"), "") }.Concat(names.Select(n => (n, n))))
        {
            var rb = new RadioButton { Content = text, GroupName = group, Style = Res("Segment"), IsChecked = string.Equals(_logSource, value, StringComparison.OrdinalIgnoreCase) };
            rb.Click += (_, _) => { _logSource = value; RefreshLogList(); };
            _logSources.Children.Add(rb);
        }
    }

    private void RefreshLogList()
    {
        if (_logList == null || _logCount == null) return;
        var matching = _logEvents.Where(e => LogFilter.Matches(e, _logMinLevel, _logSource, _logText)).ToList();
        var shown = matching.Count > MaxLogRows ? matching.Skip(matching.Count - MaxLogRows).ToList() : matching;
        _logList.ItemsSource = shown.Select(ToRow).ToList();
        _logCount.Text = matching.Count == 0
            ? Loc.T("No events match the filter.")
            : Loc.F("{0} of {1} events", matching.Count, _logEvents.Count) + (shown.Count < matching.Count ? "  ·  " + Loc.F("Showing the newest {0}", shown.Count) : "");
        if (_logServiceClearFailed && _logIncludeService) _logCount.Text = Loc.T("The service log could not be cleared") + "  ·  " + _logCount.Text;
        if (_logAtBottom && _logScroll != null) _logScroll.ScrollToEnd();
        else if (_logAtBottom && shown.Count > 0) _logList.ScrollIntoView(_logList.Items[^1]);
    }

    private static LogRow ToRow(LogEvent e)
    {
        string level = e.Level switch { LogLevel.Error => "CritBrush", LogLevel.Warning => "WarnBrush", LogLevel.Info => "OkBrush", _ => "TextMuted" };
        string tip = e.Time.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + e.Level + "  " + e.Source + " / " + e.Event + Environment.NewLine + e.Message;
        if (e.Data != null)
            foreach (var (k, v) in e.Data) tip += Environment.NewLine + k + ": " + (v.Length > 600 ? v[..600] + "…" : v);
        return new LogRow
        {
            Time = e.Time.LocalDateTime.ToString("HH:mm:ss"),
            Level = Loc.T(e.Level switch { LogLevel.Error => "ERR", LogLevel.Warning => "WARN", LogLevel.Info => "INFO", _ => "DBG" }),
            Source = e.Source,
            Message = e.Message,
            Tip = tip,
            LevelBrush = Application.Current.Resources[level] as Brush ?? Brushes.Gray,
        };
    }

    private DataTemplate LogRowTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star) })
        {
            var col = new FrameworkElementFactory(typeof(ColumnDefinition));
            col.SetValue(ColumnDefinition.WidthProperty, width);
            grid.AppendChild(col);
        }

        var time = new FrameworkElementFactory(typeof(TextBlock));
        time.SetBinding(TextBlock.TextProperty, new Binding(nameof(LogRow.Time)));
        time.SetValue(TextBlock.FontSizeProperty, 11.0);
        time.SetValue(TextBlock.MarginProperty, new Thickness(2, 0, 10, 0));
        time.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        time.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        grid.AppendChild(time);

        var badge = new FrameworkElementFactory(typeof(Border));
        badge.SetValue(Grid.ColumnProperty, 1);
        badge.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        badge.SetValue(Border.PaddingProperty, new Thickness(5, 0, 5, 1));
        badge.SetValue(Border.MarginProperty, new Thickness(0, 0, 10, 0));
        badge.SetValue(Border.VerticalAlignmentProperty, VerticalAlignment.Center);
        badge.SetValue(Border.MinWidthProperty, 42.0);
        badge.SetBinding(Border.BackgroundProperty, new Binding(nameof(LogRow.LevelBrush)));
        var badgeText = new FrameworkElementFactory(typeof(TextBlock));
        badgeText.SetBinding(TextBlock.TextProperty, new Binding(nameof(LogRow.Level)));
        badgeText.SetValue(TextBlock.FontSizeProperty, 9.5);
        badgeText.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        badgeText.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, "PanelSolidBrush");
        badge.AppendChild(badgeText);
        grid.AppendChild(badge);

        var source = new FrameworkElementFactory(typeof(TextBlock));
        source.SetValue(Grid.ColumnProperty, 2);
        source.SetBinding(TextBlock.TextProperty, new Binding(nameof(LogRow.Source)));
        source.SetValue(TextBlock.FontSizeProperty, 11.0);
        source.SetValue(TextBlock.MinWidthProperty, 58.0);
        source.SetValue(TextBlock.MarginProperty, new Thickness(0, 0, 10, 0));
        source.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        source.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        grid.AppendChild(source);

        var message = new FrameworkElementFactory(typeof(TextBlock));
        message.SetValue(Grid.ColumnProperty, 3);
        message.SetBinding(TextBlock.TextProperty, new Binding(nameof(LogRow.Message)));
        message.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(LogRow.Tip)));
        message.SetValue(TextBlock.FontSizeProperty, 11.5);
        message.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        message.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        message.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        grid.AppendChild(message);

        return new DataTemplate { VisualTree = grid };
    }

    /// <summary>Rows are not selectable: no highlight, no focus rectangle, just padding.</summary>
    private static Style LogItemStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4, 2, 4, 2)));
        style.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        style.Setters.Add(new Setter(RenderOptions.ClearTypeHintProperty, ClearTypeHint.Enabled)); // inside the list's scroll viewer, where the hint has to be
        var template = new ControlTemplate(typeof(ListBoxItem));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetBinding(Border.PaddingProperty, new Binding("Padding") { RelativeSource = RelativeSource.TemplatedParent });
        border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        template.VisualTree = border;
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    /// <summary>
    /// A text box of this window (they all have the "Field" style) is on screen: its text is drawn by a view inside the
    /// box's own scroll viewer, which the window's subpixel-text hint (WindowFrame in the XAML) does not reach, and no
    /// markup can name that view. So the hint is put on everything inside the box, each time it loads. Safe: the box's
    /// faint tint is painted on the window's opaque background.
    /// </summary>
    private void OnFieldLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        box.ApplyTemplate();
        HintInside(box);

        static void HintInside(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                RenderOptions.SetClearTypeHint(child, ClearTypeHint.Enabled);
                HintInside(child);
            }
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found != null) return found;
        }
        return null;
    }

    private void BuildAboutPage()
    {
        // Identity card: icon, name, version chip and the one-line description.
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(0, 6, 0, 0) };
        card.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new Image { Width = 56, Height = 56, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top, Source = AppIcon(56) };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        grid.Children.Add(icon);

        var text = new StackPanel();
        Grid.SetColumn(text, 1);
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock { Text = "AmpTray", FontSize = 22, FontWeight = FontWeights.SemiBold, FontFamily = (FontFamily)FindResource("DisplayFont"), VerticalAlignment = VerticalAlignment.Center });
        var chip = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(10, 3, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        chip.SetResourceReference(Border.BackgroundProperty, "OkBrush");
        var chipText = new TextBlock { Text = Loc.F("Version {0}", UpdateChecker.CurrentDisplay), FontSize = 11, FontWeight = FontWeights.SemiBold };
        chipText.SetResourceReference(TextBlock.ForegroundProperty, "PanelSolidBrush");
        chip.Child = chipText;
        titleRow.Children.Add(chip);
        text.Children.Add(titleRow);
        var sub = new TextBlock { Text = Loc.T("for WireView Pro II"), FontSize = 12.5, Margin = new Thickness(0, 0, 0, 6) };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        text.Children.Add(sub);
        var desc = new TextBlock { Text = Loc.T("Unofficial desktop widget for the Thermal Grizzly WireView Pro II, with NVIDIA GPU stats. Read-only unless you explicitly allow clearing device faults."), FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        text.Children.Add(desc);
        var legal = new TextBlock { Text = Loc.T("Not affiliated with or endorsed by Thermal Grizzly or NVIDIA."), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        legal.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        text.Children.Add(legal);
        grid.Children.Add(text);
        card.Child = grid;
        Page.Children.Add(card);

        // Updates: one button, one status line that reflects the last manual check.
        Header(Loc.T("Updates"), null);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var check = new Button { Content = Loc.T("Check for updates"), Style = Res("PillButton"), Padding = new Thickness(14, 6, 14, 7), IsEnabled = !_checking };
        var download = new Button { Content = Loc.T("Open release page"), Style = Res("PillButton"), Padding = new Thickness(14, 6, 14, 7), Margin = new Thickness(8, 0, 0, 0), Visibility = Visibility.Collapsed };
        download.SetResourceReference(Button.BackgroundProperty, "OkBrush");
        download.SetResourceReference(Button.ForegroundProperty, "PanelSolidBrush");
        row.Children.Add(check);
        row.Children.Add(download);
        Page.Children.Add(row);
        var status = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 4) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Page.Children.Add(status);

        void Show()
        {
            download.Visibility = Visibility.Collapsed;
            status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            if (_checking) { status.Text = Loc.T("Checking…"); return; }
            if (_lastCheck == null) { status.Text = Loc.T("Compares this build with the latest release on GitHub. Nothing about this PC is sent.") + " " + Loc.T("Updates are never installed automatically; you download them from the release page yourself."); return; }
            string when = _lastCheckedAt is DateTime at ? "  ·  " + Loc.F("Checked at {0}", at.ToString("t", CultureInfo.CurrentCulture)) : "";
            if (!_lastCheck.Succeeded)
            {
                status.Text = Loc.T("Could not reach GitHub. Check your connection and try again.") + when;
                status.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
            }
            else if (_lastCheck.Update is UpdateInfo u)
            {
                status.Text = Loc.F("AmpTray {0} is available", u.Tag) + when + Environment.NewLine
                    + Loc.T("Download the installer from the release page and run it. It replaces this version and keeps your settings.");
                status.SetResourceReference(TextBlock.ForegroundProperty, "OkBrush");
                download.Visibility = Visibility.Visible;
            }
            else
            {
                status.Text = Loc.T("You are running the latest version.") + when;
            }
        }
        Show();

        check.Click += async (_, _) =>
        {
            if (_checking) return;
            _checking = true;
            check.IsEnabled = false;
            Show();
            var result = await UpdateChecker.CheckDetailedAsync();
            _lastCheck = result;
            _lastCheckedAt = DateTime.Now;
            _checking = false;
            if (result.Update is UpdateInfo found) _host.ShowUpdate(found);
            if (!IsLoaded || _current != "About") return;
            check.IsEnabled = true;
            Show();
        };
        download.Click += (_, _) => { if (_lastCheck?.Update is UpdateInfo u) Open(u.Url); };

        // Links and the folder that holds settings, logs and the error log.
        Header(Loc.T("Links"), null);
        Link(Loc.T("Project on GitHub"), "https://github.com/" + UpdateChecker.Repo);
        Link(Loc.T("Releases"), "https://github.com/" + UpdateChecker.Repo + "/releases");
        Link(Loc.T("Report a problem"), "https://github.com/" + UpdateChecker.Repo + "/issues");
        Link(Loc.T("MIT License"), "https://github.com/" + UpdateChecker.Repo + "/blob/main/LICENSE");
        Link(Loc.T("Open the settings and logs folder"), Settings.AppDataFolder);
        Note(Loc.T("Open source under the MIT License. The widget only reads the device, apart from clearing its faults when you ask, and nothing about this PC is sent anywhere apart from the update check."), bottom: 8);
    }

    private void Link(string text, string target)
    {
        var tb = new TextBlock { FontSize = 12.5, Margin = new Thickness(0, 3, 0, 3), Cursor = Cursors.Hand };
        var arrow = new Run("↗  ");
        arrow.SetResourceReference(Run.ForegroundProperty, "TextMuted");
        var label = new Run(text);
        label.SetResourceReference(Run.ForegroundProperty, "OkBrush");
        tb.Inlines.Add(arrow);
        tb.Inlines.Add(label);
        tb.ToolTip = target;
        tb.MouseLeftButtonUp += (_, _) => Open(target);
        Page.Children.Add(tb);
    }

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { /* no browser or folder: nothing sensible to do */ }
    }

    /// <summary>The frame of the application icon closest to the wanted size, so it stays crisp.</summary>
    private static ImageSource? AppIcon(int size)
    {
        try
        {
            var decoder = BitmapDecoder.Create(new Uri("pack://application:,,,/Assets/app.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            return decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - size * 2)).ThenByDescending(f => f.PixelWidth).FirstOrDefault();
        }
        catch { return null; }
    }

    // ===== Building blocks =====
    private void Header(string title, string? description, string? badge = null)
    {
        var text = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, Page.Children.Count == 0 ? 6 : 18, 0, description == null ? 6 : 2),
        };
        if (badge == null) Page.Children.Add(text);
        else
        {
            // A small pill beside the title, the look of the version chip on the About page: accent fill, as tall as the title's text.
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = text.Margin };
            text.Margin = new Thickness(0);
            text.VerticalAlignment = VerticalAlignment.Center;
            var chip = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            chip.SetResourceReference(Border.BackgroundProperty, "OkBrush");
            var chipText = new TextBlock { Text = badge, FontSize = 11, FontWeight = FontWeights.SemiBold };
            chipText.SetResourceReference(TextBlock.ForegroundProperty, "PanelSolidBrush");
            chip.Child = chipText;
            row.Children.Add(text);
            row.Children.Add(chip);
            Page.Children.Add(row);
        }
        if (description != null) Note(description, bottom: 8);
    }

    private void Note(string text, double bottom = 4)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, bottom) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Page.Children.Add(t);
    }

    private void Label(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(0, 8, 0, 5) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Page.Children.Add(t);
    }

    private static StackPanel Labelled(string label, string? description)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = label });
        if (description != null)
        {
            var d = new TextBlock { Text = description, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) };
            d.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            sp.Children.Add(d);
        }
        return sp;
    }

    private CheckBox Switch(bool isChecked, object content) =>
        new() { Style = Res("Switch"), IsChecked = isChecked, Content = content };

    private void Toggle(string label, string? description, Func<bool> get, Action<bool> set)
    {
        var cb = new CheckBox { Style = Res("Switch"), IsChecked = get(), Content = Labelled(label, description) };
        cb.Click += (_, _) => { set(cb.IsChecked == true); Changed(); };
        _syncs.Add(() => { if (cb.IsChecked != get()) cb.IsChecked = get(); });
        Page.Children.Add(cb);
    }

    private void Segmented<T>(string label, (string Text, T Value)[] options, Func<T> get, Action<T> set)
    {
        Label(label);
        var panel = new WrapPanel();
        string group = Guid.NewGuid().ToString();
        foreach (var (text, value) in options)
        {
            var rb = new RadioButton { Content = text, GroupName = group, Style = Res("Segment"), IsChecked = EqualityComparer<T>.Default.Equals(get(), value) };
            rb.Click += (_, _) => { set(value); Changed(); };
            _syncs.Add(() => { bool on = EqualityComparer<T>.Default.Equals(get(), value); if (rb.IsChecked != on) rb.IsChecked = on; });
            panel.Children.Add(rb);
        }
        Page.Children.Add(panel);
    }

    /// <summary>The hotkey: a button that takes the next combo pressed, one to remove it, and a line that says what is wrong.</summary>
    private void HotkeyRow()
    {
        var hotkey = _host.Hotkey;
        Label(Loc.T(Ui.HotkeyTexts.Label));
        var pick = new Button
        {
            Style = Res("PillButton"),
            MinWidth = 170, // fits "Press the keys…" in every language
            Padding = new Thickness(14, 6, 14, 7),
            Focusable = true, // unlike the other buttons: it is the one that takes the keys
            FocusVisualStyle = null,
        };
        var remove = new Button { Style = Res("PillButton"), Content = Loc.T(Ui.HotkeyTexts.Clear), Padding = new Thickness(14, 6, 14, 7) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var listening = new Border { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(6), IsHitTestVisible = false };
        listening.SetResourceReference(Border.BorderBrushProperty, "OkBrush");
        row.Children.Add(new Grid { Margin = new Thickness(0, 0, 6, 0), Children = { pick, listening } });
        row.Children.Add(remove);
        Page.Children.Add(row);
        // The colour is in a bar beside the text: as small text it could not be read in a light theme.
        var state = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        state.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var note = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(8, 0, 0, 0), Margin = new Thickness(0, 3, 0, 7), Child = state };
        note.SetResourceReference(Border.BorderBrushProperty, "WarnBrush");
        Page.Children.Add(note);
        Note(Loc.T(Ui.HotkeyTexts.Help));

        bool picking = false, arrived = false;
        string? refused = null; // what was wrong with the keys pressed just now
        void Show()
        {
            pick.Content = picking ? Loc.T(Ui.HotkeyTexts.PressNow) : hotkey.Combo == "" ? Loc.T(Ui.HotkeyTexts.None) : hotkey.Combo;
            listening.Visibility = picking ? Visibility.Visible : Visibility.Collapsed;
            remove.Visibility = hotkey.Combo != "" && !picking ? Visibility.Visible : Visibility.Collapsed;
            string? text = picking ? refused : hotkey.Problem;
            if (text == null && !picking && Ui.HotkeyCombo.TryParse(hotkey.Combo, out var now) && Platform.WindowsHotkey.TypesCharacter(now)) text = Ui.HotkeyTexts.AltGr;
            state.Text = text == null ? "" : Loc.T(text);
            note.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }
        async void Stop()
        {
            if (!picking) return;
            picking = false;
            await hotkey.ResumeAsync();
            Show();
        }
        pick.Click += async (_, _) =>
        {
            if (picking) return;
            picking = true;
            refused = null;
            pick.Focus();
            await hotkey.PauseAsync();
            Show();
        };
        pick.LostKeyboardFocus += (_, _) => Stop();
        pick.PreviewKeyDown += async (_, e) =>
        {
            if (!picking) return;
            e.Handled = true; // Esc must not close the window, nor Space press the button
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) { arrived = false; return; }
            arrived = true;
            var held = Keyboard.Modifiers;
            if (held == ModifierKeys.None && key == Key.Escape) { Stop(); return; }
            if (held == ModifierKeys.None && key == Key.Back) { picking = false; await hotkey.ChooseAsync(null); Show(); return; }
            var mods = Ui.HotkeyModifiers.None;
            if (held.HasFlag(ModifierKeys.Control)) mods |= Ui.HotkeyModifiers.Ctrl;
            if (held.HasFlag(ModifierKeys.Alt)) mods |= Ui.HotkeyModifiers.Alt;
            if (held.HasFlag(ModifierKeys.Shift)) mods |= Ui.HotkeyModifiers.Shift;
            if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) mods |= Ui.HotkeyModifiers.Super; // WPF does not count it as held
            var combo = Ui.HotkeyKey.Find(KeyInterop.VirtualKeyFromKey(key)) is { } found ? new Ui.HotkeyCombo(mods, found) : null;
            refused = combo == null ? Ui.HotkeyTexts.UnknownKey : Ui.HotkeyController.Text(combo.Check(windows: true));
            if (refused == null)
            {
                picking = false;
                await hotkey.ChooseAsync(combo);
            }
            Show(); // after a refusal the next keys pressed are another try
        };
        // Ctrl and Alt came and went, and nothing in between: somebody else got the combo, or there was none.
        pick.PreviewKeyUp += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (!picking || arrived || Keyboard.Modifiers != ModifierKeys.None || key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt)) return;
            refused = Ui.HotkeyTexts.Silent;
            Show();
        };
        remove.Click += async (_, _) => { await hotkey.ChooseAsync(null); Show(); };
        hotkey.Changed += Show;
        _leave.Add(() => { hotkey.Changed -= Show; Stop(); });
        Show();
    }

    /// <summary>Opacity slider from almost invisible to solid; previews live, saves shortly after the last change.</summary>
    private void OpacityRow(string label, Func<double> get, Action<double> set, string note) =>
        PercentRow(label, Settings.MinOpacity * 100, 100, 1, get, set, _host.PreviewOpacity, note);

    /// <summary>Text size slider in steps of 5 %; previews live, saves shortly after the last change.</summary>
    private void TextSizeRow(string label, Func<double> get, Action<double> set, string note, Func<string?>? status = null) =>
        PercentRow(label, Settings.MinTextScale * 100, Settings.MaxTextScale * 100, 5, get, set, _host.PreviewTextSize, note, status);

    /// <summary>Says so when the window or full screen could not make the text as large as asked: there it is scaled to fit.</summary>
    private string? WindowTextStatus()
    {
        if (_host.WindowTextSize is not { } got || Ui.ColumnFlow.Shortfall(_s.WindowTextScale, got.Gain) is not int percent) return null;
        return got.FewerPanelsHelp
            ? _cardsMode // with a page per card, the panels of a window or full screen are on card 1's
                ? Loc.F("As large as fits here with the panels shown: {0} %. For larger text, show fewer panels (Card 1 page).", percent)
                : Loc.F("As large as fits here with the panels shown: {0} %. For larger text, show fewer panels (Panels page).", percent)
            : Loc.F("As large as the panels allow here: {0} %.", percent);
    }

    private void PercentRow(string label, double min, double max, double step, Func<double> get, Action<double> set, Action preview, string note, Func<string?>? status = null)
    {
        Label(label);
        var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });

        double Snap(double v) => Math.Clamp(Math.Round(v / step) * step, min, max);
        var slider = new Slider
        {
            Style = Res("Slider"),
            Minimum = min,
            Maximum = max,
            Value = Snap(get() * 100),
            SmallChange = step,
            LargeChange = 10,
            Margin = new Thickness(0, 0, 10, 0),
        };
        var value = new TextBlock { Text = $"{slider.Value:0} %", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        value.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Grid.SetColumn(value, 1);

        var save = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        save.Tick += (_, _) => { save.Stop(); Changed(); };

        // What came of it is known once the panels have been laid out again.
        TextBlock? state = null;
        System.Windows.Threading.DispatcherTimer? look = null;
        if (status != null)
        {
            state = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4), Visibility = Visibility.Collapsed };
            state.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
            look = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            look.Tick += (_, _) =>
            {
                look.Stop();
                string? text = status();
                state.Text = text ?? "";
                state.Visibility = text != null ? Visibility.Visible : Visibility.Collapsed;
            };
        }
        slider.ValueChanged += (_, e) =>
        {
            double percent = Snap(e.NewValue);
            if (Math.Abs(percent / 100 - get()) < 1e-9) return; // between two steps: nothing new
            set(percent / 100);
            value.Text = $"{percent:0} %";
            preview();
            save.Stop();
            save.Start();
            look?.Stop();
            look?.Start();
        };

        row.Children.Add(slider);
        row.Children.Add(value);
        Page.Children.Add(row);
        Note(note);
        if (state != null) Page.Children.Add(state);
        look?.Start();
    }

    private StackPanel RuleCard(string title, Func<bool> get, Action<bool> set)
    {
        var body = new StackPanel();
        var cb = new CheckBox { Style = Res("Switch"), IsChecked = get(), Content = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold }, Margin = new Thickness(0, 0, 0, 4) };
        body.Children.Add(cb);
        var details = new StackPanel { Opacity = get() ? 1 : 0.45 };
        cb.Click += (_, _) => { set(cb.IsChecked == true); details.Opacity = cb.IsChecked == true ? 1 : 0.45; Changed(); };
        body.Children.Add(details);

        var card = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 10, 0, 0), Child = body };
        card.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        Page.Children.Add(card);
        return details;
    }

    private static void RuleNote(Panel parent, string text)
    {
        var t = new TextBlock { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        parent.Children.Add(t);
    }

    /// <summary>Inline row mixing words (strings) and input boxes.</summary>
    private static WrapPanel Sentence(params object[] parts)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        foreach (var part in parts)
        {
            if (part is string s)
                row.Children.Add(new TextBlock { Text = s, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            else if (part is FrameworkElement fe)
            {
                fe.Margin = new Thickness(0, 0, 6, 0);
                row.Children.Add(fe);
            }
        }
        return row;
    }

    private TextBox Minutes(Func<double> get, Action<double> set) => Number(get(), 0, 600, set, "0.##");

    /// <summary>Numeric box: commits on Enter or focus loss (or when the page/window closes), reverts invalid input.</summary>
    private TextBox Number(double value, double min, double max, Action<double> set, string format = "0.0#", double width = 52)
    {
        var box = new TextBox
        {
            Text = value.ToString(format, CultureInfo.CurrentCulture),
            Style = Res("Field"),
            Width = width,
            TextAlignment = TextAlignment.Right,
            ToolTip = $"{min.ToString(CultureInfo.CurrentCulture)} to {max.ToString(CultureInfo.CurrentCulture)}",
        };
        double current = value;
        void Commit()
        {
            if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) && v >= min && v <= max)
            {
                if (v != current) { current = v; set(v); Changed(); }
                box.Text = v.ToString(format, CultureInfo.CurrentCulture);
            }
            else
            {
                box.Text = current.ToString(format, CultureInfo.CurrentCulture);
            }
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
        _pendingCommits.Add(Commit);
        return box;
    }

    private RadioButton ThemeCard(string name, ThemeColors c)
    {
        Brush B(string hex) => new SolidColorBrush(Theme.Parse(hex, Colors.Gray));
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var hex in new[] { c.Accent, c.Warning, c.Critical, c.Graph })
            dots.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = B(hex), Margin = new Thickness(0, 0, 5, 0) });

        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = name == Theme.Custom ? Loc.T("Custom") : name, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = B(c.Text) });
        body.Children.Add(dots);

        var card = new RadioButton
        {
            GroupName = "theme",
            Style = Res("ThemeCard"),
            IsChecked = _s.ThemeName == name,
            Content = new Border
            {
                Width = 120,
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                Background = B(c.Background),
                BorderBrush = new SolidColorBrush(Theme.WithAlpha(Theme.Parse(c.Text, Colors.White), 0x30)),
                BorderThickness = new Thickness(1),
                Child = body,
            },
        };
        card.Click += (_, _) => { _s.ThemeName = name; Changed(); ShowPage("Theme"); };
        return card;
    }

    private void ColorRow(string label, string hex, Action<string> set)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        var box = new TextBox { Text = hex.ToUpperInvariant(), Style = Res("Field"), FontFamily = new FontFamily("Cascadia Mono, Consolas") };
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
        void Commit()
        {
            if (box.Text.Equals(hex, StringComparison.OrdinalIgnoreCase)) return;
            var candidate = box.Text.Trim();
            if (!candidate.StartsWith('#')) candidate = "#" + candidate;
            if (Theme.TryParse(candidate, out var c)) set(Theme.ToHex(c));
            else box.Text = hex;
        }

        var swatch = new Button
        {
            Width = 30,
            Height = 26,
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = Loc.T("Pick colour"),
            Template = SwatchTemplate(Theme.Parse(hex, Colors.Gray)),
        };
        swatch.Click += (_, _) =>
        {
            var cur = Theme.Parse(hex, Colors.Gray);
            using var dlg = new Forms.ColorDialog { Color = System.Drawing.Color.FromArgb(cur.R, cur.G, cur.B), FullOpen = true };
            if (dlg.ShowDialog() == Forms.DialogResult.OK)
                set(Theme.ToHex(Color.FromRgb(dlg.Color.R, dlg.Color.G, dlg.Color.B)));
        };

        Grid.SetColumn(box, 1);
        Grid.SetColumn(swatch, 2);
        row.Children.Add(text);
        row.Children.Add(box);
        row.Children.Add(swatch);
        Page.Children.Add(row);
    }

    private static ControlTemplate SwatchTemplate(Color c)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, new SolidColorBrush(c));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)));
        return new ControlTemplate(typeof(Button)) { VisualTree = border };
    }

    private Style Res(string key) => (Style)FindResource(key);

    private static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch
        {
            // Nothing useful to do if Explorer can't be launched.
        }
    }

    public static void OpenLogFolder(string folder) => OpenFolder(folder);
}
