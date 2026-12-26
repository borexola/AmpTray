using System;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Logging;

namespace AmpTray.Psu;

/// <param name="Interruptions">
/// Goes up each time the readings stop (a failed read, monitoring switched off or over to another
/// device). Two states with different numbers are not one unbroken run of readings, even when both
/// carry a reading and whoever looks saw nothing in between (<see cref="MsiPsuProtection"/>).
/// </param>
public sealed record MsiPsuState(bool Enabled, MsiPsuSnapshot? Sample, string Status, long Interruptions = 0);

/// <summary>
/// Consent boundary for the Windows PSU reader. Construction does no discovery or I/O.
/// A disabled/unaccepted setting cannot open a device. Workers are serialized, cancelled on disable,
/// and cannot publish readings after their permission has been withdrawn.
/// A failed open or read closes the handle and is tried again on a new one after a pause
/// (<see cref="RetryWait"/>); only a device that is not the supported model ends the worker.
/// </summary>
public sealed class MsiPsuMonitor : IDisposable
{
    private readonly IMsiPsuAccess _access;
    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;
    private Task _worker = Task.CompletedTask;
    private long _generation;
    private string _device = "";
    private int _interval = 1000;
    private bool _disposed;
    // Starts where no other reader will be: a restarted service, or the other program's reader, is a break in the readings too.
    private long _interruptions = Random.Shared.NextInt64(1, long.MaxValue / 2);
    private MsiPsuState _state = new(false, null, "");

    internal const string RetryingStatus = "No PSU readings. The device is unavailable, busy, or not ready. Trying again…";
    internal const string StoppedStatus = "PSU monitoring stopped. The device is unavailable, busy, or not ready. Turn monitoring off and on to retry.";

    /// <summary>
    /// How long to wait before opening the device again, given how many attempts in a row have
    /// failed (1 for the first). A reading that arrives starts the count over.
    /// </summary>
    internal Func<int, TimeSpan> RetryWait { get; set; } = DefaultRetryWait;

    /// <summary>2 s, doubling with each further failure, a minute at most.</summary>
    internal static TimeSpan DefaultRetryWait(int failures) =>
        TimeSpan.FromSeconds(Math.Min(60, 2 * Math.Pow(2, Math.Clamp(failures - 1, 0, 30))));

    public MsiPsuMonitor(IMsiPsuAccess access) => _access = access;
    public MsiPsuState State { get { lock (_gate) return _state; } }
    public Task Completion { get { lock (_gate) return _worker; } }
    /// <summary>Read State when processing this notification; do not cache queued sample payloads.</summary>
    public event Action? Changed;

    public void Configure(MsiPsuSettings settings, int intervalMs)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _interval = Math.Clamp(intervalMs, 500, 5000);
            bool enabled = settings.CanMonitor;
            if (_state.Enabled == enabled && (!enabled || _device == settings.DeviceId)) return;
            FreezeDiagnostics.Record(FreezeEvent.PsuConfigure, enabled ? 1 : 0, _interval);
            _cancel?.Cancel();
            _cancel = null; // the old worker owns disposal of its cancellation source
            long generation = ++_generation;
            _device = enabled ? settings.DeviceId : "";
            _state = new(enabled, null, enabled ? "Waiting for PSU readings…" : "", ++_interruptions);
            if (enabled)
            {
                var cancellation = new CancellationTokenSource();
                _cancel = cancellation;
                string device = _device;
                // A fast off/on cannot open two handles while a previous read is still cancelling.
                Task previous = _worker;
                _worker = Task.Run(async () =>
                {
                    try { await previous.ConfigureAwait(false); } catch { }
                    try { Run(device, generation, cancellation.Token); }
                    finally
                    {
                        lock (_gate)
                            if (ReferenceEquals(_cancel, cancellation)) _cancel = null;
                        cancellation.Dispose();
                    }
                });
            }
        }
        Notify();
    }

    private void Run(string id, long generation, CancellationToken token)
    {
        try
        {
            int failures = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    IMsiPsuConnection opened;
                    using (FreezeDiagnostics.Measure(FreezeEvent.PsuOpen))
                        opened = _access.Open(new(id, "MSI MPG Ai1300TS PCIE5"), token);
                    // Left by any failure below: a handle that failed an exchange is never used again.
                    using var connection = opened;
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        MsiPsuSnapshot? sample;
                        using (FreezeDiagnostics.Measure(FreezeEvent.PsuRead))
                            sample = connection.Read(token);
                        token.ThrowIfCancellationRequested();
                        if (sample == null)
                            throw new InvalidOperationException("The PSU did not return a valid telemetry reply.");
                        Publish(generation, sample, "");
                        FreezeDiagnostics.Record(FreezeEvent.PsuSample);
                        failures = 0;
                        int interval;
                        lock (_gate) interval = _interval;
                        if (token.WaitHandle.WaitOne(interval)) return;
                    }
                }
                // Switched off meanwhile: whatever the device call failed with, this is the end, not a failure to retry.
                catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
                catch (NotSupportedException ex)
                {
                    // Not the supported model, or not its report layout: asking again changes nothing,
                    // and a device that is something else is not to be opened over and over.
                    FreezeDiagnostics.Error(FreezeEvent.PsuStopped, ex);
                    Publish(generation, null, StoppedStatus);
                    return;
                }
                catch (Exception ex)
                {
                    FreezeDiagnostics.Error(FreezeEvent.PsuStopped, ex);
                    // Never expose device paths/serials or retain a stale healthy-looking reading after failure.
                    Publish(generation, null, RetryingStatus);
                }
                // Not answering yet (seen a second after Windows started), unplugged, or held by
                // another program: none of that lasts, and nobody is there to switch a service off and on.
                token.ThrowIfCancellationRequested();
                failures++;
                int wait = (int)Math.Clamp(RetryWait(failures).TotalMilliseconds, 1, 3_600_000);
                FreezeDiagnostics.Record(FreezeEvent.PsuRetry, failures, wait);
                if (token.WaitHandle.WaitOne(wait)) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FreezeDiagnostics.Record(FreezeEvent.PsuCancelled);
        }
        catch (Exception ex)
        {
            // Only the retry rule itself can land here. Say so instead of leaving "trying again" up.
            FreezeDiagnostics.Error(FreezeEvent.PsuStopped, ex);
            Publish(generation, null, StoppedStatus);
        }
    }

    private void Publish(long generation, MsiPsuSnapshot? sample, string status)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation || !_state.Enabled) return;
            if (sample == null) _interruptions++;
            _state = new(true, sample, status, _interruptions);
        }
        Notify();
    }

    private void Notify()
    {
        try { Changed?.Invoke(); } catch { /* a display subscriber must not escape the polling worker */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ++_generation;
            _cancel?.Cancel();
            _cancel = null;
            _state = new(false, null, "", ++_interruptions);
        }
    }
}
