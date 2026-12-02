namespace DVRTool.Vendors.HikvisionSdk;

/// <summary>
/// Moves the audio of a Hikvision live MPEG program stream onto the video's clock, so
/// LibVLC plays it. Stateful: feed it the stream in order, chunk by chunk.
/// </summary>
/// <remarks>
/// <para>
/// Hikvision IP cameras with audio switched on stamp their audio PES with a PTS taken from a
/// <b>different clock</b> than the pack SCR and the video PTS (which are equal to each other).
/// Measured on the lab recorder 2026-12-02: the audio ran 6.6 h ahead on G.711 cameras and
/// 13.3 h ahead on AAC ones, and the gap is constant within a session. ffmpeg shrugs
/// ("timestamp discontinuity") but LibVLC 3.0.21's ps demuxer does not: depending on whether
/// an audio packet lands ahead of the first video frames, the player decodes nothing at all,
/// or one frame and then "Ended", or a picture that freezes. <c>:no-audio</c> does
/// <b>not</b> help, because the demuxer still reads the audio timestamps. A grid tile showing
/// black, blank or frozen while the recorder's own monitor shows the camera is this.
/// </para>
/// <para>
/// The fix rewrites each audio PTS (and DTS) in place, keeping the gap the stream opened with
/// against the SCR: audio is then offset from the video by whatever it was at the first
/// audio packet, which is near enough for live. If the gap ever jumps by more than
/// <see cref="ReanchorTicks"/> (a camera restarting its audio clock, or the stream buffer
/// dropping chunks), it is measured again. Nothing is inserted or removed and packet lengths
/// never change: bytes that do not parse as a pack or PES header pass through untouched. That
/// includes the SDK's 40-byte <c>IMKH</c> system header.
/// </para>
/// <para>
/// Bytes come back in order, but a header split across two callbacks is held back until the
/// rest arrives, so an output chunk can be a few bytes shorter or longer than its input.
/// Never throws on malformed input.
/// </para>
/// </remarks>
public sealed class PsAudioClockFix
{
    private const long PtsWrap = 1L << 33;

    /// <summary>A re-measure threshold of 10 s, in 90 kHz ticks.</summary>
    public const long ReanchorTicks = 10L * 90_000;

    /// <summary>The longest header this needs to see whole: pack header (14) or PES up to its DTS (19).</summary>
    private const int MaxHeader = 19;

    private byte[] _carry = [];
    private long _payloadLeft;
    private long? _scr;
    private long? _offset;

    /// <summary>Audio packets whose timestamps were rewritten so far.</summary>
    public long AudioPacketsRebased { get; private set; }

    /// <summary>How many times the audio-to-SCR gap was measured (1 in a healthy session).</summary>
    public int Anchors { get; private set; }

    /// <summary>
    /// Processes the next chunk of the stream and returns what can be released now, which
    /// may be empty while a split header waits for its second half.
    /// </summary>
    public byte[] Process(ReadOnlySpan<byte> input)
    {
        byte[] buf;
        if (_carry.Length == 0)
        {
            buf = input.ToArray();
        }
        else
        {
            buf = new byte[_carry.Length + input.Length];
            _carry.CopyTo(buf, 0);
            input.CopyTo(buf.AsSpan(_carry.Length));
        }

        int pos = 0;
        int len = buf.Length;
        int hold = len; // where the released bytes end

        while (pos < len)
        {
            if (_payloadLeft > 0)
            {
                int n = (int)Math.Min(_payloadLeft, len - pos);
                pos += n;
                _payloadLeft -= n;
                continue;
            }

            if (len - pos < 4)
            {
                // Hold the tail only if it could be the start of 00 00 01 xx; anything else
                // goes out now, so ordinary bytes are never delayed to the next callback.
                if (CouldStartCode(buf, pos, len))
                {
                    hold = pos;
                    break;
                }
                pos++;
                continue;
            }

            if (buf[pos] != 0 || buf[pos + 1] != 0 || buf[pos + 2] != 1)
            {
                pos++;
                continue;
            }

            byte sid = buf[pos + 3];
            if (sid == 0xBA)
            {
                if (len - pos < 14)
                {
                    hold = pos;
                    break;
                }
                if ((buf[pos + 4] & 0xC0) != 0x40)
                {
                    pos += 4; // MPEG-1 pack, not something Hikvision sends: leave it alone
                    continue;
                }
                _scr = ReadScr(buf, pos + 4);
                pos += 14;
                _payloadLeft = buf[pos - 1] & 0x07; // stuffing
            }
            else if (sid >= 0xBB)
            {
                if (len - pos < 6)
                {
                    hold = pos;
                    break;
                }
                int pesLength = (buf[pos + 4] << 8) | buf[pos + 5];
                bool audio = sid is >= 0xC0 and <= 0xDF;
                if (audio && pesLength >= 8)
                {
                    int need = Math.Min(MaxHeader, 6 + pesLength);
                    if (len - pos < need)
                    {
                        hold = pos;
                        break;
                    }
                    RebaseAudio(buf, pos, pesLength);
                }
                pos += 6;
                _payloadLeft = pesLength;
            }
            else
            {
                pos += sid == 0xB9 ? 4 : 1; // program end code, or a start code inside payload junk
            }
        }

        // A header that never completes (junk that happens to look like one) must not
        // swallow the stream: past a sane size, release it as-is and move on.
        if (len - hold > 64)
            hold = len;

        _carry = hold < len ? buf[hold..] : [];
        return hold == len ? buf : buf[..hold];
    }

