using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AmpTray.Ui;

namespace AmpTray.Avalonia.Controls;

/// <summary>
/// Holds the widget's panels. In the floating widget it stacks them like a StackPanel. With
/// <see cref="Fill"/> on (window and full-screen mode) it lays them out in columns and scales them so
/// they fill whatever room it is given; the arithmetic is <see cref="ColumnFlow"/>.
///
/// The panels are always measured at <see cref="ColumnWidth"/>, the width they have in the widget, so
/// their heights (and with them the layout) do not depend on the size of the window. The scale is a
/// render transform on each panel: one layout pass, nothing to feed back.
/// </summary>
public sealed class FlowPanel : Panel
{
    public static readonly StyledProperty<bool> FillProperty = AvaloniaProperty.Register<FlowPanel, bool>(nameof(Fill));
    public static readonly StyledProperty<double> ColumnWidthProperty = AvaloniaProperty.Register<FlowPanel, double>(nameof(ColumnWidth), ColumnFlow.CompactColumn);
    public static readonly StyledProperty<Vector> ShiftProperty = AvaloniaProperty.Register<FlowPanel, Vector>(nameof(Shift));
    public static readonly StyledProperty<double> ZoomProperty = AvaloniaProperty.Register<FlowPanel, double>(nameof(Zoom), 1.0);
    public static readonly StyledProperty<double> NarrowColumnWidthProperty = AvaloniaProperty.Register<FlowPanel, double>(nameof(NarrowColumnWidth));

    private readonly List<Control> _shown = new();
    private readonly List<double> _heights = new();
    private readonly List<Rect> _lines = new();
    private ColumnFlow.Fit _fit = new(0, 1);
    private Size _measuredFor;
    private double _measuredColumn, _measuredNarrowest, _reference;
    private bool _measuredFit;
    private ScaleTransform? _scale, _zoom;

    static FlowPanel()
    {
        AffectsMeasure<FlowPanel>(FillProperty, ColumnWidthProperty, ZoomProperty, NarrowColumnWidthProperty);
        AffectsArrange<FlowPanel>(ShiftProperty);
    }

    /// <summary>Off: a plain stack. On: columns, scaled to fill the panel.</summary>
    public bool Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    /// <summary>Width of one column before scaling.</summary>
    public double ColumnWidth
    {
        get => GetValue(ColumnWidthProperty);
        set => SetValue(ColumnWidthProperty, value);
    }

    /// <summary>Moves the whole layout by a few pixels (the pixel shift of a window that cannot move itself).</summary>
    public Vector Shift
    {
        get => GetValue(ShiftProperty);
        set => SetValue(ShiftProperty, value);
    }

    /// <summary>
    /// While stacking (the floating widget): draws the panels this much larger or smaller. They are
    /// laid out at their own size in a width divided by the zoom, so the result is that width again.
    /// In the columns, where everything is scaled to fit: below 1, everything is drawn that much
    /// smaller than the largest that fits, and the room that leaves goes to the bars, the graph and
    /// the gaps. Larger than fits there is <see cref="NarrowColumnWidth"/>.
    /// </summary>
    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    private double StackZoom => Zoom > 0 && double.IsFinite(Zoom) ? Zoom : 1;

    /// <summary>
    /// In the columns, for larger text: the narrowest a column may be, when that is less than
    /// <see cref="ColumnWidth"/> (0: no narrower than designed). Everything is scaled to fill the
    /// window, so narrower columns are larger text, at the cost of the bars and the air; the panels
    /// are then measured at the width they really get. Where the height of the window is the limit
    /// the columns stay wider, and the text is as large as it was.
    /// </summary>
    public double NarrowColumnWidth
    {
        get => GetValue(NarrowColumnWidthProperty);
        set => SetValue(NarrowColumnWidthProperty, value);
    }

    private double Narrowest => NarrowColumnWidth > 0 && NarrowColumnWidth < ColumnWidth - 0.5 ? NarrowColumnWidth : 0;

    /// <summary>
    /// How large the last layout in columns drew everything, against the largest that fits with
    /// columns as designed: 1 as designed, below 1 with <see cref="Zoom"/>, above 1 as far as
    /// <see cref="NarrowColumnWidth"/> got.
    /// </summary>
    public double TextGain { get; private set; } = 1;

    /// <summary>
    /// True when the last layout was asked for narrower columns and could not make them as narrow
    /// as that, because the height of the window was the limit.
    /// </summary>
    public bool HeightLimited { get; private set; }

