using System;
using System.Collections.Generic;
using System.Linq;
using AmpTray.Device;
using AmpTray.Gpu;
using Xunit;

namespace AmpTray.Tests;

public class AlertMonitorTests
{
    private static readonly DateTime T0 = new(2026, 3, 4, 10, 0, 0);

    private static AlertRule Ts1Above(double limit = 70, double seconds = 10) =>
        new() { Id = "a", Reading = AlertReading.TempTs1, Value = limit, Seconds = seconds, Name = "5090 connector" };

    private static IReadOnlyList<ActiveAlert> Device(AlertMonitor m, AlertRule rule, double ts1, double atSeconds, bool fresh = true) =>
        m.Evaluate(Snap.Make(ts1: ts1), null, T0.AddSeconds(atSeconds), new[] { rule }, fresh, false);

    [Fact]
    public void An_alert_is_raised_once_the_reading_has_held_for_the_rules_time()
    {
        var m = new AlertMonitor();
        var rule = Ts1Above(seconds: 10);
        Assert.Empty(Device(m, rule, 71, 0));
        Assert.Empty(Device(m, rule, 71.5, 5));
        var a = Assert.Single(Device(m, rule, 72.3, 10));
        Assert.Equal("a", a.Id);
        Assert.Equal("5090 connector: TS1 ≥ 70 °C", a.Text);
        Assert.Equal("TS1 72.3 °C", a.Detail);
        Assert.Equal(AlertReading.TempTs1, a.Reading);
    }

    [Fact]
    public void One_reading_beyond_the_limit_is_never_enough()
    {
        var m = new AlertMonitor();
        var rule = Ts1Above(seconds: 0);
        Assert.Empty(Device(m, rule, 90, 0));              // first reading: waits for a second one
        Assert.Empty(Device(m, rule, 90, 1, fresh: false)); // the same reading looked at again does not count
        Assert.Single(Device(m, rule, 90, 2));
    }

    [Fact]
    public void A_reading_that_goes_back_before_the_time_is_up_raises_nothing()
    {
        var m = new AlertMonitor();
        var rule = Ts1Above(seconds: 30);
        Assert.Empty(Device(m, rule, 75, 0));
        Assert.Empty(Device(m, rule, 60, 5));
        Assert.Empty(Device(m, rule, 60, 16)); // back within the limit for longer than the grace: forgotten
        for (int t = 20; t < 50; t += 5)
            Assert.Empty(Device(m, rule, 75, t)); // timed from when it came back, not from the first time
        Assert.Single(Device(m, rule, 75, 50));
    }

    [Fact]
    public void A_reading_hovering_at_the_limit_gives_one_alert_that_stays_up()
    {
        var m = new AlertMonitor();
        var rule = Ts1Above(seconds: 0);
        Device(m, rule, 71, 0);
        Assert.Single(Device(m, rule, 71, 1));
        // Dips below the limit, shorter than the grace: still the same alert.
        Assert.Single(Device(m, rule, 69.5, 2));
        Assert.Single(Device(m, rule, 69.5, 9));
        Assert.Single(Device(m, rule, 70.2, 10));
        Assert.Single(Device(m, rule, 69, 19));
        // Back within the limit for longer than the grace: over.
        Assert.Empty(Device(m, rule, 69, 21));
        // The next time is a new alert, and needs its two readings again.
        Assert.Empty(Device(m, rule, 71, 30));
        Assert.Single(Device(m, rule, 71, 31));
    }

    [Fact]
    public void A_probe_that_is_not_plugged_in_never_alerts()
    {
        var m = new AlertMonitor();
        var below = new AlertRule { Id = "b", Reading = AlertReading.TempTs2, Below = true, Value = 5, Seconds = 0 };
        for (int t = 0; t < 5; t++)
            Assert.Empty(m.Evaluate(Snap.Make(ts2: SensorSnapshot.NoSensorC - 1), null, T0.AddSeconds(t), new[] { below }, true, false));
        // "Any sensor" looks at the ones that are there.
        var any = new AlertRule { Id = "c", Reading = AlertReading.TempAny, Below = true, Value = 5, Seconds = 0 };
        for (int t = 0; t < 5; t++)
            Assert.Empty(m.Evaluate(Snap.Make(ts1: -100, ts2: -100), null, T0.AddSeconds(t), new[] { any }, true, false));
    }

