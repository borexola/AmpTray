using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AmpTray.Device;
using AmpTray.Gpu;
using AmpTray.Platform;
using AmpTray.Psu;
using AmpTray.Logging;

namespace AmpTray.Service;

/// <summary>
/// Headless version of what the widget does for protection: poll the device and the GPU, log to CSV
/// and evaluate the auto-shutdown rules. Runs inside the background service, so it works from boot with
/// nobody signed in. WireView requests remain read-only; opted-in Windows PSU access uses its fixed telemetry query.
/// </summary>
public sealed class BackgroundMonitor : IDisposable
{
    private readonly object _gate = new();
    private readonly ShutdownMonitor _rules = new();
    private readonly DataLogger _logger = new();
    private readonly IFpsSource _fps = PlatformServices.Current.CreateFpsSource();
    private readonly Timer _reload;
    private readonly List<CardWatch> _extras = new();
    private readonly MsiPsuMonitor? _psu;
    private readonly MsiPsuProtection _psuRules = new();
    private MsiPsuSettings _psuSettings = new();
    private PendingRule? _issuedPsu;

    private volatile ServiceSettings _cfg;
    /// <summary>Whether another card claims a meter; rebuilt wherever <see cref="_cfg"/> is set, read by the main poller.</summary>
    private volatile Func<string, bool> _claims;
    private bool _disposed;
    private string? _mainGpuName;
    private string? _lastGpuId; // the GPU the main card's GPU rule is timing
    private DateTime _cfgStamp;
    private DevicePoller? _device;
    private GpuPoller? _gpu;
    private SensorSnapshot? _last;
    private GpuSnapshot? _lastGpu;
    private bool _issued;
    private DateTime _retryNotBefore = DateTime.MinValue;
    private string _pendingSummary = "";
    private DateTime _cancelStamp;

    public BackgroundMonitor(IMsiPsuAccess? psuAccess = null)
    {
        _reload = new Timer(_ => ReloadIfChanged(), null, Timeout.Infinite, Timeout.Infinite);
        _cfg = ServiceSettings.Load();
        _claims = CardSettings.ClaimedBy(_cfg.ExtraCards);
        var access = psuAccess ?? PlatformServices.Current.CreateMsiPsuAccess();
        if (access != null)
        {
            _psu = new MsiPsuMonitor(access);
            _psu.Changed += OnPsu;
        }
    }

    public void Start()
    {
        _cfgStamp = Stamp();
        _cancelStamp = ServiceSettings.CancelRequestStamp(); // an old request from before this start means nothing
        ServiceSettings.Log($"Monitor starting (poll {_cfg.PollMs} ms, armed={_cfg.Shutdown.Enabled}, logging={_cfg.LogEnabled})");

        // Reads the current claims each time, so a reload that claims or frees a meter is followed.
        _device = new DevicePoller(_cfg.PollMs, _cfg.WireViewSerial, serial => _claims(serial));
        _device.ConnectionChanged += port => { ServiceSettings.Log(port == null ? "Device disconnected" : $"Device connected on {port}"); if (port == null) OnDisconnected(); };
        _device.Sample += OnSample;
        _gpu = new GpuPoller(_cfg.PollMs, _cfg.GpuIndex, _cfg.GpuId);
        _gpu.Sample += OnGpu;
        _rules.MaxGap = TimeSpan.FromSeconds(Math.Max(10, _cfg.PollMs * 4 / 1000.0));

        _device.Start();
        _gpu.Start();
        lock (_gate) StartExtras();
        _fps.SetInterval(_cfg.PollMs);
        _fps.Start();
        lock (_gate) ConfigurePsu();
        _reload.Change(1000, 1000);
    }

    /// <summary>Resume from sleep or hibernation: reconnect the device and GPU, forget rule timers.</summary>
    public void OnResume()
    {
        lock (_gate)
        {
            _rules.Reset();
            _psuRules.Reset();
            if (_issuedPsu != null)
            {
                PcShutdown.Abort();
                _issuedPsu = null;
                _issued = false;
            }
            foreach (var w in _extras) w.Reconnect();
            _pendingSummary = "";
        }
        _device?.Reconnect();
        _gpu?.Reconnect();
        ServiceSettings.Log("Resumed from sleep: reconnecting");
    }

