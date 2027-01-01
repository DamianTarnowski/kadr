using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using T = Kadr.Codecs.Av1Tables;
using V = System.Numerics.Vector<float>;

namespace Kadr.Codecs;

/// <summary>
/// The way to the numbers that <see cref="Av1Transform"/> turns back into differences. Only the way back has to be exact, so this one calculates with fractions.
/// Every processor does the same steps on each number, however many it takes side by side, so the result is the same everywhere.
/// </summary>
internal static class Av1Forward
{
    private static readonly float[] s_halves = Halves();
    private static readonly float[][] s_sines = [Sine4(), Sine(8), Sine(16)];

    /// <summary>1 / (2 cos(π (2i + 1) / 2n)) for n of 4, 8, 16, 32 and 64, starting at n / 2.</summary>
    private static float[] Halves()
    {
        var all = new float[64];
        for (var n = 2; n <= 64; n *= 2)
            for (var i = 0; i < n / 2; i++) all[n / 2 + i] = (float)(0.5 / Math.Cos(Math.PI * (2 * i + 1) / (2 * n)));
        return all;
    }

    private static float[] Sine4()
    {
        ReadOnlySpan<short> back = [1321, 3344, 3803, 2482, 2482, 3344, -1321, -3803, 3344, 0, -3344, 3344, 3803, -3344, 2482, -1321]; // for each pixel its four numbers
        var all = new float[16];
        for (var k = 0; k < 4; k++)
            for (var i = 0; i < 4; i++) all[k * 4 + i] = (float)(back[i * 4 + k] / (4096 * Math.Sqrt(2)));
        return all;
    }

    private static float[] Sine(int n)
    {
        var all = new float[n * n];
        for (var k = 0; k < n; k++)
            for (var i = 0; i < n; i++) all[k * n + i] = (float)(Math.Sin(Math.PI * (2 * i + 1) * (2 * k + 1) / (4 * n)) * Math.Sqrt(2d / n));
        return all;
    }

    /// <summary>Which transform the columns take in each kind, and which the rows: 0 cosines, 1 sines, 2 nothing but a factor.</summary>
    public static int OfColumns(int kind) => kind switch { 0 or 2 or 10 => 0, 1 or 3 => 1, _ => 2 };

    /// <inheritdoc cref="OfColumns"/>
    public static int OfRows(int kind) => kind switch { 0 or 1 or 11 => 0, 2 or 3 => 1, _ => 2 };

    /// <summary>
    /// The first half of the way: the columns of a block of differences, of 64 in each only the first 32, turned into rows. <paramref name="room"/> holds as
    /// many as the block has.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static void Columns(ReadOnlySpan<short> from, int tx, int kind, Span<float> to, Span<float> room)
    {
        int logWide = T.TxWide[tx], logHigh = T.TxHigh[tx];
        var block = room[..(1 << logWide + logHigh)];
        from = from[..block.Length];
        var i = 0;
        for (; i <= from.Length - Vector<short>.Count; i += Vector<short>.Count)
        {
            Vector.Widen(new Vector<short>(from[i..]), out var low, out var high);
            Vector.ConvertToSingle(low).CopyTo(block[i..]);
            Vector.ConvertToSingle(high).CopyTo(block[(i + V.Count)..]);
        }
        for (; i < from.Length; i++) block[i] = from[i];
        Columns(block, 1 << logWide, logHigh, kind);
        Turn(block, 1 << logWide, Math.Min(1 << logHigh, 32), to);
    }

    /// <summary>
    /// The second half: the rows. The numbers are eight times as large as those of a transform that keeps lengths, and of 64 in a row only the first 32 are given.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static void Rows(ReadOnlySpan<float> from, int tx, int kind, Span<float> to, Span<float> room)
    {
        var (logWide, high) = ((int)T.TxWide[tx], Math.Min(1 << T.TxHigh[tx], 32));
        var turned = room[..(high << logWide)];
        from[..turned.Length].CopyTo(turned);
        Columns(turned, high, logWide, kind);
        Turn(turned, high, Math.Min(1 << logWide, 32), to);
    }

