using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// How a block would look by the pixels above it and to its left. The same as in the decoder, but into a place of its own, and many ways from the same edges.
internal sealed partial class Av1Writer
{
    private const int Edge = 16;
    private const int Vertical = 1, Horizontal = 2, Steep = 8, Smooth = 9, SmoothHorizontal = 11, Paeth = 12, FromLight = 13;

    /// <summary>For each plane a bit for every 4 pixels of the superblock that are done, with one row and one column before it.</summary>
    private readonly ulong[] _decoded = new ulong[3 * 34];
    private readonly ushort[] _edgeAbove = new ushort[320], _edgeLeft = new ushort[320];
    private readonly short[] _light = new short[32 * 32];
    private bool _edgeHasAbove, _edgeHasLeft;
    private int _endX, _endY;

    private void StartDecoded(int row, int column)
    {
        for (var plane = 0; plane < 3; plane++)
        {
            var sub = plane == 0 ? 0 : 1;
            var decoded = _decoded.AsSpan(plane * 34, 34);
            var (wide, high) = (Math.Min((Side >> sub) + 1, _endColumn - column >> sub), Math.Min(Side >> sub, _endRow - row >> sub));
            decoded.Clear();
            decoded[0] = (2UL << wide) - 1;
            decoded.Slice(1, high).Fill(1);
        }
    }

    /// <summary>Says for a square of a power of two of 4 pixels whether it is done.</summary>
    private void Decoded(int row, int column, int wide, int high, bool done)
    {
        for (var plane = 0; plane < 3; plane++)
        {
            var sub = plane == 0 ? 0 : 1;
            Decoded(plane, row >> sub, column >> sub, Math.Max(wide >> sub, 1), Math.Max(high >> sub, 1), done);
        }
    }

    private void Decoded(int plane, int row, int column, int wide, int high, bool done)
    {
        var sub = plane == 0 ? 0 : 1;
        var mask = (1UL << wide) - 1 << (column & Side - 1 >> sub) + 1;
        foreach (ref var line in _decoded.AsSpan(plane * 34 + (row & Side - 1 >> sub) + 1, high)) line = done ? line | mask : line & ~mask;
    }

    /// <summary>Collects the pixels above a transform and to its left, twice as far as it is long. What does not exist repeats the last pixel there is.</summary>
    [MethodImpl(Lanes.Hot)]
    private void TakeEdges(int plane, int column, int row, int wide, int high)
    {
        var sub = plane == 0 ? 0 : 1;
        var stride = _frame.Strides[plane];
        var pixels = _frame.Planes[plane].AsSpan();
        var (x, y) = (column * 4, row * 4);
        (_edgeHasLeft, _edgeHasAbove) = ((plane == 0 ? _hasLeft : _hasLeftUv) || column > _column >> sub, (plane == 0 ? _hasAbove : _hasAboveUv) || row > _row >> sub);
        (_endX, _endY) = ((_columns * 4 >> sub) - x, (_rows * 4 >> sub) - y);
        var above = _edgeAbove.AsSpan();
        var left = _edgeLeft.AsSpan();
        var mask = Side - 1 >> sub;
        if (_edgeHasAbove)
        {
            var further = (_decoded[plane * 34 + (row & mask)] >> (column & mask) + (wide >> 2) + 1 & 1) != 0;
            var length = Math.Min(_endX, further ? Math.Min(2 * wide, wide + high) : wide);
            pixels.Slice((y - 1) * stride + x, length).CopyTo(above[Edge..]);
            above.Slice(Edge + length, wide + high - length).Fill(above[Edge + length - 1]);
        }
        else above.Slice(Edge, wide + high).Fill(_edgeHasLeft ? pixels[y * stride + x - 1] : (ushort)127);
        if (_edgeHasLeft)
        {
            var further = (_decoded[plane * 34 + (row & mask) + (high >> 2) + 1] >> (column & mask) & 1) != 0;
            var length = Math.Min(_endY, further ? Math.Min(2 * high, wide + high) : high);
            var at = y * stride + x - 1;
            for (var i = 0; i < length; i++, at += stride) left[Edge + i] = pixels[at];
            left.Slice(Edge + length, wide + high - length).Fill(left[Edge + length - 1]);
        }
        else left.Slice(Edge, wide + high).Fill(_edgeHasAbove ? pixels[(y - 1) * stride + x] : (ushort)129);
        above[Edge - 1] = left[Edge - 1] = _edgeHasAbove ? pixels[(y - 1) * stride + x - (_edgeHasLeft ? 1 : 0)] : _edgeHasLeft ? pixels[y * stride + x - 1] : (ushort)128;
    }

