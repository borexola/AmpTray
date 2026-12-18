using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AmpTray.Overlay;
using Xunit;

namespace AmpTray.Tests;

/// <summary>RivaTuner's shared memory as a byte array, laid out as RTSSSharedMemory.h (v2) describes it.</summary>
internal sealed class FakeRtss : IRtssMemory
{
    public const int EntrySize = 512 + 4096 + 64; // text, owner, extended text and a little of what follows them
    public const int ArrOffset = 64;

    public byte[] Bytes;
    public int Writes;            // WriteBytes and WriteUInt32 calls
    public int BusySets, BusyClears;
    public bool Disposed;
    public bool FailWrites;       // the next write throws, as a mapping that went away would

    public FakeRtss(uint version = 0x00020015, int slots = 8, int entrySize = EntrySize, int? length = null)
    {
        Bytes = new byte[length ?? ArrOffset + slots * entrySize];
        Set(RtssOverlay.SignatureOffset, RtssOverlay.Signature);
        Set(RtssOverlay.VersionOffset, version);
        Set(RtssOverlay.OsdEntrySizeOffset, (uint)entrySize);
        Set(RtssOverlay.OsdArrOffsetOffset, ArrOffset);
        Set(RtssOverlay.OsdArrSizeOffset, (uint)slots);
    }

    public void Set(int offset, uint value)
    {
        if (offset + 4 <= Bytes.Length) BinaryPrimitives.WriteUInt32LittleEndian(Bytes.AsSpan(offset), value);
    }

    public uint Get(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan(offset));
    public uint Frame => Get(RtssOverlay.OsdFrameOffset);
    public uint Busy => Get(RtssOverlay.BusyOffset);

    public int Entry(int slot) => ArrOffset + slot * (int)Get(RtssOverlay.OsdEntrySizeOffset);
    public string Owner(int slot) => Text(Entry(slot) + RtssOverlay.OwnerOffset);
    public string Osd(int slot) => Text(Entry(slot) + RtssOverlay.TextOffset);
    public string OsdEx(int slot) => Text(Entry(slot) + RtssOverlay.TextExOffset);
    public void SetOwner(int slot, string owner) => Encoding.Latin1.GetBytes(owner + "\0").CopyTo(Bytes, Entry(slot) + RtssOverlay.OwnerOffset);

    private string Text(int at)
    {
        int end = Array.IndexOf(Bytes, (byte)0, at);
        return Encoding.Latin1.GetString(Bytes, at, end - at);
    }

    public long Length => Bytes.Length;
    public uint ReadUInt32(long offset) => BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan((int)offset, 4));

    public void WriteUInt32(long offset, uint value)
    {
        if (FailWrites) throw new InvalidOperationException("gone");
        Writes++;
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes.AsSpan((int)offset, 4), value);
    }

    public void ReadBytes(long offset, byte[] buffer, int index, int count) => Array.Copy(Bytes, offset, buffer, index, count);

    public void WriteBytes(long offset, byte[] buffer, int index, int count)
    {
        if (FailWrites) throw new InvalidOperationException("gone");
        Writes++;
        Array.Copy(buffer, index, Bytes, offset, count); // throws when out of range, as the test of that wants
    }

    public bool TrySetBusy()
    {
        if ((Busy & 1) != 0) return false;
        Set(RtssOverlay.BusyOffset, Busy | 1);
        BusySets++;
        return true;
    }

    public void ClearBusy()
    {
        Set(RtssOverlay.BusyOffset, Busy & ~1u);
        BusyClears++;
    }

    public void Dispose() => Disposed = true;
}

public class RtssOverlayTests
{
    private long _now;
    private int _slept;

    private RtssOverlay Overlay(Func<IRtssMemory?> open) => new(open, () => _now, ms => _slept += ms);
    private RtssOverlay Overlay(FakeRtss mem) => Overlay(() => mem);

