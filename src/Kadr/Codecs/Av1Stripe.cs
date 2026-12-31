using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using T = Kadr.Codecs.Av1Tables;
using V = System.Runtime.Intrinsics.Vector128<int>;

namespace Kadr.Codecs;

/// <summary>Up to 64 lines of a picture as they were before the last filter, and the two kinds of that filter.</summary>
internal sealed class Av1Stripe(int wide)
{
    /// <summary>How many pixels there are before the first of a line, and how many numbers a block of 64 pixels has in a row, with those around it.</summary>
    private const int Side = 8, Across = 72;

    private readonly int _stride = wide + 3 * Side;
    private readonly ushort[] _lines = new ushort[(wide + 3 * Side) * 70];
    private readonly short[] _rows = new short[Across * 70];
    private readonly int[] _a = new int[Across * 70], _b = new int[Across * 70], _first = new int[64 * 64], _second = new int[64 * 64];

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
        var (outer, inner) = (Two(unit.B0, unit.B1), Two(unit.B2, 128 - 2 * (unit.B0 + unit.B1 + unit.B2)));
        var (lowest, highest) = (Vector128.Create((short)-offset), Vector128.Create((short)(limit - offset)));
        var half = Vector128.Create(1 << first - 1);
        // Always eight pixels. Those beyond the last are written into what the lines have at their end.
        for (var y = 0; y < high + 6; y++)
        {
            var from = _lines.AsSpan(y * _stride + Side + left - 3, count + 14);
            var row = _rows.AsSpan(y * Across, Across);
            for (var x = 0; x < count; x += 8)
            {
                var at = from.Slice(x, 14);
                var a = (Vector128.Create<ushort>(at) + Vector128.Create<ushort>(at[6..])).AsInt16();
                var b = (Vector128.Create<ushort>(at[1..]) + Vector128.Create<ushort>(at[5..])).AsInt16();
                var c = (Vector128.Create<ushort>(at[2..]) + Vector128.Create<ushort>(at[4..])).AsInt16();
                var d = Vector128.Create<ushort>(at[3..]).AsInt16();
                var low = Lanes.SumPairs(Lanes.Low(a, b), outer) + Lanes.SumPairs(Lanes.Low(c, d), inner) + half >> first;
                var top = Lanes.SumPairs(Lanes.High(a, b), outer) + Lanes.SumPairs(Lanes.High(c, d), inner) + half >> first;
                // What does not fit into 16 bits is beyond the limits as well.
                Vector128.Min(Vector128.Max(Lanes.Cut(low, top), lowest), highest).CopyTo(row[x..]);
            }
        }
        (outer, inner) = (Two(unit.A0, unit.A1), Two(unit.A2, 128 - 2 * (unit.A0 + unit.A1 + unit.A2)));
        var (outerAfter, innerAfter) = (Two(unit.A1, unit.A0), Two(unit.A2, 0));
        half = Vector128.Create(1 << second - 1);
        highest = Vector128.Create((short)((1 << depth) - 1));
        for (var y = 0; y < high; y++)
        {
            var from = _rows.AsSpan(y * Across, 7 * Across);
            for (var x = 0; x < count; x += 8)
            {
                var (a, b) = (Vector128.Create<short>(from[x..]), Vector128.Create<short>(from[(x + Across)..]));
                var (c, d) = (Vector128.Create<short>(from[(x + 2 * Across)..]), Vector128.Create<short>(from[(x + 3 * Across)..]));
                var (e, f) = (Vector128.Create<short>(from[(x + 4 * Across)..]), Vector128.Create<short>(from[(x + 5 * Across)..]));
                var g = Vector128.Create<short>(from[(x + 6 * Across)..]);
                var low = Lanes.SumPairs(Lanes.Low(a, b), outer) + Lanes.SumPairs(Lanes.Low(c, d), inner) + Lanes.SumPairs(Lanes.Low(e, Vector128<short>.Zero), innerAfter)
                    + Lanes.SumPairs(Lanes.Low(f, g), outerAfter) + half >> second;
                var top = Lanes.SumPairs(Lanes.High(a, b), outer) + Lanes.SumPairs(Lanes.High(c, d), inner) + Lanes.SumPairs(Lanes.High(e, Vector128<short>.Zero), innerAfter)
                    + Lanes.SumPairs(Lanes.High(f, g), outerAfter) + half >> second;
                Vector128.Min(Vector128.Max(Lanes.Cut(low, top), default), highest).AsUInt16().CopyTo(to.Slice(y * stride + x, 8));
            }
        }

