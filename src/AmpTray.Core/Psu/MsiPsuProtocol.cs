using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace AmpTray.Psu;

/// <summary>
/// Pure decoder for MPG Ai1300TS PCIE5 telemetry. Contains no discovery, device access,
/// initialization, request construction or configuration commands.
/// </summary>
public static class MsiPsuProtocol
{
    public const int VendorId = 0x0DB0;
    public const int ProductId = 0xAA6F;

    // Sources for the exact-model layout and numeric interpretation:
    // https://github.com/DeniDoman/meltalarm/blob/776308614c82d85c144a9c08dfc0abd391329061/crates/source-msi/src/protocol.rs
    // https://github.com/mortan/PinGuard/blob/276da3611c9655ac0b1b4c813599c4559d7f0b32/docs/plan-data-sources.md
    // This is an original decoder; the captured test report has separate provenance and licensing.
    private const int ReportLength = 64;
    private const int ValueCount = 22;

    /// <summary>
    /// Accepts a complete 64-byte E0 reply, or that reply preceded by report ID zero.
    /// The caller must independently identify the device: a telemetry frame contains no model ID.
    /// Failure returns no sample, never a zero-filled substitute.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> report, [NotNullWhen(true)] out MsiPsuSnapshot? sample)
    {
        sample = null;
        if (report.Length == ReportLength + 1 && report[0] == 0)
            report = report.Slice(1);
        if (report.Length != ReportLength || report[0] != 0x51 || report[1] != 0xE0)
            return false;

        Span<double> values = stackalloc double[ValueCount];
        for (int i = 0; i < values.Length; i++)
        {
            ushort word = BinaryPrimitives.ReadUInt16LittleEndian(report.Slice(2 + 2 * i, 2));
            values[i] = DecodeWord(word);
            if (!double.IsFinite(values[i]) || values[i] < 0 || values[i] > Maximum(i))
                return false;
        }

        // An empty/zero-padded response, including the documented FE + zeros busy
        // response, is not a live sample. Allow an individual zero rail reading:
        // a real rail fault must not be converted to a nominal voltage.
        if (values[19] == 0 && values[20] == 0 && values[21] == 0)
            return false;

        // Bytes 46..63 have no established meaning for this decoder. Do not infer
        // energy, runtime or a firmware version from them, or require zero padding.
        sample = new MsiPsuSnapshot(DateTime.Now, values);
        return true;
    }

    private static double DecodeWord(ushort word)
    {
        // Public exact-model implementations use a signed five-bit exponent
        // and an UNSIGNED eleven-bit mantissa, unlike signed PMBus LINEAR11.
        // PinGuard's signed/clamped variant agrees on its captured normal readings,
        // but differs when mantissa bit 10 is set. Preserve the MSI interpretation;
        // do not clamp it to a falsely healthy zero or assume a fixed 1/16 A scale.
        int exponent = (short)word >> 11;
        return Math.ScaleB(word & 0x07FF, exponent);
    }

    internal static double Maximum(int index) => index switch
    {
        // Broad corruption envelopes, NOT vendor limits, calibration bounds, or
        // protection thresholds. In particular, pin overloads above 18 A and PSU
        // transients above the 1300 W rating remain representable.
        < 15 => 1024,   // Rail and wire current, A.
        15 => 16384,    // Whole-PSU output power, W.
        16 => 100,      // Efficiency cannot physically exceed 100%.
        17 => 250,      // Internal PSU temperature, degrees C.
        18 => 65535,    // Fan speed, RPM.
        _ => 32,       // Output rail voltages, V.
    };
}
