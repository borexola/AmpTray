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
    private string LogPath => Path.Combine(_folder, FreezeDiagnostics.FileName);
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

    private string ReadTrace()
    {
        try { return File.ReadAllText(LogPath); }
        catch (IOException) { return ""; }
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
