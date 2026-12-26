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
    private long? _alarmRun, _shutdownRun; // MsiPsuState.Interruptions of the reading last judged; null: none
    private string _device = "";           // the PSU the rule states are about
    private readonly Dictionary<string, State> _states = new();
    private sealed class State
    {
        public DateTime Since, LastTrue;
        public int Count;
        public bool Suppressed;
        public bool Unseen;      // the readings stopped and nothing has been seen of it since
        public DateTime LostAt;  // when they stopped
    }

    /// <summary>The identity of a rule as it is now (an edit makes it another one); null: not a rule to judge.</summary>
    private static string? Key(AlertRule rule, out AlertReading? reading)
    {
        reading = AlertReading.Find(rule.Reading);
        if (!rule.Enabled || reading?.Psu != true || !double.IsFinite(rule.Value) || !double.IsFinite(rule.Seconds)) return null;
        return string.Create(CultureInfo.InvariantCulture,
            $"psu/{rule.Id}/{rule.Reading}/{rule.Below}/{rule.Value}/{rule.Seconds}");
    }

    private MsiPsuSnapshot? Valid(MsiPsuSnapshot? sample, DateTime now) =>
        sample != null && now >= sample.Timestamp && now - sample.Timestamp <= MaxGap ? sample : null;

    /// <param name="interruptions"><see cref="MsiPsuState.Interruptions"/> of the state <paramref name="sample"/> is from.</param>
    public IReadOnlyList<ActiveAlert> EvaluateAlerts(MsiPsuSnapshot? sample, DateTime now, MsiPsuSettings settings, long interruptions = 0)
    {
        sample = settings.CanMonitor ? Valid(sample, now) : null;
        // The readings stopped and came back between two calls: the same as a call that saw them gone.
        if (sample != null && _alarmRun is { } run && run != interruptions) sample = null;
        if (sample == null) { _alarms.Reset(); _alarmStamp = null; _alarmRun = null; return Array.Empty<ActiveAlert>(); }
        _alarmRun = interruptions;
        if (_alarmStamp > sample.Timestamp) _alarms.Reset();
        bool fresh = _alarmStamp != sample.Timestamp;
        _alarmStamp = sample.Timestamp;
        _alarms.MaxGap = MaxGap;
        return _alarms.Evaluate(null, null, now, settings.Alerts, fresh, false, sample)
            .Select(a => a with { Id = "psu/" + a.Id }).ToArray();
    }

    /// <summary>
    /// What is counting down and what has run out. Without a usable reading nothing is pending, and
    /// what was being timed is void: readings that come back start a new hold. A rule the user
    /// cancelled stays cancelled through that (the readings stopping is not its condition clearing;
    /// since the reader tries again by itself, it would otherwise count down again two seconds after a
    /// single failed read) until it is seen clear for <see cref="ShutdownMonitor.ClearGrace"/>, or
    /// monitoring or the rules are switched off, the rule is edited or switched off, or another PSU is chosen.
    /// </summary>
    /// <param name="interruptions">
    /// <see cref="MsiPsuState.Interruptions"/> of the state <paramref name="sample"/> is from. When it
    /// differs from the last reading's, the readings stopped in between without this having been called
    /// meanwhile (a busy caller): this call then answers as if called without a reading, so that the
    /// caller drops a countdown it has running, and the next one starts the new hold. The same when the
    /// reading is further than <see cref="MaxGap"/> from the last one, or older than it.
    /// </param>
    public ShutdownEvaluation EvaluateShutdown(MsiPsuSnapshot? sample, DateTime now, MsiPsuSettings settings, bool armed,
        long interruptions = 0)
    {
        bool allowed = settings.CanMonitor && armed;
        string device = settings.DeviceId ?? "";
        if (_device != device) { ResetShutdown(); _device = device; } // what was cancelled was about the other PSU
        sample = allowed ? Valid(sample, now) : null;
        if (sample != null && _shutdownRun is { } run && run != interruptions) sample = null;
        if (sample != null && (_shutdownStamp > sample.Timestamp || (_shutdownStamp is { } last && sample.Timestamp - last > MaxGap)))
            sample = null;
        if (sample == null)
        {
            if (allowed) LoseReadings(now, settings); else ResetShutdown();
            return new(Array.Empty<PendingRule>(), null);
        }
        _shutdownRun = interruptions;
        bool fresh = _shutdownStamp != sample.Timestamp;
        _shutdownStamp = sample.Timestamp;
        var seen = new HashSet<string>();
        var pending = new List<PendingRule>();
        PendingRule? triggered = null;
        foreach (var rule in settings.ShutdownRules)
        {
            // Editing a threshold changes its pending identity as well as resetting its timer,
            // so an on-screen/OS countdown for the old definition is cancelled.
            if (Key(rule, out var reading) is not { } key) continue;
            seen.Add(key);
            double? value = reading!.PsuValue(sample);
            bool held = value is double v && (rule.Below ? v <= rule.Value : v >= rule.Value);
            _states.TryGetValue(key, out var state);
            // Was being timed when the readings stopped and has not been cancelled: that hold is over.
            if (state is { Unseen: true, Suppressed: false }) { _states.Remove(key); state = null; }
            if (state == null)
            {
                if (!fresh || !held) continue;
                _states[key] = state = new() { Since = now, LastTrue = now };
            }
            if (fresh)
            {
                // Back after a loss of readings and not held: clear from now on, not since before the loss.
                if (state.Unseen && !held) state.LastTrue = now;
                state.Unseen = false;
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

    /// <summary>
    /// The user's Cancel: for one rule, or for every rule that is being timed. That includes the rules
    /// that were being timed when the readings stopped a moment ago: a Cancel pressed on a countdown
    /// can reach here after the read that failed. <paramref name="now"/>, for a Cancel of everything:
    /// a rule whose readings stopped longer ago than such a Cancel can have been on its way is left out.
    /// </summary>
    public void Suppress(string? key = null, DateTime? now = null)
    {
        foreach (var (id, state) in _states)
        {
            if (key != null && key != id) continue;
            if (key == null && now is { } at && state is { Unseen: true, Suppressed: false } && Waited(state, at)) continue;
            state.Suppressed = true;
        }
    }

    private static bool Waited(State state, DateTime now) =>
        now < state.LostAt || now - state.LostAt > ShutdownMonitor.ClearGrace;

    /// <summary>
    /// The readings stopped: nothing is timed any more. Cancelled rules stay cancelled. The others are
    /// remembered for <see cref="ShutdownMonitor.ClearGrace"/> only so that a Cancel still on its way
    /// finds them (<see cref="Suppress"/>); readings that come back start their hold anew either way.
    /// Rules that were edited or switched off meanwhile are forgotten, cancelled or not.
    /// </summary>
    private void LoseReadings(DateTime now, MsiPsuSettings settings)
    {
        var rules = new HashSet<string>();
        foreach (var rule in settings.ShutdownRules)
            if (Key(rule, out _) is { } key) rules.Add(key);
        foreach (var (key, state) in _states.ToArray())
        {
            if (!state.Unseen) { state.Unseen = true; state.LostAt = now; state.Count = 0; }
            if (!rules.Contains(key) || (!state.Suppressed && Waited(state, now))) _states.Remove(key);
        }
        _shutdownStamp = null;
        _shutdownRun = null;
    }

    /// <summary>Everything about the rules is over, cancellations included (switched off, disarmed, sleep, clock change).</summary>
    public void ResetShutdown() { _states.Clear(); _shutdownStamp = null; _shutdownRun = null; }
    public void Reset() { ResetShutdown(); _alarms.Reset(); _alarmStamp = null; _alarmRun = null; }
}
