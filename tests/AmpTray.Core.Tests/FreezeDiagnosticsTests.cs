using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Logging;
using Xunit;

namespace AmpTray.Tests;

public sealed class FreezeDiagnosticsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "amptray-trace-" + Guid.NewGuid().ToString("N"));
    private string LogPath => Path.Combine(_folder, FreezeDiagnostics.FileNameFor(FreezeRole.Widget));
    public FreezeDiagnosticsTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void RolloverRetainsRecentCompleteLinesAndNeverCreatesBackupFiles()
    {
        string line = "2026-12-24 role=Widget event=PsuRead a=" + new string('1', 180) + "\n";
        string batch = string.Concat(Enumerable.Repeat(line, 1000));
        for (int i = 0; i < 60; i++)
        {
            FreezeDiagnostics.AppendBounded(LogPath, batch);
            Assert.InRange(new FileInfo(LogPath).Length, 1, FreezeDiagnostics.MaxBytes);
        }
        FreezeDiagnostics.AppendBounded(LogPath, "latest-entry\n");
        string text = File.ReadAllText(LogPath);
        Assert.StartsWith(line, text);
        Assert.EndsWith("latest-entry\n", text);
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void AnOversizedExistingFileIsReducedBeforeAppending()
    {
        File.WriteAllText(LogPath, new string('x', FreezeDiagnostics.MaxBytes + 100) + "\nrecent\n");
        FreezeDiagnostics.AppendBounded(LogPath, "new\n");
        Assert.InRange(new FileInfo(LogPath).Length, 1, FreezeDiagnostics.MaxBytes);
        Assert.Equal("recent\nnew\n", File.ReadAllText(LogPath));
    }

    private sealed class SensitiveException : Exception
    {
        public override string Message => throw new InvalidOperationException("Message must not be read");
        public override string ToString() => throw new InvalidOperationException("ToString must not be read");
    }

    [Fact]
    public void ExceptionTextIdentityAndArbitraryNamesCannotEnterTheTrace()
    {
        using (var session = new FreezeDiagnostics.Session(LogPath, FreezeRole.Widget, new Version(0, 0, 22, 70)))
        {
            session.ErrorLocal(FreezeEvent.PsuStopped,
                new IOException(@"SECRET C:\Users\Private\device-serial token=private@example.test"));
            session.ErrorLocal(FreezeEvent.UiException, new SensitiveException());
            session.Record((FreezeEvent)int.MaxValue);
            session.Start();
        }
        string text = File.ReadAllText(LogPath);
        Assert.Contains("kind=error", text);
        Assert.Contains("event=Unknown", text);
        Assert.Contains("event=BuildRevision", text);
        foreach (string secret in new[] { "SECRET", @"C:\", "Private", "device-serial", "token=", "@", "SensitiveException" })
            Assert.DoesNotContain(secret, text);
        Assert.All(text, ch => Assert.True(ch <= 127));
    }

    [Fact]
    public async Task LockedStorageDoesNotBlockProducersAndBacklogIsBounded()
    {
        using var session = new FreezeDiagnostics.Session(LogPath, FreezeRole.Widget, new Version(1, 2, 3));
        using (var held = new FileStream(LogPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            session.Start();
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 50_000; i++) session.Record(FreezeEvent.PsuSample, i);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
            session.ErrorLocal(FreezeEvent.PsuStopped, new TimeoutException("SECRET error during overload"));
            await Task.Delay(500);
            Assert.Equal(0, held.Length);
        }
        await Until(() => ReadTrace().Contains("event=Dropped") && ReadTrace().Contains("event=StorageRetry"));
        session.Dispose();
        Assert.Contains("error=Timeout", ReadTrace());
        Assert.DoesNotContain("SECRET", ReadTrace());
        Assert.InRange(new FileInfo(LogPath).Length, 1, FreezeDiagnostics.MaxBytes);
    }

    [Fact]
    public async Task WatchdogReportsStalledUiAndActiveOperationsWithoutFloodingItsDispatcher()
    {
        using var session = new FreezeDiagnostics.Session(LogPath, FreezeRole.Widget, new Version(1, 2, 3));
        var callbacks = new ConcurrentQueue<Action>();
        session.AttachUi(callbacks.Enqueue);
        using var operation = session.Measure(FreezeEvent.Finalizers, 0);
        session.Start();
        await Until(() => ReadTrace().Contains("event=UiProbe") && ReadTrace().Contains("kind=active"));
        Assert.Single(callbacks);
        Assert.True(callbacks.TryDequeue(out var callback));
        callback();
        operation!.Dispose();
        await Until(() => ReadTrace().Split('\n').Any(line => line.Contains("event=UiProbe") && line.Contains("b=1"))
            && ReadTrace().Contains("kind=end"));
    }

    [Fact]
    public async Task EachProcessWritesItsOwnFileAndTheOldSharedOneIsRemoved()
    {
        string legacy = Path.Combine(_folder, FreezeDiagnostics.LegacyFileName);
        File.WriteAllText(legacy, "schema 1\n");
        string service = Path.Combine(_folder, FreezeDiagnostics.FileNameFor(FreezeRole.Service));
        Assert.NotEqual(LogPath, service);
        using (FreezeDiagnostics.Start(_folder, FreezeRole.Widget, new Version(1, 2, 3, 4)))
        {
            // The static entry point serves one process; the other process is its own session.
            using var other = new FreezeDiagnostics.Session(service, FreezeRole.Service, new Version(1, 2, 3, 4), legacy);
            other.Start();
            for (int i = 0; i < 200; i++)
            {
                FreezeDiagnostics.Record(FreezeEvent.UiGpu, i);
                other.Record(FreezeEvent.PsuSample, i);
            }
            await Until(() => ReadTrace().Contains("event=UiGpu") && Read(service).Contains("event=PsuSample"));
        }
        Assert.False(File.Exists(legacy));
        Assert.DoesNotContain("role=Service", ReadTrace());
        Assert.DoesNotContain("role=Widget", Read(service));
        Assert.Contains("event=BuildRevision kind=event op=0 a=4 b=2", ReadTrace()); // trace schema 2
        Assert.True(FreezeDiagnostics.MaxBytes * 2 <= 5_000_000); // the two files together keep the published cap
    }

    [Fact]
    public async Task AFailedWriteNamesTheFileCallAndItsCode()
    {
        using var session = new FreezeDiagnostics.Session(LogPath, FreezeRole.Widget, new Version(1, 2, 3));
        using (new FileStream(LogPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            session.Start();
            await Task.Delay(700);
        }
        await Until(() => ReadTrace().Contains("event=StorageRetry"));
        string retry = ReadTrace().Split('\n').First(line => line.Contains("event=StorageRetry"));
        Assert.EndsWith(" c=2", retry);            // the open
        Assert.DoesNotContain(" b=0 ", retry);     // with the system's code for it
    }

    [Fact]
    public async Task AStuckFileCallIsReportedByThePulseWhichKeepsBeating()
    {
        using var session = new FreezeDiagnostics.Session(LogPath, FreezeRole.Widget, new Version(1, 2, 3));
        using var release = new ManualResetEventSlim(false);
        var reported = new ConcurrentQueue<string>();
        int calls = 0;
        // The first write "hangs" in the write call, as a file system that does not answer would.
        session.Append = (path, text, stage) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                stage?.Invoke(4);
                release.Wait(TimeSpan.FromSeconds(20));
            }
            foreach (string line in text.Split('\n')) reported.Enqueue(line);
            FreezeDiagnostics.AppendBounded(path, text, stage);
        };
        var callbacks = new ConcurrentQueue<Action>();
        session.AttachUi(callbacks.Enqueue);
        session.Start();
        await Task.Delay(6500); // three pulses while the writer is stuck
        Assert.False(File.Exists(LogPath) && new FileInfo(LogPath).Length > 0);
        release.Set();
        await Until(() => ReadTrace().Contains("event=WriterSlow"));
        string[] lines = ReadTrace().Split('\n');
        Assert.True(lines.Count(line => line.Contains("event=Heartbeat")) >= 3, "the pulse stopped with the writer");
        Assert.Contains(lines, line => line.Contains("event=UiProbe"));
        string active = lines.First(line => line.Contains("event=WriterStage kind=active"));
        Assert.Contains(" b=4 ", active);          // stuck in the write
        string slow = lines.First(line => line.Contains("event=WriterSlow"));
        Assert.Contains(" b=4 ", slow);
    }

    [Fact]
    public async Task AStuckPulseIsReportedByTheWriter()
    {
        using var session = new FreezeDiagnostics.Session(LogPath, FreezeRole.Widget, new Version(1, 2, 3));
        using var release = new ManualResetEventSlim(false);
        session.AttachUi(_ => release.Wait(TimeSpan.FromSeconds(20))); // posting the probe never returns
        session.Start();
        try { await Until(() => ReadTrace().Contains("event=PulseStage kind=active")); }
        finally { release.Set(); }
        Assert.Contains(" b=3 ", ReadTrace().Split('\n').First(line => line.Contains("event=PulseStage kind=active")));
    }

    [Fact]
    public async Task AFailureInsideTheFileIsNamedByTheCallThatFailedNotByTheClose()
    {
        using var session = new FreezeDiagnostics.Session(LogPath, FreezeRole.Widget, new Version(1, 2, 3));
        int calls = 0;
        session.Append = (path, text, stage) =>
        {
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                // What AppendBounded does when its write fails: the file is closed on the way out.
                stage?.Invoke(1); stage?.Invoke(2); stage?.Invoke(3); stage?.Invoke(4); stage?.Invoke(8);
                throw new IOException("disk full", unchecked((int)0x80070070));
            }
            if (call == 3)
            {
                // And when the close itself fails after everything else worked.
                stage?.Invoke(1); stage?.Invoke(2); stage?.Invoke(3); stage?.Invoke(4); stage?.Invoke(5); stage?.Invoke(6);
                throw new IOException("close", unchecked((int)0x8007001F));
            }
            FreezeDiagnostics.AppendBounded(path, text, stage);
        };
        session.Start();
        string[] Retries() => ReadTrace().Split('\n').Where(line => line.Contains("event=StorageRetry")).ToArray();
        await Until(() => Retries().Length >= 2);
        string[] retries = Retries();
        Assert.Contains(" a=1 b=" + unchecked((int)0x80070070) + " ", retries[0]);
        Assert.EndsWith(" c=4", retries[0]); // the write, not the close that followed it
        Assert.Contains(" a=1 b=" + unchecked((int)0x8007001F) + " ", retries[1]);
        Assert.EndsWith(" c=6", retries[1]); // the close
    }

    [Fact]
    public void RolloverLeavesRoomForTheNewBatchWhateverItsSize()
    {
        // The rollover keeps old lines only as far as the new batch leaves room, whatever its size.
        File.WriteAllText(LogPath, string.Concat(Enumerable.Repeat(new string('o', 99) + "\n", 24_000))); // 2,400,000 bytes
        string batch = string.Concat(Enumerable.Repeat(new string('n', 99) + "\n", 20_000));             // 2,000,000 bytes
        var stages = new System.Collections.Generic.List<int>();
        FreezeDiagnostics.AppendBounded(LogPath, batch, stages.Add);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, stages);
        Assert.InRange(new FileInfo(LogPath).Length, 2_000_000, FreezeDiagnostics.MaxBytes);
        Assert.EndsWith(new string('n', 99) + "\n", File.ReadAllText(LogPath));
        Assert.All(File.ReadAllLines(LogPath), line => Assert.Equal(99, line.Length)); // whole lines only

        stages.Clear();
        Assert.ThrowsAny<Exception>(() => FreezeDiagnostics.AppendBounded(LogPath, new string('x', FreezeDiagnostics.MaxBytes + 1), stages.Add));
        Assert.Empty(stages); // refused before any file call
    }

    [Fact]
    public void ARealFailureInsideTheFileIsClosedAsStageEight()
    {
        // A device that opens and then refuses the work: Linux has one. (Windows: covered by the
        // session's side in AFailureInsideTheFileIsNamedByTheCallThatFailedNotByTheClose.)
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/full")) return;
        var stages = new System.Collections.Generic.List<int>();
        Assert.ThrowsAny<Exception>(() => FreezeDiagnostics.AppendBounded("/dev/full", "one\n", stages.Add));
        Assert.Equal(new[] { 1, 2, 3 }, stages.Take(3));
        Assert.Equal(8, stages[^1]);          // closed as "after a failure"...
        Assert.DoesNotContain(6, stages);     // ...not as an ordinary close
        Assert.InRange(stages[^2], 3, 5);     // and the call before it is the one that failed
    }

    [Fact]
    public void AppendReportsItsFileCallsInOrder()
    {
        var stages = new System.Collections.Generic.List<int>();
        FreezeDiagnostics.AppendBounded(LogPath, "one\n", stages.Add);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, stages);
        Assert.Equal("one\n", File.ReadAllText(LogPath));
    }

    private string ReadTrace() => Read(LogPath);

    /// <summary>Reads the trace while its writer has it open, as a copy or an upload does.</summary>
    private static string Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
    }

    [Fact]
    public void TheTraceFileIsOpenedOnceAndKeptOpenBetweenBatches()
    {
        // Opening by name is what a user's system held up for up to 48 s: it is done once.
        var stages = new System.Collections.Generic.List<int>();
        using (var file = new FreezeDiagnostics.BoundedFile(LogPath))
        {
            file.Append("one\n", stages.Add);
            file.Append("two\n", stages.Add);
            file.Append("three\n", stages.Add);
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 3, 4, 5, 3, 4, 5 }, stages);
            Assert.Equal("one\ntwo\nthree\n", Read(LogPath)); // readable while it is open, and flushed
        }
        Assert.Equal("one\ntwo\nthree\n", File.ReadAllText(LogPath));
        File.Delete(LogPath); // let go of on Dispose
        Assert.False(File.Exists(LogPath));
    }

    [Fact]
    public void TheOpenTraceFileStaysUnderTheCapFromBatchToBatch()
    {
        string line = new string('k', 99) + "\n";
        string batch = string.Concat(Enumerable.Repeat(line, 4000)); // 400,000 bytes
        using (var file = new FreezeDiagnostics.BoundedFile(LogPath))
        {
            for (int i = 0; i < 20; i++)
            {
                file.Append(batch);
                file.Append("marker " + i + "\n");
                Assert.InRange(new FileInfo(LogPath).Length, 1, FreezeDiagnostics.MaxBytes);
            }
        }
        string[] lines = File.ReadAllLines(LogPath);
        Assert.Equal("marker 19", lines[^1]);
        Assert.All(lines, l => Assert.True(l.Length == 99 || l.StartsWith("marker "), "a line was cut")); // whole lines only
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void AfterAFailedCallTheTraceFileIsOpenedAfresh()
    {
        // A device that opens and then refuses the work: Linux has one.
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/full")) return;
        var stages = new System.Collections.Generic.List<int>();
        using var file = new FreezeDiagnostics.BoundedFile("/dev/full");
        Assert.ThrowsAny<Exception>(() => file.Append("one\n", stages.Add));
        Assert.Equal(8, stages[^1]);
        stages.Clear();
        Assert.ThrowsAny<Exception>(() => file.Append("two\n", stages.Add));
        Assert.Equal(new[] { 1, 2 }, stages.Take(2)); // opened again, not written to a handle that failed
    }

    [Fact]
    public async Task TheRunningTraceOpensItsFileOnce()
    {
        using var session = new FreezeDiagnostics.Session(LogPath, FreezeRole.Widget, new Version(1, 2, 3));
        int opens = 0, batches = 0;
        var append = session.Append;
        session.Append = (path, text, stage) =>
        {
            append(path, text, reached => { if (reached == 2) Interlocked.Increment(ref opens); stage?.Invoke(reached); });
            Interlocked.Increment(ref batches);
        };
        session.Start();
        for (int i = 0; i < 6; i++)
        {
            // Each record is in the file before the next is made: six batches at the least.
            session.Record(FreezeEvent.PsuSample, 1000 + i);
            string marker = "event=PsuSample kind=event op=0 a=" + (1000 + i) + " ";
            await Until(() => ReadTrace().Contains(marker));
        }
        Assert.True(Volatile.Read(ref batches) >= 6, "batches: " + batches);
        Assert.Equal(1, Volatile.Read(ref opens));
    }

    private static async Task Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), "Diagnostic writer did not publish expected records");
            await Task.Delay(100);
        }
    }
}
