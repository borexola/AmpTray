using System;
using System.Collections.Generic;
using System.Globalization;
using AmpTray.Gpu;
using AmpTray.Overlay;
using AmpTray.Ui;
using Xunit;

namespace AmpTray.Tests;

public class OverlayTextTests
{
    private static readonly OverlayColors Plain = new(Normal: "", Warning: "FFAA00", Critical: "FF0000", Dim: "808080");
    private static readonly string[] None = Array.Empty<string>();

    private static OverlayCard Card(string label = "", double amps = 7.5, double temp = 54, double? gpuC = 61, double slowdown = 90, params double[] wires)
    {
        var s = Snap.Make(volts: 12.0, amps: amps, tempIn: 30, tempOut: temp, ts1: SensorNone, ts2: SensorNone);
        if (wires.Length > 0) s = s.WithCurrents(wires);
        return OverlayCard.From(label, s, gpuC is double g ? new GpuSnapshot { TempC = g, SlowdownC = slowdown } : null);
    }

    private const double SensorNone = -100;

    private static string Build(OverlayCard card, OverlayOptions? options = null, IReadOnlyList<string>? alerts = null, int? countdown = null,
        OverlayColors? colors = null, (TimeSpan, string)? pending = null) =>
        OverlayText.Build(new[] { card }, options ?? new OverlayOptions(), alerts ?? None, countdown, colors ?? Plain, pending);

    [Fact]
    public void One_line_by_default_with_power_highest_wire_hottest_sensor_and_gpu()
    {
        // 6 wires at 12 V: 5 x 7.5 A + 8.1 A = 45.6 A = 547 W.
        string text = Build(Card(wires: new[] { 7.5, 8.1 }), colors: Plain with { Warning = "" });
        Assert.Equal("AmpTray  547 W  8.1 A wire 2  54 °C  GPU 61 °C", text);
        Assert.Equal("AmpTray  540 W  7.5 A  54 °C  GPU 61 °C", Build(Card()));
    }

    [Fact]
    public void Numbers_do_not_follow_the_culture()
    {
        using (new CultureScope(CultureInfo.GetCultureInfo("fr-FR")))
            Assert.Equal("AmpTray  540 W  7.5 A  54 °C  GPU 61 °C", Build(Card()));
    }

    [Fact]
    public void Values_take_the_widgets_levels_and_the_colours_given()
    {
        // Wire: amber from 8.0 A (600 W cable), red from 9.2 A. Sensor: amber from 65, red from 80. GPU: amber 10 below slowdown, red at it.
        Assert.Equal("AmpTray  576 W  <C=FFAA00>8.0 A wire 1<C>  <C=FFAA00>65 °C<C>  GPU <C=FFAA00>80 °C<C>",
            Build(Card(amps: 8.0, temp: 65, gpuC: 80)));
        Assert.Equal("AmpTray  662 W  <C=FF0000>9.2 A wire 1<C>  <C=FF0000>80 °C<C>  GPU <C=FF0000>90 °C<C>",
            Build(Card(amps: 9.2, temp: 80, gpuC: 90)));
        Assert.Equal(Levels.Warn, Levels.WireLevel(8.0, Levels.PinCritA));
        // A normal colour, when one is given, goes on every normal value.
        Assert.Equal("<C=FFFFFF>AmpTray<C>  <C=FFFFFF>540 W<C>  <C=FFFFFF>7.5 A<C>  <C=FFFFFF>54 °C<C>  GPU <C=FFFFFF>61 °C<C>",
            Build(Card(), colors: Plain with { Normal = "FFFFFF" }));
    }

    [Fact]
    public void A_smaller_cable_lowers_the_amber_point_of_a_wire()
    {
        var s = Snap.Make(amps: 6.5, rating: 450); // 6.25 A a wire
        string text = OverlayText.Build(new[] { OverlayCard.From("", s, null) }, new OverlayOptions(), None, null, Plain);
        Assert.Contains("<C=FFAA00>6.5 A wire 1<C>", text);
    }

