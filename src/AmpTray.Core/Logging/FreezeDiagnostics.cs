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
    UiException, TaskException, FatalException,
    // Trace schema 2: the widget's reads of the service's files, and the trace's own threads.
    FpsRead, FpsOpen, FpsParse, FpsResult, FpsPublish, FeedOpen, FeedParse,
    WriterStage, WriterSlow, PulseStage, PublishFallback,
    // A shutdown cancelled in the widget: the two steps towards the service, and the shutdown log.
    CancelFlag, CancelAbort, ShutdownLogSlow,
    // The service's values handed to the widget through shared memory instead of files.
    SharedCreate, SharedOpen, SharedRead,
    // The PSU reader tries again after a failed open or read: a = failures in a row, b = wait in ms.
    PsuRetry
}

public enum FreezeRole { Widget, Service }

/// <summary>
/// Temporary, privacy-allowlisted investigation trace. Callers enqueue numeric records only.
/// One background thread owns all file I/O; a second one takes the pulse and probes the UI, so
/// neither a stuck dispatcher nor a stuck file stops the other from being reported.
/// Each Windows process has its own file (a writer stuck with a shared file open once cost the
/// other process its records); each stays under 2,500,000 bytes, 5,000,000 together, rollover included.
/// </summary>
public static class FreezeDiagnostics
{
    /// <summary>The single file both processes shared in trace schema 1. Removed when a schema 2 writer starts.</summary>
    public const string LegacyFileName = "freeze-diagnostics.txt";
    public const int MaxBytes = 2_500_000;
    private const int KeepBytes = 1_750_000;
    private static Session? _current;

    public static string FileNameFor(FreezeRole role) =>
        role == FreezeRole.Service ? "freeze-diagnostics-service.txt" : "freeze-diagnostics-widget.txt";

    /// <summary>Starts this process's trace in the given folder.</summary>
    public static IDisposable Start(string folder, FreezeRole role, Version version)
    {
        var session = new Session(Path.Combine(folder, FileNameFor(role)), role, version,
            Path.Combine(folder, LegacyFileName));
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
        private readonly string? _legacy;
        private readonly FreezeRole _role;
        private readonly ConcurrentQueue<string> _queue = new();
        private readonly ConcurrentQueue<string> _errors = new();
        private readonly ConcurrentDictionary<long, Operation> _active = new();
        private readonly Thread _writer, _pulse;
        private readonly ManualResetEventSlim _stop = new(false);
        private readonly long _start = Stopwatch.GetTimestamp();
        private int _queued, _errorCount, _activeCount, _stopping;
        private long _dropped, _nextId, _uiPending, _storageFailures;
        // Each of the two threads publishes what it is doing, and the other one reports it when it
        // takes too long. Stage and start are one object, so the reader never pairs one stage's
        // number with another's start.
        private sealed record Mark(int Stage, long Since);
        private static readonly Mark Idle = new(0, 0);
        private Mark _writerMark = Idle, _pulseMark = Idle;
        private int _beforeClose, _failureStage, _failureCode;
        private Action<Action>? _post;
        private readonly BoundedFile _file;
        /// <summary>The file append; tests replace it to stand in for a file system that does not answer.</summary>
        internal Action<string, string, Action<int>?> Append;

        internal Session(string path, FreezeRole role, Version version, string? legacy = null)
        {
            _path = path;
            _legacy = legacy;
            _file = new BoundedFile(path);
            Append = (_, text, stage) => _file.Append(text, stage);
            _role = role == FreezeRole.Service ? role : FreezeRole.Widget;
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "Freeze diagnostics" };
            _pulse = new Thread(PulseLoop) { IsBackground = true, Name = "Freeze diagnostics pulse" };
            Record(FreezeEvent.Started, version.Major, version.Minor, version.Build);
            Record(FreezeEvent.BuildRevision, version.Revision, 2); // b = trace schema version
        }

        internal void Start()
        {
            _writer.Start();
            _pulse.Start();
        }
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

