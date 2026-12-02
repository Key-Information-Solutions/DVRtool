using DVRTool.Vendors.HikvisionSdk;
using Xunit;

namespace DVRTool.Tests;

/// <summary>
/// The audio-clock rewrite that lets LibVLC play Hikvision cameras with audio on. The
/// streams here are synthetic, shaped like the lab recorder's 2026-12-02 sub streams: pack
/// SCR == video PTS, audio PTS on a clock 13.3 h ahead (AAC cameras).
/// </summary>
public class PsAudioClockFixTests
{
    private const long AacGap = 4_294_793_970; // 6795128160 - 2500334190, from the ch 2 capture

    private static byte[] Pack(long scr)
    {
        var b = new byte[14];
        b[2] = 1; b[3] = 0xBA;
        b[4] = (byte)(0x44 | (((scr >> 30) & 7) << 3) | ((scr >> 28) & 3));
        b[5] = (byte)(scr >> 20);
        b[6] = (byte)(0x04 | (((scr >> 15) & 0x1F) << 3) | ((scr >> 13) & 3));
        b[7] = (byte)(scr >> 5);
        b[8] = (byte)(0x04 | ((scr & 0x1F) << 3));
        b[9] = 0x01; b[10] = 0x02; b[11] = 0x8F; b[12] = 0x63; b[13] = 0xF8; // mux rate, 0 stuffing
        return b;
    }

