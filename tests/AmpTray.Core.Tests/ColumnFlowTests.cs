using System;
using System.Linq;
using AmpTray.Ui;
using Xunit;

namespace AmpTray.Tests;

public class ColumnFlowTests
{
    // Roughly the expanded widget: header, wires, temperatures, GPU, graph, faults.
    private static readonly double[] Panels = { 62, 200, 70, 245, 180, 160 };

    [Fact]
    public void Split_keeps_the_order_and_uses_every_panel_once()
    {
        for (int columns = 1; columns <= Panels.Length; columns++)
        {
            int[] starts = ColumnFlow.Split(Panels, columns);
            Assert.Equal(columns, starts.Length);
            Assert.Equal(0, starts[0]);
            for (int c = 1; c < starts.Length; c++) Assert.True(starts[c] > starts[c - 1], "every column holds at least one panel");
        }
    }

    [Fact]
    public void Split_makes_the_tallest_column_as_short_as_it_can_be()
    {
        // Three columns of the example: every other cut leaves a taller column than this one.
        int[] starts = ColumnFlow.Split(Panels, 3);
        double best = ColumnFlow.Tallest(Panels, starts);
        for (int a = 1; a < Panels.Length; a++)
            for (int b = a + 1; b < Panels.Length; b++)
                Assert.True(ColumnFlow.Tallest(Panels, new[] { 0, a, b }) >= best - 1e-6);
    }

    [Fact]
    public void Split_evens_out_columns_that_do_not_set_the_height()
    {
        // The 300 fixes the height; the four small panels behind it are shared two and two, not three and one.
        Assert.Equal(new[] { 0, 1, 3 }, ColumnFlow.Split(new double[] { 300, 50, 50, 50, 50 }, 3, rowGap: 0));
    }

    [Fact]
    public void Split_never_asks_for_more_columns_than_panels()
    {
        Assert.Equal(new[] { 0, 1 }, ColumnFlow.Split(new double[] { 10, 20 }, 5));
        Assert.Empty(ColumnFlow.Split(Array.Empty<double>(), 3));
    }

    [Fact]
    public void Tallest_counts_the_gaps_between_stacked_panels()
    {
        Assert.Equal(100 + 50 + 10, ColumnFlow.Tallest(new double[] { 100, 50, 120 }, new[] { 0, 2 }, rowGap: 10));
    }

    [Theory]
    [InlineData(2560, 720)]   // Xeneon Edge, landscape
    [InlineData(720, 2560)]   // the same panel on its side
    [InlineData(1920, 1080)]
    [InlineData(1920, 480)]
    [InlineData(800, 480)]
    [InlineData(3840, 2160)]
    [InlineData(960, 1080)]   // snapped to half a screen
    public void The_layout_always_fits_the_window(double width, double height)
    {
        foreach (double column in new[] { ColumnFlow.CompactColumn, ColumnFlow.ExpandedColumn })
        {
            var fit = ColumnFlow.Best(width, height, Panels, column);
            Assert.InRange(fit.Columns, 1, Panels.Length);
            double w = fit.Columns * column + (fit.Columns - 1) * ColumnFlow.ColumnGap + 2 * ColumnFlow.PadX;
            double h = ColumnFlow.Tallest(Panels, ColumnFlow.Split(Panels, fit.Columns)) + 2 * ColumnFlow.PadY;
            Assert.True(w * fit.Scale <= width + 1e-6, $"{width}x{height}: too wide");
            Assert.True(h * fit.Scale <= height + 1e-6, $"{width}x{height}: too tall");
            // And it touches the window in one direction: nothing larger would fit with these columns.
            Assert.True(Math.Abs(w * fit.Scale - width) < 1e-6 || Math.Abs(h * fit.Scale - height) < 1e-6);
        }
    }

    [Fact]
    public void A_wide_strip_gets_columns_and_a_portrait_screen_gets_one()
    {
        Assert.True(ColumnFlow.Best(2560, 720, Panels, ColumnFlow.ExpandedColumn).Columns >= 3);
        Assert.Equal(1, ColumnFlow.Best(720, 2560, Panels, ColumnFlow.ExpandedColumn).Columns);
        Assert.Equal(Panels.Length, ColumnFlow.Best(20000, 300, Panels, ColumnFlow.ExpandedColumn).Columns);
    }

