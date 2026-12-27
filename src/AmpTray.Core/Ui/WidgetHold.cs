using System;

namespace AmpTray.Ui;

/// <summary>Why the widgets are held back.</summary>
public enum HoldReason
{
    None,
    /// <summary>Windows reports a program in exclusive fullscreen.</summary>
    Exclusive,
    /// <summary>"Hide in fullscreen games" is on and a fullscreen program is in front.</summary>
    Setting,
}

/// <summary>What one look at the screen found.</summary>
/// <param name="Tick">A regular check (about once a second), as opposed to a look right after the window in front changed. Only regular checks count towards "in a row".</param>
/// <param name="Front">The window in front (its handle), 0 for none.</param>
/// <param name="CoversMonitor">That window is a fullscreen program by <see cref="AmpTray.Overlay.OverlayWindowPlacement.FullScreenInFront"/>.</param>
/// <param name="Exclusive">Windows reports exclusive fullscreen.</param>
/// <param name="HideInFullscreen">The user's "Hide in fullscreen games".</param>
/// <param name="AlertInFront">A fault alert is active and "Bring widget to front" is on: safety comes first, nothing is held.</param>
/// <param name="FrontMonitor">The monitor that window is on (its handle), 0 when not known.</param>
public readonly record struct HoldInput(bool Tick, long Front, bool CoversMonitor, bool Exclusive, bool HideInFullscreen, bool AlertInFront, long FrontMonitor = 0);

/// <summary>What to do with the widgets on the monitor of the window in front. Widgets on other monitors, the fault frames and the countdown are never affected.</summary>
/// <param name="Hold">Keep them off screen: neither shown nor raised.</param>
/// <param name="Raise">They may be put back above the window in front when it covers them.</param>
/// <param name="Started">A hold began with this look, and why (None otherwise).</param>
/// <param name="Ended">A hold ended with this look.</param>
/// <param name="MonitorFound">A hold that began on every monitor (the game's was not known) has its monitor with this look: every widget is looked at afresh, and those on other monitors come back.</param>
public readonly record struct HoldDecision(bool Hold, bool Raise, HoldReason Started, bool Ended, bool MonitorFound = false);

/// <summary>
/// Decides when the floating widgets are held back so that they do not throw a fullscreen game to the desktop (issue #12).
/// Raising or showing a window over a game in exclusive fullscreen makes Windows take the screen away from the game.
/// <list type="bullet">
/// <item>Exclusive fullscreen reported, or the setting on with a fullscreen program in front: hold at once.</item>
/// <item>The hold ends after <see cref="ClearChecks"/> regular checks in a row without that, so a game changing mode does not make the widgets flicker.</item>
/// <item>A fullscreen window that has only just come to the front may be about to go exclusive: the widgets are not raised above it
/// until it has been seen there, not exclusive, on <see cref="SeenChecks"/> regular checks in a row.</item>
/// <item>An alert that brings the widget to the front overrides all of it.</item>
/// </list>
/// "Held" is a state of its own: it knows nothing of what the user chose to show or hide.
/// </summary>
public sealed class WidgetHold
{
    public const int ClearChecks = 2, SeenChecks = 2;

    private int _clear, _seen;
    private long _front;

    public bool Holding { get; private set; }
    public HoldReason Reason { get; private set; }

    /// <summary>
    /// The monitor the hold is about (its handle; 0: every monitor). It is the monitor of the game, kept by its handle
    /// because the game may change the resolution, and with it the monitor's rectangle. While exclusive fullscreen is
    /// reported it stays the one the hold began on: a normal window coming to the front on another monitor does not
    /// move the hold there (and let the widget go over the game). With the setting alone it follows the fullscreen
    /// program in front. A hold that began without a known monitor takes the game's as soon as a fullscreen program
    /// is in front (<see cref="HoldDecision.MonitorFound"/>).
    /// </summary>
    public long Monitor { get; private set; }

    public HoldDecision Next(in HoldInput i)
    {
        // How long the fullscreen window in front has been watched there without going exclusive.
        if (!i.CoversMonitor) { _front = 0; _seen = 0; }
        else
        {
            if (i.Front != _front) { _front = i.Front; _seen = 0; }
            if (i.Exclusive) _seen = 0;
            else if (i.Tick && _seen < SeenChecks) _seen++;
        }

        if (i.AlertInFront)
        {
            bool was = Holding;
            Holding = false;
            Reason = HoldReason.None;
            _clear = 0;
            return new HoldDecision(false, true, HoldReason.None, was);
        }

        var want = i.Exclusive ? HoldReason.Exclusive : i.HideInFullscreen && i.CoversMonitor ? HoldReason.Setting : HoldReason.None;
        if (want != HoldReason.None)
        {
            var started = Holding ? HoldReason.None : want;
            // The fullscreen program in front tells which monitor; exclusive reported with something else in front
            // tells nothing, and then every monitor is held.
            bool found = false;
            if (!Holding) Monitor = i.CoversMonitor ? i.FrontMonitor : 0;
            else if (want == HoldReason.Setting || (Reason == HoldReason.Setting && i.CoversMonitor)) Monitor = i.FrontMonitor;
            else if (Monitor == 0 && i.CoversMonitor && i.FrontMonitor != 0) { Monitor = i.FrontMonitor; found = true; }
            Holding = true;
            Reason = want;
            _clear = 0;
            return new HoldDecision(true, false, started, false, found);
        }

        if (Holding)
        {
            if (!i.Tick || ++_clear < ClearChecks) return new HoldDecision(true, false, HoldReason.None, false);
            Holding = false;
            Reason = HoldReason.None;
            _clear = 0;
            return new HoldDecision(false, !i.CoversMonitor || _seen >= SeenChecks, HoldReason.None, true);
        }

        return new HoldDecision(false, !i.CoversMonitor || _seen >= SeenChecks, HoldReason.None, false);
    }

