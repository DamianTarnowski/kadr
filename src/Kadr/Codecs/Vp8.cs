using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>
/// Lossy WebP: one key frame of VP8 (RFC 6386). A row of macroblocks at a time is read, predicted, corrected, smoothed at the block edges and
/// turned into RGB, so nothing but the finished picture grows with the photo's height.
/// </summary>
internal sealed class Vp8
{
    // Prediction modes. The first four serve whole blocks as well, where Up and Across copy without smoothing.
    private const int Dc = 0, Motion = 1, Up = 2, Across = 3, LeftDown = 4, RightDown = 5, UpRight = 6, UpLeft = 7, AcrossDown = 8, AcrossUp = 9;

    private const int Tail = 8;    // finished rows kept above the current macroblocks
    private const int Border = 16; // columns on both sides of the planes
    private const int Contexts = 9; // for every macroblock: 4 luma, 2 blue, 2 red, 1 for the averages

    internal static ReadOnlySpan<byte> ZigZag => [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];

    // Where the chances for each position start: bands of 3 contexts with 11 numbers. The last one is never used, only looked up.
    internal static ReadOnlySpan<byte> Bands => [0, 33, 66, 99, 198, 132, 165, 198, 198, 198, 198, 198, 198, 198, 198, 231, 0];

    private readonly record struct Smoothing(int Level, int Interior, int Variance);

    private readonly int _width, _height, _wide, _high, _stride;
    private readonly byte[] _luma, _chroma;       // blue on the left, red on the right
    private readonly byte[] _lumaBelow, _chromaBelow, _lumaKept, _chromaKept;
    private readonly byte[] _blueLine, _redLine; // colours of one row at full width
    private readonly byte[] _modesAbove, _above;
    private readonly byte[] _chances = Vp8Tables.Coefficients.ToArray();
    private readonly int[][] _steps = [new int[6], new int[6], new int[6], new int[6]]; // averages, luma, chroma: first and others
    private readonly Smoothing[] _smoothing = new Smoothing[8]; // by segment, then whether the blocks are small
    private readonly (byte Kind, bool Inside)[] _edges;
    private readonly int _red; // from a blue pixel to the red one of the same place

    private Vp8(int width, int height)
    {
        (_width, _height, _wide, _high) = (width, height, width + 15 >> 4, height + 15 >> 4);
        _stride = _wide * 16 + 2 * Border;
        _red = _wide * 8 + Border / 2;
        (_luma, _chroma) = (new byte[_stride * (Tail + 16)], new byte[_stride * (Tail + 8)]);
        (_lumaBelow, _chromaBelow, _lumaKept, _chromaKept) = (new byte[_stride], new byte[_stride], new byte[_stride], new byte[_stride]);
        (_modesAbove, _above) = (new byte[_wide * 4], new byte[_wide * Contexts]);
        _edges = new (byte, bool)[_wide];
        (_blueLine, _redLine) = (new byte[_width + 1], new byte[_width + 1]); // an odd width gives one too many
    }

    /// <summary>So many bytes a writer leaves behind the last decision: the reader looks ahead.</summary>
    private const int Padding = 3;

    /// <summary>Whether the header is that of a picture this size, and the file long enough to hold one.</summary>
    [MethodImpl(Lanes.Hot)]
    public static bool Fits(ReadOnlySpan<byte> data, int width, int height)
    {
        if (data.Length < 10 || !data[3..6].SequenceEqual((ReadOnlySpan<byte>)[0x9D, 0x01, 0x2A])) return false;
        if ((BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3FFF) != width || (BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3FFF) != height) return false;
        var tag = Tag(data);
        // A key frame, of a known profile, meant to be shown.
        if ((tag & 1) != 0 || (tag >> 1 & 7) > 3 || (tag & 16) == 0 || tag >> 5 > data.Length - 10) return false;
        // The modes of a macroblock have fixed chances and take more than three bits even in the cheapest case. Two leave room for rounding.
        return (width + 15L >> 4) * (height + 15 >> 4) <= (tag >> 5) * 4L;
    }

    private static int Tag(ReadOnlySpan<byte> data) => data[0] | data[1] << 8 | data[2] << 16;

    /// <summary>
    /// Writes red, green and blue into <paramref name="rgba"/>. The fourth byte is set to 255 when <paramref name="opaque"/> and left alone otherwise.
    /// False for a damaged file and for one that is not of the given size.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static bool Decode(ReadOnlySpan<byte> data, int width, int height, Span<byte> rgba, bool opaque, out bool spare, CancellationToken ct)
    {
        spare = false;
        if (!Fits(data, width, height)) return false;
        var first = Tag(data) >> 5;
        return new Vp8(width, height).Read(data.Slice(10, first), data[(10 + first)..], rgba, opaque, out spare, ct);
    }

