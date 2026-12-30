using System.Numerics;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Shrinks with a cubic filter widened to cover every source pixel, so nothing is skipped and nothing flickers. Colours are weighted by
/// their opacity, so transparent edges get no dark rim. Rows are kept only as long as the filter needs them.
/// </summary>
internal static class Resizer
{
    public static Pixels Resize(Pixels source, Area part, int width, int height, CancellationToken ct)
    {
        if (part.Width == width && part.Height == height && part.Left == Math.Floor(part.Left) && part.Top == Math.Floor(part.Top)) return Copy(source, part, width, height);
        var across = new Weights(part.Left, part.Width, width, source.Width);
        var down = new Weights(part.Top, part.Height, height, source.Height);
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
                var weight = weights[i];
                ReadOnlySpan<Vector4> row = kept[slot];
                for (var x = 0; x < sum.Length && x < row.Length; x++) sum[x] += row[x] * weight;
            }
            Store(sum, result.AsSpan(y * width * 4, width * 4));
        }
        return new(width, height, result);
    }

    private static void Across(ReadOnlySpan<byte> row, Span<Vector4> line, Weights across, Span<Vector4> into)
    {
        for (int x = 0, from = 0; x < line.Length && from + 3 < row.Length; x++, from += 4)
        {
            float alpha = row[from + 3];
            line[x] = new Vector4(row[from], row[from + 1], row[from + 2], 255) * (alpha / 255);
        }
        for (var x = 0; x < into.Length; x++)
        {
            var (first, weights) = across[x];
            var pixels = line.Slice(first, weights.Length);
            var sum = Vector4.Zero;
            for (var i = 0; i < pixels.Length; i++) sum += pixels[i] * weights[i];
            into[x] = sum;
        }
    }

    private static void Store(ReadOnlySpan<Vector4> line, Span<byte> row)
    {
        for (int x = 0, to = 0; x < line.Length && to + 3 < row.Length; x++, to += 4)
        {
            var pixel = line[x];
            var alpha = Math.Clamp(pixel.W, 0, 255);
            if (alpha < 0.5f) continue;
            pixel = Vector4.Clamp(pixel * (255 / alpha), Vector4.Zero, new(255)) + new Vector4(0.5f);
            (row[to], row[to + 1], row[to + 2], row[to + 3]) = ((byte)pixel.X, (byte)pixel.Y, (byte)pixel.Z, (byte)(alpha + 0.5f));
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
        private readonly float[] _values;
        private readonly (int First, int Start, int Count)[] _spans;

        public Weights(double start, double length, int target, int source)
        {
            var ratio = length / target;
            var stretch = Math.Max(1, ratio);
            _spans = new (int, int, int)[target];
            var values = new List<float>((int)(target * (4 * stretch + 2)));
            for (var i = 0; i < target; i++)
            {
                var centre = start + (i + 0.5) * ratio - 0.5;
                var first = Math.Clamp((int)Math.Ceiling(centre - 2 * stretch), 0, source - 1);
                var last = Math.Clamp((int)Math.Floor(centre + 2 * stretch), first, source - 1);
                double sum = 0;
                for (var at = first; at <= last; at++) sum += Cubic((at - centre) / stretch);
                _spans[i] = (first, values.Count, last - first + 1);
                for (var at = first; at <= last; at++) values.Add((float)(Cubic((at - centre) / stretch) / sum));
                Most = Math.Max(Most, last - first + 1);
            }
            _values = [.. values];
        }

        public int Most { get; }

        public Row this[int i] => new(_spans[i].First, _values.AsSpan(_spans[i].Start, _spans[i].Count));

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
