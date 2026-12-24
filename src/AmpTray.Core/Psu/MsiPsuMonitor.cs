using System;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Logging;

namespace AmpTray.Psu;

public sealed record MsiPsuState(bool Enabled, MsiPsuSnapshot? Sample, string Status);

/// <summary>
/// Consent boundary for the Windows PSU reader. Construction does no discovery or I/O.
/// A disabled/unaccepted setting cannot open a device. Workers are serialized, cancelled on disable,
/// and cannot publish readings after their permission has been withdrawn.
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
    private MsiPsuState _state = new(false, null, "");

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
            _state = new(enabled, null, enabled ? "Waiting for PSU readings…" : "");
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
            token.ThrowIfCancellationRequested();
            IMsiPsuConnection opened;
            using (FreezeDiagnostics.Measure(FreezeEvent.PsuOpen))
                opened = _access.Open(new(id, "MSI MPG Ai1300TS PCIE5"), token);
            using var connection = opened;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                MsiPsuSnapshot? sample;
                using (FreezeDiagnostics.Measure(FreezeEvent.PsuRead))
                    sample = connection.Read(token);
                token.ThrowIfCancellationRequested();
                if (sample == null)
                    throw new InvalidOperationException("The PSU did not return a valid telemetry reply. Monitoring has stopped.");
                Publish(generation, sample, "");
                FreezeDiagnostics.Record(FreezeEvent.PsuSample);
                int interval;
                lock (_gate) interval = _interval;
                if (token.WaitHandle.WaitOne(interval)) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FreezeDiagnostics.Record(FreezeEvent.PsuCancelled);
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.PsuStopped, ex);
            // Never expose device paths/serials or retain a stale healthy-looking reading after failure.
            Publish(generation, null, "PSU monitoring stopped. The device is unavailable, busy, or not ready. Turn monitoring off and on to retry.");
        }
    }

    private void Publish(long generation, MsiPsuSnapshot? sample, string status)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation || !_state.Enabled) return;
            _state = new(true, sample, status);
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
            _state = new(false, null, "");
        }
    }
}
