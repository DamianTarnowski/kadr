using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

/// <summary>Up to 64 lines of a picture as they were before the last filter, and the two kinds of that filter.</summary>
internal sealed class Av1Stripe(int wide)
{
    /// <summary>How many pixels there are before the first of a line, and how many numbers a block of 64 pixels has in a row, with those around it.</summary>
    private const int Side = 8, Across = 72;

    private readonly int _stride = wide + 3 * Side;
    private readonly ushort[] _lines = new ushort[(wide + 3 * Side) * 70];
    private readonly int[] _rows = new int[Across * 70], _a = new int[Across * 70], _b = new int[Across * 70], _first = new int[64 * 64], _second = new int[64 * 64];

    /// <summary>Takes over a line, from -3 on. Its first and last pixels go on beyond the sides.</summary>
    public void Line(int y, ReadOnlySpan<ushort> pixels)
    {
        var line = _lines.AsSpan((y + 3) * _stride, _stride);
        pixels.CopyTo(line[Side..]);
        line[..Side].Fill(pixels[0]);
        line[(Side + wide)..].Fill(pixels[^1]);
    }

    /// <summary>Seven weights along the lines and seven across them, the same on both sides of the middle.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Wiener(in Av1Unit unit, int left, int count, int high, Span<ushort> to, int stride, int depth)
    {
        var (first, second) = depth == 12 ? (5, 9) : (3, 11);
        var (offset, limit) = (1 << depth + 6 - first, (1 << depth + 8 - first) - 1);
        int a = unit.B0, b = unit.B1, c = unit.B2, middle = 128 - 2 * (a + b + c);
        for (var y = 0; y < high + 6; y++)
        {
            var from = _lines.AsSpan(y * _stride + Side + left - 3, count + 6);
            var row = _rows.AsSpan(y * Across, count);
            for (var x = 0; x < row.Length; x++)
            {
                var sum = (from[x] + from[x + 6]) * a + (from[x + 1] + from[x + 5]) * b + (from[x + 2] + from[x + 4]) * c + from[x + 3] * middle;
                row[x] = Math.Clamp(sum + (1 << first - 1) >> first, -offset, limit - offset);
            }
        }
        (a, b, c) = (unit.A0, unit.A1, unit.A2);
        middle = 128 - 2 * (a + b + c);
        var most = (1 << depth) - 1;
        for (var y = 0; y < high; y++)
        {
            var from = _rows.AsSpan(y * Across, 6 * Across + count);
            var line = to.Slice(y * stride, count);
            for (var x = 0; x < line.Length; x++)
            {
                var sum = (from[x] + from[x + 6 * Across]) * a + (from[x + Across] + from[x + 5 * Across]) * b + (from[x + 2 * Across] + from[x + 4 * Across]) * c + from[x + 3 * Across] * middle;
                line[x] = (ushort)Math.Clamp(sum + (1 << second - 1) >> second, 0, most);
            }
        }
    }

    /// <summary>Draws each pixel to the average around it, more so where little changes, in one or two sizes.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Guided(in Av1Unit unit, int left, int count, int high, Span<ushort> to, int stride, int depth)
    {
        var set = T.SelfGuided.Slice(unit.Set * 4, 4);
        if (set[0] > 0) Boxes(2, set[1], left, count, high, depth, _first);
        if (set[2] > 0) Boxes(1, set[3], left, count, high, depth, _second);
        int first = unit.A0, middle = unit.A1, second = 128 - first - middle, most = (1 << depth) - 1;
        for (var y = 0; y < high; y++)
        {
            var from = _lines.AsSpan((y + 3) * _stride + Side + left, count);
            var line = to.Slice(y * stride, count);
            var large = _first.AsSpan(y * 64, count);
            var small = _second.AsSpan(y * 64, count);
            for (var x = 0; x < line.Length; x++)
            {
                var pixel = from[x] << 4;
                var sum = middle * pixel + first * (set[0] > 0 ? large[x] : pixel) + second * (set[2] > 0 ? small[x] : pixel);
                line[x] = (ushort)Math.Clamp(sum + 1024 >> 11, 0, most);
            }
        }
    }

    [MethodImpl(Lanes.Hot)]
    private void Boxes(int reach, int strength, int left, int count, int high, int depth, int[] to)
    {
        var n = (2 * reach + 1) * (2 * reach + 1);
        var scale = (uint)(((1 << 20) + n * n * strength / 2) / (n * n * strength));
        var share = ((1 << 12) + n / 2) / n;
        var shift = depth - 8;
        // For the larger size only every second line is needed.
        for (var y = -1; y < high + 1; y += reach)
            for (var x = -1; x < count + 1; x++)
            {
                var (squares, sum) = (0u, 0u);
                for (var dy = -reach; dy <= reach; dy++)
                    foreach (var pixel in _lines.AsSpan((y + dy + 3) * _stride + Side + left + x - reach, 2 * reach + 1))
                    {
                        squares += (uint)pixel * pixel;
                        sum += pixel;
                    }
                var all = squares;
                if (shift > 0) all = squares + (1u << 2 * shift - 1) >> 2 * shift;
                var average = shift > 0 ? sum + (1u << shift - 1) >> shift : sum;
                var differ = (uint)Math.Max(0, (int)(all * n) - (int)(average * average));
                var z = (uint)((ulong)differ * scale + (1 << 19) >> 20);
                var a = z >= 255 ? 256 : z == 0 ? 1 : (int)(((z << 8) + z / 2) / (z + 1));
                var at = (y + 1) * Across + x + 1;
                _a[at] = a;
                _b[at] = (int)((uint)(256 - a) * sum * (uint)share + (1 << 11) >> 12);
            }
        for (var y = 0; y < high; y++)
        {
            var from = _lines.AsSpan((y + 3) * _stride + Side + left, count);
            var line = to.AsSpan(y * 64, count);
            var at = (y + 1) * Across + 1;
            for (var x = 0; x < line.Length; x++, at++)
            {
                int a, b, down;
                if (reach == 1) (a, b, down) = (Around(_a, at), Around(_b, at), 9);
                else if ((y & 1) == 0) (a, b, down) = (Three(_a, at - Across) + Three(_a, at + Across), Three(_b, at - Across) + Three(_b, at + Across), 9);
                else (a, b, down) = (Three(_a, at), Three(_b, at), 8);
                line[x] = a * from[x] + b + (1 << down - 1) >> down;
            }
        }

        static int Three(int[] of, int at) => 5 * (of[at - 1] + of[at + 1]) + 6 * of[at];

        static int Around(int[] of, int at) =>
            3 * (of[at - Across - 1] + of[at - Across + 1] + of[at + Across - 1] + of[at + Across + 1]) + 4 * (of[at - Across] + of[at + Across] + of[at - 1] + of[at] + of[at + 1]);
    }
}
