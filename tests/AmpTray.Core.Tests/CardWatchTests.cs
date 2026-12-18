using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace AmpTray.Tests;

public class CardWatchTests
{
    [Fact]
    public void Labels_name_the_card_without_the_maker()
    {
        Assert.Equal("RTX 5080", CardWatch.LabelFor("NVIDIA GeForce RTX 5080", ""));
        Assert.Equal("WireView 5E6F", CardWatch.LabelFor(null, "1A2B3C4D5E6F"));
        Assert.Equal("GPU", CardWatch.LabelFor(null, ""));
        Assert.Equal("Main", CardWatch.LabelFor(" ", "", "Main"));
        using var w = new CardWatch(new CardSettings { Id = "c1", Name = "Left", GpuId = "" }, 1000);
        Assert.Equal("Left", w.Label);
    }

    [Fact]
    public void Tag_puts_the_card_on_every_pending_rule()
    {
        var r = new ShutdownEvaluation(new[] { new PendingRule(ShutdownRule.Power, "power 700 W ≥ 600 W", TimeSpan.FromSeconds(5)) }, null);
        var t = CardWatch.Tag(r, "RTX 5080", "c1");
        var p = Assert.Single(t.Pending);
        Assert.Equal("RTX 5080: power 700 W ≥ 600 W", p.Condition);
        Assert.Equal("c1", p.Card);
        Assert.Null(t.Triggered);
    }

    private static ShutdownSettings PowerOnly() => new()
    {
        Enabled = true, PowerRule = true, PowerAboveW = 600, PowerMinutes = 0,
        TempRule = false, WireRule = false, FaultRule = false, GpuTempRule = false,
    };

    private static CardWatch Bare(string id, string name = "") => new(new CardSettings { Id = id, Name = name }, 1000);

    [Fact]
    public void A_reading_on_one_card_never_drives_another_cards_rule()
    {
        var cfg = PowerOnly();
        using var a = Bare("a", "A");
        using var b = Bare("b", "B");
        a.Feed(Snap.Make(12, 10), null); // 720 W
        var t0 = new DateTime(2026, 1, 2, 3, 0, 0);
        bool aFired = false;
        for (int i = 0; i <= 12; i++)
        {
            var now = t0.AddSeconds(i);
            aFired |= a.EvaluateRules(now, cfg, deviceFresh: true, gpuFresh: false).Triggered != null;
            var rb = b.EvaluateRules(now, cfg, deviceFresh: false, gpuFresh: false);
            Assert.Empty(rb.Pending);
            Assert.Null(rb.Triggered);
        }
        Assert.True(aFired);

        // B now reads 720 W, but none of its readings is fresh: it must never fire.
        b.Feed(Snap.Make(12, 10), null);
        for (int i = 13; i <= 60; i++)
            Assert.Null(b.EvaluateRules(t0.AddSeconds(i), cfg, deviceFresh: false, gpuFresh: false).Triggered);
    }

    [Fact]
    public void Cancel_on_a_card_holds_its_rule_until_the_condition_clears()
    {
        var cfg = PowerOnly();
        using var a = Bare("a");
        a.Feed(Snap.Make(12, 10), null);
        var t0 = new DateTime(2026, 1, 2, 3, 0, 0);
        Assert.NotEmpty(a.EvaluateRules(t0, cfg, true, false).Pending);
        Assert.NotEmpty(a.EvaluateRules(t0.AddSeconds(1), cfg, true, false).Pending);
        var suppressed = a.Rules.SuppressActive();
        Assert.Equal(new[] { ShutdownRule.Power }, suppressed);
        for (int i = 2; i <= 30; i++)
            Assert.Null(a.EvaluateRules(t0.AddSeconds(i), cfg, true, false).Triggered);

        // Condition clears for longer than the grace, then comes back: the rule is live again.
        a.Feed(Snap.Make(12, 1), null);
        for (int i = 31; i <= 45; i++) a.EvaluateRules(t0.AddSeconds(i), cfg, true, false);
        a.Feed(Snap.Make(12, 10), null);
        bool fired = false;
        for (int i = 46; i <= 60; i++) fired |= a.EvaluateRules(t0.AddSeconds(i), cfg, true, false).Triggered != null;
        Assert.True(fired);
    }

