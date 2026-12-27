using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using AmpTray.Gpu;
using AmpTray.Overlay;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

/// <summary>AmpTray's own overlay window: the lines it draws, the memory they travel in, its setting and its certificate.</summary>
public class OverlayLinesTests
{
    private static readonly OverlayColors Colours = new(Normal: "", Warning: "FFAA00", Critical: "FF0000", Dim: "808080");
    private const double SensorNone = -100;

    private static OverlayCard Card(string label = "", double amps = 7.5, double temp = 54, double? gpuC = 61, params double[] wires)
    {
        var s = Snap.Make(volts: 12.0, amps: amps, tempIn: 30, tempOut: temp, ts1: SensorNone, ts2: SensorNone);
        if (wires.Length > 0) s = s.WithCurrents(wires);
        return OverlayCard.From(label, s, gpuC is double g ? new GpuSnapshot { TempC = g, SlowdownC = 90 } : null);
    }

    /// <summary>RivaTuner's text without its tags: what a person reads.</summary>
    private static string Untagged(string rtss) => Regex.Replace(rtss, "<[CS](=[0-9A-Fa-f]+)?>", "");

    public static IEnumerable<object[]> Cases()
    {
        var none = Array.Empty<string>();
        var cards = new[]
        {
            Card(label: "RTX 5090", wires: new[] { 7.9, 8.1, 7.6, 7.8, 9.3, 7.7 }),
            OverlayCard.From("<Second>", Snap.Make(amps: 2.0, tempIn: 40, tempOut: 41, ts1: SensorNone, ts2: SensorNone), null),
            OverlayCard.From("GPU only", null, new GpuSnapshot { TempC = 70 }, hasMeter: false),
            OverlayCard.From("Hidden", null, null, hasMeter: false),
            OverlayCard.From("", null, null),
        };
        yield return new object[] { new[] { Card() }, new OverlayOptions(), none, null!, null!, Colours };
        yield return new object[] { new[] { Card(amps: 8.0, temp: 65, gpuC: 80) }, new OverlayOptions(), none, null!, null!, Colours };
        yield return new object[] { new[] { Card(amps: 9.2, temp: 80, gpuC: 90) }, new OverlayOptions(Temp: false), none, null!, null!, Colours };
        yield return new object[] { new[] { Card() }, new OverlayOptions(GpuTemp: false), none, null!, null!, Colours with { Normal = "FFFFFF" } };
        yield return new object[] { cards, new OverlayOptions(AllWires: true), none, null!, null!, Colours };
        yield return new object[] { cards, new OverlayOptions(), new[] { "Wire over-current", " ", "TS1 ≥ 70 °C", "<S=900>big", "fourth" }, 25, null!, Colours };
        yield return new object[] { new[] { Card() }, new OverlayOptions(AllWires: true), new[] { "Over-power" }, null!, (TimeSpan.FromSeconds(84.2), "power 640 W ≥ 600 W"), Colours with { Dim = "" } };
        yield return new object[] { Array.Empty<OverlayCard>(), new OverlayOptions(), none, null!, null!, Colours };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_lines_are_what_the_RivaTuner_text_is_made_of(OverlayCard[] cards, OverlayOptions options, string[] alerts, int? countdown,
        (TimeSpan, string)? pending, OverlayColors colours)
    {
        string rtss = OverlayText.Build(cards, options, alerts, countdown, colours, pending);
        var lines = OverlayText.Lines(cards, options, alerts, countdown, colours, pending);
        // The same text, line for line, and the same markup when written out.
        Assert.Equal(rtss, OverlayText.Rtss(lines));
        Assert.Equal(Untagged(rtss), string.Join("\n", lines.Select(l => l.PlainText)));
        Assert.Equal(rtss.Length == 0 ? 0 : rtss.Split('\n').Length, lines.Count);
    }

    [Fact]
    public void Each_run_carries_its_colour_and_the_countdown_its_size()
    {
        var lines = OverlayText.Lines(new[] { Card(amps: 8.0, temp: 80, gpuC: 61) }, new OverlayOptions(), new[] { "Over-power" }, 25, Colours);
        Assert.Equal(3, lines.Count);
        Assert.Equal(OverlayText.CountdownSize, lines[0].SizePercent);
        Assert.Equal(new OverlaySegment("SHUTDOWN IN 25 s", "FF0000"), Assert.Single(lines[0].Segments));
        Assert.Equal(100, lines[1].SizePercent);
        Assert.Equal(new OverlaySegment("ALERT  Over-power", "FF0000"), Assert.Single(lines[1].Segments));
        // AmpTray, power: the overlay's own colour; the wire amber; the sensor red; the GPU at its normal level.
        var runs = lines[2].Segments.Where(r => r.Text.Trim().Length > 0).ToList();
        Assert.Equal(new[] { "AmpTray", "576 W", "8.0 A wire 1", "80 °C", "GPU ", "61 °C" }, runs.Select(r => r.Text));
        Assert.Equal(new[] { "", "", "FFAA00", "FF0000", "", "" }, runs.Select(r => r.Colour));
    }

    [Fact]
    public void All_six_wires_keep_their_own_colours()
    {
        var lines = OverlayText.Lines(new[] { Card(wires: new[] { 7.9, 8.1, 7.6, 7.8, 9.3, 7.7 }) }, new OverlayOptions(AllWires: true), Array.Empty<string>(), null, Colours);
        Assert.Equal(2, lines.Count);
        Assert.Equal("1 7.9  2 8.1  3 7.6  4 7.8  5 9.3  6 7.7 A", lines[1].PlainText);
        Assert.Equal("FFAA00", lines[1].Segments.Single(r => r.Text == "8.1").Colour);
        Assert.Equal("FF0000", lines[1].Segments.Single(r => r.Text == "9.3").Colour);
        Assert.Equal("808080", lines[1].Segments.First(r => r.Text == "1").Colour);
    }
}

public class OverlayWindowMemoryTests
{
    private static OverlayWindowMemory Memory(out MemoryMappedFile file, uint owner = 4321)
    {
        // Without a name: named mappings exist on Windows only. The view is of the same pages either way.
        file = MemoryMappedFile.CreateNew(null, OverlayWindowMemory.Size);
        var memory = new OverlayWindowMemory(file);
        memory.Initialize(owner);
        return memory;
    }

