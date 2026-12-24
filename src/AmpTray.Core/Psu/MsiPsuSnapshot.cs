using System;
using System.Collections.Generic;

namespace AmpTray.Psu;

/// <summary>
/// One Ai1300TS PSU-side telemetry sample. Rail voltages and the internal PSU temperature
/// are not individual pin voltages or GPU connector temperatures.
/// </summary>
public sealed class MsiPsuSnapshot
{
    public DateTime Timestamp { get; }
    public IReadOnlyList<double> Connector1Amps { get; }
    public IReadOnlyList<double> Connector2Amps { get; }
    public double Current12A { get; }
    public double Current5A { get; }
    public double Current3V3A { get; }
    public double OutputPowerW { get; }
    public double EfficiencyPercent { get; }
    public double TemperatureC { get; }
    public double FanRpm { get; }
    public double Voltage12V { get; }
    public double Voltage5V { get; }
    public double Voltage3V3 { get; }

    internal MsiPsuSnapshot(DateTime timestamp, ReadOnlySpan<double> values)
    {
        Timestamp = timestamp;
        Current12A = values[0];
        Current5A = values[1];
        Current3V3A = values[2];
        // Copy and wrap: neither the input buffer nor a cast of the public collection
        // can mutate a published sample.
        Connector1Amps = Array.AsReadOnly(values.Slice(3, 6).ToArray());
        Connector2Amps = Array.AsReadOnly(values.Slice(9, 6).ToArray());
        OutputPowerW = values[15];
        EfficiencyPercent = values[16];
        TemperatureC = values[17];
        FanRpm = values[18];
        Voltage12V = values[19];
        Voltage5V = values[20];
        Voltage3V3 = values[21];
    }
}
