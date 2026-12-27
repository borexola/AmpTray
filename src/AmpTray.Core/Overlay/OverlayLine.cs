using System.Collections.Generic;
using System.Linq;

namespace AmpTray.Overlay;

// In a file of their own: the overlay program (AmpTray.Overlay.exe) compiles this file in, without the rest of Core.

/// <summary>A run of overlay text in one colour (RRGGBB); "" leaves the overlay's own colour.</summary>
public readonly record struct OverlaySegment(string Text, string Colour = "");

/// <summary>One line of the overlay: its runs of text, and its size in percent of the normal one.</summary>
public sealed class OverlayLine
{
    public List<OverlaySegment> Segments { get; } = new();
    public int SizePercent { get; init; } = 100;

    public OverlayLine Add(string text, string colour = "")
    {
        Segments.Add(new OverlaySegment(text, colour));
        return this;
    }

    /// <summary>The line without colours or size.</summary>
    public string PlainText => string.Concat(Segments.Select(s => s.Text));
}
