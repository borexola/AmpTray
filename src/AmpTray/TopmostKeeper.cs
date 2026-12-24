using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AmpTray.Logging;

namespace AmpTray;

/// <summary>
/// Keeps our always-on-top windows above games.
///
/// Windows has a single band of "topmost" windows, ordered by who claimed the spot last. Many games
/// (borderless/windowed fullscreen) make their own window topmost when they start or regain focus,
/// which pushes ours underneath even though ours is still marked topmost. This class watches for the
/// foreground window changing, and checks periodically, and puts registered windows back on top when
/// something else is above them. It never activates them, so the game keeps keyboard and mouse focus.
///
/// It cannot draw over a game in exclusive fullscreen: there the game owns the display and no
/// desktop window is composed at all (see <see cref="IsExclusiveFullscreenActive"/>). Worse, raising or showing
/// a window over such a game makes Windows take the screen away from it and the game drops to the desktop
/// (issue #12). So the floating widgets and the panel window are held back there: kept off screen, without
/// activating anything, until the game has left that mode. A held window is cloaked (DWM leaves it out of the
/// picture) and hidden. The cloak is what makes it safe: measured with a Direct3D 11 exclusive test program, a
/// cloaked window can be shown, raised or hidden without the game noticing, while showing or raising one that is
/// not cloaked drops the game to the desktop even without activation, and Windows shows a window although
/// WM_WINDOWPOSCHANGING took the "show" away. When to hold is decided in Core
/// (<see cref="Ui.WidgetHold"/>); this class looks at the screen and carries it out. Being held is a state of its
/// own: WPF and the rest of AmpTray still see the window as the user left it (shown or hidden), so the tray, the
/// hotkey, the saved settings and the saved positions are untouched, and what the user asks for meanwhile is
/// simply on screen, or not, when the hold ends. The fault frames and the shutdown countdown are never held.
///
/// Those two must be seen whatever runs (<see cref="RegisterUrgent"/>). They are layered windows, and measured with
/// the same test programs a layered window can be shown, raised or made the window in front without the game giving
/// up the screen: nobody would see the countdown before the PC shuts down. So while one of them is open and exclusive
/// fullscreen is reported, the game is interrupted on purpose: a plain always-on-top window of one pixel is shown on
/// its monitor (that is what the widget is to a game), and the countdown is made the window in front, which is what
/// a Direct3D 9 game gives the screen up for (a fault frame only when the one-pixel window did not do it, and never
/// while a countdown is open). That is done once for each window in front, by a thread of its own: a game that has
/// stopped responding must not stop the countdown. Looked at for as long as such a window is open, whether a widget
/// exists or "Always on top" is on or not.
/// If a fullscreen game is reported hung and still exclusive after the helper had time to work, an emergency
/// desktop switch releases its frozen display. It is attempted once per game while urgent windows remain open.
/// </summary>
public static class TopmostKeeper
{
    private static readonly List<Window> Windows = new();
    /// <summary>Windows kept on top whatever <see cref="Enabled"/> says: the widgets of cards besides card 1, each by its own choice.</summary>
    private static readonly HashSet<Window> Always = new();
    private static DispatcherTimer? _timer;
    private static IntPtr _hook;
    private static WinEventDelegate? _callback; // kept alive for as long as the hook exists
    private static bool _enabled;

