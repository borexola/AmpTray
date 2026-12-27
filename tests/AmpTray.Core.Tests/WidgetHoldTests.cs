using System;
using AmpTray.Overlay;
using AmpTray.Service;
using AmpTray.Ui;
using Xunit;

namespace AmpTray.Tests;

/// <summary>Issue #12: the widgets are held back so that they do not throw a fullscreen game to the desktop.</summary>
public class WidgetHoldTests
{
    private const long Game = 0x1234, OtherGame = 0x5678;

    [Theory]
    [InlineData(false, true, true, true, 2, false)]
    [InlineData(true, false, true, true, 2, false)]
    [InlineData(true, true, false, true, 2, false)]
    [InlineData(true, true, true, false, 2, false)]
    [InlineData(true, true, true, true, 1, false)]
    [InlineData(true, true, true, true, 2, true)]
    public void Emergency_recovery_waits_for_a_visible_warning_and_a_hung_exclusive_game(
        bool warning, bool exclusive, bool fullscreen, bool hung, int checks, bool busy)
    {
        var recovery = new WidgetHold.HungRecovery();
        Assert.False(recovery.TryBegin(Game, warning, exclusive, fullscreen, hung, checks, busy));
        // An ineligible look must not consume the eventual attempt.
        Assert.True(recovery.TryBegin(Game, true, true, true, true, 2, false));
    }

    [Fact]
    public void Desktop_recovery_is_once_per_game_until_every_warning_closes()
    {
        var recovery = new WidgetHold.HungRecovery();
        Assert.False(recovery.TryBegin(0, true, true, true, true, 2, false));
        Assert.True(recovery.TryBegin(Game, true, true, true, true, 2, false));
        Assert.False(recovery.TryBegin(Game, true, false, true, true, 2, false));
        // Switching desktops briefly clears exclusive mode; returning must not create a loop.
        Assert.False(recovery.TryBegin(Game, true, true, true, true, 20, false));
        Assert.True(recovery.TryBegin(OtherGame, true, true, true, true, 2, false));
        recovery.Clear();
        Assert.True(recovery.TryBegin(Game, true, true, true, true, 2, false));
    }

    private static HoldInput Look(bool tick, long front = Game, bool covers = true, bool exclusive = false, bool setting = false, bool alert = false) =>
        new(tick, front, covers, exclusive, setting, alert);

    [Fact]
    public void Exclusive_fullscreen_holds_at_once_and_says_why_once()
    {
        var hold = new WidgetHold();
        // The look right after the game came to the front, not a regular check: no delay before hiding.
        var d = hold.Next(Look(tick: false, exclusive: true));
        Assert.True(d.Hold);
        Assert.False(d.Raise);
        Assert.Equal(HoldReason.Exclusive, d.Started);
        Assert.False(d.Ended);
        Assert.True(hold.Holding);
        Assert.Equal(HoldReason.Exclusive, hold.Reason);

        for (int i = 0; i < 5; i++)
        {
            d = hold.Next(Look(tick: true, exclusive: true));
            Assert.True(d.Hold);
            Assert.False(d.Raise);
            Assert.Equal(HoldReason.None, d.Started); // one start, one line in the log
            Assert.False(d.Ended);
        }
    }

    [Fact]
    public void Exclusive_is_held_without_a_fullscreen_window_in_front_too()
    {
        // Windows reports it while nothing, or something small, is in front: the report alone decides.
        var hold = new WidgetHold();
        Assert.True(hold.Next(Look(tick: true, front: 0, covers: false, exclusive: true)).Hold);
    }

    [Fact]
    public void The_hold_ends_after_two_clear_checks_in_a_row()
    {
        var hold = new WidgetHold();
        hold.Next(Look(tick: true, exclusive: true));

        var d = hold.Next(Look(tick: true));
        Assert.True(d.Hold); // one clear check: still held
        Assert.False(d.Ended);
        d = hold.Next(Look(tick: true));
        Assert.False(d.Hold); // the second: let go
        Assert.True(d.Ended);
        Assert.False(hold.Holding);

        d = hold.Next(Look(tick: true));
        Assert.False(d.Ended); // one end, one line in the log
    }