    [MethodImpl(Lanes.Hot)]
    private bool Read(ReadOnlySpan<byte> first, ReadOnlySpan<byte> rest, Span<byte> rgba, bool opaque, out bool spare, CancellationToken ct)
    {
        spare = false;
        var header = new BoolReader(first);
        header.Bits(2); // colour space and clamping make no difference to a decoder that always clamps

        Span<byte> segmentChances = [255, 255, 255];
        Span<int> segmentStep = stackalloc int[4], segmentLevel = stackalloc int[4];
        segmentStep.Clear();
        segmentLevel.Clear();
        bool segments = header.Bit(128), ownSegment = false, absolute = false;
        if (segments)
        {
            ownSegment = header.Bit(128);
            if (header.Bit(128))
            {
                absolute = header.Bit(128);
                foreach (ref var step in segmentStep) step = header.Optional(7);
                foreach (ref var level in segmentLevel) level = header.Optional(6);
            }
            if (ownSegment) foreach (ref var chance in segmentChances) chance = header.Bit(128) ? (byte)header.Bits(8) : (byte)255;
        }

        var simple = header.Bit(128);
        var (frameLevel, sharpness) = (header.Bits(6), header.Bits(3));
        int always = 0, whenSmall = 0;
        if (header.Bit(128) && header.Bit(128))
            for (var i = 0; i < 8; i++)
            {
                var change = header.Optional(6);
                if (i == 0) always = change;      // the others concern frames predicted from earlier ones
                if (i == 4) whenSmall = change;
            }

        var parts = 1 << header.Bits(2);
        if (rest.Length < 3 * (parts - 1)) return false;
        var states = new (int Start, int Length, BoolReader.State State)[parts];
        var next = 3 * (parts - 1);
        for (var i = 0; i < parts; i++)
        {
            var length = i == parts - 1 ? rest.Length - next : Math.Min(rest[i * 3] | rest[i * 3 + 1] << 8 | rest[i * 3 + 2] << 16, rest.Length - next);
            states[i] = (next, length, BoolReader.State.Start);
            next += length;
        }

        var index = header.Bits(7);
        var (lumaFirst, averageFirst, averageOther, chromaFirst, chromaOther) = (header.Optional(4), header.Optional(4), header.Optional(4), header.Optional(4), header.Optional(4));
        for (var s = 0; s < 4; s++)
        {
            var q = segments ? segmentStep[s] + (absolute ? 0 : index) : index;
            _steps[s][0] = Vp8Tables.DcSteps[Math.Clamp(q + averageFirst, 0, 127)] * 2;
            _steps[s][1] = Math.Max(Vp8Tables.AcSteps[Math.Clamp(q + averageOther, 0, 127)] * 155 / 100, 8);
            _steps[s][2] = Vp8Tables.DcSteps[Math.Clamp(q + lumaFirst, 0, 127)];
            _steps[s][3] = Vp8Tables.AcSteps[Math.Clamp(q, 0, 127)];
            _steps[s][4] = Math.Min((int)Vp8Tables.DcSteps[Math.Clamp(q + chromaFirst, 0, 127)], 132);
            _steps[s][5] = Vp8Tables.AcSteps[Math.Clamp(q + chromaOther, 0, 127)];
            for (var small = 0; small < 2; small++)
            {
                var level = Math.Clamp((segments ? segmentLevel[s] + (absolute ? 0 : frameLevel) : frameLevel) + always + small * whenSmall, 0, 63);
                var interior = sharpness == 0 ? level : Math.Min(level >> (sharpness > 4 ? 2 : 1), 9 - sharpness);
                _smoothing[s * 2 + small] = new(frameLevel == 0 ? 0 : level, Math.Max(interior, 1), level >= 40 ? 2 : level >= 15 ? 1 : 0);
            }
        }

        header.Bit(128); // whether later frames keep the chances
        for (var i = 0; i < _chances.Length; i++) if (header.Bit(Vp8Tables.CoefficientUpdates[i])) _chances[i] = (byte)header.Bits(8);
        var skips = header.Bit(128) ? header.Bits(8) : -1;

        Span<byte> modes = stackalloc byte[16], modesLeft = stackalloc byte[4], left = stackalloc byte[Contexts];
        Span<short> coefficients = stackalloc short[24 * 16];
        Span<byte> kinds = stackalloc byte[24];
        for (var row = 0; row < _high; row++)
        {
            ct.ThrowIfCancellationRequested();
            ref var part = ref states[row & parts - 1];
            var tokens = new BoolReader(rest.Slice(part.Start, part.Length), part.State);
            modesLeft.Clear();
            left.Clear();
            Surround(row);
            for (var x = 0; x < _wide; x++)
            {
                var segment = !ownSegment ? 0 : header.Bit(segmentChances[0]) ? header.Bit(segmentChances[2]) ? 3 : 2 : header.Bit(segmentChances[1]) ? 1 : 0;
                var empty = skips >= 0 && header.Bit(skips);
                var small = !header.Bit(145);
                var above = _modesAbove.AsSpan(x * 4, 4);
                if (small && header.Left > MostBytes) SmallModes<Far>(ref header, above, modesLeft, modes);
                else if (small) SmallModes<Near>(ref header, above, modesLeft, modes);
                else
                {
                    modes[0] = (byte)(header.Bit(156) ? header.Bit(128) ? Motion : Across : header.Bit(163) ? Up : Dc);
                    above.Fill(modes[0]);
                    modesLeft.Fill(modes[0]);
                }
                var chromaMode = !header.Bit(142) ? Dc : !header.Bit(114) ? Up : header.Bit(183) ? Motion : Across;

                var contexts = _above.AsSpan(x * Contexts, Contexts);
                var any = false;
                if (!empty)
                {
                    coefficients.Clear();
                    any = Residue(ref tokens, contexts, left, small, _steps[segment], coefficients, kinds);
                }
                else
                {
                    // The averages keep their context when there are none in this macroblock.
                    contexts[..(small ? 8 : 9)].Clear();
                    left[..(small ? 8 : 9)].Clear();
                }
                if (!any) kinds.Clear();

                Rebuild(x, row, small, modes, chromaMode, coefficients, kinds);
                _edges[x] = ((byte)(segment * 2 + (small ? 1 : 0)), small || any);
            }
            if (header.Ended || tokens.Ended) return false;
            part.State = tokens.Save();
            Finish(row, simple, rgba, opaque);
        }
        spare = header.Rest > Padding;
        foreach (var part in states) spare |= new BoolReader(rest.Slice(part.Start, part.Length), part.State).Rest > Padding;
        return true;
    }