    /// <summary>
    /// Whether a widget is (kept) held while a hold runs. One that is on the hold's monitor is: by the monitor's handle
    /// or by overlapping its rectangle. One already held stays held for as long as exclusive fullscreen is reported,
    /// wherever the monitors' rectangles are now: the game changing the resolution must not put it back on screen.
    /// </summary>
    /// <param name="held">Held already.</param>
    /// <param name="reason">Why the hold runs now.</param>
    /// <param name="holdMonitor">The hold's monitor (0: every monitor).</param>
    /// <param name="windowMonitor">The monitor Windows counts the widget to (0: not known).</param>
    /// <param name="window">The widget's rectangle.</param>
    /// <param name="monitor">The hold monitor's rectangle now (null: not known).</param>
    public static bool Holds(bool held, HoldReason reason, long holdMonitor, long windowMonitor, (int L, int T, int R, int B) window, (int L, int T, int R, int B)? monitor)
    {
        if (reason == HoldReason.None) return false;
        if (held && reason == HoldReason.Exclusive) return true;
        if (holdMonitor == 0) return true;
        if (windowMonitor != 0 && windowMonitor == holdMonitor) return true;
        return monitor is { } m && Overlaps(window, m);
    }

    /// <summary>What to do, at one look, for a window that must be seen whatever runs: the shutdown countdown, the fault frames.</summary>
    /// <param name="Raise">Put it above everything again (always-on-top order, no activation), covered or not.</param>
    /// <param name="EndExclusive">Show the small plain helper window on its monitor: Windows then takes the screen back from the game.</param>
    /// <param name="TakeKeyboard">Make it the window in front: what ends exclusive fullscreen for a Direct3D 9 game.</param>
    public readonly record struct UrgentAction(bool Raise, bool EndExclusive, bool TakeKeyboard);

    /// <summary>
    /// A window that must be seen, while exclusive fullscreen is reported: nothing of the desktop is on screen then, so
    /// the game is interrupted for it. Measured: such a window is layered, and whatever is done to a layered window the
    /// game keeps the screen; a plain always-on-top window shown over a Direct3D 11 game ends it, and a Direct3D 9 game
    /// gives the screen up only when it stops being the window in front. The keyboard is taken at once for a window that
    /// takes it anyway (the countdown); for one that never does (a fault frame) only when the helper window has not
    /// ended exclusive fullscreen after <see cref="HelperChecks"/> regular checks, and never while a countdown is open
    /// (the keyboard is the countdown's: Esc and Enter must reach it). Only ever from a window on the same monitor.
    /// </summary>
    /// <param name="checksWithHelper">Regular checks in a row that found exclusive fullscreen still reported with the helper window up.</param>
    /// <param name="countdownOpen">A window that takes the keyboard (the countdown) is open.</param>
    public static UrgentAction Urgent(bool exclusive, bool visible, bool takesKeyboard, bool inFront, bool frontOnSameMonitor, int checksWithHelper = 0, bool countdownOpen = false) =>
        !exclusive || !visible ? default
        : new UrgentAction(true, true, !inFront && frontOnSameMonitor && (takesKeyboard || (checksWithHelper >= HelperChecks && !countdownOpen)));

    public const int HelperChecks = 2;

    /// <summary>
    /// The last resort for an urgent warning: interrupt a hung exclusive game by briefly changing desktops.
    /// Only after the ordinary helper had time to work, never for a responsive/borderless game, and at most
    /// once per game while warnings remain open. A transient end of exclusive mode must not rearm it.
    /// </summary>
    public sealed class HungRecovery
    {
        private readonly System.Collections.Generic.HashSet<long> _attempted = new();

        public bool TryBegin(long game, bool warningVisible, bool exclusive, bool fullscreen, bool hung, int helperChecks, bool busy) =>
            game != 0 && warningVisible && exclusive && fullscreen && hung && helperChecks >= HelperChecks && !busy
            && _attempted.Add(game);

        /// <summary>All urgent warnings closed: a later warning is a new episode.</summary>
        public void Clear() => _attempted.Clear();
    }

    /// <summary>
    /// Taking the place in front from another program is done once for each pair of our window and the window in front:
    /// again only after exclusive fullscreen was seen to end and is reported anew (the game took the screen back). So a
    /// window the user works in, or a game that did not give way, is not interrupted every second.
    /// </summary>
    public sealed class ForegroundOnce
    {
        private readonly System.Collections.Generic.HashSet<(long Window, long Front)> _taken = new();

        /// <summary>One look: <paramref name="exclusive"/> not reported forgets everything.</summary>
        public void Look(bool exclusive) { if (!exclusive) _taken.Clear(); }

        /// <summary>True the first time for this pair since exclusive fullscreen was last seen to end.</summary>
        public bool May(long window, long front) => window != 0 && front != 0 && _taken.Add((window, front));

        /// <summary>Our window closed.</summary>
        public void Forget(long window) => _taken.RemoveWhere(x => x.Window == window);
    }

    /// <summary>
    /// The window is on (overlaps) the monitor. Without a monitor (nothing in front to tell which) every window counts.
    /// Rectangles are in screen pixels: left, top, right, bottom.
    /// </summary>
    public static bool Overlaps((int L, int T, int R, int B) window, (int L, int T, int R, int B)? monitor) =>
        monitor is not { } m || (window.L < m.R && window.R > m.L && window.T < m.B && window.B > m.T);
}
