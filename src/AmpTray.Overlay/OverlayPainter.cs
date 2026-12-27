using System;
using System.Collections.Generic;
using System.Globalization;
using AmpTray.Overlay;
using static AmpTray.OverlayApp.Native;

namespace AmpTray.OverlayApp;

/// <summary>
/// Draws the lines: white unless a run has its own colour, with a dark outline so the text reads on any picture.
/// The letters are drawn as shapes (GDI+), anti-aliased, into a picture with transparency that Windows then shows as
/// the window (UpdateLayeredWindow). Measures are for 100 % scaling and grow with the monitor's.
/// </summary>
internal sealed unsafe class OverlayPainter : IDisposable
{
    private const double FontSize = 16, Outline = 3, Pad = 3, LineGap = 1;
    /// <summary>The outline: black, a little see-through.</summary>
    private const uint Edge = 0xE0000000;
    private const uint White = 0xFFFFFFFF;

    private UIntPtr _token;
    private IntPtr _family, _format, _measureBitmap, _measure;
    private int _style;
    private double _lineSpacing = 1.33; // of the font size
    private bool _ready, _failed;

    public IReadOnlyList<OverlayLine> Lines { get; set; } = Array.Empty<OverlayLine>();

    /// <summary>One run of text with its place, ready to be drawn.</summary>
    private readonly record struct Run(string Text, float X, float Y, float Size, uint Colour);

    private bool Ready()
    {
        if (_ready || _failed) return _ready;
        _failed = true;
        // No picture codecs: only letters are drawn, and nothing more is to be loaded than that takes.
        var input = new GdiplusStartupInput { Version = 1, SuppressExternalCodecs = 1 };
        UIntPtr token;
        if (GdiplusStartup(&token, &input, null) != 0) return false;
        _token = token;

        // Segoe UI Semibold, as the widget's readings; older systems name the weight differently.
        IntPtr family = IntPtr.Zero;
        _style = FontStyleRegular;
        fixed (char* semibold = "Segoe UI Semibold", regular = "Segoe UI")
        {
            if (GdipCreateFontFamilyFromName(semibold, IntPtr.Zero, &family) != 0 || family == IntPtr.Zero)
            {
                _style = FontStyleBold;
                if (GdipCreateFontFamilyFromName(regular, IntPtr.Zero, &family) != 0 || family == IntPtr.Zero)
                {
                    if (GdipGetGenericFontFamilySansSerif(&family) != 0 || family == IntPtr.Zero) return false;
                }
            }
        }
        _family = family;
        ushort em = 0, spacing = 0;
        if (GdipGetEmHeight(family, _style, &em) == 0 && GdipGetLineSpacing(family, _style, &spacing) == 0 && em > 0 && spacing > 0)
            _lineSpacing = (double)spacing / em;

        // The letters exactly as wide as the font says, spaces at the end counted, nothing wrapped or cut.
        IntPtr generic = IntPtr.Zero, format = IntPtr.Zero;
        if (GdipStringFormatGetGenericTypographic(&generic) != 0 || GdipCloneStringFormat(generic, &format) != 0) return false;
        GdipSetStringFormatFlags(format, StringFormatFlagsMeasureTrailingSpaces | StringFormatFlagsNoWrap | StringFormatFlagsNoClip);
        _format = format;

        IntPtr bitmap = IntPtr.Zero, graphics = IntPtr.Zero;
        if (GdipCreateBitmapFromScan0(1, 1, 0, PixelFormat32bppPARGB, null, &bitmap) != 0) return false;
        _measureBitmap = bitmap;
        if (GdipGetImageGraphicsContext(bitmap, &graphics) != 0) return false;
        GdipSetTextRenderingHint(graphics, TextRenderingHintAntiAlias);
        _measure = graphics;

        _failed = false;
        return _ready = true;
    }

    private static uint Fill(string rrggbb) =>
        rrggbb.Length == 6 && uint.TryParse(rrggbb, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint c) ? 0xFF000000 | c : White;

    private float Width(string text, float size)
    {
        IntPtr font = IntPtr.Zero;
        if (GdipCreateFont(_family, size, _style, UnitPixel, &font) != 0) return 0;
        try
        {
            var layout = new RectF();
            RectF bounds;
            fixed (char* t = text)
                return GdipMeasureString(_measure, t, text.Length, font, &layout, _format, &bounds, null, null) == 0 ? bounds.W : 0;
        }
        finally { GdipDeleteFont(font); }
    }