    /// <summary>
    /// Releases whatever is held back waiting for the rest of a header - for the end of the
    /// stream, where no rest is coming.
    /// </summary>
    public byte[] Flush()
    {
        var rest = _carry;
        _carry = [];
        _payloadLeft = 0;
        return rest;
    }

    private static bool CouldStartCode(byte[] b, int pos, int len)
    {
        byte[] prefix = [0, 0, 1];
        for (int i = pos, k = 0; i < len; i++, k++)
            if (b[i] != prefix[k])
                return false;
        return true;
    }

    private void RebaseAudio(byte[] buf, int pos, int pesLength)
    {
        if (_scr is not { } scr)
            return;
        if ((buf[pos + 6] & 0xC0) != 0x80)
            return; // not an MPEG-2 PES header
        int flags = buf[pos + 7] >> 6;
        if ((flags & 0x2) == 0)
            return; // no PTS

        long pts = ReadTimestamp(buf, pos + 9);
        long gap = Wrap(pts - scr);
        if (_offset is not { } offset || Math.Abs(Signed(Wrap(gap - offset))) > ReanchorTicks)
        {
            offset = gap;
            _offset = gap;
            Anchors++;
        }

        WriteTimestamp(buf, pos + 9, Wrap(pts - offset));
        if (flags == 0x3 && 6 + pesLength >= 19)
            WriteTimestamp(buf, pos + 14, Wrap(ReadTimestamp(buf, pos + 14) - offset));
        AudioPacketsRebased++;
    }

    private static long Wrap(long v) => ((v % PtsWrap) + PtsWrap) % PtsWrap;

    private static long Signed(long wrapped) => wrapped >= PtsWrap / 2 ? wrapped - PtsWrap : wrapped;

    /// <summary>The 33-bit SCR base out of an MPEG-2 pack header (bytes after 00 00 01 BA).</summary>
    internal static long ReadScr(byte[] b, int i) =>
        ((long)((b[i] >> 3) & 0x07) << 30) | ((long)(b[i] & 0x03) << 28) | ((long)b[i + 1] << 20) |
        ((long)((b[i + 2] >> 3) & 0x1F) << 15) | ((long)(b[i + 2] & 0x03) << 13) |
        ((long)b[i + 3] << 5) | (long)(b[i + 4] >> 3);

    internal static long ReadTimestamp(byte[] b, int i) =>
        ((long)((b[i] >> 1) & 0x07) << 30) | ((long)b[i + 1] << 22) | ((long)(b[i + 2] >> 1) << 15) |
        ((long)b[i + 3] << 7) | (long)(b[i + 4] >> 1);

    /// <summary>Writes a 33-bit timestamp, keeping the 4-bit prefix and marker bits already there.</summary>
    internal static void WriteTimestamp(byte[] b, int i, long v)
    {
        b[i] = (byte)((b[i] & 0xF0) | (int)(((v >> 30) & 0x07) << 1) | 1);
        b[i + 1] = (byte)((v >> 22) & 0xFF);
        b[i + 2] = (byte)((((v >> 15) & 0x7F) << 1) | 1);
        b[i + 3] = (byte)((v >> 7) & 0xFF);
        b[i + 4] = (byte)(((v & 0x7F) << 1) | 1);
    }
}
