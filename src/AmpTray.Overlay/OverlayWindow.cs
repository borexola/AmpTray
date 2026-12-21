using System;
using System.Runtime.InteropServices;
using AmpTray.Overlay;
using static AmpTray.OverlayApp.Native;

namespace AmpTray.OverlayApp;

/// <summary>
/// The overlay itself: a see-through, click-through window that is never focused and has no title bar or taskbar
/// entry (a window that takes the focus, or has a title bar, can make a game minimise). It is on screen only while
/// the program in front covers its whole monitor, at that monitor's top-left corner, so it never sits on the desktop.
/// A plain Windows window with one timer; its picture is handed to Windows whole (a layered window).
/// </summary>
internal static unsafe class OverlayWindow
{
    /// <summary>How often the shared memory and the program in front are looked at, in milliseconds.</summary>
    private const uint Interval = 200;
    /// <summary>How often the place above other always-on-top windows is taken again while shown, in milliseconds.</summary>
    private const long Reassert = 1000;
    private const uint ForegroundChanged = WM_APP + 1;
    private static readonly UIntPtr TimerId = 1;

    private static OverlayWindowMemory _memory = null!;
    private static IntPtr _parent, _hwnd, _hook;
    private static uint _parentPid, _self;
    private static readonly OverlayPainter Painter = new();
    private static uint _sequence = uint.MaxValue;
    private static bool _running, _shown, _haveLines, _drawn;
    private static double _scale = 1.0;
    private static (int X, int Y) _at = (int.MinValue, int.MinValue);
    private static long _reasserted;
    private static OverlayWindowStatus _status;

