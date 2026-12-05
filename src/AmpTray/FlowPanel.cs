using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AmpTray.Ui;

namespace AmpTray;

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
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(bool), typeof(FlowPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty ColumnWidthProperty = DependencyProperty.Register(nameof(ColumnWidth), typeof(double), typeof(FlowPanel),
        new FrameworkPropertyMetadata(ColumnFlow.CompactColumn, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty SeparatorBrushProperty = DependencyProperty.Register(nameof(SeparatorBrush), typeof(Brush), typeof(FlowPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShiftProperty = DependencyProperty.Register(nameof(Shift), typeof(Vector), typeof(FlowPanel),
        new FrameworkPropertyMetadata(default(Vector), FrameworkPropertyMetadataOptions.AffectsArrange));
    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(nameof(Zoom), typeof(double), typeof(FlowPanel),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private readonly List<UIElement> _shown = new();
    private readonly List<double> _heights = new();
    private List<Rect> _lines = new();
    private ColumnFlow.Fit _fit = new(0, 1);
    private ScaleTransform? _scale, _zoom;

    /// <summary>Off: a plain stack. On: columns, scaled to fill the panel.</summary>
    public bool Fill
    {
        get => (bool)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    /// <summary>Width of one column before scaling.</summary>
    public double ColumnWidth
    {
        get => (double)GetValue(ColumnWidthProperty);
        set => SetValue(ColumnWidthProperty, value);
    }

    /// <summary>Colour of the lines between columns and between the panels of a column.</summary>
    public Brush? SeparatorBrush
    {
        get => (Brush?)GetValue(SeparatorBrushProperty);
        set => SetValue(SeparatorBrushProperty, value);
    }

    /// <summary>Moves the whole layout by a few pixels (the pixel shift of a window that cannot move itself).</summary>
    public Vector Shift
    {
        get => (Vector)GetValue(ShiftProperty);
        set => SetValue(ShiftProperty, value);
    }

    /// <summary>
    /// While stacking (the floating widget): draws the panels this much larger or smaller. They are
    /// laid out at their own size in a width divided by the zoom, so the result is that width again.
    /// Not used in the columns, where everything is scaled to fit anyway.
    /// </summary>
    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    private double StackZoom => Zoom > 0 && !double.IsInfinity(Zoom) ? Zoom : 1;

    /// <summary>Height a panel takes in the stack; whole pixels when zoomed, so the next panel starts on one.</summary>
    private static double StackHeight(UIElement child, double zoom) =>
        zoom == 1 ? child.DesiredSize.Height : Math.Round(child.DesiredSize.Height * zoom);

    /// <summary>The panel that takes the room its column has left (the power graph).</summary>
    public UIElement? Flex { get; set; }

    /// <summary>Columns and scale of the last layout (no columns at scale 1 while stacking).</summary>
    public ColumnFlow.Fit Current => _fit;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!Fill)
        {
            double width = 0, height = 0, zoom = StackZoom;
            foreach (UIElement child in InternalChildren)
            {
                child.Measure(new Size(availableSize.Width / zoom, double.PositiveInfinity));
                width = Math.Max(width, child.DesiredSize.Width * zoom);
                height += StackHeight(child, zoom);
            }
            return new Size(width, height);
        }

        _shown.Clear();
        _heights.Clear();
        var constraint = new Size(ColumnWidth, double.PositiveInfinity);
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility != Visibility.Visible) continue;
            child.Measure(constraint);
            _shown.Add(child);
            _heights.Add(child.DesiredSize.Height);
        }
        // Fills what it is given; in a window that is always a real size.
        double w = double.IsInfinity(availableSize.Width) ? ColumnWidth + 2 * ColumnFlow.PadX : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? ColumnFlow.Tallest(_heights, new[] { 0 }) + 2 * ColumnFlow.PadY : availableSize.Height;
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var lines = new List<Rect>();
        if (!Fill)
        {
            if (_fit.Columns != 0)
            {
                // Back from the columns.
                _fit = new ColumnFlow.Fit(0, 1);
                ClipToBounds = false;
            }
            double zoom = StackZoom;
            if (zoom == 1)
            {
                _zoom = null; // the panels are their own size
            }
            else if (_zoom == null || Math.Abs(_zoom.ScaleX - zoom) > 1e-6)
            {
                _zoom = new ScaleTransform(zoom, zoom);
                _zoom.Freeze();
            }
            double top = 0;
            foreach (UIElement child in InternalChildren)
            {
                Transform wanted = _zoom ?? Transform.Identity;
                if (!ReferenceEquals(child.RenderTransform, wanted)) child.RenderTransform = wanted;
                child.Arrange(new Rect(0, top, finalSize.Width / zoom, child.DesiredSize.Height));
                top += StackHeight(child, zoom);
            }
            SetLines(lines);
            return finalSize;
        }

        if (_shown.Count == 0)
        {
            SetLines(lines);
            return finalSize;
        }
        _fit = ColumnFlow.Best(finalSize.Width, finalSize.Height, _heights, ColumnWidth, _fit.Columns);
        double s = _fit.Scale;
        int columns = _fit.Columns;
        if (_scale == null || Math.Abs(_scale.ScaleX - s) > 1e-6)
        {
            _scale = new ScaleTransform(s, s);
            _scale.Freeze();
        }
        ClipToBounds = true; // below the smallest scale the layout is cut off

        // The window in the panels' own units. Columns share the width that is left over.
        double innerW = finalSize.Width / s - 2 * ColumnFlow.PadX, innerH = finalSize.Height / s - 2 * ColumnFlow.PadY;
        double column = Math.Max(ColumnWidth, (innerW - (columns - 1) * ColumnFlow.ColumnGap) / columns);
        int[] starts = ColumnFlow.Split(_heights, columns);
        // The graph grows to about three quarters of its width before the other panels move apart.
        var slots = ColumnFlow.Place(_heights, starts, innerH, Flex == null ? -1 : _shown.IndexOf(Flex), flexUpTo: 0.75 * column);
        double line = Math.Max(1, Math.Round(s));

        for (int i = 0; i < _shown.Count; i++)
        {
            var child = _shown[i];
            var slot = slots[i];
            double x = ColumnFlow.PadX + slot.Column * (column + ColumnFlow.ColumnGap), y = ColumnFlow.PadY + slot.Y;
            child.RenderTransform = _scale; // around the panel's top-left corner, the default origin
            child.Arrange(new Rect(Math.Round(x * s + Shift.X), Math.Round(y * s + Shift.Y), column, slot.Height));

            // A line above every panel that has one above it in its column, and one before every column but the first.
            if (i > 0 && slots[i - 1].Column == slot.Column)
            {
                double gapMiddle = (slots[i - 1].Y + slots[i - 1].Height + slot.Y) / 2 + ColumnFlow.PadY;
                lines.Add(new Rect(Math.Round(x * s + Shift.X), Math.Round(gapMiddle * s + Shift.Y - line / 2), Math.Round(column * s), line));
            }
            else if (slot.Column > 0)
            {
                double gapMiddle = x - ColumnFlow.ColumnGap / 2;
                lines.Add(new Rect(Math.Round(gapMiddle * s + Shift.X - line / 2), Math.Round(ColumnFlow.PadY * s + Shift.Y), line, Math.Max(0, Math.Round(innerH * s))));
            }
        }
        SetLines(lines);
        return finalSize;
    }

    /// <summary>Redraws only when the lines moved: the readings change every second, the layout hardly ever.</summary>
    private void SetLines(List<Rect> lines)
    {
        bool same = lines.Count == _lines.Count;
        for (int i = 0; same && i < lines.Count; i++) same = lines[i] == _lines[i];
        if (same) return;
        _lines = lines;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (SeparatorBrush is not Brush brush) return;
        foreach (var r in _lines) dc.DrawRectangle(brush, null, r);
    }
}
