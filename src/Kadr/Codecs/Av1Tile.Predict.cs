using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// What a block most likely looks like, by the pixels above it and to its left.
internal ref partial struct Av1Tile
{
    /// <summary>Where the first pixel of an edge is in its buffer. The corner is before it, and with it there are up to 16 more.</summary>
    private const int Edge = 16;

    /// <summary>Predicts the pixels of one transform. The place is counted in 4 pixels of the plane.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Predict(int plane, int column, int row, int tx)
    {
        var (subX, subY) = plane == 0 ? (0, 0) : (_subX, _subY);
        var (wide, high) = (1 << T.TxWide[tx], 1 << T.TxHigh[tx]);
        var stride = _frame.Strides[plane];
        var pixels = _frame.Planes[plane].AsSpan();
        var (x, y) = (column * 4, row * 4);
        var to = pixels[(y * stride + x)..];
        if (plane == 0) (_lightWide, _lightHigh) = (x + wide, y + high);
        if ((plane == 0 ? _colours : _coloursUv) > 0)
        {
            var palette = _room.Palette.AsSpan(plane * 8, 8);
            var map = _room.Map.AsSpan(plane == 0 ? 0 : 64 * 64, 64 * 64)[(((row - (_row >> subY)) * 64 + column - (_column >> subX)) * 4)..];
            for (var i = 0; i < high; i++)
            {
                var line = to.Slice(i * stride, wide);
                var colours = map.Slice(i * 64, wide);
                for (var j = 0; j < line.Length; j++) line[j] = palette[colours[j] & 7];
            }
            return;
        }

        var hasLeft = (plane == 0 ? _hasLeft : _hasLeftUv) || column > _column >> subX;
        var hasAbove = (plane == 0 ? _hasAbove : _hasAboveUv) || row > _row >> subY;
        var mode = plane == 0 ? _mode : _modeUv == FromLight ? 0 : _modeUv;
        var filtered = plane == 0 && _filter >= 0;
        var (endX, endY) = ((_columns * 4 >> subX) - x, (_rows * 4 >> subY) - y);
        if (mode == 0 && !filtered)
        {
            Even(pixels, y * stride + x, stride, hasLeft, hasAbove, wide, high, endX, endY);
            if (plane > 0 && _modeUv == FromLight) AddLight(plane, x, y, wide, high, to, stride);
            return;
        }
        var angle = mode is >= Vertical and <= Steep && !filtered ? Angle(mode) + (plane == 0 ? _angle : _angleUv) * 3 : 0;

        // The edges: what does not exist repeats the last pixel there is.
        var above = _room.Above.AsSpan();
        var left = _room.Side.AsSpan();
        var middle = 1 << _depth - 1;
        if (hasAbove)
        {
            var longer = angle is > 0 and < 90;
            var further = longer && (_room.Decoded[plane * 34 + (row & (_sequence.Big ? 31 : 15) >> subY)] >> (column & (_sequence.Big ? 31 : 15) >> subX) + (wide >> 2) + 1 & 1) != 0;
            var length = Math.Min(endX, further ? Math.Min(2 * wide, wide + high) : wide);
            pixels.Slice((y - 1) * stride + x, length).CopyTo(above[Edge..]);
            above.Slice(Edge + length, Math.Max(0, (longer ? wide + high : wide) - length)).Fill(above[Edge + length - 1]);
        }
        else above.Slice(Edge, wide + high).Fill(hasLeft ? pixels[y * stride + x - 1] : (ushort)(middle - 1));
        if (hasLeft)
        {
            var longer = angle > 180;
            var further = longer && (_room.Decoded[plane * 34 + (row & (_sequence.Big ? 31 : 15) >> subY) + (high >> 2) + 1] >> (column & (_sequence.Big ? 31 : 15) >> subX) & 1) != 0;
            var length = Math.Min(endY, further ? Math.Min(2 * high, wide + high) : high);
            for (var i = 0; i < length; i++) left[Edge + i] = pixels[(y + i) * stride + x - 1];
            left.Slice(Edge + length, Math.Max(0, (longer ? wide + high : high) - length)).Fill(left[Edge + length - 1]);
        }
        else left.Slice(Edge, wide + high).Fill(hasAbove ? pixels[(y - 1) * stride + x] : (ushort)(middle + 1));
        above[Edge - 1] = left[Edge - 1] = hasAbove ? pixels[(y - 1) * stride + x - (hasLeft ? 1 : 0)] : hasLeft ? pixels[y * stride + x - 1] : (ushort)middle;

        if (filtered) FromPixelToPixel(to, stride, above[(Edge - 1)..], left[(Edge - 1)..], wide, high, T.FilterTaps.Slice(_filter * 56, 56), (1 << _depth) - 1);
        else if (angle == 90)
            for (var i = 0; i < high; i++) above.Slice(Edge, wide).CopyTo(to[(i * stride)..]);
        else if (angle == 180)
            for (var i = 0; i < high; i++) to.Slice(i * stride, wide).Fill(left[Edge + i]);
        else if (angle > 0) Slanted(_room, _sequence.EdgeFilter, plane == 0 ? _smoothNear : _smoothNearUv, _depth, to, stride, hasLeft, hasAbove, endX, endY, wide, high, angle);
        else if (mode == Paeth) Nearest(to, stride, above[(Edge - 1)..], left[(Edge - 1)..], wide, high);
        else Fading(to, stride, above.Slice(Edge, wide), left.Slice(Edge, high), mode);

        static int Angle(int mode) => mode switch { 1 => 90, 2 => 180, 3 => 45, 4 => 135, 5 => 113, 6 => 157, 7 => 203, _ => 67 };
    }

    /// <summary>The average of the edges for all pixels. Beyond the end of the picture the last pixel counts again.</summary>
    [MethodImpl(Lanes.Hot)]
    private readonly void Even(Span<ushort> pixels, int at, int stride, bool hasLeft, bool hasAbove, int wide, int high, int endX, int endY)
    {
        var (sum, count) = (0, 0);
        if (hasAbove)
        {
            var line = pixels.Slice(at - stride, Math.Min(wide, endX));
            foreach (var pixel in line) sum += pixel;
            sum += line[^1] * (wide - line.Length);
            count = wide;
        }
        if (hasLeft)
        {
            var seen = Math.Min(high, endY);
            for (var i = 0; i < seen; i++) sum += pixels[at + i * stride - 1];
            sum += pixels[at + (seen - 1) * stride - 1] * (high - seen);
            count += high;
        }
        var value = (ushort)(count == 0 ? 1 << _depth - 1 : (sum + (count >> 1)) / count);
        for (var i = 0; i < high; i++) pixels.Slice(at + i * stride, wide).Fill(value);
    }

    /// <summary>Whichever of the pixels to the left, above and in the corner is nearest to what they together point at.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void Nearest(Span<ushort> to, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int wide, int high)
    {
        int corner = above[0];
        above = above.Slice(1, wide);
        for (var i = 0; i < high; i++)
        {
            int side = left[i + 1];
            var line = to.Slice(i * stride, above.Length);
            for (var j = 0; j < above.Length; j++)
            {
                int top = above[j];
                var (toSide, toTop, toCorner) = (Math.Abs(top - corner), Math.Abs(side - corner), Math.Abs(top + side - 2 * corner));
                line[j] = (ushort)(toSide <= toTop && toSide <= toCorner ? side : toTop <= toCorner ? top : corner);
            }
        }
    }

    /// <summary>From the edges to the opposite corners, in one direction or in both.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void Fading(Span<ushort> to, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int mode)
    {
        var acrossWeights = T.Smooth.Slice(above.Length - 4, above.Length);
        var downWeights = T.Smooth.Slice(left.Length - 4, left.Length);
        int last = above[^1], bottom = left[^1];
        for (var i = 0; i < left.Length; i++)
        {
            var line = to.Slice(i * stride, above.Length);
            int down = downWeights[i], side = left[i];
            for (var j = 0; j < line.Length; j++)
            {
                int across = acrossWeights[j];
                line[j] = (ushort)(mode switch
                {
                    Smooth => down * above[j] + (256 - down) * bottom + across * side + (256 - across) * last + 256 >> 9,
                    SmoothHorizontal => across * side + (256 - across) * last + 128 >> 8,
                    _ => down * above[j] + (256 - down) * bottom + 128 >> 8,
                });
            }
        }
    }

    /// <summary>Always 4×2 pixels from the 7 around them, which may be predicted themselves.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void FromPixelToPixel(Span<ushort> to, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int wide, int high, ReadOnlySpan<sbyte> taps, int most)
    {
        for (var y = 0; y < high; y += 2)
            for (var x = 0; x < wide; x += 4)
            {
                var top = y == 0 ? above.Slice(x + 1, 4) : to.Slice((y - 1) * stride + x, 4);
                int corner = y == 0 ? above[x] : x == 0 ? left[y] : to[(y - 1) * stride + x - 1];
                int a = top[0], b = top[1], c = top[2], d = top[3];
                int first = x == 0 ? left[y + 1] : to[y * stride + x - 1], second = x == 0 ? left[y + 2] : to[(y + 1) * stride + x - 1];
                for (var i = 0; i < 8; i++)
                {
                    var t = taps.Slice(i * 7, 7);
                    var sum = t[0] * corner + t[1] * a + t[2] * b + t[3] * c + t[4] * d + t[5] * first + t[6] * second;
                    to[(y + (i >> 2)) * stride + x + (i & 3)] = (ushort)Math.Clamp(sum >= 0 ? sum + 8 >> 4 : -(-sum + 8 >> 4), 0, most);
                }
            }
    }

    /// <summary>The edges go on at an angle. Before that they are smoothed, or get twice as many pixels when the block is small.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void Slanted(Av1Room room, bool smoothed, bool smooth, int depth, Span<ushort> to, int stride, bool hasLeft, bool hasAbove, int endX, int endY, int wide, int high, int angle)
    {
        var (finerAbove, finerLeft) = smoothed ? PrepareEdges(room, smooth, depth, hasLeft, hasAbove, endX, endY, wide, high, angle) : (0, 0);
        var above = room.Above.AsSpan();
        var left = room.Side.AsSpan();
        if (angle < 90) FromAbove(to, stride, above[Edge..], wide, high, T.Steps[angle], finerAbove);
        else if (angle > 180)
        {
            // The same as from above with both directions exchanged.
            var turned = room.Turned.AsSpan(0, wide * high);
            FromAbove(turned, high, left[Edge..], high, wide, T.Steps[270 - angle], finerLeft);
            for (var y = 0; y < high; y++)
            {
                var line = to.Slice(y * stride, wide);
                for (var x = 0; x < line.Length; x++) line[x] = turned[x * high + y];
            }
        }
        else FromBoth(to, stride, above, left, wide, high, T.Steps[180 - angle], T.Steps[angle - 90], finerAbove, finerLeft);
    }

    /// <summary>Smooths the edges for an angle, or puts pixels between theirs, and tells where that was done.</summary>
    [MethodImpl(Lanes.Hot)]
    public static (int Above, int Left) PrepareEdges(Av1Room room, bool smooth, int depth, bool hasLeft, bool hasAbove, int endX, int endY, int wide, int high, int angle)
    {
        var above = room.Above.AsSpan();
        var left = room.Side.AsSpan();
        var (finerAbove, finerLeft) = (0, 0);
        var sum = wide + high;
        if (angle is > 90 and < 180 && sum >= 24)
            above[Edge - 1] = left[Edge - 1] = (ushort)(left[Edge] * 5 + above[Edge - 1] * 6 + above[Edge] * 5 + 8 >> 4);
        if (hasAbove) Soften(above, Math.Min(wide, endX) + (angle < 90 ? high : 0) + 1, Strength(sum, smooth, Math.Abs(angle - 90)));
        if (hasLeft) Soften(left, Math.Min(high, endY) + (angle > 180 ? wide : 0) + 1, Strength(sum, smooth, Math.Abs(angle - 180)));
        if (Math.Abs(angle - 90) < 40 && sum <= (smooth ? 8 : 16))
        {
            finerAbove = 1;
            Refine(above, wide + (angle < 90 ? high : 0), depth);
        }
        if (Math.Abs(angle - 180) < 40 && sum <= (smooth ? 8 : 16))
        {
            finerLeft = 1;
            Refine(left, high + (angle > 180 ? wide : 0), depth);
        }
        return (finerAbove, finerLeft);
    }

    [MethodImpl(Lanes.Hot)]
    private static void FromAbove(Span<ushort> to, int stride, ReadOnlySpan<ushort> above, int wide, int high, int step, int finer)
    {
        var most = wide + high - 1 << finer;
        for (var y = 0; y < high; y++)
        {
            var along = (y + 1) * step;
            var (at, part) = (along >> 6 - finer, (along << finer) >> 1 & 31);
            var line = to.Slice(y * stride, wide);
            for (var x = 0; x < line.Length; x++, at += 1 << finer)
                line[x] = at < most ? (ushort)(above[at] * (32 - part) + above[at + 1] * part + 16 >> 5) : above[most];
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void FromBoth(Span<ushort> to, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int wide, int high, int stepX, int stepY, int finerAbove, int finerLeft)
    {
        for (var y = 0; y < high; y++)
        {
            var line = to.Slice(y * stride, wide);
            for (var x = 0; x < line.Length; x++)
            {
                var along = (x << 6) - (y + 1) * stepX;
                var (at, finer) = (along >> 6 - finerAbove, finerAbove);
                var from = above;
                if (at < -(1 << finerAbove))
                {
                    along = (y << 6) - (x + 1) * stepY;
                    (at, finer) = (along >> 6 - finerLeft, finerLeft);
                    from = left;
                }
                var part = (along << finer) >> 1 & 31;
                line[x] = (ushort)(from[Edge + at] * (32 - part) + from[Edge + at + 1] * part + 16 >> 5);
            }
        }
    }

    /// <summary>How much an edge is smoothed, 0 to 3, by the size of the block and how far the angle is from straight.</summary>
    private static int Strength(int sum, bool smooth, int away) => (smooth, sum) switch
    {
        (false, <= 8) => away >= 56 ? 1 : 0,
        (false, <= 16) => away >= 40 ? 1 : 0,
        (false, <= 24) => away >= 32 ? 3 : away >= 16 ? 2 : away >= 8 ? 1 : 0,
        (false, <= 32) => away >= 32 ? 3 : away >= 4 ? 2 : 1,
        (true, <= 8) => away >= 64 ? 2 : away >= 40 ? 1 : 0,
        (true, <= 16) => away >= 48 ? 2 : away >= 20 ? 1 : 0,
        (true, <= 24) => away >= 4 ? 3 : 0,
        _ => 3,
    };

    /// <summary>Smooths an edge of <paramref name="count"/> pixels, the corner included, which itself stays.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Soften(Span<ushort> edge, int count, int strength)
    {
        if (strength == 0) return;
        Span<ushort> before = stackalloc ushort[133];
        before = before[..(count + 4)];
        edge.Slice(Edge - 1, count).CopyTo(before[2..]);
        before[..2].Fill(before[2]);
        before[(count + 2)..].Fill(before[count + 1]);
        var (far, near, middle) = strength switch { 1 => (0, 4, 8), 2 => (0, 5, 6), _ => (2, 4, 4) };
        var i = 1;
        for (; i <= count - 8; i += 8)
        {
            // Even at 12 bits sixteen times a pixel stays below 65 536.
            var ends = Vector128.Create<ushort>(before.Slice(i, 8)) + Vector128.Create<ushort>(before.Slice(i + 4, 8));
            var sides = Vector128.Create<ushort>(before.Slice(i + 1, 8)) + Vector128.Create<ushort>(before.Slice(i + 3, 8));
            var all = ends * (ushort)far + sides * (ushort)near + Vector128.Create<ushort>(before.Slice(i + 2, 8)) * (ushort)middle;
            (all + Vector128.Create((ushort)8) >> 4).CopyTo(edge[(Edge - 1 + i)..]);
        }
        for (; i < count; i++)
            edge[Edge - 1 + i] = (ushort)((before[i] + before[i + 4]) * far + (before[i + 1] + before[i + 3]) * near + before[i + 2] * middle + 8 >> 4);
    }

    /// <summary>Puts a pixel between every two of the edge.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Refine(Span<ushort> edge, int count, int depth)
    {
        Span<ushort> before = stackalloc ushort[35];
        before[0] = edge[Edge - 1];
        edge.Slice(Edge - 1, count + 1).CopyTo(before[1..]);
        before[count + 2] = edge[Edge + count - 1];
        edge[Edge - 2] = before[0];
        for (var i = 0; i < count; i++)
        {
            var between = 9 * (before[i + 1] + before[i + 2]) - before[i] - before[i + 3] + 8 >> 4;
            edge[Edge + 2 * i - 1] = (ushort)Math.Clamp(between, 0, (1 << depth) - 1);
            edge[Edge + 2 * i] = before[i + 2];
        }
    }

    /// <summary>Adds to the even colour how the brightness differs from its average in the block.</summary>
    [MethodImpl(Lanes.Hot)]
    private readonly void AddLight(int plane, int x, int y, int wide, int high, Span<ushort> to, int stride)
    {
        var light = _room.Light.AsSpan(0, wide * high);
        if (plane == 1)
        {
            // Beyond what was read of the brightness the last pixels are repeated.
            var from = _frame.Planes[0].AsSpan();
            var (fromStride, sum) = (_frame.Strides[0], 0);
            for (var i = 0; i < high; i++)
            {
                var top = Math.Min(y + i << _subY, _lightHigh - (1 << _subY)) * fromStride;
                for (var j = 0; j < wide; j++)
                {
                    var at = top + Math.Min(x + j << _subX, _lightWide - (1 << _subX));
                    int value = from[at];
                    if (_subX == 1) value += from[at + 1];
                    if (_subY == 1) value += from[at + fromStride] + from[at + fromStride + 1];
                    value <<= 3 - _subX - _subY;
                    light[i * wide + j] = (short)value;
                    sum += value;
                }
            }
            var average = (short)((sum + (light.Length >> 1)) / light.Length);
            foreach (ref var value in light) value -= average;
        }
        var (much, most) = (plane == 1 ? _lightU : _lightV, (1 << _depth) - 1);
        for (var i = 0; i < high; i++)
        {
            var line = to.Slice(i * stride, wide);
            var by = light.Slice(i * wide, wide);
            for (var j = 0; j < line.Length; j++)
            {
                var add = much * by[j];
                line[j] = (ushort)Math.Clamp(line[j] + (add >= 0 ? add + 32 >> 6 : -(-add + 32 >> 6)), 0, most);
            }
        }
    }
}
