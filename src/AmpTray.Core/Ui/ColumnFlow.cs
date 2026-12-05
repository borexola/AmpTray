using System;
using System.Collections.Generic;

namespace AmpTray.Ui;

/// <summary>How the widget is shown: the floating widget, an ordinary window, or a whole screen.</summary>
public static class ViewModes
{
    public const string Widget = "Widget";
    public const string Window = "Window";
    public const string FullScreen = "FullScreen";

    public static string Normalize(string? mode) =>
        mode == Window || mode == FullScreen ? mode : Widget;

    /// <summary>Path data (12 × 12) of the full-screen button: four corners pointing out, and pointing in.</summary>
    public const string EnterFullScreenIcon = "M1,5 V1 H5 V2.2 H2.2 V5 Z M11,5 V1 H7 V2.2 H9.8 V5 Z M1,7 V11 H5 V9.8 H2.2 V7 Z M11,7 V11 H7 V9.8 H9.8 V7 Z";
    public const string LeaveFullScreenIcon = "M5,1 V5 H1 V3.8 H3.8 V1 Z M7,1 V5 H11 V3.8 H8.2 V1 Z M5,11 V7 H1 V8.2 H3.8 V11 Z M7,11 V7 H11 V8.2 H8.2 V11 Z";

    /// <summary>The other header buttons, on the same 12 × 12 grid and with the same weight of line, so that the three
    /// read as one set at any size: two arrows pointing apart (expanded view), pointing together (compact view), and a gear.</summary>
    public const string ExpandIcon = "M6.5,1 H11 V5.5 H9.7 V3.22 L7.2,5.72 L6.28,4.8 L8.78,2.3 H6.5 Z M5.5,11 H1 V6.5 H2.3 V8.78 L4.8,6.28 L5.72,7.2 L3.22,9.7 H5.5 Z";
    public const string CollapseIcon = "M6.9,5.1 V1.4 H8.2 V2.88 L10.08,1 L11,1.92 L9.12,3.8 H10.6 V5.1 Z M5.1,6.9 V10.6 H3.8 V9.12 L1.92,11 L1,10.08 L2.88,8.2 H1.4 V6.9 Z";
    public const string SettingsIcon = "M5.09,2.35 L5.26,1.05 L6.74,1.05 L6.91,2.35 L7.94,2.78 L8.97,1.98 L10.02,3.03 L9.22,4.06 L9.65,5.09 L10.95,5.26 L10.95,6.74 L9.65,6.91 L9.22,7.94 L10.02,8.97 L8.97,10.02 L7.94,9.22 L6.91,9.65 L6.74,10.95 L5.26,10.95 L5.09,9.65 L4.06,9.22 L3.03,10.02 L1.98,8.97 L2.78,7.94 L2.35,6.91 L1.05,6.74 L1.05,5.26 L2.35,5.09 L2.78,4.06 L1.98,3.03 L3.03,1.98 L4.06,2.78 Z M7.7,6 A1.7,1.7 0 1 0 4.3,6 A1.7,1.7 0 1 0 7.7,6 Z";
}

/// <summary>
/// Lays the widget's panels out over a window of any shape (window and full-screen mode).
///
/// The panels keep their order and are cut into columns; everything is then scaled by one factor so
/// it fills the window. A wide strip (a 2560 × 720 sensor panel) gets several columns, a portrait
/// screen gets one, and anything in between gets whatever number of columns lets the text be largest.
/// All sizes here are in the widget's own units, before that scale.
/// </summary>
public static class ColumnFlow
{
    /// <summary>Width of one column at scale 1: the content width of the compact and of the expanded widget.</summary>
    public const double CompactColumn = 262, ExpandedColumn = 410;

    /// <summary>Narrowest a column can be before its content runs into itself: the limit of larger text in a window.</summary>
    public const double CompactMinColumn = 226, ExpandedMinColumn = 290;

    /// <summary>What the floating widget's card adds around its content: padding and border, left and right.</summary>
    public const double WidgetChrome = 30;

    /// <summary>
    /// Narrowest a column may be in a window or on a full screen for a text size above 1 (as
    /// designed at 1 and below). Everything there is scaled to fill the window, so text gets larger
    /// against the rest by giving the panels narrower columns (shorter bars, less air). Where the
    /// window's height is the limit, narrower columns change nothing: the text is already as large
    /// as fits. Smaller text is not a matter of columns: the whole layout is drawn smaller.
    /// </summary>
    public static double Column(bool expanded, double textScale)
    {
        double designed = expanded ? ExpandedColumn : CompactColumn, narrowest = expanded ? ExpandedMinColumn : CompactMinColumn;
        if (!(textScale > 0) || !double.IsFinite(textScale)) return designed;
        return Math.Clamp(Math.Round(designed / textScale), narrowest, designed);
    }

    /// <summary>
    /// What a text size above 100 % came to, in percent, when the layout could not give all of it
    /// (<paramref name="gain"/>: how much larger than at 100 % everything is drawn); null when it did.
    /// </summary>
    public static int? Shortfall(double asked, double gain) =>
        asked > 1 && gain < asked - 0.02 ? (int)Math.Round(Math.Max(1, gain) * 100) : null;