    private static List<OverlayLine> Lines(params string[] texts) =>
        texts.Select(t => new OverlayLine().Add(t, "FFAA00").Add("  ").Add("é °C ≥", "")).ToList();

    [Fact]
    public void A_fresh_memory_is_valid_empty_and_not_stopped()
    {
        using var memory = Memory(out _);
        Assert.True(memory.Valid);
        Assert.False(memory.Stop);
        Assert.Equal(4321u, memory.OwnerPid);
        Assert.Equal(OverlayWindowStatus.None, memory.Status);
        Assert.Equal(0u, memory.OverlayPid);
        Assert.True(memory.TryReadLines(out var lines, out uint sequence));
        Assert.Empty(lines);
        Assert.Equal(0u, sequence & 1);
    }

    [Fact]
    public void Lines_come_back_as_written_with_colours_sizes_and_any_character()
    {
        using var memory = Memory(out _);
        var written = new List<OverlayLine>
        {
            new OverlayLine { SizePercent = 150 }.Add("SHUTDOWN IN 25 s", "F0524F"),
            new OverlayLine().Add("AmpTray").Add("  ").Add("540 W", "00ff7f").Add("  ").Add("54 °C ≥ żółć", "F5B83D").Add(""),
            new OverlayLine(),
        };
        Assert.True(memory.WriteLines(written));
        Assert.True(memory.TryReadLines(out var read, out _));
        Assert.Equal(3, read.Count);
        Assert.Equal(150, read[0].SizePercent);
        Assert.Equal(100, read[1].SizePercent);
        Assert.Equal(new OverlaySegment("SHUTDOWN IN 25 s", "F0524F"), Assert.Single(read[0].Segments));
        Assert.Equal(written[1].Segments.Select(s => s.Text), read[1].Segments.Select(s => s.Text));
        Assert.Equal(new[] { "", "", "00FF7F", "", "F5B83D", "" }, read[1].Segments.Select(s => s.Colour));
        Assert.Empty(read[2].Segments);
    }

