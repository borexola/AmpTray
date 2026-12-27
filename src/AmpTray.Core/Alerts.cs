using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AmpTray.Device;
using AmpTray.Gpu;
using AmpTray.Psu;

namespace AmpTray;

/// <summary>One reading a custom alert can watch: what it is called, its unit and the range a limit can have.</summary>
public sealed record AlertReading(string Key, string LabelKey, bool Translate, string Unit, double Min, double Max, double Default, string Format, bool Gpu)
{
    public const string TempIn = "TempIn", TempOut = "TempOut", TempTs1 = "TempTs1", TempTs2 = "TempTs2", TempAny = "TempAny",
        WireCurrent = "WireCurrent", WireSpread = "WireSpread", WireVoltage = "WireVoltage", Power = "Power",
        GpuTemp = "GpuTemp", GpuPower = "GpuPower";

    /// <summary>Every reading, in the order Settings offers them.</summary>
    public static readonly AlertReading[] All =
    {
        new(TempIn, "IN", false, "°C", -20, 150, 70, "0.#", false),
        new(TempOut, "OUT", false, "°C", -20, 150, 70, "0.#", false),
        new(TempTs1, "TS1", false, "°C", -20, 150, 70, "0.#", false),
        new(TempTs2, "TS2", false, "°C", -20, 150, 70, "0.#", false),
        new(TempAny, "Any sensor", true, "°C", -20, 150, 70, "0.#", false),
        new(WireCurrent, "Highest wire current", true, "A", 0, 30, 9.2, "0.0#", false),
        new(WireSpread, "Wire spread", true, "A", 0, 30, 2, "0.0#", false),
        new(WireVoltage, "Lowest wire voltage", true, "V", 0, 15, 11.4, "0.0#", false),
        new(Power, "Total power", true, "W", 0, 2000, 600, "0", false),
        new(GpuTemp, "GPU temperature", true, "°C", 0, 120, 85, "0", true),
        new(GpuPower, "GPU power", true, "W", 0, 2000, 500, "0", true),
    };

    public static AlertReading? Find(string? key) => All.Concat(PsuReadings).FirstOrDefault(r => r.Key == key);

    public const string PsuCurrent1 = "PsuCurrent1", PsuCurrent2 = "PsuCurrent2",
        PsuDelta1 = "PsuDelta1", PsuDelta2 = "PsuDelta2", PsuTemp = "PsuTemp", PsuPower = "PsuPower",
        Psu12V = "Psu12V", Psu5V = "Psu5V", Psu3V3 = "Psu3V3", PsuFan = "PsuFan";
    public bool Psu => PsuReadings.Any(r => r.Key == Key);
    // Offered only on the opted-in Windows PSU pages, never as WireView readings.
    public static readonly AlertReading[] PsuReadings =
    {
        new(PsuCurrent1, "PSU connector 1 highest current", true, "A", 0, 30, 9.2, "0.0#", false),
        new(PsuCurrent2, "PSU connector 2 highest current", true, "A", 0, 30, 9.2, "0.0#", false),
        new(PsuDelta1, "PSU connector 1 current delta", true, "A", 0, 30, 2, "0.0#", false),
        new(PsuDelta2, "PSU connector 2 current delta", true, "A", 0, 30, 2, "0.0#", false),
        new(PsuTemp, "PSU internal temperature", true, "°C", 0, 150, 70, "0.#", false),
        new(PsuPower, "PSU output power", true, "W", 0, 3000, 1300, "0", false),
        new(Psu12V, "PSU +12 V rail", true, "V", 0, 16, 11.4, "0.00#", false),
        new(Psu5V, "PSU +5 V rail", true, "V", 0, 8, 4.75, "0.00#", false),
        new(Psu3V3, "PSU +3.3 V rail", true, "V", 0, 6, 3.135, "0.00#", false),
        new(PsuFan, "PSU fan speed", true, "RPM", 0, 10000, 200, "0", false),
    };

    public double? PsuValue(MsiPsuSnapshot? s) => s == null ? null : Key switch
    {
        PsuCurrent1 => s.Connector1Amps.Max(), PsuCurrent2 => s.Connector2Amps.Max(),
        PsuDelta1 => s.Connector1DeltaA, PsuDelta2 => s.Connector2DeltaA,
        PsuTemp => s.TemperatureC, PsuPower => s.OutputPowerW,
        Psu12V => s.Voltage12V, Psu5V => s.Voltage5V, Psu3V3 => s.Voltage3V3, PsuFan => s.FanRpm,
        _ => null,
    };