    [Fact]
    public void A_game_changing_mode_does_not_make_the_widgets_flicker()
    {
        var hold = new WidgetHold();
        hold.Next(Look(tick: true, exclusive: true));
        for (int i = 0; i < 4; i++)
        {
            // Not reported for one check, then reported again: the count starts over each time.
            Assert.True(hold.Next(Look(tick: true)).Hold);
            var d = hold.Next(Look(tick: true, exclusive: true));
            Assert.True(d.Hold);
            Assert.Equal(HoldReason.None, d.Started);
        }
        Assert.True(hold.Next(Look(tick: true)).Hold);
        Assert.False(hold.Next(Look(tick: true)).Hold);
    }

    [Fact]
    public void Only_regular_checks_count_towards_the_end_of_a_hold()
    {
        var hold = new WidgetHold();
        hold.Next(Look(tick: true, exclusive: true));
        // The window in front changing ten times in a moment is not two seconds without exclusive fullscreen.
        for (int i = 0; i < 10; i++) Assert.True(hold.Next(Look(tick: false, front: i % 2 == 0 ? Game : OtherGame, covers: false)).Hold);
        Assert.True(hold.Next(Look(tick: true, covers: false)).Hold);
        var d = hold.Next(Look(tick: true, covers: false));
        Assert.False(d.Hold);
        Assert.True(d.Raise);
    }

    [Fact]
    public void A_fullscreen_window_just_in_front_is_not_raised_over_until_seen_twice()
    {
        // The foreground event can come before the game has entered exclusive mode, and raising then throws it out.
        var hold = new WidgetHold();
        var d = hold.Next(Look(tick: false));
        Assert.False(d.Hold);
        Assert.False(d.Raise);
        Assert.False(hold.Next(Look(tick: false)).Raise); // more looks that are not regular checks do not count
        Assert.False(hold.Next(Look(tick: true)).Raise);  // seen once
        Assert.True(hold.Next(Look(tick: true)).Raise);   // seen twice, not exclusive: a borderless game, about 2 s later than before
        Assert.True(hold.Next(Look(tick: false)).Raise);
        Assert.True(hold.Next(Look(tick: true)).Raise);
    }

    [Fact]
    public void A_fullscreen_window_first_found_by_a_regular_check_counts_from_that_check()
    {
        var hold = new WidgetHold();
        Assert.False(hold.Next(Look(tick: true)).Raise);
        Assert.True(hold.Next(Look(tick: true)).Raise);
    }

    [Fact]
    public void Going_exclusive_while_being_watched_holds_and_the_count_starts_over()
    {
        var hold = new WidgetHold();
        hold.Next(Look(tick: false));
        hold.Next(Look(tick: true));
        var d = hold.Next(Look(tick: true, exclusive: true)); // the game entered exclusive mode within the wait
        Assert.True(d.Hold);
        Assert.False(d.Raise);
        Assert.Equal(HoldReason.Exclusive, d.Started);

        // It leaves exclusive mode and stays in front: two clear checks end the hold, and by then it has also been seen twice.
        Assert.True(hold.Next(Look(tick: true)).Hold);
        d = hold.Next(Look(tick: true));
        Assert.False(d.Hold);
        Assert.True(d.Raise);
    }

    [Fact]
    public void Another_fullscreen_window_in_front_starts_the_wait_again()
    {
        var hold = new WidgetHold();
        hold.Next(Look(tick: true));
        Assert.True(hold.Next(Look(tick: true)).Raise);
        Assert.False(hold.Next(Look(tick: false, front: OtherGame)).Raise);
        Assert.False(hold.Next(Look(tick: true, front: OtherGame)).Raise);
        Assert.True(hold.Next(Look(tick: true, front: OtherGame)).Raise);
        // The same window no longer covering its monitor and then covering it again (windowed to fullscreen) also starts over.
        Assert.True(hold.Next(Look(tick: true, front: OtherGame, covers: false)).Raise);
        Assert.False(hold.Next(Look(tick: false, front: OtherGame)).Raise);
    }

