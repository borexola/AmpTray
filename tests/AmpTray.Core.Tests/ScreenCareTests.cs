using System;
using System.Collections.Generic;
using System.Linq;
using AmpTray.Ui;
using Xunit;

namespace AmpTray.Tests;

public class ScreenCareTests
{
    [Fact]
    public void Orbit_visits_every_cell_once_per_lap()
    {
        var seen = new HashSet<(int, int)>();
        for (int i = 0; i < PixelOrbit.Cells; i++)
        {
            var (dx, dy) = PixelOrbit.OffsetAt(i);
            Assert.InRange(dx, -PixelOrbit.Size / 2, PixelOrbit.Size / 2 - 1);
            Assert.InRange(dy, -PixelOrbit.Size / 2, PixelOrbit.Size / 2 - 1);
            Assert.True(seen.Add((dx, dy)), $"step {i} repeats ({dx}, {dy})");
        }
        Assert.Equal(PixelOrbit.Cells, seen.Count);
    }

    [Fact]
    public void Orbit_only_ever_moves_one_unit_and_closes_on_itself()
    {
        // One step past the lap as well: the last cell has to be next to the first.
        for (int i = 0; i < PixelOrbit.Cells; i++)
        {
            var a = PixelOrbit.OffsetAt(i);
            var b = PixelOrbit.OffsetAt(i + 1);
            Assert.Equal(1, Math.Abs(a.Dx - b.Dx) + Math.Abs(a.Dy - b.Dy));
        }
    }

    [Fact]
    public void Orbit_repeats_every_lap_and_takes_any_step_number()
    {
        Assert.Equal(PixelOrbit.OffsetAt(5), PixelOrbit.OffsetAt(5 + PixelOrbit.Cells));
        Assert.Equal(PixelOrbit.OffsetAt(PixelOrbit.Cells - 1), PixelOrbit.OffsetAt(-1));
        Assert.Equal(PixelOrbit.OffsetAt(3), PixelOrbit.OffsetAt(3 + 1000L * PixelOrbit.Cells));
    }

    [Fact]
    public void Orbit_step_follows_the_clock()
    {
        var t = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
        long step = PixelOrbit.StepAt(t);
        Assert.Equal(step, PixelOrbit.StepAt(t.AddSeconds(PixelOrbit.StepSeconds - 1)));
        Assert.Equal(step + 1, PixelOrbit.StepAt(t.AddSeconds(PixelOrbit.StepSeconds)));
        // A day of steps is a whole number of laps plus a remainder, so restarts don't all begin on the same cell.
        Assert.Equal(step + 86400 / PixelOrbit.StepSeconds, PixelOrbit.StepAt(t.AddDays(1)));
    }

    private static readonly long Delay = (long)IdleDimmer.Delay.TotalMilliseconds;

    [Fact]
    public void Dims_only_after_the_quiet_time()
    {
        var d = new IdleDimmer();
        Assert.False(d.Update(1000, enabled: true, busy: false));
        Assert.False(d.Update(1000 + Delay - 1, enabled: true, busy: false));
        Assert.True(d.Update(1000 + Delay, enabled: true, busy: false));
        Assert.True(d.Update(1000 + Delay * 10, enabled: true, busy: false));
    }

    [Fact]
    public void Anything_busy_lights_it_up_and_restarts_the_wait()
    {
        var d = new IdleDimmer();
        d.Update(0, true, false);
        Assert.True(d.Update(Delay, true, false));
        Assert.False(d.Update(Delay + 1, true, busy: true));            // hover, warning, alert
        Assert.False(d.Update(Delay + 2, true, false));                 // the wait starts over
        Assert.False(d.Update(Delay * 2 + 1, true, false));
        Assert.True(d.Update(Delay * 2 + 2, true, false));
    }

    [Fact]
    public void Never_dims_while_switched_off_and_reset_restarts_the_wait()
    {
        var d = new IdleDimmer();
        Assert.False(d.Update(0, enabled: false, busy: false));
        Assert.False(d.Update(Delay * 5, enabled: false, busy: false));
        Assert.False(d.Update(Delay * 5 + 1, enabled: true, busy: false)); // switching it on doesn't count the time before
        Assert.True(d.Update(Delay * 6 + 1, true, false));

        d.Reset();
        Assert.False(d.Update(Delay * 6 + 2, true, false));
        Assert.True(d.Update(Delay * 7 + 2, true, false));
    }

    [Fact]
    public void Screen_care_defaults()
    {
        var s = new Settings();
        Assert.True(s.PixelShift);    // invisible and harmless on any panel
        Assert.False(s.DimWhenIdle);  // changes the look, so the user turns it on
    }

    [Fact]
    public void Oled_preset_is_black_with_a_restrained_foreground()
    {
        var oled = ThemePresets.Presets["OLED"];
        Assert.Equal(ThemePalette.Black, ThemePalette.Parse(oled.Background, ThemePalette.White));
        Assert.True(ThemePalette.IsDark(oled));

        // Every static colour gives off clearly less light than the default theme's.
        var graphite = ThemePresets.Presets["Graphite"];
        static double Light(string hex)
        {
            var c = ThemePalette.Parse(hex, ThemePalette.White);
            static double Lin(byte v) => Math.Pow(v / 255.0, 2.2);
            return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
        }
        Assert.True(Light(oled.Text) < 0.6 * Light(graphite.Text));
        Assert.True(Light(oled.Accent) < 0.6 * Light(graphite.Accent));
        Assert.True(Light(oled.Graph) < 0.6 * Light(graphite.Graph));
        Assert.Contains("OLED", ThemePresets.Names.ToList());
    }
}
