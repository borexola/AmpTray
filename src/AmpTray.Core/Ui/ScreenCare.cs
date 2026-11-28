using System;

namespace AmpTray.Ui;

/// <summary>
/// The path of the pixel shift. A widget that sits at one spot for days lights the same pixels the
/// whole time, which an OLED panel shows as burn-in; walking it around a small square spreads that
/// wear, so thin static shapes (text, dots, the 6 px bars) leave a faint smear instead of an edge.
/// The path is a closed loop over a <see cref="Size"/> × <see cref="Size"/> grid that visits every
/// cell once per lap and only ever moves to a neighbouring cell, so each position gets the same share
/// of the time and no step is larger than one unit. The position comes from the wall clock, so a
/// widget that is restarted every day doesn't spend its first minutes on the same cells each time.
/// </summary>
public static class PixelOrbit
{
    /// <summary>Cells per side. Even on purpose: a square with an odd number of cells has no closed loop through all of them.</summary>
    public const int Size = 8;
    public const int Cells = Size * Size;

    /// <summary>How long the widget stays on one cell; a lap takes <see cref="Cells"/> times this.</summary>
    public const int StepSeconds = 60;

    /// <summary>The step the clock is on.</summary>
    public static long StepAt(DateTime utc) => (long)Math.Floor((utc - DateTime.UnixEpoch).TotalSeconds / StepSeconds);

    /// <summary>
    /// Offset of a step from the widget's own position, in units of one step (−<see cref="Size"/>/2 to
    /// <see cref="Size"/>/2 − 1 on each axis). The loop runs along the top row, snakes down through
    /// columns 1 and up, and returns up column 0.
    /// </summary>
    public static (int Dx, int Dy) OffsetAt(long step)
    {
        int i = (int)(((step % Cells) + Cells) % Cells);
        int col, row;
        if (i < Size)
        {
            col = i;
            row = 0;
        }
        else if (i <= Cells - Size)
        {
            int k = i - Size;
            row = 1 + k / (Size - 1);
            int j = k % (Size - 1);
            col = row % 2 == 1 ? Size - 1 - j : 1 + j;
        }
        else
        {
            col = 0;
            row = Cells - i;
        }
        return (col - Size / 2, row - Size / 2);
    }
}

/// <summary>
/// Decides when the widget may dim: after <see cref="Delay"/> in which nothing needed the user's eye
/// (no hover, no warning, no alert, no pending shutdown). Anything of that kind lights it up again at
/// once and restarts the wait.
/// </summary>
public sealed class IdleDimmer
{
    public static readonly TimeSpan Delay = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Opacity of the dimmed content over the panel. The blend happens on gamma-encoded values, so
    /// on a dark theme half the opacity is roughly a quarter of the light.
    /// </summary>
    public const double DimOpacity = 0.5;

    private long? _quietSinceMs;

    /// <summary>
    /// True when the widget should be dimmed now. <paramref name="nowMs"/> is a monotonic clock;
    /// <paramref name="busy"/> is anything that should keep the widget lit.
    /// </summary>
    public bool Update(long nowMs, bool enabled, bool busy)
    {
        if (!enabled || busy)
        {
            _quietSinceMs = null;
            return false;
        }
        _quietSinceMs ??= nowMs;
        return nowMs - _quietSinceMs.Value >= (long)Delay.TotalMilliseconds;
    }

    /// <summary>Restarts the wait (a setting changed, the device came or went).</summary>
    public void Reset() => _quietSinceMs = null;
}
