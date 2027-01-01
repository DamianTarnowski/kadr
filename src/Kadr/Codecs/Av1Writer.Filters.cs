using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// How strongly the finished picture is smoothed: whatever brings it closest to the original.
internal sealed partial class Av1Writer
{
    /// <summary>One level for the whole picture, and one for each colour.</summary>
    private void SmoothEdges(CancellationToken ct)
    {
        _header.LoopLevels.AsSpan().Clear();
        Span<int> levels = stackalloc int[3];
        for (var plane = 0; plane < Planes; plane++)
        {
            if (plane > 0 && levels[0] == 0) break; // then the format does not smooth the colours either
            var before = _frame.Planes[plane];
            ushort[]? spare = null; // what a try has left that was not the best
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
                var after = spare ?? new ushort[before.Length];
                before.CopyTo(after, 0);
                _frame.Planes[plane] = after;
                _frame.Edges.AsSpan().Fill((uint)level << (plane == 0 ? 0 : 8 + plane * 8) | (plane == 0 ? (uint)level << 8 : 0));
                Av1Filters.Edges(_frame, plane, ct);
                var error = Error(plane, after);
                spare = after;
                if (error >= bestError) return;
                spare = bestPixels == before ? null : bestPixels;
                (best, bestError, bestPixels) = (level, error, after);
            }
        }
        (_header.LoopLevels[0], _header.LoopLevels[1], _header.LoopLevels[2], _header.LoopLevels[3]) = (levels[0], levels[0], levels[1], levels[2]);
    }

    /// <summary>The squared error of a plane, as far as it is seen.</summary>
    [MethodImpl(Lanes.Hot)]
    private long Error(int plane, ushort[] pixels)
    {
        var (sub, stride) = (plane == 0 ? 0 : 1, _frame.Strides[plane]);
        var (wide, high) = (_header.Width + sub >> sub, _header.Height + sub >> sub);
        long sum = 0;
        for (var y = 0; y < high; y++)
        {
            var a = pixels.AsSpan(y * stride, wide);
            var b = _source[plane].AsSpan(y * stride, wide);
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
}