    /// <summary>Width of the floating widget's card for a text size: there the whole content is drawn larger or smaller.</summary>
    public static double WidgetWidth(bool expanded, double textScale)
    {
        if (!(textScale > 0) || !double.IsFinite(textScale)) textScale = 1;
        return Math.Round((expanded ? ExpandedColumn : CompactColumn) * textScale) + WidgetChrome;
    }

    /// <summary>Space between columns and between panels in a column (a divider line sits in the middle).</summary>
    public const double ColumnGap = 29, RowGap = 21;

    /// <summary>Margin around the whole layout.</summary>
    public const double PadX = 16, PadY = 14;

    /// <summary>Smallest scale: below it the layout is cut off instead of shrinking into something unreadable.</summary>
    public const double MinScale = 0.35;

    /// <summary>A layout with another number of columns has to be this much larger before the panels are moved around.</summary>
    private const double KeepColumns = 1.04;

    /// <summary>Number of columns and the factor everything is scaled by.</summary>
    public readonly record struct Fit(int Columns, double Scale);

    /// <summary>Where one panel goes: its column, and its top and height within the column.</summary>
    public readonly record struct Slot(int Column, double Y, double Height);

    /// <summary>
    /// Cuts the panels, in order, into at most <paramref name="columns"/> runs so that the tallest
    /// run is as short as possible and, among those, the runs are as even as possible. Returns the
    /// index of the first panel of every column.
    /// </summary>
    public static int[] Split(IReadOnlyList<double> heights, int columns, double rowGap = RowGap)
    {
        int n = heights.Count;
        if (n == 0) return Array.Empty<int>();
        columns = Math.Clamp(columns, 1, n);

        // run[i, j]: height of panels i..j-1 stacked with gaps.
        var prefix = new double[n + 1];
        for (int i = 0; i < n; i++) prefix[i + 1] = prefix[i] + Math.Max(0, heights[i]);
        double Run(int from, int to) => prefix[to] - prefix[from] + (to - from - 1) * rowGap;

        // best[k, j]: panels 0..j-1 in exactly k columns, as (tallest, sum of squares); cut[k, j]: start of the last column.
        var tallest = new double[columns + 1, n + 1];
        var squares = new double[columns + 1, n + 1];
        var cut = new int[columns + 1, n + 1];
        for (int k = 0; k <= columns; k++)
            for (int j = 0; j <= n; j++)
                tallest[k, j] = double.PositiveInfinity;
        tallest[0, 0] = 0;

        for (int k = 1; k <= columns; k++)
        {
            for (int j = k; j <= n; j++)
            {
                for (int i = k - 1; i < j; i++)
                {
                    if (double.IsPositiveInfinity(tallest[k - 1, i])) continue;
                    double h = Run(i, j);
                    double t = Math.Max(tallest[k - 1, i], h), s = squares[k - 1, i] + h * h;
                    if (t < tallest[k, j] - 1e-6 || (Math.Abs(t - tallest[k, j]) <= 1e-6 && s < squares[k, j] - 1e-6))
                    {
                        tallest[k, j] = t;
                        squares[k, j] = s;
                        cut[k, j] = i;
                    }
                }
            }
        }

        var starts = new int[columns];
        for (int k = columns, j = n; k >= 1; k--)
        {
            starts[k - 1] = cut[k, j];
            j = cut[k, j];
        }
        return starts;
    }

    /// <summary>Height of the tallest column of a split.</summary>
    public static double Tallest(IReadOnlyList<double> heights, int[] starts, double rowGap = RowGap)
    {
        double tallest = 0;
        for (int c = 0; c < starts.Length; c++)
        {
            int end = c + 1 < starts.Length ? starts[c + 1] : heights.Count;
            double h = (end - starts[c] - 1) * rowGap;
            for (int i = starts[c]; i < end; i++) h += Math.Max(0, heights[i]);
            tallest = Math.Max(tallest, h);
        }
        return tallest;
    }

    /// <summary>
    /// The number of columns that lets the panels be drawn largest in a window of
    /// <paramref name="width"/> × <paramref name="height"/>, and the scale that goes with it.
    /// <paramref name="current"/> is the number of columns in use: it is kept unless another one is
    /// clearly better, so a line of text that wraps differently doesn't reshuffle the panels.
    /// </summary>
    public static Fit Best(double width, double height, IReadOnlyList<double> heights, double columnWidth, int current = 0)
    {
        if (heights.Count == 0 || !(width > 0) || !(height > 0) || !(columnWidth > 0)) return new Fit(1, 1);

        Fit best = default, kept = default;
        for (int n = 1; n <= heights.Count; n++)
        {
            double scale = ScaleFor(width, height, heights, columnWidth, n);
            if (scale > best.Scale + 1e-9) best = new Fit(n, scale);
            if (n == current) kept = new Fit(n, scale);
        }
        if (kept.Columns > 0 && kept.Scale * KeepColumns >= best.Scale) best = kept;
        return best with { Scale = Math.Max(MinScale, best.Scale) };
    }