        static Vector128<short> Two(int first, int second) => Vector128.Create(second << 16 | first & 0xFFFF).AsInt16();
    }

    /// <summary>Draws each pixel to the average around it, more so where little changes, in one or two sizes.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Guided(in Av1Unit unit, int left, int count, int high, Span<ushort> to, int stride, int depth)
    {
        var set = T.SelfGuided.Slice(unit.Set * 4, 4);
        if (set[0] > 0) Boxes(2, set[1], left, count, high, depth, _first);
        if (set[2] > 0) Boxes(1, set[3], left, count, high, depth, _second);
        int first = unit.A0, middle = unit.A1, second = 128 - first - middle;
        // A size that is not used is the pixel itself.
        if (set[0] == 0) (middle, first) = (middle + first, 0);
        if (set[2] == 0) (middle, second) = (middle + second, 0);
        var (half, most) = (Vector128.Create(1024), Vector128.Create((short)((1 << depth) - 1)));
        for (var y = 0; y < high; y++)
        {
            var from = _lines.AsSpan((y + 3) * _stride + Side + left, count + 7);
            var large = _first.AsSpan(y * 64, 64);
            var small = _second.AsSpan(y * 64, 64);
            for (var x = 0; x < count; x += 8)
            {
                var (low, top) = Vector128.Widen(Vector128.Create<ushort>(from[x..]));
                var a = (low.AsInt32() << 4) * middle + Vector128.Create<int>(large[x..]) * first + Vector128.Create<int>(small[x..]) * second + half >> 11;
                var b = (top.AsInt32() << 4) * middle + Vector128.Create<int>(large[(x + 4)..]) * first + Vector128.Create<int>(small[(x + 4)..]) * second + half >> 11;
                Vector128.Min(Vector128.Max(Lanes.Cut(a, b), default), most).AsUInt16().CopyTo(to.Slice(y * stride + x, 8));
            }
        }
    }

    /// <summary>How much of the average a pixel gets, by how much the pixels around it differ.</summary>
    private static readonly int[] s_shares = [.. Enumerable.Range(0, 256).Select(z => z == 255 ? 256 : z == 0 ? 1 : ((z << 8) + z / 2) / (z + 1))];

    [MethodImpl(Lanes.Hot)]
    private void Boxes(int reach, int strength, int left, int count, int high, int depth, int[] to)
    {
        var n = (2 * reach + 1) * (2 * reach + 1);
        var (scale, share) = ((uint)(((1 << 20) + n * n * strength / 2) / (n * n * strength)), (uint)(((1 << 12) + n / 2) / n));
        var shift = depth - 8;
        var (roundSum, roundSquares) = (Vector128.Create(1u << shift >> 1), Vector128.Create(1u << 2 * shift >> 1));
        var shares = s_shares;
        // The sums of three or five pixels one above another, from two or three before the block.
        Span<uint> sums = stackalloc uint[80], squares = stackalloc uint[80];
        var wide = count + 2 + 2 * reach;
        // For the larger size only every second line is needed.
        for (var y = -1; y < high + 1; y += reach)
        {
            for (var x = 0; x < wide; x += 8)
            {
                var (low, top, lowSquares, topSquares) = (Vector128<uint>.Zero, Vector128<uint>.Zero, Vector128<uint>.Zero, Vector128<uint>.Zero);
                for (var line = y - reach; line <= y + reach; line++)
                {
                    var (a, b) = Vector128.Widen(Vector128.Create(_lines.AsSpan((line + 3) * _stride + Side + left - 1 - reach + x, 8)));
                    low += a;
                    top += b;
                    lowSquares += a * a;
                    topSquares += b * b;
                }
                low.CopyTo(sums.Slice(x, 4));
                top.CopyTo(sums.Slice(x + 4, 4));
                lowSquares.CopyTo(squares.Slice(x, 4));
                topSquares.CopyTo(squares.Slice(x + 4, 4));
            }
            var rowA = _a.AsSpan((y + 1) * Across, Across);
            var rowB = _b.AsSpan((y + 1) * Across, Across);
            for (var x = 0; x < count + 2; x += 4)
            {
                var (sum, all) = (Vector128<uint>.Zero, Vector128<uint>.Zero);
                for (var i = 0; i <= 2 * reach; i++)
                {
                    sum += Vector128.Create(sums.Slice(x + i, 4));
                    all += Vector128.Create(squares.Slice(x + i, 4));
                }
                all = all + roundSquares >>> 2 * shift;
                var average = sum + roundSum >>> shift;
                var (whole, product) = (all * (uint)n, average * average);
                var differ = Vector128.Max(whole, product) - product;
                // No product here is above 32 bits: the more pixels, the smaller is the scale.
                var z = Vector128.Min(differ * scale + Vector128.Create(1u << 19) >>> 20, Vector128.Create(255u)).AsInt32();
                var a = Vector128.Create(shares[z[0]], shares[z[1]], shares[z[2]], shares[z[3]]);
                a.CopyTo(rowA.Slice(x, 4));
                ((Vector128.Create(256u) - a.AsUInt32()) * sum * share + Vector128.Create(1u << 11) >>> 12).AsInt32().CopyTo(rowB.Slice(x, 4));
            }
        }
        for (var y = 0; y < high; y++)
        {
            var from = _lines.AsSpan((y + 3) * _stride + Side + left, count + 7);
            var line = to.AsSpan(y * 64, 64);
            var at = (y + 1) * Across + 1;
            for (var x = 0; x < count; x += 4, at += 4)
            {
                V a, b;
                var down = 9;
                if (reach == 1) (a, b) = (Around(_a, at), Around(_b, at));
                else if ((y & 1) == 0) (a, b) = (Three(_a, at - Across) + Three(_a, at + Across), Three(_b, at - Across) + Three(_b, at + Across));
                else (a, b, down) = (Three(_a, at), Three(_b, at), 8);
                (a * Vector128.WidenLower(Vector128.Create<ushort>(from[x..])).AsInt32() + b + Vector128.Create(1 << down - 1) >> down).CopyTo(line.Slice(x, 4));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static V Three(int[] of, int at) => Load(of, at) + (Load(of, at - 1) + Load(of, at) + Load(of, at + 1)) * 5;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static V Around(int[] of, int at)
        {
            var corners = Load(of, at - Across - 1) + Load(of, at - Across + 1) + Load(of, at + Across - 1) + Load(of, at + Across + 1);
            var straight = Load(of, at - Across) + Load(of, at + Across) + Load(of, at - 1) + Load(of, at) + Load(of, at + 1);
            return (corners + straight) * 3 + straight;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static V Load(int[] of, int at) => Vector128.Create(of.AsSpan(at, 4));
    }
}