    [Fact]
    public void The_sequence_moves_only_when_the_lines_change()
    {
        using var memory = Memory(out _);
        uint start = memory.Sequence;
        Assert.True(memory.WriteLines(Lines("a")));
        uint first = memory.Sequence;
        Assert.Equal(start + 2, first);
        Assert.False(memory.WriteLines(Lines("a")));
        Assert.Equal(first, memory.Sequence);
        Assert.True(memory.WriteLines(Lines("b")));
        Assert.Equal(first + 2, memory.Sequence);
        Assert.True(memory.TryReadLines(out var lines, out uint read));
        Assert.Equal(first + 2, read);
        Assert.StartsWith("b", lines[0].PlainText);
    }

    [Fact]
    public void Lines_being_written_are_not_read()
    {
        using var memory = Memory(out var file);
        memory.WriteLines(Lines("a"));
        using var raw = file.CreateViewAccessor();
        raw.Write(8, memory.Sequence | 1u); // AmpTray is in the middle of a write
        Assert.False(memory.TryReadLines(out _, out _));
        raw.Write(8, (memory.Sequence | 1u) + 1);
        Assert.True(memory.TryReadLines(out var lines, out _));
        Assert.Single(lines);
    }

    [Fact]
    public void Stop_and_status_cross_between_the_two_sides()
    {
        using var memory = Memory(out var file);
        using var overlay = new OverlayWindowMemory(file); // the overlay program's view of the same memory
        Assert.False(overlay.Stop);
        memory.SetStop(true);
        Assert.True(overlay.Stop);
        memory.SetStop(false);
        Assert.False(overlay.Stop);

        overlay.WriteStatus(OverlayWindowStatus.Started | OverlayWindowStatus.UiAccess | OverlayWindowStatus.Shown, 777);
        Assert.Equal(OverlayWindowStatus.Started | OverlayWindowStatus.UiAccess | OverlayWindowStatus.Shown, memory.Status);
        Assert.Equal(777u, memory.OverlayPid);
        memory.ClearStatus();
        Assert.Equal(OverlayWindowStatus.None, memory.Status);
        Assert.Equal(0u, memory.OverlayPid);
        // The status is the overlay program's alone: writing lines leaves it.
        overlay.WriteStatus(OverlayWindowStatus.Started, 778);
        memory.WriteLines(Lines("x"));
        Assert.Equal(OverlayWindowStatus.Started, memory.Status);
    }

    [Fact]
    public void Another_version_or_someone_elses_memory_is_not_valid()
    {
        using var memory = Memory(out var file);
        using var raw = file.CreateViewAccessor();
        raw.Write(4, OverlayWindowMemory.Version + 1);
        Assert.False(memory.Valid);
        raw.Write(4, OverlayWindowMemory.Version);
        Assert.True(memory.Valid);
        raw.Write(0, 0x12345678u);
        Assert.False(memory.Valid);
    }

    [Fact]
    public void Taking_over_a_memory_an_earlier_run_left_starts_clean()
    {
        using var memory = Memory(out var file);
        memory.WriteLines(Lines("old"));
        memory.SetStop(true);
        using (var overlay = new OverlayWindowMemory(file)) overlay.WriteStatus(OverlayWindowStatus.Started, 5);
        uint before = memory.Sequence;

        memory.Initialize(99);
        Assert.Equal(99u, memory.OwnerPid);
        Assert.False(memory.Stop);
        Assert.Equal(OverlayWindowStatus.None, memory.Status);
        Assert.True(memory.Sequence > before && (memory.Sequence & 1) == 0); // a reader sees a change
        Assert.True(memory.TryReadLines(out var lines, out _));
        Assert.Empty(lines);
        Assert.True(memory.WriteLines(Lines("old"))); // not held back as "unchanged"
    }

