using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

/// <summary>
/// What is done to an AV1 picture when all blocks are there: the edges between the transforms are smoothed, then the noise around contours is removed, a
/// picture that was stored narrower gets its width, and at last each unit is filtered in the way the encoder chose for it.
/// </summary>
internal static class Av1Filters
{
    // The edges between transforms.

    public static void Edges(Av1Frame frame, CancellationToken ct)
    {
        var header = frame.Header;
        if (frame.Edges.Length == 0) return;
        for (var plane = 0; plane < header.Sequence.Planes; plane++)
        {
            if (plane > 0 && header.LoopLevels[1 + plane] == 0) continue;
            for (var row = 0; row < header.Rows; row += 16)
            {
                ct.ThrowIfCancellationRequested();
                Edges(frame, plane, row, upright: true);
                Edges(frame, plane, row, upright: false);
            }
        }
    }

    /// <summary>All upright or all level edges in 64 lines.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Edges(Av1Frame frame, int plane, int from, bool upright)
    {
        var header = frame.Header;
        var (subX, subY) = plane == 0 ? (0, 0) : (header.Sequence.SubX, header.Sequence.SubY);
        ReadOnlySpan<byte> sizes = plane == 0 ? frame.Tx : frame.TxUv, logs = upright ? T.TxWide : T.TxHigh;
        ReadOnlySpan<uint> levels = frame.Edges;
        var pixels = frame.Planes[plane].AsSpan();
        var (stride, columns) = (frame.Strides[plane], header.Columns >> subX);
        var (step, along) = upright ? (1, stride) : (stride, 1);
        var shift = plane == 0 ? upright ? 0 : 8 : 8 + plane * 8;
        // A transform and a place before this one, in the direction that is smoothed.
        var (before, beforeLevel) = upright ? (1, 1 << subX) : (columns, header.Columns << subY);
        var (endX, endY) = (header.CodedWidth + 3 >> 2, Math.Min(from + 16, header.Height + 3 >> 2));
        for (var row = from; row < endY; row += 1 << subY)
            for (var column = 0; column < endX; column += 1 << subX)
            {
                var (x, y) = (column >> subX, row >> subY);
                var place = upright ? x : y;
                if (place == 0) continue;
                var at = y * columns + x;
                int log = logs[sizes[at]];
                if ((place & (1 << log - 2) - 1) != 0) continue;
                log = Math.Min(log, logs[sizes[at - before]]);
                var levelAt = (row | subY) * header.Columns + (column | subX);
                var level = (int)(levels[levelAt] >> shift & 63);
                if (level == 0) level = (int)(levels[levelAt - beforeLevel] >> shift & 63);
                if (level == 0) continue;
                var taps = log == 2 ? 4 : plane > 0 ? 6 : log == 3 ? 8 : 14;
                Edge(pixels, (y * stride + x) * 4, step, along, taps, level, header.Sharpness, header.Sequence.Depth);
            }
    }