    /// <summary>Creates the window without showing it, watches until AmpTray says stop or is gone, then returns.</summary>
    public static void Run(OverlayWindowMemory memory, IntPtr parent, uint parentPid, uint self)
    {
        _memory = memory;
        _parent = parent;
        _parentPid = parentPid;
        _self = self;

        IntPtr instance = GetModuleHandleW(null);
        fixed (char* className = "AmpTray.Overlay", title = "AmpTray overlay")
        {
            var wc = new WNDCLASSEXW { cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = &WndProc, hInstance = instance, lpszClassName = className };
            if (RegisterClassExW(&wc) == 0) return;
            _hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_LAYERED,
                className, title, WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        }
        if (_hwnd == IntPtr.Zero) return;

        // Out-of-context events arrive on this thread through its message loop.
        _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, &OnForeground, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _status = OverlayWindowStatus.Started | OverlayWindowStatus.UiAccess;
        _running = true;
        SetTimer(_hwnd, TimerId, Interval, IntPtr.Zero);
        Tick();

        MSG msg;
        while (GetMessageW(&msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        Painter.Dispose();
    }

    [UnmanagedCallersOnly]
    private static void OnForeground(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // The new foreground program finishes raising itself after this event: act right after it.
        if (_running) PostMessageW(_hwnd, ForegroundChanged, IntPtr.Zero, IntPtr.Zero);
    }

    [UnmanagedCallersOnly]
    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            switch (msg)
            {
                case WM_TIMER: Tick(); return IntPtr.Zero;
                case ForegroundChanged: Look(foregroundChanged: true); return IntPtr.Zero;
                case WM_NCHITTEST: return HTTRANSPARENT;
                case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
                case WM_DESTROY: PostQuitMessage(0); return IntPtr.Zero;
            }
        }
        catch
        {
            // Nothing may leave this function as an exception; a window that cannot go on goes away.
            if (msg != WM_DESTROY) Leave();
            return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    private static void Tick()
    {
        if (!_running) return;
        if (ShouldLeave())
        {
            Leave();
            return;
        }
        if (_memory.Sequence != _sequence && _memory.TryReadLines(out var lines, out uint sequence))
        {
            _sequence = sequence;
            _haveLines = lines.Count > 0;
            Painter.Lines = lines;
            _drawn = false;
        }
        Look(foregroundChanged: false);
    }

    /// <summary>AmpTray said stop, is gone, or the memory is no longer the one this copy was started for.</summary>
    private static bool ShouldLeave()
    {
        try
        {
            return !_memory.Valid || _memory.Stop || _memory.OwnerPid != _parentPid || WaitForSingleObject(_parent, 0) != WAIT_TIMEOUT;
        }
        catch { return true; }
    }

    private static void Leave()
    {
        if (!_running) return;
        _running = false;
        KillTimer(_hwnd, TimerId);
        if (_hook != IntPtr.Zero)
        {
            UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }
        if (_shown) ShowWindow(_hwnd, SW_HIDE);
        _shown = false;
        DestroyWindow(_hwnd);
    }

    /// <summary>Shows or hides the window for what is in front now, and keeps it above that while shown.</summary>
    private static void Look(bool foregroundChanged)
    {
        if (!_running) return; // leaving
        bool show = _haveLines && FullScreenInFront(out var monitor, out double scale) && Draw(monitor, scale);
        if (show != _shown)
        {
            _shown = show;
            ShowWindow(_hwnd, show ? SW_SHOWNOACTIVATE : SW_HIDE);
        }
        long now = Environment.TickCount64;
        if (show && (foregroundChanged || now - _reasserted >= Reassert))
        {
            _reasserted = now;
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
        var status = OverlayWindowStatus.Started | OverlayWindowStatus.UiAccess | (show ? OverlayWindowStatus.Shown : 0);
        if (status != _status)
        {
            _status = status;
            _memory.WriteStatus(status, _self);
        }
    }

    /// <summary>The picture and the place for this monitor, handed to Windows when either changed. False when it could not be drawn.</summary>
    private static bool Draw((int L, int T, int R, int B) monitor, double scale)
    {
        var at = OverlayWindowPlacement.TopLeft(monitor, scale);
        if (_drawn && at == _at && scale == _scale) return true;
        if (!Painter.Present(_hwnd, at.X, at.Y, scale)) return false;
        _at = at;
        _scale = scale;
        _drawn = true;
        return true;
    }

    /// <summary>The window in front is another program's and covers its whole monitor (the desktop itself does not count).</summary>
    private static bool FullScreenInFront(out (int L, int T, int R, int B) monitor, out double scale)
    {
        monitor = default;
        scale = 1.0;
        IntPtr front = GetForegroundWindow();
        if (front == IntPtr.Zero || front == _hwnd || IsWindowVisible(front) == 0 || IsIconic(front) != 0) return false;
        uint pid = 0;
        GetWindowThreadProcessId(front, &pid);
        // AmpTray's own full-screen view shows all of this already.
        if (pid == _self || pid == _parentPid) return false;
        int cloaked = 0;
        if (DwmGetWindowAttribute(front, DWMWA_CLOAKED, &cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        if (IsShellSurface(front)) return false;
        // A maximized window with a title bar is a window, also where the taskbar hides itself.
        if (IsZoomed(front) != 0 && (GetWindowLongW(front, GWL_STYLE) & WS_CAPTION) == WS_CAPTION) return false;
        RECT r;
        if (GetWindowRect(front, &r) == 0) return false;
        IntPtr handle = MonitorFromWindow(front, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = sizeof(MONITORINFO) };
        if (handle == IntPtr.Zero || GetMonitorInfoW(handle, &info) == 0) return false;
        monitor = (info.rcMonitor.L, info.rcMonitor.T, info.rcMonitor.R, info.rcMonitor.B);
        uint dpiX = 0, dpiY = 0;
        if (GetDpiForMonitor(handle, MDT_EFFECTIVE_DPI, &dpiX, &dpiY) == 0 && dpiX > 0) scale = dpiX / 96.0;
        return OverlayWindowPlacement.CoversMonitor((r.L, r.T, r.R, r.B), monitor);
    }

    private static bool IsShellSurface(IntPtr h)
    {
        char* name = stackalloc char[64];
        int length = GetClassNameW(h, name, 64);
        if (length <= 0) return false;
        var c = new ReadOnlySpan<char>(name, length);
        return c is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow"
            or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow" or "MultitaskingViewFrame" or "ForegroundStaging";
    }
}