    /// <summary>The name shown to the user. Sensor names (IN, TS1) are the ones printed on the device and stay as they are.</summary>
    public string Label => Translate ? Loc.T(LabelKey) : LabelKey;

    /// <summary>Index into IN, OUT, TS1, TS2 for the single-sensor temperature readings, else -1.</summary>
    public int TempIndex => Key switch { TempIn => 0, TempOut => 1, TempTs1 => 2, TempTs2 => 3, _ => -1 };

    /// <summary>
    /// The number this reading has right now, or null when there is none: device or GPU not there, or
    /// the probe not plugged in. "Any sensor" is the hottest one for a limit from above and the
    /// coldest one for a limit from below.
    /// </summary>
    public double? Value(SensorSnapshot? s, GpuSnapshot? gpu, bool below)
    {
        if (Gpu) return gpu == null ? null : Key == GpuTemp ? gpu.TempC : gpu.PowerW;
        if (s == null) return null;
        double[] temps = { s.TempInC, s.TempOutC, s.TempTs1C, s.TempTs2C };
        switch (Key)
        {
            case TempIn or TempOut or TempTs1 or TempTs2:
                double t = temps[TempIndex];
                return SensorSnapshot.IsTempPresent(t) ? t : null;
            case TempAny:
                var present = temps.Where(SensorSnapshot.IsTempPresent).ToArray();
                return present.Length == 0 ? null : below ? present.Min() : present.Max();
            case WireCurrent: return s.PinCurrent.Max();
            case WireSpread: return s.PinCurrent.Max() - s.PinCurrent.Min();
            case WireVoltage: return s.PinVoltage.Min();
            case Power: return s.TotalPowerW;
            default: return null;
        }
    }

    public string Show(double value) => value.ToString(Format, CultureInfo.CurrentCulture) + " " + Unit;
}

/// <summary>A user-defined alert: a reading at or beyond a limit for some time.</summary>
public sealed class AlertRule
{
    public const int MaxRules = 12, MaxNameLength = 40;
    public const double MaxSeconds = 3600;

    public string Id { get; set; } = NewId();
    public bool Enabled { get; set; } = true;
    /// <summary>What the user calls it ("5090 connector"); may be empty.</summary>
    public string Name { get; set; } = "";
    public string Reading { get; set; } = AlertReading.TempTs1;
    /// <summary>False: alert at or above the limit. True: at or below it.</summary>
    public bool Below { get; set; }
    public double Value { get; set; } = 70;
    /// <summary>How long the reading has to stay beyond the limit before the alert is raised.</summary>
    public double Seconds { get; set; } = 10;

    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// Points the rule at another reading. A limit in another unit means nothing for the new one, so
    /// it starts from that reading's usual limit; a voltage is watched from below, the rest from above.
    /// </summary>
    public void SetReading(string key)
    {
        var to = AlertReading.Find(key);
        if (to == null || key == Reading) return;
        var from = AlertReading.Find(Reading);
        Reading = key;
        if (from == null || from.Unit != to.Unit)
        {
            Value = to.Default;
            Below = to.Unit == "V" || key == AlertReading.PsuFan;
        }
        else
        {
            Value = Math.Clamp(Value, to.Min, to.Max);
        }
    }

    /// <summary>"TS1 ≥ 70 °C", with the name in front when there is one: "5090 connector: TS1 ≥ 70 °C".</summary>
    public string Describe()
    {
        var r = AlertReading.Find(Reading);
        string what = r == null ? Reading : $"{r.Label} {(Below ? "≤" : "≥")} {r.Show(Value)}";
        return string.IsNullOrWhiteSpace(Name) ? what : $"{Name.Trim()}: {what}";
    }

