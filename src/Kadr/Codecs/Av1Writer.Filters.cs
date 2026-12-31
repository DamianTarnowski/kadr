using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// How strongly the finished picture is smoothed: whatever brings it closest to the original.
internal sealed partial class Av1Writer
{
    internal static float ChoiceWorth = 1f;
    internal static int Filtered = 1, CdefSet = 0;

    private void Finish(CancellationToken ct)
    {
        _header.LoopLevels.AsSpan().Clear();
        (_header.CdefBits, _header.CdefY[0], _header.CdefUv[0]) = (0, 0, 0);
        _frame.Cdef.AsSpan().Fill(-1);
        foreach (var (_, _, place) in _choices) _frame.Cdef[place] = 0;
        if ((Filtered & 1) != 0) SmoothEdges(ct);
        if ((Filtered & 2) != 0) SmoothContours(ct);
        foreach (var (tile, at, place) in _choices) Av1Coder.Change(_tiles[tile], at, 3, _frame.Cdef[place], _header.CdefBits);
    }

    /// <summary>One level for the whole picture, and one for each colour.</summary>
    private void SmoothEdges(CancellationToken ct)
    {
        Span<int> levels = stackalloc int[3];
        for (var plane = 0; plane < 3; plane++)
        {
            if (plane > 0 && levels[0] == 0) break; // then the format does not smooth the colours either
            var before = _frame.Planes[plane];
            var (best, bestError, bestPixels) = (0, Error(plane, before), before);
            // From the level that is usual at this step in smaller and smaller strides.
            var start = Math.Clamp(T.Ac[_header.Quantizer] / 16, 1, 40);
            Try(start);
            for (var stride = Math.Max(start / 2, 1); stride > 0;)
            {
                var middle = best;
                Try(middle + stride);
                if (best == middle) Try(middle - stride);
                if (best == middle) stride /= 2;
            }
            _frame.Planes[plane] = bestPixels;
            levels[plane] = best;

            void Try(int level)
            {
                if (level is < 1 or > 63) return;
                var after = before.AsSpan().ToArray();
                _frame.Planes[plane] = after;
                _frame.Edges.AsSpan().Fill((uint)level << (plane == 0 ? 0 : 8 + plane * 8) | (plane == 0 ? (uint)level << 8 : 0));
                Av1Filters.Edges(_frame, plane, ct);
                var error = Error(plane, after);
                if (error < bestError) (best, bestError, bestPixels) = (level, error, after);
            }
        }
        (_header.LoopLevels[0], _header.LoopLevels[1], _header.LoopLevels[2], _header.LoopLevels[3]) = (levels[0], levels[0], levels[1], levels[2]);
    }

    /// <summary>The squared error of a plane, as far as it is seen.</summary>
    private long Error(int plane, ushort[] pixels) => Error(plane, pixels, 0, 0, int.MaxValue);

    [MethodImpl(Lanes.Hot)]
    private long Error(int plane, ushort[] pixels, int row, int column, int size)
    {
        var (sub, stride) = (plane == 0 ? 0 : 1, _frame.Strides[plane]);
        var (wide, high) = (Math.Min(size, (_header.Width + sub >> sub) - column), Math.Min(size, (_header.Height + sub >> sub) - row));
        long sum = 0;
        for (var y = row; y < row + high; y++)
        {
            var a = pixels.AsSpan(y * stride + column, wide);
            var b = _source[plane].AsSpan(y * stride + column, wide);
            var some = Vector128<int>.Zero;
            var x = 0;
            for (; x <= wide - 8; x += 8)
            {
                var difference = (Vector128.Create(a.Slice(x, 8)) - Vector128.Create(b.Slice(x, 8))).AsInt16();
                some += Lanes.SumPairs(difference, difference);
            }
            sum += (uint)Vector128.Sum(some);
            for (; x < wide; x++) sum += (a[x] - b[x]) * (a[x] - b[x]);
        }
        return sum;
    }

