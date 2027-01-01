using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// The eye sees an error sooner where the picture is calm, so blocks there get smaller steps. There are up to eight segments, each with steps of its own.
internal sealed partial class Av1Writer
{
    private const float FirstCalm = 2.5f, CalmStride = 1.4f; // the segments are for these logarithms of the variance

    /// <summary>For every 8×8 pixels the logarithm of how much the brightness varies there.</summary>
    private readonly float[] _calm;
    private int _segment, _segmentNear, _segmentSet;

    /// <summary>The step grows with the variance to the power of <see cref="Calm"/> / 2, from the step of the picture in the middle.</summary>
    private static void LaySegments(Av1Header header)
    {
        (header.Segments, header.LastSegment) = (true, Segments - 1);
        for (var i = 0; i < Segments; i++)
        {
            var step = T.Ac[header.Quantizer] * Math.Pow(2, Calm / 2 * (FirstCalm + i * CalmStride * 7 / (Segments - 1) - CalmMiddle));
            var quantizer = 1;
            while (quantizer < 255 && T.Ac[quantizer] < step) quantizer++;
            (header.FeatureOn[i * 8], header.Feature[i * 8]) = (true, quantizer - header.Quantizer);
        }
    }

    [MethodImpl(Lanes.Hot)]
    private float[] Calmness()
    {
        var (wide, high, stride) = (_columns >> 1, _rows >> 1, _frame.Strides[0]);
        var calm = new float[wide * high];
        for (var y = 0; y < high; y++)
            for (var x = 0; x < wide; x++)
            {
                var (sum, squares) = (0, 0);
                for (var i = 0; i < 8; i++)
                    foreach (var pixel in _source[0].AsSpan((y * 8 + i) * stride + x * 8, 8)) (sum, squares) = (sum + pixel, squares + pixel * pixel);
                calm[y * wide + x] = MathF.Log2((squares - sum * sum / 64) / 64f + 4);
            }
        return calm;
    }

    /// <summary>Chooses the segment of a block, and finds out which one a decoder expects.</summary>
    [MethodImpl(Lanes.Hot)]
    private void ChooseSegment()
    {
        if (!_header.Segments) return;
        var (wide, sum, count) = (_columns >> 1, 0f, 0);
        for (var y = _row >> 1; y < Math.Min(_row + _high + 1 >> 1, _rows >> 1); y++)
            for (var x = _column >> 1; x < Math.Min(_column + _wide + 1 >> 1, wide); x++) (sum, count) = (sum + _calm[y * wide + x], count + 1);
        _segment = Math.Clamp((int)MathF.Round((sum / count - FirstCalm) / (CalmStride * 7 / (Segments - 1))), 0, Segments - 1);
        _steps = _segments[_segment];
        ExpectSegment();
    }

    private void ExpectSegment()
    {
        var at = _row * _columns + _column;
        var (corner, above, left) = (-1, _hasAbove ? _frame.Segments[at - _columns] : -1, _hasLeft ? _frame.Segments[at - 1] : -1);
        if (_hasAbove && _hasLeft) corner = _frame.Segments[at - _columns - 1];
        _segmentNear = above < 0 ? Math.Max(left, 0) : left < 0 || corner == above ? above : left;
        _segmentSet = T.Segment + (corner < 0 ? 0 : corner == above && corner == left ? 2 : corner == above || corner == left || above == left ? 1 : 0) * 8;
    }

    /// <summary>The number that stands for a segment when another one was expected.</summary>
    private int SegmentNumber(int segment)
    {
        var number = 0;
        while (Av1Tile.Nearby(number, _segmentNear, _header.LastSegment + 1) != segment) number++;
        return number;
    }

    private void RememberSegment(int segment)
    {
        if (!_header.Segments) return;
        for (var y = _row; y < Math.Min(_row + _high, _rows); y++) _frame.Segments.AsSpan(y * _columns + _column, Math.Min(_wide, _columns - _column)).Fill((byte)segment);
    }
}