    /// <summary>Four pixels along an edge. What is on both sides of it is only smoothed when it differs little.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Edge(Span<ushort> pixels, int at, int step, int along, int taps, int level, int sharpness, int depth)
    {
        var limit = level >> (sharpness > 4 ? 2 : sharpness > 0 ? 1 : 0);
        if (sharpness > 0) limit = Math.Min(limit, 9 - sharpness);
        limit = Math.Max(limit, 1);
        var (outer, steep) = (2 * (level + 2) + limit << depth - 8, level >> 4 << depth - 8);
        limit <<= depth - 8;
        var flat = 1 << depth - 8;
        Span<int> v = stackalloc int[14];
        for (var i = 0; i < 4; i++, at += along)
        {
            int p1 = pixels[at - 2 * step], p0 = pixels[at - step], q0 = pixels[at], q1 = pixels[at + step];
            if (Math.Abs(p1 - p0) > limit || Math.Abs(q1 - q0) > limit || Math.Abs(p0 - q0) * 2 + Math.Abs(p1 - q1) / 2 > outer) continue;
            if (taps >= 6)
            {
                int p2 = pixels[at - 3 * step], q2 = pixels[at + 2 * step];
                if (Math.Abs(p2 - p1) > limit || Math.Abs(q2 - q1) > limit) continue;
                var even = Math.Abs(p1 - p0) <= flat && Math.Abs(q1 - q0) <= flat && Math.Abs(p2 - p0) <= flat && Math.Abs(q2 - q0) <= flat;
                if (taps == 6)
                {
                    if (even)
                    {
                        pixels[at - 2 * step] = (ushort)(p2 * 3 + p1 * 2 + p0 * 2 + q0 + 4 >> 3);
                        pixels[at - step] = (ushort)(p2 + p1 * 2 + p0 * 2 + q0 * 2 + q1 + 4 >> 3);
                        pixels[at] = (ushort)(p1 + p0 * 2 + q0 * 2 + q1 * 2 + q2 + 4 >> 3);
                        pixels[at + step] = (ushort)(p0 + q0 * 2 + q1 * 2 + q2 * 3 + 4 >> 3);
                        continue;
                    }
                }
                else
                {
                    int p3 = pixels[at - 4 * step], q3 = pixels[at + 3 * step];
                    if (Math.Abs(p3 - p2) > limit || Math.Abs(q3 - q2) > limit) continue;
                    if (even && Math.Abs(p3 - p0) <= flat && Math.Abs(q3 - q0) <= flat)
                    {
                        var (n, wide) = (3, taps == 14);
                        for (var j = 4; wide && j < 7; j++) wide = Math.Abs(pixels[at - (j + 1) * step] - p0) <= flat && Math.Abs(pixels[at + j * step] - q0) <= flat;
                        if (wide) n = 6;
                        for (var j = 0; j < 2 * n + 2; j++) v[j] = pixels[at + (j - n - 1) * step];
                        for (var j = 1; j <= 2 * n; j++)
                        {
                            var sum = v[j];
                            for (var k = -n; k <= n; k++) sum += v[Math.Clamp(j + k, 0, 2 * n + 1)];
                            if (wide) sum += v[j - 1] + v[j + 1];
                            pixels[at + (j - n - 1) * step] = (ushort)(wide ? sum + 8 >> 4 : sum + 4 >> 3);
                        }
                        continue;
                    }
                }
            }
            var (low, high) = (-(128 << depth - 8), (128 << depth - 8) - 1);
            var rough = Math.Abs(p1 - p0) > steep || Math.Abs(q1 - q0) > steep;
            var change = Math.Clamp((rough ? Math.Clamp(p1 - q1, low, high) : 0) + 3 * (q0 - p0), low, high);
            var (first, second) = (Math.Min(change + 4, high) >> 3, Math.Min(change + 3, high) >> 3);
            var most = (1 << depth) - 1;
            pixels[at] = (ushort)Math.Clamp(q0 - first, 0, most);
            pixels[at - step] = (ushort)Math.Clamp(p0 + second, 0, most);
            if (rough) continue;
            first = first + 1 >> 1;
            pixels[at + step] = (ushort)Math.Clamp(q1 - first, 0, most);
            pixels[at - 2 * step] = (ushort)Math.Clamp(p1 + first, 0, most);
        }
    }

    // The noise around contours, along the direction that each 8×8 pixels have.

    /// <summary>What there is beyond the picture: the smallest number with a sign, and a large one without.</summary>
    private const ushort Nothing = 0x8000;

    private static ReadOnlySpan<sbyte> Directions => [-1, 1, -2, 2, 0, 1, -1, 2, 0, 1, 0, 2, 0, 1, 1, 2, 1, 1, 2, 2, 1, 0, 2, 1, 1, 0, 2, 0, 1, 0, 2, -1];