    [Fact]
    public void Nothing_changes_for_ordinary_windows()
    {
        var hold = new WidgetHold();
        foreach (bool tick in new[] { false, true, true, false })
        {
            var d = hold.Next(Look(tick, covers: false));
            Assert.False(d.Hold);
            Assert.True(d.Raise); // raised at once, as always
            Assert.Equal(HoldReason.None, d.Started);
            Assert.False(d.Ended);
        }
        // Nor does the setting do anything without a fullscreen program in front.
        Assert.False(hold.Next(Look(tick: true, covers: false, setting: true)).Hold);
        Assert.True(hold.Next(Look(tick: true, front: 0, covers: false, setting: true)).Raise);
    }

    [Fact]
    public void The_setting_holds_for_any_fullscreen_program_at_once()
    {
        var hold = new WidgetHold();
        var d = hold.Next(Look(tick: false, setting: true));
        Assert.True(d.Hold);
        Assert.False(d.Raise);
        Assert.Equal(HoldReason.Setting, d.Started);
        Assert.Equal(HoldReason.Setting, hold.Reason);

        // Borderless for as long as it likes: held.
        for (int i = 0; i < 5; i++) Assert.True(hold.Next(Look(tick: true, setting: true)).Hold);

        // The game is left: two clear checks, then the widgets are back.
        Assert.True(hold.Next(Look(tick: false, front: 0, covers: false, setting: true)).Hold);
        Assert.True(hold.Next(Look(tick: true, front: 0, covers: false, setting: true)).Hold);
        d = hold.Next(Look(tick: true, front: 0, covers: false, setting: true));
        Assert.False(d.Hold);
        Assert.True(d.Ended);
        Assert.True(d.Raise);
    }

    [Fact]
    public void The_setting_off_leaves_a_borderless_game_alone()
    {
        var hold = new WidgetHold();
        for (int i = 0; i < 5; i++)
        {
            var d = hold.Next(Look(tick: true));
            Assert.False(d.Hold);
            Assert.Equal(HoldReason.None, d.Started);
        }
    }

    [Fact]
    public void Switching_the_setting_off_ends_its_hold_after_two_checks()
    {
        var hold = new WidgetHold();
        hold.Next(Look(tick: true, setting: true));
        Assert.True(hold.Next(Look(tick: true)).Hold);
        var d = hold.Next(Look(tick: true));
        Assert.False(d.Hold);
        Assert.True(d.Raise); // the borderless game has been in front, not exclusive, all along
    }

    [Fact]
    public void Exclusive_is_the_reason_when_both_apply()
    {
        var hold = new WidgetHold();
        Assert.Equal(HoldReason.Exclusive, hold.Next(Look(tick: true, exclusive: true, setting: true)).Started);
    }

    [Fact]
    public void An_alert_that_brings_the_widget_to_the_front_is_never_held()
    {
        var hold = new WidgetHold();
        hold.Next(Look(tick: true, exclusive: true, setting: true));

        // The alert starts in the middle of a hold: the widgets are let go at once, and may be raised.
        var d = hold.Next(Look(tick: false, exclusive: true, setting: true, alert: true));
        Assert.False(d.Hold);
        Assert.True(d.Raise);
        Assert.True(d.Ended);
        Assert.False(hold.Holding);

        for (int i = 0; i < 3; i++)
        {
            d = hold.Next(Look(tick: true, exclusive: true, setting: true, alert: true));
            Assert.False(d.Hold);
            Assert.True(d.Raise);
            Assert.False(d.Ended);
            Assert.Equal(HoldReason.None, d.Started);
        }

        // Acknowledged with the game still there: held again.
        d = hold.Next(Look(tick: false, exclusive: true));
        Assert.True(d.Hold);
        Assert.Equal(HoldReason.Exclusive, d.Started);
    }

