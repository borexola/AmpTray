using System;
using System.Diagnostics;
using System.Threading;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

public sealed class LatestValueTests
{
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
    public void Nothing_is_read_and_no_thread_exists_until_asked()
    {
        int reads = 0;
        using var value = new LatestValue<int>(() => Interlocked.Increment(ref reads), "test");
        Thread.Sleep(50);
        Assert.Equal(0, reads);
        Assert.False(value.TryGet(out _, out TimeSpan age));
        Assert.Equal(TimeSpan.MaxValue, age);
        Assert.Equal(TimeSpan.Zero, value.BusyFor);
    }

    [Fact]
    public void A_request_reads_once_off_the_calling_thread_and_announces_the_result()
    {
        int caller = Environment.CurrentManagedThreadId, reader = 0, announced = 0;
        using var value = new LatestValue<string>(() => { reader = Environment.CurrentManagedThreadId; return "read"; }, "test");
        value.Updated += () => Interlocked.Increment(ref announced);
        Assert.True(value.Request());
        Until(() => Volatile.Read(ref announced) == 1, "no result announced");
        Assert.True(value.TryGet(out string got, out TimeSpan age));
        Assert.Equal("read", got);
        Assert.InRange(age, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.NotEqual(caller, reader);
        Assert.True(value.Request());
        Until(() => Volatile.Read(ref announced) == 2, "second read not announced");
    }

    [Fact]
    public void A_read_that_does_not_return_blocks_nobody_and_the_last_value_ages()
    {
        using var release = new ManualResetEventSlim(false);
        int reads = 0;
        using var value = new LatestValue<int>(() =>
        {
            int n = Interlocked.Increment(ref reads);
            if (n == 2) release.Wait(TimeSpan.FromSeconds(20)); // the second read hangs
            return n;
        }, "test");
        int announced = 0;
        value.Updated += () => Interlocked.Increment(ref announced);
        Assert.True(value.Request());
        Until(() => Volatile.Read(ref announced) == 1, "first read");
        Assert.True(value.Request());
        Until(() => value.BusyFor > TimeSpan.FromMilliseconds(100), "second read not running");

        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
        {
            Assert.False(value.Request());                 // not queued behind the stuck one
            Assert.True(value.TryGet(out int got, out _)); // and the caller is never held up
            Assert.Equal(1, got);
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
        Thread.Sleep(300);
        Assert.True(value.TryGet(out _, out TimeSpan age));
        Assert.True(age > TimeSpan.FromMilliseconds(300), "the value did not age while the read was stuck");
        Assert.Equal(2, Volatile.Read(ref reads));         // single flight: no second reader thread

        release.Set();
        Until(() => Volatile.Read(ref announced) == 2, "the stuck read never finished");
        Assert.True(value.TryGet(out int after, out _));
        Assert.Equal(2, after);
        Assert.Equal(TimeSpan.Zero, value.BusyFor);
        Assert.True(value.Request());                      // and it takes requests again
    }

    [Fact]
    public void A_read_that_throws_keeps_the_previous_value_and_the_reader_alive()
    {
        int reads = 0, announced = 0;
        using var value = new LatestValue<int>(() =>
        {
            int n = Interlocked.Increment(ref reads);
            return n == 2 ? throw new InvalidOperationException("read failed") : n;
        }, "test");
        value.Updated += () => Interlocked.Increment(ref announced);
        value.Request();
        Until(() => Volatile.Read(ref announced) == 1, "first read");
        value.Request();
        Until(() => Volatile.Read(ref reads) == 2 && value.BusyFor == TimeSpan.Zero, "failing read");
        Assert.True(value.TryGet(out int kept, out _));
        Assert.Equal(1, kept);
        Assert.Equal(1, Volatile.Read(ref announced));
        Until(() => value.Request(), "reader did not survive the failure");
        Until(() => Volatile.Read(ref announced) == 2, "third read");
        Assert.True(value.TryGet(out int third, out _));
        Assert.Equal(3, third);
    }

    [Fact]
    public void A_listener_that_throws_does_not_stop_the_reader()
    {
        int reads = 0;
        using var value = new LatestValue<int>(() => Interlocked.Increment(ref reads), "test");
        value.Updated += () => throw new InvalidOperationException("listener failed");
        value.Request();
        Until(() => value.TryGet(out int n, out _) && n == 1, "first read");
        Until(() => value.Request(), "no further request taken");
        Until(() => value.TryGet(out int n, out _) && n == 2, "second read");
    }

    [Fact]
    public void After_dispose_nothing_is_read_or_announced_and_a_stuck_read_is_not_waited_for()
    {
        using var release = new ManualResetEventSlim(false);
        int announced = 0;
        var value = new LatestValue<int>(() => { release.Wait(TimeSpan.FromSeconds(20)); return 1; }, "test");
        value.Updated += () => Interlocked.Increment(ref announced);
        Assert.True(value.Request());
        Until(() => value.BusyFor > TimeSpan.Zero, "read not running");
        var clock = Stopwatch.StartNew();
        value.Dispose();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), "Dispose waited for the stuck read");
        Assert.False(value.Request());
        release.Set();
        Until(() => value.BusyFor == TimeSpan.Zero, "the released read was never taken back by its thread");
        Thread.Sleep(100); // an announcement, if there were one, would follow at once
        Assert.Equal(0, Volatile.Read(ref announced)); // a result that arrives after Dispose is not announced
        Assert.False(value.TryGet(out _, out _));      // nor published
    }
}
