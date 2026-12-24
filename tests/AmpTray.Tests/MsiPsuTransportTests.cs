using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Platform;
using AmpTray.Psu;
using Xunit;

namespace AmpTray.Tests;

public sealed class MsiPsuTransportTests
{
    private const string Path = @"\\?\hid#vid_0db0&pid_aa6f#fixture#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    [Fact]
    public void DiscoveryUsesOnlyMetadataAndDeduplicatesExactModel()
    {
        int enumerations = 0;
        var access = new WindowsMsiPsuAccess(() =>
        {
            enumerations++;
            return new[] { Path, Path.ToUpperInvariant(), Path.Replace("aa6f", "56d4"),
                Path.Replace("aa6f", "808c"), Path.Replace("hid#", "usb#"), Path.Replace("aa6f", "aa6f0") };
        });
        MsiPsuDevice found = Assert.Single(access.Discover());
        Assert.Equal(Path, found.Id);
        Assert.Equal("MSI MPG Ai1300TS PCIE5", found.Name);
        Assert.Equal(1, enumerations);
    }

    [Theory]
    [InlineData("&mi_00", true)]
    [InlineData("&mi_00&col01", true)]
    [InlineData("&rev_0100", true)]
    [InlineData("&pid_56d4", false)]
    [InlineData("&mi_zz", false)]
    [InlineData("&unknown", false)]
    public void InterfaceSuffixesAreStrict(string suffix, bool expected)
        => Assert.Equal(expected, WindowsMsiPsuAccess.IsExactModelInterface(Path.Replace("#fixture", suffix + "#fixture")));

    [Fact]
    public void WrongClassAndArbitraryPathsAreRejected()
    {
        Assert.False(WindowsMsiPsuAccess.IsExactModelInterface(@"C:\vid_0db0&pid_aa6f"));
        Assert.False(WindowsMsiPsuAccess.IsExactModelInterface(Path.Replace("4d1e55b2", "00000000")));
        Assert.False(WindowsMsiPsuAccess.IsExactModelInterface(Path + "\0"));
        Assert.False(WindowsMsiPsuAccess.IsExactModelInterface(null));
    }

    [Fact]
    public void OpenRejectsSavedOrSpoofedPathBeforeAnyNativeAccess()
    {
        var access = new WindowsMsiPsuAccess(() => Array.Empty<string>());
        Assert.Throws<IOException>(() => access.Open(new MsiPsuDevice(Path, "MSI MPG Ai1300TS PCIE5"), CancellationToken.None));
    }