    [Fact]
    public void An_alert_also_skips_the_wait_for_a_window_just_in_front()
    {
        var hold = new WidgetHold();
        Assert.False(hold.Next(Look(tick: false)).Raise);
        Assert.True(hold.Next(Look(tick: false, alert: true)).Raise);
    }

    [Fact]
    public void Only_widgets_on_the_monitor_of_the_game_are_concerned()
    {
        var left = (0, 0, 2560, 1440);
        var right = (2560, 0, 4480, 1080);
        Assert.True(WidgetHold.Overlaps((2200, 12, 2492, 640), left));
        Assert.False(WidgetHold.Overlaps((2200, 12, 2492, 640), right));
        Assert.True(WidgetHold.Overlaps((2600, 12, 2892, 640), right));
        Assert.False(WidgetHold.Overlaps((2600, 12, 2892, 640), left));
        // Straddling the edge: on both.
        Assert.True(WidgetHold.Overlaps((2500, 12, 2792, 640), left));
        Assert.True(WidgetHold.Overlaps((2500, 12, 2792, 640), right));
        // Touching the edge is not on it.
        Assert.False(WidgetHold.Overlaps((2560, 0, 2852, 600), left));
        // Nothing in front to tell which monitor: every widget counts.
        Assert.True(WidgetHold.Overlaps((2600, 12, 2892, 640), null));
    }

    private const long Left = 0x10001, Right = 0x10002;

    private static HoldInput On(long monitor, bool tick = true, long front = Game, bool covers = true, bool exclusive = false, bool setting = false) =>
        new(tick, front, covers, exclusive, setting, false, monitor);

    [Fact]
    public void The_hold_is_about_the_monitor_of_the_game_by_its_handle()
    {
        var hold = new WidgetHold();
        hold.Next(On(Left, exclusive: true));
        Assert.Equal(Left, hold.Monitor);
    }

    [Fact]
    public void A_normal_window_in_front_on_another_monitor_does_not_move_an_exclusive_hold()
    {
        var hold = new WidgetHold();
        hold.Next(On(Left, exclusive: true));
        // The user clicked a chat window on the other monitor and Windows still reports the game as exclusive.
        for (int i = 0; i < 3; i++)
        {
            var d = hold.Next(On(Right, front: 0x777, covers: false, exclusive: true));
            Assert.True(d.Hold);
            Assert.Equal(Left, hold.Monitor);
        }
        // Not even a fullscreen window there moves it while exclusive is reported.
        hold.Next(On(Right, front: OtherGame, covers: true, exclusive: true));
        Assert.Equal(Left, hold.Monitor);
        // Nor does the wait for the end of the hold.
        hold.Next(On(Right, front: 0x777, covers: false));
        Assert.True(hold.Holding);
        Assert.Equal(Left, hold.Monitor);
    }

    [Fact]
    public void Exclusive_reported_with_something_else_in_front_holds_every_monitor()
    {
        var hold = new WidgetHold();
        hold.Next(On(Right, front: 0x777, covers: false, exclusive: true));
        Assert.Equal(0, hold.Monitor);
        Assert.True(WidgetHold.Holds(false, hold.Reason, hold.Monitor, Left, (100, 100, 392, 700), null));
        Assert.True(WidgetHold.Holds(false, hold.Reason, hold.Monitor, Right, (2600, 100, 2892, 700), null));
    }

    [Fact]
    public void With_the_setting_alone_the_hold_follows_the_fullscreen_program_in_front()
    {
        var hold = new WidgetHold();
        hold.Next(On(Left, setting: true));
        Assert.Equal(Left, hold.Monitor);
        hold.Next(On(Right, front: OtherGame, setting: true));
        Assert.Equal(Right, hold.Monitor);
        // While it only waits to end it stays where it was.
        hold.Next(On(Left, front: 0x777, covers: false, setting: true));
        Assert.True(hold.Holding);
        Assert.Equal(Right, hold.Monitor);
    }