    [Fact]
    public void Temperatures_can_be_left_out_and_absent_ones_are()
    {
        Assert.Equal("AmpTray  540 W  7.5 A  GPU 61 °C", Build(Card(), new OverlayOptions(Temp: false)));
        Assert.Equal("AmpTray  540 W  7.5 A  54 °C", Build(Card(), new OverlayOptions(GpuTemp: false)));
        Assert.Equal("AmpTray  540 W  7.5 A  54 °C", Build(Card(gpuC: null)));
        // No sensor present at all (every one reads "nothing plugged in").
        var bare = OverlayCard.From("", Snap.Make(amps: 7.5, tempIn: SensorNone, tempOut: SensorNone, ts1: SensorNone, ts2: SensorNone), null);
        Assert.Null(bare.HottestC);
        Assert.Equal("AmpTray  540 W  7.5 A", Build(bare));
    }

    [Fact]
    public void All_six_wires_go_on_a_second_line_each_in_its_own_colour()
    {
        string text = Build(Card(wires: new[] { 7.9, 8.1, 7.6, 7.8, 9.3, 7.7 }), new OverlayOptions(AllWires: true), colors: Plain with { Dim = "" });
        string[] lines = text.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal("AmpTray  581 W  <C=FF0000>9.3 A<C>  54 °C  GPU 61 °C", lines[0]);
        Assert.Equal("1 7.9  2 <C=FFAA00>8.1<C>  3 7.6  4 7.8  5 <C=FF0000>9.3<C>  6 7.7 A", lines[1]);
    }

    [Fact]
    public void Alerts_are_red_lines_above_the_readings_three_at_most()
    {
        string text = Build(Card(), alerts: new[] { "Wire over-current", " ", "TS1 ≥ 70 °C", "third", "fourth" });
        Assert.Equal(new[]
        {
            "<C=FF0000>ALERT  Wire over-current<C>",
            "<C=FF0000>ALERT  TS1 over 70 °C<C>",
            "<C=FF0000>ALERT  third<C>",
            "AmpTray  540 W  7.5 A  54 °C  GPU 61 °C",
        }, text.Split('\n'));
    }

    [Fact]
    public void Text_from_outside_cannot_start_a_tag_or_a_line()
    {
        string text = Build(Card(), alerts: new[] { "<S=900>big</S>\nnext ⚠ …" });
        Assert.Equal("<C=FF0000>ALERT  (S=900)big(/S) next  ...<C>", text.Split('\n')[0]);
        Assert.Equal(2, text.Split('\n').Length);
        Assert.Equal("a (b) under 3", OverlayText.Plain("  a <b> ≤ 3 "));
    }

    [Fact]
    public void The_countdown_is_a_large_red_line_first()
    {
        string text = Build(Card(), alerts: new[] { "Over-power" }, countdown: 25, pending: (TimeSpan.FromSeconds(5), "power"));
        string[] lines = text.Split('\n');
        Assert.Equal("<S=150><C=FF0000>SHUTDOWN IN 25 s<C><S>", lines[0]);
        Assert.Equal("<C=FF0000>ALERT  Over-power<C>", lines[1]);
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("<S=150><C=FF0000>SHUTDOWN IN 0 s<C>", Build(Card(), countdown: -3));
    }

    [Fact]
    public void A_rule_that_is_timing_is_an_amber_line_with_its_time_and_condition()
    {
        string text = Build(Card(), pending: (TimeSpan.FromSeconds(84.2), "power 640 W ≥ 600 W"));
        Assert.Equal("<C=FFAA00>SHUTDOWN IN 1:25  power 640 W over 600 W<C>", text.Split('\n')[0]);
        Assert.StartsWith("<C=FFAA00>SHUTDOWN IN 1:00:05  x<C>", Build(Card(), pending: (TimeSpan.FromSeconds(3605), "x")));
        Assert.StartsWith("<C=FFAA00>SHUTDOWN IN 0:00  x<C>", Build(Card(), pending: (TimeSpan.FromSeconds(-1), "x")));
    }

