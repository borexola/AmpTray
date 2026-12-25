using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

/// <summary>
/// What the widget may conclude about the background service, and who reads the PSU. "Could not
/// tell" must never read as "not running", and an old answer must never start a second reader.
/// </summary>
public sealed class ServiceStatusTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(20), Never = TimeSpan.FromMinutes(10);

    // The system the tests stand in for: what it would answer (-1 cannot tell, 0 stopped, 1 running),
    // how often it was asked, and a gate that holds a question back for as long as it is closed.
    private int _system = -1, _asked;
    private readonly ManualResetEventSlim _gate = new(true);

    private void SystemSays(bool? running) => Volatile.Write(ref _system, running == null ? -1 : running.Value ? 1 : 0);
    private int Asked => Volatile.Read(ref _asked);

    private bool? Ask()
    {
        Interlocked.Increment(ref _asked);
        _gate.Wait(TimeSpan.FromSeconds(20));
        return Volatile.Read(ref _system) switch { 0 => false, 1 => true, _ => null };
    }

    public void Dispose() => _gate.Set();

    private static void Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), what);
            Thread.Sleep(5);
        }
    }

    /// <summary>Holds for a while, and not only at one glance.</summary>
    private static void Stays(Func<bool> condition, string what, int ms = 250)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Assert.True(condition(), what);
            Thread.Sleep(5);
        } while (clock.ElapsedMilliseconds < ms);
    }

    [Fact]
    public void Before_any_answer_nothing_is_known_and_nobody_waits()
    {
        _gate.Reset(); // the question does not return
        SystemSays(false);
        using var status = new ServiceStatus(Ask, Soon, Soon);
        int updates = 0;
        status.Updated += () => Interlocked.Increment(ref updates);
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
        {
            Assert.Null(status.LastKnown());
            Assert.False(status.StoppedSince(0));
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
        Until(() => Asked >= 1, "not asked");
        Thread.Sleep(50);
        Assert.Equal(1, Asked); // one question, not one per call
        Assert.Equal(0, Volatile.Read(ref updates));
        _gate.Set();
        Until(() => status.LastKnown() == false && Volatile.Read(ref updates) >= 1, "the answer never arrived");
        Assert.True(status.StoppedSince(0));
    }

    [Fact]
    public void A_question_that_fails_is_not_an_answer()
    {
        // Asking fails: at first, and again after a definite answer.
        using var status = new ServiceStatus(Ask, Soon, Soon);
        int updates = 0;
        status.Updated += () => Interlocked.Increment(ref updates);
        Until(() => { status.LastKnown(); return Asked >= 3; }, "not asked again after a failure");
        Assert.Null(status.LastKnown()); // never "not running"
        Assert.Equal(0, Volatile.Read(ref updates));

        SystemSays(false);
        Until(() => status.LastKnown() == false && Volatile.Read(ref updates) >= 1, "no definite answer");

        SystemSays(null); // asking fails again, or the service is on its way down
        int before = Asked;
        Until(() => { status.LastKnown(); return Asked >= before + 3; }, "not asked again");
        Assert.False(status.LastKnown()); // what was known stands...
        Thread.Sleep(150);
        Assert.Null(status.LastKnown(TimeSpan.FromMilliseconds(100))); // ...but it is not a recent answer any more
        Assert.False(status.LastKnown(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void A_running_service_whose_status_cannot_be_read_any_more_is_still_running_but_not_recently()
    {
        SystemSays(true);
        using var status = new ServiceStatus(Ask, Soon, Soon);
        Until(() => status.LastKnown() == true, "no answer");
        SystemSays(null); // stopping, or the question fails
        int before = Asked;
        Until(() => { status.LastKnown(); return Asked >= before + 3; }, "not asked again");
        Assert.True(status.LastKnown());
        Thread.Sleep(150);
        // "Will the service shut the PC down?" Only a recent "running" says yes.
        Assert.Null(status.LastKnown(TimeSpan.FromMilliseconds(100)));
        SystemSays(false);
        Until(() => status.LastKnown() == false, "the stop was never seen");
    }

    [Fact]
    public void An_answer_is_as_old_as_its_question()
    {
        // The system answers "running" at once, but the answer is held up for 400 ms on its way back
        // (in that time the service may have stopped). It must not count as a fresh answer.
        SystemSays(true);
        _gate.Reset();
        using var status = new ServiceStatus(Ask, Never, Never);
        Assert.Null(status.LastKnown());
        Until(() => Asked == 1, "not asked");
        Thread.Sleep(400);
        _gate.Set();
        Until(() => status.LastKnown() == true, "no answer");
        Assert.Null(status.LastKnown(TimeSpan.FromMilliseconds(300)));
        Assert.True(status.LastKnown(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void Every_definite_answer_is_announced_and_refreshes_the_age()
    {
        SystemSays(false);
        using var status = new ServiceStatus(Ask, Soon, Soon);
        int updates = 0;
        status.Updated += () => Interlocked.Increment(ref updates);
        Until(() => { status.LastKnown(); return Volatile.Read(ref updates) >= 3; }, "answers were not announced");
        Thread.Sleep(100);
        Until(() => status.LastKnown(TimeSpan.FromMilliseconds(80)) == false, "the answer was not refreshed");
        SystemSays(true);
        Until(() => status.LastKnown() == true, "the start was never seen");
    }

    [Fact]
    public void After_an_install_or_removal_nothing_is_known_until_the_system_answers_a_new_question()
    {
        SystemSays(true);
        using var status = new ServiceStatus(Ask, Never, Soon);
        int updates = 0;
        status.Updated += () => Interlocked.Increment(ref updates);
        Until(() => status.LastKnown() == true && Volatile.Read(ref updates) == 1, "no answer");
        Assert.Equal(1, Asked);

        _gate.Reset(); // the question put after the removal does not return
        SystemSays(false);
        status.Invalidate();
        Assert.Equal(2, Volatile.Read(ref updates)); // announced at once, on the caller's thread
        Until(() => Asked == 2, "the question was not put again");
        Stays(() => status.LastKnown() == null && status.LastKnown(TimeSpan.FromSeconds(30)) == null && !status.StoppedSince(0),
            "something was concluded without an answer");
        _gate.Set();
        Until(() => status.LastKnown() == false && Volatile.Read(ref updates) >= 3, "no answer after the removal");
    }

    [Fact]
    public void An_answer_asked_for_before_an_install_is_thrown_away()
    {
        // The first question is under way when the service is installed; it comes back with "stopped",
        // which was true when it was asked. The question put after the install gets "running".
        using var under_way = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        int questions = 0;
        using var status = new ServiceStatus(() =>
        {
            if (Interlocked.Increment(ref questions) > 1) return true;
            under_way.Set();
            release.Wait(TimeSpan.FromSeconds(20));
            return false;
        }, Never, Never);
        var seen = new ConcurrentQueue<bool?>();
        status.Updated += () => seen.Enqueue(status.LastKnown());
        Assert.Null(status.LastKnown());
        Assert.True(under_way.Wait(TimeSpan.FromSeconds(10)));
        status.Invalidate();
        release.Set();
        Until(() => status.LastKnown() == true, "the question was not put again after the stale answer");
        Assert.Equal(2, Volatile.Read(ref questions));
        Assert.DoesNotContain(false, seen); // "stopped" was never what was known, not even for a moment
        Assert.False(status.StoppedSince(0));
    }

    [Fact]
    public void Only_a_stopped_answer_to_a_question_put_afterwards_counts_as_stopped_since()
    {
        SystemSays(false);
        using var status = new ServiceStatus(Ask, Never, Never);
        Until(() => status.LastKnown() == false, "no answer");
        _gate.Reset();
        long since = Stopwatch.GetTimestamp();
        Stays(() => !status.StoppedSince(since) && status.LastKnown() == false, "an older answer was taken for a new one");
        Assert.Equal(2, Asked); // asked again, once
        _gate.Set();
        Until(() => status.StoppedSince(since), "the new answer was not taken");

        SystemSays(true);
        since = Stopwatch.GetTimestamp();
        Assert.False(status.StoppedSince(since));
        Until(() => status.LastKnown() == true, "no answer");
        int asked = Asked;
        Stays(() => !status.StoppedSince(since), "running was taken for stopped");
        Assert.Equal(asked, Asked); // a definite "running" is not asked over and over
    }

    // ---- who reads the PSU

    private PsuOwnership Owner(out ServiceStatus status, TimeSpan? refresh = null)
    {
        status = new ServiceStatus(Ask, refresh ?? Soon, Soon);
        return new PsuOwnership(status);
    }

    [Fact]
    public void The_widget_never_waits_and_leaves_the_psu_alone_while_nothing_is_known()
    {
        _gate.Reset();
        SystemSays(false);
        var owner = Owner(out var status);
        using (status)
        {
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++) Assert.True(owner.ServiceReads("A"));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
            _gate.Set();
            Until(() => !owner.ServiceReads("A"), "the widget never took the PSU of a PC without the service");
        }
    }

    [Fact]
    public void A_failed_first_question_does_not_start_the_widgets_reader()
    {
        // The service runs and reads the PSU; the widget's questions fail.
        var owner = Owner(out var status);
        using (status)
        {
            Stays(() => owner.ServiceReads("A"), "a failed question was read as 'no service'");
            Until(() => { owner.ServiceReads("A"); return Asked >= 3; }, "the question was not put again");
            Assert.True(owner.ServiceReads("A"));
        }
    }

    [Fact]
    public void An_old_stopped_answer_does_not_start_the_widgets_reader()
    {
        // Known: stopped, while PSU monitoring is off in the widget. The service is then started by
        // someone else and questions fail from there on. Now the user switches PSU monitoring on.
        SystemSays(false);
        var owner = Owner(out var status);
        using (status)
        {
            Until(() => status.LastKnown() == false, "no answer");
            SystemSays(null);
            int before = Asked;
            Until(() => { status.LastKnown(); return Asked >= before + 2; }, "not asked again");
            Assert.False(status.LastKnown()); // the old answer is still what is known
            Stays(() => owner.ServiceReads("A"), "the widget started reading on an old answer");
            SystemSays(false); // the system's word, given after the widget wanted to start
            Until(() => !owner.ServiceReads("A"), "the widget never started");
        }
    }

    [Fact]
    public void A_reader_that_is_rightly_there_keeps_the_psu_through_failed_questions()
    {
        SystemSays(false);
        var owner = Owner(out var status);
        using (status)
        {
            Until(() => !owner.ServiceReads("A"), "the widget never started");
            SystemSays(null);
            int before = Asked;
            Until(() => { owner.ServiceReads("A"); return Asked >= before + 3; }, "not asked again");
            Stays(() => !owner.ServiceReads("A"), "a failed question took the PSU from the widget");
        }
    }

    [Fact]
    public void The_widget_lets_go_when_the_service_runs_and_needs_a_new_answer_to_start_again()
    {
        SystemSays(false);
        var owner = Owner(out var status);
        using (status)
        {
            Until(() => !owner.ServiceReads("A"), "the widget never started");
            SystemSays(true);
            Until(() => owner.ServiceReads("A"), "the widget kept the PSU beside a running service");
            SystemSays(null); // the service goes down; its state cannot be read
            Stays(() => owner.ServiceReads("A"), "the widget started again without an answer");
            SystemSays(false);
            Until(() => !owner.ServiceReads("A"), "the widget never started again");
        }
    }

    [Fact]
    public void After_an_install_the_widget_lets_go_at_once_even_when_the_next_question_hangs()
    {
        SystemSays(false);
        var owner = Owner(out var status, Never);
        using (status)
        {
            Until(() => !owner.ServiceReads("A"), "the widget never started");
            int before = Asked;
            _gate.Reset();
            SystemSays(true);
            status.Invalidate(); // the installer has run
            Assert.True(owner.ServiceReads("A")); // at once, with no answer yet
            Until(() => Asked > before, "no question was put after the install");
            Stays(() => owner.ServiceReads("A"), "the widget kept reading beside a service that was just installed");
        }
    }

    [Fact]
    public void After_a_removal_the_widget_starts_only_when_the_system_confirms_the_service_is_gone()
    {
        SystemSays(true);
        var owner = Owner(out var status);
        using (status)
        {
            Until(() => status.LastKnown() == true, "no answer");
            Assert.True(owner.ServiceReads("A"));
            SystemSays(null); // removal reported success, but the service is still stopping
            status.Invalidate();
            Stays(() => owner.ServiceReads("A"), "the widget started on the installer's word");
            SystemSays(false);
            Until(() => !owner.ServiceReads("A"), "the widget never took over after the removal");
        }
    }

    [Fact]
    public void Selecting_another_device_while_waiting_to_start_needs_an_answer_of_its_own()
    {
        // The widget wants device A and its question is under way when the user selects B. The
        // answer to that question was asked for A's sake, before B was wanted.
        SystemSays(false);
        _gate.Reset();
        var owner = Owner(out var status, Never);
        using (status)
        {
            Assert.True(owner.ServiceReads("A"));
            Until(() => Asked == 1, "not asked");
            Assert.True(owner.ServiceReads("B"));
            _gate.Set();
            Until(() => status.LastKnown() == false, "no answer");
            _gate.Reset(); // B's own question is held back
            Stays(() => owner.ServiceReads("B") && status.LastKnown() == false, "B was opened on the answer asked for before it was selected");
            Until(() => Asked >= 2, "no question was put for B");
            _gate.Set();
            Until(() => !owner.ServiceReads("B"), "B was never opened");
        }
    }

    [Fact]
    public void Another_device_and_switching_monitoring_off_and_on_are_starting_again()
    {
        SystemSays(false);
        var owner = Owner(out var status, Never);
        using (status)
        {
            Until(() => !owner.ServiceReads("A"), "the widget never started");
            Assert.False(owner.ServiceReads("A"));

            // Ids are compared as the PSU monitor compares them (exactly): what makes the monitor open
            // a device anew, even a change of case only, needs a new answer.
            _gate.Reset();
            Stays(() => owner.ServiceReads("a"), "a device the monitor opens anew was opened on the old answer");
            _gate.Set();
            Until(() => !owner.ServiceReads("a"), "the device was never opened");

            _gate.Reset();
            Stays(() => owner.ServiceReads("B"), "another device was opened on the old answer");
            _gate.Set();
            Until(() => !owner.ServiceReads("B"), "the other device was never opened");

            owner.Release(); // PSU monitoring switched off, then on again
            _gate.Reset();
            Stays(() => owner.ServiceReads("B"), "the reader was started again on the old answer");
            _gate.Set();
            Until(() => !owner.ServiceReads("B"), "the reader was never started again");
        }
    }
}