    [Fact]
    public void A_device_that_stops_reporting_ends_its_alerts()
    {
        var m = new AlertMonitor();
        var rule = Ts1Above(seconds: 0);
        Device(m, rule, 80, 0);
        Assert.Single(Device(m, rule, 80, 1));
        // Unplugged: no data at all.
        Assert.Single(m.Evaluate(null, null, T0.AddSeconds(5), new[] { rule }, false, false));   // within the grace
        Assert.Empty(m.Evaluate(null, null, T0.AddSeconds(12), new[] { rule }, false, false));
        // A stale snapshot that keeps being passed in does not keep it alive either.
        Device(m, rule, 80, 20);
        Assert.Single(Device(m, rule, 80, 21));
        Assert.Empty(Device(m, rule, 80, 40, fresh: false));
    }

    [Fact]
    public void A_limit_from_below_works_on_the_lowest_wire_voltage()
    {
        var m = new AlertMonitor();
        var rule = new AlertRule { Id = "v", Reading = AlertReading.WireVoltage, Below = true, Value = 11.4, Seconds = 0 };
        var low = Snap.Make(volts: 12.0);
        low.PinVoltage[3] = 11.31;
        Assert.Empty(m.Evaluate(Snap.Make(volts: 12.0), null, T0, new[] { rule }, true, false));
        Assert.Empty(m.Evaluate(low, null, T0.AddSeconds(1), new[] { rule }, true, false));
        var a = Assert.Single(m.Evaluate(low, null, T0.AddSeconds(2), new[] { rule }, true, false));
        Assert.Equal("Lowest wire voltage ≤ 11.4 V", a.Text);
        Assert.Equal("Lowest wire voltage 11.31 V", a.Detail);
    }

    [Fact]
    public void Readings_are_what_their_names_say()
    {
        var s = Snap.Make(volts: 12.0, amps: 5, tempIn: 40, tempOut: 50, ts1: 60, ts2: -100).WithCurrents(4, 5, 6, 7, 8, 9);
        double? V(string key, bool below = false) => AlertReading.Find(key)!.Value(s, null, below);
        Assert.Equal(40, V(AlertReading.TempIn));
        Assert.Equal(50, V(AlertReading.TempOut));
        Assert.Equal(60, V(AlertReading.TempTs1));
        Assert.Null(V(AlertReading.TempTs2));
        Assert.Equal(60, V(AlertReading.TempAny));
        Assert.Equal(40, V(AlertReading.TempAny, below: true));
        Assert.Equal(9, V(AlertReading.WireCurrent));
        Assert.Equal(5, V(AlertReading.WireSpread));
        Assert.Equal(12.0, V(AlertReading.WireVoltage));
        Assert.Equal(12.0 * 39, V(AlertReading.Power)!.Value, 6);
        Assert.Null(V(AlertReading.GpuTemp));

        var gpu = new GpuSnapshot { TempC = 81, PowerW = 432 };
        Assert.Equal(81, AlertReading.Find(AlertReading.GpuTemp)!.Value(null, gpu, false));
        Assert.Equal(432, AlertReading.Find(AlertReading.GpuPower)!.Value(null, gpu, false));
        Assert.Null(AlertReading.Find(AlertReading.Power)!.Value(null, gpu, false));
        Assert.Null(AlertReading.Find("Nonsense"));
        // Every reading has a distinct key and a default inside its range.
        Assert.Equal(AlertReading.All.Length, AlertReading.All.Select(r => r.Key).Distinct().Count());
        Assert.All(AlertReading.All, r => Assert.InRange(r.Default, r.Min, r.Max));
    }

    [Fact]
    public void A_gpu_rule_counts_gpu_readings_only()
    {
        var m = new AlertMonitor();
        var rule = new AlertRule { Id = "g", Reading = AlertReading.GpuTemp, Value = 85, Seconds = 0 };
        var hot = new GpuSnapshot { TempC = 90 };
        Assert.Empty(m.Evaluate(Snap.Make(), hot, T0, new[] { rule }, deviceFresh: false, gpuFresh: true));
        Assert.Empty(m.Evaluate(Snap.Make(), hot, T0.AddSeconds(1), new[] { rule }, deviceFresh: true, gpuFresh: false));
        var a = Assert.Single(m.Evaluate(Snap.Make(), hot, T0.AddSeconds(2), new[] { rule }, deviceFresh: false, gpuFresh: true));
        Assert.Equal("GPU temperature 90 °C", a.Detail);
    }

