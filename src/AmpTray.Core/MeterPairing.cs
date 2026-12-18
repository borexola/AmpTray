using System;
using System.Collections.Generic;
using System.Linq;

namespace AmpTray;

/// <summary>
/// Tells which GPU a WireView's power follows, from data already polled: the meter's power against each GPU's reported
/// board power. Pure and single-threaded (the apps call it on the UI thread); it only suggests, it never pairs.
/// </summary>
public sealed class MeterPairing
{
    /// <summary>Samples kept per meter (about 3 minutes at the default 1 s poll).</summary>
    public const int WindowSamples = 180;
    /// <summary>The shortest <see cref="MaxAge"/>: at fast polls a gap of this long ends the window.</summary>
    public static readonly TimeSpan MinMaxAge = TimeSpan.FromMinutes(10);
    /// <summary><see cref="MaxAge"/> is at least this many poll intervals, so a slow poll still fills <see cref="MinSamples"/>.</summary>
    public const int MaxAgePolls = 70;
    /// <summary>No answer before the window holds this many samples.</summary>
    public const int MinSamples = 60;
    /// <summary>The meter's power must vary at least this much (max - min) in the window: an idle meter tells nothing.</summary>
    public const double MinMeterRangeW = 60;
    /// <summary>At least this many GPUs must be read in the window (with one GPU there is nothing to choose), and every GPU present.</summary>
    public const int MinGpus = 2;
    /// <summary>A GPU counts when it has a reading in at least this share of the window's samples.</summary>
    public const double MinCoverage = 0.9;
    /// <summary>A GPU whose power varied less than this has correlation 0 (an idle GPU's noise means nothing).</summary>
    public const double MinGpuRangeW = 15;
    /// <summary>The best GPU's correlation must reach this.</summary>
    public const double MinCorrelation = 0.85;
    /// <summary>And exceed every other GPU's by this much (two GPUs loaded in lockstep cannot be told apart).</summary>
    public const double MinLead = 0.3;

    private sealed record Sample(DateTime T, double W, Dictionary<string, double> Gpu, int GpusPresent);

    private sealed class Meter
    {
        public readonly List<Sample> Samples = new();
        public string? Follows;
    }

    private readonly Dictionary<string, Meter> _meters = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="pollInterval">The apps' poll interval (default 1 s); see <see cref="PollInterval"/>.</param>
    public MeterPairing(TimeSpan? pollInterval = null)
    {
        PollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>How often the meters and GPUs are polled; the apps keep it current when the setting changes.</summary>
    public TimeSpan PollInterval { get; set; }

    /// <summary>
    /// Samples older than this (relative to the newest) are dropped, so a gap never mixes old and new loads:
    /// <see cref="MinMaxAge"/>, or <see cref="MaxAgePolls"/> poll intervals when that is longer.
    /// </summary>
    public TimeSpan MaxAge
    {
        get
        {
            var polls = PollInterval > TimeSpan.Zero ? PollInterval * MaxAgePolls : TimeSpan.Zero;
            return polls > MinMaxAge ? polls : MinMaxAge;
        }
    }

    /// <summary>
    /// One meter sample with the GPU power readings fresh at that moment (uuid → board power W, from NVML).
    /// <paramref name="gpusPresent"/>: the NVIDIA GPUs in the PC; no answer until every one of them is read (one the
    /// apps do not poll could be the one the meter follows).
    /// </summary>
    public void Add(string meterSerial, DateTime t, double meterW, IReadOnlyDictionary<string, double> gpuPowerW, int gpusPresent)
    {
        if (string.IsNullOrWhiteSpace(meterSerial) || !double.IsFinite(meterW) || meterW < 0) return;
        if (!_meters.TryGetValue(meterSerial, out var m)) _meters[meterSerial] = m = new Meter();

        var gpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (gpuPowerW != null)
            foreach (var (uuid, w) in gpuPowerW)
                // 0 W is a driver that reports no power: that GPU is not read.
                if (!string.IsNullOrWhiteSpace(uuid) && double.IsFinite(w) && w > 0) gpu[uuid] = w;

        m.Samples.Add(new Sample(t, meterW, gpu, Math.Max(0, gpusPresent)));
        int drop = Math.Max(0, m.Samples.Count - WindowSamples);
        var maxAge = MaxAge;
        while (drop < m.Samples.Count && t - m.Samples[drop].T > maxAge) drop++;
        if (drop > 0) m.Samples.RemoveRange(0, drop);

        // The answer stays until the evidence clearly points elsewhere.
        if (Decide(m.Samples) is { } uuidNow) m.Follows = uuidNow;
    }

    /// <summary>The GPU uuid this meter's power follows, or null while unsure.</summary>
    public string? Follows(string meterSerial) =>
        !string.IsNullOrWhiteSpace(meterSerial) && _meters.TryGetValue(meterSerial, out var m) ? m.Follows : null;

    /// <summary>Forgets a meter's samples and answer (it was paired, unplugged or moved).</summary>
    public void Forget(string meterSerial)
    {
        if (!string.IsNullOrWhiteSpace(meterSerial)) _meters.Remove(meterSerial);
    }

    private static string? Decide(List<Sample> samples)
    {
        int n = samples.Count;
        if (n < MinSamples) return null;
        double min = samples.Min(s => s.W), max = samples.Max(s => s.W);
        if (max - min < MinMeterRangeW) return null;

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in samples)
            foreach (var uuid in s.Gpu.Keys)
                counts[uuid] = counts.TryGetValue(uuid, out int c) ? c + 1 : 1;
        var gpus = counts.Where(kv => kv.Value >= MinCoverage * n).Select(kv => kv.Key).ToList();
        // Every GPU in the PC must be read (the newest sample knows best how many there are).
        if (gpus.Count < Math.Max(MinGpus, samples[^1].GpusPresent)) return null;

        var scored = gpus.Select(uuid => (Uuid: uuid, R: Correlation(samples, uuid))).OrderByDescending(x => x.R).ToList();
        var best = scored[0];
        if (best.R < MinCorrelation) return null;
        return scored.Skip(1).All(o => best.R - o.R >= MinLead) ? best.Uuid : null;
    }

    /// <summary>Pearson correlation of the meter's power with one GPU's over the samples where that GPU has a reading.</summary>
    private static double Correlation(List<Sample> samples, string uuid)
    {
        var xs = new List<double>(samples.Count);
        var ys = new List<double>(samples.Count);
        foreach (var s in samples)
            if (s.Gpu.TryGetValue(uuid, out double g))
            {
                xs.Add(s.W);
                ys.Add(g);
            }
        if (ys.Count < 2 || ys.Max() - ys.Min() < MinGpuRangeW) return 0;
        double mx = xs.Average(), my = ys.Average();
        double sxy = 0, sxx = 0, syy = 0;
        for (int i = 0; i < xs.Count; i++)
        {
            double dx = xs[i] - mx, dy = ys[i] - my;
            sxy += dx * dy;
            sxx += dx * dx;
            syy += dy * dy;
        }
        return sxx <= 0 || syy <= 0 ? 0 : sxy / Math.Sqrt(sxx * syy);
    }
}