    private static double ScaleFor(double width, double height, IReadOnlyList<double> heights, double columnWidth, int columns)
    {
        double h = Tallest(heights, Split(heights, columns)) + 2 * PadY;
        return Math.Min(WidthScale(width, columnWidth, columns), height / h);
    }

    /// <summary>The scale at which <paramref name="columns"/> columns of <paramref name="columnWidth"/> are exactly as wide as the window.</summary>
    private static double WidthScale(double width, double columnWidth, int columns) =>
        width / (columns * columnWidth + (columns - 1) * ColumnGap + 2 * PadX);

    /// <summary>
    /// Width a column gets at a scale: the columns share the width of the window, and are never
    /// narrower than <paramref name="columnWidth"/>.
    /// </summary>
    public static double ColumnAt(double width, double scale, int columns, double columnWidth) =>
        Math.Max(columnWidth, (width / scale - 2 * PadX - (columns - 1) * ColumnGap) / columns);

    /// <summary>
    /// As <see cref="Best"/>, for panels whose height depends on their width (text that wraps in a
    /// narrow column, rows that fold). Where the height of the window is the limit, the columns end
    /// up wider than <paramref name="columnWidth"/>, and the panels may be shorter there than
    /// <see cref="Best"/> assumed: <paramref name="heightsAt"/> measures them at a column width, and
    /// the largest scale at which they really fit is searched for. Used for larger text, where
    /// <paramref name="columnWidth"/> is the narrowest a column may be rather than its designed width.
    /// </summary>
    public static Fit BestMeasured(double width, double height, double columnWidth, Func<double, IReadOnlyList<double>> heightsAt, int current = 0)
    {
        if (!(width > 0) || !(height > 0) || !(columnWidth > 0)) return new Fit(1, 1);
        var heights = heightsAt(columnWidth);
        if (heights.Count == 0) return new Fit(1, 1);

        Fit best = default, kept = default;
        for (int n = 1; n <= heights.Count; n++)
        {
            double byWidth = WidthScale(width, columnWidth, n);
            double scale = ScaleFor(width, height, heights, columnWidth, n);
            // The height is the limit, and this number of columns can still win: look for what really fits.
            if (scale < byWidth - 1e-9 && (byWidth > best.Scale || n == current))
                scale = LargestThatFits(width, height, columnWidth, n, heightsAt, scale, byWidth);
            if (scale > best.Scale + 1e-9) best = new Fit(n, scale);
            if (n == current) kept = new Fit(n, scale);
        }
        if (kept.Columns > 0 && kept.Scale * KeepColumns >= best.Scale) best = kept;
        return best with { Scale = Math.Max(MinScale, best.Scale) };
    }

    /// <summary>The largest scale between <paramref name="fits"/> and <paramref name="tooLarge"/> at which the panels, measured at the width their columns get there, are no taller than the window.</summary>
    private static double LargestThatFits(double width, double height, double columnWidth, int columns, Func<double, IReadOnlyList<double>> heightsAt, double fits, double tooLarge)
    {
        for (int i = 0; i < 8 && tooLarge - fits > fits * 0.004; i++)
        {
            double scale = (fits + tooLarge) / 2;
            var heights = heightsAt(ColumnAt(width, scale, columns, columnWidth));
            if ((Tallest(heights, Split(heights, columns)) + 2 * PadY) * scale <= height + 1e-6) fits = scale;
            else tooLarge = scale;
        }
        return fits;
    }

    /// <summary>
    /// Places the panels of a split in a layout <paramref name="height"/> tall. Every column starts
    /// at the top. Room a column has left is used in this order: the panel that can grow
    /// (<paramref name="flex"/>, the graph) grows to <paramref name="flexUpTo"/>; the panels are
    /// spread apart, by at most <paramref name="maxSpread"/> each; what is still left goes to the
    /// panel that can grow, or stays empty below a column that has none.
    /// </summary>
    public static Slot[] Place(IReadOnlyList<double> heights, int[] starts, double height, int flex = -1,
        double flexUpTo = 0, double rowGap = RowGap, double maxSpread = 4 * RowGap)
    {
        var slots = new Slot[heights.Count];
        for (int c = 0; c < starts.Length; c++)
        {
            int from = starts[c], to = c + 1 < starts.Length ? starts[c + 1] : heights.Count;
            int gaps = to - from - 1;
            double natural = gaps * rowGap;
            for (int i = from; i < to; i++) natural += Math.Max(0, heights[i]);
            double spare = Math.Max(0, height - natural);

            bool hasFlex = flex >= from && flex < to;
            double grow = hasFlex ? Math.Min(spare, Math.Max(0, flexUpTo - Math.Max(0, heights[flex]))) : 0;
            spare -= grow;
            double spread = gaps > 0 ? Math.Min(maxSpread, spare / gaps) : 0;
            spare -= spread * gaps;
            if (hasFlex) grow += spare;

            double y = 0;
            for (int i = from; i < to; i++)
            {
                double h = Math.Max(0, heights[i]) + (hasFlex && i == flex ? grow : 0);
                slots[i] = new Slot(c, y, h);
                y += h + rowGap + spread;
            }
        }
        return slots;
    }
}
