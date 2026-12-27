using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Psu;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

public sealed class MsiPsuConsentTests
{
    [Theory]
    [InlineData(false, 0, "fixture")]
    [InlineData(true, 0, "fixture")]
    [InlineData(true, 1, "fixture")]
    [InlineData(true, 3, "fixture")]
    [InlineData(false, 1, "fixture")]
    [InlineData(true, 1, "")]
    public async Task UnacceptedOrDisabledSettingsNeverDiscoverOpenOrRead(bool enabled, int accepted, string id)
    {
        var access = new FakeAccess();
        using var monitor = new MsiPsuMonitor(access);
        monitor.Configure(new() { Enabled = enabled, AcceptedNotice = accepted, DeviceId = id }, 500);
        await monitor.Completion;
        Assert.False(monitor.State.Enabled);
        Assert.Null(monitor.State.Sample);
        Assert.Equal(0, access.Opens);
        Assert.Equal(0, access.Reads);
        Assert.Equal(0, access.Discoveries);
    }

    [Fact]
    public async Task TurningOffCancelsPendingIoDropsReadingsAndClosesHandle()
    {
        var access = new FakeAccess { Block = true };
        using var monitor = new MsiPsuMonitor(access);
        var settings = Accepted();
        monitor.Configure(settings, 500);
        await access.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        settings.Disable();
        monitor.Configure(settings, 500);
        Assert.False(monitor.State.Enabled);
        Assert.Null(monitor.State.Sample);
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, access.Opens);
        Assert.Equal(1, access.Reads);
        Assert.Equal(1, access.Disposals);
        Assert.Null(monitor.State.Sample);
    }

    [Fact]
    public async Task ValidSampleReturnedAfterCancellationIsNeverPublished()
    {
        var access = new GatedAccess();
        using var monitor = new MsiPsuMonitor(access);
        var published = new ConcurrentQueue<MsiPsuSnapshot>();
        monitor.Changed += () =>
        {
            if (monitor.State.Sample is { } sample) published.Enqueue(sample);
        };
        try
        {
            var settings = Accepted();
            monitor.Configure(settings, 500);
            await access.FirstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            settings.Disable();
            monitor.Configure(settings, 500);
            await access.FirstReadCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(monitor.State.Enabled);
            Assert.Null(monitor.State.Sample);

            // The fake deliberately ignores cancellation and returns a valid, nonzero sample.
            access.ReleaseFirstRead.TrySetResult();
            await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(published);
            Assert.Null(monitor.State.Sample);
            Assert.False(monitor.State.Enabled);
            Assert.Equal(new[] { "open:1", "read:1", "cancel:1", "return:1", "dispose:1" }, access.Events.ToArray());
        }
        finally
        {
            monitor.Dispose();
            access.ReleaseFirstRead.TrySetResult();
            await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task FailedReadIsTriedAgainOnANewHandleWithoutAnInventedZeroSample()
    {
        var access = new FakeAccess(); // every read comes back without a reading
        // The third failure parks the worker in its wait, so that what is counted below stands still.
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var monitor = new MsiPsuMonitor(access)
        {
            RetryWait = failures =>
            {
                if (failures < 3) return TimeSpan.FromMilliseconds(5);
                parked.TrySetResult();
                return TimeSpan.FromHours(1);
            },
        };
        var settings = Accepted();
        monitor.Configure(settings, 500);
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(monitor.State.Enabled);
        Assert.Null(monitor.State.Sample);
        Assert.Equal(MsiPsuMonitor.RetryingStatus, monitor.State.Status);
        // One read per handle: a handle that failed an exchange is closed, never asked again.
        Assert.Equal(3, access.Opens);
        Assert.Equal(3, access.Reads);
        Assert.Equal(3, access.Disposals);
        Assert.Equal(1, access.MaxLive);
        monitor.Configure(settings, 500); // unrelated panel/settings changes start no second worker
        settings.Disable();
        monitor.Configure(settings, 500);
        Assert.False(monitor.State.Enabled);
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(3, access.Opens); // and nothing is opened once monitoring is off
        Assert.Null(monitor.State.Sample);
    }

    [Fact]
    public async Task ReadingsComeBackAfterFailuresAndTheWaitStartsOver()
    {
        var access = new ScriptedAccess(Step.OpenFails, Step.ReadFails, Step.OneReading, Step.Readings);
        var waits = new ConcurrentQueue<int>();
        var shown = new ConcurrentQueue<(string What, long Interruptions)>();
        using var monitor = new MsiPsuMonitor(access)
        {
            RetryWait = failures => { waits.Enqueue(failures); return TimeSpan.FromMilliseconds(1); },
        };
        var order = new object(); // the start's own announcement runs beside the worker's: look and note as one step
        monitor.Changed += () =>
        {
            lock (order)
            {
                var state = monitor.State;
                shown.Enqueue((state.Sample != null ? "reading" : state.Status, state.Interruptions));
            }
        };
        // What was shown, one entry for each change of it (the start's "waiting" left out).
        List<(string What, long Interruptions)> Runs()
        {
            var runs = new List<(string What, long Interruptions)>();
            foreach (var entry in shown)
                if (entry.What != "Waiting for PSU readings…" && (runs.Count == 0 || runs[^1].What != entry.What)) runs.Add(entry);
            return runs;
        }
        monitor.Configure(Accepted(), 500);
        await Until(() => Runs().Count >= 4); // the last reading has not only been stored but announced
        Assert.Equal("", monitor.State.Status);
        Assert.NotNull(monitor.State.Sample);
        monitor.Dispose();
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        // Two failures in a row count 1, 2; the reading in between starts the next one at 1 again.
        Assert.Equal(new[] { 1, 2, 1 }, waits.ToArray());
        // A failure takes the last reading off the display at once; it never stays up as if current.
        var first = Runs().GetRange(0, 4);
        Assert.Equal(new[] { MsiPsuMonitor.RetryingStatus, "reading", MsiPsuMonitor.RetryingStatus, "reading" },
            first.ConvertAll(run => run.What).ToArray());
        // And the two readings are told apart as two runs by whoever saw nothing of the failure between them.
        Assert.True(first[3].Interruptions > first[1].Interruptions);
        Assert.Equal(4, access.Opens);
        Assert.Equal(3, access.Disposals); // every handle that was opened (the first attempt opened none)
        Assert.Equal(1, access.MaxLive);
    }

    [Fact]
    public async Task ReadingsOfOneRunCarryOneNumberAndSwitchingOffEndsTheRun()
    {
        var access = new ScriptedAccess(Step.Readings);
        var numbers = new ConcurrentDictionary<DateTime, long>(); // by reading: one can be announced twice
        using var monitor = new MsiPsuMonitor(access);
        monitor.Changed += () => { if (monitor.State is { Sample: { } sample } state) numbers[sample.Timestamp] = state.Interruptions; };
        var settings = Accepted();
        monitor.Configure(settings, 500);
        await Until(() => numbers.Count >= 2); // two readings, half a second apart
        var seen = new List<long>(numbers.Values);
        Assert.Equal(seen[0], seen[1]);
        settings.Disable();
        monitor.Configure(settings, 500);
        Assert.True(monitor.State.Interruptions > seen[1]);
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ADeviceErrorWhileBeingSwitchedOffIsNotAFailureToRetry()
    {
        var access = new ScriptedAccess(Step.FailsWhenCancelled);
        int waits = 0;
        using var monitor = new MsiPsuMonitor(access)
        {
            RetryWait = _ => { Interlocked.Increment(ref waits); return TimeSpan.FromMilliseconds(1); },
        };
        var settings = Accepted();
        monitor.Configure(settings, 500);
        await access.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        settings.Disable();
        monitor.Configure(settings, 500);
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref waits));
        Assert.Equal(1, access.Opens);
        Assert.Equal(1, access.Disposals);
        Assert.Equal("", monitor.State.Status);
    }

    [Fact]
    public async Task ADeviceThatIsNotTheSupportedModelIsNotOpenedAgain()
    {
        var access = new ScriptedAccess(Step.Unsupported, Step.Readings);
        using var monitor = new MsiPsuMonitor(access) { RetryWait = _ => TimeSpan.FromMilliseconds(1) };
        var settings = Accepted();
        monitor.Configure(settings, 500);
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(monitor.State.Enabled);
        Assert.Null(monitor.State.Sample);
        Assert.Equal(MsiPsuMonitor.StoppedStatus, monitor.State.Status);
        monitor.Configure(settings, 500); // unrelated panel/settings changes must not retry
        await monitor.Completion;
        await Task.Delay(50);
        Assert.Equal(1, access.Opens);
        settings.Disable();
        monitor.Configure(settings, 500); // safe after the stopped worker disposed its CTS
        Assert.False(monitor.State.Enabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningOffOrDisposingDuringTheWaitEndsTheWorkerAndOpensNothingMore(bool dispose)
    {
        var access = new ScriptedAccess(Step.OpenFails, Step.Readings);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var monitor = new MsiPsuMonitor(access)
        {
            RetryWait = _ => { waiting.TrySetResult(); return TimeSpan.FromHours(1); },
        };
        var settings = Accepted();
        monitor.Configure(settings, 500);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (dispose) monitor.Dispose();
        else
        {
            settings.Disable();
            monitor.Configure(settings, 500);
        }
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, access.Opens);
        Assert.False(monitor.State.Enabled);
        Assert.Null(monitor.State.Sample);
    }

    [Fact]
    public async Task ABrokenWaitRuleStopsTheWorkerAndSaysSo()
    {
        var access = new ScriptedAccess(Step.ReadFails, Step.Readings);
        using var monitor = new MsiPsuMonitor(access) { RetryWait = _ => throw new InvalidOperationException("fixture") };
        monitor.Configure(Accepted(), 500);
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, access.Opens);
        Assert.Equal(1, access.Disposals);
        Assert.Null(monitor.State.Sample);
        Assert.Equal(MsiPsuMonitor.StoppedStatus, monitor.State.Status);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(5, 32)]
    [InlineData(6, 60)]
    [InlineData(7, 60)]
    [InlineData(int.MaxValue, 60)]
    public void TheWaitDoublesFromTwoSecondsToAMinute(int failures, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), MsiPsuMonitor.DefaultRetryWait(failures));

    [Fact]
    public void BothStatusTextsAreTranslated()
    {
        foreach (var language in Loc.Languages)
        {
            if (language.Code == "en") continue;
            using var stream = typeof(Loc).Assembly.GetManifestResourceStream($"AmpTray.Resources.Strings.{language.Code}.json");
            var strings = JsonSerializer.Deserialize<Dictionary<string, string>>(stream!)!;
            Assert.True(strings.ContainsKey(MsiPsuMonitor.RetryingStatus), language.Code);
            Assert.True(strings.ContainsKey(MsiPsuMonitor.StoppedStatus), language.Code);
        }
    }

    [Fact]
    public async Task RapidOffOnSerializesHandlesAndDisposalCancelsTheLatestWorker()
    {
        var access = new GatedAccess();
        using var monitor = new MsiPsuMonitor(access);
        var published = new ConcurrentQueue<MsiPsuSnapshot>();
        var replacementPublished = new TaskCompletionSource<MsiPsuSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += () =>
        {
            if (monitor.State.Sample is not { } sample) return;
            published.Enqueue(sample);
            replacementPublished.TrySetResult(sample);
        };
        try
        {
            var settings = Accepted();
            monitor.Configure(settings, 500);
            await access.FirstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            settings.Disable();
            monitor.Configure(settings, 500);
            monitor.Configure(Accepted(), 500);
            await access.FirstReadCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Release the old read only AFTER the replacement has been requested. The trace below
            // proves disposal-before-open, rather than inferring serialization from a short delay.
            access.ReleaseFirstRead.TrySetResult();
            var replacement = await replacementPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(access.ReplacementSample, replacement);
            Assert.Same(replacement, monitor.State.Sample);
            Assert.True(monitor.State.Enabled);

            monitor.Dispose();
            await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] {
                "open:1", "read:1", "cancel:1", "return:1", "dispose:1",
                "open:2", "read:2", "return:2", "dispose:2"
            }, access.Events.ToArray());
            Assert.Same(access.ReplacementSample, Assert.Single(published));
            Assert.False(monitor.State.Enabled);
            Assert.Null(monitor.State.Sample);
        }
        finally
        {
            monitor.Dispose();
            access.ReleaseFirstRead.TrySetResult();
            await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        monitor.Configure(Accepted(), 500);
        Assert.False(monitor.State.Enabled);
    }

    [Fact]
    public void SettingsAreOptInVersionedAndExcludedFromService()
    {
        Assert.False(new Settings().MsiPsu.CanMonitor);
        var nullSettings = Settings.Normalize(JsonSerializer.Deserialize<Settings>("{\"MsiPsu\":null}")!);
        Assert.False(nullSettings.MsiPsu.CanMonitor);
        var s = Settings.Normalize(JsonSerializer.Deserialize<Settings>(
            "{\"MsiPsu\":{\"Enabled\":true,\"DeviceId\":\"fixture\",\"AcceptedNotice\":0}}")!);
        Assert.False(s.MsiPsu.Enabled);
        s.MsiPsu = Accepted();
        var restored = Settings.Normalize(JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(s))!);
        Assert.True(restored.MsiPsu.CanMonitor);
        Assert.True(ServiceSettings.FromUser(s).MsiPsu.CanMonitor);
        Assert.DoesNotContain("\"Alerts\"", JsonSerializer.Serialize(ServiceSettings.FromUser(s).MsiPsu));
        restored.MsiPsu.Disable();
        Assert.Equal(0, restored.MsiPsu.AcceptedNotice);
    }

    private static MsiPsuSettings Accepted() => new() { Enabled = true, AcceptedNotice = MsiPsuSettings.CurrentConsent, DeviceId = "fixture" };

    private static async Task Until(Func<bool> condition)
    {
        var limit = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "Condition was not reached in 10 seconds.");
            await Task.Delay(5);
        }
    }

    private enum Step
    {
        OpenFails,   // the device cannot be opened (missing, or its lock is busy)
        Unsupported, // what opens is not the supported model
        ReadFails,   // opens, then no valid reply
        OneReading,  // opens, one reading, then no valid reply
        Readings,    // opens and keeps answering
        FailsWhenCancelled, // opens; the read ends with a device error (not a cancellation) once monitoring is switched off
    }

    /// <summary>Each open takes the next step; the last one repeats.</summary>
    private sealed class ScriptedAccess(params Step[] steps) : IMsiPsuAccess
    {
        public int Opens, Disposals, Live, MaxLive;
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<MsiPsuDevice> Discover() => throw new InvalidOperationException("Unexpected discovery.");

        public IMsiPsuConnection Open(MsiPsuDevice device, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Step step = steps[Math.Min(Interlocked.Increment(ref Opens), steps.Length) - 1];
            if (step == Step.OpenFails) throw new System.IO.IOException("fixture: cannot open");
            if (step == Step.Unsupported) throw new NotSupportedException("fixture: another model");
            int live = Interlocked.Increment(ref Live);
            MaxLive = Math.Max(MaxLive, live);
            return new Connection(this, step);
        }

        private sealed class Connection(ScriptedAccess owner, Step step) : IMsiPsuConnection
        {
            private int _reads;

            public MsiPsuSnapshot? Read(CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                int read = ++_reads;
                owner.ReadEntered.TrySetResult();
                if (step == Step.FailsWhenCancelled)
                {
                    cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                    throw new System.IO.IOException("fixture: the device went away");
                }
                if (step == Step.ReadFails || (step == Step.OneReading && read > 1))
                    throw new TimeoutException("fixture: no reply");
                return MsiPsuProtectionTests.Sample(DateTime.Now);
            }

            public void Dispose()
            {
                Interlocked.Increment(ref owner.Disposals);
                Interlocked.Decrement(ref owner.Live);
            }
        }
    }

    private sealed class GatedAccess : IMsiPsuAccess
    {
        internal readonly ConcurrentQueue<string> Events = new();
        internal readonly TaskCompletionSource FirstReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FirstReadCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseFirstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MsiPsuSnapshot _lateSample = SyntheticSample(10);
        internal readonly MsiPsuSnapshot ReplacementSample = SyntheticSample(20);
        private int _opens;

        public IReadOnlyList<MsiPsuDevice> Discover() => throw new InvalidOperationException("Unexpected discovery.");

        public IMsiPsuConnection Open(MsiPsuDevice device, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            int id = Interlocked.Increment(ref _opens);
            Events.Enqueue($"open:{id}");
            return new Connection(this, id);
        }

        private static MsiPsuSnapshot SyntheticSample(byte outputWatts)
        {
            // Original synthetic E0: exponent-zero words for power and three nonzero rail voltages.
            var report = new byte[64];
            report[0] = 0x51;
            report[1] = 0xE0;
            report[32] = outputWatts;
            report[40] = 12;
            report[42] = 5;
            report[44] = 3;
            Assert.True(MsiPsuProtocol.TryParse(report, out var sample));
            return sample;
        }

        private sealed class Connection(GatedAccess owner, int id) : IMsiPsuConnection
        {
            private int _reads;

            public MsiPsuSnapshot? Read(CancellationToken cancellation)
            {
                if (++_reads > 1)
                {
                    // Keep the replacement alive after its successful sample until the test stops it.
                    cancellation.WaitHandle.WaitOne();
                    cancellation.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Unexpected uncancelled wake.");
                }
                owner.Events.Enqueue($"read:{id}");
                if (id == 1)
                {
                    using var registration = cancellation.Register(() =>
                    {
                        owner.Events.Enqueue("cancel:1");
                        owner.FirstReadCancelled.TrySetResult();
                    });
                    owner.FirstReadEntered.TrySetResult();
                    owner.ReleaseFirstRead.Task.GetAwaiter().GetResult();
                    owner.Events.Enqueue("return:1");
                    return owner._lateSample; // Intentionally no cancellation check.
                }
                cancellation.ThrowIfCancellationRequested();
                owner.Events.Enqueue($"return:{id}");
                return owner.ReplacementSample;
            }

            public void Dispose() => owner.Events.Enqueue($"dispose:{id}");
        }
    }

    private sealed class FakeAccess : IMsiPsuAccess
    {
        public int Opens, Reads, Discoveries, Disposals, Live, MaxLive;
        public bool Block;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<MsiPsuDevice> Discover()
        {
            Interlocked.Increment(ref Discoveries);
            return new[] { new MsiPsuDevice("fixture", "Fixture") };
        }
        public IMsiPsuConnection Open(MsiPsuDevice device, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Opens);
            int live = Interlocked.Increment(ref Live);
            MaxLive = Math.Max(MaxLive, live);
            return new Connection(this);
        }
        private sealed class Connection(FakeAccess owner) : IMsiPsuConnection
        {
            public MsiPsuSnapshot? Read(CancellationToken cancellation)
            {
                Interlocked.Increment(ref owner.Reads);
                owner.Started.TrySetResult();
                if (owner.Block) cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                cancellation.ThrowIfCancellationRequested();
                return null;
            }
            public void Dispose()
            {
                Interlocked.Increment(ref owner.Disposals);
                Interlocked.Decrement(ref owner.Live);
            }
        }
    }
}