    /// <summary>Strengths of the filter for contours that are tried: four times the first, and the second.</summary>
    private static ReadOnlySpan<byte> Strengths => CdefSet == 1 ? [0, 1, 2, 4, 6, 9, 13, 21, 36, 63] : CdefSet == 2 ? [0, 1, 4, 9, 21, 47] : [0, 1, 2, 3, 4, 5, 6, 8, 9, 10, 12, 13, 16, 17, 21, 24, 29, 36, 47, 63];

    /// <summary>Up to eight pairs of strengths, for the brightness and the colours, and for every 64×64 pixels the one that suits them best.</summary>
    private void SmoothContours(CancellationToken ct)
    {
        if (_choices.Count == 0) return;
        _header.CdefDamping = 3 + (_header.Quantizer >> 6);
        var (count, across) = (Strengths.Length, _columns + 15 >> 4);
        var before = _frame.Planes.AsSpan().ToArray();
        var light = new long[_choices.Count * count];
        var colour = new long[_choices.Count * count];
        for (var i = 0; i < count; i++)
        {
            _header.CdefY[0] = _header.CdefUv[0] = Strengths[i];
            for (var plane = 0; plane < 3; plane++) _frame.Planes[plane] = before[plane].AsSpan().ToArray();
            Av1Filters.Contours(_frame, ct);
            for (var j = 0; j < _choices.Count; j++)
            {
                var (y, x) = (_choices[j].Place / across * 64, _choices[j].Place % across * 64);
                light[j * count + i] = Error(0, _frame.Planes[0], y, x, 64);
                colour[j * count + i] = Error(1, _frame.Planes[1], y >> 1, x >> 1, 32) + Error(2, _frame.Planes[2], y >> 1, x >> 1, 32);
            }
        }
        // One pair after another, always the one that helps most beside those there are.
        var least = new long[_choices.Count];
        least.AsSpan().Fill(long.MaxValue / 4);
        var (found, bits, bestCost) = (new List<(int, int)>(), 0, double.PositiveInfinity);
        for (var number = 1; number <= 8; number++)
        {
            var (bestSum, pair) = (long.MaxValue, (0, 0));
            for (var y = 0; y < count; y++)
                for (var uv = 0; uv < count; uv++)
                {
                    long sum = 0;
                    for (var j = 0; j < least.Length; j++) sum += Math.Min(least[j], light[j * count + y] + colour[j * count + uv]);
                    if (sum < bestSum) (bestSum, pair) = (sum, (y, uv));
                }
            found.Add(pair);
            for (var j = 0; j < least.Length; j++) least[j] = Math.Min(least[j], light[j * count + pair.Item1] + colour[j * count + pair.Item2]);
            if ((number & number - 1) != 0) continue;
            var log = int.Log2(number);
            var cost = 64d * bestSum + BitWorth * T.Ac[_header.Quantizer] * T.Ac[_header.Quantizer] * ChoiceWorth * (log * (double)least.Length + 12 * number);
            if (cost < bestCost) (bestCost, bits) = (cost, log);
        }
        _header.CdefBits = bits;
        for (var i = 0; i < 1 << bits; i++) (_header.CdefY[i], _header.CdefUv[i]) = (Strengths[found[i].Item1], Strengths[found[i].Item2]);
        for (var j = 0; j < _choices.Count; j++)
        {
            var (best, which) = (long.MaxValue, 0);
            for (var i = 0; i < 1 << bits; i++)
                if (light[j * count + found[i].Item1] + colour[j * count + found[i].Item2] is var error && error < best) (best, which) = (error, i);
            _frame.Cdef[_choices[j].Place] = (sbyte)which;
        }
        for (var plane = 0; plane < 3; plane++) _frame.Planes[plane] = before[plane];
        Av1Filters.Contours(_frame, ct);
    }
}
