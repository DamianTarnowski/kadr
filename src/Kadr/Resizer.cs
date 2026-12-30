using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Shrinks with a cubic filter widened to cover every source pixel, so nothing is skipped and nothing flickers. Colours are weighted by
/// their opacity, so transparent edges get no dark rim. Rows are kept only as long as the filter needs them.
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
            for (var i = 0; i < target; i++)
            {
                var centre = start + (i + 0.5) * ratio - 0.5;
                var first = Math.Clamp((int)Math.Ceiling(centre - 2 * stretch), lowest, highest);
                var last = Math.Clamp((int)Math.Floor(centre + 2 * stretch), first, highest);
                double sum = 0;
                for (var at = first; at <= last; at++) sum += Cubic((at - centre) / stretch);
                _spans[i] = (first, values.Count, last - first + 1);
                for (var at = first; at <= last; at++) values.Add((float)(Cubic((at - centre) / stretch) / sum));
                Most = Math.Max(Most, last - first + 1);
            }
            _values = [.. values];
            _fourTimes = new float[_values.Length * 4];
            for (var i = 0; i < _fourTimes.Length; i++) _fourTimes[i] = _values[i / 4];
        }

        public int Most { get; }

        public Row this[int i] => new(_spans[i].First, _values.AsSpan(_spans[i].Start, _spans[i].Count));

        /// <summary>The same with every weight repeated for red, green, blue and alpha.</summary>
        public Row FourTimes(int i) => new(_spans[i].First, _fourTimes.AsSpan(_spans[i].Start * 4, _spans[i].Count * 4));

        /// <summary>Catmull-Rom.</summary>
        private static double Cubic(double x)
        {
            x = Math.Abs(x);
            return x < 1 ? (1.5 * x - 2.5) * x * x + 1 : x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0;
        }
    }

    private readonly ref struct Row(int first, ReadOnlySpan<float> values)
    {
        private readonly int _first = first;
        private readonly ReadOnlySpan<float> _values = values;

        public void Deconstruct(out int first, out ReadOnlySpan<float> values)
        {
            first = _first;
            values = _values;
        }
    }
}