    [Fact]
    public void Resetting_the_gpu_alerts_restarts_their_timing_and_keeps_the_device_ones()
    {
        var m = new AlertMonitor();
        var gpuRule = new AlertRule { Id = "g", Reading = AlertReading.GpuTemp, Value = 85, Seconds = 30 };
        var ts1Rule = Ts1Above(seconds: 30);
        var rules = new[] { gpuRule, ts1Rule };
        var hot = new GpuSnapshot { TempC = 90 };
        IReadOnlyList<ActiveAlert> At(double seconds) => m.Evaluate(Snap.Make(ts1: 80), hot, T0.AddSeconds(seconds), rules, true, true);
        for (int t = 0; t <= 25; t += 5) Assert.Empty(At(t));

        // The main card now shows another GPU: what was timed belonged to the last one.
        m.ResetGpu();
        Assert.Equal(new[] { "a" }, At(30).Select(a => a.Id));   // TS1 kept its timing
        for (int t = 35; t < 60; t += 5) Assert.Equal(new[] { "a" }, At(t).Select(a => a.Id));
        Assert.Equal(new[] { "g", "a" }, At(60).Select(a => a.Id)); // the GPU alert timed from the reset
    }

    [Fact]
    public void An_edited_switched_off_or_removed_rule_starts_over()
    {
        var m = new AlertMonitor();
        var rule = Ts1Above(seconds: 0);
        Device(m, rule, 80, 0);
        Assert.Single(Device(m, rule, 80, 1));

        rule.Value = 75; // still beyond the new limit, but it is a new rule now
        Assert.Empty(Device(m, rule, 80, 2));
        Assert.Single(Device(m, rule, 80, 3));

        rule.Enabled = false;
        Assert.Empty(Device(m, rule, 80, 4));
        rule.Enabled = true;
        Assert.Empty(Device(m, rule, 80, 5));
        Assert.Single(Device(m, rule, 80, 6));

        Assert.Empty(m.Evaluate(Snap.Make(ts1: 80), null, T0.AddSeconds(7), Array.Empty<AlertRule>(), true, false));
        Assert.Empty(Device(m, rule, 80, 8));

        Device(m, rule, 80, 9);
        m.Reset();
        Assert.Empty(Device(m, rule, 80, 10));
    }

    [Fact]
    public void Several_rules_are_reported_in_their_order()
    {
        var m = new AlertMonitor();
        var rules = new[]
        {
            new AlertRule { Id = "p", Reading = AlertReading.Power, Value = 50, Seconds = 0 },
            new AlertRule { Id = "t", Reading = AlertReading.TempAny, Value = 60, Seconds = 0 },
            new AlertRule { Id = "x", Reading = AlertReading.WireCurrent, Value = 9, Seconds = 0 },
        };
        var s = Snap.Make(volts: 12, amps: 2, tempOut: 65);
        m.Evaluate(s, null, T0, rules, true, false);
        var raised = m.Evaluate(s, null, T0.AddSeconds(1), rules, true, false);
        Assert.Equal(new[] { "p", "t" }, raised.Select(a => a.Id));
        Assert.Equal("Any sensor 65 °C", raised[1].Detail);
    }
}

public class AlertRuleTests
{
    [Fact]
    public void A_rule_describes_itself_with_and_without_a_name()
    {
        Assert.Equal("TS1 ≥ 70 °C", new AlertRule().Describe());
        Assert.Equal("Rear probe: OUT ≤ 5.5 °C", new AlertRule { Name = "  Rear probe ", Reading = AlertReading.TempOut, Below = true, Value = 5.5 }.Describe());
        Assert.Equal("Total power ≥ 575 W", new AlertRule { Reading = AlertReading.Power, Value = 575 }.Describe());
        Assert.Equal("Highest wire current ≥ 9.2 A", new AlertRule { Reading = AlertReading.WireCurrent, Value = 9.2 }.Describe());
    }

    [Fact]
    public void Another_reading_keeps_a_limit_only_in_the_same_unit()
    {
        var rule = new AlertRule { Value = 82, Below = true };
        rule.SetReading(AlertReading.TempTs2);
        Assert.Equal((AlertReading.TempTs2, 82d, true), (rule.Reading, rule.Value, rule.Below));

        rule.SetReading(AlertReading.WireCurrent);
        Assert.Equal((AlertReading.WireCurrent, 9.2, false), (rule.Reading, rule.Value, rule.Below));

        // A voltage that is fine is above any sensible limit: it is watched from below.
        rule.SetReading(AlertReading.WireVoltage);
        Assert.Equal((11.4, true), (rule.Value, rule.Below));

        rule.SetReading(AlertReading.Power);
        Assert.Equal((600d, false), (rule.Value, rule.Below));
        rule.Value = 1500;
        rule.SetReading(AlertReading.GpuPower);
        Assert.Equal(1500, rule.Value);

        rule.SetReading("Nonsense");
        Assert.Equal(AlertReading.GpuPower, rule.Reading);
    }