    [Fact]
    public void What_does_not_fit_is_left_out_by_whole_lines()
    {
        var many = Enumerable.Range(0, 200).Select(i => new OverlayLine().Add(new string('x', 100) + i, "FF0000")).ToList();
        byte[] bytes = OverlayWindowMemory.Encode(many);
        Assert.True(bytes.Length <= OverlayWindowMemory.MaxLinesBytes);
        Assert.True(OverlayWindowMemory.TryDecode(bytes, out var kept));
        Assert.InRange(kept.Count, 1, 199);
        Assert.Equal(many.Take(kept.Count).Select(l => l.PlainText), kept.Select(l => l.PlainText));

        using var memory = Memory(out _);
        memory.WriteLines(many);
        Assert.True(memory.TryReadLines(out var read, out _));
        Assert.Equal(kept.Count, read.Count);
    }

    [Fact]
    public void Bytes_that_are_not_lines_are_refused_not_followed()
    {
        Assert.True(OverlayWindowMemory.TryDecode(ReadOnlySpan<byte>.Empty, out var none));
        Assert.Empty(none);
        Assert.False(OverlayWindowMemory.TryDecode(new byte[] { 1 }, out _));                              // a line, but no header for it
        Assert.False(OverlayWindowMemory.TryDecode(new byte[] { 1, 100, 0, 1, 0, 0, 0, 0 }, out _));       // a run cut short
        Assert.False(OverlayWindowMemory.TryDecode(new byte[] { 1, 100, 0, 1, 0, 0, 0, 0, 200, 0, 65 }, out _)); // text longer than what is there

        using var memory = Memory(out var file);
        using var raw = file.CreateViewAccessor();
        raw.Write(20, (uint)OverlayWindowMemory.MaxLinesBytes + 1); // a length past the end
        Assert.False(memory.TryReadLines(out _, out _));
    }

    [Fact]
    public void The_overlay_shows_only_over_a_window_that_covers_its_whole_monitor()
    {
        var monitor = (0, 0, 2560, 1440);
        Assert.True(OverlayWindowPlacement.CoversMonitor((0, 0, 2560, 1440), monitor));     // borderless, fullscreen
        Assert.True(OverlayWindowPlacement.CoversMonitor((-1, -1, 2561, 1441), monitor));
        Assert.False(OverlayWindowPlacement.CoversMonitor((-8, -8, 2568, 1400), monitor));  // maximized above the taskbar
        Assert.False(OverlayWindowPlacement.CoversMonitor((100, 100, 900, 700), monitor));
        Assert.False(OverlayWindowPlacement.CoversMonitor((0, 0, 2560, 1439), monitor));
        Assert.False(OverlayWindowPlacement.CoversMonitor((0, 0, 0, 0), (0, 0, 0, 0)));     // no monitor
        // A second monitor to the left, at 150 %.
        Assert.True(OverlayWindowPlacement.CoversMonitor((-1920, 0, 0, 1080), (-1920, 0, 0, 1080)));
        Assert.Equal((-1902, 18), OverlayWindowPlacement.TopLeft((-1920, 0, 0, 1080), 1.5));
        Assert.Equal((12, 12), OverlayWindowPlacement.TopLeft(monitor, 1.0));
        Assert.Equal((12, 12), OverlayWindowPlacement.TopLeft(monitor, double.NaN));
    }
}

public class OverlayModeSettingTests
{
    [Fact]
    public void RivaTuner_draws_the_overlay_until_the_window_is_chosen()
    {
        // A file from before the choice existed: an upgrade keeps RivaTuner, and nothing else in the file changes.
        const string old = "{\"PollMs\": 1000, \"OverlayEnabled\": true, \"OverlayWires\": \"all\", \"OverlayTemp\": false}";
        var s = Settings.Normalize(System.Text.Json.JsonSerializer.Deserialize<Settings>(old)!);
        Assert.Equal("rtss", s.OverlayMode);
        Assert.True(s.OverlayEnabled);
        Assert.Equal("all", s.OverlayWires);
        Assert.False(s.OverlayTemp);
        Assert.True(s.OverlayGpuTemp);
        Assert.Equal("rtss", new Settings().OverlayMode);

        Assert.Equal("window", Settings.Normalize(new Settings { OverlayMode = "window" }).OverlayMode);
        Assert.Equal("rtss", Settings.Normalize(new Settings { OverlayMode = "Window" }).OverlayMode);
        Assert.Equal("rtss", Settings.Normalize(new Settings { OverlayMode = "" }).OverlayMode);
        Assert.Equal("rtss", Settings.Normalize(new Settings { OverlayMode = null! }).OverlayMode);

        // The service has no overlay: none of it goes into its file.
        string json = System.Text.Json.JsonSerializer.Serialize(ServiceSettings.FromUser(new Settings { OverlayEnabled = true, OverlayMode = "window" }));
        Assert.DoesNotContain("Overlay", json);
    }

