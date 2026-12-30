using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Kadr.Codecs;

/// <summary>
/// Baseline JPEG written from ITU-T T.81. Colours are converted, halved and transformed as floating point and rounded only once, at
/// quantisation. The Huffman tables are fitted to each photo, which needs two passes over the coefficients but makes the file smaller for free.
/// In a very large photo they are fitted to its first millions of symbols, so that the rest does not have to wait in memory.
/// </summary>
internal static class JpegWriter
{
    private const int MaxSide = 65_535;

    // The example tables of T.81, annex K, which every encoder scales by quality. Row by row.
    private static ReadOnlySpan<byte> Luma =>
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ];

    private static ReadOnlySpan<byte> Chroma =>
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];

    /// <summary>Alpha is ignored. Null when a side is longer than the format can hold.</summary>
    public static byte[]? Encode(Pixels picture, int quality, bool fullChroma = false, CancellationToken ct = default, int mostWaiting = 4_000_000) =>
        Encode(new Kept(picture), default, quality, fullChroma, ct, mostWaiting);

    /// <summary>The same for a picture that comes row by row. Null as well when the file it comes from is damaged.</summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[]? Encode(Rows picture, ReadOnlySpan<byte> source, int quality, bool fullChroma, CancellationToken ct, int mostWaiting = 4_000_000)
    {
        var (width, height) = (picture.Width, picture.Height);
        if (width > MaxSide || height > MaxSide) return null;
        var times = fullChroma ? 1 : 2; // how many luma samples share one of chroma, in each direction
        var unit = 8 * times;
        var (wide, high) = ((width + unit - 1) / unit, (height + unit - 1) / unit);
        var tables = new[] { Scale(Luma, quality), Scale(Chroma, quality) };
        Component[] components = [new(tables[0], 0), new(tables[1], 1), new(tables[1], 1)];

        var file = new Output(Math.Min(width * height / 8 + 2048, 1 << 20));
        file.Bytes([0xFF, 0xD8, 0xFF, 0xE0, 0, 16, .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        for (var i = 0; i < 2; i++)
        {
            file.Bytes([0xFF, 0xDB, 0, 67, (byte)i]);
            for (var k = 0; k < 64; k++) file.Bytes([tables[i][Jpeg.ZigZag[k]]]);
        }
        file.Bytes([0xFF, 0xC0, 0, 17, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, (byte)(times << 4 | times), 0, 2, 0x11, 1, 3, 0x11, 1]);

        // One row of units at a time goes from pixels to symbols. The symbols wait until they are counted and the codes for them are known.
        var stride = wide * unit;
        float[][] samples = [new float[stride * unit], new float[stride * unit], new float[stride * unit]];
        float[][] halves = fullChroma ? [samples[1], samples[2]] : [new float[stride / 2 * 8], new float[stride / 2 * 8]];
        var line = new byte[width * 4];
        var symbols = new Symbols();
        int[]? words = null;
        for (var row = 0; row < high; row++)
        {
            ct.ThrowIfCancellationRequested();
            for (var y = 0; y < unit; y++)
            {
                if (row * unit + y < height && !picture.Next(source, line)) return null; // below the last row that one goes on
                ToYcc(MemoryMarshal.Cast<byte, uint>(line.AsSpan()), samples[0].AsSpan(y * stride, stride), samples[1].AsSpan(y * stride, stride), samples[2].AsSpan(y * stride, stride));
            }
            if (!fullChroma) for (var c = 0; c < 2; c++) Halve(samples[c + 1], stride, halves[c]);
            symbols.Reserve(wide * (times * times + 2) * 65, mostWaiting);
            for (var x = 0; x < wide; x++)
            {
                for (var i = 0; i < times * times; i++) components[0].Block(samples[0].AsSpan(i / times * 8 * stride + (x * times + i % times) * 8), stride, symbols);
                for (var c = 0; c < 2; c++) components[c + 1].Block(halves[c].AsSpan(x * 8), stride / times, symbols);
            }
            if (row < high - 1 && symbols.Length < mostWaiting) continue;
            if (words is null)
            {
                if (row < high - 1) symbols.ExpectAll();
                words = new int[4 * 256];
                for (var i = 0; i < 4; i++) WriteCode(symbols.Counts.AsSpan(i * 256, 256), words.AsSpan(i * 256, 256), file, (i & 1) << 4 | i >> 1);
                file.Bytes([0xFF, 0xDA, 0, 12, 3, 1, 0, 2, 0x11, 3, 0x11, 0, 63, 0]);
            }
            symbols.Write(words, file);
        }
        file.Finish();
        file.Bytes([0xFF, 0xD9]);
        return file.ToArray();
    }

    /// <summary>By how much a quality multiplies the steps of the example tables.</summary>
    public static int Percent(int quality) => quality < 50 ? 5000 / Math.Max(quality, 1) : 200 - 2 * quality;

    [MethodImpl(Lanes.Hot)]
    private static byte[] Scale(ReadOnlySpan<byte> table, int quality)
    {
        var percent = Percent(quality);
        var scaled = new byte[64];
        for (var i = 0; i < 64; i++) scaled[i] = (byte)Math.Clamp((table[i] * percent + 50) / 100, 1, 255);
        return scaled;
    }

    /// <summary>One line to luma around zero and two chromas, with the last pixel repeated up to the edge of the unit.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void ToYcc(ReadOnlySpan<uint> line, Span<float> luma, Span<float> blue, Span<float> red)
    {
        var x = 0;
        var low = new Vector<uint>(255);
        for (; x + Vector<uint>.Count <= line.Length; x += Vector<uint>.Count)
        {
            var pixels = new Vector<uint>(line[x..]);
            var (r, g, b) = (Vector.ConvertToSingle((pixels & low).As<uint, int>()), Vector.ConvertToSingle((pixels >> 8 & low).As<uint, int>()), Vector.ConvertToSingle((pixels >> 16 & low).As<uint, int>()));
            (r * 0.299f + g * 0.587f + b * 0.114f - new Vector<float>(128)).CopyTo(luma[x..]);
            (b * 0.5f - r * 0.168735892f - g * 0.331264108f).CopyTo(blue[x..]);
            (r * 0.5f - g * 0.418687589f - b * 0.081312411f).CopyTo(red[x..]);
        }
        for (; x < line.Length; x++)
        {
            float r = line[x] & 255, g = line[x] >> 8 & 255, b = line[x] >> 16 & 255;
            luma[x] = r * 0.299f + g * 0.587f + b * 0.114f - 128;
            blue[x] = b * 0.5f - r * 0.168735892f - g * 0.331264108f;
            red[x] = r * 0.5f - g * 0.418687589f - b * 0.081312411f;
        }
        luma[x..].Fill(luma[x - 1]);
        blue[x..].Fill(blue[x - 1]);
        red[x..].Fill(red[x - 1]);
    }

    /// <summary>Averages every two by two.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Halve(ReadOnlySpan<float> from, int stride, Span<float> into)
    {
        for (var y = 0; y < 8; y++)
        {
            var above = from.Slice(y * 2 * stride, stride);
            var below = from.Slice((y * 2 + 1) * stride, stride);
            var line = into.Slice(y * (stride / 2), stride / 2);
            var x = 0;
            if (Sse.IsSupported)
                for (; x + 4 <= line.Length; x += 4)
                {
                    var a = Vector128.Create(above.Slice(x * 2, 4)) + Vector128.Create(below.Slice(x * 2, 4));
                    var b = Vector128.Create(above.Slice(x * 2 + 4, 4)) + Vector128.Create(below.Slice(x * 2 + 4, 4));
                    ((Sse.Shuffle(a, b, 0b10_00_10_00) + Sse.Shuffle(a, b, 0b11_01_11_01)) * 0.25f).CopyTo(line[x..]);
                }
            for (; x < line.Length; x++) line[x] = (above[x * 2] + below[x * 2] + (above[x * 2 + 1] + below[x * 2 + 1])) * 0.25f;
        }
    }

    /// <summary>Luma, blue or red: turns its blocks into symbols.</summary>
    private sealed class Component(byte[] table, int kind)
    {
        private readonly float[] _factors = Factors(table);
        private readonly short[] _plain = new short[64];
        private int _previous;

        [MethodImpl(Lanes.Hot)]
        private static float[] Factors(byte[] table)
        {
            var factors = new float[64];
            for (var k = 0; k < 64; k++) factors[Array.IndexOf(Places, (byte)k)] = 1f / table[Jpeg.ZigZag[k]];
            return factors;
        }

        [MethodImpl(Lanes.Hot)]
        public void Block(ReadOnlySpan<float> samples, int stride, Symbols symbols)
        {
            Transform(samples, stride, _factors, _plain);
            ReadOnlySpan<short> plain = _plain;
            ReadOnlySpan<byte> places = Places, origins = Origins;
            ulong used = 0; // most coefficients are zero, so only the others are looked at, in the order of the zigzag
            for (var row = 0; row < 64; row += 16)
            {
                var empty = Vector128.Narrow(Vector128.Equals(Vector128.Create(plain.Slice(row, 8)), Vector128<short>.Zero), Vector128.Equals(Vector128.Create(plain.Slice(row + 8, 8)), Vector128<short>.Zero));
                for (var rest = ~empty.ExtractMostSignificantBits() & 0xFFFF; rest != 0; rest &= rest - 1) used |= 1ul << places[row + BitOperations.TrailingZeroCount(rest)];
            }

            var list = symbols.Room(65);
            var counts = symbols.Counts.AsSpan(kind * 512, 512);
            var length = 0;
            list[length++] = Symbols.Item(counts, 0, plain[0] - _previous) + First;
            _previous = plain[0];
            var last = 0;
            for (used &= ~1ul; used != 0; used &= used - 1)
            {
                var k = BitOperations.TrailingZeroCount(used);
                var zeros = k - last - 1;
                for (; zeros > 15; zeros -= 16) list[length++] = Symbols.Item(counts, 256 + 0xF0, 0) + First;
                list[length++] = Symbols.Item(counts, 256 + (zeros << 4), plain[origins[k]]) + First;
                last = k;
            }
            if (last < 63) list[length++] = Symbols.Item(counts, 256, 0) + First;
            symbols.Took(length);
        }

        /// <summary>What sets the symbols of this component apart in the list.</summary>
        private uint First => (uint)kind << 9 + Symbols.Below;
    }

    /// <summary>Everything that will be written, in the order of the file: which code, which symbol, and the bits of the value after it.</summary>
    private sealed class Symbols
    {
        private const int ValueBits = 11, SizeBits = 4;
        public const int Below = ValueBits + SizeBits; // bits below the symbol
        private uint[] _list = [];
        private int _length;

        /// <summary>How many wait to be written.</summary>
        public int Length => _length;

        /// <summary>How often each symbol is used: 256 places for every code.</summary>
        public int[] Counts { get; } = new int[4 * 256];

        /// <summary>Makes room for a row. There are never more than <paramref name="most"/> symbols before it.</summary>
        public void Reserve(int more, int most)
        {
            if (_list.Length - _length < more) Array.Resize(ref _list, Math.Max((int)Math.Min(_list.Length * 2L, (long)most + more), _length + more));
        }

        /// <summary>Makes room in the codes for symbols that have not come up yet.</summary>
        [MethodImpl(Lanes.Hot)]
        public void ExpectAll()
        {
            for (var chroma = 0; chroma < 1024; chroma += 512)
            {
                for (var size = 0; size <= 11; size++) Counts[chroma + size]++;
                foreach (var zeros in (ReadOnlySpan<int>)[0, 15]) Counts[chroma + 256 + zeros * 16]++;
                for (var symbol = 0; symbol < 256; symbol++) if ((symbol & 15) is >= 1 and <= 10) Counts[chroma + 256 + symbol]++;
            }
        }

        /// <summary>Where the next symbols go. <see cref="Reserve"/> has made sure that there is room for a whole row.</summary>
        public Span<uint> Room(int most) => _list.AsSpan(_length, most);

        public void Took(int count) => _length += count;

        /// <summary>One more use of the symbol, which lacks the size of its value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Item(Span<int> counts, int symbol, int value)
        {
            var sign = value >> 31;
            var size = 32 - BitOperations.LeadingZeroCount((uint)((value ^ sign) - sign));
            symbol |= size;
            counts[symbol]++;
            return (uint)(symbol << Below | size << ValueBits | value + (sign & (1 << size) - 1));
        }

        [MethodImpl(Lanes.Hot)]
        public void Write(ReadOnlySpan<int> words, Output file)
        {
            var list = _list.AsSpan(0, _length);
            while (!list.IsEmpty)
            {
                var some = list[..Math.Min(list.Length, 4096)];
                var room = file.Room(some.Length * 8);
                var (bits, count, at) = (file.Waiting, file.Count, 0); // kept in registers
                foreach (var item in some)
                {
                    var word = words[(int)(item >> Below)];
                    var size = (int)(item >> ValueBits) & (1 << SizeBits) - 1;
                    var length = (word & 255) + size;
                    bits = bits << length | (uint)(word >> 8 << size | (int)item & (1 << ValueBits) - 1);
                    count += length;
                    if (count < 32) continue;
                    count -= 32;
                    var four = (uint)(bits >> count);
                    if (((~four - 0x01010101) & four & 0x80808080) == 0) // no byte is 0xFF
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(room[at..], four);
                        at += 4;
                    }
                    else
                        for (var shift = 24; shift >= 0; shift -= 8) at += Output.Stuffed((byte)(four >> shift), room[at..]);
                }
                file.Took(at, bits, count);
                list = list[some.Length..];
            }
            _length = 0;
        }
    }

    // The transform leaves each row as frequencies 0 2 4 6 1 3 5 7; this is where each of them goes in the zigzag.
    private static readonly byte[] Places = BuildPlaces();

    [MethodImpl(Lanes.Hot)]
    private static byte[] BuildPlaces()
    {
        var places = new byte[64];
        for (var k = 0; k < 64; k++) places[Jpeg.ZigZag[k] & ~7 | (Jpeg.ZigZag[k] & 7) >> 1 | (Jpeg.ZigZag[k] & 1) << 2] = (byte)k;
        return places;
    }

    // And where each place of the zigzag is found in those rows.
    private static readonly byte[] Origins = [.. Enumerable.Range(0, 64).Select(k => (byte)Array.IndexOf(Places, (byte)k))];

    // The cosines of the 8-point DCT for its even and odd frequencies: [frequency / 2 * 4 + distance from the edge].
    private static readonly float[] Even = Waves(0), Odd = Waves(1);

    [MethodImpl(Lanes.Hot)]
    private static float[] Waves(int first)
    {
        var waves = new float[16];
        for (var u = 0; u < 4; u++)
            for (var x = 0; x < 4; x++)
                waves[u * 4 + x] = (float)((u + first == 0 ? Math.Sqrt(0.125) : 0.5) * Math.Cos((2 * x + 1) * (2 * u + first) * Math.PI / 16));
        return waves;
    }

    /// <summary>Forward DCT and quantisation of one block. Sums and differences of mirrored samples halve the work in both directions.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Transform(ReadOnlySpan<float> samples, int stride, ReadOnlySpan<float> factors, Span<short> into)
    {
        if (Avx.IsSupported)
        {
            TransformWide(samples, stride, factors, into);
            return;
        }
        ReadOnlySpan<float> even = Even, odd = Odd;
        Span<float> middle = stackalloc float[64];
        for (var side = 0; side < 8; side += 4)
        {
            var (r0, r1, r2, r3) = (Row(samples, 0), Row(samples, 1), Row(samples, 2), Row(samples, 3));
            var (r4, r5, r6, r7) = (Row(samples, 4), Row(samples, 5), Row(samples, 6), Row(samples, 7));
            var (s0, s1, s2, s3) = (r0 + r7, r1 + r6, r2 + r5, r3 + r4);
            var (d0, d1, d2, d3) = (r0 - r7, r1 - r6, r2 - r5, r3 - r4);
            for (var u = 0; u < 4; u++)
            {
                (s0 * even[u * 4] + s1 * even[u * 4 + 1] + s2 * even[u * 4 + 2] + s3 * even[u * 4 + 3]).CopyTo(middle[(u * 16 + side)..]);
                (d0 * odd[u * 4] + d1 * odd[u * 4 + 1] + d2 * odd[u * 4 + 2] + d3 * odd[u * 4 + 3]).CopyTo(middle[(u * 16 + 8 + side)..]);
            }

            Vector128<float> Row(ReadOnlySpan<float> from, int y) => Vector128.Create(from.Slice(y * stride + side, 4));
        }
        var (e0, e1, e2, e3) = (Column(even, 0), Column(even, 1), Column(even, 2), Column(even, 3));
        var (o0, o1, o2, o3) = (Column(odd, 0), Column(odd, 1), Column(odd, 2), Column(odd, 3));
        var half = Vector128.Create(0.5f);
        for (var v = 0; v < 64; v += 8)
        {
            var left = Vector128.Create((ReadOnlySpan<float>)middle.Slice(v, 4));
            var right = Vector128.Shuffle(Vector128.Create((ReadOnlySpan<float>)middle.Slice(v + 4, 4)), Vector128.Create(3, 2, 1, 0));
            var (s, d) = (left + right, left - right);
            var low = Vector128.Shuffle(s, Vector128.Create(0)) * e0 + Vector128.Shuffle(s, Vector128.Create(1)) * e1 + Vector128.Shuffle(s, Vector128.Create(2)) * e2 + Vector128.Shuffle(s, Vector128.Create(3)) * e3;
            var high = Vector128.Shuffle(d, Vector128.Create(0)) * o0 + Vector128.Shuffle(d, Vector128.Create(1)) * o1 + Vector128.Shuffle(d, Vector128.Create(2)) * o2 + Vector128.Shuffle(d, Vector128.Create(3)) * o3;
            low *= Vector128.Create(factors.Slice(v, 4));
            high *= Vector128.Create(factors.Slice(v + 4, 4));
            Vector128.Narrow(Round(low, half), Round(high, half)).CopyTo(into[v..]);
        }

        static Vector128<float> Column(ReadOnlySpan<float> waves, int x) => Vector128.Create(waves[x], waves[4 + x], waves[8 + x], waves[12 + x]);

        // To the nearest, and never outside what a baseline file can hold.
        static Vector128<int> Round(Vector128<float> values, Vector128<float> half)
        {
            var away = values + (values & Vector128.Create(-0f) | half);
            return Vector128.Min(Vector128.Max(Vector128.ConvertToInt32(away), Vector128.Create(-1023)), Vector128.Create(1023));
        }
    }

    // Every even and odd frequency of the DCT at one distance from the edge.
    private static readonly Vector256<float>[] Both = [.. Enumerable.Range(0, 4).Select(x => Vector256.Create(Even[x], Even[4 + x], Even[8 + x], Even[12 + x], Odd[x], Odd[4 + x], Odd[8 + x], Odd[12 + x]))];

    /// <summary>The same sums in the same order, eight at a time. Processors have had this for numbers with a point since before AVX2.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void TransformWide(ReadOnlySpan<float> samples, int stride, ReadOnlySpan<float> factors, Span<short> into)
    {
        ReadOnlySpan<float> even = Even, odd = Odd;
        Span<float> middle = stackalloc float[64];
        var (r0, r1, r2, r3) = (Vector256.Create(samples[..8]), Vector256.Create(samples.Slice(stride, 8)), Vector256.Create(samples.Slice(stride * 2, 8)), Vector256.Create(samples.Slice(stride * 3, 8)));
        var (r4, r5, r6, r7) = (Vector256.Create(samples.Slice(stride * 4, 8)), Vector256.Create(samples.Slice(stride * 5, 8)), Vector256.Create(samples.Slice(stride * 6, 8)), Vector256.Create(samples.Slice(stride * 7, 8)));
        var (s0, s1, s2, s3) = (r0 + r7, r1 + r6, r2 + r5, r3 + r4);
        var (d0, d1, d2, d3) = (r0 - r7, r1 - r6, r2 - r5, r3 - r4);
        for (var u = 0; u < 4; u++)
        {
            (s0 * even[u * 4] + s1 * even[u * 4 + 1] + s2 * even[u * 4 + 2] + s3 * even[u * 4 + 3]).CopyTo(middle.Slice(u * 16, 8));
            (d0 * odd[u * 4] + d1 * odd[u * 4 + 1] + d2 * odd[u * 4 + 2] + d3 * odd[u * 4 + 3]).CopyTo(middle.Slice(u * 16 + 8, 8));
        }
        ReadOnlySpan<Vector256<float>> both = Both;
        var (b0, b1, b2, b3) = (both[0], both[1], both[2], both[3]);
        for (var v = 0; v < 64; v += 8)
        {
            var left = Vector128.Create((ReadOnlySpan<float>)middle.Slice(v, 4));
            var right = Vector128.Shuffle(Vector128.Create((ReadOnlySpan<float>)middle.Slice(v + 4, 4)), Vector128.Create(3, 2, 1, 0));
            var sides = Vector256.Create(left + right, left - right);
            var values = (Avx.Permute(sides, 0b00_00_00_00) * b0 + Avx.Permute(sides, 0b01_01_01_01) * b1 + Avx.Permute(sides, 0b10_10_10_10) * b2 + Avx.Permute(sides, 0b11_11_11_11) * b3) * Vector256.Create(factors.Slice(v, 8));
            // To the nearest, and never outside what a baseline file can hold.
            values = Avx.Min(Avx.Max(values + (values & Vector256.Create(-0f) | Vector256.Create(0.5f)), Vector256.Create(-1023f)), Vector256.Create(1023f));
            var whole = Avx.ConvertToVector256Int32WithTruncation(values);
            Vector128.Narrow(whole.GetLower(), whole.GetUpper()).CopyTo(into[v..]);
        }
    }

    /// <summary>
    /// Finds the best code of at most 16 bits for the given counts and describes it in the file. Each word comes out with its length in the
    /// lowest byte. Huffman's method, then T.81 figure K.3 for codes that came out too long.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static void WriteCode(ReadOnlySpan<int> counts, Span<int> words, Output file, int id)
    {
        // One extra symbol takes the code of all ones, which the format forbids.
        const int Forbidden = 256;
        var all = new long[257];
        for (var i = 0; i < 256; i++) all[i] = counts[i];
        all[Forbidden] = 1;
        // Two queues, both in rising order: symbols by their count, and groups in the order they were made. The two rarest are always in front.
        var used = Enumerable.Range(0, 257).Where(i => all[i] > 0).OrderBy(i => all[i]).ThenByDescending(i => i).ToArray();
        var weights = new long[used.Length * 2];
        var parents = new int[used.Length * 2];
        for (var i = 0; i < used.Length; i++) weights[i] = all[used[i]];
        var (symbol, group, made) = (0, used.Length, used.Length);
        for (; made < used.Length * 2 - 1; made++)
            for (var i = 0; i < 2; i++)
            {
                var rarest = symbol < used.Length && (group >= made || weights[symbol] <= weights[group]) ? symbol++ : group++;
                weights[made] += weights[rarest];
                parents[rarest] = made;
            }
        var depths = new int[made];
        for (var i = made - 2; i >= 0; i--) depths[i] = depths[parents[i]] + 1;

        var perLength = new int[258];
        for (var i = 0; i < used.Length; i++) perLength[depths[i]]++;
        for (var bits = 257; bits > 16; bits--)
            while (perLength[bits] > 0)
            {
                var shorter = bits - 2;
                while (perLength[shorter] == 0) shorter--;
                perLength[bits] -= 2;
                perLength[bits - 1]++;
                perLength[shorter + 1] += 2;
                perLength[shorter]--;
            }
        var longest = 16;
        while (perLength[longest] == 0) longest--;
        perLength[longest]--;

        // The most frequent symbols are at the end of the queue and get the shortest words.
        var sorted = used.Where(i => i != Forbidden).Reverse().Select(i => (byte)i).ToArray();
        file.Bytes([0xFF, 0xC4, (byte)(19 + sorted.Length >> 8), (byte)(19 + sorted.Length), (byte)id]);
        for (var bits = 1; bits <= 16; bits++) file.Bytes([(byte)perLength[bits]]);
        file.Bytes(sorted);
        var (word, at) = (0, 0);
        for (var bits = 1; bits <= 16; bits++, word <<= 1)
            for (var i = 0; i < perLength[bits]; i++, word++) words[sorted[at++]] = word << 8 | bits;
    }

    /// <summary>The file in pieces, so that a long one is not copied each time it outgrows its place.</summary>
    private sealed class Output(int pieceLength)
    {
        private readonly List<ArraySegment<byte>> _full = [];
        private byte[] _piece = new byte[pieceLength];
        private int _length;

        public void Bytes(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(Room(bytes.Length));
            _length += bytes.Length;
        }

        /// <summary>Bits that do not fill four bytes yet, and how many of them.</summary>
        public ulong Waiting { get; private set; }

        /// <inheritdoc cref="Waiting"/>
        public int Count { get; private set; }

        public Span<byte> Room(int bytes)
        {
            if (_piece.Length - _length < bytes)
            {
                _full.Add(new(_piece, 0, _length));
                (_piece, _length) = (new byte[Math.Max(pieceLength, bytes)], 0);
            }
            return _piece.AsSpan(_length, bytes);
        }

        public void Took(int bytes, ulong waiting, int count)
        {
            _length += bytes;
            (Waiting, Count) = (waiting, count);
        }

        /// <summary>Fills the last byte with ones.</summary>
        [MethodImpl(Lanes.Hot)]
        public void Finish()
        {
            var room = Room(10);
            var (free, at) = (-Count & 7, 0);
            var bits = Waiting << free | (1u << free) - 1;
            for (var count = Count + free; count > 0;) at += Stuffed((byte)(bits >> (count -= 8)), room[at..]);
            Took(at, 0, 0);
        }

        /// <summary>One byte, and a zero after 0xFF, so that it does not look like a marker.</summary>
        [MethodImpl(Lanes.Hot)]
        public static int Stuffed(byte value, Span<byte> into)
        {
            into[0] = value;
            if (value != 0xFF) return 1;
            into[1] = 0;
            return 2;
        }

        [MethodImpl(Lanes.Hot)]
        public byte[] ToArray()
        {
            var file = GC.AllocateUninitializedArray<byte>(_full.Sum(piece => piece.Count) + _length);
            var at = 0;
            foreach (var piece in _full)
            {
                piece.AsSpan().CopyTo(file.AsSpan(at));
                at += piece.Count;
            }
            _piece.AsSpan(0, _length).CopyTo(file.AsSpan(at));
            return file;
        }
    }
}
