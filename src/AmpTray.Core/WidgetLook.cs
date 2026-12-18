using System;

namespace AmpTray;

/// <summary>
/// How one card's floating widget looks: its panels, top bar, text size, opacity and window behaviour. Card 1's are the
/// settings' own properties (<see cref="Settings"/> implements this); every other card stores a <see cref="WidgetLook"/>.
/// The layout (compact or expanded) and the position are kept beside it, as before.
/// </summary>
public interface IWidgetLook
{
    bool ShowWires { get; set; }
    bool ShowTemps { get; set; }
    bool ShowGraph { get; set; }
    bool ShowFaults { get; set; }
    bool ShowGpu { get; set; }
    /// <summary>Top bar: GPU (and memory) temperature.</summary>
    bool ShowGpuTemp { get; set; }
    /// <summary>0.7 .. 1.5: the floating widget, all of it, is drawn this much larger or smaller.</summary>
    double TextScale { get; set; }
    /// <summary>0.05 .. 1.0</summary>
    double Opacity { get; set; }
    bool OpaqueOnHover { get; set; }
    bool Topmost { get; set; }
    bool PixelShift { get; set; }
    bool DimWhenIdle { get; set; }
    int GraphWindowSeconds { get; set; }
}

/// <summary>The look of a card besides card 1. The defaults are the settings' defaults.</summary>
public sealed class WidgetLook : IWidgetLook
{
    public bool ShowWires { get; set; } = true;
    public bool ShowTemps { get; set; } = true;
    public bool ShowGraph { get; set; } = true;
    public bool ShowFaults { get; set; } = true;
    public bool ShowGpu { get; set; } = true;
    public bool ShowGpuTemp { get; set; } = true;
    public double TextScale { get; set; } = 1.0;
    public double Opacity { get; set; } = 1.0;
    public bool OpaqueOnHover { get; set; } = true;
    public bool Topmost { get; set; } = true;
    public bool PixelShift { get; set; } = true;
    public bool DimWhenIdle { get; set; }
    public int GraphWindowSeconds { get; set; } = 300;

    /// <summary>A look of its own with the values of <paramref name="source"/> (card 1's settings, or another card's look).</summary>
    public static WidgetLook From(IWidgetLook source)
    {
        var look = new WidgetLook();
        Copy(source, look);
        return look;
    }

    /// <summary>Gives <paramref name="to"/> every choice of <paramref name="from"/>. The layout and the position are not part of a look.</summary>
    public static void Copy(IWidgetLook from, IWidgetLook to)
    {
        if (ReferenceEquals(from, to)) return;
        to.ShowWires = from.ShowWires;
        to.ShowTemps = from.ShowTemps;
        to.ShowGraph = from.ShowGraph;
        to.ShowFaults = from.ShowFaults;
        to.ShowGpu = from.ShowGpu;
        to.ShowGpuTemp = from.ShowGpuTemp;
        to.TextScale = from.TextScale;
        to.Opacity = from.Opacity;
        to.OpaqueOnHover = from.OpaqueOnHover;
        to.Topmost = from.Topmost;
        to.PixelShift = from.PixelShift;
        to.DimWhenIdle = from.DimWhenIdle;
        to.GraphWindowSeconds = from.GraphWindowSeconds;
    }

    public static bool Same(IWidgetLook a, IWidgetLook b) =>
        a.ShowWires == b.ShowWires && a.ShowTemps == b.ShowTemps && a.ShowGraph == b.ShowGraph && a.ShowFaults == b.ShowFaults
        && a.ShowGpu == b.ShowGpu && a.ShowGpuTemp == b.ShowGpuTemp && a.TextScale == b.TextScale && a.Opacity == b.Opacity
        && a.OpaqueOnHover == b.OpaqueOnHover && a.Topmost == b.Topmost && a.PixelShift == b.PixelShift
        && a.DimWhenIdle == b.DimWhenIdle && a.GraphWindowSeconds == b.GraphWindowSeconds;

    /// <summary>Brings a loaded (possibly hand-edited) look into the ranges the widget can draw, the same ones as card 1's.</summary>
    public static WidgetLook Normalize(WidgetLook look)
    {
        look.GraphWindowSeconds = Math.Clamp(look.GraphWindowSeconds, 30, (int)PowerHistory.MaxAge.TotalSeconds);
        look.Opacity = double.IsFinite(look.Opacity) ? Math.Clamp(look.Opacity, Settings.MinOpacity, 1.0) : 1.0;
        look.TextScale = double.IsFinite(look.TextScale) ? Math.Clamp(look.TextScale, Settings.MinTextScale, Settings.MaxTextScale) : 1.0;
        return look;
    }

    public WidgetLook Clone() => From(this);
}
