using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Threading;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

/// <summary>
/// The widget's way of showing what a background reader got: a UI timer asks for a read and the
/// result is posted back. A read that does not return must leave the UI thread running.
/// </summary>
public sealed class UiPostTests : IDisposable
{
    private readonly Dispatcher _ui;
    private readonly Thread _thread;

    public UiPostTests()
    {
        Dispatcher? ui = null;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            ui = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Test UI" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
        _ui = ui!;
    }

    public void Dispose()
    {
        _ui.InvokeShutdown();
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    private static void Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), what);
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void A_read_that_does_not_return_leaves_the_ui_thread_running()
    {
        using var release = new ManualResetEventSlim(false);
        int reads = 0, shown = 0, ticks = 0, lastShown = 0;
        using var reader = new LatestValue<int>(() =>
        {
            int n = Interlocked.Increment(ref reads);
            if (n == 3) release.Wait(TimeSpan.FromSeconds(30)); // the third read hangs, as the FPS file's did
            return n;
        }, "test");
        void Show()
        {
            Assert.Same(_ui, Dispatcher.CurrentDispatcher); // values are only shown on the UI thread
            if (reader.TryGet(out int value, out _)) Volatile.Write(ref lastShown, value);
            Interlocked.Increment(ref shown);
        }
        var post = new UiPost(_ui, Show);
        reader.Updated += post.Post;
        DispatcherTimer? timer = null;
        _ui.Invoke(() =>
        {
            timer = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = TimeSpan.FromMilliseconds(20) };
            // The widget's tick: ask for a read; if one is still running, show what there is.
            timer.Tick += (_, _) =>
            {
                Interlocked.Increment(ref ticks);
                if (!reader.Request()) Show();
            };
            timer.Start();
        });
        Until(() => reader.BusyFor > TimeSpan.FromMilliseconds(300), "the third read is not stuck");
        Assert.Equal(3, Volatile.Read(ref reads));

        // With the reader stuck, the UI thread still ticks, still answers, and still shows.
        int ticksBefore = Volatile.Read(ref ticks), shownBefore = Volatile.Read(ref shown);
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) _ui.Invoke(() => { });
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), "the UI thread did not answer: " + clock.Elapsed);
        Until(() => Volatile.Read(ref ticks) >= ticksBefore + 10, "the timer stopped while the read was stuck");
        Assert.True(Volatile.Read(ref shown) >= shownBefore + 5);
        Assert.Equal(3, Volatile.Read(ref reads));     // nothing piled up behind the stuck read
        Assert.Equal(2, Volatile.Read(ref lastShown)); // the last value that was read stays, to age

        release.Set();
        Until(() => Volatile.Read(ref lastShown) >= 3, "the late result was never shown");
        _ui.Invoke(() => timer!.Stop());
    }

    [Fact]
    public void Many_reports_while_the_ui_is_busy_are_shown_once()
    {
        using var busy = new ManualResetEventSlim(false);
        int shown = 0;
        var post = new UiPost(_ui, () => Interlocked.Increment(ref shown));
        _ui.BeginInvoke(() => busy.Wait(TimeSpan.FromSeconds(30)));
        for (int i = 0; i < 1000; i++) post.Post();
        busy.Set();
        _ui.Invoke(() => { }, DispatcherPriority.ContextIdle);
        Assert.Equal(1, Volatile.Read(ref shown));
        post.Post(); // and the next report is taken again
        _ui.Invoke(() => { }, DispatcherPriority.ContextIdle);
        Assert.Equal(2, Volatile.Read(ref shown));
    }

    [Fact]
    public void A_report_after_the_ui_has_gone_is_dropped_quietly()
    {
        int shown = 0;
        var post = new UiPost(_ui, () => Interlocked.Increment(ref shown));
        _ui.InvokeShutdown();
        _thread.Join(TimeSpan.FromSeconds(5));
        post.Post();
        post.Post();
        Assert.Equal(0, Volatile.Read(ref shown));
    }
}