    [Fact]
    public void Without_a_reading_the_line_says_the_meter_is_not_connected()
    {
        var none = OverlayCard.From("", null, null);
        Assert.Equal("AmpTray  <C=808080>WireView not connected<C>", Build(none));
        var gpuOnly = OverlayCard.From("", null, new GpuSnapshot { TempC = 61 });
        Assert.Equal("AmpTray  <C=808080>WireView not connected<C>  GPU 61 °C", Build(gpuOnly));
        Assert.Equal("AmpTray  <C=808080>WireView not connected<C>", Build(gpuOnly, new OverlayOptions(GpuTemp: false)));
        // Alerts and the countdown show without a meter too.
        Assert.StartsWith("<C=FF0000>ALERT  GPU over 85 °C<C>\n", Build(gpuOnly, alerts: new[] { "GPU ≥ 85 °C" }));
    }

    [Fact]
    public void With_several_cards_each_has_a_line_headed_by_its_label()
    {
        var cards = new[]
        {
            Card(label: "RTX 5090"),
            OverlayCard.From("<Second>", Snap.Make(amps: 2.0, tempIn: 40, tempOut: 41, ts1: SensorNone, ts2: SensorNone), null),
            OverlayCard.From("GPU only", null, new GpuSnapshot { TempC = 70 }, hasMeter: false),
            OverlayCard.From("Hidden", null, null, hasMeter: false),               // nothing to show: no line
            OverlayCard.From("", null, null),                                      // no label: the app's name
        };
        string text = OverlayText.Build(cards, new OverlayOptions(AllWires: true), None, null, Plain with { Dim = "" });
        Assert.Equal(new[]
        {
            "RTX 5090  540 W  7.5 A  54 °C  GPU 61 °C",
            "1 7.5  2 7.5  3 7.5  4 7.5  5 7.5  6 7.5 A",
            "(Second)  144 W  2.0 A  41 °C",
            "1 2.0  2 2.0  3 2.0  4 2.0  5 2.0  6 2.0 A",
            "GPU only  GPU 70 °C",
            "AmpTray  WireView not connected",
        }, text.Split('\n'));
        // One card: its label is not shown.
        Assert.StartsWith("AmpTray  540 W", OverlayText.Build(new[] { Card(label: "RTX 5090") }, new OverlayOptions(), None, null, Plain));
    }

    [Fact]
    public void Nothing_to_show_is_an_empty_text()
    {
        Assert.Equal("", OverlayText.Build(Array.Empty<OverlayCard>(), new OverlayOptions(), None, null, Plain));
    }

    [Theory]
    [InlineData("#F5B83D", "F5B83D")]
    [InlineData("f5b83d", "F5B83D")]
    [InlineData("#FFF5B83D", "F5B83D")]
    [InlineData("", "ABCDEF")]
    [InlineData(null, "ABCDEF")]
    [InlineData("#12345G", "ABCDEF")]
    [InlineData("red", "ABCDEF")]
    public void Theme_colours_become_RRGGBB(string? colour, string expected)
    {
        Assert.Equal(expected, OverlayColors.Hex(colour, "ABCDEF"));
    }

    [Fact]
    public void The_whole_text_fits_the_overlay_as_bytes()
    {
        string text = Build(Card(), new OverlayOptions(AllWires: true), new[] { "Wire over-current" }, 25);
        byte[] bytes = RtssOverlay.Encode(text, RtssOverlay.TextExSize);
        Assert.DoesNotContain((byte)'?', bytes);
        Assert.Contains((byte)0xB0, bytes); // the degree sign, one byte
        Assert.True(bytes.Length < RtssOverlay.TextSize, "the usual text also fits the short field of RTSS before 2.7");
    }
}
