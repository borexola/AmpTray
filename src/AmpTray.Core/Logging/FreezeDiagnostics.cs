using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AmpTray.Logging;

// Temporary issue #14 instrumentation. Deliberately no free-text logging API.
public enum FreezeEvent
{
    Started, BuildRevision, Stopped, Heartbeat, Resources, Dropped, StorageRetry, UiProbe, Active,
    Startup, SettingsApply, SettingsOpen, SettingsClose, PowerResume, DisplayChanged, Topmost,
    UiPsu, UiGpu, UiFps, ServiceQuery, ServiceReload, ServicePsu, ServiceStart, ServiceStop,
    PsuConfigure, PsuDiscover, PsuCreateFile, PsuDescriptor, PsuOpen, PsuRead, PsuSample, PsuStopped, PsuCancelled,
    PsuMutex, PsuFlush, PsuWrite, PsuReport, PsuDecode,
    FeedRead, FeedPublish, FeedResult, GpuOpen, GpuRead, GpuResult,
    Trim, CollectFirst, Finalizers, CollectSecond, WorkingSet,
    UiException, TaskException, FatalException
}

public enum FreezeRole { Widget, Service }

/// <summary>
/// Temporary, privacy-allowlisted investigation trace. Callers enqueue numeric records only.
/// One background thread owns all file I/O and probes the UI even when its dispatcher is stuck.
/// Both Windows processes append to one file; it never exceeds 5,000,000 bytes, including rollover.
/// </summary>
public static class FreezeDiagnostics
{
    public const string FileName = "freeze-diagnostics.txt";
    public const int MaxBytes = 5_000_000;
    private static Session? _current;

    public static IDisposable Start(string path, FreezeRole role, Version version)
    {
        var session = new Session(path, role, version);
        var old = Interlocked.Exchange(ref _current, session);
        old?.Dispose();
        session.Start();
        return session;
    }

    public static void AttachUi(Action<Action> post) => Volatile.Read(ref _current)?.AttachUi(post);

    public static void Record(FreezeEvent code, long a = 0, long b = 0, long c = 0) =>
        Volatile.Read(ref _current)?.Record(code, a, b, c);

    public static IDisposable? Measure(FreezeEvent code, long a = 0) =>
        Volatile.Read(ref _current)?.Measure(code, a);

    public static void Error(FreezeEvent code, Exception? error)
    {
        // Neither Message, StackTrace, Data, Source, type names nor inner exception text is copied.
        // Unknown/custom exceptions are reduced to a fixed category too.
        var session = Volatile.Read(ref _current);
        for (int depth = 0; depth < 4; depth++)
        {
            session?.ErrorLocal(code, error, depth);
            if (error?.InnerException == null) break;
            error = error.InnerException;
        }
    }

    public static void Fatal(Exception? error)
    {
        Error(FreezeEvent.FatalException, error);
        Volatile.Read(ref _current)?.Dispose(); // bounded best effort before a crash/restart
    }

    internal static int ErrorKind(Exception? error) => error switch
    {
        null => 0, OperationCanceledException => 1, TimeoutException => 2,
        UnauthorizedAccessException => 3, InvalidDataException => 4,
        IOException => 5, Win32Exception => 6, ObjectDisposedException => 7,
        InvalidOperationException => 8, ArgumentException => 9,
        OutOfMemoryException => 10, DllNotFoundException => 12, EntryPointNotFoundException => 13,
        NullReferenceException => 14, ArithmeticException => 15, COMException => 16,
        SEHException => 17, AggregateException => 18, _ => 11
    };

    private static string ErrorName(long kind) => kind switch
    {
        0 => "None", 1 => "Cancelled", 2 => "Timeout", 3 => "AccessDenied", 4 => "InvalidData",
        5 => "IO", 6 => "Win32", 7 => "Disposed", 8 => "InvalidOperation", 9 => "Argument",
        10 => "OutOfMemory", 12 => "MissingLibrary", 13 => "MissingEntryPoint",
        14 => "NullReference", 15 => "Arithmetic", 16 => "COM", 17 => "Native", 18 => "Aggregate",
        _ => "Other"
    };

