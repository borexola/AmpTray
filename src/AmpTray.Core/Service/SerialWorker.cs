using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace AmpTray.Service;

/// <summary>
/// Does pieces of work that may be slow (a file append) one after the other, in the order they were
/// handed in, on one background thread, so the caller need not wait for them. A caller that wants its
/// piece done before it goes on may wait, but only so long: when the work in hand has already taken
/// that long, nobody waits for it any more. Behind work that does not return, at most a fixed number
/// of pieces queue up; further ones are refused.
/// </summary>
internal sealed class SerialWorker
{
    private readonly string _name;
    private readonly int _limit;
    private readonly object _gate = new();
    private readonly Queue<Item> _queue = new();
    private Thread? _thread;
    private long _busySince; // when the piece in hand was taken; 0: none

    private sealed class Item(Action work)
    {
        public readonly Action Work = work;
        public readonly ManualResetEventSlim Done = new(false);
    }

    public SerialWorker(string name, int limit)
    {
        _name = name;
        _limit = limit;
    }

    /// <summary>
    /// Hands in one piece of work. True when it was done within <paramref name="wait"/>. False when it
    /// is still queued or in hand (it is done later), when the queue was full, or when no thread could
    /// be started (then it is not done at all). Never throws. Waits at most <paramref name="wait"/>,
    /// counted from the call, and less by the time the piece in hand has taken already.
    /// </summary>
    public bool Post(Action work, TimeSpan wait)
    {
        long called = Stopwatch.GetTimestamp();
        try
        {
            Item item;
            TimeSpan used;
            lock (_gate)
            {
                if (_queue.Count >= _limit) return false;
                if (_thread == null)
                {
                    var thread = new Thread(Loop) { IsBackground = true, Name = _name };
                    thread.Start();
                    _thread = thread; // only one that did start
                }
                item = new Item(work);
                _queue.Enqueue(item);
                // Whichever is longer: getting this far, or the piece in hand so far (they overlap).
                used = Stopwatch.GetElapsedTime(called);
                if (_busySince != 0 && Stopwatch.GetElapsedTime(_busySince) is var busy && busy > used) used = busy;
                Monitor.PulseAll(_gate);
            }
            TimeSpan allowed = wait - used;
            return allowed > TimeSpan.Zero && item.Done.Wait(allowed);
        }
        catch
        {
            return false; // no thread to be had, or the wait was interrupted: the caller's own work matters more
        }
    }

    /// <summary>Waits until nothing is queued or in hand, at most <paramref name="timeout"/>. True when that was reached.</summary>
    public bool Idle(TimeSpan timeout)
    {
        long start = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            while (_queue.Count > 0 || _busySince != 0)
            {
                TimeSpan left = timeout - Stopwatch.GetElapsedTime(start);
                if (left <= TimeSpan.Zero) return false;
                Monitor.Wait(_gate, left);
            }
            return true;
        }
    }

    private void Loop()
    {
        while (true)
        {
            Item item;
            lock (_gate)
            {
                while (_queue.Count == 0) Monitor.Wait(_gate);
                item = _queue.Dequeue();
                _busySince = Stopwatch.GetTimestamp();
            }
            try { item.Work(); }
            catch { /* a piece that fails is lost; the next one is tried */ }
            lock (_gate)
            {
                _busySince = 0;
                Monitor.PulseAll(_gate);
            }
            item.Done.Set();
        }
    }
}