    /// <summary>One way to guess, from the edges taken last. <paramref name="filter"/> is -1 or the number of a way from pixel to pixel.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Predict(int plane, int mode, int angle, int filter, int wide, int high, Span<ushort> to, int stride)
    {
        ReadOnlySpan<ushort> above = _edgeAbove, left = _edgeLeft;
        if (filter >= 0)
        {
            FromPixelToPixel(to, stride, above[(Edge - 1)..], left[(Edge - 1)..], wide, high, s_taps.AsSpan(filter * 56, 56));
            return;
        }
        switch (mode)
        {
            case 0 or FromLight:
                var (sum, count) = (0, 0);
                if (_edgeHasAbove)
                {
                    foreach (var pixel in above.Slice(Edge, wide)) sum += pixel;
                    count = wide;
                }
                if (_edgeHasLeft)
                {
                    foreach (var pixel in left.Slice(Edge, high)) sum += pixel;
                    count += high;
                }
                var value = (ushort)(count == 0 ? 128 : (sum + (count >> 1)) / count);
                for (var i = 0; i < high; i++) to.Slice(i * stride, wide).Fill(value);
                return;
            case Paeth:
                Nearest(to, stride, above[(Edge - 1)..], left[(Edge - 1)..], wide, high);
                return;
            case >= Smooth:
                Fading(to, stride, above.Slice(Edge, wide), left.Slice(Edge, high), mode);
                return;
        }
        angle = angle * 3 + mode switch { 1 => 90, 2 => 180, 3 => 45, 4 => 135, 5 => 113, 6 => 157, 7 => 203, _ => 67 };
        if (angle == 90) for (var i = 0; i < high; i++) above.Slice(Edge, wide).CopyTo(to[(i * stride)..]);
        else if (angle == 180) for (var i = 0; i < high; i++) to.Slice(i * stride, wide).Fill(left[Edge + i]);
        else
        {
            above[..(Edge + wide + high)].CopyTo(_room.Above);
            left[..(Edge + wide + high)].CopyTo(_room.Side);
            Slanted(plane == 0 ? _smoothNear : _smoothNearUv, to, stride, wide, high, angle);
        }
    }