    [Fact]
    public void A_hand_edited_list_is_brought_into_range()
    {
        var rules = new List<AlertRule>
        {
            new() { Id = "same", Reading = AlertReading.TempTs1, Value = 999, Seconds = -5, Name = null! },
            new() { Id = "same", Reading = AlertReading.Power, Value = double.NaN, Seconds = double.PositiveInfinity, Name = new string('x', 90) },
            null!,
            new() { Id = "", Reading = "FromTheFuture", Value = 1 },
            new() { Id = " ", Reading = AlertReading.GpuTemp, Value = -40, Seconds = 1e9 },
        };
        var n = AlertRule.Normalize(rules);
        Assert.Equal(3, n.Count);
        Assert.Equal(150, n[0].Value);
        Assert.Equal(0, n[0].Seconds);
        Assert.Equal("", n[0].Name);
        Assert.Equal(600, n[1].Value);
        Assert.Equal(10, n[1].Seconds);
        Assert.Equal(AlertRule.MaxNameLength, n[1].Name.Length);
        Assert.Equal(0, n[2].Value);
        Assert.Equal(AlertRule.MaxSeconds, n[2].Seconds);
        Assert.Equal(3, n.Select(r => r.Id).Distinct().Count());
        Assert.All(n, r => Assert.False(string.IsNullOrWhiteSpace(r.Id)));

        Assert.Empty(AlertRule.Normalize(null));
        var many = Enumerable.Range(0, 40).Select(_ => new AlertRule()).ToList();
        Assert.Equal(AlertRule.MaxRules, AlertRule.Normalize(many).Count);
    }
}

public class AlertTrackerTests
{
    private static readonly string Over = AlertTracker.FaultKey(Fault.OverCurrent), Wire = AlertTracker.FaultKey(Fault.WireOverCurrent), Rule = AlertTracker.RuleKey("a");

    [Fact]
    public void Something_newly_active_is_fresh_once_and_keeps_the_alert_running()
    {
        var t = new AlertTracker();
        var c = t.Update(Array.Empty<string>());
        Assert.Empty(c.Fresh);
        Assert.False(c.Unacknowledged);
        Assert.False(c.AllCleared);

        c = t.Update(new[] { Over });
        Assert.Equal(new[] { Over }, c.Fresh);
        Assert.True(c.Unacknowledged);
        Assert.True(t.AnyActive);

        c = t.Update(new[] { Over });
        Assert.Empty(c.Fresh);
        Assert.True(c.Unacknowledged);
    }

    [Fact]
    public void Acknowledge_covers_what_is_active_and_nothing_that_comes_later()
    {
        var t = new AlertTracker();
        t.Update(new[] { Over });
        t.Acknowledge();
        Assert.False(t.Update(new[] { Over }).Unacknowledged);

        // A custom alert joins an acknowledged fault: alerting again.
        var c = t.Update(new[] { Over, Rule });
        Assert.Equal(new[] { Rule }, c.Fresh);
        Assert.True(c.Unacknowledged);
        t.Acknowledge();
        Assert.False(t.Update(new[] { Over, Rule }).Unacknowledged);

        // One that clears and comes back alerts again.
        Assert.False(t.Update(new[] { Over }).Unacknowledged);
        c = t.Update(new[] { Over, Rule });
        Assert.Equal(new[] { Rule }, c.Fresh);
        Assert.True(c.Unacknowledged);
    }

    [Fact]
    public void All_cleared_is_reported_once()
    {
        var t = new AlertTracker();
        t.Update(new[] { Over, Wire });
        var c = t.Update(new[] { Wire });
        Assert.False(c.AllCleared);
        c = t.Update(Array.Empty<string>());
        Assert.True(c.AllCleared);
        Assert.False(c.Unacknowledged);
        Assert.False(t.AnyActive);
        Assert.False(t.Update(Array.Empty<string>()).AllCleared);
    }

    [Fact]
    public void Keys_of_faults_and_rules_cannot_collide()
    {
        Assert.NotEqual(AlertTracker.FaultKey(Fault.ChipOverTemp), AlertTracker.RuleKey("0"));
        Assert.Equal(6, Enum.GetValues<Fault>().Select(AlertTracker.FaultKey).Distinct().Count());
    }
}