    /// <summary>The runs with the place of each, and the size of everything in pixels.</summary>
    private (int W, int H) Layout(double scale, List<Run> runs)
    {
        double pad = Pad * scale, gap = LineGap * scale;
        double y = pad, width = 0;
        foreach (var line in Lines)
        {
            double size = FontSize * scale * Math.Clamp(line.SizePercent, 25, 400) / 100.0;
            double x = pad, height = 0;
            foreach (var run in line.Segments)
            {
                if (run.Text.Length == 0) continue;
                runs.Add(new Run(run.Text, (float)x, (float)y, (float)size, Fill(run.Colour)));
                x += Width(run.Text, (float)size);
                height = Math.Max(height, size * _lineSpacing);
            }
            if (height == 0) height = FontSize * scale * 1.33; // an empty line still takes its room
            width = Math.Max(width, x);
            y += height + gap;
        }
        return Lines.Count == 0 ? (0, 0) : ((int)Math.Ceiling(width + pad), (int)Math.Ceiling(y - gap + pad));
    }

    /// <summary>Draws the lines for a monitor's scaling and makes that the window's picture, at the given place. False when it could not.</summary>
    public bool Present(IntPtr hwnd, int x, int y, double scale)
    {
        if (!Ready()) return false;
        var runs = new List<Run>();
        var (w, h) = Layout(scale, runs);
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return false;

        var header = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        void* bits = null;
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        IntPtr dib = CreateDIBSection(dc, &header, 0, &bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == null)
        {
            DeleteDC(dc);
            return false;
        }
        IntPtr old = SelectObject(dc, dib);
        try
        {
            new Span<byte>(bits, w * h * 4).Clear();
            if (!Paint(bits, w, h, runs, (float)(Outline * scale))) return false;
            var at = new POINT { X = x, Y = y };
            var size = new SIZE { W = w, H = h };
            var from = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0 /* AC_SRC_OVER */, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
            return UpdateLayeredWindow(hwnd, IntPtr.Zero, &at, &size, dc, &from, 0, &blend, ULW_ALPHA) != 0;
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    private bool Paint(void* bits, int w, int h, List<Run> runs, float outline)
    {
        IntPtr bitmap = IntPtr.Zero, graphics = IntPtr.Zero, pen = IntPtr.Zero;
        var shapes = new List<(IntPtr Path, uint Colour)>();
        try
        {
            if (GdipCreateBitmapFromScan0(w, h, w * 4, PixelFormat32bppPARGB, bits, &bitmap) != 0) return false;
            if (GdipGetImageGraphicsContext(bitmap, &graphics) != 0) return false;
            GdipSetSmoothingMode(graphics, SmoothingModeAntiAlias);
            GdipSetPixelOffsetMode(graphics, PixelOffsetModeHalf);
            if (GdipCreatePen1(Edge, outline, UnitPixel, &pen) != 0) return false;
            GdipSetPenLineJoin(pen, LineJoinRound);

            foreach (var run in runs)
            {
                IntPtr path = IntPtr.Zero;
                if (GdipCreatePath(FillModeWinding, &path) != 0) return false;
                shapes.Add((path, run.Colour));
                var layout = new RectF { X = run.X, Y = run.Y };
                fixed (char* t = run.Text)
                    if (GdipAddPathString(path, t, run.Text.Length, _family, _style, run.Size, &layout, _format) != 0) return false;
            }
            // Every outline first, then every fill: the outline of one run must not cover the next run's letters.
            foreach (var (path, _) in shapes) GdipDrawPath(graphics, pen, path);
            foreach (var (path, colour) in shapes)
            {
                IntPtr brush = IntPtr.Zero;
                if (GdipCreateSolidFill(colour, &brush) != 0) return false;
                GdipFillPath(graphics, brush, path);
                GdipDeleteBrush(brush);
            }
            return true;
        }
        finally
        {
            foreach (var (path, _) in shapes) GdipDeletePath(path);
            if (pen != IntPtr.Zero) GdipDeletePen(pen);
            if (graphics != IntPtr.Zero) GdipDeleteGraphics(graphics);
            if (bitmap != IntPtr.Zero) GdipDisposeImage(bitmap);
        }
    }

    public void Dispose()
    {
        // The process ends right after: what GDI+ holds goes with it.
    }
}
