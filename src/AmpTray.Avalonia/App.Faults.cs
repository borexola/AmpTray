using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using AmpTray.Device;
using AmpTray.Logging;

namespace AmpTray.Avalonia;

/// <summary>
/// Alerts for device faults and for the user's own rules: widget flash and banner, alarm sound,
/// desktop notification, acknowledge, test; clearing the device's faults.
/// </summary>
public partial class App
{
    private readonly AlarmPlayer _alarm = new();
    private readonly AlertTracker _alerts = new();
    private readonly AlertMonitor _customAlerts = new();
    private IReadOnlyList<ActiveAlert> _raised = Array.Empty<ActiveAlert>();
    private ushort _faultStatus;
    private ushort _lastLoggedFaults;
    private bool _alerting, _testing;
    private bool _canClear, _clearSent;
    private string _alertMessage = "";
    private DispatcherTimer? _testTimer;

    public bool AlarmAvailable => AlarmPlayer.IsAvailable;
    public bool NotificationsAvailable => Notifier.IsAvailable;

    private void InitFaults() { }

    private void ApplyAlertSettings()
    {
        if (_alerting) StartAlert(_alertMessage, raise: false); // re-run with the new alert options
    }

    private void HandleFaults(SensorSnapshot s)
    {
        if (_clearSent)
        {
            // First sample after a clear request: the device sends no reply, so this is the answer.
            _clearSent = false;
            if (s.FaultStatus == 0 && s.FaultLog == 0) AppLog.Info("fault", "clear-done", "The device cleared its faults");
            else AppLog.Warn("fault", "clear-unchanged", "The device still reports faults after the clear request",
                ("status", $"0x{s.FaultStatus:X4}"), ("log", $"0x{s.FaultLog:X4}"));
        }
        bool canClear = CanClearNow(s);
        if (canClear != _canClear)
        {
            _canClear = canClear;
            RefreshMenu(); // the tray's "Clear device faults" entry follows the device
        }

        _faultStatus = s.FaultStatus;
        UpdateAlerts(deviceFresh: true, gpuFresh: false);
    }