    /// <summary>Brings a list from a (possibly hand-edited) settings file into what the app can run with.</summary>
    public static List<AlertRule> Normalize(List<AlertRule>? rules)
    {
        var result = new List<AlertRule>();
        var ids = new HashSet<string>();
        foreach (var rule in rules ?? new())
        {
            if (rule == null || result.Count >= MaxRules) continue;
            var reading = AlertReading.Find(rule.Reading);
            if (reading == null) continue; // written by a newer version, or mistyped: nothing this one can watch
            rule.Name = (rule.Name ?? "").Trim();
            if (rule.Name.Length > MaxNameLength) rule.Name = rule.Name[..MaxNameLength];
            rule.Value = double.IsFinite(rule.Value) ? Math.Clamp(rule.Value, reading.Min, reading.Max) : reading.Default;
            rule.Seconds = double.IsFinite(rule.Seconds) ? Math.Clamp(rule.Seconds, 0, MaxSeconds) : 10;
            if (string.IsNullOrWhiteSpace(rule.Id) || !ids.Add(rule.Id))
            {
                rule.Id = NewId();
                ids.Add(rule.Id);
            }
            result.Add(rule);
        }
        return result;
    }
}

/// <summary>An alert that is raised right now: its rule, what it says, and the reading that raised it ("TS1 71.2 °C").</summary>
public sealed record ActiveAlert(string Id, string Text, string Detail, string Reading);

/// <summary>
/// Tracks the custom alerts. One is raised when all of these hold:
///   * its reading has been at or beyond the limit for the rule's time;
///   * at least <see cref="MinConsecutive"/> fresh readings from its source confirmed it, so one
///     bad reading cannot raise it;
///   * the current reading is still beyond the limit.
/// A raised alert stays raised until the reading has been back within the limit for
/// <see cref="ClearGrace"/>: a reading that hovers at the limit gives one alert, not one every few
/// seconds. A source that stops reporting for longer than <see cref="MaxGap"/> (device unplugged,
/// sleep) ends its alerts and their timing, and a probe that is not plugged in never raises one.
/// </summary>
public sealed class AlertMonitor
{
    public const int MinConsecutive = 2;
    public static readonly TimeSpan ClearGrace = TimeSpan.FromSeconds(10);

    /// <summary>Longest silence from a rule's data source before its state is thrown away.</summary>
    public TimeSpan MaxGap { get; set; } = TimeSpan.FromSeconds(10);

    private sealed class State
    {
        public string Signature = "";
        public DateTime? Since;
        public DateTime LastTrue, LastFresh;
        public int Count;
        public bool Raised;
        /// <summary>Its reading is a GPU reading (see <see cref="ResetGpu"/>).</summary>
        public bool Gpu;
        public string Detail = "";
    }

    private readonly Dictionary<string, State> _states = new();

    /// <summary>
    /// Evaluates every rule against the latest readings and returns the alerts that are raised, in
    /// the rules' order. <paramref name="deviceFresh"/> / <paramref name="gpuFresh"/> say which
    /// source produced a new reading for this call; a null source has no data right now.
    /// </summary>
    public IReadOnlyList<ActiveAlert> Evaluate(SensorSnapshot? s, GpuSnapshot? gpu, DateTime now, IReadOnlyList<AlertRule> rules,
        bool deviceFresh, bool gpuFresh, MsiPsuSnapshot? psu = null)
    {
        var raised = new List<ActiveAlert>();
        var seen = new HashSet<string>();
        foreach (var rule in rules)
        {
            var reading = AlertReading.Find(rule.Reading);
            if (!rule.Enabled || reading == null) continue;
            seen.Add(rule.Id);
            if (!_states.TryGetValue(rule.Id, out var st)) _states[rule.Id] = st = new State();
            st.Gpu = reading.Gpu;

            // An edited rule starts over: what was timed belonged to another limit.
            string signature = string.Create(CultureInfo.InvariantCulture, $"{rule.Reading}|{rule.Below}|{rule.Value}|{rule.Seconds}");
            if (signature != st.Signature)
            {
                Clear(st);
                st.Signature = signature;
            }

            bool fresh = reading.Gpu ? gpuFresh : deviceFresh;
            // Readings stopped for a while (unplug, sleep, clock step): whatever was timed or raised is void.
            if (st.Since != null && now - st.LastFresh > MaxGap) Clear(st);
            if (fresh) st.LastFresh = now;

            double? value = reading.Psu ? reading.PsuValue(psu) : reading.Value(s, gpu, rule.Below);
            bool beyond = value is double v && (rule.Below ? v <= rule.Value : v >= rule.Value);
            if (beyond)
            {
                if (st.Since == null)
                {
                    st.Since = now;
                    st.LastFresh = now;
                }
                st.LastTrue = now;
                if (fresh) st.Count++;
                st.Detail = $"{reading.Label} {reading.Show(value!.Value)}";
                var hold = TimeSpan.FromSeconds(Math.Max(0, rule.Seconds));
                if (!st.Raised && now - st.Since.Value >= hold && st.Count >= MinConsecutive) st.Raised = true;
            }
            else if (st.Since != null && now - st.LastTrue > ClearGrace)
            {
                Clear(st); // really back within the limit: the next time is a new alert
            }

            if (st.Raised) raised.Add(new ActiveAlert(rule.Id, rule.Describe(), st.Detail, rule.Reading));
        }
        // Removed or switched-off rules are forgotten.
        foreach (var id in _states.Keys.Where(id => !seen.Contains(id)).ToList()) _states.Remove(id);
        return raised;
    }