    /// <summary>At an angle. The decoder prepares the edges.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Slanted(bool smooth, Span<ushort> to, int stride, int wide, int high, int angle)
    {
        var (finerAbove, finerLeft) = Av1Tile.PrepareEdges(_room, smooth, 8, _edgeHasLeft, _edgeHasAbove, _endX, _endY, wide, high, angle);
        if (angle < 90) FromAbove(to, stride, _room.Above.AsSpan(Edge), wide, high, T.Steps[angle], finerAbove);
        else if (angle > 180)
        {
            var turned = _room.Turned.AsSpan(0, wide * high);
            FromAbove(turned, high, _room.Side.AsSpan(Edge), high, wide, T.Steps[270 - angle], finerLeft);
            if (Math.Min(wide, high) >= 8)
                for (var y = 0; y < high; y += 8)
                    for (var x = 0; x < wide; x += 8) Turn(turned[(x * high + y)..], high, to[(y * stride + x)..], stride);
            else
                for (var y = 0; y < high; y++)
                    for (var x = 0; x < wide; x++) to[y * stride + x] = turned[x * high + y];
        }
        else
        {
            ReadOnlySpan<ushort> above = _room.Above, left = _room.Side;
            int stepX = T.Steps[180 - angle], stepY = T.Steps[angle - 90];
            for (var y = 0; y < high; y++)
            {
                var along = -(y + 1) * stepX;
                var at = along >> 6 - finerAbove;
                var line = to.Slice(y * stride, wide);
                // The first pixels come from the left edge, the others from the one above.
                var first = Math.Clamp(-at - 1 >> finerAbove, 0, wide);
                // A four-pixel row may lie entirely on the left prediction. Rounding
                // its start down to a vector would then read a non-existent upper edge.
                if (first < wide)
                    for (var x = first & ~7; x < wide; x += 8) Store(Between(above[(Edge + at + (x << finerAbove))..], finerAbove, (along << finerAbove) >> 1 & 31), line[x..]);
                along = (y << 6) - stepY;
                for (var x = 0; x < first; x++, along -= stepY)
                {
                    var place = Edge + (along >> 6 - finerLeft);
                    var part = (along << finerLeft) >> 1 & 31;
                    line[x] = (ushort)(left[place] * (32 - part) + left[place + 1] * part + 16 >> 5);
                }
            }
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void FromAbove(Span<ushort> to, int stride, Span<ushort> above, int wide, int high, int step, int finer)
    {
        var most = wide + high - 1 << finer;
        above.Slice(most + 1, Math.Max(wide, 8) + 1 << finer).Fill(above[most]);
        for (var (y, along) = (0, step); y < high; y++, along += step)
        {
            var at = Math.Min(along >> 6 - finer, most);
            var line = to.Slice(y * stride, wide);
            for (var x = 0; x < wide; x += 8) Store(Between(above[(at + (x << finer))..], finer, (along << finer) >> 1 & 31), line[x..]);
        }
    }

    /// <summary>Eight pixels, each so many of 32 parts of the way from one of the edge to the next. On a finer edge every second one is taken.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Between(ReadOnlySpan<ushort> edge, int finer, int part)
    {
        var a = Vector128.Create(edge[..8]);
        Vector128<ushort> b;
        if (finer == 0) b = Vector128.Create(edge.Slice(1, 8));
        else
        {
            var (one, two) = (a.AsUInt32(), Vector128.Create(edge.Slice(8, 8)).AsUInt32());
            var low = Vector128.Create(0xFFFFu);
            a = Vector128.Narrow(one & low, two & low);
            b = Vector128.Narrow(one >> 16, two >> 16);
        }
        return a * (ushort)(32 - part) + b * (ushort)part + Vector128.Create((ushort)16) >> 5;
    }

    /// <summary>Eight pixels, or only the first four where a row has no more.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<ushort> pixels, Span<ushort> line)
    {
        if (line.Length >= 8) pixels.CopyTo(line);
        else pixels.GetLower().CopyTo(line);
    }

    /// <summary>The weights of the ways from pixel to pixel, for each of the seven pixels around those of all eight pixels of a step.</summary>
    private static readonly short[] s_taps = Taps();

    private static short[] Taps()
    {
        var all = new short[5 * 56];
        for (var i = 0; i < all.Length; i++) all[i / 56 * 56 + i % 7 * 8 + i % 56 / 7] = T.FilterTaps[i];
        return all;
    }

    [MethodImpl(Lanes.Hot)]
    private static void FromPixelToPixel(Span<ushort> to, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int wide, int high, ReadOnlySpan<short> taps)
    {
        var (t0, t1, t2, t3) = (Vector128.Create(taps[..8]), Vector128.Create(taps.Slice(8, 8)), Vector128.Create(taps.Slice(16, 8)), Vector128.Create(taps.Slice(24, 8)));
        var (t4, t5, t6) = (Vector128.Create(taps.Slice(32, 8)), Vector128.Create(taps.Slice(40, 8)), Vector128.Create(taps.Slice(48, 8)));
        for (var y = 0; y < high; y += 2)
        {
            int corner = y == 0 ? above[0] : left[y], first = left[y + 1], second = left[y + 2];
            var one = to.Slice(y * stride, wide);
            var two = to.Slice((y + 1) * stride, wide);
            var before = y == 0 ? above.Slice(1, wide) : to.Slice((y - 1) * stride, wide);
            for (var x = 0; x <= wide - 4; x += 4)
            {
                var top = before.Slice(x, 4);
                var sum = t0 * (short)corner + t1 * (short)top[0] + t2 * (short)top[1] + t3 * (short)top[2] + t4 * (short)top[3] + t5 * (short)first + t6 * (short)second;
                var eight = Vector128.Min(Vector128.Max(sum + Vector128.Create((short)8) >> 4, default), Vector128.Create((short)255)).AsUInt16();
                corner = top[3];
                eight.GetLower().CopyTo(one[x..]);
                eight.GetUpper().CopyTo(two[x..]);
                (first, second) = (one[x + 3], two[x + 3]);
            }
        }
    }

    /// <summary>Exchanges the rows and columns of 8×8 pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turn(ReadOnlySpan<ushort> from, int fromStride, Span<ushort> to, int stride)
    {
        var a = Line(from, 0);
        var b = Line(from, fromStride);
        var c = Line(from, 2 * fromStride);
        var d = Line(from, 3 * fromStride);
        var e = Line(from, 4 * fromStride);
        var f = Line(from, 5 * fromStride);
        var g = Line(from, 6 * fromStride);
        var h = Line(from, 7 * fromStride);
        Av1Forward.Turn(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        a.AsUInt16().CopyTo(to);
        b.AsUInt16().CopyTo(to[stride..]);
        c.AsUInt16().CopyTo(to[(2 * stride)..]);
        d.AsUInt16().CopyTo(to[(3 * stride)..]);
        e.AsUInt16().CopyTo(to[(4 * stride)..]);
        f.AsUInt16().CopyTo(to[(5 * stride)..]);
        g.AsUInt16().CopyTo(to[(6 * stride)..]);
        h.AsUInt16().CopyTo(to[(7 * stride)..]);

        static Vector128<short> Line(ReadOnlySpan<ushort> from, int at) => Vector128.Create(from.Slice(at, 8)).AsInt16();
    }

    /// <summary>How the brightness of a block differs from its average, for each pixel of the colours, eight times as large.</summary>
    [MethodImpl(Lanes.Hot)]
    private void TakeLight(int x, int y, int wide, int high, int endX, int endY)
    {
        var from = _frame.Planes[0].AsSpan();
        var (stride, sum) = (_frame.Strides[0], 0);
        var light = _light.AsSpan(0, wide * high);
        for (var i = 0; i < high; i++)
        {
            var top = Math.Min(y + i << 1, endY - 2) * stride;
            for (var j = 0; j < wide; j++)
            {
                var at = top + Math.Min(x + j << 1, endX - 2);
                var value = from[at] + from[at + 1] + from[at + stride] + from[at + stride + 1] << 1;
                light[i * wide + j] = (short)value;
                sum += value;
            }
        }
        var average = (short)((sum + (light.Length >> 1)) / light.Length);
        foreach (ref var value in light) value -= average;
    }

    [MethodImpl(Lanes.Hot)]
    private void AddLight(int much, int wide, int high, Span<ushort> to, int stride)
    {
        for (var i = 0; i < high; i++)
        {
            var line = to.Slice(i * stride, wide);
            var by = _light.AsSpan(i * wide, wide);
            var j = 0;
            for (; j <= line.Length - 8; j += 8)
            {
                var add = Vector128.Create(by.Slice(j, 8)) * (short)much;
                var sign = add >> 15;
                var sum = Vector128.Create(line.Slice(j, 8)).AsInt16() + (((add ^ sign) - sign + Vector128.Create((short)32) >> 6 ^ sign) - sign);
                Vector128.Min(Vector128.Max(sum, default), Vector128.Create((short)255)).AsUInt16().CopyTo(line[j..]);
            }
            for (; j < line.Length; j++)
            {
                var add = much * by[j];
                line[j] = (ushort)Math.Clamp(line[j] + (add >= 0 ? add + 32 >> 6 : -(-add + 32 >> 6)), 0, 255);
            }
        }
    }

    // The same as in the decoder, for pixels of 8 bits, eight at a time.

    [MethodImpl(Lanes.Hot)]
    private static void Nearest(Span<ushort> to, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int wide, int high)
    {
        var corner = Vector128.Create((short)above[0]);
        for (var x = 0; x < wide; x += 8)
        {
            var top = Vector128.Create(above.Slice(x + 1, 8)).AsInt16();
            var toSide = Vector128.Abs(top - corner);
            for (var y = 0; y < high; y++)
            {
                var side = Vector128.Create((short)left[y + 1]);
                var toTop = Vector128.Abs(side - corner);
                var toCorner = Vector128.Abs(top + side - corner - corner);
                var takeSide = Vector128.LessThanOrEqual(toSide, toTop) & Vector128.LessThanOrEqual(toSide, toCorner);
                var other = Vector128.ConditionalSelect(Vector128.LessThanOrEqual(toTop, toCorner), top, corner);
                Store(Vector128.ConditionalSelect(takeSide, side, other).AsUInt16(), to.Slice(y * stride + x, Math.Min(wide, 8)));
            }
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Fading(Span<ushort> to, int stride, scoped ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int mode)
    {
        var wide = above.Length;
        Span<ushort> few = stackalloc ushort[8];
        Span<byte> fewWeights = stackalloc byte[8];
        if (wide < 8)
        {
            above.CopyTo(few);
            T.Smooth.Slice(0, 4).CopyTo(fewWeights);
        }
        scoped ReadOnlySpan<byte> acrossWeights = T.Smooth.Slice(wide - 4, wide);
        if (wide < 8) acrossWeights = fewWeights;
        var downWeights = T.Smooth.Slice(left.Length - 4, left.Length);
        int last = above[^1], bottom = left[^1];
        if (wide < 8) above = few;
        for (var x = 0; x < wide; x += 8)
        {
            var top = Vector128.Create(above.Slice(x, 8));
            var weights = Vector128.WidenLower(Vector128.CreateScalar(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(acrossWeights[x..])).AsByte());
            var rest = (Vector128.Create((ushort)256) - weights) * (ushort)last;
            for (var y = 0; y < left.Length; y++)
            {
                var down = top * downWeights[y] + Vector128.Create((ushort)((256 - downWeights[y]) * bottom));
                var across = weights * left[y] + rest;
                var sum = mode switch { Smooth => (down & across) + ((down ^ across) >> 1), SmoothHorizontal => across, _ => down };
                Store(sum + Vector128.Create((ushort)128) >> 8, to.Slice(y * stride + x, Math.Min(wide, 8)));
            }
        }
    }
}
