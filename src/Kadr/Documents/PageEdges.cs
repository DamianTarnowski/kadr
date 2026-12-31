using System.Runtime.CompilerServices;
using Kadr.Codecs;

namespace Kadr.Documents;

/// <summary>
/// Measures the sides of a sheet that has been found roughly. Paper is seldom flat, so a side is a shallow bow and not a line, and a corner is where two bows meet.
/// </summary>
internal static class PageEdges
{
    private const int Samples = 48; // along a side
    private const int Along = 3; // pixels to each side that are averaged with a sample, along the edge
    private const int Most = 40; // pixels looked at to each side of the edge

    /// <summary>The same corners, closer. How far away the sides may lie is given in pixels. A side with a bit in "open" is the border of the photo and stays.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Quad Refine(Pixels picture, Quad quad, int open, double reach)
    {
        Span<Bow> bows = stackalloc Bow[4];
        for (var turn = 0; turn < 2; turn++, reach = Math.Max(3, reach / 3))
        {
            for (var i = 0; i < 4; i++) bows[i] = Fit(picture, quad[i], quad[i + 1], Math.Min(reach, Most - 4), (open >> i & 1) != 0);
            var closer = new Quad(Meet(bows[3], bows[0], quad.A, reach), Meet(bows[0], bows[1], quad.B, reach), Meet(bows[1], bows[2], quad.C, reach), Meet(bows[2], bows[3], quad.D, reach));
            if (!closer.Sound) break; // the sides of a sheet that is only a few pixels wide can change places
            quad = closer;
        }
        return quad;
    }

    /// <summary>A side: from the middle, along it and away from it, bent by three numbers.</summary>
    private readonly record struct Bow(double X, double Y, double Tx, double Ty, double Half, double A, double B, double C)
    {
        /// <summary>The point at a place that goes from -1 to 1, and the direction there.</summary>
        public (double X, double Y, double Dx, double Dy) At(double s)
        {
            var off = A + B * s + C * (s * s - 1 / 3d);
            var slope = (B + 2 * C * s) / Half;
            return (X + Tx * s * Half - Ty * off, Y + Ty * s * Half + Tx * off, Tx - Ty * slope, Ty + Tx * slope);
        }

        public double Place(double x, double y) => Math.Clamp(((x - X) * Tx + (y - Y) * Ty) / Half, -1.2, 1.2);
    }

    private static Spot Meet(Bow one, Bow two, Spot corner, double reach)
    {
        var (x, y) = corner;
        for (var turn = 0; turn < 3; turn++)
        {
            var (ax, ay, adx, ady) = one.At(one.Place(x, y));
            var (bx, by, bdx, bdy) = two.At(two.Place(x, y));
            var across = adx * bdy - ady * bdx;
            if (Math.Abs(across) < 0.2) return corner;
            var along = ((bx - ax) * bdy - (by - ay) * bdx) / across;
            (x, y) = (ax + adx * along, ay + ady * along);
        }
        // A side that was led astray moves its corners far. Then the rough ones are better.
        return Math.Abs(x - corner.X) + Math.Abs(y - corner.Y) <= 3 * reach ? new(x, y) : corner;
    }