    [Fact]
    public void The_choice_survives_a_save_and_load()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new Settings { OverlayMode = "window" });
        Assert.Equal("window", Settings.Normalize(System.Text.Json.JsonSerializer.Deserialize<Settings>(json)!).OverlayMode);
    }
}

public class OverlayCertificateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_certificate_signs_code_only_and_cannot_issue_others()
    {
        using var key = RSA.Create(2048); // the installer uses OverlayCertificate.KeyBits; smaller here keeps the test quick
        using var cert = OverlayCertificate.Create(key, Now);

        Assert.Equal(OverlayCertificate.Subject, cert.SubjectName.Name);
        Assert.Equal(cert.SubjectName.RawData, cert.IssuerName.RawData); // self-signed
        Assert.Equal("sha256RSA", cert.SignatureAlgorithm.FriendlyName, ignoreCase: true);
        Assert.Equal(3, cert.Extensions.Count);

        var basic = Assert.Single(cert.Extensions.OfType<X509BasicConstraintsExtension>());
        Assert.True(basic.Critical);
        Assert.False(basic.CertificateAuthority);
        Assert.False(basic.HasPathLengthConstraint);

        var usage = Assert.Single(cert.Extensions.OfType<X509KeyUsageExtension>());
        Assert.True(usage.Critical);
        Assert.Equal(X509KeyUsageFlags.DigitalSignature, usage.KeyUsages);

        var extended = Assert.Single(cert.Extensions.OfType<X509EnhancedKeyUsageExtension>());
        Assert.Equal("1.3.6.1.5.5.7.3.3", Assert.Single(extended.EnhancedKeyUsages.Cast<Oid>()).Value);
    }

    [Fact]
    public void It_is_valid_from_yesterday_for_fifty_years()
    {
        using var key = RSA.Create(2048);
        using var cert = OverlayCertificate.Create(key, Now);
        Assert.Equal(Now.AddDays(-1).UtcDateTime, cert.NotBefore.ToUniversalTime());
        Assert.Equal(Now.AddYears(50).UtcDateTime, cert.NotAfter.ToUniversalTime());
        Assert.Equal(50, OverlayCertificate.ValidYears);
        Assert.Equal(3072, OverlayCertificate.KeyBits);
    }

    [Fact]
    public void What_goes_into_the_trusted_roots_has_no_private_key()
    {
        using var key = RSA.Create(2048);
        using var cert = OverlayCertificate.Create(key, Now);
        Assert.True(cert.HasPrivateKey);
        using var pub = OverlayCertificate.PublicOnly(cert);
        Assert.False(pub.HasPrivateKey);
        Assert.Null(pub.GetRSAPrivateKey());
        Assert.Equal(cert.RawData, pub.RawData);
        Assert.Equal(cert.Thumbprint, pub.Thumbprint);
        Assert.True(OverlayCertificate.IsOurs(pub));
    }

    private static X509Certificate2 Other(string subject, string? eku = "1.3.6.1.5.5.7.3.3", string? issuer = null, bool extraEku = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (eku != null)
        {
            var oids = new OidCollection { new Oid(eku) };
            if (extraEku) oids.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, false));
        }
        if (issuer == null) return request.CreateSelfSigned(Now.AddDays(-1), Now.AddYears(1));
        using var caKey = RSA.Create(2048);
        var ca = new CertificateRequest(issuer, caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var caCert = ca.CreateSelfSigned(Now.AddDays(-2), Now.AddYears(2));
        return request.Create(caCert, Now.AddDays(-1), Now.AddYears(1), new byte[] { 1, 2, 3, 4 });
    }

    [Fact]
    public void Only_our_own_certificates_are_matched_for_removal()
    {
        using var key = RSA.Create(2048);
        using var ours = OverlayCertificate.Create(key, Now);
        Assert.True(OverlayCertificate.IsOurs(ours));
        // One from an earlier install (another key, another day) is ours too.
        using var key2 = RSA.Create(2048);
        using var earlier = OverlayCertificate.Create(key2, Now.AddYears(-1));
        Assert.True(OverlayCertificate.IsOurs(earlier));
        Assert.NotEqual(ours.Thumbprint, earlier.Thumbprint);

        var others = new[]
        {
            Other("CN=Microsoft Root Certificate Authority 2011, O=Microsoft Corporation, C=US", eku: null),
            Other("CN=Some code signer"),
            Other("CN=AmpTray overlay (this PC only) 2"),
            Other("CN=AmpTray overlay"),
            Other("CN=amptray overlay (this pc only)"),
            Other("CN=AmpTray overlay (this PC only), O=Someone"),
            Other("O=AmpTray overlay (this PC only)"),
            Other(OverlayCertificate.Subject, eku: null),                         // our name, any purpose
            Other(OverlayCertificate.Subject, eku: "1.3.6.1.5.5.7.3.1"),          // our name, server authentication
            Other(OverlayCertificate.Subject, extraEku: true),                    // our name, code signing and more
            Other(OverlayCertificate.Subject, issuer: "CN=Some CA"),              // our name, issued by someone else
        };
        foreach (var other in others)
        {
            Assert.False(OverlayCertificate.IsOurs(other), other.Subject);
            other.Dispose();
        }
    }
}