    public static void Contours(Av1Frame frame, CancellationToken ct)
    {
        var header = frame.Header;
        var s = header.Sequence;
        if (!s.Cdef || header.CodedLossless || header.IntraCopy) return;
        var any = 0;
        for (var i = 0; i < 1 << header.CdefBits; i++) any |= header.CdefY[i] | header.CdefUv[i];
        if (any == 0) return;

        // The lines of a row of blocks as they were, with two before and two after them and two pixels at the sides.
        var (lines, last, stride) = (new ushort[3][], new ushort[3][], (header.Columns * 4 + 63 & ~63) + 16);
        for (var plane = 0; plane < s.Planes; plane++)
        {
            (lines[plane], last[plane]) = (new ushort[stride * 12], new ushort[stride * 2]);
            lines[plane].AsSpan().Fill(Nothing);
            last[plane].AsSpan().Fill(Nothing);
        }
        for (var row = 0; row < header.Rows; row += 2)
        {
            ct.ThrowIfCancellationRequested();
            for (var plane = 0; plane < s.Planes; plane++) Load(plane);
            for (var column = 0; column < header.Columns; column += 2)
            {
                if (!frame.Changed[(row >> 1) * (header.Columns >> 1) + (column >> 1)]) continue;
                int which = frame.Cdef[(row >> 4) * (header.Columns + 15 >> 4) + (column >> 4)];
                if (which < 0) continue;
                var (y, uv) = (header.CdefY[which], header.CdefUv[which]);
                if ((y | uv) == 0) continue;
                var (direction, variance) = ((y | uv) >> 2) == 0 ? (0, 0) : Direction(lines[0].AsSpan(2 * stride + 8 + column * 4), stride, s.Depth - 8);
                var spread = variance >> 6 == 0 ? 0 : Math.Min(BitOperations.Log2((uint)variance >> 6), 12);
                var first = variance == 0 ? 0 : (y >> 2 << s.Depth - 8) * (4 + spread) + 8 >> 4;
                Block(0, row, column, first, y & 3, y >> 2 == 0 ? 0 : direction, header.CdefDamping);
                if (s.Mono || uv == 0) continue;
                if (uv >> 2 == 0) direction = 0;
                else if (s.SubX > s.SubY) direction = 0x66654207 >> direction * 4 & 7;
                Block(1, row, column, uv >> 2 << s.Depth - 8, uv & 3, direction, header.CdefDamping - 1);
                Block(2, row, column, uv >> 2 << s.Depth - 8, uv & 3, direction, header.CdefDamping - 1);
            }

            void Load(int plane)
            {
                var (subX, subY) = plane == 0 ? (0, 0) : (s.SubX, s.SubY);
                var (wide, high, all) = (header.Columns * 4 >> subX, 8 >> subY, header.Rows * 4 >> subY);
                var from = frame.Strides[plane];
                var pixels = frame.Planes[plane].AsSpan();
                var to = lines[plane].AsSpan();
                last[plane].CopyTo(to);
                var top = row * 4 >> subY;
                for (var y = 0; y < high + 2; y++)
                {
                    var line = to.Slice((y + 2) * stride + 8, wide);
                    if (top + y < all) pixels.Slice((top + y) * from, wide).CopyTo(line);
                    else line.Fill(Nothing);
                }
                to.Slice(high * stride, 2 * stride).CopyTo(last[plane]);
            }

            void Block(int plane, int row, int column, int first, int second, int direction, int damping)
            {
                second = (second == 3 ? 4 : second) << s.Depth - 8;
                if ((first | second) == 0) return;
                var (subX, subY) = plane == 0 ? (0, 0) : (s.SubX, s.SubY);
                Contour(lines[plane], 2 * stride + 8 + (column * 4 >> subX), stride, frame.Planes[plane].AsSpan((row * 4 >> subY) * frame.Strides[plane] + (column * 4 >> subX)),
                    frame.Strides[plane], 8 >> subX, 8 >> subY, first, second, direction, damping + s.Depth - 8, s.Depth - 8);
            }
        }
    }

    /// <summary>The direction in which 8×8 pixels change least, and how much less than across it.</summary>
    [MethodImpl(Lanes.Hot)]
    private static (int Direction, int Variance) Direction(ReadOnlySpan<ushort> pixels, int stride, int shift)
    {
        Span<int> sums = stackalloc int[8 * 16], costs = stackalloc int[8];
        sums.Clear();
        for (var y = 0; y < 8; y++)
        {
            var line = pixels.Slice(y * stride, 8);
            for (var x = 0; x < 8; x++)
            {
                var value = (line[x] >> shift) - 128;
                sums[y + x] += value;
                sums[16 + y + x / 2] += value;
                sums[32 + y] += value;
                sums[48 + 3 + y - x / 2] += value;
                sums[64 + 7 + y - x] += value;
                sums[80 + 3 - y / 2 + x] += value;
                sums[96 + x] += value;
                sums[112 + y / 2 + x] += value;
            }
        }
        ReadOnlySpan<int> parts = [0, 840, 420, 280, 210, 168, 140, 120, 105];
        for (var i = 0; i < 8; i++)
        {
            costs[2] += sums[32 + i] * sums[32 + i] * 105;
            costs[6] += sums[96 + i] * sums[96 + i] * 105;
        }
        for (var i = 0; i < 4; i++)
        {
            var sum = sums.Slice(i * 32 + 16, 16);
            var cost = 0;
            for (var j = 3; j < 8; j++) cost += sum[j] * sum[j];
            cost *= 105;
            for (var j = 0; j < 3; j++) cost += (sum[j] * sum[j] + sum[10 - j] * sum[10 - j]) * parts[2 * j + 2];
            costs[i * 2 + 1] = cost;
        }
        for (var i = 0; i < 8; i += 4)
        {
            var sum = sums.Slice(i * 16, 16);
            costs[i] = sum[7] * sum[7] * 105;
            for (var j = 0; j < 7; j++) costs[i] += (sum[j] * sum[j] + sum[14 - j] * sum[14 - j]) * parts[j + 1];
        }
        var (best, most) = (0, 0);
        for (var i = 0; i < 8; i++)
            if (costs[i] > most) (best, most) = (i, costs[i]);
        return (best, most - costs[best + 4 & 7] >> 10);
    }