    private void ConfigurePsu()
    {
        _psuRules.MaxGap = TimeSpan.FromSeconds(Math.Max(10, _cfg.PollMs * 4 / 1000.0));
        _psuSettings = _cfg.MsiPsu.ToSettings();
        _psu?.Configure(_psuSettings, _cfg.PollMs);
    }

    private void OnPsu()
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.ServicePsu);
        lock (_gate)
        {
            if (_disposed) return;
            Evaluate(false, false);
        }
    }

    private void OnSample(SensorSnapshot s)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _last = s;
            if (_cfg.LogEnabled) _logger.Write(s, _lastGpu, _cfg.LogFolder, _cfg.LogIntervalSeconds);
            Evaluate(deviceFresh: true, gpuFresh: false);
        }
    }

    private void OnGpu(GpuSnapshot? g)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (GpuInfo.IsAnother(ref _lastGpuId, g?.Uuid))
            {
                // Another GPU is the main card's now: the GPU rule's timer was about the last one.
                _rules.Reset(ShutdownRule.GpuTemperature);
                ServiceSettings.Log("Main GPU changed: its rule timer starts over");
            }
            _lastGpu = g;
            if (!string.IsNullOrWhiteSpace(g?.Name)) _mainGpuName = g.Name;
            Evaluate(deviceFresh: false, gpuFresh: g != null);
        }
    }

    private void OnDisconnected()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _last = null;
            Evaluate(deviceFresh: false, gpuFresh: false);
        }
    }

    /// <summary>
    /// The user pressed Cancel in the widget: stop the rules that are timing from firing
    /// until their condition clears, and call off a shutdown this service already scheduled.
    /// Caller holds <see cref="_gate"/>.
    /// </summary>
    private void CheckCancelRequest()
    {
        var stamp = ServiceSettings.CancelRequestStamp();
        if (stamp == _cancelStamp) return;
        _cancelStamp = stamp;

        var suppressed = _rules.SuppressActive().Select(r => r.ToString()).ToList();
        _psuRules.Suppress(now: DateTime.Now);
        foreach (var w in _extras) suppressed.AddRange(w.Rules.SuppressActive().Select(r => $"{r} ({w.Label})"));
        bool wasIssued = _issued;
        if (_issued)
        {
            PcShutdown.Abort();
            _issued = false;
            _issuedPsu = null;
            _retryNotBefore = DateTime.MinValue;
        }
        _pendingSummary = "";
        ServiceSettings.Log($"Shutdown cancelled by user in the widget (rules paused: {(suppressed.Count == 0 ? "none" : string.Join(", ", suppressed))}{(wasIssued ? "; scheduled shutdown aborted" : "")})");
        PcShutdown.Log(_cfg.LogFolder, "Cancelled by user (service)" + (wasIssued ? ": scheduled shutdown aborted" : ""));
    }

    /// <summary>
    /// One CardWatch per other card in the settings. A card whose id, GPU and meter are unchanged keeps its watcher (and its
    /// rule timers); the others get a new one. Returns the removed watchers, already detached and with their CSVs closed,
    /// for the caller to dispose after releasing the lock: disposing joins the polling threads, which may be waiting for the
    /// lock in <see cref="OnExtra"/>. Caller holds the lock.
    /// </summary>
    private List<CardWatch> StartExtras()
    {
        var cfg = _cfg;
        var tags = CardSettings.FileTags(cfg.ExtraCards);
        var before = new List<CardWatch>(_extras);
        // A kept watcher keeps its CSV name through a rename; a new card must not take that name.
        var keptTags = new HashSet<string>(before.Where(w => cfg.ExtraCards.Any(w.Matches)).Select(w => w.FileTag), StringComparer.OrdinalIgnoreCase);
        int added = 0;
        var gone = CardWatch.Reconcile(_extras, cfg.ExtraCards, card =>
        {
            added++;
            string tag = tags.TryGetValue(card.Id, out var t) ? t : card.FileTag();
            if (keptTags.Contains(tag)) tag = card.Id;
            var w = new CardWatch(card, cfg.PollMs, tag);
            w.ConnectionChanged += (c, port) => ServiceSettings.Log(port == null ? $"Device disconnected ({c.Label})" : $"Device connected on {port} ({c.Label})");
            w.Changed += OnExtra;
            w.Start();
            return w;
        });
        foreach (var w in gone)
        {
            w.Changed -= OnExtra;
            w.Logger.Close(); // before a new watcher opens the same card's CSV
        }
        int kept = _extras.Count - added;
        foreach (var w in _extras) if (before.Contains(w)) w.SetPollMs(cfg.PollMs);
        if (added > 0 || gone.Count > 0)
        {
            ServiceSettings.Log($"Card watchers: {kept} kept, {added} added, {gone.Count} removed");
            if (gone.Count > 0)
                ServiceSettings.Log($"Rule timers reset for removed or rewired card(s): {string.Join(", ", gone.Select(w => w.Label))}");
        }
        return gone;
    }

    /// <summary>Detaches every watcher (caller holds the lock) and returns them for the caller to dispose after releasing it.</summary>
    private List<CardWatch> StopExtras()
    {
        var gone = new List<CardWatch>(_extras);
        foreach (var w in gone) w.Changed -= OnExtra;
        _extras.Clear();
        return gone;
    }

    private static void DisposeAll(List<CardWatch> watches)
    {
        foreach (var w in watches) w.Dispose();
    }

    private void OnExtra(CardWatch w, bool deviceFresh, bool gpuFresh)
    {
        lock (_gate)
        {
            if (_disposed || !_extras.Contains(w)) return; // stopped, or replaced by a reload meanwhile
            if (_cfg.LogEnabled) w.Log(deviceFresh, gpuFresh, _cfg.LogFolder, _cfg.LogIntervalSeconds);
            Evaluate(deviceFresh: false, gpuFresh: false, extra: w, extraDeviceFresh: deviceFresh, extraGpuFresh: gpuFresh);
        }
    }

    private void Evaluate(bool deviceFresh, bool gpuFresh, CardWatch? extra = null, bool extraDeviceFresh = false, bool extraGpuFresh = false)
    {
        CheckCancelRequest();
        var now = DateTime.Now;
        var gpu = _lastGpu != null && (now - _lastGpu.Timestamp).TotalSeconds < 10 ? _lastGpu : null;
        var main = _rules.Evaluate(_last, gpu, now, _cfg.Shutdown, deviceFresh, gpuFresh);
        if (_extras.Count > 0) main = CardWatch.Tag(main, CardWatch.LabelFor(_mainGpuName, _cfg.WireViewSerial, "Main"), "");
        var pending = new List<PendingRule>(main.Pending);
        PendingRule? triggered = main.Triggered;
        foreach (var w in _extras)
        {
            // Every card's timers run on each call so their gap and grace checks happen; only the card that read counts it as fresh.
            bool df = w == extra && extraDeviceFresh, gf = w == extra && extraGpuFresh;
            var r = w.EvaluateRules(now, _cfg.Shutdown, df, gf);
            pending.AddRange(r.Pending);
            triggered ??= r.Triggered;
        }
        var psuState = _psu?.State; // one look: what is judged is what is published
        var psu = _psuRules.EvaluateShutdown(psuState?.Sample, now, _psuSettings, _cfg.Shutdown.Enabled, psuState?.Interruptions ?? 0);
        pending.AddRange(psu.Pending);
        triggered ??= psu.Triggered;
        if (psuState != null) MsiPsuServiceFeed.Publish(psuState, _cfg);
        // PSU loss, disarm, edits and disable invalidate an already scheduled PSU countdown too.
        if (_issuedPsu is { } issued && psu.Pending.All(p => p.Card != issued.Card))
        {
            PcShutdown.Abort();
            _issued = false;
            _issuedPsu = null;
            ServiceSettings.Log("PSU shutdown countdown aborted: condition or monitoring changed");
        }
        var result = new ShutdownEvaluation(pending, triggered);

        // Log a rule starting or stopping to count, but not every tick.
        string summary = string.Join("; ", result.Pending.Select(p => p.Condition));
        if (summary != _pendingSummary)
        {
            ServiceSettings.Log(summary.Length == 0 ? "No rule pending" : "Pending: " + summary);
            _pendingSummary = summary;
        }

        if (result.Triggered is PendingRule p && !_issued && now >= _retryNotBefore)
        {
            string reason = p.Rule == ShutdownRule.Psu ? p.Condition : $"{ShutdownMonitor.Describe(p.Rule, _cfg.Shutdown)}: {p.Condition}";
            _issued = true;
            _issuedPsu = p.Rule == ShutdownRule.Psu ? p : null;
            ServiceSettings.Log("Shutting down (service): " + reason);
            PcShutdown.Execute(reason, _cfg.LogFolder, _cfg.Shutdown.CountdownSeconds, message =>
            {
                lock (_gate)
                {
                    _issued = false;
                    _issuedPsu = null;
                    _retryNotBefore = DateTime.Now.AddSeconds(60);
                }
                ServiceSettings.Log("Shutdown failed: " + message + " (retry in 60 s)");
            });
        }
    }

    private static DateTime Stamp()
    {
        try { return File.Exists(ServiceSettings.FilePath) ? File.GetLastWriteTimeUtc(ServiceSettings.FilePath) : DateTime.MinValue; }
        catch { return DateTime.MinValue; }
    }

    private int _reloadTicks;

    /// <summary>Picks up settings the widget saved; rule timers are kept, pollers adopt the new rate.</summary>
    private void ReloadIfChanged()
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.ServiceReload);
        // Every ~10 minutes (and once shortly after start) return idle pages to the OS.
        if (_reloadTicks++ % 600 == 10) PlatformServices.Current.TrimMemory();

        // A cancel must work even while no samples arrive (device unplugged, GPU gone).
        lock (_gate)
        {
            if (_disposed) return;
            CheckCancelRequest();
        }

        var stamp = Stamp();
        if (stamp == _cfgStamp)
        {
            lock (_gate) { if (!_disposed && _psu != null) Evaluate(false, false); }
            return;
        }
        List<CardWatch> gone = new();
        lock (_gate)
        {
            if (_disposed) return;
            _cfgStamp = stamp;
            var old = _cfg;
            _cfg = ServiceSettings.Load();
            ConfigurePsu();
            _claims = CardSettings.ClaimedBy(_cfg.ExtraCards);
            if (_device != null) { _device.IntervalMs = _cfg.PollMs; _device.WantedSerial = _cfg.WireViewSerial; }
            if (_gpu != null) { _gpu.IntervalMs = _cfg.PollMs; _gpu.DeviceIndex = _cfg.GpuIndex; _gpu.DeviceId = _cfg.GpuId; }
            _fps.SetInterval(_cfg.PollMs);
            _rules.MaxGap = TimeSpan.FromSeconds(Math.Max(10, _cfg.PollMs * 4 / 1000.0));
            if (!CardSettings.SameList(old.ExtraCards, _cfg.ExtraCards)) gone = StartExtras();
            else foreach (var w in _extras) w.SetPollMs(_cfg.PollMs);
            if (!_cfg.LogEnabled) { _logger.Close(); foreach (var w in _extras) w.Logger.Close(); }
            ServiceSettings.Log($"Settings reloaded (poll {_cfg.PollMs} ms, armed={_cfg.Shutdown.Enabled}, logging={_cfg.LogEnabled})");
            if (_psu != null) Evaluate(false, false);
        }
        DisposeAll(gone);
    }

    public void Dispose()
    {
        List<CardWatch> gone;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_issuedPsu != null) PcShutdown.Abort();
            gone = StopExtras();
        }
        _reload.Dispose();
        if (_psu != null)
        {
            _psu.Changed -= OnPsu;
            _psu.Dispose();
            try { _psu.Completion.Wait(TimeSpan.FromSeconds(2)); } catch { }
            MsiPsuServiceFeed.Clear();
        }
        _fps.Dispose();
        _device?.Dispose();
        _gpu?.Dispose();
        DisposeAll(gone);
        _logger.Dispose();
        ServiceSettings.Log("Monitor stopped");
    }

    /// <summary>Runs the monitor in this process for a while (developer check: AmpTray.exe /monitor:30).</summary>
    public static int RunForSeconds(int seconds)
    {
        using var m = new BackgroundMonitor();
        m.Start();
        Thread.Sleep(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 3600)));
        return 0;
    }
}
