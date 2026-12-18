using System;
using System.Collections.Generic;
using Xunit;

namespace AmpTray.Tests;

public class MeterPairingTests
{
    private static readonly DateTime T0 = new(2026, 1, 2, 3, 0, 0);

    /// <summary>A game-like load: swings between about 150 W and 550 W over a minute or so.</summary>
    private static double Load(int i, double phase = 0) => 350 + 200 * Math.Sin(i / 9.0 + phase);

    /// <summary>
    /// Feeds <paramref name="n"/> samples, one a second; <paramref name="gpus"/> gives each GPU's reading (null = none),
    /// and they are all the GPUs present.
    /// </summary>
    private static MeterPairing Run(int n, Func<int, double> meter, params (string Uuid, Func<int, double?> W)[] gpus) =>
        Feed(new MeterPairing(), n, TimeSpan.FromSeconds(1), gpus.Length, meter, gpus);

    private static MeterPairing Feed(MeterPairing p, int n, TimeSpan step, int present, Func<int, double> meter,
        params (string Uuid, Func<int, double?> W)[] gpus)
    {
        for (int i = 0; i < n; i++)
        {
            var d = new Dictionary<string, double>();
            foreach (var (uuid, w) in gpus)
                if (w(i) is double v) d[uuid] = v;
            p.Add("S1", T0 + step * i, meter(i), d, present);
        }
        return p;
    }

    [Fact]
    public void Meter_following_B_with_A_idle_is_on_B()
    {
        var rnd = new Random(1);
        var p = Run(120, i => Load(i) * 1.05 + rnd.NextDouble() * 20 - 10,
            ("GPU-A", i => 30 + rnd.NextDouble() * 5),
            ("GPU-B", i => Load(i)));
        Assert.Equal("GPU-B", p.Follows("S1"));
        Assert.Equal("GPU-B", p.Follows("s1"));
    }

    [Fact]
    public void Meter_following_A_is_on_A()
    {
        var rnd = new Random(2);
        var p = Run(120, i => Load(i) + rnd.NextDouble() * 20 - 10,
            ("GPU-A", i => Load(i)),
            ("GPU-B", i => Load(i, phase: 2.5))); // B busy too, but on its own rhythm
        Assert.Equal("GPU-A", p.Follows("S1"));
    }

    [Fact]
    public void Two_gpus_in_lockstep_cannot_be_told_apart()
    {
        var rnd = new Random(3);
        var p = Run(120, i => Load(i) + rnd.NextDouble() * 10,
            ("GPU-A", i => Load(i) + rnd.NextDouble() * 4),
            ("GPU-B", i => Load(i) + rnd.NextDouble() * 4));
        Assert.Null(p.Follows("S1"));
    }

    [Fact]
    public void An_idle_meter_says_nothing()
    {
        var rnd = new Random(4);
        var p = Run(120, i => 40 + rnd.NextDouble() * 20,
            ("GPU-A", i => 30 + rnd.NextDouble() * 5),
            ("GPU-B", i => Load(i)));
        Assert.Null(p.Follows("S1"));
    }

    [Fact]
    public void Too_few_samples_say_nothing()
    {
        var p = Run(MeterPairing.MinSamples - 1, i => Load(i), ("GPU-A", i => 30), ("GPU-B", i => Load(i)));
        Assert.Null(p.Follows("S1"));
        p.Add("S1", T0.AddSeconds(MeterPairing.MinSamples - 1), Load(MeterPairing.MinSamples - 1),
            new Dictionary<string, double> { ["GPU-A"] = 30, ["GPU-B"] = Load(MeterPairing.MinSamples - 1) }, 2);
        Assert.Equal("GPU-B", p.Follows("S1"));
    }

    [Fact]
    public void One_gpu_says_nothing()
    {
        var p = Run(120, i => Load(i), ("GPU-B", i => Load(i)));
        Assert.Null(p.Follows("S1"));
    }

    [Fact]
    public void A_missing_reading_is_skipped_for_that_gpu_only()
    {
        // B has no reading in 1 sample of 20 (95 % coverage); those samples would wreck B's correlation if read as 0 W.
        var p = Run(120, i => Load(i),
            ("GPU-A", i => 30 + (i % 3)),
            ("GPU-B", i => i % 20 == 7 ? null : Load(i)));
        Assert.Equal("GPU-B", p.Follows("S1"));

        // A GPU read in under 90 % of the samples does not count: with it, only one GPU is left.
        var q = Run(120, i => Load(i),
            ("GPU-A", i => i % 5 == 0 ? null : 30),
            ("GPU-B", i => Load(i)));
        Assert.Null(q.Follows("S1"));
    }