    [Fact]
    public void No_other_number_of_columns_would_be_larger()
    {
        var fit = ColumnFlow.Best(2560, 720, Panels, ColumnFlow.ExpandedColumn);
        for (int n = 1; n <= Panels.Length; n++)
        {
            double w = n * ColumnFlow.ExpandedColumn + (n - 1) * ColumnFlow.ColumnGap + 2 * ColumnFlow.PadX;
            double h = ColumnFlow.Tallest(Panels, ColumnFlow.Split(Panels, n)) + 2 * ColumnFlow.PadY;
            Assert.True(Math.Min(2560 / w, 720 / h) <= fit.Scale + 1e-9, $"{n} columns would be larger");
        }
    }

    [Fact]
    public void The_columns_in_use_are_kept_until_another_layout_is_clearly_better()
    {
        // Widen a 720-high window until the best layout gains a column.
        int before = ColumnFlow.Best(600, 720, Panels, ColumnFlow.ExpandedColumn).Columns;
        double edge = 600;
        while (ColumnFlow.Best(edge, 720, Panels, ColumnFlow.ExpandedColumn).Columns == before) edge += 1;
        int after = ColumnFlow.Best(edge, 720, Panels, ColumnFlow.ExpandedColumn).Columns;
        Assert.True(after > before);

        // Just past that point the layout in use stays; well past it, the better one takes over.
        Assert.Equal(before, ColumnFlow.Best(edge, 720, Panels, ColumnFlow.ExpandedColumn, current: before).Columns);
        Assert.NotEqual(before, ColumnFlow.Best(edge * 1.5, 720, Panels, ColumnFlow.ExpandedColumn, current: before).Columns);
        // Whatever is kept still fits.
        var kept = ColumnFlow.Best(edge, 720, Panels, ColumnFlow.ExpandedColumn, current: before);
        Assert.True((kept.Columns * ColumnFlow.ExpandedColumn + (kept.Columns - 1) * ColumnFlow.ColumnGap + 2 * ColumnFlow.PadX) * kept.Scale <= edge + 1e-6);
    }

    [Fact]
    public void The_scale_has_a_floor_and_bad_input_is_harmless()
    {
        Assert.Equal(ColumnFlow.MinScale, ColumnFlow.Best(40, 30, Panels, ColumnFlow.ExpandedColumn).Scale);
        Assert.Equal(new ColumnFlow.Fit(1, 1), ColumnFlow.Best(0, 0, Panels, ColumnFlow.ExpandedColumn));
        Assert.Equal(new ColumnFlow.Fit(1, 1), ColumnFlow.Best(800, 600, Array.Empty<double>(), ColumnFlow.ExpandedColumn));
        Assert.Equal(new ColumnFlow.Fit(1, 1), ColumnFlow.Best(double.NaN, 600, Panels, ColumnFlow.ExpandedColumn));
    }

    [Fact]
    public void Spare_room_goes_to_the_panel_that_can_grow()
    {
        double[] heights = { 100, 50, 80 };
        var slots = ColumnFlow.Place(heights, new[] { 0, 2 }, height: 300, flex: 2, rowGap: 10);
        Assert.Equal(new ColumnFlow.Slot(1, 0, 300), slots[2]); // alone in its column, the graph fills it
        // The other column has 140 to spare over one gap: its panels move apart, the first stays at the top.
        Assert.Equal(new ColumnFlow.Slot(0, 0, 100), slots[0]);
        Assert.Equal(0, slots[1].Column);
        Assert.Equal(50, slots[1].Height);
        Assert.True(slots[1].Y > 110 && slots[1].Y + slots[1].Height <= 300);
    }