    [Fact]
    public void Reconcile_keeps_unchanged_cards_and_replaces_the_rest()
    {
        var watchers = new List<CardWatch> { Bare("a", "A"), Bare("b", "B"), Bare("c", "C") };
        var (wa, wb, wc) = (watchers[0], watchers[1], watchers[2]);
        var cards = new List<CardSettings>
        {
            new() { Id = "a", Name = "A2" },
            new() { Id = "c", Name = "C" },
            new() { Id = "d", Name = "D" },
        };
        var made = new List<CardWatch>();
        var gone = CardWatch.Reconcile(watchers, cards, c => { var w = new CardWatch(c, 1000); made.Add(w); return w; });
        try
        {
            Assert.Same(wa, watchers[0]);
            Assert.Equal("A2", watchers[0].Label);
            Assert.Equal("A", watchers[0].FileTag); // the CSV name stays until the watcher is rebuilt
            Assert.Same(wc, watchers[1]);
            Assert.Same(Assert.Single(made), watchers[2]);
            Assert.Equal("d", watchers[2].Card.Id);
            Assert.Equal(3, watchers.Count);
            Assert.Same(wb, Assert.Single(gone));
        }
        finally
        {
            foreach (var w in watchers.Concat(gone)) w.Dispose();
        }
    }

    [Fact]
    public void Matches_ignores_the_widget_choices()
    {
        using var w = new CardWatch(new CardSettings { Id = "a", Name = "A" }, 1000);
        Assert.True(w.Matches(new CardSettings { Id = "a", Name = "A", Show = true, Left = 5, Top = 6, Expanded = true }));
        Assert.True(w.Matches(new CardSettings { Id = "a", Name = "A", Show = false }));
    }

    [Fact]
    public void Reconcile_keeps_a_watcher_when_only_its_widget_choices_changed()
    {
        var watchers = new List<CardWatch> { Bare("a", "A") };
        var old = watchers[0];
        old.Feed(Snap.Make(12, 10), null);
        old.Record(deviceFresh: true, gpuFresh: false);
        var gone = CardWatch.Reconcile(watchers,
            new[] { new CardSettings { Id = "a", Name = "A", Show = true, Left = 100, Top = 200, Expanded = true } },
            c => Bare(c.Id, c.Name));
        try
        {
            Assert.Empty(gone);
            Assert.Same(old, Assert.Single(watchers));
            Assert.Equal(1, old.Stats.Samples); // its widget data survive the edit
            Assert.Equal((true, 100.0, 200.0, true), (old.Card.Show!.Value, old.Card.Left!.Value, old.Card.Top!.Value, old.Card.Expanded));
        }
        finally
        {
            foreach (var w in watchers.Concat(gone)) w.Dispose();
        }
    }

    private static Gpu.GpuSnapshot GpuAt(string uuid, DateTime t, double w) => new() { Uuid = uuid, Name = "GPU", Timestamp = t, PowerW = w, TempC = 50 };