    /// <summary>
    /// Brings the alert up to date with the device's faults and the user's own rules. Called for every
    /// reading of the device or the GPU, and when the device goes away.
    /// </summary>
    private void UpdateAlerts(bool deviceFresh, bool gpuFresh, CardWatch? extra = null, bool extraDeviceFresh = false, bool extraGpuFresh = false)
    {
        var now = DateTime.Now;
        // A GPU reading older than a few polls is stale (driver hiccup); don't let it keep an alert alive.
        var gpu = _lastGpu != null && (now - _lastGpu.Timestamp).TotalSeconds < 10 ? _lastGpu : null;
        var before = _raised;
        var mine = _customAlerts.Evaluate(_last, gpu, now, _settings.CustomAlerts, deviceFresh, gpuFresh);
        _window?.SetAlertedTemps(AlertMonitor.AlertedTemps(mine, _settings.CustomAlerts, _last)); // the cells shown are the main card's
        if (_extras.Count > 0)
        {
            string label = MainLabel;
            mine = mine.Select(a => a with { Text = label + ": " + a.Text }).ToList();
        }
        // Every card's timers run on each call so their gap checks happen; only the card that read counts it as fresh.
        var all = new List<ActiveAlert>(mine);
        foreach (var w in _extras)
        {
            var theirs = w.EvaluateAlerts(now, _settings.CustomAlerts, w == extra && extraDeviceFresh, w == extra && extraGpuFresh);
            all.AddRange(theirs);
            if (_cardWidgets.TryGetValue(w, out var win))
            {
                // The rule ids came back as "card/rule": the cells alerted on its widget are its own.
                string prefix = w.Card.Id + "/";
                var own = theirs.Select(a => a.Id.StartsWith(prefix, StringComparison.Ordinal) ? a with { Id = a.Id[prefix.Length..] } : a).ToList();
                win.SetAlertedTemps(AlertMonitor.AlertedTemps(own, _settings.CustomAlerts, w.Last));
            }
        }
        _raised = all;

        // A fault stays what it was while the device is away: it has not been seen to clear.
        ushort active = _faultStatus;
        // The other meters' faults are read once: their pollers may change them while this runs.
        var others = _extras.Select(w => (Card: w, Faults: w.FaultStatus)).ToList();
        var keys = SensorSnapshot.Decode(active).Select(AlertTracker.FaultKey).Concat(_raised.Select(a => AlertTracker.RuleKey(a.Id)))
            .Concat(others.SelectMany(o => SensorSnapshot.Decode(o.Faults).Select(f => o.Card.Card.Id + "/" + AlertTracker.FaultKey(f)))).ToList();
        var change = _alerts.Update(keys);

        ushort fresh = 0;
        foreach (var f in SensorSnapshot.Decode(active))
            if (change.Fresh.Contains(AlertTracker.FaultKey(f))) fresh |= (ushort)(1 << (int)f);
        if (fresh != 0) AppLog.Warn("fault", "raised", "Fault reported: " + Names(fresh), ("status", $"0x{active:X4}"));
        else if (active == 0 && _lastLoggedFaults != 0) AppLog.Info("fault", "cleared", "All faults cleared");
        _lastLoggedFaults = active;
        if (fresh != 0 && _settings.Notify)
            Notifier.Send(Loc.T("WireView fault"), Names(fresh), Notifier.Urgency.Critical, 5000);
        foreach (var (w, faults) in others)
        {
            ushort wf = 0;
            foreach (var f in SensorSnapshot.Decode(faults))
                if (change.Fresh.Contains(w.Card.Id + "/" + AlertTracker.FaultKey(f))) wf |= (ushort)(1 << (int)f);
            if (wf == 0) continue;
            AppLog.Warn("fault", "raised", $"Fault reported ({w.Label}): " + Names(wf), ("status", $"0x{faults:X4}"), ("card", w.Card.Id));
            if (_settings.Notify) Notifier.Send(Loc.T("WireView fault"), w.Label + ": " + Names(wf), Notifier.Urgency.Critical, 5000);
        }

        foreach (var a in _raised.Where(a => change.Fresh.Contains(AlertTracker.RuleKey(a.Id))))
        {
            AppLog.Warn("alert", "raised", "Custom alert: " + a.Text, ("reading", a.Detail));
            if (_settings.Notify) Notifier.Send(Loc.T("AmpTray alert"), $"{a.Text} ({a.Detail})", Notifier.Urgency.Critical, 5000);
        }
        foreach (var a in before.Where(b => _raised.All(r => r.Id != b.Id)))
            AppLog.Info("alert", "cleared", "Custom alert over: " + a.Text);

        if (_testing) return;

        if (change.Unacknowledged)
        {
            string message = AlertMessage(active, others);
            if (!_alerting) StartAlert(message, raise: true);
            else if (message != _alertMessage)
            {
                _alertMessage = message;
                foreach (var win in AllWidgets) win.ShowAlert(message, _settings.FlashWidget);
            }
        }
        else if (_alerting)
        {
            StopAlert();
        }
    }

    /// <summary>Everything that is alerting: the faults (the main card's, then the other cards'), then the user's own alerts.</summary>
    private string AlertMessage(ushort faults, IReadOnlyList<(CardWatch Card, ushort Faults)> others) =>
        string.Join(", ", SensorSnapshot.Decode(faults).Select(SensorSnapshot.Describe)
            .Concat(others.SelectMany(o => SensorSnapshot.Decode(o.Faults).Select(f => o.Card.Label + ": " + SensorSnapshot.Describe(f))))
            .Concat(_raised.Select(a => a.Text)));

