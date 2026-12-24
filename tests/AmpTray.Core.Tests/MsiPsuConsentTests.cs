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
    public async Task FailedReadStopsWithoutRetryOrAnInventedZeroSample()
    {
        var access = new FakeAccess();
        using var monitor = new MsiPsuMonitor(access);
        var settings = Accepted();
        monitor.Configure(settings, 500);
        await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(monitor.State.Enabled);
        Assert.Null(monitor.State.Sample);
        Assert.Contains("stopped", monitor.State.Status);
        Assert.Equal(1, access.Reads);
        monitor.Configure(settings, 500); // unrelated panel/settings changes must not retry
        await monitor.Completion;
        Assert.Equal(1, access.Opens);
        settings.Disable();
        monitor.Configure(settings, 500); // safe after the failed worker disposed its CTS
        Assert.False(monitor.State.Enabled);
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
