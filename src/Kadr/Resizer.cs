using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Shrinks with a cubic filter widened to cover every source pixel, so nothing is skipped and nothing flickers. Colours are weighted by
/// their opacity, so transparent edges get no dark rim. Pictures without transparency, which is nearly all of them, take a faster way in whole numbers.
/// </summary>
internal static class Resizer
{
    /// <summary>
    /// The part of the picture at the given size. Nothing outside of it leaves a trace, not even at the edges. A picture that was shrunk while decoding may end
    /// within its last pixels, at <paramref name="right"/> and <paramref name="bottom"/>.
    /// </summary>
    public static Pixels Resize(Pixels source, Area part, double right, double bottom, int width, int height, CancellationToken ct)
    {
        if (part.Width == width && part.Height == height && part.Left == Math.Floor(part.Left) && part.Top == Math.Floor(part.Top)) return Copy(source, part, width, height);
        var across = new Weights(part.Left, part.Width, width, source.Width, right);
        var down = new Weights(part.Top, part.Height, height, source.Height, bottom);
        if (across.Tame && down.Tame && source.Width >= 8 && Opaque(source.Rgba)) return Solid(source, across, down, width, height, ct);
        // Rows are kept only as long as the filter needs them.
        var kept = new Vector4[down.Most][];
        var keptRow = new int[down.Most];
        for (var i = 0; i < kept.Length; i++) (kept[i], keptRow[i]) = (new Vector4[width], -1);
        var line = new Vector4[source.Width];
        var sum = new Vector4[width];
        var result = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            sum.AsSpan().Clear();
            var (first, weights) = down[y];
            for (var i = 0; i < weights.Length; i++)
            {
                var slot = (first + i) % kept.Length;
                if (keptRow[slot] != first + i)
                {
                    Across(source.Rgba.AsSpan((first + i) * source.Width * 4, source.Width * 4), line, across, kept[slot]);
                    keptRow[slot] = first + i;
                }
                Add(kept[slot], weights[i], sum);
            }
            Store(sum, result.AsSpan(y * width * 4, width * 4));
        }
        return new(width, height, result);
    }

    private const int Fraction = 7; // bits behind the point between the two passes of the faster way

    /// <summary>
    /// The same for a picture without transparency: first the columns, which leaves fewer rows for the second pass. Between the passes a value is kept less 128
    /// and with <see cref="Fraction"/> more bits, so that it fits 16. That and weights of 15 bits stay well within one level of the exact sum.
    /// </summary>
    private static Pixels Solid(Pixels source, Weights across, Weights down, int width, int height, CancellationToken ct)
    {
        var from = Math.Min(across.Lowest, source.Width - 8);
        var columns = Math.Max(across.Highest + 1 - from, 8);
        var line = new short[(columns + 3) * 4]; // the pairs and fours of the second pass may reach over the end, with weights of zero
        var result = GC.AllocateUninitializedArray<byte>(width * height * 4);
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var (first, pairs) = down.Pairs(y);
            Downwards(source.Rgba.AsSpan(first * source.Width * 4), source.Width * 4, from * 4, pairs, down.Bits, line.AsSpan(0, columns * 4));
            Sideways(line, from, across, MemoryMarshal.Cast<byte, uint>(result.AsSpan(y * width * 4, width * 4)));
        }
        return new(width, height, result);
    }

    private static bool Opaque(ReadOnlySpan<byte> rgba)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba);
        while (!pixels.IsEmpty)
        {
            var some = pixels[..Math.Min(pixels.Length, 4096)];
            var (all, together) = (uint.MaxValue, Vector<uint>.AllBitsSet);
            var i = 0;
            for (; i + Vector<uint>.Count <= some.Length; i += Vector<uint>.Count) together &= new Vector<uint>(some[i..]);
            for (; i < some.Length; i++) all &= some[i];
            for (i = 0; i < Vector<uint>.Count; i++) all &= together[i];
            if (all < 0xFF000000) return false;
            pixels = pixels[some.Length..];
        }
        return true;
    }

    /// <summary>One row of the result, still as wide as the source. The rows are taken two at a time.</summary>
    private static void Downwards(ReadOnlySpan<byte> rows, int stride, int left, ReadOnlySpan<int> pairs, int bits, Span<short> into)
    {
        var (start, shift) = ((1 << bits - Fraction - 1) - (128 << bits), bits - Fraction);
        for (var x = 0; x < into.Length;)
        {
            if (Avx2.IsSupported && x + 32 <= into.Length)
            {
                var (a, b, c, d) = (Vector256.Create(start), Vector256.Create(start), Vector256.Create(start), Vector256.Create(start));
                for (int i = 0, at = left + x; i < pairs.Length; i++, at += stride * 2)
                {
                    var upper = Vector256.Create(rows.Slice(at, 32));
                    // The last pair may be half empty, below the last row of the picture.
                    var lower = at + stride + 32 <= rows.Length ? Vector256.Create(rows.Slice(at + stride, 32)) : default;
                    var (low, high, weights) = (Avx2.UnpackLow(upper, lower), Avx2.UnpackHigh(upper, lower), Vector256.Create(pairs[i]).AsInt16());
                    a += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(low, default).AsInt16(), weights);
                    b += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(low, default).AsInt16(), weights);
                    c += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(high, default).AsInt16(), weights);
                    d += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(high, default).AsInt16(), weights);
                }
                // Everything above works within the halves of a register, so the first halves of all four belong together.
                var (one, two) = (Avx2.PackSignedSaturate(a >> shift, b >> shift), Avx2.PackSignedSaturate(c >> shift, d >> shift));
                Vector256.Create(one.GetLower(), two.GetLower()).CopyTo(into[x..]);
                Vector256.Create(one.GetUpper(), two.GetUpper()).CopyTo(into[(x + 16)..]);
                x += 32;
            }
            else
            {
                x = Math.Min(x, into.Length - 16); // what is left at the end is done together with some of what is there already
                var (a, b, c, d) = (Vector128.Create(start), Vector128.Create(start), Vector128.Create(start), Vector128.Create(start));
                for (int i = 0, at = left + x; i < pairs.Length; i++, at += stride * 2)
                {
                    var upper = Vector128.Create(rows.Slice(at, 16));
                    var lower = at + stride + 16 <= rows.Length ? Vector128.Create(rows.Slice(at + stride, 16)) : default;
                    var (low, high, weights) = (Lanes.Low(upper, lower), Lanes.High(upper, lower), Vector128.Create(pairs[i]).AsInt16());
                    a += Lanes.SumPairs(Vector128.WidenLower(low).AsInt16(), weights);
                    b += Lanes.SumPairs(Vector128.WidenUpper(low).AsInt16(), weights);
                    c += Lanes.SumPairs(Vector128.WidenLower(high).AsInt16(), weights);
                    d += Lanes.SumPairs(Vector128.WidenUpper(high).AsInt16(), weights);
                }
                Vector128.NarrowWithSaturation(a >> shift, b >> shift).CopyTo(into[x..]);
                Vector128.NarrowWithSaturation(c >> shift, d >> shift).CopyTo(into[(x + 8)..]);
                x += 16;
            }
        }
    }

    /// <summary>From one row of sums to finished pixels. The columns are taken two at a time, or four where the processor can.</summary>
    private static void Sideways(ReadOnlySpan<short> line, int from, Weights across, Span<uint> into)
    {
        var shift = across.Bits + Fraction;
        var start = Vector128.Create((128 << shift) + (1 << shift - 1));
        for (var x = 0; x < into.Length; x++)
        {
            var (first, pairs) = across.Pairs(x);
            var pixels = line[((first - from) * 4)..];
            var sum = start;
            var i = 0;
            if (Avx2.IsSupported)
            {
                var both = Vector256<int>.Zero;
                var order = Vector256.Create((byte)0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15, 0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15);
                for (; i + 2 <= pairs.Length; i += 2)
                    both += Avx2.MultiplyAddAdjacent(Avx2.Shuffle(Vector256.Create(pixels.Slice(i * 8, 16)).AsByte(), order).AsInt16(), Vector256.Create(Vector128.Create(pairs[i]), Vector128.Create(pairs[i + 1])).AsInt16());
                sum += both.GetLower() + both.GetUpper();
            }
            for (; i < pairs.Length; i++)
                sum += Lanes.SumPairs(Vector128.Shuffle(Vector128.Create(pixels.Slice(i * 8, 8)), Vector128.Create(0, 4, 1, 5, 2, 6, 3, 7)), Vector128.Create(pairs[i]).AsInt16());
            var words = Vector128.NarrowWithSaturation(sum >> shift, default);
            into[x] = Lanes.Pack(words, words).AsUInt32().ToScalar() | 0xFF000000;
        }
    }

    private static void Add(ReadOnlySpan<Vector4> row, float weight, Span<Vector4> sum)
    {
        var from = MemoryMarshal.Cast<Vector4, float>(row);
        var to = MemoryMarshal.Cast<Vector4, float>(sum);
        var i = 0;
        for (; i + Vector<float>.Count <= to.Length && i + Vector<float>.Count <= from.Length; i += Vector<float>.Count)
            (new Vector<float>(to[i..]) + new Vector<float>(from[i..]) * weight).CopyTo(to[i..]);
        for (; i < to.Length; i++) to[i] += from[i] * weight;
    }

    private static void Across(ReadOnlySpan<byte> row, Span<Vector4> line, Weights across, Span<Vector4> into)
    {
        Load(row, line);
        var values = MemoryMarshal.Cast<Vector4, float>(line);
        for (var x = 0; x < into.Length; x++)
        {
            var (first, weights) = across.FourTimes(x);
            var pixels = values.Slice(first * 4, weights.Length);
            // Even and odd pixels are summed apart on every processor, so the result does not depend on how wide its registers are.
            Vector128<float> even, odd;
            var i = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                var both = Vector256<float>.Zero;
                for (; i + 8 <= pixels.Length; i += 8) both += Vector256.Create(pixels.Slice(i, 8)) * Vector256.Create(weights.Slice(i, 8));
                (even, odd) = (both.GetLower(), both.GetUpper());
            }
            else
            {
                (even, odd) = (Vector128<float>.Zero, Vector128<float>.Zero);
                for (; i + 8 <= pixels.Length; i += 8)
                {
                    even += Vector128.Create(pixels.Slice(i, 4)) * Vector128.Create(weights.Slice(i, 4));
                    odd += Vector128.Create(pixels.Slice(i + 4, 4)) * Vector128.Create(weights.Slice(i + 4, 4));
                }
            }
            if (i < pixels.Length) even += Vector128.Create(pixels.Slice(i, 4)) * Vector128.Create(weights.Slice(i, 4));
            into[x] = (even + odd).AsVector4();
        }
    }

    private static void Load(ReadOnlySpan<byte> row, Span<Vector4> line)
    {
        for (int x = 0, from = 0; x < line.Length && from + 3 < row.Length; x++, from += 4)
        {
            var pixel = BinaryPrimitives.ReadUInt32LittleEndian(row[from..]);
            var colour = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(pixel).AsByte())).AsInt32());
            if (pixel < 0xFF000000) colour = colour.WithElement(3, 255) * ((pixel >> 24) / 255f);
            line[x] = colour.AsVector4();
        }
    }

    private static void Store(ReadOnlySpan<Vector4> line, Span<byte> row)
    {
        var (full, half) = (Vector128.Create(255f), Vector128.Create(0.5f));
        for (int x = 0, to = 0; x < line.Length && to + 3 < row.Length; x++, to += 4)
        {
            var alpha = Math.Clamp(line[x].W, 0, 255);
            if (alpha < 0.5f) continue;
            var pixel = Vector128.Min(Vector128.Max(line[x].AsVector128() * (255 / alpha), Vector128<float>.Zero), full);
            var whole = Vector128.ConvertToInt32(pixel + half);
            var words = Vector128.Narrow(whole, whole);
            var colour = Vector128.Narrow(words.AsUInt16(), words.AsUInt16()).AsUInt32().ToScalar();
            BinaryPrimitives.WriteUInt32LittleEndian(row[to..], colour & 0xFFFFFF | (uint)(alpha + 0.5f) << 24);
        }
    }

    private static Pixels Copy(Pixels source, Area part, int width, int height)
    {
        if (width == source.Width && height == source.Height) return source;
        var result = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            source.Rgba.AsSpan((((int)part.Top + y) * source.Width + (int)part.Left) * 4, width * 4).CopyTo(result.AsSpan(y * width * 4));
        return new(width, height, result);
    }

    /// <summary>For every target position: the first source position and the weights from there on. They add up to one.</summary>
    private sealed class Weights
    {
        private readonly float[] _values, _fourTimes;
        private readonly int[] _pairs = [], _pairsFrom;
        private readonly (int First, int Start, int Count)[] _spans;

        public Weights(double start, double length, int target, int source, double border)
        {
            // Pixels cut by the edge of the part hold colours from both sides, so they do not count, unless there is no other. Where the picture itself
            // ends there is no other side.
            const double Rounding = 1e-6;
            var end = start + length + Rounding;
            var (lowest, highest) = ((int)Math.Ceiling(start - Rounding), end >= border ? source - 1 : (int)Math.Floor(end) - 1);
            if (highest < lowest) lowest = highest = (int)(start + length / 2);
            (lowest, highest) = (Math.Clamp(lowest, 0, source - 1), Math.Clamp(highest, 0, source - 1));
            var ratio = length / target;
            var stretch = Math.Max(1, ratio);
            _spans = new (int, int, int)[target];
            var values = new List<float>((int)(target * (4 * stretch + 2)));
            var tame = true;
            for (var i = 0; i < target; i++)
            {
                var centre = start + (i + 0.5) * ratio - 0.5;
                var first = Math.Clamp((int)Math.Ceiling(centre - 2 * stretch), lowest, highest);
                var last = Math.Clamp((int)Math.Floor(centre + 2 * stretch), first, highest);
                double sum = 0, size = 0;
                for (var at = first; at <= last; at++) (sum, size) = (sum + Cubic((at - centre) / stretch), size + Math.Abs(Cubic((at - centre) / stretch)));
                _spans[i] = (first, values.Count, last - first + 1);
                for (var at = first; at <= last; at++) values.Add((float)(Cubic((at - centre) / stretch) / sum));
                Most = Math.Max(Most, last - first + 1);
                tame &= size / sum < 1.7;
            }
            _values = [.. values];
            _fourTimes = new float[_values.Length * 4];
            for (var i = 0; i < _fourTimes.Length; i++) _fourTimes[i] = _values[i / 4];
            (Lowest, Highest) = (_spans.Min(span => span.First), _spans.Max(span => span.First + span.Count) - 1);

            _pairsFrom = new int[target + 1];
            for (var i = 0; i < target; i++) _pairsFrom[i + 1] = _pairsFrom[i] + (_spans[i].Count + 1) / 2;
            Tame = tame && Most <= 160;
            if (!Tame) return;
            Bits = values.Max() < 0.999f ? 15 : 14;
            _pairs = new int[_pairsFrom[target]];
            for (var i = 0; i < target; i++)
            {
                // Not every weight but the running sum is rounded. So they add up to exactly one, and in smooth places the errors cancel out.
                var (sum, before) = (0d, 0);
                for (var k = 0; k < _spans[i].Count; k++)
                {
                    sum += _values[_spans[i].Start + k];
                    var now = (int)Math.Round(sum * (1 << Bits));
                    _pairs[_pairsFrom[i] + k / 2] |= k % 2 == 0 ? now - before & 0xFFFF : now - before << 16;
                    before = now;
                }
            }
        }

        public int Most { get; }

        /// <summary>The first and the last source position that counts.</summary>
        public int Lowest { get; }

        /// <inheritdoc cref="Lowest"/>
        public int Highest { get; }

        /// <summary>Whether whole numbers will do. A great many weights would add up their rounding, and large ones of both signs could leave the range.</summary>
        public bool Tame { get; }

        /// <summary>How many bits of a whole weight are behind the point.</summary>
        public int Bits { get; }

        /// <summary>The first source position, and the weights from there on as whole numbers, two 16-bit ones in each. The last may be zero.</summary>
        public Row<int> Pairs(int i) => new(_spans[i].First, _pairs.AsSpan(_pairsFrom[i].._pairsFrom[i + 1]));

        public Row<float> this[int i] => new(_spans[i].First, _values.AsSpan(_spans[i].Start, _spans[i].Count));

        /// <summary>The same with every weight repeated for red, green, blue and alpha.</summary>
        public Row<float> FourTimes(int i) => new(_spans[i].First, _fourTimes.AsSpan(_spans[i].Start * 4, _spans[i].Count * 4));

        /// <summary>Catmull-Rom.</summary>
        private static double Cubic(double x)
        {
            x = Math.Abs(x);
            return x < 1 ? (1.5 * x - 2.5) * x * x + 1 : x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0;
        }
    }

    private readonly ref struct Row<T>(int first, ReadOnlySpan<T> values)
    {
        private readonly int _first = first;
        private readonly ReadOnlySpan<T> _values = values;

        public void Deconstruct(out int first, out ReadOnlySpan<T> values)
        {
            first = _first;
            values = _values;
        }
    }
}
