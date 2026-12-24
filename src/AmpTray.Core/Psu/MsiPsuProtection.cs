using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AmpTray.Psu;

/// <summary>Independent PSU thresholds. No synthetic WireView samples, guessed sensors or device writes.</summary>
public sealed class MsiPsuProtection
{
    public TimeSpan MaxGap { get; set; } = TimeSpan.FromSeconds(10);
    private readonly AlertMonitor _alarms = new();
    private DateTime? _alarmStamp, _shutdownStamp;
    private readonly Dictionary<string, State> _states = new();
    private sealed class State
    {
        public DateTime Since, LastTrue;
        public int Count;
        public bool Suppressed;
    }

    private MsiPsuSnapshot? Valid(MsiPsuSnapshot? sample, DateTime now) =>
        sample != null && now >= sample.Timestamp && now - sample.Timestamp <= MaxGap ? sample : null;

    public IReadOnlyList<ActiveAlert> EvaluateAlerts(MsiPsuSnapshot? sample, DateTime now, MsiPsuSettings settings)
    {
        sample = settings.CanMonitor ? Valid(sample, now) : null;
        if (sample == null) { _alarms.Reset(); _alarmStamp = null; return Array.Empty<ActiveAlert>(); }
        if (_alarmStamp > sample.Timestamp) _alarms.Reset();
        bool fresh = _alarmStamp != sample.Timestamp;
        _alarmStamp = sample.Timestamp;
        _alarms.MaxGap = MaxGap;
        return _alarms.Evaluate(null, null, now, settings.Alerts, fresh, false, sample)
            .Select(a => a with { Id = "psu/" + a.Id }).ToArray();
    }

    public ShutdownEvaluation EvaluateShutdown(MsiPsuSnapshot? sample, DateTime now, MsiPsuSettings settings, bool armed)
    {
        sample = settings.CanMonitor && armed ? Valid(sample, now) : null;
        if (sample == null)
        {
            ResetShutdown();
            return new(Array.Empty<PendingRule>(), null);
        }
        if (_shutdownStamp > sample.Timestamp || (_shutdownStamp is { } last && sample.Timestamp - last > MaxGap))
            ResetShutdown();
        bool fresh = _shutdownStamp != sample.Timestamp;
        _shutdownStamp = sample.Timestamp;
        var seen = new HashSet<string>();
        var pending = new List<PendingRule>();
        PendingRule? triggered = null;
        foreach (var rule in settings.ShutdownRules)
        {
            var reading = AlertReading.Find(rule.Reading);
            if (!rule.Enabled || reading?.Psu != true || !double.IsFinite(rule.Value) || !double.IsFinite(rule.Seconds)) continue;
            // Editing a threshold changes its pending identity as well as resetting its timer,
            // so an on-screen/OS countdown for the old definition is cancelled.
            string key = string.Create(CultureInfo.InvariantCulture,
                $"psu/{rule.Id}/{rule.Reading}/{rule.Below}/{rule.Value}/{rule.Seconds}");
            seen.Add(key);
            double? value = reading.PsuValue(sample);
            bool held = value is double v && (rule.Below ? v <= rule.Value : v >= rule.Value);
            if (!_states.TryGetValue(key, out var state))
            {
                if (!fresh || !held) continue;
                _states[key] = state = new() { Since = now, LastTrue = now };
            }
            if (fresh)
            {
                if (held) { state.Count++; state.LastTrue = now; }
                else if (now - state.LastTrue > ShutdownMonitor.ClearGrace) { _states.Remove(key); continue; }
            }
            if (state.Suppressed) continue;
            var remaining = TimeSpan.FromSeconds(Math.Max(ShutdownMonitor.MinGrace.TotalSeconds,
                Math.Clamp(rule.Seconds, 0, AlertRule.MaxSeconds))) - (now - state.Since);
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            var p = new PendingRule(ShutdownRule.Psu, rule.Describe(), remaining, key);
            pending.Add(p);
            if (fresh && held && remaining == TimeSpan.Zero && state.Count >= ShutdownMonitor.MinConsecutive)
                triggered ??= p;
        }
        foreach (var key in _states.Keys.Where(k => !seen.Contains(k)).ToArray()) _states.Remove(key);
        return new(pending, triggered);
    }

    public void Suppress(string? key = null)
    {
        foreach (var (id, state) in _states)
            if (key == null || key == id) state.Suppressed = true;
    }

    public void ResetShutdown() { _states.Clear(); _shutdownStamp = null; }
    public void Reset() { ResetShutdown(); _alarms.Reset(); _alarmStamp = null; }
}
