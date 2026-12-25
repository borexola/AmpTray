using System;
using System.Diagnostics;
using System.Threading;
using AmpTray.Logging;

namespace AmpTray.Service;

/// <summary>
/// The user cancelled a shutdown in the widget: tell the background service to stand down (the
/// cancel flag it watches) and call off a shutdown it already scheduled. Both steps touch things
/// that can take as long as the system likes (a file, the service controller, a process start), so
/// neither runs on the caller's thread, and neither waits for the other for long: a Cancel click
/// must never be held up, and one stalled step must not cost the other.
/// </summary>
public static class ServiceStandDown
{
    /// <summary>How long the abort waits for the flag, so that in the ordinary case the flag is written first.</summary>
    internal static readonly TimeSpan FlagWait = TimeSpan.FromMilliseconds(500);
    /// <summary>
    /// After this long nothing is aborted any more: a shutdown scheduled by then is not the one that
    /// was cancelled. (Tests shorten it.)
    /// </summary>
    internal static TimeSpan Window = TimeSpan.FromSeconds(30);

    private static readonly object Gate = new();
    private static int _pending;

    /// <summary>
    /// Returns at once. On background threads: the cancel flag is written, and
    /// <paramref name="serviceInstalled"/> is asked. Only with the service installed is a scheduled
    /// shutdown aborted: without it no shutdown of ours can be scheduled, and other programs'
    /// shutdowns are left alone. The abort waits for the flag at most <see cref="FlagWait"/>; if the
    /// flag is written only after that, the service is asked about again and the abort is issued once
    /// more (the service may have scheduled a shutdown in between). Nothing is aborted later than
    /// <see cref="Window"/> after this call. Every call is a cancel of its own.
    /// </summary>
    public static void Begin(Func<bool> serviceInstalled, Func<bool>? requestCancel = null, Action? abort = null)
    {
        var run = new Run(Stopwatch.GetTimestamp(), serviceInstalled, requestCancel ?? ServiceSettings.RequestCancel, abort ?? PcShutdown.Abort);
        Start("Shutdown cancel flag", run.Flag);
        Start("Shutdown abort", run.Abort);
    }

    /// <summary>
    /// Waits, at most <paramref name="timeout"/>, for stand-downs under way to finish: on exit, so
    /// that a Cancel clicked just before still reaches the service. True when none is left.
    /// </summary>
    public static bool Finish(TimeSpan timeout)
    {
        long start = Stopwatch.GetTimestamp();
        lock (Gate)
        {
            while (_pending > 0)
            {
                TimeSpan left = timeout - Stopwatch.GetElapsedTime(start);
                if (left <= TimeSpan.Zero) return false;
                Monitor.Wait(Gate, left);
            }
            return true;
        }
    }

    private sealed class Run(long began, Func<bool> serviceInstalled, Func<bool> requestCancel, Action abort)
    {
        private readonly object _gate = new();
        private readonly ManualResetEventSlim _flagged = new(false);
        private bool _flagDone, _abortedBeforeFlag;

        private bool InTime => Stopwatch.GetElapsedTime(began) < Window;

        // Trace, CancelFlag: a = 1 written, 0 not (no service folder, or the write failed).
        public void Flag()
        {
            bool written = false, again;
            try
            {
                using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.CancelFlag);
                written = requestCancel();
            }
            finally
            {
                lock (_gate)
                {
                    _flagDone = true;
                    again = written && _abortedBeforeFlag;
                }
                _flagged.Set();
            }
            FreezeDiagnostics.Record(FreezeEvent.CancelFlag, written ? 1 : 0);
            if (!again) return;
            // The abort went ahead without the flag; the service may have scheduled a shutdown since.
            // The service is asked about again: it may have been removed since, and then whatever is
            // scheduled now is not ours.
            if (!InTime)
            {
                FreezeDiagnostics.Record(FreezeEvent.CancelAbort, 3, 2);
                return;
            }
            bool present = serviceInstalled();
            if (!present || !InTime)
            {
                FreezeDiagnostics.Record(FreezeEvent.CancelAbort, present ? 3 : 0, 2);
                return;
            }
            abort();
            FreezeDiagnostics.Record(FreezeEvent.CancelAbort, 2);
        }

        // Trace, CancelAbort: a = 0 no service, 1 abort attempted (not: succeeded), 2 attempted again
        // after a late flag, 3 the answer came too late to act on; b = 1 attempted before the flag was
        // written, 2 decided at the second attempt.
        public void Abort()
        {
            using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.CancelAbort);
            bool present = serviceInstalled(); // asked at once, beside the flag
            TimeSpan left = FlagWait - Stopwatch.GetElapsedTime(began);
            if (left > TimeSpan.Zero) _flagged.Wait(left);
            if (!present)
            {
                FreezeDiagnostics.Record(FreezeEvent.CancelAbort, 0);
                return;
            }
            if (!InTime)
            {
                FreezeDiagnostics.Record(FreezeEvent.CancelAbort, 3);
                return;
            }
            bool early;
            lock (_gate) early = _abortedBeforeFlag = !_flagDone;
            abort();
            FreezeDiagnostics.Record(FreezeEvent.CancelAbort, 1, early ? 1 : 0);
        }
    }

    private static void Start(string name, Action work)
    {
        lock (Gate) _pending++;
        try
        {
            new Thread(() =>
            {
                try { work(); }
                catch { /* best effort: the other step and the service's own rules go on */ }
                finally { Done(); }
            }) { IsBackground = true, Name = name }.Start();
        }
        catch
        {
            Done(); // no thread to be had for this step: the other one is still tried
        }
    }

    private static void Done()
    {
        lock (Gate)
        {
            _pending--;
            Monitor.PulseAll(Gate);
        }
    }
}
