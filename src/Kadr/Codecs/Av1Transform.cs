using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using T = Kadr.Codecs.Av1Tables;
using V = System.Runtime.Intrinsics.Vector128<int>;

namespace Kadr.Codecs;

/// <summary>
/// Turns the numbers of a block back into differences and adds them to the prediction. First the rows, then the columns, always four side by side. The
/// steps are those of the AV1 specification, with its rounding after each of them, since every decoder has to get the same pixels.
/// </summary>
internal static class Av1Transform
{
    /// <summary>4096 times the cosine, for a full turn of 256.</summary>
    private static readonly int[] s_cosines = Cosines();

    private static int[] Cosines()
    {
        ReadOnlySpan<short> quarter =
        [
            4096, 4095, 4091, 4085, 4076, 4065, 4052, 4036, 4017, 3996, 3973, 3948, 3920, 3889, 3857, 3822, 3784, 3745, 3703, 3659, 3612, 3564,
            3513, 3461, 3406, 3349, 3290, 3229, 3166, 3102, 3035, 2967, 2896, 2824, 2751, 2675, 2598, 2520, 2440, 2359, 2276, 2191, 2106, 2019,
            1931, 1842, 1751, 1660, 1567, 1474, 1380, 1285, 1189, 1092, 995, 897, 799, 700, 601, 501, 401, 301, 201, 101, 0,
        ];
        var all = new int[256];
        for (var i = 0; i < 256; i++) all[i] = i <= 64 ? quarter[i] : i <= 128 ? -quarter[128 - i] : i <= 192 ? -quarter[i - 128] : quarter[256 - i];
        return all;
    }

