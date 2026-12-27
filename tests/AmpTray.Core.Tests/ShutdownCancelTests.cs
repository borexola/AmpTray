using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using AmpTray.Platform;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

/// <summary>
/// A shutdown cancelled in the widget, and the shutdown log: nothing on the way may hold up the
/// caller (the widget's UI thread, or the thread about to issue a protective shutdown).
/// </summary>
public sealed class ShutdownCancelTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly Action<string, string> _append = PcShutdown.AppendLog;
    private readonly IPlatform _platform = PlatformServices.Current;
    private readonly string? _dryRun = Environment.GetEnvironmentVariable("WIREVIEW_SHUTDOWN_DRYRUN");
    private readonly ManualResetEventSlim _release = new(false);
    private readonly TimeSpan _window = ServiceStandDown.Window;

    public ShutdownCancelTests()
    {
        // The writer and the stand-down bookkeeping are shared by the whole process: start from rest.
        Assert.True(PcShutdown.FlushLog(TimeSpan.FromSeconds(10)));
        Assert.True(ServiceStandDown.Finish(TimeSpan.FromSeconds(10)));
    }

    public void Dispose()
    {
        _release.Set(); // nothing a test left stuck stays stuck
        PcShutdown.AppendLog = _append;
        PlatformServices.Current = _platform;
        ServiceStandDown.Window = _window;
        Environment.SetEnvironmentVariable("WIREVIEW_SHUTDOWN_DRYRUN", _dryRun);
        Assert.True(PcShutdown.FlushLog(TimeSpan.FromSeconds(10)), "the shutdown log's writer did not come back");
        Assert.True(ServiceStandDown.Finish(TimeSpan.FromSeconds(10)), "a stand-down never finished");
        _dir.Dispose();
    }

    /// <summary>Reads the log without getting in the writer's way (on Windows a plain read refuses its append meanwhile).</summary>
    private string[] Lines()
    {
        try
        {
            using var file = new FileStream(PcShutdown.LogFile(_dir.Path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        }
        catch (IOException) { return Array.Empty<string>(); }
    }

    /// <summary>The lines without their time stamps.</summary>
    private string[] Texts() => Lines().Select(l => l[(l.IndexOf("  ") + 2)..]).ToArray();

    private static void Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), what);
            Thread.Sleep(5);
        }
    }

    private static TimeSpan Time(Action action)
    {
        var clock = Stopwatch.StartNew();
        action();
        return clock.Elapsed;
    }

    /// <summary>A margin for a loaded machine: these bounds are about seconds against "never", not about milliseconds.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    // ---- the shutdown log

    [Fact]
    public void A_line_is_in_the_file_when_Log_returns_and_lines_keep_their_order()
    {
        for (int i = 0; i < 20; i++)
        {
            PcShutdown.Log(_dir.Path, "line " + i);
            Assert.Equal("line " + i, Texts()[^1]); // no waiting: it is there already
        }
        Assert.Equal(Enumerable.Range(0, 20).Select(i => "line " + i), Texts());
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d  line 0$", Lines()[0]);
    }

    [Fact]
    public void A_folder_that_does_not_answer_holds_callers_up_for_the_wait_and_no_longer()
    {
        using var writing = new ManualResetEventSlim(false);
        int appends = 0;
        PcShutdown.AppendLog = (folder, text) =>
        {
            if (Interlocked.Increment(ref appends) == 1)
            {
                writing.Set();
                _release.Wait(TimeSpan.FromSeconds(30)); // the first write hangs
            }
            _append(folder, text);
        };
        var clock = Stopwatch.StartNew();
        PcShutdown.Log(_dir.Path, "SHUTDOWN: first");
        Assert.InRange(clock.Elapsed, PcShutdown.LogWait - TimeSpan.FromMilliseconds(50), PcShutdown.LogWait + Slack);
        Assert.True(writing.Wait(TimeSpan.FromSeconds(10)), "the writer never took the line");
        // Fifty more callers: together they wait no longer than what was left of that one wait.
        for (int i = 0; i < 50; i++) PcShutdown.Log(_dir.Path, "later " + i);
        Assert.True(clock.Elapsed < PcShutdown.LogWait + PcShutdown.LogWait + Slack, clock.Elapsed.ToString());
        Assert.Empty(Lines());

        _release.Set();
        Assert.True(PcShutdown.FlushLog(TimeSpan.FromSeconds(10)));
        Assert.Equal(new[] { "SHUTDOWN: first" }.Concat(Enumerable.Range(0, 50).Select(i => "later " + i)), Texts()); // in the order of the calls
        // And now that it answers again, a line is on disk when Log returns, as before.
        PcShutdown.Log(_dir.Path, "after");
        Assert.Equal("after", Texts()[^1]);
    }

    private sealed class FakePlatform(IPlatform inner, Func<int, string, bool> startShutdown) : IPlatform
    {
        public IReadOnlyCollection<UsbSerialPort> FindUsbSerialPorts(ushort vendorId, ushort productId) => inner.FindUsbSerialPorts(vendorId, productId);
        public IDeviceLock? OpenDeviceLock(out string? problem) => inner.OpenDeviceLock(out problem);
        public bool StartShutdown(int delaySeconds, string comment, Action<string> onFailure) => startShutdown(delaySeconds, comment);
        public void AbortShutdown() { }
        public IFpsSource CreateFpsSource() => inner.CreateFpsSource();
        public void TrimMemory() { }
    }

    [Fact]
    public void A_shutdown_is_issued_although_its_log_line_cannot_be_written()
    {
        Environment.SetEnvironmentVariable("WIREVIEW_SHUTDOWN_DRYRUN", null); // the real path, with a platform that only records
        var issued = new ConcurrentQueue<(int Delay, string Comment)>();
        PlatformServices.Current = new FakePlatform(_platform, (delay, comment) => { issued.Enqueue((delay, comment)); return true; });
        PcShutdown.AppendLog = (_, _) => _release.Wait(TimeSpan.FromSeconds(30));

        bool started = false;
        TimeSpan took = Time(() => started = PcShutdown.Execute("PSU rule", _dir.Path, 30, _ => { }));
        Assert.True(started);
        Assert.True(took < PcShutdown.LogWait + Slack, took.ToString());
        var shutdown = Assert.Single(issued); // the platform was told to shut down, log or no log
        Assert.Equal(30, shutdown.Delay);
        Assert.Contains("PSU rule", shutdown.Comment);
    }

    [Fact]
    public void A_reader_that_has_the_log_open_for_a_moment_does_not_cost_a_line()
    {
        PcShutdown.Log(_dir.Path, "first");
        // What a viewer does on Windows: open for reading without sharing for writing. It lets go
        // when the writer has been refused once.
        var viewer = new FileStream(PcShutdown.LogFile(_dir.Path), FileMode.Open, FileAccess.Read, FileShare.Read);
        int refused = 0;
        try
        {
            PcShutdown.AppendLogLine(_dir.Path, "2026-01-01 00:00:00  second" + Environment.NewLine, () =>
            {
                Interlocked.Increment(ref refused);
                viewer.Dispose();
            });
        }
        finally { viewer.Dispose(); }
        Assert.Equal(new[] { "first", "second" }, Texts());
        // Only Windows refuses; elsewhere the append goes through the first time.
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 0, refused);
    }

    [Fact]
    public void A_line_that_cannot_be_written_does_not_cost_the_next_one()
    {
        int appends = 0;
        PcShutdown.AppendLog = (folder, text) =>
        {
            if (Interlocked.Increment(ref appends) == 1) throw new IOException("disk full");
            _append(folder, text);
        };
        PcShutdown.Log(_dir.Path, "lost");
        PcShutdown.Log(_dir.Path, "kept");
        Assert.Equal(new[] { "kept" }, Texts());
    }

    [Fact]
    public void Lines_behind_a_stuck_writer_are_bounded()
    {
        PcShutdown.AppendLog = (folder, text) => { _release.Wait(TimeSpan.FromSeconds(30)); _append(folder, text); };
        TimeSpan took = Time(() => { for (int i = 0; i < 2000; i++) PcShutdown.Log(_dir.Path, "line " + i); });
        Assert.True(took < PcShutdown.LogWait + Slack, took.ToString());
        _release.Set();
        Assert.True(PcShutdown.FlushLog(TimeSpan.FromSeconds(20)));
        // The line the writer was on, and a full queue behind it, in order; the rest were refused.
        Assert.Equal(Enumerable.Range(0, PcShutdown.LogQueueLimit + 1).Select(i => "line " + i), Texts());
    }

    [Fact]
    public void An_event_log_entry_never_holds_the_caller_up_and_entries_keep_their_order()
    {
        var written = new ConcurrentQueue<int>();
        TimeSpan took = Time(() =>
        {
            PcShutdown.LogEventLater(() => { _release.Wait(TimeSpan.FromSeconds(30)); written.Enqueue(0); });
            for (int i = 1; i <= 20; i++) { int n = i; PcShutdown.LogEventLater(() => written.Enqueue(n)); }
        });
        Assert.True(took < TimeSpan.FromMilliseconds(200) + Slack, took.ToString());
        Assert.Empty(written);
        _release.Set();
        Until(() => written.Count == 21, "the entries were never written");
        Assert.Equal(Enumerable.Range(0, 21), written);
    }

    // ---- standing the service down

    private readonly ConcurrentQueue<string> _calls = new();
    private bool Called(string what) => _calls.Contains(what);
    private bool Installed(bool answer) { _calls.Enqueue("installed?"); return answer; }
    private bool Flag(bool written) { _calls.Enqueue("flag"); return written; }
    private void Abort() => _calls.Enqueue("abort");

    /// <summary>Both steps have run to their end: what has not been called by now will not be.</summary>
    private static void Finished() => Assert.True(ServiceStandDown.Finish(TimeSpan.FromSeconds(10)), "the stand-down did not finish");

    [Fact]
    public void The_caller_is_not_held_up_and_the_flag_is_written_before_the_abort()
    {
        using var asked = new ManualResetEventSlim(false);
        TimeSpan took = Time(() => ServiceStandDown.Begin(
            () => { bool installed = Installed(true); asked.Set(); return installed; },
            () => { asked.Wait(TimeSpan.FromSeconds(10)); Thread.Sleep(50); return Flag(true); }, // the flag takes a moment
            Abort));
        Assert.True(took < TimeSpan.FromMilliseconds(200) + Slack, took.ToString());
        Finished();
        Assert.Equal(new[] { "installed?", "flag", "abort" }, _calls); // asked beside the flag; aborted after it
    }

    [Fact]
    public void Without_the_service_nothing_is_aborted()
    {
        // Another program's shutdown (an update's restart) is not ours to call off.
        ServiceStandDown.Begin(() => Installed(false), () => Flag(false), Abort);
        Finished();
        Assert.True(Called("installed?") && Called("flag"));
        Assert.False(Called("abort"));
    }

    [Fact]
    public void The_service_is_asked_about_every_time()
    {
        // No answer from earlier is taken for it: the service may have been removed since, and the
        // shutdown now pending may be somebody else's.
        ServiceStandDown.Begin(() => Installed(true), () => Flag(true), Abort);
        Finished();
        ServiceStandDown.Begin(() => Installed(false), () => Flag(false), Abort);
        Finished();
        Assert.Equal(2, _calls.Count(c => c == "installed?"));
        Assert.Equal(1, _calls.Count(c => c == "abort"));
    }

    [Fact]
    public void A_question_that_does_not_return_blocks_neither_the_caller_nor_the_flag_and_nothing_is_aborted_on_a_guess()
    {
        using var flagged = new ManualResetEventSlim(false);
        TimeSpan took = Time(() => ServiceStandDown.Begin(
            () => { _calls.Enqueue("installed?"); _release.Wait(TimeSpan.FromSeconds(30)); return true; },
            () => { Flag(true); flagged.Set(); return true; }, Abort));
        Assert.True(took < TimeSpan.FromMilliseconds(200) + Slack, took.ToString());
        Assert.True(flagged.Wait(TimeSpan.FromSeconds(10)), "a stuck question cost the flag");
        Assert.False(ServiceStandDown.Finish(TimeSpan.FromMilliseconds(300))); // still asking...
        Assert.False(Called("abort"));                                         // ...and nothing aborted meanwhile
        _release.Set(); // the answer comes after all, in time: installed
        Finished();
        Assert.True(Called("abort"));
    }

    [Fact]
    public void A_flag_that_cannot_be_written_does_not_stop_the_abort()
    {
        var clock = Stopwatch.StartNew();
        ServiceStandDown.Begin(() => Installed(true),
            () => { _calls.Enqueue("flag"); _release.Wait(TimeSpan.FromSeconds(30)); return false; }, Abort);
        Until(() => Called("abort"), "a stuck flag file cost the abort");
        Assert.InRange(clock.Elapsed, ServiceStandDown.FlagWait - TimeSpan.FromMilliseconds(50), ServiceStandDown.FlagWait + Slack);
        _release.Set();
        Finished();
        Assert.Equal(1, _calls.Count(c => c == "abort")); // the flag was not written: no second abort
    }

    [Fact]
    public void A_flag_written_late_is_followed_by_a_second_abort()
    {
        // The flag takes longer than the abort waits. The abort goes ahead; the service, which has not
        // seen the flag, may schedule its shutdown right after it. When the flag is written at last,
        // the abort is issued again.
        ServiceStandDown.Begin(() => Installed(true),
            () => { _calls.Enqueue("flag started"); _release.Wait(TimeSpan.FromSeconds(30)); return Flag(true); }, Abort);
        Until(() => Called("abort"), "the abort waited for the flag for good");
        Assert.False(Called("flag"));
        _release.Set();
        Finished();
        Assert.Equal(new[] { "abort", "flag", "abort" }, _calls.Where(c => c is "abort" or "flag"));
    }

    [Fact]
    public void A_service_removed_before_the_late_flag_is_not_followed_by_a_second_abort()
    {
        // Installed at the first abort; removed while the flag was stuck. Whatever is scheduled when the
        // flag lands (another program's restart) is not ours: the service is asked about again first.
        int asked = 0;
        ServiceStandDown.Begin(() => Installed(Interlocked.Increment(ref asked) == 1),
            () => { _release.Wait(TimeSpan.FromSeconds(30)); return Flag(true); }, Abort);
        Until(() => Called("abort"), "the abort waited for the flag for good");
        _release.Set();
        Finished();
        Assert.Equal(new[] { "installed?", "abort", "flag", "installed?" }, _calls);
    }

    [Fact]
    public void An_answer_that_comes_after_the_window_aborts_nothing()
    {
        // By then a shutdown that is scheduled is no longer the one the user cancelled.
        ServiceStandDown.Window = TimeSpan.FromMilliseconds(100);
        ServiceStandDown.Begin(() => { Thread.Sleep(400); return Installed(true); }, () => Flag(true), Abort);
        Finished();
        Assert.True(Called("installed?") && Called("flag"));
        Assert.False(Called("abort"));
    }

    [Fact]
    public void A_late_flag_after_the_window_is_not_followed_by_a_second_abort()
    {
        ServiceStandDown.Window = ServiceStandDown.FlagWait + TimeSpan.FromSeconds(2);
        ServiceStandDown.Begin(() => Installed(true),
            () => { _release.Wait(TimeSpan.FromSeconds(30)); return Flag(true); }, Abort);
        Until(() => Called("abort"), "the abort waited for the flag for good");
        Thread.Sleep(ServiceStandDown.Window);
        _release.Set();
        Finished();
        Assert.Equal(new[] { "installed?", "abort", "flag" }, _calls); // not asked again, not aborted again
    }

    [Fact]
    public void A_second_answer_that_comes_after_the_window_is_not_followed_by_a_second_abort()
    {
        // Asked again in time, answered too late: by then it is too late to abort anything.
        ServiceStandDown.Window = ServiceStandDown.FlagWait + TimeSpan.FromSeconds(1);
        int asked = 0;
        ServiceStandDown.Begin(
            () =>
            {
                if (Interlocked.Increment(ref asked) == 2) Thread.Sleep(ServiceStandDown.Window + TimeSpan.FromMilliseconds(200));
                return Installed(true);
            },
            () => { _release.Wait(TimeSpan.FromSeconds(30)); return Flag(true); }, Abort);
        Until(() => Called("abort"), "the abort waited for the flag for good");
        _release.Set();
        Finished();
        Assert.Equal(new[] { "installed?", "abort", "flag", "installed?" }, _calls);
    }

    [Fact]
    public void A_step_that_throws_does_not_stop_the_other()
    {
        ServiceStandDown.Begin(() => Installed(true), () => throw new IOException("no folder"), Abort);
        Finished();
        Assert.True(Called("abort"), "a failing flag cost the abort");

        ServiceStandDown.Begin(() => throw new InvalidOperationException("no service controller"), () => Flag(true), Abort);
        Finished();
        Assert.True(Called("flag"), "a failing question cost the flag");
        Assert.Equal(1, _calls.Count(c => c == "abort")); // and a question that failed aborts nothing
    }

    [Fact]
    public void Closing_the_app_waits_briefly_for_a_cancel_that_is_on_its_way_but_never_for_a_stuck_one()
    {
        // Cancel, then Exit at once: the flag must still reach the service.
        ServiceStandDown.Begin(() => Installed(true), () => { Thread.Sleep(150); return Flag(true); }, Abort);
        Assert.True(ServiceStandDown.Finish(TimeSpan.FromSeconds(10)));
        Assert.True(Called("flag") && Called("abort"));

        // A flag that never gets written holds the exit up for the given time and no longer.
        ServiceStandDown.Begin(() => Installed(false), () => { _release.Wait(TimeSpan.FromSeconds(30)); return false; }, Abort);
        TimeSpan took = Time(() => Assert.False(ServiceStandDown.Finish(TimeSpan.FromMilliseconds(300))));
        Assert.InRange(took, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(300) + Slack);
    }

    [Fact]
    public void A_cancel_is_acted_on_while_an_earlier_one_is_still_stuck()
    {
        // The first click's flag write and question never return. A second click is a cancel of its
        // own, whenever it comes: it is not taken for a repeat of the first.
        using var stuck = new ManualResetEventSlim(false);
        ServiceStandDown.Begin(
            () => { _release.Wait(TimeSpan.FromSeconds(30)); return false; },
            () => { stuck.Set(); _release.Wait(TimeSpan.FromSeconds(30)); return false; }, () => _calls.Enqueue("first abort"));
        Assert.True(stuck.Wait(TimeSpan.FromSeconds(10)));
        ServiceStandDown.Begin(() => Installed(true), () => Flag(true), Abort);
        Until(() => Called("abort") && Called("flag"), "the second cancel was swallowed");
        Assert.False(ServiceStandDown.Finish(TimeSpan.FromMilliseconds(50))); // the first is still stuck
        _release.Set();
        Finished();
        Assert.False(Called("first abort"));
    }

    [Fact]
    public void The_real_flag_is_what_the_service_watches()
    {
        ServiceSettings.FolderOverride = _dir.Path;
        try
        {
            DateTime before = ServiceSettings.CancelRequestStamp();
            ServiceStandDown.Begin(() => true, null, Abort);
            Finished();
            Assert.True(ServiceSettings.CancelRequestStamp() > before, "the service would not have seen the cancel");
            Assert.True(Called("abort"));
        }
        finally { ServiceSettings.FolderOverride = null; }
    }
}
