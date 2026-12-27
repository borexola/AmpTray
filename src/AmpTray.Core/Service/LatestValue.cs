using System;
using System.Diagnostics;
using System.Threading;

namespace AmpTray.Service;

/// <summary>
/// Runs a read that may be slow (a file, the service controller) on its own thread and keeps the
/// latest result, so the caller, a UI thread above all, never waits for it. One read at a time:
/// a request made while a read is running is not queued, and a read that never returns costs
/// one idle thread, not the UI. The value is only replaced by a completed read; the caller
/// judges its age.
/// </summary>
public sealed class LatestValue<T> : IDisposable
{
    private readonly Func<T> _read;
    private readonly string _name;
    private readonly object _gate = new();
    private Thread? _thread;
    private bool _requested, _busy, _disposed;
    private long _busySince;
    private Result? _latest;

    private sealed record Result(T Value, long Stamp);

    public LatestValue(Func<T> read, string name)
    {
        _read = read;
        _name = name;
    }

    /// <summary>Raised on the reader thread after each completed read. Handlers must not block.</summary>
    public event Action? Updated;

    /// <summary>
    /// Asks for a read. False when one is already running or waiting to run (or after Dispose):
    /// the caller then works with the value it has, which is how a stuck read becomes visible as age.
    /// </summary>
    public bool Request()
    {
        lock (_gate)
        {
            if (_disposed || _busy || _requested) return false;
            _requested = true;
            if (_thread == null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = _name };
                _thread.Start();
            }
            else Monitor.Pulse(_gate);
            return true;
        }
    }

    /// <summary>The latest completed read and how long ago it finished. False before the first one.</summary>
    public bool TryGet(out T value, out TimeSpan age)
    {
        var latest = Volatile.Read(ref _latest);
        if (latest == null)
        {
            value = default!;
            age = TimeSpan.MaxValue;
            return false;
        }
        value = latest.Value;
        age = Stopwatch.GetElapsedTime(latest.Stamp);
        return true;
    }

    /// <summary>How long the read now running has been running; zero when none is.</summary>
    public TimeSpan BusyFor
    {
        get { lock (_gate) return _busy ? Stopwatch.GetElapsedTime(_busySince) : TimeSpan.Zero; }
    }

    private void Run()
    {
        while (true)
        {
            lock (_gate)
            {
                while (!_requested && !_disposed) Monitor.Wait(_gate);
                if (_disposed) return;
                _requested = false;
                _busy = true;
                _busySince = Stopwatch.GetTimestamp();
            }
            bool done = false;
            T value = default!;
            try
            {
                value = _read();
                done = true;
            }
            catch
            {
                // A read reports its own failures as a value. Anything else keeps the previous value,
                // which then ages; this thread must survive it.
            }
            lock (_gate)
            {
                _busy = false;
                if (_disposed) return; // a read that outlived its owner is not published
                if (done) Volatile.Write(ref _latest, new Result(value, Stopwatch.GetTimestamp()));
            }
            if (!done) continue;
            try { Updated?.Invoke(); }
            catch { /* a listener's failure is not the reader's */ }
        }
    }

    /// <summary>
    /// Stops taking requests. Does not wait: a read stuck in the system must not hold up an exit. A read
    /// that returns later is not published; a listener being called at this very moment still runs,
    /// so listeners check their own state.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Monitor.Pulse(_gate);
        }
    }
}