    /// <summary>
    /// One block that starts at <paramref name="at"/>. Each pixel is drawn to two on both sides of it in the direction of the contour, and less to those at
    /// 45 degrees from there, but not to pixels that differ a lot.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static void Contour(ReadOnlySpan<ushort> all, int at, int stride, Span<ushort> to, int toStride, int wide, int high, int first, int second, int direction, int damping, int shift)
    {
        var (near1, far1) = Steps(direction, stride);
        var (near2, far2) = Steps(direction + 2 & 7, stride);
        var (near3, far3) = Steps(direction - 2 & 7, stride);
        var (firstShift, secondShift) = (first == 0 ? 0 : Math.Max(0, damping - BitOperations.Log2((uint)first)), second == 0 ? 0 : Math.Max(0, damping - BitOperations.Log2((uint)second)));
        var (firstLimit, secondLimit) = (Vector128.Create((ushort)first), Vector128.Create((ushort)second));
        var odd = first >> shift & 1;
        for (var y = 0; y < high; y++, at += stride)
        {
            var x = Vector128.Create(all.Slice(at, 8)).AsInt16();
            var (sum, most, least) = (Vector128<short>.Zero, x, x.AsUInt16());
            if (first > 0)
            {
                var a = Pull(all, at + near1, x, firstLimit, firstShift, ref most, ref least) + Pull(all, at - near1, x, firstLimit, firstShift, ref most, ref least);
                var b = Pull(all, at + far1, x, firstLimit, firstShift, ref most, ref least) + Pull(all, at - far1, x, firstLimit, firstShift, ref most, ref least);
                sum = odd == 1 ? (a + b) * 3 : a * 4 + b * 2;
            }
            if (second > 0)
            {
                var a = Pull(all, at + near2, x, secondLimit, secondShift, ref most, ref least) + Pull(all, at - near2, x, secondLimit, secondShift, ref most, ref least)
                    + Pull(all, at + near3, x, secondLimit, secondShift, ref most, ref least) + Pull(all, at - near3, x, secondLimit, secondShift, ref most, ref least);
                var b = Pull(all, at + far2, x, secondLimit, secondShift, ref most, ref least) + Pull(all, at - far2, x, secondLimit, secondShift, ref most, ref least)
                    + Pull(all, at + far3, x, secondLimit, secondShift, ref most, ref least) + Pull(all, at - far3, x, secondLimit, secondShift, ref most, ref least);
                sum += a + a + b;
            }
            var result = x + (sum + (sum >> 15) + Vector128.Create((short)8) >> 4);
            result = Vector128.Min(Vector128.Max(result, least.AsInt16()), most);
            var line = to.Slice(y * toStride, wide);
            if (wide == 8) result.AsUInt16().CopyTo(line);
            else result.AsUInt16().GetLower().CopyTo(line);
        }

        static (int, int) Steps(int direction, int stride)
        {
            var d = Directions.Slice(direction * 4, 4);
            return (d[0] * stride + d[1], d[2] * stride + d[3]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Pull(ReadOnlySpan<ushort> all, int at, Vector128<short> x, Vector128<ushort> limit, int shift, ref Vector128<short> most, ref Vector128<ushort> least)
    {
        var other = Vector128.Create(all.Slice(at, 8));
        most = Vector128.Max(most, other.AsInt16());
        least = Vector128.Min(least, other);
        var change = other.AsInt16() - x;
        var size = Vector128.Abs(change).AsUInt16();
        var pull = Vector128.Min(size, limit - Vector128.Min(limit, size >>> shift)).AsInt16();
        var sign = change >> 15;
        return (pull ^ sign) - sign;
    }

    // The width of pictures that were stored narrower.

    /// <summary>Makes the lines as wide as the picture is.</summary>
    [MethodImpl(Lanes.Hot)]
    public static ushort[] Widen(Av1Header header, int plane, ReadOnlySpan<ushort> pixels, int stride, int lines, int toStride, CancellationToken ct)
    {
        var subX = plane == 0 ? 0 : header.Sequence.SubX;
        var (narrow, wide) = (header.CodedWidth + subX >> subX, header.Width + subX >> subX);
        var step = ((narrow << 14) + wide / 2) / wide;
        var error = wide * step - (narrow << 14);
        var start = (-(wide - narrow << 13) + wide / 2) / wide + 128 - error / 2 & 16383;
        var (last, most) = ((header.Columns * 4 >> subX) - 1, (1 << header.Sequence.Depth) - 1);
        var to = new ushort[toStride * lines];
        for (var y = 0; y < lines; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            var from = pixels.Slice(y * stride, last + 1);
            var line = to.AsSpan(y * toStride, wide);
            for (var x = 0; x < line.Length; x++)
            {
                var place = start + x * step - 16384;
                var weights = T.Upscale.Slice((place & 16383) >> 8 << 3, 8);
                var (first, sum) = ((place >> 14) - 3, 0);
                for (var i = 0; i < 8; i++) sum -= from[Math.Clamp(first + i, 0, last)] * weights[i];
                line[x] = (ushort)Math.Clamp(sum + 64 >> 7, 0, most);
            }
        }
        return to;
    }

    // The filters that were chosen for each unit. They work in stripes of 64 lines that start 8 lines higher than the blocks.

    /// <summary>Keeps two lines on both sides of every border between stripes as they are before contours are cleaned.</summary>
    public static ushort[]?[] Borders(Av1Frame frame)
    {
        var all = new ushort[]?[3];
        for (var plane = 0; plane < 3; plane++)
        {
            if (frame.Header.RestorationType[plane] == 0) continue;
            var subY = plane == 0 ? 0 : frame.Header.Sequence.SubY;
            var (stride, last) = (frame.Strides[plane], (frame.Header.Height + subY >> subY) - 1);
            var count = frame.Header.Height + 7 >> 6;
            var pixels = frame.Planes[plane].AsSpan();
            var kept = new ushort[count * 4 * stride];
            for (var i = 0; i < count; i++)
                for (var line = 0; line < 4; line++)
                    pixels.Slice(Math.Min((i * 64 + 56 >> subY) - 2 + line, last) * stride, stride).CopyTo(kept.AsSpan((i * 4 + line) * stride));
            all[plane] = kept;
        }
        return all;
    }

    /// <summary>Filters the units of a plane. <paramref name="borders"/> are the lines from <see cref="Borders"/>, as wide as the plane.</summary>
    public static void Units(Av1Frame frame, int plane, ReadOnlySpan<ushort> borders, CancellationToken ct)
    {
        var (header, s) = (frame.Header, frame.Header.Sequence);
        var (subX, subY) = plane == 0 ? (0, 0) : (s.SubX, s.SubY);
        var (wide, high, stride) = (header.Width + subX >> subX, header.Height + subY >> subY, frame.Strides[plane]);
        var (unit, columns, rows) = (header.RestorationSize[plane], frame.UnitColumns[plane], frame.UnitRows[plane]);
        var room = new Av1Stripe(wide);
        for (var stripe = 0; ; stripe++)
        {
            ct.ThrowIfCancellationRequested();
            var (top, bottom) = (Math.Max(0, stripe * 64 - 8 >> subY), Math.Min(high, stripe * 64 + 56 >> subY));
            if (top >= high) return;
            var row = Math.Min(rows - 1, (top + (8 >> subY)) / unit);
            var units = frame.Units[plane].AsSpan(row * columns, columns);
            var any = false;
            foreach (var one in units) any |= one.Type != 0;
            if (!any) continue;

            // The stripe with three lines above and below it, and three pixels at the sides.
            var pixels = frame.Planes[plane].AsSpan();
            for (var y = -3; y < bottom - top + 3; y++)
            {
                ReadOnlySpan<ushort> from;
                if (top + y < 0) from = pixels[..wide];
                else if (y < 0 && stripe > 0) from = borders.Slice(((stripe - 1) * 4 + Math.Max(y, -2) + 2) * stride, wide);
                else if (top + y >= high && bottom == high) from = pixels.Slice((high - 1) * stride, wide);
                else if (y < bottom - top) from = pixels.Slice((top + y) * stride, wide);
                else from = borders.Slice((stripe * 4 + 2 + Math.Min(y - bottom + top, 1)) * stride, wide);
                room.Line(y, from);
            }
            for (var column = 0; column < columns; column++)
            {
                var (left, right) = (column * unit, column == columns - 1 ? wide : (column + 1) * unit);
                if (units[column].Type == 0) continue;
                var to = pixels[(top * stride)..];
                for (; left < right; left += 64)
                {
                    var part = Math.Min(64, right - left);
                    if (units[column].Type == 1) room.Wiener(units[column], left, part, bottom - top, to[left..], stride, s.Depth);
                    else room.Guided(units[column], left, part, bottom - top, to[left..], stride, s.Depth);
                }
            }
        }
    }
}