    [Fact]
    public void The_graph_grows_first_then_the_panels_spread_then_the_graph_takes_the_rest()
    {
        double[] heights = { 100, 80, 60 }; // the graph in the middle
        const double gap = 10, spread = 40;

        // A little room: all of it goes to the graph, nothing moves apart.
        var some = ColumnFlow.Place(heights, new[] { 0 }, height: 260 + 50, flex: 1, flexUpTo: 200, rowGap: gap, maxSpread: spread);
        Assert.Equal(130, some[1].Height);
        Assert.Equal(110, some[1].Y);
        Assert.Equal(110 + 130 + gap, some[2].Y);

        // More than the graph wants: it stops at its size and the gaps open.
        var more = ColumnFlow.Place(heights, new[] { 0 }, height: 260 + 120 + 30, flex: 1, flexUpTo: 200, rowGap: gap, maxSpread: spread);
        Assert.Equal(200, more[1].Height);
        Assert.Equal(100 + gap + 15, more[1].Y);

        // More than both: the gaps stay at their limit and the graph takes what is left, so the column is full.
        var lots = ColumnFlow.Place(heights, new[] { 0 }, height: 1000, flex: 1, flexUpTo: 200, rowGap: gap, maxSpread: spread);
        Assert.Equal(100 + gap + spread, lots[1].Y);
        Assert.Equal(1000, lots[2].Y + lots[2].Height, 6);
        Assert.True(lots[1].Height > 200);
    }

    [Fact]
    public void Panels_are_only_spread_so_far_and_a_full_column_is_left_alone()
    {
        double[] heights = { 100, 50 };
        var loose = ColumnFlow.Place(heights, new[] { 0 }, height: 1000, rowGap: 10, maxSpread: 40);
        Assert.Equal(100 + 10 + 40, loose[1].Y);

        var tight = ColumnFlow.Place(heights, new[] { 0 }, height: 120, rowGap: 10);
        Assert.Equal(110, tight[1].Y); // taller than the room: stacked as they are, no negative spacing
        Assert.Equal(50, tight[1].Height);
    }

    [Fact]
    public void Text_size_leaves_the_designed_sizes_alone_at_100_percent()
    {
        Assert.Equal(ColumnFlow.CompactColumn, ColumnFlow.Column(false, 1));
        Assert.Equal(ColumnFlow.ExpandedColumn, ColumnFlow.Column(true, 1));
        Assert.Equal(292, ColumnFlow.WidgetWidth(false, 1));
        Assert.Equal(440, ColumnFlow.WidgetWidth(true, 1));
    }

    [Fact]
    public void Larger_text_in_a_window_is_a_narrower_column_down_to_what_the_content_needs()
    {
        Assert.Equal(373, ColumnFlow.Column(true, 1.1));
        Assert.Equal(ColumnFlow.ExpandedMinColumn, ColumnFlow.Column(true, 1.5));
        Assert.Equal(ColumnFlow.CompactMinColumn, ColumnFlow.Column(false, 1.5));
        // Smaller text is not wider columns: the layout as designed is drawn smaller.
        Assert.Equal(ColumnFlow.ExpandedColumn, ColumnFlow.Column(true, 0.7));
        Assert.Equal(ColumnFlow.CompactColumn, ColumnFlow.Column(false, 0.7));
        // Nonsense leaves the layout as designed.
        Assert.Equal(ColumnFlow.ExpandedColumn, ColumnFlow.Column(true, 0));
        Assert.Equal(ColumnFlow.CompactColumn, ColumnFlow.Column(false, double.NaN));
    }

    [Fact]
    public void Narrower_columns_make_everything_larger_where_the_width_is_the_limit_and_nothing_where_the_height_is()
    {
        double[] panels = { 60, 180, 70, 150, 140, 120 };
        // A wide strip with one panel per column: the width decides.
        var wide = ColumnFlow.Best(2560, 720, panels, ColumnFlow.Column(true, 1));
        var wideLarger = ColumnFlow.Best(2560, 720, panels, ColumnFlow.Column(true, 1.2));
        Assert.True(wideLarger.Scale > wide.Scale * 1.05, $"{wide} -> {wideLarger}");
        // A tall narrow window in one column, as tall as the panels allow: the height decides.
        var tall = ColumnFlow.Best(2000, 600, panels, ColumnFlow.Column(true, 1), current: 1);
        var tallLarger = ColumnFlow.Best(2000, 600, panels, ColumnFlow.Column(true, 1.2), current: 1);
        Assert.True(tallLarger.Scale >= tall.Scale);
    }