    /// <summary>
    /// Adds the block to <paramref name="to"/> and leaves the numbers at 0. <paramref name="kind"/> has the numbers of the specification: how the columns
    /// are transformed, then the rows. <paramref name="end"/> is how many numbers there are in the order of the scan.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static void Add(Av1Room room, Span<ushort> to, int stride, int tx, int kind, bool lossless, int end, int depth)
    {
        int logWide = T.TxWide[tx], logHigh = T.TxHigh[tx];
        var (wide, high) = (1 << logWide, 1 << logHigh);
        var (filledWide, filledHigh) = (Math.Min(wide, 32), Math.Min(high, 32));
        var numbers = room.Numbers.AsSpan(0, filledWide * filledHigh);
        var most = Vector128.Create((1 << depth) - 1);
        var rowLimit = Vector128.Create((1 << 7 + depth) - 1);
        var columnLimit = Vector128.Create((1 << Math.Max(depth + 5, 15)) - 1);
        var halved = Math.Abs(logWide - logHigh) == 1;
        int rowShift = lossless ? 0 : T.RowShift[tx], shift = lossless ? 0 : 4;
        var lines = room.Lines.AsSpan(0, 64 * 17);
        var line = lines[..64];
        var block = lines.Slice(64, wide * high >> 2);
        // For each kind: 0 cosines, 1 sines, 2 nothing but a factor.
        var (columnKind, rowKind) = lossless ? (3, 3) : (Of(kind, true), Of(kind, false));

        // The rows, four at a time. In each vector the same number of four rows.
        for (var y = 0; y < high; y += 4)
        {
            if (y >= filledHigh || end == 0 || !numbers.Slice(y * filledWide, 4 * filledWide).ContainsAnyExcept(0))
            {
                for (var x = 0; x < wide; x += 4) block.Slice(x / 4 * high + y, 4).Clear();
                continue;
            }
            for (var x = 0; x < filledWide; x += 4)
            {
                var a = Vector128.Create<int>(numbers[(y * filledWide + x)..]);
                var b = Vector128.Create<int>(numbers[((y + 1) * filledWide + x)..]);
                var c = Vector128.Create<int>(numbers[((y + 2) * filledWide + x)..]);
                var d = Vector128.Create<int>(numbers[((y + 3) * filledWide + x)..]);
                Turn(ref a, ref b, ref c, ref d);
                (line[x], line[x + 1], line[x + 2], line[x + 3]) = (a, b, c, d);
            }
            line[filledWide..].Clear();
            if (halved)
                for (var x = 0; x < filledWide; x++) line[x] = Round(line[x] * 2896, 12);
            Along(line[..wide], logWide, rowKind, rowLimit, 2);
            for (var x = 0; x < wide; x += 4)
            {
                var (a, b, c, d) = (line[x], line[x + 1], line[x + 2], line[x + 3]);
                Turn(ref a, ref b, ref c, ref d);
                var part = block.Slice(x / 4 * high + y, 4);
                part[0] = Limit(Round(a, rowShift), columnLimit);
                part[1] = Limit(Round(b, rowShift), columnLimit);
                part[2] = Limit(Round(c, rowShift), columnLimit);
                part[3] = Limit(Round(d, rowShift), columnLimit);
            }
        }
        numbers.Clear();

        var (upsideDown, mirrored) = lossless ? (false, false) : (kind is 4 or 6 or 8 or 14, kind is 5 or 6 or 7 or 15);
        for (var x = 0; x < wide; x += 4) Along(block.Slice(x / 4 * high, high), logHigh, columnKind, columnLimit, 0);
        for (var x = 0; x < wide; x += 4)
        {
            var column = block.Slice((mirrored ? wide - 4 - x : x) / 4 * high, high);
            for (var y = 0; y < high; y++)
            {
                var add = Round(column[upsideDown ? high - 1 - y : y], shift);
                if (mirrored) add = Vector128.Shuffle(add, Vector128.Create(3, 2, 1, 0));
                var pixels = MemoryMarshal.AsBytes(to.Slice(y * stride + x, 4));
                var sum = Vector128.WidenLower(Vector128.CreateScalar(MemoryMarshal.Read<ulong>(pixels)).AsUInt16()).AsInt32() + add;
                sum = Vector128.Min(Vector128.Max(sum, default), most);
                MemoryMarshal.Write(pixels, Lanes.Pack(sum, sum).AsUInt64().ToScalar());
            }
        }

        static int Of(int kind, bool columns) => kind switch
        {
            0 => 0,
            9 => 2,
            10 => columns ? 0 : 2,
            11 => columns ? 2 : 0,
            12 or 14 => columns ? 1 : 2,
            13 or 15 => columns ? 2 : 1,
            1 or 4 => columns ? 1 : 0,
            2 or 5 => columns ? 0 : 1,
            _ => 1,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Round(V value, int shift) => shift == 0 ? value : value + Vector128.Create(1 << shift - 1) >> shift;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Limit(V value, V most) => Vector128.Min(Vector128.Max(value, ~most), most);

    /// <summary>Makes four columns of four rows, and the other way round.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Turn(ref V a, ref V b, ref V c, ref V d)
    {
        var (ab, cd) = (Lanes.Low(a, b), Lanes.Low(c, d));
        var (abHigh, cdHigh) = (Lanes.High(a, b), Lanes.High(c, d));
        (a, b) = (Lanes.Low(ab.AsInt64(), cd.AsInt64()).AsInt32(), Lanes.High(ab.AsInt64(), cd.AsInt64()).AsInt32());
        (c, d) = (Lanes.Low(abHigh.AsInt64(), cdHigh.AsInt64()).AsInt32(), Lanes.High(abHigh.AsInt64(), cdHigh.AsInt64()).AsInt32());
    }

    private static void Along(Span<V> t, int log, int kind, V limit, int shift)
    {
        if (kind == 0) Cosine(t, log, limit);
        else if (kind == 3) Lossless(t, shift);
        else if (kind == 1 && log == 2) Sine4(t);
        else if (kind == 1) Sine(t, log, limit);
        else Same(t, log);
    }

    [MethodImpl(Lanes.Hot)]
    private static void Same(Span<V> t, int log)
    {
        foreach (ref var value in t)
            value = log switch { 2 => value + Round(value * 1697, 12), 3 => value + value, 4 => value + value + Round(value * 3394, 12), _ => value << 2 };
    }

    [MethodImpl(Lanes.Hot)]
    private static void Lossless(Span<V> t, int shift)
    {
        var (a, c, d, b) = (t[0] >> shift, t[1] >> shift, t[2] >> shift, t[3] >> shift);
        a += c;
        d -= b;
        var e = a - d >> 1;
        b = e - b;
        c = e - c;
        a -= b;
        d += c;
        (t[0], t[1], t[2], t[3]) = (a, b, c, d);
    }

    /// <summary>Turns two numbers by an angle and rounds them. With <paramref name="swap"/> they change places.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void B(Span<V> t, int a, int b, int angle, bool swap)
    {
        var (cos, sin) = (s_cosines[angle & 255], s_cosines[angle - 64 & 255]);
        var x = Round(t[a] * cos - t[b] * sin, 12);
        var y = Round(t[a] * sin + t[b] * cos, 12);
        (t[a], t[b]) = swap ? (y, x) : (x, y);
    }

    /// <summary>The sum and the difference of two numbers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void H(Span<V> t, int a, int b, bool swap, V limit)
    {
        if (swap) (a, b) = (b, a);
        var (x, y) = (t[a], t[b]);
        t[a] = Limit(x + y, limit);
        t[b] = Limit(x - y, limit);
    }

    /// <summary>The lowest bits in the opposite order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mirror(int bits, int value)
    {
        var mirrored = 0;
        for (var i = 0; i < bits; i++) mirrored |= (value >> i & 1) << bits - 1 - i;
        return mirrored;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Cosine(Span<V> t, int n, V r)
    {
        for (var i = 0; i < t.Length; i++)
        {
            var other = Mirror(n, i);
            if (other > i) (t[i], t[other]) = (t[other], t[i]);
        }
        if (n == 6) for (var i = 0; i < 16; i++) B(t, 32 + i, 63 - i, 63 - 4 * Mirror(4, i), false);
        if (n >= 5) for (var i = 0; i < 8; i++) B(t, 16 + i, 31 - i, 6 + (Mirror(3, 7 - i) << 3), false);
        if (n == 6) for (var i = 0; i < 16; i++) H(t, 32 + i * 2, 33 + i * 2, (i & 1) == 1, r);
        if (n >= 4) for (var i = 0; i < 4; i++) B(t, 8 + i, 15 - i, 12 + (Mirror(2, 3 - i) << 4), false);
        if (n >= 5) for (var i = 0; i < 8; i++) H(t, 16 + 2 * i, 17 + 2 * i, (i & 1) == 1, r);
        if (n == 6)
            for (var i = 0; i < 4; i++)
                for (var j = 0; j < 2; j++) B(t, 62 - i * 4 - j, 33 + i * 4 + j, 60 - 16 * Mirror(2, i) + 64 * j, true);
        if (n >= 3) for (var i = 0; i < 2; i++) B(t, 4 + i, 7 - i, 56 - 32 * i, false);
        if (n >= 4) for (var i = 0; i < 4; i++) H(t, 8 + 2 * i, 9 + 2 * i, (i & 1) == 1, r);
        if (n >= 5)
            for (var i = 0; i < 2; i++)
                for (var j = 0; j < 2; j++) B(t, 30 - 4 * i - j, 17 + 4 * i + j, 24 + (j << 6) + (1 - i << 5), true);
        if (n == 6)
            for (var i = 0; i < 8; i++)
                for (var j = 0; j < 2; j++) H(t, 32 + i * 4 + j, 35 + i * 4 - j, (i & 1) == 1, r);
        for (var i = 0; i < 2; i++) B(t, 2 * i, 2 * i + 1, 32 + 16 * i, i == 0);
        if (n >= 3) for (var i = 0; i < 2; i++) H(t, 4 + 2 * i, 5 + 2 * i, i == 1, r);
        if (n >= 4) for (var i = 0; i < 2; i++) B(t, 14 - i, 9 + i, 48 + 64 * i, true);
        if (n >= 5)
            for (var i = 0; i < 4; i++)
                for (var j = 0; j < 2; j++) H(t, 16 + 4 * i + j, 19 + 4 * i - j, (i & 1) == 1, r);
        if (n == 6)
            for (var i = 0; i < 2; i++)
                for (var j = 0; j < 4; j++) B(t, 61 - i * 8 - j, 34 + i * 8 + j, 56 - i * 32 + (j >> 1) * 64, true);
        for (var i = 0; i < 2; i++) H(t, i, 3 - i, false, r);
        if (n >= 3) B(t, 6, 5, 32, true);
        if (n >= 4)
            for (var i = 0; i < 2; i++)
                for (var j = 0; j < 2; j++) H(t, 8 + 4 * i + j, 11 + 4 * i - j, i == 1, r);
        if (n >= 5) for (var i = 0; i < 4; i++) B(t, 29 - i, 18 + i, 48 + (i >> 1) * 64, true);
        if (n == 6)
            for (var i = 0; i < 4; i++)
                for (var j = 0; j < 4; j++) H(t, 32 + 8 * i + j, 39 + 8 * i - j, (i & 1) == 1, r);
        if (n >= 3) for (var i = 0; i < 4; i++) H(t, i, 7 - i, false, r);
        if (n >= 4) for (var i = 0; i < 2; i++) B(t, 13 - i, 10 + i, 32, true);
        if (n >= 5)
            for (var i = 0; i < 2; i++)
                for (var j = 0; j < 4; j++) H(t, 16 + i * 8 + j, 23 + i * 8 - j, i == 1, r);
        if (n == 6) for (var i = 0; i < 8; i++) B(t, 59 - i, 36 + i, i < 4 ? 48 : 112, true);
        if (n >= 4) for (var i = 0; i < 8; i++) H(t, i, 15 - i, false, r);
        if (n >= 5) for (var i = 0; i < 4; i++) B(t, 27 - i, 20 + i, 32, true);
        if (n == 6)
            for (var i = 0; i < 8; i++)
            {
                H(t, 32 + i, 47 - i, false, r);
                H(t, 48 + i, 63 - i, true, r);
            }
        if (n >= 5) for (var i = 0; i < 16; i++) H(t, i, 31 - i, false, r);
        if (n == 6) for (var i = 0; i < 8; i++) B(t, 55 - i, 40 + i, 32, true);
        if (n == 6) for (var i = 0; i < 32; i++) H(t, i, 63 - i, false, r);
    }

    [MethodImpl(Lanes.Hot)]
    private static void Sine4(Span<V> t)
    {
        var (a, b, c, d) = (t[0], t[1], t[2], t[3]);
        var first = a * 1321 + c * 3803 + d * 2482;
        var second = a * 2482 - c * 1321 - d * 3803;
        var middle = b * 3344;
        t[0] = Round(first + middle, 12);
        t[1] = Round(second + middle, 12);
        t[2] = Round((a - c + d) * 3344, 12);
        t[3] = Round(first + second - middle, 12);
    }

    /// <summary>For 8 and 16 numbers.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Sine(Span<V> t, int n, V r)
    {
        Span<V> copy = stackalloc V[16];
        t.CopyTo(copy);
        var count = 1 << n;
        for (var i = 0; i < count; i++) t[i] = copy[(i & 1) == 1 ? i - 1 : count - i - 1];
        if (n == 3)
        {
            for (var i = 0; i < 4; i++) B(t, 2 * i, 2 * i + 1, 60 - 16 * i, true);
            for (var i = 0; i < 4; i++) H(t, i, 4 + i, false, r);
        }
        else
        {
            for (var i = 0; i < 8; i++) B(t, 2 * i, 2 * i + 1, 62 - 8 * i, true);
            for (var i = 0; i < 8; i++) H(t, i, 8 + i, false, r);
            for (var i = 0; i < 2; i++)
            {
                B(t, 8 + 2 * i, 9 + 2 * i, 56 - 32 * i, true);
                B(t, 13 + 2 * i, 12 + 2 * i, 8 + 32 * i, true);
            }
            for (var j = 0; j < 16; j += 8)
                for (var i = 0; i < 4; i++) H(t, j + i, 4 + j + i, false, r);
        }
        for (var j = 0; j < count; j += 8)
            for (var i = 0; i < 2; i++) B(t, 4 + j + 3 * i, 5 + j + i, 48 - 32 * i, true);
        for (var j = 0; j < count; j += 4)
            for (var i = 0; i < 2; i++) H(t, j + i, 2 + j + i, false, r);
        for (var i = 0; i < count; i += 4) B(t, 2 + i, 3 + i, 32, true);
        t.CopyTo(copy);
        for (var i = 0; i < count; i++)
        {
            var (a, b, c, d) = (i >> 3 & 1, (i >> 2 ^ i >> 3) & 1, (i >> 1 ^ i >> 2) & 1, (i ^ i >> 1) & 1);
            var value = copy[(d << 3 | c << 2 | b << 1 | a) >> 4 - n];
            t[i] = (i & 1) == 1 ? -value : value;
        }
    }
}
