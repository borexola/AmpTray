using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AmpTray.Device;
using AmpTray.Gpu;
using AmpTray.Ui;

namespace AmpTray.Overlay;

/// <summary>Colours of the overlay text as RRGGBB; "" leaves the colour chosen in RivaTuner.</summary>
public sealed record OverlayColors(string Normal = "", string Warning = "F5B83D", string Critical = "F0524F", string Dim = "8B93A1")
{
    /// <summary>"#F5B83D" or "F5B83D" as RTSS takes it; anything else gives <paramref name="fallback"/>.</summary>
    public static string Hex(string? colour, string fallback)
    {
        string s = (colour ?? "").Trim().TrimStart('#');
        if (s.Length == 8) s = s[2..]; // AARRGGBB
        return s.Length == 6 && s.All(Uri.IsHexDigit) ? s.ToUpperInvariant() : fallback;
    }
}

/// <summary>What the user chose to see. Alerts and the shutdown countdown are always shown.</summary>
public sealed record OverlayOptions(bool AllWires = false, bool Temp = true, bool GpuTemp = true);

/// <summary>One card's readings for the overlay. Levels are the widget's (<see cref="Levels"/>).</summary>
public sealed record OverlayCard
{
    /// <summary>Shown before the readings when there are several cards; "" with one card.</summary>
    public string Label { get; init; } = "";
    /// <summary>The card has a WireView (false: a GPU-only card, which gets no "not connected" text).</summary>
    public bool HasMeter { get; init; } = true;
    /// <summary>A reading of the WireView is at hand.</summary>
    public bool Connected { get; init; }
    public double PowerW { get; init; }
    /// <summary>The six wire currents.</summary>
    public IReadOnlyList<double> WireA { get; init; } = Array.Empty<double>();
    /// <summary>What one wire may carry with this cable (<see cref="Levels.WireLimitA"/>).</summary>
    public double WireLimitA { get; init; } = Levels.PinCritA;
    /// <summary>Hottest of the WireView's sensors; null when none is present.</summary>
    public double? HottestC { get; init; }
    public double? GpuTempC { get; init; }
    /// <summary><see cref="Levels.Ok"/>, <see cref="Levels.Warn"/> or <see cref="Levels.Crit"/>.</summary>
    public string GpuTempLevel { get; init; } = Levels.Ok;

    public static OverlayCard From(string label, SensorSnapshot? meter, GpuSnapshot? gpu, bool hasMeter = true) => new()
    {
        Label = label,
        HasMeter = hasMeter,
        Connected = meter != null,
        PowerW = meter?.TotalPowerW ?? 0,
        WireA = meter?.PinCurrent ?? Array.Empty<double>(),
        WireLimitA = meter != null ? Levels.WireLimitA(meter) : Levels.PinCritA,
        HottestC = meter != null && !double.IsNaN(meter.MaxTempC) ? meter.MaxTempC : null,
        GpuTempC = gpu?.TempC,
        GpuTempLevel = gpu?.TempLevel ?? Levels.Ok,
    };
}

/// <summary>
/// The text AmpTray shows inside games, in RivaTuner's markup: <c>&lt;C=RRGGBB&gt;…&lt;C&gt;</c> colours,
/// <c>&lt;S=NN&gt;…&lt;S&gt;</c> sizes in percent, a line feed between lines. Units and labels are fixed (English and symbols):
/// the overlay takes one byte per character.
/// </summary>
public static class OverlayText
{
    public const string Name = "AmpTray";
    public const int MaxAlerts = 3;
    public const int CountdownSize = 150;