    [Fact]
    public void Bad_readings_and_empty_serials_are_ignored_and_Forget_clears()
    {
        var p = Run(120, i => Load(i),
            ("GPU-A", i => i % 2 == 0 ? double.NaN : -5),
            ("GPU-B", i => Load(i)));
        Assert.Null(p.Follows("S1")); // A never had a usable reading: one GPU only

        var r = Run(120, i => Load(i), ("GPU-A", i => 30), ("GPU-B", i => Load(i)));
        r.Add("", T0, 500, new Dictionary<string, double> { ["GPU-A"] = 500 }, 2);
        r.Add("S1", T0.AddSeconds(200), double.NaN, new Dictionary<string, double> { ["GPU-A"] = 500 }, 2);
        Assert.Equal("GPU-B", r.Follows("S1"));
        Assert.Null(r.Follows(""));
        r.Forget("S1");
        Assert.Null(r.Follows("S1"));
    }

    [Fact]
    public void The_answer_stays_while_unsure_and_flips_on_new_evidence()
    {
        var p = Run(120, i => Load(i), ("GPU-A", i => 30), ("GPU-B", i => Load(i)));
        Assert.Equal("GPU-B", p.Follows("S1"));

        // The game ends: everything idles; the answer stays.
        for (int i = 120; i < 320; i++)
            p.Add("S1", T0.AddSeconds(i), 40, new Dictionary<string, double> { ["GPU-A"] = 30, ["GPU-B"] = 30 }, 2);
        Assert.Equal("GPU-B", p.Follows("S1"));

        // The meter is moved to A's cable and A gets busy.
        for (int i = 320; i < 520; i++)
            p.Add("S1", T0.AddSeconds(i), Load(i), new Dictionary<string, double> { ["GPU-A"] = Load(i), ["GPU-B"] = 30 }, 2);
        Assert.Equal("GPU-A", p.Follows("S1"));
    }

    [Fact]
    public void A_gpu_reporting_no_power_is_not_read()
    {
        // A's driver reports 0 W all the time: only B is read, and with one GPU there is nothing to choose.
        var p = Run(120, i => Load(i), ("GPU-A", i => 0), ("GPU-B", i => Load(i)));
        Assert.Null(p.Follows("S1"));
    }

    [Fact]
    public void Every_gpu_present_must_be_read()
    {
        // A third GPU is in the PC but on no card, so it is not polled: it could be the one the meter follows.
        var p = Feed(new MeterPairing(), 120, TimeSpan.FromSeconds(1), 3, i => Load(i), ("GPU-A", i => 30), ("GPU-B", i => Load(i)));
        Assert.Null(p.Follows("S1"));

        var q = Feed(new MeterPairing(), 120, TimeSpan.FromSeconds(1), 2, i => Load(i), ("GPU-A", i => 30), ("GPU-B", i => Load(i)));
        Assert.Equal("GPU-B", q.Follows("S1"));
    }

    [Fact]
    public void The_window_age_follows_the_poll_interval()
    {
        Assert.Equal(MeterPairing.MinMaxAge, new MeterPairing().MaxAge);
        Assert.Equal(TimeSpan.FromSeconds(20 * MeterPairing.MaxAgePolls), new MeterPairing(TimeSpan.FromSeconds(20)).MaxAge);

        // A 20 s poll: 10 minutes hold only 31 samples, too few to decide; 70 polls hold enough.
        var step = TimeSpan.FromSeconds(20);
        var tooShort = Feed(new MeterPairing(), 120, step, 2, i => Load(i), ("GPU-A", i => 30), ("GPU-B", i => Load(i)));
        Assert.Null(tooShort.Follows("S1"));
        var p = Feed(new MeterPairing(step), 120, step, 2, i => Load(i), ("GPU-A", i => 30), ("GPU-B", i => Load(i)));
        Assert.Equal("GPU-B", p.Follows("S1"));

        // The apps change it with the setting.
        var q = new MeterPairing { PollInterval = step };
        Assert.Equal(step * MeterPairing.MaxAgePolls, q.MaxAge);
    }
}