    [Fact]
    public void Panels_that_are_shorter_in_a_wider_column_get_the_scale_that_really_fits()
    {
        // Three panels that fold their rows in a column under 400: taller there, by half.
        double[] HeightsAt(double column) => column < 400 ? new double[] { 150, 300, 150 } : new double[] { 100, 200, 100 };
        // One column in a window whose height is the limit. Measured at the narrowest column only,
        // the panels look taller than they will be in the column they get.
        var narrowOnly = ColumnFlow.Best(1000, 1000, HeightsAt(290), 290, current: 1);
        var measured = ColumnFlow.BestMeasured(1000, 1000, 290, HeightsAt, current: 1);
        var designed = ColumnFlow.Best(1000, 1000, HeightsAt(410), 410, current: 1);
        Assert.True(measured.Scale > narrowOnly.Scale * 1.2, $"{narrowOnly} -> {measured}");
        // It finds what the layout as designed gets (to within the half percent the search stops at), and what is drawn fits.
        Assert.True(measured.Scale >= designed.Scale * 0.995, $"{designed} -> {measured}");
        double column = ColumnFlow.ColumnAt(1000, measured.Scale, measured.Columns, 290);
        var heights = HeightsAt(column);
        Assert.True((ColumnFlow.Tallest(heights, ColumnFlow.Split(heights, measured.Columns)) + 2 * ColumnFlow.PadY) * measured.Scale <= 1000 + 1e-6);
        Assert.True(column >= 290);
    }

    [Fact]
    public void Measuring_changes_nothing_where_the_width_is_the_limit_or_the_height_does_not_depend_on_it()
    {
        double[] panels = { 60, 180, 70, 150, 140, 120 };
        foreach (var (w, h) in new[] { (2560.0, 720.0), (1440.0, 2560.0), (1920.0, 1080.0), (700.0, 400.0) })
            Assert.Equal(ColumnFlow.Best(w, h, panels, 290), ColumnFlow.BestMeasured(w, h, 290, _ => panels));
        Assert.Equal(new ColumnFlow.Fit(1, 1), ColumnFlow.BestMeasured(1000, 1000, 290, _ => Array.Empty<double>()));
    }

    [Fact]
    public void Columns_share_the_width_and_are_never_narrower_than_asked()
    {
        // Two columns at scale 2 in a window 2000 wide: (1000 - 2 * 16 - 29) / 2.
        Assert.Equal(469.5, ColumnFlow.ColumnAt(2000, 2, 2, 290));
        Assert.Equal(290, ColumnFlow.ColumnAt(2000, 4, 2, 290));
    }

    [Theory]
    [InlineData(1.5, 1.5, null)]   // all of it
    [InlineData(1.5, 1.49, null)]  // near enough
    [InlineData(1.5, 1.12, 112)]
    [InlineData(1.5, 1.0, 100)]
    [InlineData(1.2, 0.98, 100)]   // never reported as smaller than 100 %
    [InlineData(1.0, 1.0, null)]   // nothing larger was asked for
    [InlineData(0.7, 0.7, null)]
    public void A_text_size_that_could_not_be_given_in_full_is_reported(double asked, double gain, int? expected)
    {
        Assert.Equal(expected, ColumnFlow.Shortfall(asked, gain));
    }

    [Fact]
    public void The_floating_widget_grows_with_its_text()
    {
        Assert.Equal(Math.Round(262 * 1.5) + 30, ColumnFlow.WidgetWidth(false, 1.5));
        Assert.Equal(Math.Round(410 * 0.7) + 30, ColumnFlow.WidgetWidth(true, 0.7));
        Assert.Equal(440, ColumnFlow.WidgetWidth(true, double.NaN));
    }

    [Theory]
    [InlineData(null, ViewModes.Widget)]
    [InlineData("", ViewModes.Widget)]
    [InlineData("fullscreen", ViewModes.Widget)] // exact names only
    [InlineData(ViewModes.Window, ViewModes.Window)]
    [InlineData(ViewModes.FullScreen, ViewModes.FullScreen)]
    public void Unknown_view_modes_fall_back_to_the_widget(string? saved, string expected)
    {
        Assert.Equal(expected, ViewModes.Normalize(saved));
    }
}