/// <summary>Where the overlay program may be signed: only where ordinary users can change nothing.</summary>
public class OverlayFileAccessTests
{
    private const string Users = "S-1-5-32-545", Everyone = "S-1-1-0", AppPackages = "S-1-15-2-1", SomeUser = "S-1-5-21-1-2-3-1001";
    private const uint ReadExecute = 0x1200A9, Modify = 0x1301BF, Full = 0x1F01FF, GenericExecuteRead = 0xA0000000;

    /// <summary>What Windows gives a folder the installer makes under Program Files.</summary>
    private static List<OverlayAccessEntry> ProgramFiles() => new()
    {
        new(OverlayFileAccess.TrustedInstaller, true, Full),
        new(OverlayFileAccess.TrustedInstaller, true, 0x10000000, InheritOnly: true),
        new(OverlayFileAccess.System, true, Full),
        new(OverlayFileAccess.Administrators, true, Full),
        new(Users, true, ReadExecute),
        new(Users, true, GenericExecuteRead, InheritOnly: true),
        new(OverlayFileAccess.CreatorOwner, true, 0x10000000, InheritOnly: true),
        new(AppPackages, true, ReadExecute),
    };

    [Fact]
    public void A_folder_as_the_installer_makes_it_is_accepted()
    {
        Assert.Null(OverlayFileAccess.Problem(OverlayFileAccess.System, ProgramFiles()));
        Assert.Null(OverlayFileAccess.Problem(OverlayFileAccess.Administrators, ProgramFiles()));
        Assert.Null(OverlayFileAccess.Problem(OverlayFileAccess.TrustedInstaller, ProgramFiles()));
    }