        // Pulse stages: 1 counters, 2 operations in flight, 3 UI probe, 4 process figures.
        // Writer stages: 1 folder, 2 open, 3 rollover, 4 write, 5 flush, 6 close, 7 old shared file,
        // 8 close after one of 3-5 failed.
        private void PulseLoop()
        {
            while (!_stop.Wait(2000))
            {
                try { Pulse(); }
                catch { /* the pulse must outlive anything it measures */ }
                EnterPulse(0);
            }
        }

        private void EnterPulse(int stage) =>
            Volatile.Write(ref _pulseMark, stage == 0 ? Idle : new Mark(stage, Stopwatch.GetTimestamp()));

        private void Pulse()
        {
            EnterPulse(1);
            Record(FreezeEvent.Heartbeat, GC.GetTotalMemory(false), ThreadPool.PendingWorkItemCount,
                GC.CollectionCount(2));
            EnterPulse(2);
            foreach (var (id, operation) in _active)
                if (Age(operation.Started) >= 2000)
                    Enqueue(Format(operation.Code, "active", id, Age(operation.Started), 0, 0));
            // The writer, stuck in one file call: which call, and for how long so far.
            Mark writing = Volatile.Read(ref _writerMark);
            if (writing.Stage != 0 && Age(writing.Since) >= 2000)
                Enqueue(Format(FreezeEvent.WriterStage, "active", 0, Age(writing.Since), writing.Stage, 0));
            EnterPulse(3);
            ProbeUi();
            // Last: reading the process's own figures enumerates system state and may itself be slow.
            EnterPulse(4);
            try
            {
                using var process = Process.GetCurrentProcess();
                Record(FreezeEvent.Resources, (long)process.TotalProcessorTime.TotalMilliseconds,
                    process.WorkingSet64, process.Threads.Count);
            }
            catch (Exception ex) { ErrorLocal(FreezeEvent.Resources, ex); }
        }

        private void ProbeUi()
        {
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

        /// <summary>The writer moves to another file call (0 = none). A call that took long is recorded once it returns.</summary>
        private void EnterWriter(int stage)
        {
            Mark previous = Volatile.Read(ref _writerMark);
            if (stage == 8) _beforeClose = previous.Stage; // a failed call is closed before its exception arrives
            Volatile.Write(ref _writerMark, stage == 0 ? Idle : new Mark(stage, Stopwatch.GetTimestamp()));
            if (previous.Stage != 0 && Age(previous.Since) >= 250)
                Record(FreezeEvent.WriterSlow, Age(previous.Since), previous.Stage);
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
            // Schema 1 left one file shared by both processes: an old copy would be mistaken for a new
            // trace, and it counts against the 5,000,000 bytes. Tried again for a while if it is in use.
            bool legacyLeft = _legacy != null && !RemoveLegacy();
            int legacyTries = 1;
            long legacyTried = Stopwatch.GetTimestamp();
            long pulseReported = Stopwatch.GetTimestamp();
            string? pending = null;
            while (true)
            {
                try
                {
                    if (legacyLeft && legacyTries < 40 && Age(legacyTried) >= 30_000)
                    {
                        legacyLeft = !RemoveLegacy();
                        legacyTries++;
                        legacyTried = Stopwatch.GetTimestamp();
                    }
                    // The pulse thread, stuck in one stage: say so from here, every two seconds.
                    Mark pulsing = Volatile.Read(ref _pulseMark);
                    if (pulsing.Stage != 0 && Age(pulsing.Since) >= 2000 && Age(pulseReported) >= 2000)
                    {
                        Enqueue(Format(FreezeEvent.PulseStage, "active", 0, Age(pulsing.Since), pulsing.Stage, 0));
                        pulseReported = Stopwatch.GetTimestamp();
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
                        Append(_path, pending, EnterWriter);
                        EnterWriter(0);
                        pending = null;
                        long failed = Interlocked.Exchange(ref _storageFailures, 0);
                        // Health records bypass the full producer queue, so recovery/loss stays visible.
                        // b and c: the last failure's HResult and the file call it happened in.
                        if (failed != 0)
                            pending = Format(FreezeEvent.StorageRetry, "event", 0, failed,
                                Volatile.Read(ref _failureCode), Volatile.Read(ref _failureStage));
                    }
                }
                catch (Exception ex)
                {
                    // Disk contention/full/unavailable: retry this bounded batch on the writer only.
                    // Never recursively log arbitrary filesystem exception text: the code and the call only.
                    int at = Volatile.Read(ref _writerMark).Stage;
                    Volatile.Write(ref _failureCode, ex.HResult);
                    Volatile.Write(ref _failureStage, at == 8 ? _beforeClose : at);
                    EnterWriter(0);
                    Interlocked.Increment(ref _storageFailures);
                }
                if (Volatile.Read(ref _stopping) != 0)
                {
                    if (pending != null || (_queue.IsEmpty && _errors.IsEmpty)) break;
                    continue; // flush remaining batches promptly on orderly exit
                }
                Thread.Sleep(250);
            }
            EnterWriter(6);
            try { _file.Dispose(); }
            catch { /* the trace ends here either way */ }
            EnterWriter(0);
        }

        /// <summary>True when the old shared file is gone.</summary>
        private bool RemoveLegacy()
        {
            EnterWriter(7);
            try
            {
                File.Delete(_legacy!); // no error when it is not there
                return true;
            }
            catch { return false; } // in use (an old build still running) or not ours to delete
            finally { EnterWriter(0); }
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            Record(FreezeEvent.Stopped);
            Interlocked.Exchange(ref _stopping, 1);
            _stop.Set();
            Interlocked.CompareExchange(ref _current, null, this);
            if (_writer.IsAlive && Thread.CurrentThread != _writer) _writer.Join(750);
            // No UI thread waits indefinitely for disk I/O. Thread is background if a device stalls.
        }
    }