    /// <summary>Forget everything (resumed from sleep, clock changed).</summary>
    public void Reset() => _states.Clear();

    /// <summary>Forget the alerts on GPU readings (the card now shows another GPU); those on the meter's readings keep timing.</summary>
    public void ResetGpu()
    {
        foreach (var id in _states.Where(kv => kv.Value.Gpu).Select(kv => kv.Key).ToList()) _states.Remove(id);
    }

    /// <summary>
    /// Which of the four temperature cells (IN, OUT, TS1, TS2) a raised alert is about, so the widget
    /// can mark them: the rule's own sensor, or for "Any sensor" every one that is beyond its limit.
    /// </summary>
    public static bool[] AlertedTemps(IReadOnlyList<ActiveAlert> raised, IReadOnlyList<AlertRule> rules, SensorSnapshot? s)
    {
        var hot = new bool[4];
        foreach (var a in raised)
        {
            var rule = rules.FirstOrDefault(r => r.Id == a.Id);
            var reading = AlertReading.Find(a.Reading);
            if (rule == null || reading == null) continue;
            if (reading.TempIndex >= 0) hot[reading.TempIndex] = true;
            else if (reading.Key == AlertReading.TempAny && s != null)
            {
                double[] temps = { s.TempInC, s.TempOutC, s.TempTs1C, s.TempTs2C };
                for (int i = 0; i < 4; i++)
                    if (SensorSnapshot.IsTempPresent(temps[i]) && (rule.Below ? temps[i] <= rule.Value : temps[i] >= rule.Value)) hot[i] = true;
            }
        }
        return hot;
    }

    private static void Clear(State st)
    {
        st.Since = null;
        st.Count = 0;
        st.Raised = false;
        st.Detail = "";
    }
}

/// <summary>
/// What is alerting and what the user has acknowledged, for device faults and custom alerts alike.
/// Each thing that can alert has a key; the caller passes the ones that are active on every reading.
///   * Something newly active is "fresh": it is logged and notified once.
///   * The alert (banner, flash, alarm) runs while anything active is not acknowledged.
///   * Acknowledge covers what is active at that moment. One that clears and comes back alerts again,
///     and so does a different one that joins later.
/// </summary>
public sealed class AlertTracker
{
    private readonly HashSet<string> _last = new(), _acknowledged = new();

    /// <param name="Fresh">Keys that were not active on the previous update.</param>
    /// <param name="Unacknowledged">Something active has not been acknowledged: the alert should be running.</param>
    /// <param name="AllCleared">Something was active on the previous update and nothing is now.</param>
    public readonly record struct Change(IReadOnlyList<string> Fresh, bool Unacknowledged, bool AllCleared);

    public Change Update(IReadOnlyCollection<string> active)
    {
        var fresh = active.Where(k => !_last.Contains(k)).ToList();
        bool allCleared = _last.Count > 0 && active.Count == 0;
        _last.Clear();
        foreach (var k in active) _last.Add(k);
        // One that clears and comes back should alert again.
        _acknowledged.IntersectWith(_last);
        return new Change(fresh, _last.Any(k => !_acknowledged.Contains(k)), allCleared);
    }

    /// <summary>The user has seen what is active now.</summary>
    public void Acknowledge()
    {
        _acknowledged.Clear();
        foreach (var k in _last) _acknowledged.Add(k);
    }

    public bool AnyActive => _last.Count > 0;

    /// <summary>The key of a device fault.</summary>
    public static string FaultKey(Fault f) => "fault:" + (int)f;

    /// <summary>The key of a custom alert.</summary>
    public static string RuleKey(string id) => "rule:" + id;
}
