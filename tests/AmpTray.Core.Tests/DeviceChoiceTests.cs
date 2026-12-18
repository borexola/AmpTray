using System;
using System.Collections.Generic;
using System.Linq;
using AmpTray.Device;
using AmpTray.Platform;
using Xunit;

namespace AmpTray.Tests;

public class DeviceChoiceTests
{
    private static readonly UsbSerialPort[] ThreeMeters =
    {
        new("/dev/ttyACM1", "B"),
        new("/dev/ttyACM0", "A"),
        new("/dev/ttyACM2", ""),
    };

    [Fact]
    public void Without_a_choice_every_unclaimed_meter_is_tried_in_port_order()
    {
        Assert.Equal(new[] { "/dev/ttyACM0", "/dev/ttyACM2" },
                     WireViewReader.Pick(ThreeMeters, "", s => s == "B").Select(p => p.Port));
        Assert.Equal(new[] { "/dev/ttyACM0", "/dev/ttyACM1", "/dev/ttyACM2" },
                     WireViewReader.Pick(ThreeMeters, null, null).Select(p => p.Port));
    }

    [Fact]
    public void A_chosen_meter_is_the_only_one_tried()
    {
        Assert.Equal(new[] { new UsbSerialPort("/dev/ttyACM1", "B") }, WireViewReader.Pick(ThreeMeters, "b", null));
        Assert.Empty(WireViewReader.Pick(ThreeMeters, "gone", null));
        Assert.DoesNotContain(WireViewReader.Pick(ThreeMeters, "A", s => true), p => p.Serial.Length == 0);
    }

    [Fact]
    public void A_connected_meter_fits_only_while_it_is_still_the_right_one()
    {
        Assert.True(DevicePoller.Fits("abc", "ABC", null));
        Assert.False(DevicePoller.Fits("abc", "xyz", null));
        Assert.False(DevicePoller.Fits("", "xyz", null));
        Assert.False(DevicePoller.Fits("B", "", s => s == "B"));
        Assert.True(DevicePoller.Fits("A", "", s => s == "B"));
        Assert.True(DevicePoller.Fits("", "", s => true));
    }

    [Fact]
    public void A_port_listed_with_two_serials_gets_none()
    {
        var present = new HashSet<string>(new[] { "COM3", "COM4" }, StringComparer.OrdinalIgnoreCase);
        var merged = WireViewReader.Merge(new[]
        {
            new UsbSerialPort("COM4", "LIVE"),
            new UsbSerialPort("com4", "STALE"),
            new UsbSerialPort("COM3", "A"),
            new UsbSerialPort("COM3", "a"),
            new UsbSerialPort("COM5", "GONE"),
        }, present);
        Assert.Equal(new[] { new UsbSerialPort("COM3", "A"), new UsbSerialPort("COM4", "") }, merged);
    }
}
