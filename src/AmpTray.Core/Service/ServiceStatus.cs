using System;
using System.Diagnostics;
using System.Threading;

namespace AmpTray.Service;

/// <summary>
/// What the widget knows about "is the background service running", without waiting for the answer:
/// the question is put on a background thread (<see cref="LatestValue{T}"/>) and callers get the last
/// definite answer. Who reads the PSU hangs on it, so the rules are strict:
/// <list type="bullet">
/// <item>An answer is definite only when the system said "running" or "stopped/not installed". A
/// question that failed, or a service that is on its way down, is "could not tell" (null) and leaves
/// what was known as it was.</item>
/// <item>An answer is as old as its question: the time counted is when the question was put, not when
/// the answer came back, however long that took.</item>
/// <item>After the service was installed or removed, nothing is known until the system answers a
/// question put afterwards (<see cref="Invalidate"/>); the exit code of the installer is not an answer.</item>
/// </list>
/// </summary>
public sealed class ServiceStatus : IDisposable
{
    private readonly record struct Answer(int Generation, long Asked, bool? Running);

    private readonly LatestValue<Answer> _query;
    private readonly TimeSpan _refresh, _retry;
    private readonly object _gate = new();
    private int _generation;
    private bool? _running; // the last definite answer, null: none
    private long _asked;    // when the question that got it was put

    /// <param name="query">True running, false stopped or not installed, null could not tell. May block; never called on the caller's thread.</param>
    /// <param name="refresh">Ask again when the last answer came this long ago (default 10 s).</param>
    /// <param name="retry">Ask again this soon after a "could not tell" (default 1 s).</param>
    public ServiceStatus(Func<bool?> query, TimeSpan? refresh = null, TimeSpan? retry = null)
    {
        _refresh = refresh ?? TimeSpan.FromSeconds(10);
        _retry = retry ?? TimeSpan.FromSeconds(1);
        _query = new LatestValue<Answer>(() =>
        {
            int generation = Volatile.Read(ref _generation);
            long asked = Stopwatch.GetTimestamp();
            return new Answer(generation, asked, query());
        }, "Service status");
        _query.Updated += OnAnswer;
    }

    /// <summary>
    /// Raised after every definite answer and after <see cref="Invalidate"/>, on the background thread
    /// or the invalidating one. Carries nothing: handlers read the current state, and must not block.
    /// </summary>
    public event Action? Updated;

    /// <summary>
    /// The last definite answer, without waiting for a new one; a new question is put in the background
    /// when it is due. Null when there is none, or when its question was put longer ago than
    /// <paramref name="maxAge"/> (no definite answer since: the question fails or is stuck).
    /// </summary>
    public bool? LastKnown(TimeSpan? maxAge = null)
    {
        bool? running;
        long asked;
        lock (_gate)
        {
            running = _running;
            asked = _asked;
        }
        AskIfDue();
        if (running == null) return null;
        if (maxAge is { } limit && Stopwatch.GetElapsedTime(asked) > limit) return null;
        return running;
    }

    /// <summary>
    /// True when the system said "stopped or not installed" in answer to a question put at or after
    /// <paramref name="since"/> (a <see cref="Stopwatch.GetTimestamp"/> value). What was known before
    /// does not count, however recent. While there is no such answer the question is put again.
    /// </summary>
    public bool StoppedSince(long since)
    {
        bool answered, stopped;
        lock (_gate)
        {
            answered = _running != null && _asked >= since;
            stopped = answered && _running == false;
        }
        if (answered) AskIfDue();
        else _query.Request(); // refused while a question is under way
        return stopped;
    }

    /// <summary>
    /// The service was just installed or removed, or an attempt at it ended: nothing is known any more.
    /// The answer to a question already under way is discarded and the question is put again.
    /// </summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            Volatile.Write(ref _generation, _generation + 1);
            _running = null;
            _asked = 0;
        }
        _query.Request(); // refused while the old question is under way: OnAnswer then asks again
        Updated?.Invoke();
    }

    private void AskIfDue()
    {
        bool any = _query.TryGet(out Answer last, out TimeSpan since);
        bool due;
        lock (_gate) due = !any || last.Generation != _generation || since > (last.Running == null ? _retry : _refresh);
        if (due) _query.Request();
    }

    private void OnAnswer()
    {
        if (!_query.TryGet(out Answer answer, out _)) return;
        bool stale;
        lock (_gate)
        {
            stale = answer.Generation != _generation;
            if (!stale)
            {
                if (answer.Running is not { } running) return; // could not tell: what was known stands, and ages
                _running = running;
                _asked = answer.Asked;
            }
        }
        if (stale) _query.Request(); // asked before the service was installed or removed: not about now
        else Updated?.Invoke();
    }

    public void Dispose() => _query.Dispose();
}

/// <summary>
/// Who reads the PSU: the background service while it runs, else the widget. Two readers on one
/// device is what must not happen, so the widget is held to more than "the last answer said stopped":
/// <list type="bullet">
/// <item>It <b>starts</b> reading only on the system's word that the service is stopped or not
/// installed, given in answer to a question put after it wanted to start. An older answer, or none,
/// leaves the PSU to the service.</item>
/// <item>It <b>goes on</b> reading while the last definite answer is "stopped": a question that fails
/// later takes nothing away from a reader that is rightly there.</item>
/// <item>It lets go when the answer is "running", when nothing is known any more (the service was
/// just installed or removed), and when another device is selected (that is starting again, also
/// while it is still waiting to start). Device ids are compared exactly, as the PSU monitor compares
/// them: whatever makes the monitor open a device anew needs a new answer.</item>
/// </list>
/// Not thread-safe: the widget calls it on its UI thread. Never blocks.
/// </summary>
public sealed class PsuOwnership
{
    private readonly ServiceStatus _status;
    private string? _device; // the device the widget is the reader of; null: it is not
    private string? _wanted; // the device it is waiting to read; null: not waiting
    private long _wantedAt;  // since when

    public PsuOwnership(ServiceStatus status) => _status = status;

    /// <summary>True: leave the device to the service. False: the widget reads <paramref name="device"/>.</summary>
    public bool ServiceReads(string device)
    {
        if (_device != null)
        {
            if (_device == device && _status.LastKnown() == false) return false;
            _device = null;
        }
        if (_wanted != device)
        {
            _wanted = device;
            _wantedAt = Stopwatch.GetTimestamp();
        }
        if (!_status.StoppedSince(_wantedAt)) return true;
        _wanted = null;
        _device = device;
        return false;
    }

    /// <summary>The widget stopped reading (PSU monitoring switched off, device gone): starting again needs a new answer.</summary>
    public void Release()
    {
        _device = null;
        _wanted = null;
    }
}