    /// <summary>The panel that takes the room its column has left (the power graph).</summary>
    public Control? Flex { get; set; }

    /// <summary>Columns and scale of the last layout (no columns at scale 1 while stacking).</summary>
    public ColumnFlow.Fit Current => _fit;

    /// <summary>The lines between columns and between the panels of a column, in this panel's coordinates.</summary>
    public IReadOnlyList<Rect> Lines => _lines;

    /// <summary>The layout, and with it <see cref="Lines"/>, changed.</summary>
    public event Action? Arranged;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!Fill)
        {
            double width = 0, height = 0, zoom = StackZoom;
            foreach (var child in Children)
            {
                child.Measure(new Size(availableSize.Width / zoom, double.PositiveInfinity));
                width = Math.Max(width, child.DesiredSize.Width * zoom);
                height += StackHeight(child, zoom);
            }
            return new Size(width, height);
        }

        _measuredFit = false;
        if (Narrowest > 0 && double.IsFinite(availableSize.Width) && double.IsFinite(availableSize.Height) && availableSize.Width > 0 && availableSize.Height > 0)
            MeasureFit(availableSize, Narrowest);
        else
            MeasurePanels();
        // Fills what it is given; in a window that is always a real size.
        double w = double.IsFinite(availableSize.Width) ? availableSize.Width : ColumnWidth + 2 * ColumnFlow.PadX;
        double h = double.IsFinite(availableSize.Height) ? availableSize.Height : ColumnFlow.Tallest(_heights, new[] { 0 }) + 2 * ColumnFlow.PadY;
        return new Size(w, h);
    }

    /// <summary>Height a panel takes in the stack; whole pixels when zoomed, so the next panel starts on one.</summary>
    private static double StackHeight(Control child, double zoom) =>
        zoom == 1 ? child.DesiredSize.Height : Math.Round(child.DesiredSize.Height * zoom);

    private void MeasurePanels()
    {
        _shown.Clear();
        _heights.Clear();
        var constraint = new Size(ColumnWidth, double.PositiveInfinity);
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            child.Measure(constraint);
            _shown.Add(child);
            _heights.Add(child.DesiredSize.Height);
        }
    }

    /// <summary>
    /// The layout for <see cref="NarrowColumnWidth"/>: tries column widths until the largest scale
    /// that fits is found, and leaves the panels measured at the width they will be arranged at.
    /// </summary>
    private void MeasureFit(Size size, double narrowest)
    {
        _shown.Clear();
        foreach (var child in Children)
            if (child.IsVisible) _shown.Add(child);
        double[] HeightsAt(double column)
        {
            var constraint = new Size(column, double.PositiveInfinity);
            var heights = new double[_shown.Count];
            for (int i = 0; i < heights.Length; i++)
            {
                _shown[i].Measure(constraint);
                heights[i] = _shown[i].DesiredSize.Height;
            }
            return heights;
        }

        _heights.Clear();
        if (_shown.Count == 0) return;
        // What fits with columns as designed is the measure of "larger", and the least it may be.
        var designed = ColumnFlow.Best(size.Width, size.Height, HeightsAt(ColumnWidth), ColumnWidth, _fit.Columns);
        var narrow = ColumnFlow.BestMeasured(size.Width, size.Height, narrowest, HeightsAt, _fit.Columns);
        _reference = designed.Scale;
        _measuredNarrowest = narrow.Scale >= designed.Scale ? narrowest : ColumnWidth;
        _fit = narrow.Scale >= designed.Scale ? narrow : designed;
        _measuredColumn = ColumnFlow.ColumnAt(size.Width, _fit.Scale, _fit.Columns, _measuredNarrowest);
        _heights.AddRange(HeightsAt(_measuredColumn));
        _measuredFor = size;
        _measuredFit = true;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        bool hadLines = _lines.Count > 0;
        _lines.Clear();
        if (!Fill)
        {
            if (_fit.Columns != 0)
            {
                // Back from the columns.
                _fit = new ColumnFlow.Fit(0, 1);
                HeightLimited = false;
                TextGain = 1;
                ClipToBounds = false;
            }
            double zoom = StackZoom;
            if (zoom == 1) _zoom = null; // the panels are their own size
            else if (_zoom == null || Math.Abs(_zoom.ScaleX - zoom) > 1e-6) _zoom = new ScaleTransform(zoom, zoom);
            double y = 0;
            foreach (var child in Children)
            {
                child.RenderTransformOrigin = RelativePoint.TopLeft;
                child.RenderTransform = _zoom;
                child.Arrange(new Rect(0, y, finalSize.Width / zoom, child.DesiredSize.Height));
                y += StackHeight(child, zoom);
            }
            if (hadLines) Arranged?.Invoke();
            return finalSize;
        }

        if (_shown.Count == 0) return finalSize;
        // Larger text: the layout was found while measuring, for this very size.
        bool measured = _measuredFit && Math.Abs(_measuredFor.Width - finalSize.Width) < 0.5 && Math.Abs(_measuredFor.Height - finalSize.Height) < 0.5;
        if (!measured)
        {
            _fit = ColumnFlow.Best(finalSize.Width, finalSize.Height, _heights, ColumnWidth, _fit.Columns);
            // Smaller than fits: the same layout, with more room in it.
            double smaller = Math.Min(1, StackZoom);
            if (smaller < 1) _fit = _fit with { Scale = Math.Max(ColumnFlow.MinScale, _fit.Scale * smaller) };
            TextGain = smaller;
            HeightLimited = false;
        }
        double s = _fit.Scale;
        int columns = _fit.Columns;
        if (_scale == null || Math.Abs(_scale.ScaleX - s) > 1e-6) _scale = new ScaleTransform(s, s);
        ClipToBounds = true; // below the smallest scale the layout is cut off

        // The window in the panels' own units. Columns share the width that is left over.
        double innerW = finalSize.Width / s - 2 * ColumnFlow.PadX, innerH = finalSize.Height / s - 2 * ColumnFlow.PadY;
        double column = measured ? _measuredColumn : Math.Max(ColumnWidth, (innerW - (columns - 1) * ColumnFlow.ColumnGap) / columns);
        if (measured)
        {
            TextGain = _reference > 0 ? _fit.Scale / _reference : 1;
            HeightLimited = column > Narrowest + 0.5;
        }
        int[] starts = ColumnFlow.Split(_heights, columns);
        // The graph grows to about three quarters of its width before the other panels move apart.
        var slots = ColumnFlow.Place(_heights, starts, innerH, Flex == null ? -1 : _shown.IndexOf(Flex), flexUpTo: 0.75 * column);
        double line = Math.Max(1, Math.Round(s));

        for (int i = 0; i < _shown.Count; i++)
        {
            var child = _shown[i];
            var slot = slots[i];
            double x = ColumnFlow.PadX + slot.Column * (column + ColumnFlow.ColumnGap), y = ColumnFlow.PadY + slot.Y;
            child.RenderTransformOrigin = RelativePoint.TopLeft;
            child.RenderTransform = _scale;
            child.Arrange(new Rect(Math.Round(x * s + Shift.X), Math.Round(y * s + Shift.Y), column, slot.Height));

            // A line above every panel that has one above it in its column, and one before every column but the first.
            if (i > 0 && slots[i - 1].Column == slot.Column)
            {
                double gapMiddle = (slots[i - 1].Y + slots[i - 1].Height + slot.Y) / 2 + ColumnFlow.PadY;
                _lines.Add(new Rect(Math.Round(x * s + Shift.X), Math.Round(gapMiddle * s + Shift.Y - line / 2), Math.Round(column * s), line));
            }
            else if (slot.Column > 0)
            {
                double gapMiddle = x - ColumnFlow.ColumnGap / 2;
                _lines.Add(new Rect(Math.Round(gapMiddle * s + Shift.X - line / 2), Math.Round(ColumnFlow.PadY * s + Shift.Y), line, Math.Round(innerH * s)));
            }
        }
        Arranged?.Invoke();
        return finalSize;
    }
}

/// <summary>
/// Draws the lines of a <see cref="FlowPanel"/> (an Avalonia panel cannot draw anything but its
/// background itself). Sits behind the panel, in the same place.
/// </summary>
public sealed class FlowLines : Control
{
    public static readonly StyledProperty<IBrush?> BrushProperty = AvaloniaProperty.Register<FlowLines, IBrush?>(nameof(Brush));

    private FlowPanel? _source;

    static FlowLines() => AffectsRender<FlowLines>(BrushProperty);

    public FlowLines() => IsHitTestVisible = false;

    public IBrush? Brush
    {
        get => GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    public FlowPanel? Source
    {
        get => _source;
        set
        {
            if (_source != null) _source.Arranged -= InvalidateVisual;
            _source = value;
            if (_source != null) _source.Arranged += InvalidateVisual;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        if (_source == null || Brush is not IBrush brush) return;
        foreach (var r in _source.Lines) context.FillRectangle(brush, r);
    }
}