    [MethodImpl(Lanes.Hot)]
    private static Bow Fit(Pixels picture, Spot from, Spot to, double reach, bool still)
    {
        var (dx, dy) = (to.X - from.X, to.Y - from.Y);
        var length = Math.Sqrt(dx * dx + dy * dy);
        var (tx, ty) = (dx / length, dy / length);
        var bow = new Bow((from.X + to.X) / 2, (from.Y + to.Y) / 2, tx, ty, length / 2, 0, 0, 0);
        if (still) return bow;
        var wide = (int)Math.Ceiling(reach);
        Span<double> place = stackalloc double[Samples], off = stackalloc double[Samples], weight = stackalloc double[Samples];
        Span<float> line = stackalloc float[(2 * Most + 1) * 3];
        Span<float> steps = stackalloc float[2 * Most + 1];
        for (var i = 0; i < Samples; i++)
        {
            place[i] = ((i + 0.5) / Samples * 2 - 1) * 0.97;
            var (cx, cy) = (bow.X + tx * place[i] * bow.Half, bow.Y + ty * place[i] * bow.Half);
            weight[i] = 0;
            if (cx < 1 || cy < 1 || cx > picture.Width - 2 || cy > picture.Height - 2) continue;
            var all = 2 * (wide + 3) + 1;
            line[..(all * 3)].Clear();
            for (var k = -Along; k <= Along; k++)
                for (var d = 0; d < all; d++)
                    Take(picture, cx + tx * k - ty * (d - wide - 3), cy + ty * k + tx * (d - wide - 3), line.Slice(d * 3, 3));
            var (best, most) = (0, 0f);
            steps[..all].Clear();
            for (var d = 2; d < all - 2; d++)
            {
                float step = 0;
                for (var c = 0; c < 3; c++)
                {
                    var difference = line[(d + 1) * 3 + c] + line[(d + 2) * 3 + c] * 0.5f - line[(d - 1) * 3 + c] - line[(d - 2) * 3 + c] * 0.5f;
                    step += difference * difference;
                }
                steps[d] = MathF.Sqrt(step) / (1.5f * (2 * Along + 1));
                // Of two edges as strong as each other the nearer one counts.
                var near = steps[d] * (float)(1 - 0.5 * Math.Abs(d - wide - 3) / reach);
                if (d >= 3 && d < all - 3 && near > most) (best, most) = (d, near);
            }
            if (best == 0 || steps[best] < 2) continue;
            float before = steps[best - 1], at = steps[best], after = steps[best + 1];
            var bend = before - 2 * at + after;
            off[i] = best - wide - 3 + (bend < -1e-3f ? Math.Clamp(0.5 * (before - after) / bend, -0.5, 0.5) : 0);
            weight[i] = at / (at + 10);
        }
        // Again and again, each time with less trust in what lies far from the bow of the last time: a finger, a stain, another sheet.
        for (var width = reach; ; width = Math.Max(1, width / 2))
        {
            double n = 1e-3, s1 = 0, s2 = 0, s3 = 0, s4 = 0, s5 = 0, y0 = 0, y1 = 0, y2 = 0;
            for (var i = 0; i < Samples; i++)
            {
                if (weight[i] == 0) continue;
                var s = place[i];
                var q = s * s - 1 / 3d;
                var miss = (off[i] - bow.A - bow.B * s - bow.C * q) / (2 * width);
                if (Math.Abs(miss) >= 1) continue;
                var w = weight[i] * (1 - miss * miss) * (1 - miss * miss);
                (n, s1, s2, s3, s4, s5) = (n + w, s1 + w * s, s2 + w * s * s, s3 + w * q, s4 + w * q * q, s5 + w * s * q);
                (y0, y1, y2) = (y0 + w * off[i], y1 + w * off[i] * s, y2 + w * off[i] * q);
            }
            if (n < 2) return bow with { A = 0, B = 0, C = 0 };
            // The three are nearly independent of each other when the samples are spread evenly, so solving for one after another settles quickly. Bending costs a little.
            var (a, b, c) = (bow.A, bow.B, bow.C);
            for (var turn = 0; turn < 12; turn++)
            {
                a = (y0 - b * s1 - c * s3) / n;
                b = (y1 - a * s1 - c * s5) / (s2 + 0.02 * n);
                c = (y2 - a * s3 - b * s5) / (s4 + 0.02 * n);
            }
            bow = bow with { A = a, B = b, C = c };
            if (width == 1) return bow;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Take(Pixels picture, double x, double y, Span<float> into)
    {
        x = Math.Clamp(x, 0, picture.Width - 1.001);
        y = Math.Clamp(y, 0, picture.Height - 1.001);
        var (left, top) = ((int)x, (int)y);
        var (fx, fy) = ((float)(x - left), (float)(y - top));
        var upper = picture.Rgba.AsSpan((top * picture.Width + left) * 4, 8);
        var lower = picture.Rgba.AsSpan(((top + 1) * picture.Width + left) * 4, 8);
        for (var c = 0; c < 3; c++) into[c] += (upper[c] * (1 - fx) + upper[c + 4] * fx) * (1 - fy) + (lower[c] * (1 - fx) + lower[c + 4] * fx) * fy;
    }
}
