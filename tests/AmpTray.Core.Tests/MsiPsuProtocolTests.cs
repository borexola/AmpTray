using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using AmpTray.Psu;
using Xunit;

namespace AmpTray.Tests;

public sealed class MsiPsuProtocolTests
{
    // Real, public Ai1300TS E0 report, not a synthetic "hardware validation":
    // https://github.com/mortan/PinGuard/blob/276da3611c9655ac0b1b4c813599c4559d7f0b32/tests/fixtures/e0_ai1300ts_320w.bin
    // Upstream measured results: docs/plan-data-sources.md section 6.1.
    // Copyright (c) 2026 mortan; MIT notice retained in MsiPsuFixtureLicense.txt.
    // This telemetry-only report contains no unit serial or host identity.
    private const string CapturedE0 =
        "51e05cf06ce035e027e025e025e027e026e027e000e000e000e000e000e000e0" +
        "a008e4ea2200001006d384caa9c9000000000000000000000000000000000000";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturedLoadedReportDecodesInBothTransportRepresentations(bool withReportId)
    {
        byte[] report = Captured();
        if (withReportId)
        {
            byte[] wrapped = new byte[65];
            report.CopyTo(wrapped, 1);
            report = wrapped;
        }

        DateTime before = DateTime.Now;
        Assert.True(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.InRange(sample.Timestamp, before, DateTime.Now);
        Assert.Equal(DateTimeKind.Local, sample.Timestamp.Kind);
        Assert.Equal(new[] { 2.4375, 2.3125, 2.3125, 2.4375, 2.375, 2.4375 }, sample.Connector1Amps);
        Assert.Equal(new double[6], sample.Connector2Amps);
        Assert.Equal(23, sample.Current12A);
        Assert.Equal(6.75, sample.Current5A);
        Assert.Equal(3.3125, sample.Current3V3A);
        Assert.Equal(320, sample.OutputPowerW);
        Assert.Equal(92.5, sample.EfficiencyPercent);
        Assert.Equal(34, sample.TemperatureC);
        Assert.Equal(0, sample.FanRpm);
        Assert.Equal(12.09375, sample.Voltage12V);
        Assert.Equal(5.03125, sample.Voltage5V);
        Assert.Equal(3.3203125, sample.Voltage3V3);
    }

    [Fact]
    public void SnapshotOwnsItsDataAndExposesOnlyReadOnlyCollections()
    {
        byte[] report = Captured();
        Assert.True(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Array.Clear(report);
        Assert.Equal(2.4375, sample.Connector1Amps[0]);
        var list = Assert.IsAssignableFrom<IList<double>>(sample.Connector1Amps);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list[0] = 99);
        Assert.Throws<NotSupportedException>(() => list.Add(99));
        var second = Assert.IsAssignableFrom<IList<double>>(sample.Connector2Amps);
        Assert.Throws<NotSupportedException>(() => second[0] = 99);
        Assert.Equal(320, sample.OutputPowerW);
    }

    [Fact]
    public void EveryOtherLengthIsRejectedWithoutPaddingOrPartialDecoding()
    {
        for (int length = 0; length <= 128; length++)
        {
            if (length == 64)
                continue;
            byte[] report = new byte[length];
            Captured().AsSpan(0, Math.Min(length, 64)).CopyTo(report);
            Assert.False(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
            Assert.Null(sample);
        }
    }

    [Theory]
    [InlineData(0xFA, 0x51)] // Handshake, not telemetry.
    [InlineData(0x51, 0xC1)] // Saved alarm data, not live currents.
    [InlineData(0x51, 0xE1)]
    [InlineData(0x50, 0xE0)]
    [InlineData(0x51, 0xFE)]
    [InlineData(0, 0)]
    public void OtherResponseTypesAreRejected(byte opcode, byte register)
    {
        byte[] report = Captured();
        report[0] = opcode;
        report[1] = register;
        Assert.False(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Null(sample);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0x51)]
    [InlineData(0xFF)]
    public void NonzeroReportIdIsRejected(byte id)
    {
        byte[] report = new byte[65];
        Captured().CopyTo(report, 1);
        report[0] = id;
        Assert.False(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Null(sample);
    }

    [Fact]
    public void EmptyAndBusyRepliesNeverProduceHealthyZeros()
    {
        byte[] report = new byte[64];
        report[0] = 0x51;
        report[1] = 0xE0;
        Assert.False(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Null(sample);
        report[2] = 0xFE;
        Assert.False(MsiPsuProtocol.TryParse(report, out sample));
        Assert.Null(sample);
    }

    [Fact]
    public void GenuineCurrentWhoseLowByteIsFeIsNotTreatedAsBusy()
    {
        byte[] report = Captured();
        PutWord(report, 0, 0xE0FE); // 254 / 16 = 15.875 A, not an error sentinel.
        Assert.True(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Equal(15.875, sample.Current12A);
    }

    [Theory]
    [InlineData(0xE069, 6.5625)] // Observed current representation.
    [InlineData(0xCC00, 8)]      // Unsigned mantissa bit 10; signed LINEAR11 would be -8.
    [InlineData(0xE7FF, 127.9375)] // Do not clamp the unsigned MSI mantissa to zero.
    [InlineData(0x0008, 8)]     // Exponent zero.
    [InlineData(0x0804, 8)]     // Positive exponent.
    [InlineData(0x8001, 0.0000152587890625)] // Smallest exponent, -16.
    [InlineData(0x7800, 0)]     // Largest exponent, 15, with a zero mantissa.
    public void SyntheticNumericVectorsUseSignedExponentAndUnsignedMantissa(ushort word, double expected)
    {
        byte[] report = Captured();
        PutWord(report, 3, word);
        Assert.True(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Equal(expected, sample.Connector1Amps[0]);
    }

    [Fact]
    public void BothConnectorGroupsRetainTheirOrder()
    {
        byte[] report = Captured();
        for (int pin = 0; pin < 12; pin++)
            PutWord(report, 3 + pin, (ushort)(pin + 1));
        Assert.True(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Equal(new double[] { 1, 2, 3, 4, 5, 6 }, sample.Connector1Amps);
        Assert.Equal(new double[] { 7, 8, 9, 10, 11, 12 }, sample.Connector2Amps);
    }

    [Theory]
    [InlineData(0, 0x7801)]  // 32768 A.
    [InlineData(3, 0x7801)]
    [InlineData(9, 0x7801)]
    [InlineData(15, 0x7801)] // 32768 W.
    [InlineData(16, 101)]   // Efficiency > 100%.
    [InlineData(17, 251)]
    [InlineData(18, 0x7802)] // 65536 RPM.
    [InlineData(19, 33)]
    [InlineData(20, 33)]
    [InlineData(21, 33)]
    public void CorruptOrPhysicallyUnreasonableValuesRejectWholeSample(int index, ushort word)
    {
        byte[] report = Captured();
        PutWord(report, index, word);
        Assert.False(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Null(sample);
    }

    [Fact]
    public void CorruptionChecksDoNotActAsCurrentOrPowerProtectionLimits()
    {
        byte[] report = Captured();
        PutWord(report, 0, 500);
        PutWord(report, 3, 64);   // Above a connector's normal operating range.
        PutWord(report, 15, 0x15DC); // 1500 * 4 = 6000 W, unsigned mantissa.
        PutWord(report, 18, 0x17FF); // 2047 * 4 = 8188 RPM.
        Assert.True(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Equal(500, sample.Current12A);
        Assert.Equal(64, sample.Connector1Amps[0]);
        Assert.Equal(6000, sample.OutputPowerW);
        Assert.Equal(8188, sample.FanRpm);
    }

    [Fact]
    public void AnIndividualZeroVoltageIsPreservedRatherThanInventingNominalVoltage()
    {
        byte[] report = Captured();
        PutWord(report, 19, 0);
        Assert.True(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Equal(0, sample.Voltage12V);
        Assert.Equal(5.03125, sample.Voltage5V);
    }

    [Fact]
    public void ReservedTailIsNotMisinterpretedAsEnergyOrRequiredToBeZero()
    {
        byte[] report = Captured();
        report.AsSpan(46).Fill(0xFF);
        Assert.True(MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? sample));
        Assert.Equal(320, sample.OutputPowerW);
    }

    [Fact]
    public void FailureClearsAPreviousOutputAndSuccessCreatesANewSnapshot()
    {
        Assert.True(MsiPsuProtocol.TryParse(Captured(), out MsiPsuSnapshot? first));
        MsiPsuSnapshot? output = first;
        Assert.False(MsiPsuProtocol.TryParse(ReadOnlySpan<byte>.Empty, out output));
        Assert.Null(output);
        Assert.True(MsiPsuProtocol.TryParse(Captured(), out output));
        Assert.NotSame(first, output);
    }

    [Fact]
    public void IdentifiersAreForAi1300TsNotTheOlderMegModels()
    {
        Assert.Equal(0x0DB0, MsiPsuProtocol.VendorId);
        Assert.Equal(0xAA6F, MsiPsuProtocol.ProductId);
    }

    private static byte[] Captured() => Convert.FromHexString(CapturedE0);

    private static void PutWord(byte[] report, int index, ushort word) =>
        BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(2 + 2 * index, 2), word);
}