    private void StartAlert(string message, bool raise)
    {
        _alerting = true;
        _alertMessage = message;
        foreach (var win in AllWidgets)
        {
            win.HideAlert();
            win.ShowAlert(message, _settings.FlashWidget);
        }
        if (_settings.SoundAlarm) _alarm.Start(_settings.AlarmVolume); else _alarm.Stop();
        // Alarm and notification work with the widget hidden; this option additionally un-hides and raises the widget.
        if (raise && _settings.BringToFront && _window != null)
        {
            WantMainWidget(); // as with AmpTray hidden: the alert brings card 1's widget back, and it stays
            if (!_window.Shown) SetVisible(true);
            _window.BringToFront();
        }
        RefreshMenu();
        UpdateTray(force: true);
    }

    private void StopAlert()
    {
        _alerting = false;
        _testing = false;
        _testTimer?.Stop();
        foreach (var win in AllWidgets) win.HideAlert();
        _alarm.Stop();
        RefreshMenu();
        UpdateTray(force: true);
    }

    private void Acknowledge()
    {
        _alerts.Acknowledge();
        if (_alerting) AppLog.Info("fault", "acknowledged", "Alert acknowledged");
        StopAlert();
    }

    /// <summary>Clearing is offered only when the user allowed it in Settings and the device reports a fault.</summary>
    private bool CanClearNow(SensorSnapshot? s) =>
        _settings.CanClearFaults && s != null && (s.FaultStatus != 0 || s.FaultLog != 0);

    /// <summary>
    /// Asks the device to clear its faults (widget button and tray menu). The device layer sends nothing
    /// while a fault the device is set to power the PC off for is active, so this never holds off its shutdown.
    /// </summary>
    private void ClearDeviceFaults()
    {
        if (_poller == null || _last is not { } s || !CanClearNow(s)) return;
        AppLog.Info("fault", "clear", "Clear faults requested", ("status", $"0x{s.FaultStatus:X4}"), ("log", $"0x{s.FaultLog:X4}"));
        _poller.ClearFaults();
    }

    private void OnClearFaultsDone(ClearFaultsResult r)
    {
        _clearSent = r.Outcome == ClearFaultsOutcome.Cleared;
        string? note = null;
        switch (r.Outcome)
        {
            case ClearFaultsOutcome.NotSent:
                AppLog.Warn("fault", "clear-failed", "The clear request could not be sent to the device");
                note = Loc.T("The request could not be sent to the device.");
                break;
            case ClearFaultsOutcome.SettingsUnreadable:
                AppLog.Warn("fault", "clear-refused", "The device's settings could not be read, so nothing was cleared");
                note = Loc.T("The device's settings could not be read, so nothing was cleared.");
                break;
            case ClearFaultsOutcome.LeftAlone:
                AppLog.Info("fault", "clear-left-alone", "Nothing cleared: active with a device power-off action: " + Names(r.BlockedBy),
                    ("faults", $"0x{r.BlockedBy:X4}"));
                note = Loc.F("Nothing was cleared: {0} is active and the device is set to power the PC off for it. AmpTray sends no clear while such a fault is active.", Names(r.BlockedBy));
                break;
        }
        // The press must not look like it did nothing.
        if (note != null) Notifier.Send(Loc.T("Clear device faults"), note, Notifier.Urgency.Normal, 10000);
    }

    public void TestAlert()
    {
        AppLog.Info("fault", "test", "Test alert started");
        _testing = true;
        StartAlert(Loc.T("TEST") + ": " + SensorSnapshot.Describe(Fault.WireOverCurrent) + " " + Loc.T("(simulated)"), raise: true);
        _testTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _testTimer.Tick -= OnTestTimer;
        _testTimer.Tick += OnTestTimer;
        _testTimer.Stop();
        _testTimer.Start();
    }

    private void OnTestTimer(object? sender, EventArgs e)
    {
        if (_testing) StopAlert();
    }

    private static string Names(ushort bits) => string.Join(", ", SensorSnapshot.Decode(bits).Select(SensorSnapshot.Describe));
}