    [Fact]
    public void A_borderless_hold_that_turns_exclusive_keeps_the_monitor_of_the_game()
    {
        var hold = new WidgetHold();
        hold.Next(On(Left, setting: true));
        hold.Next(On(Left, exclusive: true, setting: true));
        Assert.Equal(HoldReason.Exclusive, hold.Reason);
        Assert.Equal(Left, hold.Monitor);
        hold.Next(On(Right, front: 0x777, covers: false, exclusive: true, setting: true));
        Assert.Equal(Left, hold.Monitor);
    }

    [Fact]
    public void A_held_widget_stays_held_after_the_game_changed_the_resolution()
    {
        // 1920 wide, the widget near the right edge; the game then runs at 1024x768 and the monitor is 1024 wide.
        var widget = (1600, 12, 1892, 640);
        Assert.True(WidgetHold.Holds(false, HoldReason.Exclusive, Left, Left, widget, (0, 0, 1920, 1080)));
        // Already held: geometry no longer matters while exclusive is the reason, whatever Windows now counts it to.
        Assert.True(WidgetHold.Holds(true, HoldReason.Exclusive, Left, Right, widget, (0, 0, 1024, 768)));
        Assert.True(WidgetHold.Holds(true, HoldReason.Exclusive, Left, 0, widget, null));
        // Not held yet and now outside the smaller rectangle: Windows still counts it to that monitor, so it is held.
        Assert.True(WidgetHold.Holds(false, HoldReason.Exclusive, Left, Left, widget, (0, 0, 1024, 768)));
    }

    [Fact]
    public void A_widget_on_another_monitor_is_not_held()
    {
        var other = (2600, 12, 2892, 640);
        Assert.False(WidgetHold.Holds(false, HoldReason.Exclusive, Left, Right, other, (0, 0, 2560, 1440)));
        Assert.False(WidgetHold.Holds(false, HoldReason.Setting, Left, Right, other, (0, 0, 2560, 1440)));
        // Straddling the edge: Windows counts it to the other monitor, but it is over the game's too.
        Assert.True(WidgetHold.Holds(false, HoldReason.Exclusive, Left, Right, (2500, 12, 2792, 640), (0, 0, 2560, 1440)));
        // With the setting a held one is looked at again each time: the hold may have moved to another monitor.
        Assert.False(WidgetHold.Holds(true, HoldReason.Setting, Left, Right, other, (0, 0, 2560, 1440)));
        // No hold, nothing held.
        Assert.False(WidgetHold.Holds(true, HoldReason.None, 0, Left, other, null));
    }