    /// <param name="cards">Card 1 first. With one card its label is not shown.</param>
    /// <param name="alerts">Titles of what is alerting now (faults, the user's own alerts).</param>
    /// <param name="countdownSeconds">Seconds left on the shutdown countdown; null when none runs.</param>
    /// <param name="pending">A shutdown rule that is timing, when no countdown runs yet: time left and what holds.</param>
    public static string Build(IReadOnlyList<OverlayCard> cards, OverlayOptions options, IReadOnlyList<string> alerts,
        int? countdownSeconds, OverlayColors colors, (TimeSpan Remaining, string Condition)? pending = null)
    {
        var lines = new List<string>();
        if (countdownSeconds is int left)
            lines.Add($"<S={CountdownSize}>" + Colour($"SHUTDOWN IN {Math.Max(0, left).ToString(CultureInfo.InvariantCulture)} s", colors.Critical) + "<S>");
        else if (pending is { } p)
            lines.Add(Colour($"SHUTDOWN IN {Clock(p.Remaining)}  {Plain(p.Condition)}", colors.Warning));

        foreach (string title in alerts.Where(a => !string.IsNullOrWhiteSpace(a)).Take(MaxAlerts))
            lines.Add(Colour("ALERT  " + Plain(title), colors.Critical));

        bool several = cards.Count > 1;
        foreach (var card in cards)
        {
            string head = several && card.Label.Trim().Length > 0 ? Plain(card.Label) : Name;
            string? gpu = options.GpuTemp && card.GpuTempC is double g ? "GPU " + Value(g.ToString("0", CultureInfo.InvariantCulture) + " °C", card.GpuTempLevel, colors) : null;
            if (!card.Connected)
            {
                // A GPU-only card has only its GPU to show; without that it has no line.
                if (!card.HasMeter && gpu == null) continue;
                var parts = new List<string> { Colour(head, colors.Normal) };
                if (card.HasMeter) parts.Add(Colour("WireView not connected", colors.Dim));
                if (gpu != null) parts.Add(gpu);
                lines.Add(string.Join("  ", parts));
                continue;
            }

            var line = new List<string> { Colour(head, colors.Normal), Colour(card.PowerW.ToString("0", CultureInfo.InvariantCulture) + " W", colors.Normal) };
            if (card.WireA.Count > 0)
            {
                int top = 0;
                for (int i = 1; i < card.WireA.Count; i++)
                    if (card.WireA[i] > card.WireA[top]) top = i;
                string level = Levels.WireLevel(card.WireA[top], card.WireLimitA);
                // Which wire it is matters once it is too much (and is in the second line with all six shown).
                string which = level != Levels.Ok && !options.AllWires ? " wire " + (top + 1).ToString(CultureInfo.InvariantCulture) : "";
                line.Add(Value(Amps(card.WireA[top]) + " A" + which, level, colors));
            }
            if (options.Temp && card.HottestC is double t)
                line.Add(Value(t.ToString("0", CultureInfo.InvariantCulture) + " °C", Levels.TempLevel(t) ?? Levels.Ok, colors));
            if (gpu != null) line.Add(gpu);
            lines.Add(string.Join("  ", line));

            if (options.AllWires && card.WireA.Count > 0)
            {
                var wires = new StringBuilder();
                for (int i = 0; i < card.WireA.Count; i++)
                {
                    if (i > 0) wires.Append("  ");
                    wires.Append(Colour((i + 1).ToString(CultureInfo.InvariantCulture), colors.Dim)).Append(' ')
                        .Append(Value(Amps(card.WireA[i]), Levels.WireLevel(card.WireA[i], card.WireLimitA), colors));
                }
                lines.Add(wires.Append(Colour(" A", colors.Normal)).ToString());
            }
        }
        return string.Join("\n", lines);
    }

    private static string Amps(double a) => a.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>"0:45" below an hour, "1:02:03" from an hour.</summary>
    private static string Clock(TimeSpan t)
    {
        long s = (long)Math.Ceiling(Math.Max(0, t.TotalSeconds));
        return s >= 3600
            ? string.Create(CultureInfo.InvariantCulture, $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{s / 60}:{s % 60:00}");
    }

    private static string Value(string text, string level, OverlayColors colors) =>
        Colour(text, level == Levels.Crit ? colors.Critical : level == Levels.Warn ? colors.Warning : colors.Normal);

    private static string Colour(string text, string rrggbb) => rrggbb.Length == 0 ? text : $"<C={rrggbb}>{text}<C>";

    /// <summary>
    /// Text of the user's or a translation's as plain overlay text: one line, nothing RTSS could read as a tag, and the
    /// signs the overlay has no byte for in words ("TS1 ≥ 70 °C" reads "TS1 over 70 °C"; the limit itself counts too).
    /// </summary>
    public static string Plain(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        foreach (char c in text.Trim())
        {
            switch (c)
            {
                case '<': sb.Append('('); break;
                case '>': sb.Append(')'); break;
                case '≥': sb.Append("over"); break;
                case '≤': sb.Append("under"); break;
                case '…': sb.Append("..."); break;
                case '⚠': break;
                default: sb.Append(char.IsControl(c) ? ' ' : c); break;
            }
        }
        return sb.ToString().Trim();
    }
}