    [Fact]
    public void Record_adds_only_fresh_readings()
    {
        using var w = Bare("a");
        var t0 = new DateTime(2026, 1, 2, 3, 0, 0);
        w.Feed(Snap.Make(12, 10, at: t0), GpuAt("GPU-1", t0, 300));
        w.Record(deviceFresh: false, gpuFresh: false);
        Assert.Equal(0, w.Stats.Samples);
        Assert.Empty(w.History.Points);
        Assert.Empty(w.GpuHistory.Points);

        w.Record(deviceFresh: true, gpuFresh: false);
        Assert.Equal(1, w.Stats.Samples);
        Assert.Equal(720, Assert.Single(w.History.Points).W, 6);
        Assert.Empty(w.GpuHistory.Points);

        w.Record(deviceFresh: false, gpuFresh: true);
        Assert.Equal(1, w.Stats.Samples);
        Assert.Equal(300, Assert.Single(w.GpuHistory.Points).W);
        Assert.Equal(300, w.GpuStats.PeakPowerW);

        w.ResetStats();
        Assert.Equal(0, w.Stats.Samples);
        Assert.Equal(0, w.GpuStats.PeakPowerW);
        Assert.Single(w.History.Points);
    }

    [Fact]
    public void Record_keeps_the_gpu_data_through_readings_without_a_uuid()
    {
        using var w = Bare("a");
        var t0 = new DateTime(2026, 1, 2, 3, 0, 0);
        string[] uuids = { "", "GPU-x", "", "GPU-x" };
        for (int i = 0; i < uuids.Length; i++)
        {
            w.Feed(null, GpuAt(uuids[i], t0.AddSeconds(i), 400 - i));
            w.Record(false, true);
        }
        Assert.Equal(4, w.GpuHistory.Points.Count);
        Assert.Equal(400, w.GpuStats.PeakPowerW);

        // A real other GPU still starts them afresh.
        w.Feed(null, GpuAt("GPU-y", t0.AddSeconds(9), 100));
        w.Record(false, true);
        Assert.Equal(100, Assert.Single(w.GpuHistory.Points).W);
    }

    [Fact]
    public void A_reading_without_a_uuid_is_never_another_gpu()
    {
        // What the apps and the service ask before resetting the main card's GPU timers, peaks and graph.
        string? remembered = null;
        foreach (string? uuid in new[] { "", "GPU-x", "", null, "GPU-x" })
            Assert.False(AmpTray.Gpu.GpuInfo.IsAnother(ref remembered, uuid));
        Assert.Equal("GPU-x", remembered);
        Assert.True(AmpTray.Gpu.GpuInfo.IsAnother(ref remembered, "GPU-y"));
        Assert.Equal("GPU-y", remembered);
        Assert.False(AmpTray.Gpu.GpuInfo.IsAnother(ref remembered, "GPU-y"));
    }

    [Fact]
    public void Record_starts_the_gpu_data_afresh_when_the_gpu_changes()
    {
        using var w = Bare("a");
        var t0 = new DateTime(2026, 1, 2, 3, 0, 0);
        w.Feed(null, GpuAt("GPU-1", t0, 400));
        w.Record(false, true);
        w.Feed(null, GpuAt("GPU-1", t0.AddSeconds(1), 350));
        w.Record(false, true);
        Assert.Equal(2, w.GpuHistory.Points.Count);
        Assert.Equal(400, w.GpuStats.PeakPowerW);

        w.Feed(null, GpuAt("GPU-2", t0.AddSeconds(2), 100));
        w.Record(false, true);
        Assert.Equal(100, Assert.Single(w.GpuHistory.Points).W);
        Assert.Equal(100, w.GpuStats.PeakPowerW);
    }

    [Fact]
    public void Reconcile_replaces_a_card_whose_meter_changed()
    {
        var watchers = new List<CardWatch> { Bare("a", "A") };
        var old = watchers[0];
        // Different GPU id: Reconcile must build a new watcher (make returns a bare one here so nothing polls).
        var gone = CardWatch.Reconcile(watchers, new[] { new CardSettings { Id = "a", Name = "A", GpuId = "GPU-x" } },
            c => Bare(c.Id, c.Name));
        try
        {
            Assert.Same(old, Assert.Single(gone));
            Assert.NotSame(old, Assert.Single(watchers));
        }
        finally
        {
            foreach (var w in watchers.Concat(gone)) w.Dispose();
        }
    }
}