    [Fact]
    public void The_countdown_and_the_frames_interrupt_a_game_in_exclusive_fullscreen()
    {
        // Nothing to do without exclusive fullscreen, or for a window that is not shown.
        Assert.Equal(default, WidgetHold.Urgent(exclusive: false, visible: true, takesKeyboard: true, inFront: false, frontOnSameMonitor: true));
        Assert.Equal(default, WidgetHold.Urgent(exclusive: true, visible: false, takesKeyboard: true, inFront: false, frontOnSameMonitor: true));

        // The countdown: raised whether covered or not, the game made to give up the screen, and made the window in front.
        var countdown = WidgetHold.Urgent(exclusive: true, visible: true, takesKeyboard: true, inFront: false, frontOnSameMonitor: true);
        Assert.True(countdown.Raise);
        Assert.True(countdown.EndExclusive);
        Assert.True(countdown.TakeKeyboard);
        // Already in front, or the window in front is on another monitor: the keyboard is left alone.
        Assert.False(WidgetHold.Urgent(true, true, takesKeyboard: true, inFront: true, frontOnSameMonitor: true).TakeKeyboard);
        Assert.False(WidgetHold.Urgent(true, true, takesKeyboard: true, inFront: false, frontOnSameMonitor: false).TakeKeyboard);

        // A fault frame does not take the keyboard as long as the helper window may do it...
        var frame = WidgetHold.Urgent(exclusive: true, visible: true, takesKeyboard: false, inFront: false, frontOnSameMonitor: true);
        Assert.True(frame.Raise);
        Assert.True(frame.EndExclusive);
        Assert.False(frame.TakeKeyboard);
        Assert.False(WidgetHold.Urgent(true, true, takesKeyboard: false, inFront: false, frontOnSameMonitor: true, checksWithHelper: 1).TakeKeyboard);
        // ...but when two checks later the game still has the screen (Direct3D 9), that is what is left.
        Assert.True(WidgetHold.Urgent(true, true, takesKeyboard: false, inFront: false, frontOnSameMonitor: true, checksWithHelper: 2).TakeKeyboard);
        Assert.False(WidgetHold.Urgent(true, true, takesKeyboard: false, inFront: false, frontOnSameMonitor: false, checksWithHelper: 5).TakeKeyboard);
    }

    [Fact]
    public void A_hold_that_began_on_every_monitor_takes_the_monitor_of_the_game_when_it_is_known()
    {
        var hold = new WidgetHold();
        // Exclusive reported while something else is still in front: every monitor.
        Assert.False(hold.Next(On(Right, front: 0x777, covers: false, exclusive: true)).MonitorFound);
        Assert.Equal(0, hold.Monitor);
        Assert.False(hold.Next(On(Right, front: 0x777, covers: false, exclusive: true)).MonitorFound);
        // The game comes to the front: its monitor, said once.
        var d = hold.Next(On(Left, exclusive: true));
        Assert.True(d.Hold);
        Assert.True(d.MonitorFound);
        Assert.Equal(Left, hold.Monitor);
        Assert.False(hold.Next(On(Left, exclusive: true)).MonitorFound);
        // And from then on it stays there, as for a hold that began with it.
        Assert.False(hold.Next(On(Right, front: OtherGame, covers: true, exclusive: true)).MonitorFound);
        Assert.Equal(Left, hold.Monitor);

        // Looked at afresh (not as "held already"), a widget on the other monitor comes back and one on the game's stays.
        var other = (2600, 12, 2892, 640);
        Assert.True(WidgetHold.Holds(true, HoldReason.Exclusive, Left, Right, other, (0, 0, 2560, 1440)));   // as before: held stays held
        Assert.False(WidgetHold.Holds(false, HoldReason.Exclusive, Left, Right, other, (0, 0, 2560, 1440)));
        Assert.True(WidgetHold.Holds(false, HoldReason.Exclusive, Left, Left, (2200, 12, 2492, 640), (0, 0, 2560, 1440)));
    }

    [Fact]
    public void A_hold_without_a_known_monitor_is_not_given_one_by_a_window_that_is_not_fullscreen()
    {
        var hold = new WidgetHold();
        hold.Next(On(Right, front: 0x777, covers: false, exclusive: true));
        Assert.False(hold.Next(On(Left, front: 0x778, covers: false, exclusive: true)).MonitorFound);
        Assert.Equal(0, hold.Monitor);
        // A fullscreen program in front whose monitor is not known tells nothing either.
        Assert.False(hold.Next(On(0, exclusive: true)).MonitorFound);
        Assert.Equal(0, hold.Monitor);
    }

