using System.Buffers.Binary;
using System.Numerics;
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
    public static byte[]? Encode(Pixels picture, int quality, bool fullChroma = false, CancellationToken ct = default, int mostWaiting = 4_000_000)
    {
        var (width, height, _) = picture;
        if (width > MaxSide || height > MaxSide) return null;
        var times = fullChroma ? 1 : 2; // how many luma samples share one of chroma, in each direction
        var unit = 8 * times;
        var (wide, high) = ((width + unit - 1) / unit, (height + unit - 1) / unit);
        var tables = new[] { Scale(Luma, quality), Scale(Chroma, quality) };
        Component[] components = [new(tables[0], 0), new(tables[1], 1), new(tables[1], 1)];

        var file = new Output(picture.Rgba.Length / 32 + 2048);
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
        var symbols = new Symbols();
        int[]? words = null;
        for (var row = 0; row < high; row++)
        {
            ct.ThrowIfCancellationRequested();
            for (var y = 0; y < unit; y++)
            {
                var line = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan(Math.Min(row * unit + y, height - 1) * width * 4, width * 4));
                ToYcc(line, samples[0].AsSpan(y * stride, stride), samples[1].AsSpan(y * stride, stride), samples[2].AsSpan(y * stride, stride));
            }
            if (!fullChroma) for (var c = 0; c < 2; c++) Halve(samples[c + 1], stride, halves[c]);
            symbols.Reserve(wide * (times * times + 2) * 65);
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

    private static byte[] Scale(ReadOnlySpan<byte> table, int quality)
    {
        var percent = quality < 50 ? 5000 / Math.Max(quality, 1) : 200 - 2 * quality;
        var scaled = new byte[64];
        for (var i = 0; i < 64; i++) scaled[i] = (byte)Math.Clamp((table[i] * percent + 50) / 100, 1, 255);
        return scaled;
    }

    /// <summary>One line to luma around zero and two chromas, with the last pixel repeated up to the edge of the unit.</summary>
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
        private readonly short[] _plain = new short[64], _ordered = new short[64];
        private int _previous;

        private static float[] Factors(byte[] table)
        {
            var factors = new float[64];
            for (var k = 0; k < 64; k++) factors[Array.IndexOf(Places, (byte)k)] = 1f / table[Jpeg.ZigZag[k]];
            return factors;
        }

        public void Block(ReadOnlySpan<float> samples, int stride, Symbols symbols)
        {
            Transform(samples, stride, _factors, _plain);
            // Most coefficients are zero, so only the others are put in order.
            ReadOnlySpan<short> plain = _plain;
            ReadOnlySpan<byte> places = Places;
            var ordered = _ordered.AsSpan(0, 64);
            ulong used = 0;
            for (var row = 0; row < 64; row += 16)
            {
                var empty = Vector128.Narrow(Vector128.Equals(Vector128.Create(plain.Slice(row, 8)), Vector128<short>.Zero), Vector128.Equals(Vector128.Create(plain.Slice(row + 8, 8)), Vector128<short>.Zero));
                for (var rest = ~empty.ExtractMostSignificantBits() & 0xFFFF; rest != 0; rest &= rest - 1)
                {
                    var from = row + BitOperations.TrailingZeroCount(rest);
                    var k = places[from];
                    ordered[k] = plain[from];
                    used |= 1ul << k;
                }
            }

            symbols.Add(kind * 2, 0, plain[0] - _previous);
            _previous = plain[0];
            var last = 0;
            for (used &= ~1ul; used != 0; used &= used - 1)
            {
                var k = BitOperations.TrailingZeroCount(used);
                var zeros = k - last - 1;
                for (; zeros > 15; zeros -= 16) symbols.Add(kind * 2 + 1, 15, 0);
                symbols.Add(kind * 2 + 1, zeros, ordered[k]);
                last = k;
            }
            if (last < 63) symbols.Add(kind * 2 + 1, 0, 0);
        }
    }

    /// <summary>Everything that will be written, in the order of the file: which code, which symbol, and the bits of the value after it.</summary>
    private sealed class Symbols
    {
        private const int ValueBits = 11, SizeBits = 4;
        private uint[] _list = [];
        private int _length;

        /// <summary>How many wait to be written.</summary>
        public int Length => _length;

        /// <summary>How often each symbol is used: 256 places for every code.</summary>
        public int[] Counts { get; } = new int[4 * 256];

        public void Reserve(int more)
        {
            if (_list.Length - _length < more) Array.Resize(ref _list, Math.Max(_list.Length * 2, _length + more));
        }

        /// <summary>Makes room in the codes for symbols that have not come up yet.</summary>
        public void ExpectAll()
        {
            for (var chroma = 0; chroma < 1024; chroma += 512)
            {
                for (var size = 0; size <= 11; size++) Counts[chroma + size]++;
                foreach (var zeros in (ReadOnlySpan<int>)[0, 15]) Counts[chroma + 256 + zeros * 16]++;
                for (var symbol = 0; symbol < 256; symbol++) if ((symbol & 15) is >= 1 and <= 10) Counts[chroma + 256 + symbol]++;
            }
        }

        public void Add(int code, int zeros, int value)
        {
            var size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(value));
            var symbol = code << 8 | zeros << 4 | size;
            Counts[symbol]++;
            if (value < 0) value += (1 << size) - 1;
            _list[_length++] = (uint)(symbol << ValueBits + SizeBits | size << ValueBits | value);
        }

        public void Write(ReadOnlySpan<int> words, Output file)
        {
            foreach (var item in _list.AsSpan(0, _length))
            {
                var word = words[(int)(item >> ValueBits + SizeBits)];
                var size = (int)(item >> ValueBits) & (1 << SizeBits) - 1;
                file.Bits(word >> 8 << size | (int)item & (1 << ValueBits) - 1, (word & 255) + size);
            }
            _length = 0;
        }
    }

    // The transform leaves each row as frequencies 0 2 4 6 1 3 5 7; this is where each of them goes in the zigzag.
    private static readonly byte[] Places = BuildPlaces();

    private static byte[] BuildPlaces()
    {
        var places = new byte[64];
        for (var k = 0; k < 64; k++) places[Jpeg.ZigZag[k] & ~7 | (Jpeg.ZigZag[k] & 7) >> 1 | (Jpeg.ZigZag[k] & 1) << 2] = (byte)k;
        return places;
    }

    // The cosines of the 8-point DCT for its even and odd frequencies: [frequency / 2 * 4 + distance from the edge].
    private static readonly float[] Even = Waves(0), Odd = Waves(1);

    private static float[] Waves(int first)
    {
        var waves = new float[16];
        for (var u = 0; u < 4; u++)
            for (var x = 0; x < 4; x++)
                waves[u * 4 + x] = (float)((u + first == 0 ? Math.Sqrt(0.125) : 0.5) * Math.Cos((2 * x + 1) * (2 * u + first) * Math.PI / 16));
        return waves;
    }

    /// <summary>Forward DCT and quantisation of one block. Sums and differences of mirrored samples halve the work in both directions.</summary>
    private static void Transform(ReadOnlySpan<float> samples, int stride, ReadOnlySpan<float> factors, Span<short> into)
    {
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

    /// <summary>
    /// Finds the best code of at most 16 bits for the given counts and describes it in the file. Each word comes out with its length in the
    /// lowest byte. Huffman's method, then T.81 figure K.3 for codes that came out too long.
    /// </summary>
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

    private sealed class Output(int capacity)
    {
        private byte[] _file = new byte[capacity];
        private int _length, _count;
        private ulong _bits;

        public void Bytes(ReadOnlySpan<byte> bytes)
        {
            if (_file.Length - _length < bytes.Length) Array.Resize(ref _file, Math.Max(_file.Length * 2, _length + bytes.Length));
            bytes.CopyTo(_file.AsSpan(_length));
            _length += bytes.Length;
        }

        /// <summary>A code of up to 16 bits together with the value that follows it, up to 11.</summary>
        public void Bits(int bits, int length)
        {
            _bits = _bits << length | (uint)bits;
            _count += length;
            if (_count >= 32) Four();
        }

        private void Four()
        {
            _count -= 32;
            var four = (uint)(_bits >> _count);
            if (_file.Length - _length < 8) Array.Resize(ref _file, _file.Length * 2);
            if (((~four - 0x01010101) & four & 0x80808080) == 0) // no byte is 0xFF
            {
                BinaryPrimitives.WriteUInt32BigEndian(_file.AsSpan(_length), four);
                _length += 4;
            }
            else
                for (var shift = 24; shift >= 0; shift -= 8) Stuffed((byte)(four >> shift));
        }

        /// <summary>Fills the last byte with ones.</summary>
        public void Finish()
        {
            if (_file.Length - _length < 10) Array.Resize(ref _file, _file.Length + 16);
            var free = -_count & 7;
            _bits = _bits << free | (1u << free) - 1;
            for (_count += free; _count > 0;) Stuffed((byte)(_bits >> (_count -= 8)));
        }

        public byte[] ToArray() => _file.AsSpan(0, _length).ToArray();

        private void Stuffed(byte value)
        {
            _file[_length++] = value;
            if (value == 0xFF) _file[_length++] = 0; // so that it does not look like a marker
        }
    }
}