    /// <summary>The floating widgets and the panel window: held back over a fullscreen game, on top or not.</summary>
    private static readonly HashSet<Window> Widgets = new();
    /// <summary>The widgets held back right now: off screen by our doing, whatever WPF thinks.</summary>
    private static readonly HashSet<Window> Held = new();
    private static readonly Dictionary<IntPtr, Window> ByHandle = new();
    private static readonly Ui.WidgetHold Hold = new();
    private static Ui.HoldDecision _decision = new(false, true, Ui.HoldReason.None, false);
    /// <summary>The monitor of the window in front at the last look (null: none).</summary>
    private static (int L, int T, int R, int B)? _frontMonitor;
    private static bool _checking, _hideInFullscreen, _alertInFront;
    /// <summary>Let go of a hold, but Windows would not show them again (the uncloak failed): tried again at every look.</summary>
    private static readonly HashSet<Window> StillCloaked = new();
    /// <summary>Windows that must be seen whatever runs, and whether each takes the keyboard: the countdown (yes), the fault frames (no).</summary>
    private static readonly Dictionary<Window, bool> Urgent = new();
    /// <summary>The one-pixel window that makes Windows take the screen back from a game, while it is needed.</summary>
    private static HwndSource? _helper;
    /// <summary>Regular checks in a row with the helper up and exclusive fullscreen still reported: it does not work for this game.</summary>
    private static int _helperChecks;
    /// <summary>Which of our windows already took the place in front from which window (once is enough, see there).</summary>
    private static readonly Ui.WidgetHold.ForegroundOnce Taken = new();
    /// <summary>1 while the thread that takes the place in front is at it: one at a time, and none while one is stuck on a hung program.</summary>
    private static int _taking;
    private static readonly Ui.WidgetHold.HungRecovery DesktopAttempts = new();
    private static Platform.HungFullscreenRecovery? _desktopRecovery;

    /// <summary>A hold began or ended: what belongs to a held window was let go of, or may be given back.</summary>
    public static event Action? HoldChanged;

    /// <summary>The user's "Hide in fullscreen games": hold the widgets whenever a fullscreen program is in front.</summary>
    public static bool HideInFullscreen
    {
        get => _hideInFullscreen;
        set { if (_hideInFullscreen == value) return; _hideInFullscreen = value; if (ShouldRun) Check(tick: false); }
    }

    /// <summary>A fault alert is active and "Bring widget to front" is on: nothing is held back, safety comes first.</summary>
    public static bool AlertInFront
    {
        get => _alertInFront;
        set { if (_alertInFront == value) return; _alertInFront = value; if (ShouldRun) Check(tick: false); }
    }

    /// <summary>The widget is kept off screen for a fullscreen game (the user's own choice to show or hide it is another matter).</summary>
    public static bool IsHeld(Window w) => Held.Contains(w);

    /// <summary>A widget is held back right now: what it shows (the shutdown banner) cannot be seen.</summary>
    public static bool AnyHeld => Held.Count > 0;