    [Fact]
    public void CancelledOpenDoesNotEnumerateOrOpen()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var access = new WindowsMsiPsuAccess(() => throw new InvalidOperationException("Unexpected metadata access"));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            access.Open(new MsiPsuDevice(Path, "MSI MPG Ai1300TS PCIE5"), stop.Token));
    }

    [Fact]
    public void CancellationDuringMetadataRevalidationPreventsNativeOpen()
    {
        using var stop = new CancellationTokenSource();
        var access = new WindowsMsiPsuAccess(() =>
        {
            stop.Cancel();
            return new[] { Path };
        });
        Assert.ThrowsAny<OperationCanceledException>(() =>
            access.Open(new MsiPsuDevice(Path, "MSI MPG Ai1300TS PCIE5"), stop.Token));
    }

    [Theory]
    [InlineData(0x0DB0, 0xAA6F, 0xFF00, 1, 65, 65, 0, true)]
    [InlineData(0x0DB0, 0x56D4, 0xFF00, 1, 65, 65, 0, false)]
    [InlineData(0x0DB0, 0x808C, 0xFF00, 1, 65, 65, 0, false)]
    [InlineData(0x1234, 0xAA6F, 0xFF00, 1, 65, 65, 0, false)]
    [InlineData(0x0DB0, 0xAA6F, 1, 1, 65, 65, 0, false)]
    [InlineData(0x0DB0, 0xAA6F, 0xFF00, 2, 65, 65, 0, false)]
    [InlineData(0x0DB0, 0xAA6F, 0xFF00, 1, 64, 65, 0, false)]
    [InlineData(0x0DB0, 0xAA6F, 0xFF00, 1, 65, 64, 0, false)]
    [InlineData(0x0DB0, 0xAA6F, 0xFF00, 1, 65, 65, 65, false)]
    public void DescriptorMustMatchExactModelAndLayout(int vendor, int product, int page, int usage,
        int input, int output, int feature, bool expected)
        => Assert.Equal(expected, WindowsMsiPsuAccess.IsSupportedDescriptor((ushort)vendor, (ushort)product,
            (ushort)page, (ushort)usage, (ushort)input, (ushort)output, (ushort)feature));

    [Fact]
    public async Task FlushesStaleInputThenSendsOnlyFixedReadAllAndSkipsForeignEcho()
    {
        byte[] stale = Report(0xE0);
        stale[3] = 99;
        byte[] fresh = Report(0xE0);
        fresh[3] = 42;
        using var bus = new ReportStream(new[] { stale });
        bool flushed = false;
        byte[] result = await WindowsMsiPsuAccess.ReadTelemetryReportAsync(bus, () =>
        {
            Assert.Empty(bus.Writes);
            flushed = true;
            bus.Replies.Clear();
            bus.Replies.Enqueue(Report(0xC1));
            bus.Replies.Enqueue(fresh);
        }, CancellationToken.None);
        Assert.True(flushed);
        Assert.Equal(fresh, result);
        byte[] sent = Assert.Single(bus.Writes);
        Assert.Equal(65, sent.Length);
        Assert.Equal(new byte[] { 0, 0x51, 0xE0 }, sent[..3]);
        Assert.All(sent[3..], b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task ForeignRepliesHaveABoundedCount()
    {
        var replies = new List<byte[]>();
        for (int i = 0; i <= WindowsMsiPsuAccess.MaxForeignReports; i++) replies.Add(Report(0xC1));
        using var bus = new ReportStream(replies);
        await Assert.ThrowsAsync<IOException>(() =>
            WindowsMsiPsuAccess.ReadTelemetryReportAsync(bus, () => { }, CancellationToken.None));
        Assert.Single(bus.Replies);
        Assert.Single(bus.Writes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    public async Task ShortOrDisconnectedReportsAreNotPadded(int count)
    {
        using var bus = new ReportStream(new[] { new byte[count] });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WindowsMsiPsuAccess.ReadTelemetryReportAsync(bus, () => { }, CancellationToken.None));
    }

    [Fact]
    public async Task NonzeroReportIdFailsClosed()
    {
        byte[] reply = Report(0xE0);
        reply[0] = 1;
        using var bus = new ReportStream(new[] { reply });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WindowsMsiPsuAccess.ReadTelemetryReportAsync(bus, () => { }, CancellationToken.None));
    }

    [Fact]
    public async Task CancellationBeforeReadDoesNotFlushOrSend()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        using var bus = new ReportStream(Array.Empty<byte[]>());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsMsiPsuAccess.ReadTelemetryReportAsync(bus, () => Assert.Fail("Unexpected flush"), stop.Token));
        Assert.Empty(bus.Writes);
    }

    [Fact]
    public async Task SilentFirmwareTimesOutWithoutInitializationOrRetry()
    {
        using var bus = new ReportStream(Array.Empty<byte[]>());
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            WindowsMsiPsuAccess.ReadTelemetryReportAsync(bus, () => { }, CancellationToken.None));
        Assert.Contains("initialization", error.Message);
        Assert.Single(bus.Writes);
    }

    [Fact]
    public async Task CancellationInterruptsPendingRead()
    {
        using var stop = new CancellationTokenSource();
        using var bus = new ReportStream(Array.Empty<byte[]>());
        Task<byte[]> read = WindowsMsiPsuAccess.ReadTelemetryReportAsync(bus, () => { }, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Single(bus.Writes);
    }

    [Fact]
    public async Task FailedStaleFlushDoesNotSend()
    {
        using var bus = new ReportStream(Array.Empty<byte[]>());
        await Assert.ThrowsAsync<IOException>(() => WindowsMsiPsuAccess.ReadTelemetryReportAsync(bus,
            () => throw new IOException("Flush failed"), CancellationToken.None));
        Assert.Empty(bus.Writes);
    }

    private static byte[] Report(byte register)
    {
        var report = new byte[65];
        report[1] = 0x51;
        report[2] = register;
        return report;
    }

    private sealed class ReportStream : Stream
    {
        internal readonly Queue<byte[]> Replies;
        internal readonly List<byte[]> Writes = new();
        internal ReportStream(IEnumerable<byte[]> replies) => Replies = new Queue<byte[]>(replies);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add(buffer.ToArray());
            return ValueTask.CompletedTask;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Replies.Count == 0) await Task.Delay(Timeout.Infinite, cancellationToken);
            byte[] reply = Replies.Dequeue();
            reply.AsMemory().CopyTo(buffer);
            return reply.Length;
        }
    }
}