    /// <summary>
    /// One append: open, write, close. <paramref name="stage"/> is told which file call comes next
    /// (the writer stages), so a stuck one can be named. The running trace keeps its file open
    /// instead (<see cref="BoundedFile"/>).
    /// </summary>
    internal static void AppendBounded(string path, string text, Action<int>? stage = null)
    {
        var file = new BoundedFile(path);
        bool failed = true;
        try
        {
            file.Append(text, stage);
            failed = false;
        }
        finally
        {
            // After a failure the file is closed already, as stage 8.
            if (!failed)
            {
                stage?.Invoke(6);
                file.Dispose();
            }
        }
    }

    /// <summary>
    /// The trace file, capped at <see cref="MaxBytes"/> and kept open from one batch to the next.
    /// Opening a file by name is the call that a user's system held up for up to 48 s at a time, in
    /// both processes at once; a file that is already open is not opened again. Others may read and
    /// copy it meanwhile (they must allow for it being written). After a failed call the file is
    /// closed and opened afresh for the next batch.
    /// </summary>
    internal sealed class BoundedFile(string path) : IDisposable
    {
        private FileStream? _file;

        public void Append(string text, Action<int>? stage = null)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            if (bytes.Length > MaxBytes) throw new ArgumentOutOfRangeException(nameof(text));
            if (_file == null)
            {
                stage?.Invoke(1);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // A second copy of the same process fails this open and retries asynchronously. No
                // lock held by the UI or the monitor; no rotating backups or temporary file.
                stage?.Invoke(2);
                _file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            }
            FileStream file = _file;
            bool failed = true;
            try
            {
                stage?.Invoke(3);
                if (file.Length + bytes.Length > MaxBytes)
                {
                    // Whatever the size of this batch, old and new together stay under the cap.
                    int keep = (int)Math.Min(file.Length, Math.Min(KeepBytes, MaxBytes - bytes.Length));
                    var tail = new byte[keep];
                    file.Position = file.Length - keep;
                    file.ReadExactly(tail);
                    int first = Array.IndexOf(tail, (byte)'\n') + 1;
                    if (first == 0) first = keep;
                    file.SetLength(0); // truncate BEFORE writing: no transient growth above the cap
                    file.Position = 0;
                    file.Write(tail.AsSpan(first));
                }
                stage?.Invoke(4);
                file.Position = file.Length;
                file.Write(bytes);
                stage?.Invoke(5);
                file.Flush();
                failed = false;
            }
            finally
            {
                if (failed)
                {
                    stage?.Invoke(8);
                    _file = null;
                    file.Dispose();
                }
            }
        }

        public void Dispose()
        {
            FileStream? file = _file;
            _file = null;
            file?.Dispose();
        }
    }
}
