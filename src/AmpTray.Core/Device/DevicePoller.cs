using System;
using System.Threading;

namespace AmpTray.Device;

/// <summary>Background loop: find the device, poll it, rescan after repeated failures.</summary>
public sealed class DevicePoller : IDisposable
{
    private const int RescanDelayMs = 3000;
    private const int FailuresBeforeRescan = 3;

    private readonly WireViewReader _reader = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private volatile int _intervalMs;
    private volatile bool _rescan;
    private volatile bool _clearFaults;
    private volatile string _wanted;
    private readonly Func<string, bool>? _isTaken;

    /// <summary>Drop the current port and look for the device again right away (resume from sleep, USB reset).</summary>
    public void Reconnect()
    {
        _reader.ForgetRejections();
        _rescan = true;
        _wake.Set();
    }

    /// <summary>
    /// Asks the device to clear its faults, unless one it is set to power the PC off for is active
    /// (see <see cref="WireViewReader.ClearFaults"/>). Done on the polling thread before its next
    /// read, so the following sample already shows the result. <see cref="ClearFaultsDone"/> reports
    /// how it ended; a request made while the device is gone is reported as not sent.
    /// </summary>
    public void ClearFaults()
    {
        _clearFaults = true;
        _wake.Set();
    }

    /// <summary>Waits for the interval, cancellation, or a Reconnect() or ClearFaults() request.</summary>
    private void Pause(int ms)
    {
        WaitHandle.WaitAny(new[] { _cts.Token.WaitHandle, _wake }, ms);
    }

    /// <summary>Raised on the polling thread with a fresh sample.</summary>
    public event Action<SensorSnapshot>? Sample;

    /// <summary>Raised on the polling thread; argument is the COM port, or null when disconnected.</summary>
    public event Action<string?>? ConnectionChanged;

    /// <summary>Raised on the polling thread after a ClearFaults() request, with how it ended.</summary>
    public event Action<ClearFaultsResult>? ClearFaultsDone;

    public DevicePoller(int intervalMs, string wantedSerial = "", Func<string, bool>? isTaken = null)
    {
        _intervalMs = intervalMs;
        _wanted = wantedSerial ?? "";
        _isTaken = isTaken;
        _thread = new Thread(Run) { IsBackground = true, Name = "WireView poller" };
    }

    private volatile string _serial = "";

    /// <summary>USB serial of the meter connected now; "" when none (or it reports none). Safe to read from any thread.</summary>
    public string Serial => _serial;

    /// <summary>The meter to read by USB serial; "" = any meter another card has not claimed. A change looks again at once.</summary>
    public string WantedSerial
    {
        get => _wanted;
        set
        {
            string v = value ?? "";
            if (v == _wanted) return;
            _wanted = v;
            _rescan = true;
            _wake.Set();
        }
    }

    public int IntervalMs
    {
        get => _intervalMs;
        set => _intervalMs = Math.Clamp(value, 250, 5000);
    }

    public string? MutexProblem => _reader.MutexProblem;

    public void Start() => _thread.Start();

    private void Run()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                _rescan = false;
                if (!_reader.TryConnect(_wanted, _isTaken == null ? null : Taken))
                {
                    if (_clearFaults)
                    {
                        // A request made for a device that has gone must not fire on a later one.
                        _clearFaults = false;
                        Raise(() => ClearFaultsDone?.Invoke(new(ClearFaultsOutcome.NotSent, 0)));
                    }
                    Pause(RescanDelayMs);
                    continue;
                }
                _serial = _reader.Serial;
                Raise(() => ConnectionChanged?.Invoke(_reader.PortName));

                int failures = 0;
                while (!ct.IsCancellationRequested && failures < FailuresBeforeRescan && !_rescan && Fits(_serial, _wanted, Taken))
                {
                    if (_clearFaults)
                    {
                        _clearFaults = false;
                        var result = new ClearFaultsResult(ClearFaultsOutcome.NotSent, 0);
                        try { result = _reader.ClearFaults(); }
                        catch { /* unplugged or port grabbed; reported as not sent */ }
                        Raise(() => ClearFaultsDone?.Invoke(result));
                    }

                    SensorSnapshot? s = null;
                    try { s = _reader.ReadSensors(); }
                    catch { /* unplugged or port grabbed; counted below */ }

                    if (s != null)
                    {
                        failures = 0;
                        Raise(() => Sample?.Invoke(s));
                    }
                    else
                    {
                        failures++;
                    }
                    Pause(_intervalMs);
                }
                _serial = "";
                Raise(() => ConnectionChanged?.Invoke(null));
            }
        }
        finally
        {
            // The thread owns the reader: disposing it here can never race a read in progress.
            _reader.Dispose();
        }
    }

    /// <summary>
    /// Whether the connected meter is still the one this poller should read (the choice or the claims
    /// may have changed): with <paramref name="wanted"/> set, the meter with that serial; without, any
    /// meter that reports no serial or whose serial <paramref name="isTaken"/> does not claim.
    /// </summary>
    internal static bool Fits(string serial, string wanted, Func<string, bool>? isTaken) => wanted.Length > 0
        ? string.Equals(serial, wanted, StringComparison.OrdinalIgnoreCase)
        : serial.Length == 0 || isTaken == null || !isTaken(serial);

    /// <summary>The caller's claim check, guarded: it runs on the polling thread, where a throw would end the process.</summary>
    private bool Taken(string s)
    {
        try { return _isTaken != null && _isTaken(s); }
        catch { return false; }
    }

    private static void Raise(Action a)
    {
        try { a(); }
        catch { /* a subscriber fault must not kill the polling thread */ }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _wake.Set();
        if (_thread.IsAlive && !_thread.Join(5000)) return; // still inside a serial call; leave the handles for it
        _cts.Dispose();
        _wake.Dispose();
    }
}