    internal sealed class Session : IDisposable
    {
        private const int QueueLimit = 2048;
        private readonly string _path;
        private readonly FreezeRole _role;
        private readonly ConcurrentQueue<string> _queue = new();
        private readonly ConcurrentQueue<string> _errors = new();
        private readonly ConcurrentDictionary<long, Operation> _active = new();
        private readonly Thread _writer;
        private readonly long _start = Stopwatch.GetTimestamp();
        private int _queued, _errorCount, _activeCount, _stopping;
        private long _dropped, _nextId, _uiPending, _storageFailures;
        private Action<Action>? _post;

        internal Session(string path, FreezeRole role, Version version)
        {
            _path = path;
            _role = role == FreezeRole.Service ? role : FreezeRole.Widget;
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "Freeze diagnostics" };
            Record(FreezeEvent.Started, version.Major, version.Minor, version.Build);
            Record(FreezeEvent.BuildRevision, version.Revision, 1); // b = trace schema version
        }

        internal void Start() => _writer.Start();
        internal void AttachUi(Action<Action> post) => Volatile.Write(ref _post, post);

        internal void Record(FreezeEvent code, long a = 0, long b = 0, long c = 0) =>
            Enqueue(Format(code, "event", 0, a, b, c));

        private string Format(FreezeEvent code, string kind, long id, long a, long b, long c)
        {
            // Enum.IsDefined prevents arbitrary numeric values from creating uncontrolled names.
            string name = Enum.IsDefined(code) ? code.ToString() : "Unknown";
            if (kind == "error")
                return string.Create(CultureInfo.InvariantCulture,
                    $"{DateTime.UtcNow:O} role={_role} up_ms={Age(_start)} event={name} kind=error depth={id} error={ErrorName(a)} hresult={b} native={c}\n");
            return string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.UtcNow:O} role={_role} up_ms={Age(_start)} event={name} kind={kind} op={id} a={a} b={b} c={c}\n");
        }

        private void Enqueue(string line)
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            if (Interlocked.Increment(ref _queued) > QueueLimit)
            {
                Interlocked.Decrement(ref _queued);
                Interlocked.Increment(ref _dropped);
                return;
            }
            _queue.Enqueue(line);
        }

        internal IDisposable? Measure(FreezeEvent code, long a)
        {
            if (Volatile.Read(ref _stopping) != 0) return null;
            if (Interlocked.Increment(ref _activeCount) > 128)
            {
                Interlocked.Decrement(ref _activeCount);
                Interlocked.Increment(ref _dropped);
                return null;
            }
            long id = Interlocked.Increment(ref _nextId);
            var operation = new Operation(this, code, id);
            _active[id] = operation;
            Enqueue(Format(code, "begin", id, a, 0, 0));
            return operation;
        }

        private sealed class Operation(Session owner, FreezeEvent code, long id) : IDisposable
        {
            internal readonly long Started = Stopwatch.GetTimestamp();
            internal readonly FreezeEvent Code = code;
            private int _done;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) != 0) return;
                owner._active.TryRemove(id, out _);
                Interlocked.Decrement(ref owner._activeCount);
                owner.Enqueue(owner.Format(Code, "end", id, Age(Started), 0, 0));
            }
        }

        private static long Age(long stamp) => (long)Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;

        private void Pulse()
        {
            Record(FreezeEvent.Heartbeat, GC.GetTotalMemory(false), ThreadPool.PendingWorkItemCount,
                GC.CollectionCount(2));
            try
            {
                using var process = Process.GetCurrentProcess();
                Record(FreezeEvent.Resources, (long)process.TotalProcessorTime.TotalMilliseconds,
                    process.WorkingSet64, process.Threads.Count);
            }
            catch (Exception ex) { ErrorLocal(FreezeEvent.Resources, ex); }
            foreach (var (id, operation) in _active)
                if (Age(operation.Started) >= 2000)
                    Enqueue(Format(operation.Code, "active", id, Age(operation.Started), 0, 0));
            var post = Volatile.Read(ref _post);
            if (post == null) return;
            long pending = Volatile.Read(ref _uiPending);
            if (pending != 0)
            {
                Record(FreezeEvent.UiProbe, Age(pending), 0); // waiting for the one outstanding probe
                return;
            }
            long now = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _uiPending, now);
            try
            {
                post(() =>
                {
                    Record(FreezeEvent.UiProbe, Age(now), 1); // dispatcher acknowledged
                    Interlocked.Exchange(ref _uiPending, 0);
                });
            }
            catch (Exception ex)
            {
                ErrorLocal(FreezeEvent.UiException, ex);
                Interlocked.Exchange(ref _uiPending, 0);
            }
        }

        internal void ErrorLocal(FreezeEvent code, Exception? ex, int depth = 0)
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            if (Interlocked.Increment(ref _errorCount) > 128)
            {
                Interlocked.Decrement(ref _errorCount);
                Interlocked.Increment(ref _dropped);
                return;
            }
            _errors.Enqueue(Format(code, "error", depth, ErrorKind(ex), ex?.HResult ?? 0,
                ex is Win32Exception native ? native.NativeErrorCode : 0));
        }

        private void WriteLoop()
        {
            long lastPulse = Stopwatch.GetTimestamp();
            string? pending = null;
            while (true)
            {
                try
                {
                    if (Volatile.Read(ref _stopping) == 0 && Age(lastPulse) >= 2000)
                    {
                        Pulse();
                        lastPulse = Stopwatch.GetTimestamp();
                    }
                    if (pending == null)
                    {
                        var batch = new StringBuilder();
                        long lost = Interlocked.Exchange(ref _dropped, 0);
                        if (lost != 0) batch.Append(Format(FreezeEvent.Dropped, "event", 0, lost, 0, 0));
                        while (batch.Length < 32_000 && _errors.TryDequeue(out string? error))
                        {
                            Interlocked.Decrement(ref _errorCount);
                            batch.Append(error);
                        }
                        while (batch.Length < 48_000 && _queue.TryDequeue(out string? line))
                        {
                            Interlocked.Decrement(ref _queued);
                            batch.Append(line);
                        }
                        if (batch.Length > 0) pending = batch.ToString();
                    }
                    if (pending != null)
                    {
                        AppendBounded(_path, pending);
                        pending = null;
                        long failed = Interlocked.Exchange(ref _storageFailures, 0);
                        // Health records bypass the full producer queue, so recovery/loss stays visible.
                        if (failed != 0) pending = Format(FreezeEvent.StorageRetry, "event", 0, failed, 0, 0);
                    }
                }
                catch
                {
                    // Disk contention/full/unavailable: retry this bounded batch on the writer only.
                    // Never recursively log arbitrary filesystem exception text.
                    Interlocked.Increment(ref _storageFailures);
                }
                if (Volatile.Read(ref _stopping) != 0)
                {
                    if (pending != null || (_queue.IsEmpty && _errors.IsEmpty)) break;
                    continue; // flush remaining batches promptly on orderly exit
                }
                Thread.Sleep(250);
            }
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            Record(FreezeEvent.Stopped);
            Interlocked.Exchange(ref _stopping, 1);
            Interlocked.CompareExchange(ref _current, null, this);
            if (_writer.IsAlive && Thread.CurrentThread != _writer) _writer.Join(750);
            // No UI thread waits indefinitely for disk I/O. Thread is background if a device stalls.
        }
    }

    internal static void AppendBounded(string path, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        if (bytes.Length > MaxBytes) throw new ArgumentOutOfRangeException(nameof(text));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A competing process fails this open and retries asynchronously. Readers may copy the file.
        // No lock held by the UI or the monitor; no rotating backups or temporary file.
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (file.Length + bytes.Length > MaxBytes)
        {
            int keep = (int)Math.Min(file.Length, 3_500_000);
            var tail = new byte[keep];
            file.Position = file.Length - keep;
            file.ReadExactly(tail);
            int first = Array.IndexOf(tail, (byte)'\n') + 1;
            if (first == 0) first = keep;
            file.SetLength(0); // truncate BEFORE writing: no transient growth above the cap
            file.Position = 0;
            file.Write(tail.AsSpan(first));
        }
        file.Position = file.Length;
        file.Write(bytes);
        file.Flush();
    }
}