    [Fact]
    public void A_fault_frame_never_takes_the_keyboard_while_a_countdown_is_open()
    {
        Assert.True(WidgetHold.Urgent(true, true, takesKeyboard: false, inFront: false, frontOnSameMonitor: true, checksWithHelper: 2).TakeKeyboard);
        var frame = WidgetHold.Urgent(true, true, takesKeyboard: false, inFront: false, frontOnSameMonitor: true, checksWithHelper: 5, countdownOpen: true);
        Assert.False(frame.TakeKeyboard);
        Assert.True(frame.Raise);
        Assert.True(frame.EndExclusive);
        // The countdown itself is not held off by being open.
        Assert.True(WidgetHold.Urgent(true, true, takesKeyboard: true, inFront: false, frontOnSameMonitor: true, countdownOpen: true).TakeKeyboard);
    }

    [Fact]
    public void The_place_in_front_is_taken_once_for_each_window_until_exclusive_fullscreen_came_back()
    {
        var once = new WidgetHold.ForegroundOnce();
        once.Look(exclusive: true);
        Assert.True(once.May(0xC0, Game));
        // Every second after that, with the same window in front (a game that did not give way, a window the user works in): no.
        for (int i = 0; i < 5; i++) { once.Look(exclusive: true); Assert.False(once.May(0xC0, Game)); }
        // Another window in front is another matter, once; so is another window of ours.
        Assert.True(once.May(0xC0, OtherGame));
        Assert.False(once.May(0xC0, OtherGame));
        Assert.True(once.May(0xC1, Game));
        // Exclusive fullscreen ended and was taken back: once more.
        once.Look(exclusive: false);
        once.Look(exclusive: true);
        Assert.True(once.May(0xC0, Game));
        Assert.False(once.May(0xC0, Game));
        // A refused request is still an attempt: no per-second retry against the same game.
        for (int i = 0; i < 60; i++) Assert.False(once.May(0xC0, Game));
        // A closed window is forgotten; nothing in front, or no window, is never a reason.
        once.Forget(0xC0);
        Assert.True(once.May(0xC0, Game));
        Assert.False(once.May(0xC0, 0));
        Assert.False(once.May(0, Game));
    }

    [Theory]
    [InlineData(unchecked((int)0x800B0109), true)]  // the root is not trusted (yet)
    [InlineData(unchecked((int)0x800B010A), true)]  // no chain to a trusted root (yet)
    [InlineData(0, false)]
    [InlineData(unchecked((int)0x800B0100), false)] // not signed
    [InlineData(unchecked((int)0x80096010), false)] // the file was changed after signing
    [InlineData(unchecked((int)0x800B0101), false)] // expired
    public void Only_a_root_not_seen_yet_is_asked_again(int result, bool again) =>
        Assert.Equal(again, OverlayCertificate.RootNotSeenYet(result));
}

/// <summary>What counts as a fullscreen program in front: one rule for the overlay window and for holding the widgets back.</summary>
public class FullScreenInFrontTests
{
    private static readonly (int, int, int, int) Monitor = (0, 0, 2560, 1440);

    private static bool Is(bool visible = true, bool minimized = false, bool own = false, bool cloaked = false, string className = "UnrealWindow",
        bool maximized = false, bool caption = false, (int, int, int, int)? window = null) =>
        OverlayWindowPlacement.FullScreenInFront(visible, minimized, own, cloaked, className, maximized, caption, window ?? Monitor, Monitor);

    [Fact]
    public void A_window_over_its_whole_monitor_is_one()
    {
        Assert.True(Is());
        Assert.True(Is(window: (-1, -1, 2561, 1441)));
        Assert.True(Is(caption: true));   // a title bar alone does not matter
        Assert.True(Is(maximized: true)); // nor does maximized without one (borderless maximized)
    }