    /// <summary>
    /// Follows the user's "Always on top" setting. Off: nothing is pushed back above other apps
    /// (the widget, fault flash and countdown keep plain Windows behaviour). Off by default until
    /// the settings are applied.
    /// </summary>
    public static bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (ShouldRun) { EnsureRunning(); Check(tick: false); }
            else StopRunning();
        }
    }

    /// <summary>
    /// Something to look after right now: a widget (held back over a fullscreen game, on top or not), a registered
    /// window while enabled, or one that is kept on top regardless.
    /// </summary>
    private static bool ShouldRun => Widgets.Count > 0 || Urgent.Count > 0 || Always.Count > 0 || (_enabled && Windows.Count > 0);

    private static bool Kept(Window w) => _enabled || Always.Contains(w);

    /// <summary>
    /// Keeps <paramref name="w"/> on top (while <see cref="Enabled"/>, or whatever it says with <paramref name="always"/>)
    /// until <see cref="Unregister"/> or it closes.
    /// </summary>
    public static void Register(Window w, bool always = false)
    {
        if (always) Always.Add(w);
        if (!Windows.Contains(w))
        {
            Windows.Add(w);
            w.Closed += OnClosed;
        }
        else if (!always) return;
        if (!Kept(w)) return;
        EnsureRunning();
        Check(tick: false);
    }

    /// <summary>No longer kept on top. A widget stays one that is held back over a fullscreen game (until it closes).</summary>
    public static void Unregister(Window w)
    {
        Windows.Remove(w);
        Always.Remove(w);
        if (!Widgets.Contains(w) && !Urgent.ContainsKey(w)) w.Closed -= OnClosed;
        if (!ShouldRun) StopRunning();
    }

    /// <summary>
    /// A window that must be seen whatever runs, from now until it closes: the shutdown countdown, a fault frame. While
    /// a game is in exclusive fullscreen it is raised at every look, covered or not, and the game is made to give up
    /// the screen (see the class). This does not depend on "Always on top" or on any widget being there.
    /// <paramref name="takesKeyboard"/>: it is a window that becomes the window in front anyway (the countdown).
    /// </summary>
    public static void RegisterUrgent(Window w, bool takesKeyboard)
    {
        Urgent[w] = takesKeyboard;
        w.Closed -= OnClosed;
        w.Closed += OnClosed;
        EnsureRunning();
        Check(tick: false);
        // Once more when it is really on screen: this is called while it is being shown.
        w.Dispatcher.BeginInvoke(() => { if (Urgent.ContainsKey(w)) Check(tick: false); }, DispatcherPriority.Background);
    }

    /// <summary>
    /// A floating widget or the panel window: from now until it closes it is held back while a game is in exclusive
    /// fullscreen (or, with the user's setting, any fullscreen program is in front), whether it is kept on top or not.
    /// </summary>
    public static void RegisterWidget(Window w)
    {
        if (!Widgets.Add(w)) return;
        w.Closed -= OnClosed;
        w.Closed += OnClosed;
        if (PresentationSource.FromVisual(w) is HwndSource source) Watch(w, source);
        else w.SourceInitialized += OnSourceInitialized;
        EnsureRunning();
    }

    private static void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is not Window w) return;
        w.SourceInitialized -= OnSourceInitialized;
        if (Widgets.Contains(w) && PresentationSource.FromVisual(w) is HwndSource source) Watch(w, source);
    }

    private static void Watch(Window w, HwndSource source)
    {
        ByHandle[source.Handle] = w;
        source.AddHook(HoldHook);
        Check(tick: false); // a window made during a hold is cloaked before it is first shown
    }

    private static void OnClosed(object? sender, EventArgs e)
    {
        if (sender is not Window w) return;
        w.Closed -= OnClosed;
        w.SourceInitialized -= OnSourceInitialized;
        Widgets.Remove(w);
        Held.Remove(w);
        StillCloaked.Remove(w);
        if (Urgent.Remove(w))
        {
            if (_desktopRecovery?.Warning == new WindowInteropHelper(w).Handle) _desktopRecovery.Cancel();
            if (Urgent.Count == 0) { DropHelper(); DesktopAttempts.Clear(); }
        }
        Taken.Forget(new WindowInteropHelper(w).Handle.ToInt64());
        foreach (var gone in ByHandle.Where(x => ReferenceEquals(x.Value, w)).Select(x => x.Key).ToList()) ByHandle.Remove(gone);
        Unregister(w);
    }

    /// <summary>
    /// A widget is about to be shown (WPF's Show: the hotkey, the tray, a view change). The screen is looked at first,
    /// so that one shown in the first moment of a game's exclusive fullscreen is cloaked before it appears. A held
    /// widget comes up cloaked, which the game does not notice, and is hidden again right after. WPF still counts it
    /// as shown, which is the user's choice; it comes on screen when the hold ends.
    /// </summary>
    private static IntPtr HoldHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_WINDOWPOSCHANGING || lParam == IntPtr.Zero) return IntPtr.Zero;
        int at = 2 * IntPtr.Size + 16; // WINDOWPOS: two handles, x, y, cx, cy, then the flags
        if (((uint)Marshal.ReadInt32(lParam, at) & SWP_SHOWWINDOW) == 0 || !ByHandle.TryGetValue(hwnd, out var w)) return IntPtr.Zero;
        if (!Held.Contains(w)) Check(tick: false);
        if (Held.Contains(w)) w.Dispatcher.BeginInvoke(() => Check(tick: false), DispatcherPriority.Send);
        return IntPtr.Zero;
    }

    private static void EnsureRunning()
    {
        if (_timer == null)
        {
            // A game may re-claim the top spot without changing focus (e.g. switching to fullscreen).
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => Check(tick: true);
        }
        _timer.Start();

        if (_hook == IntPtr.Zero)
        {
            // Out-of-context events arrive on this (the UI) thread through its message loop.
            var dispatcher = Dispatcher.CurrentDispatcher;
            _callback = (_, _, _, _, _, _, _) =>
            {
                // The new foreground app finishes raising itself after this event: act right after it.
                dispatcher.BeginInvoke(() => Check(tick: false), DispatcherPriority.Background);
            };
            _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _callback, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
    }

    private static void StopRunning()
    {
        _timer?.Stop();
        if (_hook != IntPtr.Zero)
        {
            UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
            _callback = null;
        }
    }

    /// <summary>
    /// One look at the screen: holds the widgets back or lets them go as <see cref="Ui.WidgetHold"/> decides, then puts
    /// the windows kept on top back above what covers them. <paramref name="tick"/>: the regular check, which is what
    /// "so many checks in a row" counts; a look after the window in front changed, or before a widget is shown, is not.
    /// </summary>
    private static void Check(bool tick)
    {
        using var diagnostic = Logging.FreezeDiagnostics.Measure(Logging.FreezeEvent.Topmost, tick ? 1 : 0);
        if (_checking) return; // hiding and showing below come back through the hook
        _checking = true;
        try
        {
            var (front, covers, monitor, handle) = Front();
            bool exclusive = (Widgets.Count > 0 || Urgent.Count > 0) && IsExclusiveFullscreenActive();
            _frontMonitor = monitor;
            _decision = Hold.Next(new Ui.HoldInput(tick, front, covers, exclusive, _hideInFullscreen, _alertInFront, handle.ToInt64()));
            if (_decision.Started == Ui.HoldReason.Exclusive)
                AppLog.Info("window", "hold-start", "Widgets held back: a program is in exclusive fullscreen", ("reason", "exclusive"));
            else if (_decision.Started == Ui.HoldReason.Setting)
                AppLog.Info("window", "hold-start", "Widgets held back: a fullscreen program is in front and \"Hide in fullscreen games\" is on", ("reason", "setting"));
            if (_decision.Ended) AppLog.Info("window", "hold-end", "Widgets no longer held back");

            int held = Held.Count;
            // The hold's monitor as it is now: the game may have changed its resolution since the hold began.
            (int L, int T, int R, int B)? holdMonitor = Hold.Monitor != 0 && MonitorRect(new IntPtr(Hold.Monitor)) is { } m ? m : null;
            foreach (var w in Widgets.ToArray()) ApplyHold(w, holdMonitor, _decision.MonitorFound);
            foreach (var w in StillCloaked.ToArray())
            {
                var hwnd = new WindowInteropHelper(w).Handle;
                if (Held.Contains(w) || hwnd == IntPtr.Zero || Cloak(hwnd, false)) StillCloaked.Remove(w);
            }
            foreach (var w in Windows.ToArray()) Reassert(w);
            if (_helper != null && exclusive && tick) _helperChecks++;
            ShowUrgent(exclusive, front, handle, covers);
            // A widget that is back on screen is above what was opened while it was away: the countdown and the frames
            // go above it again (they are windows of ours, which the look for "covered" does not count).
            if (Held.Count < held)
                foreach (var w in Urgent.Keys.ToArray())
                    if (w.IsVisible && new WindowInteropHelper(w).Handle is var u && u != IntPtr.Zero)
                        SetWindowPos(u, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            if (_decision.Started != Ui.HoldReason.None || _decision.Ended || held != Held.Count)
                Dispatcher.CurrentDispatcher.BeginInvoke(() => HoldChanged?.Invoke(), DispatcherPriority.Background);
        }
        finally { _checking = false; }
    }

    /// <summary>
    /// The countdown and the fault frames while a game has the screen to itself: raised, covered or not, and the game
    /// made to give the screen up (<see cref="Ui.WidgetHold.Urgent"/>). The helper window goes as soon as it is not needed.
    /// </summary>
    private static void ShowUrgent(bool exclusive, long front, IntPtr frontMonitor, bool covers)
    {
        // One helper window is enough: on the monitor of the window in front (the game's) when such a window is there too.
        IntPtr helperOn = IntPtr.Zero;
        Taken.Look(exclusive);
        bool countdownOpen = Urgent.Any(x => x.Value && x.Key.IsVisible);
        foreach (var (w, takesKeyboard) in Urgent.ToArray())
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) continue;
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var act = Ui.WidgetHold.Urgent(exclusive, w.IsVisible && IsWindowVisible(hwnd), takesKeyboard, front == hwnd.ToInt64(),
                front != 0 && frontMonitor == monitor, _helperChecks, countdownOpen);
            if (act.Raise) SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            if (act.EndExclusive && (helperOn == IntPtr.Zero || monitor == frontMonitor)) helperOn = monitor;
            // Once for this window and the window in front; not counted while an earlier one is still at it.
            if (act.TakeKeyboard && Volatile.Read(ref _taking) == 0 && Taken.May(hwnd.ToInt64(), front)) TakeForeground(w, hwnd, new IntPtr(front));
            if (exclusive && covers && _helperChecks >= Ui.WidgetHold.HelperChecks && act.EndExclusive
                && frontMonitor == monitor && _desktopRecovery?.Running != true
                && DesktopAttempts.TryBegin(front, w.IsVisible && IsWindowVisible(hwnd), exclusive, covers,
                    IsHungAppWindow(new IntPtr(front)), _helperChecks, busy: false))
            {
                try { _desktopRecovery = new Platform.HungFullscreenRecovery(new IntPtr(front), hwnd); }
                catch (Exception ex) { AppLog.Warn("window", "hung-recovery", "Could not start emergency fullscreen recovery", ex); }
            }
        }
        if (helperOn != IntPtr.Zero && MonitorRect(helperOn) is { } m)
        {
            if (_helper == null)
            {
                _helper = new HwndSource(new HwndSourceParameters("AmpTray")
                {
                    WindowStyle = WS_POPUP,
                    ExtendedWindowStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                    PositionX = m.L, PositionY = m.T, Width = 1, Height = 1,
                });
                AppLog.Info("window", "exclusive-interrupt", "A window that must be seen is open while a program is in exclusive fullscreen: taking the screen back");
            }
            // Shown and raised without activation, at every look: that is what makes Windows end exclusive fullscreen.
            SetWindowPos(_helper.Handle, HWND_TOPMOST, m.L, m.T, 1, 1, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        else DropHelper();
    }

    private static void DropHelper()
    {
        _helper?.Dispose();
        _helper = null;
        _helperChecks = 0;
    }

    /// <summary>Finish a pending emergency desktop return before the process exits.</summary>
    public static void StopUrgentRecovery() => _desktopRecovery?.Stop();

    /// <summary>
    /// Makes our window the one in front although another program is: Windows allows that to a thread that shares its
    /// input with the thread in front. No key or click is made up for it.
    ///
    /// Never on the thread that calls: sharing input with a program that has stopped responding, and telling its
    /// window that it is no longer in front, waits for that program, and the caller is the thread that runs the
    /// shutdown countdown. A thread of its own does it and ends. It is the only one that is ever attached, and only
    /// while it asks; the caller does not wait for it, and while one is still at it (stuck on a hung game) no other is
    /// started. Windows refuses such a thread a window of another thread (measured), so it puts a window of its own
    /// in front, one pixel on the game's monitor: that is the moment the game is no longer in front. AmpTray is then
    /// the program in front, and the worker may bring our window forward without sharing anything.
    /// When the thread is stuck the game simply stays in front; the countdown runs on.
    /// </summary>
    private static void TakeForeground(Window window, IntPtr hwnd, IntPtr front)
    {
        if (Interlocked.CompareExchange(ref _taking, 1, 0) != 0) return;
        var dispatcher = Dispatcher.CurrentDispatcher;
        GetWindowRect(front, out var at);
        var thread = new Thread(() =>
        {
            IntPtr mine = IntPtr.Zero;
            bool shared = false, done = false;
            try
            {
                // A queued request must not take focus from a different program the user has since switched to.
                if (GetForegroundWindow() != front) return;
                mine = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, "STATIC", "AmpTray", WS_POPUP, at.L, at.T, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (mine != IntPtr.Zero)
                {
                    ShowWindow(mine, SW_SHOWNA);
                    uint other = GetWindowThreadProcessId(front, out _), me = GetCurrentThreadId();
                    shared = other != 0 && other != me && AttachThreadInput(me, other, true);
                    try { done = SetForegroundWindow(mine); }
                    finally { if (shared) AttachThreadInput(me, other, false); }
                }
                if (!done) return; // one attempt per pair, including refusals
                bool handoff = false;
                int handed = 0;
                dispatcher.BeginInvoke(() =>
                {
                    // Only inspect WPF state here. All foreground calls stay on the worker, even after detaching:
                    // the game may have regained focus, or hung, between the request and this callback.
                    handoff = Urgent.TryGetValue(window, out bool keyboard) && window.IsVisible
                        && (keyboard || !Urgent.Any(x => x.Value && x.Key.IsVisible));
                    Volatile.Write(ref handed, 1);
                }, DispatcherPriority.Send);
                // Its window answers Windows until ours has the place, for two seconds at most; then it goes.
                var until = Environment.TickCount64 + 2000;
                while (Volatile.Read(ref handed) == 0 && Environment.TickCount64 < until)
                {
                    while (PeekMessage(out var m, IntPtr.Zero, 0, 0, PM_REMOVE)) DispatchMessage(ref m);
                    Thread.Sleep(15);
                }
                if (Volatile.Read(ref handed) != 0 && handoff && GetForegroundWindow() == mine && IsWindowVisible(hwnd))
                    SetForegroundWindow(hwnd);
                for (int i = 0; i < 10; i++)
                {
                    while (PeekMessage(out var m, IntPtr.Zero, 0, 0, PM_REMOVE)) DispatchMessage(ref m);
                    Thread.Sleep(10);
                }
            }
            catch { }
            finally
            {
                try { if (mine != IntPtr.Zero) DestroyWindow(mine); } catch { }
                Volatile.Write(ref _taking, 0);
                try { AppLog.Info("window", "foreground-take", "A window that must be seen was put in front of the program that was", ("shared", shared), ("done", done)); } catch { }
            }
        }) { IsBackground = true, Name = "AmpTray foreground" };
        try { thread.Start(); }
        catch { Volatile.Write(ref _taking, 0); }
    }

    private static (int L, int T, int R, int B)? MonitorRect(IntPtr monitor)
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) ? (info.Monitor.L, info.Monitor.T, info.Monitor.R, info.Monitor.B) : null;
    }

    /// <summary>
    /// Takes a widget off screen for the hold (cloaked, then hidden; hidden again when WPF showed it meanwhile), or puts
    /// it back as WPF (the user) has it. Neither activates anything nor changes the order of the windows.
    /// </summary>
    /// <param name="afresh">The hold has only now learnt its monitor: a widget held because every monitor was held is looked at as if it were not.</param>
    private static void ApplyHold(Window w, (int L, int T, int R, int B)? holdMonitor, bool afresh)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) { Held.Remove(w); return; } // no window yet: looked at again when it is made
        bool want = _decision.Hold && GetWindowRect(hwnd, out var r) && Ui.WidgetHold.Holds(Held.Contains(w) && !afresh, Hold.Reason, Hold.Monitor,
            MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST).ToInt64(), (r.L, r.T, r.R, r.B), holdMonitor);
        const uint quiet = SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        if (want)
        {
            if (Held.Add(w))
            {
                // What belongs to this window (Settings, the countdown) would go off screen with it: let go of it first.
                // It stays always on top, or not, as it was.
                foreach (var owned in w.OwnedWindows.OfType<Window>().ToArray())
                {
                    bool top = owned.Topmost;
                    owned.Owner = null;
                    owned.Topmost = top;
                }
                StillCloaked.Remove(w);
                Cloak(hwnd, true);
            }
            if (IsWindowVisible(hwnd)) SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, quiet | SWP_HIDEWINDOW);
        }
        else if (Held.Remove(w))
        {
            if (w.IsVisible && !IsWindowVisible(hwnd)) SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, quiet | SWP_SHOWWINDOW);
            if (!Cloak(hwnd, false)) StillCloaked.Add(w); // tried again at the next look
        }
    }

    /// <summary>True when Windows took it.</summary>
    private static bool Cloak(IntPtr hwnd, bool on)
    {
        int value = on ? 1 : 0;
        return DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref value, sizeof(int)) == 0;
    }

    private static void Reassert(Window w)
    {
        if (!Kept(w) || !w.IsVisible || Held.Contains(w)) return;
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        // A fullscreen window that has only just come to the front may be a game about to go exclusive: the widgets on
        // its monitor wait until it has been seen there for a moment. The fault frames and the countdown never wait.
        if (!_decision.Raise && Widgets.Contains(w) && GetWindowRect(hwnd, out var r) && Ui.WidgetHold.Overlaps((r.L, r.T, r.R, r.B), _frontMonitor)) return;
        if (!IsCovered(hwnd)) return;
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// The window in front: its handle, whether it is a fullscreen program (the overlay window's rule,
    /// <see cref="Overlay.OverlayWindowPlacement.FullScreenInFront"/>; AmpTray's own windows never are), and its monitor.
    /// </summary>
    private static (long Front, bool Covers, (int L, int T, int R, int B)? Monitor, IntPtr MonitorHandle) Front()
    {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return (0, false, null, IntPtr.Zero);
        IntPtr handle = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (handle == IntPtr.Zero || !GetMonitorInfo(handle, ref info) || !GetWindowRect(h, out var r)) return (h.ToInt64(), false, null, IntPtr.Zero);
        var monitor = (info.Monitor.L, info.Monitor.T, info.Monitor.R, info.Monitor.B);
        GetWindowThreadProcessId(h, out uint pid);
        bool cloaked = DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int c, sizeof(int)) == 0 && c != 0;
        var name = new System.Text.StringBuilder(64);
        GetClassName(h, name, name.Capacity);
        bool covers = Overlay.OverlayWindowPlacement.FullScreenInFront(IsWindowVisible(h), IsIconic(h), pid == (uint)Environment.ProcessId, cloaked,
            name.ToString(), IsZoomed(h), (GetWindowLong(h, GWL_STYLE) & WS_CAPTION) == WS_CAPTION, (r.L, r.T, r.R, r.B), monitor);
        return (h.ToInt64(), covers, monitor, handle);
    }

    /// <summary>
    /// True when a visible window of another process sits above ours in the z-order and overlaps it.
    /// Re-ordering only then avoids needless work every second.
    /// </summary>
    private static bool IsCovered(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var mine)) return false;
        uint self = (uint)Environment.ProcessId;
        for (var h = GetWindow(hwnd, GW_HWNDPREV); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDPREV))
        {
            if (!IsWindowVisible(h)) continue;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == self) continue;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            // Click-through overlays (Discord, GeForce, Game Bar, RTSS) draw over everything and fight for
            // the top spot themselves; they don't hide us in a way that matters, so leave them be.
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TRANSPARENT) != 0) continue;
            if (IsShellSurface(h)) continue; // Start, search, notifications: let those cover us while open
            if (!GetWindowRect(h, out var r)) continue;
            if (r.L < mine.R && r.R > mine.L && r.T < mine.B && r.B > mine.T) return true;
        }
        return false;
    }

    private static bool IsShellSurface(IntPtr h)
    {
        var sb = new System.Text.StringBuilder(64);
        if (GetClassName(h, sb, sb.Capacity) == 0) return false;
        string c = sb.ToString();
        return c is "Windows.UI.Core.CoreWindow" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow" or "TopLevelWindowForOverflowXamlIsland"
            or "NotifyIconOverflowWindow" or "MultitaskingViewFrame" or "ForegroundStaging";
    }

    /// <summary>
    /// A Direct3D app is running in exclusive fullscreen: nothing on the desktop can be shown over it,
    /// topmost or not. The game has to run in borderless/windowed fullscreen for the widget to appear.
    /// </summary>
    public static bool IsExclusiveFullscreenActive()
    {
        try { return SHQueryUserNotificationState(out int state) == 0 && state == QUNS_RUNNING_D3D_FULL_SCREEN; }
        catch { return false; }
    }

    // ===== Win32 =====
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint GW_HWNDPREV = 3;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_HIDEWINDOW = 0x80, SWP_NOOWNERZORDER = 0x200;
    private const int DWMWA_CLOAK = 13, DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, GWL_STYLE = -16, WS_CAPTION = 0x00C00000;
    private const int WS_POPUP = unchecked((int)0x80000000), WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private delegate void WinEventDelegate(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint thread, uint to, bool attach);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")] private static extern bool PeekMessage(out MSG message, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(ref MSG message);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string name, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int show);
    private const int SW_SHOWNA = 8;
    private const uint PM_REMOVE = 1;
    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventDelegate callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
}