    [Fact]
    public void Writes_the_owner_and_text_to_the_first_free_slot_and_bumps_the_frame()
    {
        var mem = new FakeRtss();
        var o = Overlay(mem);
        Assert.True(o.TryWrite("452 W"));
        Assert.Equal(RtssState.Running, o.State);
        Assert.Equal("2.21", o.Version);
        Assert.Equal("AmpTray", mem.Owner(1));
        Assert.Equal("452 W", mem.OsdEx(1));
        Assert.Equal("", mem.Osd(1));
        Assert.Equal(1u, mem.Frame);
        Assert.Equal(0u, mem.Busy);
    }

    [Fact]
    public void Slot_0_is_never_used()
    {
        // Slot 0 is free and every other slot is taken: nothing is written.
        var mem = new FakeRtss(slots: 3);
        mem.SetOwner(1, "HWiNFO");
        mem.SetOwner(2, "Other");
        var before = (byte[])mem.Bytes.Clone();
        var o = Overlay(mem);
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.NoSlot, o.State);
        Assert.Equal(before, mem.Bytes);
        Assert.Equal(0u, mem.Busy);

        // Slot 0 carrying our name (it cannot, but) is not ours either.
        var odd = new FakeRtss(slots: 2);
        odd.SetOwner(0, "AmpTray");
        Assert.True(Overlay(odd).TryWrite("x"));
        Assert.Equal("", odd.OsdEx(0));
        Assert.Equal("x", odd.OsdEx(1));
    }

    [Fact]
    public void A_slot_that_is_already_ours_is_used_again_before_a_free_one()
    {
        var mem = new FakeRtss();
        mem.SetOwner(1, "HWiNFO");
        mem.SetOwner(3, "AmpTray"); // left by an earlier run; slot 2 is free
        Assert.True(Overlay(mem).TryWrite("x"));
        Assert.Equal("x", mem.OsdEx(3));
        Assert.Equal("", mem.Owner(2));
        Assert.Equal("", mem.OsdEx(2));
    }

    [Fact]
    public void An_owner_that_only_starts_with_our_name_is_someone_else()
    {
        var mem = new FakeRtss();
        mem.SetOwner(1, "AmpTrayX");
        Assert.True(Overlay(mem).TryWrite("x"));
        Assert.Equal("AmpTrayX", mem.Owner(1));
        Assert.Equal("", mem.OsdEx(1));
        Assert.Equal("x", mem.OsdEx(2));
    }

    [Theory]
    [InlineData(0u)]          // not set up yet
    [InlineData(0xDEADu)]     // being freed
    [InlineData(0x53535452u)] // the letters the other way round
    public void A_signature_other_than_RTSS_is_not_running_and_nothing_is_written(uint signature)
    {
        var mem = new FakeRtss();
        mem.Set(RtssOverlay.SignatureOffset, signature);
        var o = Overlay(mem);
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.NotRunning, o.State);
        Assert.Equal(0, mem.Writes);
        Assert.True(mem.Disposed);
    }

    [Theory]
    [InlineData(0x00010003u)]
    [InlineData(0x0001FFFFu)]
    public void Version_1_is_refused_as_too_old(uint version)
    {
        var mem = new FakeRtss(version);
        var o = Overlay(mem);
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.TooOld, o.State);
        Assert.Equal(0, mem.Writes);
        Assert.Equal(RtssState.TooOld, Overlay(new FakeRtss(version)).Probe());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(35)]
    public void Memory_too_short_for_the_header_is_an_error(int length)
    {
        var mem = new FakeRtss(length: 64) { };
        mem.Bytes = mem.Bytes.Take(length).ToArray();
        var o = Overlay(mem);
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.Error, o.State);
        Assert.Equal(0, mem.Writes);
    }

    [Fact]
    public void Below_2_7_the_short_text_field_is_used()
    {
        var mem = new FakeRtss(0x00020006, entrySize: 512);
        Assert.True(Overlay(mem).TryWrite(new string('a', 300)));
        Assert.Equal(new string('a', 255), mem.Osd(1));
        Assert.Equal(0, mem.BusySets);
    }

    [Theory]
    [InlineData(0x00020007u)]
    [InlineData(0x0002000Du)]
    public void From_2_7_the_long_text_field_is_used(uint version)
    {
        var mem = new FakeRtss(version);
        Assert.True(Overlay(mem).TryWrite(new string('a', 300)));
        Assert.Equal(new string('a', 300), mem.OsdEx(1));
        Assert.Equal("", mem.Osd(1));
    }

    [Fact]
    public void Busy_is_honoured_only_from_2_14()
    {
        // 2.13 has no busy field: whatever is at that offset is neither read nor changed.
        var old = new FakeRtss(0x0002000D);
        old.Set(RtssOverlay.BusyOffset, 1);
        Assert.True(Overlay(old).TryWrite("x"));
        Assert.Equal(1u, old.Busy);
        Assert.Equal(0, old.BusySets + old.BusyClears);

        var mem = new FakeRtss(0x0002000E);
        Assert.True(Overlay(mem).TryWrite("x"));
        Assert.Equal(1, mem.BusySets);
        Assert.Equal(1, mem.BusyClears);
        Assert.Equal(0u, mem.Busy);
    }

    [Fact]
    public void Busy_left_set_by_another_writer_skips_the_update_and_is_not_cleared_by_us()
    {
        var mem = new FakeRtss();
        mem.Set(RtssOverlay.BusyOffset, 1);
        var o = Overlay(mem);
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.Busy, o.State);
        Assert.Equal(1u, mem.Busy);      // theirs, still set
        Assert.Equal(0, mem.BusyClears);
        Assert.Equal(0, mem.Writes);
        Assert.Equal("", mem.Owner(1));
        Assert.InRange(_slept, 1, 20);   // a few tries a millisecond apart, no longer

        // Once they are done the same text goes out: it was never written.
        mem.Set(RtssOverlay.BusyOffset, 0);
        Assert.True(o.TryWrite("x"));
        Assert.Equal("x", mem.OsdEx(1));
        Assert.Equal(0u, mem.Busy);
    }

    [Fact]
    public void Our_busy_bit_is_cleared_when_the_write_fails()
    {
        var mem = new FakeRtss { FailWrites = true };
        var o = Overlay(mem);
        Assert.False(o.TryWrite("x")); // no exception either
        Assert.Equal(RtssState.Error, o.State);
        Assert.Equal(1, mem.BusySets);
        Assert.Equal(0u, mem.Busy);
        Assert.True(mem.Disposed);
    }

    [Fact]
    public void Other_bits_of_the_busy_field_are_left_alone()
    {
        var mem = new FakeRtss();
        mem.Set(RtssOverlay.BusyOffset, 0x10);
        Assert.True(Overlay(mem).TryWrite("x"));
        Assert.Equal(0x10u, mem.Busy);
    }

    [Fact]
    public void The_frame_is_bumped_only_when_the_text_changes()
    {
        var mem = new FakeRtss();
        var o = Overlay(mem);
        Assert.True(o.TryWrite("a"));
        int writes = mem.Writes;
        Assert.True(o.TryWrite("a"));
        Assert.True(o.TryWrite("a"));
        Assert.Equal(1u, mem.Frame);
        Assert.Equal(writes, mem.Writes);
        Assert.Equal(1, mem.BusySets); // unchanged text does not take the busy bit either

        Assert.True(o.TryWrite("b"));
        Assert.Equal(2u, mem.Frame);
        Assert.Equal("b", mem.OsdEx(1));
    }

    [Fact]
    public void A_shorter_text_replaces_a_longer_one()
    {
        var mem = new FakeRtss();
        var o = Overlay(mem);
        o.TryWrite("a long line");
        o.TryWrite("short");
        Assert.Equal("short", mem.OsdEx(1));
    }

    [Fact]
    public void The_same_text_is_written_again_when_the_slot_was_taken_from_us()
    {
        var mem = new FakeRtss();
        var o = Overlay(mem);
        o.TryWrite("a");
        // RTSS restarted in the same memory: every slot is empty again.
        Array.Clear(mem.Bytes, FakeRtss.ArrOffset, mem.Bytes.Length - FakeRtss.ArrOffset);
        Assert.True(o.TryWrite("a"));
        Assert.Equal("AmpTray", mem.Owner(1));
        Assert.Equal("a", mem.OsdEx(1));
        Assert.Equal(2u, mem.Frame);
    }

    [Fact]
    public void Release_zeroes_our_slot_bumps_the_frame_and_lets_go_of_the_memory()
    {
        var mem = new FakeRtss();
        mem.SetOwner(1, "HWiNFO");
        var o = Overlay(mem);
        o.TryWrite("abc");
        int at = mem.Entry(2);
        mem.Bytes[at + FakeRtss.EntrySize - 1] = 7; // something of ours further on in the slot
        mem.Bytes[mem.Entry(3)] = 9;                 // the next slot is not ours
        o.Release();
        Assert.All(mem.Bytes.Skip(at).Take(FakeRtss.EntrySize), b => Assert.Equal(0, b));
        Assert.Equal(9, mem.Bytes[mem.Entry(3)]);
        Assert.Equal("HWiNFO", mem.Owner(1));
        Assert.Equal(2u, mem.Frame);
        Assert.Equal(0u, mem.Busy);
        Assert.True(mem.Disposed);
    }

    [Fact]
    public void Release_clears_a_slot_left_by_an_earlier_run_and_does_nothing_without_one()
    {
        var mem = new FakeRtss();
        mem.SetOwner(4, "AmpTray");
        Overlay(mem).Release();
        Assert.Equal("", mem.Owner(4));
        Assert.Equal(1u, mem.Frame);

        var clean = new FakeRtss();
        Overlay(clean).Release();
        Assert.Equal(0, clean.Writes);
        Assert.Equal(0u, clean.Frame);

        Overlay(() => null).Release(); // no RTSS: nothing happens
    }

    [Fact]
    public void Release_without_a_slot_of_ours_only_reads_even_while_another_program_is_writing()
    {
        var mem = new FakeRtss();
        mem.SetOwner(1, "HWiNFO");
        mem.Set(RtssOverlay.BusyOffset, 1); // another writer holds it
        mem.Set(RtssOverlay.OsdFrameOffset, 5);
        int writes = mem.Writes;
        var o = Overlay(mem);
        o.Release();
        Assert.Equal(0, _slept);               // at once: no waiting for the other writer
        Assert.Equal(0, mem.BusySets + mem.BusyClears);
        Assert.Equal(1u, mem.Busy);            // theirs, untouched
        Assert.Equal(5u, mem.Frame);
        Assert.Equal(writes, mem.Writes);
        Assert.Equal("HWiNFO", mem.Owner(1));
        Assert.Equal(0, o.Warnings);
        Assert.True(mem.Disposed);
    }

    [Fact]
    public void Release_with_a_slot_of_ours_takes_busy_zeroes_it_and_bumps_the_frame()
    {
        var mem = new FakeRtss();
        mem.SetOwner(3, "AmpTray");
        mem.Bytes[mem.Entry(3)] = (byte)'x';
        Overlay(mem).Release(quiet: true);
        Assert.All(mem.Bytes.Skip(mem.Entry(3)).Take(FakeRtss.EntrySize), b => Assert.Equal(0, b));
        Assert.Equal(1u, mem.Frame);
        Assert.Equal(1, mem.BusySets);
        Assert.Equal(1, mem.BusyClears);
        Assert.Equal(0u, mem.Busy);
    }

    [Fact]
    public void A_quiet_release_reports_nothing_when_RivaTuner_is_absent_too_old_or_malformed()
    {
        var absent = Overlay(() => null);
        absent.Release(quiet: true);
        Assert.Equal(0, absent.Warnings);

        var old = Overlay(new FakeRtss(version: 0x00010005));
        old.Release(quiet: true);
        Assert.Equal(0, old.Warnings);

        var bad = new FakeRtss();
        bad.Set(RtssOverlay.OsdArrSizeOffset, 100000); // slots that do not fit
        var o = Overlay(bad);
        o.Release(quiet: true);
        Assert.Equal(0, o.Warnings);
        Assert.Equal(0u, bad.Busy);

        o.Release(); // not quiet: the same memory is reported
        Assert.Equal(1, o.Warnings);
    }

    [Fact]
    public void After_release_the_next_write_takes_a_slot_again()
    {
        var first = new FakeRtss();
        var mems = new Queue<FakeRtss>(new[] { first, first });
        var o = Overlay(() => mems.Count > 0 ? mems.Dequeue() : null);
        o.TryWrite("a");
        o.Release();
        Assert.True(o.TryWrite("a")); // no 5 s wait after a release
        Assert.Equal("a", first.OsdEx(1));
    }

    [Fact]
    public void A_missing_mapping_is_looked_for_at_most_every_5_seconds()
    {
        int opens = 0;
        FakeRtss? mem = null;
        var o = Overlay(() => { opens++; return mem; });
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.NotRunning, o.State);
        _now += 4999;
        Assert.False(o.TryWrite("x"));
        Assert.Equal(1, opens);

        mem = new FakeRtss();
        _now += 1;
        Assert.True(o.TryWrite("x"));
        Assert.Equal(2, opens);
        Assert.Equal("x", mem.OsdEx(1));
    }

    [Fact]
    public void When_RTSS_goes_away_the_memory_is_dropped_and_a_new_one_is_written_to_after_the_wait()
    {
        var first = new FakeRtss();
        FakeRtss current = first;
        var o = Overlay(() => current);
        Assert.True(o.TryWrite("x"));

        first.Set(RtssOverlay.SignatureOffset, 0xDEAD);
        int writes = first.Writes;
        Assert.False(o.TryWrite("y"));
        Assert.True(first.Disposed);
        Assert.Equal(writes, first.Writes);
        Assert.Equal(RtssState.NotRunning, o.State);

        var second = new FakeRtss();
        current = second;
        Assert.False(o.TryWrite("y")); // not before 5 s
        _now += 5000;
        Assert.True(o.TryWrite("y"));
        Assert.Equal("AmpTray", second.Owner(1));
        Assert.Equal("y", second.OsdEx(1));
    }

    public static IEnumerable<object[]> BadHeaders() => new[]
    {
        // entry size, array offset, array size
        new object[] { 0u, 64u, 8u },                         // no entry size
        new object[] { 511u, 64u, 8u },                       // too small for text and owner
        new object[] { 4607u, 64u, 8u },                      // too small for the long text of this version
        new object[] { (uint)FakeRtss.EntrySize, 64u, 9u },   // one slot past the end
        new object[] { (uint)FakeRtss.EntrySize, 65u, 8u },   // shifted past the end
        new object[] { (uint)FakeRtss.EntrySize, 0u, 2u },    // slots over the header
        new object[] { (uint)FakeRtss.EntrySize, 36u, 2u },   // slots over the busy field
        new object[] { (uint)FakeRtss.EntrySize, 64u, 0u },   // no slots
        new object[] { (uint)FakeRtss.EntrySize, 0xFFFFFFF0u, 8u },
        new object[] { 0xFFFFFFFFu, 64u, 0xFFFFFFFFu },       // would overflow 32 and 64 bits if multiplied carelessly
        new object[] { 0x80000000u, 0x80000000u, 0x80000000u },
    };

    [Theory]
    [MemberData(nameof(BadHeaders))]
    public void A_malformed_header_never_writes_and_never_throws(uint entrySize, uint arrOffset, uint arrSize)
    {
        var mem = new FakeRtss();
        mem.Set(RtssOverlay.OsdEntrySizeOffset, entrySize);
        mem.Set(RtssOverlay.OsdArrOffsetOffset, arrOffset);
        mem.Set(RtssOverlay.OsdArrSizeOffset, arrSize);
        var before = (byte[])mem.Bytes.Clone();
        var o = Overlay(mem);
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.Error, o.State);
        o.Release();
        Assert.Equal(RtssState.Error, o.Probe());
        Assert.Equal(before, mem.Bytes);
        Assert.Equal(0, mem.Writes);
    }

    [Fact]
    public void One_slot_only_means_no_slot_for_us()
    {
        var mem = new FakeRtss(slots: 1);
        var o = Overlay(mem);
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.NoSlot, o.State);
        Assert.Equal(0, mem.Writes);
    }

    [Fact]
    public void Probe_reports_without_writing_or_keeping_the_memory()
    {
        var mem = new FakeRtss();
        var o = Overlay(mem);
        Assert.Equal(RtssState.Running, o.Probe());
        Assert.Equal("2.21", o.Version);
        Assert.Equal(0, mem.Writes);
        Assert.True(mem.Disposed);
        Assert.Equal("", mem.Owner(1));

        Assert.Equal(RtssState.NotRunning, Overlay(() => null).Probe());
        Assert.Equal(RtssState.NotRunning, new RtssOverlay(nowMs: () => 0).Probe()); // the real one: none on this machine, or not Windows
    }

    [Fact]
    public void A_failing_opener_is_not_an_exception()
    {
        var o = Overlay(() => throw new UnauthorizedAccessException());
        Assert.False(o.TryWrite("x"));
        Assert.Equal(RtssState.Error, o.State);
        o.Release();
        Assert.Equal(RtssState.Error, o.Probe());
    }

    // ===== Text as bytes =====

    private static string Decode(byte[] b) => Encoding.Latin1.GetString(b);

    [Fact]
    public void Latin_1_is_kept_and_the_text_ends_with_a_NUL()
    {
        var b = RtssOverlay.Encode("Café 54 °C · é", 64);
        Assert.Equal("Café 54 °C · é\0", Decode(b));
        Assert.Equal(0xE9, b[3]);
        Assert.Equal(0xB0, b[8]);
    }

    [Fact]
    public void What_has_no_byte_becomes_a_question_mark_or_its_plain_letter()
    {
        Assert.Equal("?\0", Decode(RtssOverlay.Encode("ł", 8)));                       // Polish ł has no plain letter to fall back to
        Assert.Equal("Wy?aczenie\0", Decode(RtssOverlay.Encode("Wyłączenie", 64)));    // ą does: a
        Assert.Equal("zazó?c gesla\0", Decode(RtssOverlay.Encode("zażółć gęślą", 64))); // ó is Latin-1 and stays
        Assert.Equal("e\0", Decode(RtssOverlay.Encode("é", 8)));                 // a loose accent is dropped
        Assert.Equal("? ? ?\0", Decode(RtssOverlay.Encode("≥ € 😀", 16)));
        Assert.Equal("a b\0", Decode(RtssOverlay.Encode("a\rb", 16)));
        Assert.Equal("a\nb\tc\0", Decode(RtssOverlay.Encode("a\nb\tc", 16)));
        Assert.Equal("??\0", Decode(RtssOverlay.Encode("\u007F\u0085", 16)));
        Assert.Equal("\0", Decode(RtssOverlay.Encode("", 16)));
    }

    [Fact]
    public void Text_is_cut_to_the_field_less_one_and_a_tag_cut_in_half_is_dropped()
    {
        var b = RtssOverlay.Encode(new string('x', 5000), RtssOverlay.TextExSize);
        Assert.Equal(RtssOverlay.TextExSize, b.Length);
        Assert.Equal(0, b[^1]);
        Assert.All(b.Take(RtssOverlay.TextExSize - 1), c => Assert.Equal((byte)'x', c));

        Assert.Equal("abc\0", Decode(RtssOverlay.Encode("abcdef", 4)));
        Assert.Equal("ab\0", Decode(RtssOverlay.Encode("ab<C=FF0000>red<C>", 8)));
        Assert.Equal("ab<C>cd\0", Decode(RtssOverlay.Encode("ab<C>cdef", 8)));
        Assert.Equal("\0", Decode(RtssOverlay.Encode("abc", 1)));
        Assert.Equal("\0", Decode(RtssOverlay.Encode("abc", 0)));
    }
}