    [Fact]
    public void What_does_not_count()
    {
        Assert.False(Is(visible: false));
        Assert.False(Is(minimized: true));
        Assert.False(Is(own: true));                         // AmpTray's own full-screen view
        Assert.False(Is(cloaked: true));
        Assert.False(Is(maximized: true, caption: true));    // a maximized window, also where the taskbar hides itself
        Assert.False(Is(window: (-8, -8, 2568, 1400)));      // maximized above the taskbar
        Assert.False(Is(window: (100, 100, 900, 700)));
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("Windows.UI.Core.CoreWindow")]
    [InlineData("Shell_TrayWnd")]
    [InlineData("Shell_SecondaryTrayWnd")]
    [InlineData("XamlExplorerHostIslandWindow")]
    [InlineData("TopLevelWindowForOverflowXamlIsland")]
    [InlineData("NotifyIconOverflowWindow")]
    [InlineData("MultitaskingViewFrame")]
    [InlineData("ForegroundStaging")]
    public void The_desktop_and_Windows_own_surfaces_do_not_count(string className)
    {
        Assert.True(OverlayWindowPlacement.IsShellSurface(className));
        Assert.False(Is(className: className));
    }

    [Theory]
    [InlineData("")]
    [InlineData("progman")]
    [InlineData("UnrealWindow")]
    [InlineData("WindowsForms10.Window.8.app.0.1")]
    public void Other_classes_are_programs(string className)
    {
        Assert.False(OverlayWindowPlacement.IsShellSurface(className));
        Assert.True(Is(className: className));
    }
}

public class HideInFullscreenSettingTests
{
    [Fact]
    public void Off_by_default_and_kept_out_of_the_service_file()
    {
        Assert.False(new Settings().HideInFullscreen);
        // A file from before the setting existed: off, today's behaviour.
        var s = Settings.Normalize(System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"PollMs\": 1000, \"Topmost\": false}")!);
        Assert.False(s.HideInFullscreen);
        Assert.False(s.Topmost);

        string json = System.Text.Json.JsonSerializer.Serialize(new Settings { HideInFullscreen = true });
        Assert.True(Settings.Normalize(System.Text.Json.JsonSerializer.Deserialize<Settings>(json)!).HideInFullscreen);
        Assert.DoesNotContain("Fullscreen", System.Text.Json.JsonSerializer.Serialize(ServiceSettings.FromUser(new Settings { HideInFullscreen = true })));
    }
}

public class AboutVersionTests
{
    [Theory]
    [InlineData("0.0.22.65", "0.0.22.65-beta+9441b33b47115d65ada71f595c7e98192da01744", "0.0.22.65-beta")]
    [InlineData("0.0.22.65", "0.0.22.65-beta", "0.0.22.65-beta")]
    [InlineData("1.2.0.0", "1.2.0-rc.1+abc", "1.2.0-rc.1")]
    // Releases read exactly as before.
    [InlineData("0.0.22.0", "0.0.22+e57bbd049288a4745b3c9fe149a6e38a198bd840", "0.0.22")]
    [InlineData("0.0.22.0", "0.0.22", "0.0.22")]
    [InlineData("0.0.21.6", "0.0.21.6+abc", "0.0.21.6")]
    [InlineData("0.0.22.0", null, "0.0.22")]
    [InlineData("0.0.22.0", "", "0.0.22")]
    // A dash inside the commit part is not a pre-release label, and odd text is left out.
    [InlineData("0.0.22.0", "0.0.22+local-build", "0.0.22")]
    [InlineData("0.0.22.0", "0.0.22-", "0.0.22")]
    [InlineData("0.0.22.0", "0.0.22-be ta", "0.0.22")]
    [InlineData("0.0.22.0", "0.0.22-<b>", "0.0.22")]
    [InlineData("0.0.22.0", "0.0.22-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "0.0.22")]
    public void About_names_a_test_build_and_leaves_a_release_as_it_was(string version, string? informational, string shown)
    {
        Assert.Equal(shown, UpdateChecker.Display(Version.Parse(version), informational));
    }

    [Fact]
    public void The_update_check_still_compares_numbers_only()
    {
        Assert.True(UpdateChecker.TryParseVersion("v0.0.22.65-beta", out var v));
        Assert.Equal(new Version(0, 0, 22, 65), v);
        Assert.StartsWith(UpdateChecker.Display(UpdateChecker.Current), UpdateChecker.CurrentDisplay);
    }
}