    [Theory]
    [InlineData(0x2u)]        // write, add a file
    [InlineData(0x4u)]        // append, add a folder
    [InlineData(0x40u)]       // delete what is inside
    [InlineData(0x10000u)]    // delete
    [InlineData(0x40000u)]    // change permissions
    [InlineData(0x80000u)]    // take ownership
    [InlineData(0x40000000u)] // generic write
    [InlineData(0x10000000u)] // generic all
    [InlineData(Modify)]
    public void Any_right_to_change_it_for_an_ordinary_account_is_refused(uint mask)
    {
        foreach (string who in new[] { Users, Everyone, SomeUser, AppPackages })
        {
            var entries = ProgramFiles();
            entries.Add(new(who, true, mask));
            string? problem = OverlayFileAccess.Problem(OverlayFileAccess.System, entries);
            Assert.NotNull(problem);
            Assert.Contains(who, problem);
        }
    }

    [Fact]
    public void Rights_that_change_nothing_are_fine_for_anyone()
    {
        var entries = ProgramFiles();
        entries.Add(new(Everyone, true, ReadExecute));
        entries.Add(new(SomeUser, true, 0x80000000)); // generic read
        Assert.Null(OverlayFileAccess.Problem(OverlayFileAccess.System, entries));
    }

    [Fact]
    public void An_entry_that_denies_takes_nothing_from_the_answer()
    {
        var entries = ProgramFiles();
        entries.Add(new(Users, false, Full));
        Assert.Null(OverlayFileAccess.Problem(OverlayFileAccess.System, entries));
    }

    [Fact]
    public void An_owner_who_is_not_windows_or_an_administrator_is_refused()
    {
        Assert.Contains(SomeUser, OverlayFileAccess.Problem(SomeUser, ProgramFiles()));
        Assert.NotNull(OverlayFileAccess.Problem("", ProgramFiles()));
        Assert.NotNull(OverlayFileAccess.Problem(Users, ProgramFiles()));
    }

    [Fact]
    public void No_access_list_at_all_is_refused()
    {
        Assert.NotNull(OverlayFileAccess.Problem(OverlayFileAccess.System, null));
    }

    [Fact]
    public void Creator_owner_counts_only_when_it_is_handed_down_only()
    {
        // Handed down only: nothing here; what it becomes on a new file is looked at on that file.
        Assert.Null(OverlayFileAccess.Problem(OverlayFileAccess.System, ProgramFiles()));
        var entries = ProgramFiles();
        entries.Add(new(OverlayFileAccess.CreatorOwner, true, Full));
        Assert.NotNull(OverlayFileAccess.Problem(OverlayFileAccess.System, entries));
        // Another account's handed-down entry would reach the files inside.
        entries = ProgramFiles();
        entries.Add(new(Users, true, Modify, InheritOnly: true));
        Assert.NotNull(OverlayFileAccess.Problem(OverlayFileAccess.System, entries));
    }

    [Fact]
    public void The_overlay_program_takes_the_memory_layout_from_core_and_nothing_else()
    {
        // The overlay program is compiled without Core (it has no .NET runtime to load it): it must take these files
        // as they are, so the layout stays defined once, and must not reference the Core project.
        string root = AppContext.BaseDirectory;
        while (!System.IO.File.Exists(System.IO.Path.Combine(root, "AmpTray.slnx"))) root = System.IO.Path.GetDirectoryName(root)!;
        string project = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "src", "AmpTray.Overlay", "AmpTray.Overlay.csproj"));
        foreach (string file in new[] { "OverlayLine.cs", "OverlayWindowMemory.cs", "OverlayWindowPlacement.cs" })
            Assert.Contains($@"..\AmpTray.Core\Overlay\{file}", project);
        Assert.DoesNotContain("ProjectReference", project);
        Assert.DoesNotContain("UseWPF", project);
        Assert.DoesNotContain("UseWindowsForms", project);
        Assert.Contains("<PublishAot>true</PublishAot>", project);
    }
}