    private static byte[] Pes(byte sid, long pts, int payload, long? dts = null)
    {
        int hdr = dts is null ? 5 : 10;
        int pesLength = 3 + hdr + payload;
        var b = new byte[6 + pesLength];
        b[2] = 1; b[3] = sid;
        b[4] = (byte)(pesLength >> 8); b[5] = (byte)pesLength;
        b[6] = 0x80;
        b[7] = (byte)(dts is null ? 0x80 : 0xC0);
        b[8] = (byte)hdr;
        b[9] = (byte)(dts is null ? 0x20 : 0x30);
        PsAudioClockFix.WriteTimestamp(b, 9, pts);
        if (dts is { } d)
        {
            b[14] = 0x10;
            PsAudioClockFix.WriteTimestamp(b, 14, d);
        }
        for (int i = 9 + hdr; i < b.Length; i++)
            b[i] = (byte)(i * 7); // payload that is not all zeros
        return b;
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>Every (stream id, PTS) in a PS byte string, the way a demuxer would see it.</summary>
    private static List<(byte Sid, long Pts)> Timestamps(byte[] d)
    {
        var list = new List<(byte, long)>();
        int i = 0;
        while (i + 6 <= d.Length)
        {
            if (d[i] != 0 || d[i + 1] != 0 || d[i + 2] != 1) { i++; continue; }
            byte sid = d[i + 3];
            if (sid == 0xBA) { i += 14 + (d[i + 13] & 7); continue; }
            if (sid < 0xBB) { i++; continue; }
            int len = (d[i + 4] << 8) | d[i + 5];
            if ((d[i + 7] & 0x80) != 0)
                list.Add((sid, PsAudioClockFix.ReadTimestamp(d, i + 9)));
            i += 6 + len;
        }
        return list;
    }

    private static byte[] Stream(long scr0, long gap)
    {
        // Three frames at 20 fps (4500 ticks), audio packets at ~21 ms (1890 ticks).
        var parts = new List<byte[]>();
        for (int f = 0; f < 3; f++)
        {
            long scr = scr0 + f * 4500;
            parts.Add(Pack(scr));
            parts.Add(Pes(0xE0, scr, 300));
            parts.Add(Pes(0xBD, scr, 20));
            parts.Add(Pes(0xC0, scr + gap, 160));
            parts.Add(Pes(0xC0, scr + gap + 1890, 160));
        }
        return Concat(parts.ToArray());
    }

    [Fact]
    public void Audio_lands_on_the_video_clock_and_video_is_untouched()
    {
        var input = Stream(2_500_334_190, AacGap);
        var fix = new PsAudioClockFix();

        var output = fix.Process(input);

        Assert.Equal(input.Length, output.Length);
        var ts = Timestamps(output);
        Assert.Equal(Timestamps(input).Where(t => t.Sid != 0xC0), ts.Where(t => t.Sid != 0xC0));
        Assert.Equal(
            [2_500_334_190, 2_500_336_080, 2_500_338_690, 2_500_340_580, 2_500_343_190, 2_500_345_080],
            ts.Where(t => t.Sid == 0xC0).Select(t => t.Pts));
        Assert.Equal(6, fix.AudioPacketsRebased);
        Assert.Equal(1, fix.Anchors);
    }

    [Fact]
    public void Payload_bytes_never_change()
    {
        var input = Stream(1_000_000, AacGap);
        var output = new PsAudioClockFix().Process(input);

        // Only the 5 PTS bytes of each audio packet may differ.
        int differing = input.Zip(output).Count(p => p.First != p.Second);
        Assert.InRange(differing, 1, 6 * 5);
    }

    [Fact]
    public void Splitting_the_stream_at_any_byte_gives_the_same_result()
    {
        var input = Stream(2_500_334_190, AacGap);
        var whole = new PsAudioClockFix().Process(input);

        for (int cut = 1; cut < input.Length; cut++)
        {
            var fix = new PsAudioClockFix();
            var joined = Concat(fix.Process(input.AsSpan(0, cut)), fix.Process(input.AsSpan(cut)));
            Assert.Equal(whole, joined);
        }
    }

    [Fact]
    public void Byte_at_a_time_gives_the_same_result()
    {
        var input = Stream(2_500_334_190, AacGap);
        var whole = new PsAudioClockFix().Process(input);

        var fix = new PsAudioClockFix();
        var output = new List<byte>();
        foreach (var b in input)
            output.AddRange(fix.Process([b]));
        Assert.Equal(whole, output.ToArray());
    }

    [Fact]
    public void The_sdk_system_header_and_junk_pass_through()
    {
        // 40 bytes standing in for the SDK's IMKH header, including a stray 00 00 01 10.
        var imkh = new byte[40];
        "IMKH"u8.CopyTo(imkh);
        imkh[20] = 0; imkh[21] = 0; imkh[22] = 1; imkh[23] = 0x10;
        var input = Concat(imkh, Stream(5_000_000, AacGap));

        var output = new PsAudioClockFix().Process(input);

        Assert.Equal(imkh, output[..40]);
        Assert.Equal(input.Length, output.Length);
        Assert.All(Timestamps(output).Where(t => t.Sid == 0xC0), t => Assert.InRange(t.Pts, 5_000_000, 5_020_000));
    }

    [Fact]
    public void Audio_before_any_pack_header_is_left_alone()
    {
        var input = Pes(0xC0, 123_456_789, 50);
        var output = new PsAudioClockFix().Process(input);
        Assert.Equal(input, output);
    }

    [Fact]
    public void Dts_moves_with_the_pts()
    {
        long scr = 900_000;
        var input = Concat(Pack(scr), Pes(0xC0, scr + AacGap + 10, 40, dts: scr + AacGap));

        var output = new PsAudioClockFix().Process(input);

        int pes = 14;
        Assert.Equal(scr, PsAudioClockFix.ReadTimestamp(output, pes + 9));
        Assert.Equal(scr - 10, PsAudioClockFix.ReadTimestamp(output, pes + 14));
    }

    [Fact]
    public void Rebasing_wraps_at_33_bits()
    {
        long scr = (1L << 33) - 900; // video about to wrap
        var input = Concat(Pack(scr), Pes(0xC0, (scr + AacGap) % (1L << 33), 40),
            Pack(scr + 4500 - (1L << 33)), Pes(0xC0, (scr + AacGap + 4500) % (1L << 33), 40));

        var output = new PsAudioClockFix().Process(input);

        var audio = Timestamps(output).Where(t => t.Sid == 0xC0).Select(t => t.Pts).ToArray();
        Assert.Equal([scr, scr + 4500 - (1L << 33)], audio);
    }

    [Fact]
    public void A_jump_in_the_audio_clock_is_measured_again()
    {
        long scr = 10_000_000;
        var input = Concat(
            Pack(scr), Pes(0xC0, scr + AacGap, 40),
            Pack(scr + 4500), Pes(0xC0, scr + 4500 + 77_000_000, 40)); // camera restarted its audio clock

        var fix = new PsAudioClockFix();
        var audio = Timestamps(fix.Process(input)).Where(t => t.Sid == 0xC0).Select(t => t.Pts).ToArray();

        Assert.Equal([scr, scr + 4500], audio);
        Assert.Equal(2, fix.Anchors);
    }

    [Fact]
    public void A_header_that_never_completes_does_not_hold_the_stream()
    {
        var fix = new PsAudioClockFix();
        Assert.Empty(fix.Process([0, 0, 1, 0xC0, 0x00])); // waiting for the length byte

        // Junk ending in zeros: all but the last 2 bytes (which could begin 00 00 01) come
        // out at once; Flush hands back the rest. Nothing is lost.
        var released = fix.Process(new byte[100]);
        Assert.Equal(103, released.Length);
        Assert.Equal(2, fix.Flush().Length);
    }

    [Fact]
    public void Ordinary_bytes_are_never_held_back()
    {
        var fix = new PsAudioClockFix();
        Assert.Equal(new byte[] { 1, 2, 3 }, fix.Process([1, 2, 3]));
        Assert.Equal(new byte[] { 0x7F, 0, 1 }, fix.Process([0x7F, 0, 1])); // 0 1 cannot start 00 00 01
        Assert.Equal(new byte[] { 9 }, fix.Process([9, 0, 0]));            // 00 00 might
        Assert.Equal(new byte[] { 0, 0, 5 }, fix.Process([5]));
    }
}