    /// <summary>Exchanges rows and columns.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Turn(ReadOnlySpan<float> from, int wide, int high, Span<float> to)
    {
        var a = MemoryMarshal.Cast<float, int>(from);
        var b = MemoryMarshal.Cast<float, int>(to);
        for (var y = 0; y < high; y += 4)
            for (var x = 0; x < wide; x += 4)
            {
                var one = Vector128.Create(a.Slice(y * wide + x, 4));
                var two = Vector128.Create(a.Slice((y + 1) * wide + x, 4));
                var three = Vector128.Create(a.Slice((y + 2) * wide + x, 4));
                var four = Vector128.Create(a.Slice((y + 3) * wide + x, 4));
                Av1Transform.Turn(ref one, ref two, ref three, ref four);
                one.CopyTo(b.Slice(x * high + y, 4));
                two.CopyTo(b.Slice((x + 1) * high + y, 4));
                three.CopyTo(b.Slice((x + 2) * high + y, 4));
                four.CopyTo(b.Slice((x + 3) * high + y, 4));
            }
    }

    /// <summary>All columns of a block, as many at once as the processor takes.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Columns(Span<float> block, int wide, int log, int kind)
    {
        var high = 1 << log;
        if (kind == 2)
        {
            // The rows and columns together give eight times the length, as the others do.
            var factor = new V(MathF.Sqrt(8));
            var i = 0;
            for (; i <= block.Length - V.Count; i += V.Count) (new V(block[i..]) * factor).CopyTo(block[i..]);
            for (; i < block.Length; i++) block[i] *= MathF.Sqrt(8);
            return;
        }
        Span<V> t = stackalloc V[128];
        Span<float> few = stackalloc float[V.Count];
        for (var x = 0; x < wide; x += V.Count)
        {
            var whole = x + V.Count <= wide;
            if (whole) for (var y = 0; y < high; y++) t[y] = new V(block[(y * wide + x)..]);
            else
                for (var y = 0; y < high; y++)
                {
                    few.Clear();
                    block.Slice(y * wide + x, wide - x).CopyTo(few);
                    t[y] = new V(few);
                }
            if (kind == 1) Sines(t, high, s_sines[log - 2]);
            else Cosines(t, log);
            for (var y = 0; y < high; y++)
            {
                if (whole) t[y].CopyTo(block[(y * wide + x)..]);
                else
                {
                    t[y].CopyTo(few);
                    few[..(wide - x)].CopyTo(block[(y * wide + x)..]);
                }
            }
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Sines(Span<V> t, int n, ReadOnlySpan<float> weights)
    {
        var from = t.Slice(64, n);
        var scale = new V(MathF.Sqrt(8));
        for (var i = 0; i < n; i++) from[i] = t[i] * scale;
        for (var k = 0; k < n; k++)
        {
            var row = weights.Slice(k * n, n);
            var sum = from[0] * row[0];
            for (var i = 1; i < row.Length; i++) sum += from[i] * row[i];
            t[k] = sum;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Cosines(Span<V> t, int log)
    {
        var n = 1 << log;
        if (log == 2) Cosine4(t);
        else if (log == 3) Cosine8(t);
        else if (log == 4) Cosine16(t, t.Slice(64, 16));
        else if (log == 5) Cosine32(t, t.Slice(64, 32));
        else
        {
            var half = t.Slice(64, 64);
            Split(t, half, 64);
            Cosine32(half[..32], t[..32]);
            Cosine32(half.Slice(32, 32), t[..32]);
            Join(t, half, 64);
        }
        // √(2/n) and √(1/n) keep the length; √8 more, because the rows give as much again.
        var scale = new V(MathF.Sqrt(16f / n));
        t[0] *= new V(MathF.Sqrt(8f / n));
        for (var i = 1; i < n; i++) t[i] *= scale;
    }

    // After B. G. Lee: sums of opposite pixels give the even numbers, and weighted differences the odd ones, both with a transform of half the length.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Split(Span<V> t, Span<V> to, int n)
    {
        var weights = s_halves.AsSpan(n / 2, n / 2);
        var half = n / 2;
        for (var i = 0; i < weights.Length; i++)
        {
            var (a, b) = (t[i], t[n - 1 - i]);
            to[i] = a + b;
            to[half + i] = (a - b) * weights[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Join(Span<V> t, Span<V> from, int n)
    {
        var half = n / 2;
        for (var i = 0; i < half - 1; i++)
        {
            t[2 * i] = from[i];
            t[2 * i + 1] = from[half + i] + from[half + i + 1];
        }
        t[n - 2] = from[half - 1];
        t[n - 1] = from[n - 1];
    }

    [MethodImpl(Lanes.Hot)]
    private static void Cosine32(Span<V> t, Span<V> room)
    {
        Span<V> half = stackalloc V[32];
        Split(t, half, 32);
        Cosine16(half[..16], room[..16]);
        Cosine16(half.Slice(16, 16), room[..16]);
        Join(t, half, 32);
    }

    [MethodImpl(Lanes.Hot)]
    private static void Cosine16(Span<V> t, Span<V> half)
    {
        Split(t, half, 16);
        Cosine8(half[..8]);
        Cosine8(half.Slice(8, 8));
        Join(t, half, 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Cosine8(Span<V> t)
    {
        var w = s_halves.AsSpan(4, 4);
        var (a, b, c, d) = (t[0] + t[7], t[1] + t[6], t[2] + t[5], t[3] + t[4]);
        var (e, f, g, h) = ((t[0] - t[7]) * w[0], (t[1] - t[6]) * w[1], (t[2] - t[5]) * w[2], (t[3] - t[4]) * w[3]);
        Four(ref a, ref b, ref c, ref d);
        Four(ref e, ref f, ref g, ref h);
        (t[0], t[2], t[4], t[6]) = (a, b, c, d);
        (t[1], t[3], t[5], t[7]) = (e + f, f + g, g + h, h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Cosine4(Span<V> t)
    {
        var (a, b, c, d) = (t[0], t[1], t[2], t[3]);
        Four(ref a, ref b, ref c, ref d);
        (t[0], t[1], t[2], t[3]) = (a, b, c, d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Four(ref V a, ref V b, ref V c, ref V d)
    {
        var (sum, sum2) = (a + d, b + c);
        var (less, less2) = ((a - d) * 0.5411961f, (b - c) * 1.306563f); // 1 / (2 cos(π/8)) and 1 / (2 cos(3π/8))
        var (even, odd) = ((sum - sum2) * 0.70710678f, (less - less2) * 0.70710678f);
        (a, b, c, d) = (sum + sum2, less + less2 + odd, even, odd);
    }

    /// <summary>
    /// How much the difference between a block and a guess would cost, roughly: the sum of its numbers after the simplest of transforms, on 8×8 or 4×4 pixels at
    /// a time, in the length of the pixels.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static int Rough(ReadOnlySpan<ushort> picture, int stride, ReadOnlySpan<ushort> guess, int wide, int high)
    {
        var sum = 0;
        if (Math.Min(wide, high) >= 8)
        {
            if (Avx2.IsSupported && wide >= 16)
            {
                for (var y = 0; y < high; y += 8)
                    for (var x = 0; x < wide; x += 16) sum += Rough16(picture[(y * stride + x)..], stride, guess[(y * wide + x)..], wide);
                return sum >> 3;
            }
            for (var y = 0; y < high; y += 8)
                for (var x = 0; x < wide; x += 8) sum += Rough8(picture[(y * stride + x)..], stride, guess[(y * wide + x)..], wide);
            return sum >> 3;
        }
        for (var y = 0; y < high; y += 4)
            for (var x = 0; x < wide; x += 4) sum += Rough4(picture[(y * stride + x)..], stride, guess[(y * wide + x)..], wide);
        return sum >> 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Rough8(ReadOnlySpan<ushort> picture, int stride, ReadOnlySpan<ushort> guess, int wide)
    {
        picture = picture[..(7 * stride + 8)];
        guess = guess[..(7 * wide + 8)];
        var a = Line(picture, 0, guess, 0);
        var b = Line(picture, stride, guess, wide);
        var c = Line(picture, 2 * stride, guess, 2 * wide);
        var d = Line(picture, 3 * stride, guess, 3 * wide);
        var e = Line(picture, 4 * stride, guess, 4 * wide);
        var f = Line(picture, 5 * stride, guess, 5 * wide);
        var g = Line(picture, 6 * stride, guess, 6 * wide);
        var h = Line(picture, 7 * stride, guess, 7 * wide);
        Sums(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Turn(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Sums(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        // No sum of two reaches 65 536: each is at most 64 × 255.
        var one = (Vector128.Abs(a) + Vector128.Abs(b)).AsUInt16();
        var two = (Vector128.Abs(c) + Vector128.Abs(d)).AsUInt16();
        var three = (Vector128.Abs(e) + Vector128.Abs(f)).AsUInt16();
        var four = (Vector128.Abs(g) + Vector128.Abs(h)).AsUInt16();
        return (int)Vector128.Sum(Wide(one) + Wide(two) + Wide(three) + Wide(four));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> Line(ReadOnlySpan<ushort> picture, int at, ReadOnlySpan<ushort> guess, int place) =>
            (Vector128.Create(picture.Slice(at, 8)) - Vector128.Create(guess.Slice(place, 8))).AsInt16();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<uint> Wide(Vector128<ushort> values) => (values.AsUInt32() & Vector128.Create(0xFFFFu)) + (values.AsUInt32() >> 16);
    }

    /// <summary>The same for two blocks of 8×8 beside each other.</summary>
    [MethodImpl(Lanes.Hot)]
    private static int Rough16(ReadOnlySpan<ushort> picture, int stride, ReadOnlySpan<ushort> guess, int wide)
    {
        picture = picture[..(7 * stride + 16)];
        guess = guess[..(7 * wide + 16)];
        var a = Line(picture, 0, guess, 0);
        var b = Line(picture, stride, guess, wide);
        var c = Line(picture, 2 * stride, guess, 2 * wide);
        var d = Line(picture, 3 * stride, guess, 3 * wide);
        var e = Line(picture, 4 * stride, guess, 4 * wide);
        var f = Line(picture, 5 * stride, guess, 5 * wide);
        var g = Line(picture, 6 * stride, guess, 6 * wide);
        var h = Line(picture, 7 * stride, guess, 7 * wide);
        Sums(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        var (a0, a1, a2, a3) = (Avx2.UnpackLow(a, b).AsInt32(), Avx2.UnpackHigh(a, b).AsInt32(), Avx2.UnpackLow(c, d).AsInt32(), Avx2.UnpackHigh(c, d).AsInt32());
        var (a4, a5, a6, a7) = (Avx2.UnpackLow(e, f).AsInt32(), Avx2.UnpackHigh(e, f).AsInt32(), Avx2.UnpackLow(g, h).AsInt32(), Avx2.UnpackHigh(g, h).AsInt32());
        var (b0, b1) = (Avx2.UnpackLow(a0, a2).AsInt64(), Avx2.UnpackHigh(a0, a2).AsInt64());
        var (b2, b3) = (Avx2.UnpackLow(a1, a3).AsInt64(), Avx2.UnpackHigh(a1, a3).AsInt64());
        var (b4, b5) = (Avx2.UnpackLow(a4, a6).AsInt64(), Avx2.UnpackHigh(a4, a6).AsInt64());
        var (b6, b7) = (Avx2.UnpackLow(a5, a7).AsInt64(), Avx2.UnpackHigh(a5, a7).AsInt64());
        (a, b) = (Avx2.UnpackLow(b0, b4).AsInt16(), Avx2.UnpackHigh(b0, b4).AsInt16());
        (c, d) = (Avx2.UnpackLow(b1, b5).AsInt16(), Avx2.UnpackHigh(b1, b5).AsInt16());
        (e, f) = (Avx2.UnpackLow(b2, b6).AsInt16(), Avx2.UnpackHigh(b2, b6).AsInt16());
        (g, h) = (Avx2.UnpackLow(b3, b7).AsInt16(), Avx2.UnpackHigh(b3, b7).AsInt16());
        Sums(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        var one = (Vector256.Abs(a) + Vector256.Abs(b)).AsUInt32();
        var two = (Vector256.Abs(c) + Vector256.Abs(d)).AsUInt32();
        var three = (Vector256.Abs(e) + Vector256.Abs(f)).AsUInt32();
        var four = (Vector256.Abs(g) + Vector256.Abs(h)).AsUInt32();
        var low = Vector256.Create(0xFFFFu);
        return (int)Vector256.Sum((one & low) + (one >> 16) + (two & low) + (two >> 16) + (three & low) + (three >> 16) + (four & low) + (four >> 16));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Line(ReadOnlySpan<ushort> picture, int at, ReadOnlySpan<ushort> guess, int place) =>
            (Vector256.Create(picture.Slice(at, 16)) - Vector256.Create(guess.Slice(place, 16))).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sums(ref Vector256<short> a, ref Vector256<short> b, ref Vector256<short> c, ref Vector256<short> d, ref Vector256<short> e, ref Vector256<short> f, ref Vector256<short> g, ref Vector256<short> h)
    {
        (a, b, c, d, e, f, g, h) = (a + e, b + f, c + g, d + h, a - e, b - f, c - g, d - h);
        (a, b, c, d, e, f, g, h) = (a + c, b + d, a - c, b - d, e + g, f + h, e - g, f - h);
        (a, b, c, d, e, f, g, h) = (a + b, a - b, c + d, c - d, e + f, e - f, g + h, g - h);
    }

    /// <summary>Eight rows of eight numbers become columns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Turn(ref Vector128<short> a, ref Vector128<short> b, ref Vector128<short> c, ref Vector128<short> d, ref Vector128<short> e, ref Vector128<short> f, ref Vector128<short> g, ref Vector128<short> h)
    {
        var (a0, a1, a2, a3) = (Lanes.Low(a, b), Lanes.High(a, b), Lanes.Low(c, d), Lanes.High(c, d));
        var (a4, a5, a6, a7) = (Lanes.Low(e, f), Lanes.High(e, f), Lanes.Low(g, h), Lanes.High(g, h));
        var (b0, b1) = (Lanes.Low(a0.AsInt32(), a2.AsInt32()), Lanes.High(a0.AsInt32(), a2.AsInt32()));
        var (b2, b3) = (Lanes.Low(a1.AsInt32(), a3.AsInt32()), Lanes.High(a1.AsInt32(), a3.AsInt32()));
        var (b4, b5) = (Lanes.Low(a4.AsInt32(), a6.AsInt32()), Lanes.High(a4.AsInt32(), a6.AsInt32()));
        var (b6, b7) = (Lanes.Low(a5.AsInt32(), a7.AsInt32()), Lanes.High(a5.AsInt32(), a7.AsInt32()));
        (a, b) = (Lanes.Low(b0.AsInt64(), b4.AsInt64()).AsInt16(), Lanes.High(b0.AsInt64(), b4.AsInt64()).AsInt16());
        (c, d) = (Lanes.Low(b1.AsInt64(), b5.AsInt64()).AsInt16(), Lanes.High(b1.AsInt64(), b5.AsInt64()).AsInt16());
        (e, f) = (Lanes.Low(b2.AsInt64(), b6.AsInt64()).AsInt16(), Lanes.High(b2.AsInt64(), b6.AsInt64()).AsInt16());
        (g, h) = (Lanes.Low(b3.AsInt64(), b7.AsInt64()).AsInt16(), Lanes.High(b3.AsInt64(), b7.AsInt64()).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sums(ref Vector128<short> a, ref Vector128<short> b, ref Vector128<short> c, ref Vector128<short> d, ref Vector128<short> e, ref Vector128<short> f, ref Vector128<short> g, ref Vector128<short> h)
    {
        (a, b, c, d, e, f, g, h) = (a + e, b + f, c + g, d + h, a - e, b - f, c - g, d - h);
        (a, b, c, d, e, f, g, h) = (a + c, b + d, a - c, b - d, e + g, f + h, e - g, f - h);
        (a, b, c, d, e, f, g, h) = (a + b, a - b, c + d, c - d, e + f, e - f, g + h, g - h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Rough4(ReadOnlySpan<ushort> picture, int stride, ReadOnlySpan<ushort> guess, int wide)
    {
        var a = Line(picture, 0, guess, 0);
        var b = Line(picture, stride, guess, wide);
        var c = Line(picture, 2 * stride, guess, 2 * wide);
        var d = Line(picture, 3 * stride, guess, 3 * wide);
        (a, b, c, d) = (a + c, b + d, a - c, b - d);
        (a, b, c, d) = (a + b, a - b, c + d, c - d);
        Av1Transform.Turn(ref a, ref b, ref c, ref d);
        (a, b, c, d) = (a + c, b + d, a - c, b - d);
        (a, b, c, d) = (a + b, a - b, c + d, c - d);
        return Vector128.Sum(Vector128.Abs(a) + Vector128.Abs(b) + Vector128.Abs(c) + Vector128.Abs(d));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Line(ReadOnlySpan<ushort> picture, int at, ReadOnlySpan<ushort> guess, int place) => Four(picture.Slice(at, 4)) - Four(guess.Slice(place, 4));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Four(ReadOnlySpan<ushort> from) => Vector128.WidenLower(Vector128.CreateScalar(MemoryMarshal.Read<long>(MemoryMarshal.AsBytes(from))).AsUInt16()).AsInt32();
    }

    /// <summary>The squares of all differences together.</summary>
    [MethodImpl(Lanes.Hot)]
    public static long Squares(ReadOnlySpan<short> block)
    {
        long all = 0;
        for (var i = 0; i < block.Length;)
        {
            var some = Vector128<int>.Zero;
            var end = Math.Min(block.Length, i + 4096);
            for (; i < end; i += 8)
            {
                var eight = Vector128.Create(block.Slice(i, 8));
                some += Lanes.SumPairs(eight, eight);
            }
            all += Vector128.Sum(some);
        }
        return all;
    }

    /// <summary>What has to be added to the prediction to get the picture.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void Differences(ReadOnlySpan<ushort> picture, int stride, ReadOnlySpan<ushort> guess, int guessStride, int wide, int high, Span<short> to)
    {
        for (var y = 0; y < high; y++)
        {
            var a = picture.Slice(y * stride, wide);
            var b = guess.Slice(y * guessStride, wide);
            var line = to.Slice(y * wide, wide);
            var x = 0;
            for (; x <= wide - Vector<ushort>.Count; x += Vector<ushort>.Count) Vector.AsVectorInt16(new Vector<ushort>(a[x..]) - new Vector<ushort>(b[x..])).CopyTo(line[x..]);
            for (; x <= wide - 8; x += 8) (Vector128.Create(a.Slice(x, 8)) - Vector128.Create(b.Slice(x, 8))).AsInt16().CopyTo(line[x..]);
            for (; x < wide; x++) line[x] = (short)(a[x] - b[x]);
        }
    }
}