    /// <summary>The modes of sixteen small blocks. Each one depends on those above and to the left, which <paramref name="above"/> and <paramref name="left"/> keep.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void SmallModes<T>(ref BoolReader reader, Span<byte> above, scoped Span<byte> left, scoped Span<byte> modes) where T : struct, IDistance
    {
        var data = reader.Take(out var at, out var window, out var count, out var range);
        var ended = false;
        for (var i = 0; i < 16; i++)
        {
            More<T>(data, ref at, ref window, ref count);
            var chances = Vp8Tables.SmallModes.Slice(above[i & 3] * 90 + left[i >> 2] * 9, 9);
            int mode;
            if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[0])) mode = Dc;
            else if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[1])) mode = Motion;
            else if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[2])) mode = Up;
            else if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[3]))
            {
                if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[4])) mode = Across;
                else mode = Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[5]) ? UpRight : RightDown;
            }
            else if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[6])) mode = LeftDown;
            else if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[7])) mode = UpLeft;
            else mode = Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[8]) ? AcrossUp : AcrossDown;
            modes[i] = above[i & 3] = left[i >> 2] = (byte)mode;
        }
        reader.Put(at, window, count, range, ended);
    }

    /// <summary>
    /// All coefficients of a macroblock, already multiplied by their steps. <paramref name="kinds"/> says for each block whether it has none (0),
    /// only the first (1) or more (2). False when nothing is left to correct.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private bool Residue(ref BoolReader reader, Span<byte> above, scoped Span<byte> left, bool small, int[] steps, scoped Span<short> into, scoped Span<byte> kinds)
    {
        var (type, first) = (3, 0);
        if (!small)
        {
            // The averages of the sixteen luma blocks come first, transformed once more.
            Span<short> averages = stackalloc short[16];
            averages.Clear();
            var used = Block(ref reader, 1, above[8] + left[8], 0, steps[0], steps[1], averages);
            above[8] = left[8] = used > 0 ? (byte)1 : (byte)0;
            if (used > 0) SpreadAverages(averages, into);
            (type, first) = (0, 1);
        }
        var any = 0;
        for (var i = 0; i < 24; i++)
        {
            // Luma has four blocks in a row, each chroma two.
            var (column, line) = i < 16 ? (i & 3, i >> 2) : (4 + (i - 16 >> 2) * 2 + (i & 1), 4 + (i - 16 >> 2) * 2 + (i >> 1 & 1));
            if (i == 16) (type, first) = (2, 0);
            var block = into.Slice(i * 16, 16);
            var used = Block(ref reader, type, above[column] + left[line], first, steps[i < 16 ? 2 : 4], steps[i < 16 ? 3 : 5], block);
            above[column] = left[line] = used > first ? (byte)1 : (byte)0;
            any |= kinds[i] = used > 1 ? (byte)2 : block[0] != 0 ? (byte)1 : (byte)0;
        }
        return any != 0;
    }

    /// <summary>One block of coefficients, of which <paramref name="context"/> neighbours have some. Returns the place after the last one that is not zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Block(ref BoolReader reader, int type, int context, int first, int firstStep, int step, scoped Span<short> into)
    {
        ReadOnlySpan<byte> chances = _chances.AsSpan(type * 264 + Bands[first] + context * 11);
        if (reader.Left <= MostBytes) return reader.Bit(chances[0]) ? Block<Near>(ref reader, type, context, first, firstStep, step, into) : first;
        // Many blocks are empty, which the first decision tells.
        var data = reader.Take(out var at, out var window, out var count, out var range);
        var ended = false;
        More<Far>(data, ref at, ref window, ref count);
        var any = Bit<Far>(data, ref at, ref window, ref count, ref range, ref ended, chances[0]);
        reader.Put(at, window, count, range, false);
        return any ? Block<Far>(ref reader, type, context, first, firstStep, step, into) : first;
    }

    /// <summary>More than one block can take: 16 coefficients of at most 20 decisions with 7 bits each.</summary>
    private const int MostBytes = 320;

    private interface IDistance;

    /// <summary>The end of the data is too far to matter. The reader is then filled up at fixed places, without a question and without a call.</summary>
    private readonly struct Far : IDistance;

    /// <summary>The data may end within the block, so every decision has to look.</summary>
    private readonly struct Near : IDistance;

    /// <summary>The block after the first decision, which said that it is not empty.</summary>
    [MethodImpl(Lanes.Hot)]
    private int Block<T>(ref BoolReader reader, int type, int context, int first, int firstStep, int step, scoped Span<short> into) where T : struct, IDistance
    {
        ReadOnlySpan<byte> chances = _chances.AsSpan(type * 264, 264), bands = Bands, order = ZigZag;
        into = into[..16];
        // Most of the time of a decoder passes here, so the reader is taken apart: these variables stay in registers.
        var data = reader.Take(out var at, out var window, out var count, out var range);
        var ended = false;
        var n = first;
        var p = bands[n] + context * 11;
        More<T>(data, ref at, ref window, ref count);
        do
        {
            while (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[p + 1]))
            {
                if (++n == 16) goto end;
                p = bands[n];
                More<T>(data, ref at, ref window, ref count);
            }
            More<T>(data, ref at, ref window, ref count); // which leads to the next coefficient
            var value = 1;
            var next = bands[n + 1];
            if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[p + 2])) p = next + 11;
            else
            {
                if (!Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[p + 3]))
                {
                    value = 2;
                    if (Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[p + 4])) value = Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[p + 5]) ? 4 : 3;
                }
                else
                {
                    reader.Put(at, window, count, range, ended);
                    value = Large(ref reader, chances.Slice(p, 11));
                    reader.Take(out at, out window, out count, out range);
                    More<T>(data, ref at, ref window, ref count);
                }
                p = next + 22;
            }
            value *= n > 0 ? step : firstStep;
            // The sign comes with even chances. No processor can guess it, so there is no jump here; the range then always doubles.
            if (typeof(T) == typeof(Near) && count < 0) (at, window, count, ended) = BoolReader.Load(data, at, window, count);
            var split = range + 1 >> 1;
            var minus = (int)(split - 1 - (uint)(window >> 56)) >> 31;
            window = window - ((ulong)(split & (uint)minus) << 56) << 1;
            range = (range - 1 + (uint)minus | 1) + 1;
            count--;
            into[order[n]] = (short)((value ^ minus) - minus);
        }
        while (++n < 16 && Bit<T>(data, ref at, ref window, ref count, ref range, ref ended, chances[p]));
        end:
        reader.Put(at, window, count, range, ended);
        return n;
    }

    /// <summary>Fills the reader up, which is then enough for seven decisions.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void More<T>(ReadOnlySpan<byte> data, ref int at, ref ulong window, ref int count) where T : struct, IDistance
    {
        if (typeof(T) == typeof(Near)) return;
        window |= BinaryPrimitives.ReadUInt64BigEndian(data[at..]) >> count + 8;
        at += 55 - count >> 3;
        count += 55 - count & ~7;
    }

    /// <summary>The same as <see cref="BoolReader.Bit"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Bit<T>(ReadOnlySpan<byte> data, ref int at, ref ulong window, ref int count, ref uint range, ref bool ended, int chance) where T : struct, IDistance
    {
        if (typeof(T) == typeof(Near)) return Careful(data, ref at, ref window, ref count, ref range, ref ended, chance);
        var split = range * (uint)chance + (256 - (uint)chance) >> 8; // 1 + ((range - 1) * chance >> 8) in fewer steps that wait for each other
        var bound = (ulong)split << 56;
        // Both ways end on their own, so that the caller jumps once and not twice.
        if (window >= bound)
        {
            range -= split;
            var shift = BitOperations.LeadingZeroCount(range) - 24;
            window = window - bound << shift;
            range <<= shift;
            count -= shift;
            return true;
        }
        else
        {
            var shift = BitOperations.LeadingZeroCount(split) - 24;
            window <<= shift;
            range = split << shift;
            count -= shift;
            return false;
        }
    }

    /// <summary>One decision near the end of the data. It is a call, so that code used for the last few bytes stays small and costs little to compile.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Careful(ReadOnlySpan<byte> data, ref int at, ref ulong window, ref int count, ref uint range, ref bool ended, int chance)
    {
        if (count < 0) (at, window, count, ended) = BoolReader.Load(data, at, window, count);
        return Bit<Far>(data, ref at, ref window, ref count, ref range, ref ended, chance);
    }

    /// <summary>The rest of a coefficient larger than four.</summary>
    [MethodImpl(Lanes.Hot)]
    private static int Large(ref BoolReader reader, ReadOnlySpan<byte> chances)
    {
        if (!reader.Bit(chances[6])) return !reader.Bit(chances[7]) ? 5 + reader.One(159) : 7 + 2 * reader.One(165) + reader.One(145);
        var high = reader.One(chances[8]);
        var size = 2 * high + reader.One(chances[9 + high]);
        var value = 0;
        foreach (var chance in Digits(size)) value += value + reader.One(chance);
        return value + 3 + (8 << size);
    }

    /// <summary>The chances of the extra digits of the four largest kinds of coefficients.</summary>
    internal static ReadOnlySpan<byte> Digits(int size) => size switch
    {
        0 => [173, 148, 140],
        1 => [176, 155, 140, 135],
        2 => [180, 157, 141, 134, 130],
        _ => [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129],
    };

    /// <summary>The inverse Walsh-Hadamard transform. Each result is the first coefficient of one luma block.</summary>
    [MethodImpl(Lanes.Hot)]
    internal static void SpreadAverages(ReadOnlySpan<short> averages, Span<short> into)
    {
        Span<int> middle = stackalloc int[16];
        for (var i = 0; i < 4; i++)
        {
            var (a, b) = (averages[i] + averages[12 + i], averages[4 + i] + averages[8 + i]);
            var (c, d) = (averages[4 + i] - averages[8 + i], averages[i] - averages[12 + i]);
            (middle[i], middle[4 + i], middle[8 + i], middle[12 + i]) = (a + b, c + d, a - b, d - c);
        }
        for (var i = 0; i < 16; i += 4)
        {
            var (a, b) = (middle[i] + middle[i + 3] + 3, middle[i + 1] + middle[i + 2]);
            var (c, d) = (middle[i + 1] - middle[i + 2], middle[i] - middle[i + 3] + 3);
            (into[i * 16], into[i * 16 + 16], into[i * 16 + 32], into[i * 16 + 48]) = ((short)(a + b >> 3), (short)(c + d >> 3), (short)(a - b >> 3), (short)(d - c >> 3));
        }
    }

    // ---- Prediction and correction ----

    /// <summary>
    /// Puts around the new row what prediction expects there. Above lies the last row as it was before smoothing; its smoothed form is set aside.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private void Surround(int row)
    {
        var lumaAbove = _luma.AsSpan((Tail - 1) * _stride, _stride);
        var chromaAbove = _chroma.AsSpan((Tail - 1) * _stride, _stride);
        lumaAbove.CopyTo(_lumaKept);
        chromaAbove.CopyTo(_chromaKept);
        if (row == 0)
        {
            lumaAbove.Fill(127);
            chromaAbove.Fill(127);
        }
        else
        {
            _lumaBelow.CopyTo(lumaAbove);
            _chromaBelow.CopyTo(chromaAbove);
            lumaAbove.Slice(Border + _wide * 16, 4).Fill(lumaAbove[Border + _wide * 16 - 1]);
        }
        var blue = Border / 2;
        for (var y = row == 0 ? Tail : Tail - 1; y < Tail + 16; y++)
        {
            _luma[y * _stride + Border - 1] = 129;
            if (y < Tail + 8) _chroma[y * _stride + blue - 1] = _chroma[y * _stride + blue + _red - 1] = 129;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private void Rebuild(int x, int row, bool small, ReadOnlySpan<byte> modes, int chromaMode, ReadOnlySpan<short> coefficients, ReadOnlySpan<byte> kinds)
    {
        var at = Tail * _stride + Border + x * 16;
        Span<byte> luma = _luma;
        if (small)
        {
            // Blocks at the right edge look at the pixels above the next macroblock, also in the lower rows, where nothing is ready yet.
            var corner = luma.Slice(at - _stride + 16, 4);
            for (var y = 3; y < 12; y += 4) corner.CopyTo(luma[(at + y * _stride + 16)..]);
        }
        else PredictWhole(luma, at, _stride, 16, modes[0], row > 0, x > 0);
        for (var i = 0; i < 16; i++)
        {
            var place = at + (i >> 2) * 4 * _stride + (i & 3) * 4;
            if (small) PredictSmall(luma, place, _stride, modes[i]);
            if (kinds[i] != 0) Correct(coefficients.Slice(i * 16, 16), kinds[i], luma, place, _stride);
        }
        at = Tail * _stride + Border / 2 + x * 8;
        for (var plane = 0; plane < 2; plane++, at += _red)
        {
            PredictWhole(_chroma, at, _stride, 8, chromaMode, row > 0, x > 0);
            for (var i = 0; i < 4; i++)
            {
                var block = 16 + plane * 4 + i;
                if (kinds[block] != 0) Correct(coefficients.Slice(block * 16, 16), kinds[block], _chroma, at + (i >> 1) * 4 * _stride + (i & 1) * 4, _stride);
            }
        }
    }

    [MethodImpl(Lanes.Hot)]
    internal static void PredictWhole(Span<byte> plane, int at, int stride, int size, int mode, bool hasAbove, bool hasLeft)
    {
        var above = plane.Slice(at - stride, size);
        switch (mode)
        {
            case Dc:
                var (sum, shift) = (0, size == 16 ? 3 : 2);
                if (hasAbove) foreach (var value in above) sum += value;
                if (hasLeft) for (var y = 0; y < size; y++) sum += plane[at + y * stride - 1];
                if (hasAbove) shift++;
                if (hasLeft) shift++;
                var average = hasAbove || hasLeft ? (byte)(sum + (1 << shift - 1) >> shift) : (byte)128;
                for (var y = 0; y < size; y++) plane.Slice(at + y * stride, size).Fill(average);
                break;
            case Up:
                for (var y = 0; y < size; y++) above.CopyTo(plane[(at + y * stride)..]);
                break;
            case Across:
                for (var y = 0; y < size; y++) plane.Slice(at + y * stride, size).Fill(plane[at + y * stride - 1]);
                break;
            default:
                int corner = plane[at - stride - 1];
                for (var x = 0; x < size; x += 8)
                {
                    var eight = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(above[x..])).AsByte()).AsInt16();
                    for (var y = 0; y < size; y++)
                    {
                        var moved = eight + Vector128.Create((short)(plane[at + y * stride - 1] - corner));
                        BinaryPrimitives.WriteUInt64LittleEndian(plane[(at + y * stride + x)..], Lanes.Pack(moved, moved).AsUInt64().ToScalar());
                    }
                }
                break;
        }
    }

    /// <summary>One of the ten ways to guess 4×4 pixels from those above and to the left.</summary>
    [MethodImpl(Lanes.Hot)]
    internal static void PredictSmall(Span<byte> plane, int at, int stride, int mode)
    {
        // The edge as one line: up the left side (0 to 3), the corner (4), then along the top and beyond it (5 to 12).
        var left = plane[at + 3 * stride - 1] | (uint)plane[at + 2 * stride - 1] << 8 | (uint)plane[at + stride - 1] << 16 | (uint)plane[at - 1] << 24;
        var above = plane.Slice(at - stride - 1, 12);
        uint row0, row1, row2, row3;
        if (mode == Dc)
        {
            var top = BinaryPrimitives.ReadUInt32LittleEndian(above[1..]);
            var pairs = (left & 0xFF00FF) + (left >> 8 & 0xFF00FF) + (top & 0xFF00FF) + (top >> 8 & 0xFF00FF);
            row0 = row1 = row2 = row3 = ((pairs & 0xFFFF) + (pairs >> 16) + 4 >> 3) * 0x01010101;
        }
        else if (mode == Motion)
        {
            var top = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(above[1..])).AsByte()).AsInt16() - Vector128.Create((short)above[0]);
            var upper = Lanes.Pack(top + Vector128.Create((short)(left >> 24)), top + Vector128.Create((short)(left >> 16 & 0xFF))).AsUInt32();
            var lower = Lanes.Pack(top + Vector128.Create((short)(left >> 8 & 0xFF)), top + Vector128.Create((short)(left & 0xFF))).AsUInt32();
            (row0, row1, row2, row3) = (upper[0], upper[2], lower[0], lower[2]);
        }
        else
        {
            var edge = Vector128.Create(left | (ulong)BinaryPrimitives.ReadUInt32LittleEndian(above) << 32, BinaryPrimitives.ReadUInt64LittleEndian(above[4..])).AsByte();
            if (mode == LeftDown) edge = edge.WithElement(13, above[8]); // nothing lies beyond the last one, so it counts again
            var next = Vector128.Shuffle(edge, Vector128.Create((byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 15));
            var second = Vector128.Shuffle(edge, Vector128.Create((byte)2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 15, 15));
            var half = Vector128.Create((byte)0x7F);
            // Byte i of the first is the mean of pixels i and i + 1. Byte i of the second takes i, twice i + 1, and i + 2.
            var twos = (edge | next) - ((edge ^ next) >>> 1 & half);
            var outer = (edge & second) + ((edge ^ second) >>> 1 & half);
            var threes = (outer | next) - ((outer ^ next) >>> 1 & half);
            var (two, twoNext) = (twos.AsUInt64()[0], twos.AsUInt64()[1]);
            var (three, threeNext) = (threes.AsUInt64()[0], threes.AsUInt64()[1]);
            var (end, last) = (left & 0xFF, ((left >> 8 & 0xFF) + 3 * (left & 0xFF) + 2) >> 2);
            ulong line;
            switch (mode)
            {
                case Up:
                    row0 = row1 = row2 = row3 = (uint)(three >> 32);
                    break;
                case Across:
                    (row0, row1, row2, row3) = ((uint)(three >> 16 & 0xFF) * 0x01010101, (uint)(three >> 8 & 0xFF) * 0x01010101, (uint)(three & 0xFF) * 0x01010101, last * 0x01010101);
                    break;
                case LeftDown:
                    line = three >> 40 | threeNext << 24;
                    (row0, row1, row2, row3) = ((uint)line, (uint)(line >> 8), (uint)(line >> 16), (uint)(line >> 24));
                    break;
                case RightDown:
                    (row0, row1, row2, row3) = ((uint)(three >> 24), (uint)(three >> 16), (uint)(three >> 8), (uint)three);
                    break;
                case UpRight:
                    (row0, row1) = ((uint)(two >> 32), (uint)(three >> 24));
                    (row2, row3) = (row0 << 8 | (uint)(three >> 16 & 0xFF), row1 << 8 | (uint)(three >> 8 & 0xFF));
                    break;
                case UpLeft:
                    (row0, row1) = ((uint)(two >> 40 | twoNext << 24), (uint)(three >> 40 | threeNext << 24));
                    (row2, row3) = (row0 >> 8 | (uint)(threeNext >> 8) << 24, row1 >> 8 | (uint)(threeNext >> 16) << 24);
                    break;
                case AcrossDown:
                    line = Lanes.Low(twos, threes).AsUInt64()[0];
                    (row0, row1, row2, row3) = ((uint)(line >> 48) | (uint)(three >> 32) << 16, (uint)(line >> 32), (uint)(line >> 16), (uint)line);
                    break;
                default:
                    line = two >> 16 & 0xFF | three & 0xFF00 | (two & 0xFF00) << 8 | (three & 0xFF) << 24 | (two & 0xFF) << 32 | (ulong)last << 40 | (ulong)end << 48 | (ulong)end << 56;
                    (row0, row1, row2, row3) = ((uint)line, (uint)(line >> 16), (uint)(line >> 32), end * 0x01010101);
                    break;
            }
        }
        BinaryPrimitives.WriteUInt32LittleEndian(plane[at..], row0);
        BinaryPrimitives.WriteUInt32LittleEndian(plane[(at + stride)..], row1);
        BinaryPrimitives.WriteUInt32LittleEndian(plane[(at + 2 * stride)..], row2);
        BinaryPrimitives.WriteUInt32LittleEndian(plane[(at + 3 * stride)..], row3);
    }

    /// <summary>Adds the inverse DCT of one block to the prediction.</summary>
    [MethodImpl(Lanes.Hot)]
    internal static void Correct(ReadOnlySpan<short> block, int kind, Span<byte> plane, int at, int stride)
    {
        Vector128<short> upper, lower; // two rows of four in each
        if (kind == 1) upper = lower = Vector128.Create((short)(block[0] + 4 >> 3));
        else
        {
            var (r01, r23) = (Vector128.Create(block[..8]), Vector128.Create(block[8..]));
            (r01, r23) = Half(r01, r23);
            (r01, r23) = Turn(r01, r23);
            r01 += Vector128.Create(4, 4, 4, 4, 0, 0, 0, 0); // rounding, which passes from the first row into all of them
            (r01, r23) = Half(r01, r23);
            (upper, lower) = Turn(r01 >> 3, r23 >> 3);
        }
        var above = Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(plane[at..]), BinaryPrimitives.ReadUInt32LittleEndian(plane[(at + stride)..]), 0, 0).AsByte();
        var below = Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(plane[(at + 2 * stride)..]), BinaryPrimitives.ReadUInt32LittleEndian(plane[(at + 3 * stride)..]), 0, 0).AsByte();
        var done = Lanes.Pack(Vector128.WidenLower(above).AsInt16() + upper, Vector128.WidenLower(below).AsInt16() + lower).AsUInt32();
        BinaryPrimitives.WriteUInt32LittleEndian(plane[at..], done[0]);
        BinaryPrimitives.WriteUInt32LittleEndian(plane[(at + stride)..], done[1]);
        BinaryPrimitives.WriteUInt32LittleEndian(plane[(at + 2 * stride)..], done[2]);
        BinaryPrimitives.WriteUInt32LittleEndian(plane[(at + 3 * stride)..], done[3]);

        // One direction of the transform, on four columns at once.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector128<short>, Vector128<short>) Half(Vector128<short> r01, Vector128<short> r23)
        {
            // 20091 and 35468 stand for √2·cos(π/8) - 1 and √2·sin(π/8). The second does not fit a signed 16-bit number, so 65536 is taken off and added back.
            var (cos1, cos3) = (Lanes.MultiplyHigh(r01, 20091) + r01, Lanes.MultiplyHigh(r23, 20091) + r23);
            var (sin1, sin3) = (Lanes.MultiplyHigh(r01, 35468 - 65536) + r01, Lanes.MultiplyHigh(r23, 35468 - 65536) + r23);
            // Rows 0 and 2 meet in the lower halves, rows 1 and 3 in the upper ones. Whole vectors, because .NET has no fast half ones on x64.
            var even = Lanes.Low((r01 + r23).AsInt64(), (r01 - r23).AsInt64()).AsInt16();
            var odd = Lanes.High((cos1 + sin3).AsInt64(), (sin1 - cos3).AsInt64()).AsInt16();
            return (even + odd, Vector128.Shuffle((even - odd).AsInt64(), Vector128.Create(1L, 0L)).AsInt16());
        }

        // Rows become columns.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector128<short>, Vector128<short>) Turn(Vector128<short> r01, Vector128<short> r23)
        {
            var (a, b) = (Lanes.Low(r01, r23), Lanes.High(r01, r23)); // 00 20 01 21 02 22 03 23 and 10 30 11 31 12 32 13 33
            return (Lanes.Low(a, b), Lanes.High(a, b));               // 00 10 20 30 01 11 21 31 and so on
        }
    }

    // ---- Smoothing of block edges ----

    /// <summary>Smooths a finished row of macroblocks, paints what will not change any more and makes room for the next row.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Finish(int row, bool simple, Span<byte> rgba, bool opaque)
    {
        _luma.AsSpan((Tail + 15) * _stride, _stride).CopyTo(_lumaBelow);
        _chroma.AsSpan((Tail + 7) * _stride, _stride).CopyTo(_chromaBelow);
        _lumaKept.CopyTo(_luma.AsSpan((Tail - 1) * _stride));
        _chromaKept.CopyTo(_chroma.AsSpan((Tail - 1) * _stride));
        for (var x = 0; x < _wide; x++)
        {
            var (kind, inside) = _edges[x];
            var smoothing = _smoothing[kind];
            if (smoothing.Level > 0) Smooth(x, row, smoothing, inside, simple);
        }

        // The next row will still change up to three rows above it, and colours of a row are blended with those of the next one.
        var (first, end) = (Math.Max(row * 16 - Tail, 0), row == _high - 1 ? _height : row * 16 + 16 - Tail);
        Span<byte> blue = _blueLine, red = _redLine;
        var half = _width + 1 >> 1;
        for (var y = first; y < end; y++)
        {
            var near = y >> 1;
            var far = Math.Clamp((y & 1) == 0 ? near - 1 : near + 1, 0, (_height + 1 >> 1) - 1);
            var (nearAt, farAt) = ((near - row * 8 + Tail) * _stride + Border / 2, (far - row * 8 + Tail) * _stride + Border / 2);
            Widen(_chroma.AsSpan(nearAt, half), _chroma.AsSpan(farAt, half), blue);
            Widen(_chroma.AsSpan(nearAt + _red, half), _chroma.AsSpan(farAt + _red, half), red);
            ToRgb(_luma.AsSpan((y - row * 16 + Tail) * _stride + Border, _width), blue, red, rgba.Slice(y * _width * 4, _width * 4), opaque);
        }
        _luma.AsSpan(16 * _stride, Tail * _stride).CopyTo(_luma);
        _chroma.AsSpan(8 * _stride, Tail * _stride).CopyTo(_chroma);
    }

    [MethodImpl(Lanes.Hot)]
    private void Smooth(int x, int row, Smoothing smoothing, bool inside, bool simple)
    {
        var (level, interior, _) = smoothing;
        var (outer, inner) = ((level + 2) * 2 + interior, level * 2 + interior);
        // Edges between columns are smoothed lying down: sixteen pixels along the edge form one vector.
        Span<byte> turned = stackalloc byte[20 * 16];
        var at = Tail * _stride + Border + x * 16;
        for (var i = x > 0 ? 0 : 1; i < (inside ? 5 : 2); i++) LayDown(_luma, at - 4 + i * 4, at - 4 + i * 4 + 8 * _stride, turned[(i * 64)..]);
        if (x > 0) Edge(turned, 4 * 16, 16, outer, smoothing, true, simple);
        if (inside) for (var i = 2; i < 5; i++) Edge(turned, i * 64, 16, inner, smoothing, false, simple);
        for (var i = x > 0 ? 0 : 1; i < (inside ? 5 : 2); i++) StandUp(turned[(i * 64)..], _luma, at - 4 + i * 4, at - 4 + i * 4 + 8 * _stride);
        if (row > 0) Edge(_luma, at, _stride, outer, smoothing, true, simple);
        if (inside) for (var y = 4; y < 16; y += 4) Edge(_luma, at + y * _stride, _stride, inner, smoothing, false, simple);
        if (simple) return;

        // Blue and red share a vector, eight pixels each.
        at = Tail * _stride + Border / 2 + x * 8;
        for (var i = x > 0 ? 0 : 1; i < (inside ? 3 : 2); i++) LayDown(_chroma, at - 4 + i * 4, at + _red - 4 + i * 4, turned[(i * 64)..]);
        if (x > 0) Edge(turned, 4 * 16, 16, outer, smoothing, true, false);
        if (inside) Edge(turned, 8 * 16, 16, inner, smoothing, false, false);
        for (var i = x > 0 ? 0 : 1; i < (inside ? 3 : 2); i++) StandUp(turned[(i * 64)..], _chroma, at - 4 + i * 4, at + _red - 4 + i * 4);
        if (row == 0 && !inside) return;
        var top = row > 0 ? 0 : 4;
        for (var y = top; y < 12; y++)
        {
            _chroma.AsSpan(at + (y - 4) * _stride, 8).CopyTo(turned[(y * 16)..]);
            _chroma.AsSpan(at + _red + (y - 4) * _stride, 8).CopyTo(turned[(y * 16 + 8)..]);
        }
        if (row > 0) Edge(turned, 4 * 16, 16, outer, smoothing, true, false);
        if (inside) Edge(turned, 8 * 16, 16, inner, smoothing, false, false);
        for (var y = top; y < 12; y++)
        {
            turned.Slice(y * 16, 8).CopyTo(_chroma.AsSpan(at + (y - 4) * _stride));
            turned.Slice(y * 16 + 8, 8).CopyTo(_chroma.AsSpan(at + _red + (y - 4) * _stride));
        }
    }

    // Four numbers of four bytes as rows, and the first bytes of all four in front, then the second ones.
    private static Vector128<byte> Transposed => Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);

    /// <summary>Four columns of sixteen pixels, eight from each place, as four rows.</summary>
    [MethodImpl(Lanes.Hot)]
    private void LayDown(ReadOnlySpan<byte> plane, int upper, int lower, Span<byte> into)
    {
        var stride = _stride;
        var (a, b, c, d) = (Four(plane, upper), Four(plane, upper + 4 * stride), Four(plane, lower), Four(plane, lower + 4 * stride));
        var (ab, abNext) = (Lanes.Low(a, b).AsInt64(), Lanes.High(a, b).AsInt64());
        var (cd, cdNext) = (Lanes.Low(c, d).AsInt64(), Lanes.High(c, d).AsInt64());
        into = into[..64];
        Lanes.Low(ab, cd).AsByte().CopyTo(into);
        Lanes.High(ab, cd).AsByte().CopyTo(into[16..]);
        Lanes.Low(abNext, cdNext).AsByte().CopyTo(into[32..]);
        Lanes.High(abNext, cdNext).AsByte().CopyTo(into[48..]);

        Vector128<int> Four(ReadOnlySpan<byte> plane, int at) => Vector128.Shuffle(Vector128.Create(
            BinaryPrimitives.ReadInt32LittleEndian(plane[at..]), BinaryPrimitives.ReadInt32LittleEndian(plane[(at + stride)..]),
            BinaryPrimitives.ReadInt32LittleEndian(plane[(at + 2 * stride)..]), BinaryPrimitives.ReadInt32LittleEndian(plane[(at + 3 * stride)..])).AsByte(), Transposed).AsInt32();
    }

    /// <summary>The opposite of <see cref="LayDown"/>.</summary>
    [MethodImpl(Lanes.Hot)]
    private void StandUp(ReadOnlySpan<byte> from, Span<byte> plane, int upper, int lower)
    {
        var stride = _stride;
        from = from[..64];
        var (a, b) = (Vector128.Create(from).AsInt32(), Vector128.Create(from[16..]).AsInt32());
        var (c, d) = (Vector128.Create(from[32..]).AsInt32(), Vector128.Create(from[48..]).AsInt32());
        var (ab, abNext) = (Lanes.Low(a, b).AsInt64(), Lanes.High(a, b).AsInt64());
        var (cd, cdNext) = (Lanes.Low(c, d).AsInt64(), Lanes.High(c, d).AsInt64());
        Four(Lanes.Low(ab, cd), plane, upper);
        Four(Lanes.High(ab, cd), plane, upper + 4 * stride);
        Four(Lanes.Low(abNext, cdNext), plane, lower);
        Four(Lanes.High(abNext, cdNext), plane, lower + 4 * stride);

        void Four(Vector128<long> columns, Span<byte> plane, int at)
        {
            var rows = Vector128.Shuffle(columns.AsByte(), Transposed).AsInt32();
            BinaryPrimitives.WriteInt32LittleEndian(plane[at..], rows[0]);
            BinaryPrimitives.WriteInt32LittleEndian(plane[(at + stride)..], rows[1]);
            BinaryPrimitives.WriteInt32LittleEndian(plane[(at + 2 * stride)..], rows[2]);
            BinaryPrimitives.WriteInt32LittleEndian(plane[(at + 3 * stride)..], rows[3]);
        }
    }

    /// <summary>
    /// Smooths sixteen places of an edge between two rows: four pixels are read and up to three changed on both sides.
    /// An edge between macroblocks is smoothed <paramref name="wide"/>r than one inside.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static void Edge(Span<byte> plane, int at, int stride, int limit, Smoothing smoothing, bool wide, bool simple)
    {
        var above = plane.Slice(at - 4 * stride, 3 * stride + 16);
        var below = plane.Slice(at, 3 * stride + 16);
        var (p1, p0) = (Vector128.Create<byte>(above.Slice(2 * stride, 16)), Vector128.Create<byte>(above.Slice(3 * stride, 16)));
        var (q0, q1) = (Vector128.Create<byte>(below[..16]), Vector128.Create<byte>(below.Slice(stride, 16)));

        // Only small steps are smoothed. Large ones belong to the picture.
        var step = Apart(p0, q0);
        var chosen = AtMost(Vector128.AddSaturate(Vector128.AddSaturate(step, step), Apart(p1, q1) >>> 1), limit).AsSByte();
        var flip = Vector128.Create((byte)0x80);
        var (sp1, sp0, sq0, sq1) = ((p1 ^ flip).AsSByte(), (p0 ^ flip).AsSByte(), (q0 ^ flip).AsSByte(), (q1 ^ flip).AsSByte());
        var across = Vector128.SubtractSaturate(sq0, sp0);
        var outer = Vector128.SubtractSaturate(sp1, sq1);
        if (simple)
        {
            var (down, up) = Narrow(Three(outer, across) & chosen);
            Store(Vector128.SubtractSaturate(sq0, down), below);
            Store(Vector128.AddSaturate(sp0, up), above[(3 * stride)..]);
            return;
        }

        var (p3, p2) = (Vector128.Create<byte>(above[..16]), Vector128.Create<byte>(above.Slice(stride, 16)));
        var (q2, q3) = (Vector128.Create<byte>(below.Slice(2 * stride, 16)), Vector128.Create<byte>(below.Slice(3 * stride, 16)));
        var near = Vector128.Max(Apart(p1, p0), Apart(q1, q0));
        var far = Vector128.Max(Vector128.Max(Apart(p3, p2), Apart(p2, p1)), Vector128.Max(Apart(q3, q2), Apart(q2, q1)));
        chosen &= AtMost(Vector128.Max(near, far), smoothing.Interior).AsSByte();
        if (chosen == default) return;
        var calm = AtMost(near, smoothing.Variance).AsSByte();
        if (!wide)
        {
            var (down, up) = Narrow(Three(Vector128.AndNot(outer, calm), across) & chosen);
            var less = down + Vector128<sbyte>.One >> 1 & calm;
            Store(Vector128.AddSaturate(sp1, less), above[(2 * stride)..]);
            Store(Vector128.AddSaturate(sp0, up), above[(3 * stride)..]);
            Store(Vector128.SubtractSaturate(sq0, down), below);
            Store(Vector128.SubtractSaturate(sq1, less), below[stride..]);
            return;
        }

        var change = Three(outer, across) & chosen;
        var (rough, back) = Narrow(Vector128.AndNot(change, calm));
        var (low, high) = Vector128.Widen(change & calm);
        (low, high) = (low * 9, high * 9);
        var round = Vector128.Create((short)63);
        var (low1, high1) = (low + round, high + round);
        var (low2, high2) = (low1 + low, high1 + high);
        var third = Vector128.Narrow(low1 >> 7, high1 >> 7);
        var second = Vector128.Narrow(low2 >> 7, high2 >> 7);
        var first = Vector128.Narrow(low2 + low >> 7, high2 + high >> 7);
        Store(Vector128.AddSaturate((p2 ^ flip).AsSByte(), third), above[stride..]);
        Store(Vector128.AddSaturate(sp1, second), above[(2 * stride)..]);
        Store(Vector128.AddSaturate(sp0, first + back), above[(3 * stride)..]); // one of the two is always zero
        Store(Vector128.SubtractSaturate(sq0, first + rough), below);
        Store(Vector128.SubtractSaturate(sq1, second), below[stride..]);
        Store(Vector128.SubtractSaturate((q2 ^ flip).AsSByte(), third), below[(2 * stride)..]);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Apart(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a, b) - Vector128.Min(a, b);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> AtMost(Vector128<byte> values, int limit) => Vector128.Equals(Vector128.Max(values, Vector128.Create((byte)limit)), Vector128.Create((byte)limit));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<sbyte> Three(Vector128<sbyte> start, Vector128<sbyte> step) =>
            Vector128.AddSaturate(Vector128.AddSaturate(Vector128.AddSaturate(start, step), step), step);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector128<sbyte> Down, Vector128<sbyte> Up) Narrow(Vector128<sbyte> change) =>
            (Vector128.AddSaturate(change, Vector128.Create((sbyte)4)) >> 3, Vector128.AddSaturate(change, Vector128.Create((sbyte)3)) >> 3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(Vector128<sbyte> pixels, Span<byte> into) => (pixels.AsByte() ^ Vector128.Create((byte)0x80)).CopyTo(into);
    }

    // ---- Colours ----

    /// <summary>
    /// One row of a colour plane at twice its width. Every pixel takes 9 parts of the nearest sample, 3 of each next one and 1 of the one across,
    /// rounded exactly as libwebp does it.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static void Widen(ReadOnlySpan<byte> near, ReadOnlySpan<byte> far, Span<byte> into)
    {
        far = far[..near.Length];
        into = into[..(near.Length * 2)];
        into[0] = (byte)(3 * near[0] + far[0] + 2 >> 2);
        into[^1] = (byte)(3 * near[^1] + far[^1] + 2 >> 2);
        var pairs = near.Length - 1;
        if (Vector128.IsHardwareAccelerated && pairs >= 8)
            for (var i = 0; ; i = Math.Min(i + 8, pairs - 8)) // the last step may repeat a part of the one before
            {
                var (p, h) = (Eight(near, i), Eight(near, i + 1));
                var (v, d) = (Eight(far, i), Eight(far, i + 1));
                var sum = p + h + v + d + Vector128.Create((ushort)8);
                var (odd, even) = (h + v, p + d);
                odd = (sum + odd + odd >>> 3) + p >>> 1;
                even = (sum + even + even >>> 3) + h >>> 1;
                (odd | even << 8).AsByte().CopyTo(into[(1 + 2 * i)..]);
                if (i == pairs - 8) return;
            }
        for (var i = 0; i < pairs; i++)
        {
            int p = near[i], h = near[i + 1], v = far[i], d = far[i + 1];
            into[1 + 2 * i] = (byte)((p + 3 * h + 3 * v + d + 8 >> 3) + p >> 1);
            into[2 + 2 * i] = (byte)((h + 3 * p + 3 * d + v + 8 >> 3) + h >> 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<ushort> Eight(ReadOnlySpan<byte> from, int at) => Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(from[at..])).AsByte());
    }

    /// <summary>Video-range BT.601 to RGB, in the fixed-point arithmetic of libwebp.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void ToRgb(ReadOnlySpan<byte> luma, ReadOnlySpan<byte> blue, ReadOnlySpan<byte> red, Span<byte> rgba, bool opaque)
    {
        blue = blue[..luma.Length];
        red = red[..luma.Length];
        rgba = rgba[..(luma.Length * 4)];
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
            for (; x <= luma.Length - 16; x += 16)
            {
                var (y, u, v) = (Vector128.Create(luma.Slice(x, 16)), Vector128.Create(blue.Slice(x, 16)), Vector128.Create(red.Slice(x, 16)));
                var (r0, g0, b0) = Eight(Lanes.Low(default, y).AsUInt16(), Lanes.Low(default, u).AsUInt16(), Lanes.Low(default, v).AsUInt16());
                var (r1, g1, b1) = Eight(Lanes.High(default, y).AsUInt16(), Lanes.High(default, u).AsUInt16(), Lanes.High(default, v).AsUInt16());
                var (r, g, b) = (Lanes.Pack(r0, r1), Lanes.Pack(g0, g1), Lanes.Pack(b0, b1));
                var into = rgba.Slice(x * 4, 64);
                var a = opaque ? Vector128<byte>.AllBitsSet : default;
                var (rg0, rg1) = (Lanes.Low(r, g).AsInt16(), Lanes.High(r, g).AsInt16());
                var (ba0, ba1) = (Lanes.Low(b, a).AsInt16(), Lanes.High(b, a).AsInt16());
                Store(Lanes.Low(rg0, ba0), into, opaque);
                Store(Lanes.High(rg0, ba0), into[16..], opaque);
                Store(Lanes.Low(rg1, ba1), into[32..], opaque);
                Store(Lanes.High(rg1, ba1), into[48..], opaque);
            }
        for (; x < luma.Length; x++)
        {
            int y = luma[x] * 19077 >> 8, u = blue[x], v = red[x];
            rgba[x * 4] = Clamp(y + (v * 26149 >> 8) - 14234);
            rgba[x * 4 + 1] = Clamp(y - (u * 6419 >> 8) - (v * 13320 >> 8) + 8708);
            rgba[x * 4 + 2] = Clamp(y + (u * 33050 >> 8) - 17685);
            if (opaque) rgba[x * 4 + 3] = 255;
        }

        // The samples come in the upper bytes, so the upper half of a product is the product shifted right by 8.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector128<short> R, Vector128<short> G, Vector128<short> B) Eight(Vector128<ushort> y, Vector128<ushort> u, Vector128<ushort> v)
        {
            y = Lanes.MultiplyHigh(y, 19077);
            var r = (y - Vector128.Create((ushort)14234) + Lanes.MultiplyHigh(v, 26149)).AsInt16() >> 6;
            var g = (y + Vector128.Create((ushort)8708) - Lanes.MultiplyHigh(u, 6419) - Lanes.MultiplyHigh(v, 13320)).AsInt16() >> 6;
            var b = Vector128.SubtractSaturate(y + Lanes.MultiplyHigh(u, 33050), Vector128.Create((ushort)17685)) >>> 6; // too large for a sign
            return (r, g, b.AsInt16());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(Vector128<short> pixels, Span<byte> into, bool opaque)
        {
            var whole = pixels.AsByte();
            if (!opaque) whole |= Vector128.Create<byte>(into[..16]) & Vector128.Create(0xFF000000).AsByte();
            whole.CopyTo(into);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte Clamp(int value) => (byte)Math.Clamp(value >> 6, 0, 255);
    }

    /// <summary>The arithmetic decoder of VP8.</summary>
    private ref struct BoolReader
    {
        /// <summary>Where a reader stopped, for parts of the file that are read by turns.</summary>
        public readonly record struct State(int At, ulong Window, int Count, uint Range)
        {
            public static State Start => new(0, 0, -8, 255);
        }

        private readonly ReadOnlySpan<byte> _data;
        private int _at, _count;    // how many bits wait behind the first eight
        private ulong _window;      // the next bits, highest first
        private uint _range;

        public BoolReader(ReadOnlySpan<byte> data) : this(data, State.Start) { }

        public BoolReader(ReadOnlySpan<byte> data, State state) 
        {
            _data = data;
            (_at, _window, _count, _range) = state;
        }

        /// <summary>Bytes not looked at yet.</summary>
        public readonly int Left => _data.Length - _at;

        /// <summary>Bytes that have not decided anything yet, those looked at included.</summary>
        public readonly int Rest => Left + (_count + 8 >> 3);

        /// <summary>More was read than there is.</summary>
        public bool Ended { get; private set; }

        /// <summary>Hands out the inside, to be returned with <see cref="Put"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ReadOnlySpan<byte> Take(out int at, out ulong window, out int count, out uint range)
        {
            (at, window, count, range) = (_at, _window, _count, _range);
            return _data;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Put(int at, ulong window, int count, uint range, bool ended)
        {
            (_at, _window, _count, _range) = (at, window, count, range);
            Ended |= ended;
        }

        public readonly State Save() => new(_at, _window, _count, _range);

        /// <summary>One decision that is false with the given chance in 256.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Bit(int chance)
        {
            if (_count < 0) (_at, _window, _count, Ended) = Load(_data, _at, _window, _count);
            var split = _range * (uint)chance + (256 - (uint)chance) >> 8;
            var bound = (ulong)split << 56;
            if (_window >= bound)
            {
                _range -= split;
                var shift = BitOperations.LeadingZeroCount(_range) - 24;
                _window = _window - bound << shift;
                _range <<= shift;
                _count -= shift;
                return true;
            }
            else
            {
                var shift = BitOperations.LeadingZeroCount(split) - 24;
                _window <<= shift;
                _range = split << shift;
                _count -= shift;
                return false;
            }
        }

        public int One(int chance) => Bit(chance) ? 1 : 0;

        [MethodImpl(Lanes.Hot)]
        public int Bits(int count)
        {
            var value = 0;
            while (count-- > 0) value = value << 1 | One(128);
            return value;
        }

        /// <summary>A number with a sign, or zero when it is left out.</summary>
        [MethodImpl(Lanes.Hot)]
        public int Optional(int bits)
        {
            if (!Bit(128)) return 0;
            var value = Bits(bits);
            return Bit(128) ? -value : value;
        }

        // Takes and returns values, so that a reader copied to a local variable can stay in registers.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static (int At, ulong Window, int Count, bool Ended) Load(ReadOnlySpan<byte> data, int at, ulong window, int count)
        {
            var valid = count + 8;
            if (data.Length - at >= 8)
            {
                // Bits that do not count yet are put in again next time, with the same values.
                var bytes = 63 - valid >> 3; // never all 64 bits, or the shift next time would be one by nothing
                return (at + bytes, window | BinaryPrimitives.ReadUInt64BigEndian(data[at..]) >> valid, count + bytes * 8, false);
            }
            if (at == data.Length) return (at, window, count + 56, true);
            for (; valid < 56 && at < data.Length; valid += 8) window |= (ulong)data[at++] << 56 - valid;
            return (at, window, valid - 8, false);
        }
    }
}
