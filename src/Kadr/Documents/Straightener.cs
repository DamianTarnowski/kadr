using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr.Documents;

/// <summary>Lays a sheet seen in perspective flat, with a cubic filter over four by four pixels.</summary>
internal static class Straightener
{
    private const int Longest = 16; // pixels between two exact places
    private const int Places = 128; // between two pixels
    private const int Bits = 14, Kept = 6; // of a weight, and of a value between the two passes

    // For every place the weights of the four pixels around it, two 16-bit numbers in each int.
    private static readonly int[] Pairs = Weights();

    /// <summary>The part of the sheet, given from 0 to 1, at a size not much smaller than it has in the picture.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Pixels Straighten(Pixels picture, Quad quad, Area part, int width, int height, CancellationToken ct)
    {
        var view = new Perspective(quad);
        var rgba = GC.AllocateUninitializedArray<byte>(width * height * 4);
        var result = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        const double One = 1 << 16;
        var length = Step(view, part, width);
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var v = part.Top + (y + 0.5) / height * part.Height;
            var from = view[part.Left + 0.5 / width * part.Width, v];
            for (var x = 0; x < width; x += length)
            {
                // The last place is that of the last pixel. Just beyond the sheet may be where everything runs to infinity.
                var next = Math.Min(x + length, width - 1);
                var to = view[part.Left + (next + 0.5) / width * part.Width, v];
                var each = One / Math.Max(1, next - x);
                // Whole numbers from here on. The middle of the first pixel is at one half.
                long atX = (long)Math.Round((from.X - 0.5) * One) + (1 << 15 - 7), atY = (long)Math.Round((from.Y - 0.5) * One) + (1 << 15 - 7);
                long stepX = (long)Math.Round((to.X - from.X) * each), stepY = (long)Math.Round((to.Y - from.Y) * each);
                from = to;
                var last = Math.Min(x + length, width);
                for (var i = x; i < last; i++, atX += stepX, atY += stepY)
                {
                    int left = (int)(atX >> 16) - 1, top = (int)(atY >> 16) - 1;
                    int px = (int)(atX >> 16 - 7) & Places - 1, py = (int)(atY >> 16 - 7) & Places - 1;
                    result[y * width + i] = left >= 0 && top >= 0 && left + 4 <= picture.Width && top + 4 <= picture.Height
                        ? Mix(picture.Rgba.AsSpan((top * picture.Width + left) * 4), picture.Width * 4, px, py)
                        : AtEdge(picture, left, top, px, py);
                }
            }
        }
        return new(width, height, rgba);
    }

    /// <summary>
    /// How many pixels of a row may lie on a straight and even way without anything being seen of it. For a sheet photographed from above that is as many as there can be,
    /// and hardly any for one seen from its edge. The way is bent the most at one of the ends of a row.
    /// </summary>
    private static int Step(Perspective view, Area part, int width)
    {
        const double Off = 1 / 64d; // of a pixel
        for (var step = Longest; step > 1; step /= 2)
        {
            var good = true;
            var half = Math.Min(step / (double)width, 1) / 2;
            for (var i = 0; i < 10 && good; i++)
            {
                double v = part.Top + i / 2 / 4d * part.Height, u = i % 2 == 0 ? half : 1 - half;
                Spot from = At(u - half), middle = At(u), to = At(u + half);
                good = Math.Abs((from.X + to.X) / 2 - middle.X) + Math.Abs((from.Y + to.Y) / 2 - middle.Y) <= Off;

                Spot At(double place) => view[part.Left + place * part.Width, v];
            }
            if (good) return step;
        }
        return 1;
    }

    /// <summary>Beyond the edge of the picture its last pixels go on, but only for the filter. What lies outside is transparent.</summary>
    private static uint AtEdge(Pixels picture, int left, int top, int px, int py)
    {
        if (left < -2 || top < -2 || left + 2 > picture.Width || top + 2 > picture.Height) return 0;
        Span<uint> block = stackalloc uint[16];
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        for (var i = 0; i < 16; i++) block[i] = pixels[Math.Clamp(top + i / 4, 0, picture.Height - 1) * picture.Width + Math.Clamp(left + i % 4, 0, picture.Width - 1)];
        return Mix(MemoryMarshal.AsBytes(block), 16, px, py);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mix(ReadOnlySpan<byte> from, int stride, int px, int py)
    {
        var a = Vector128.Create(from[..16]);
        var b = Vector128.Create(from.Slice(stride, 16));
        var c = Vector128.Create(from.Slice(stride * 2, 16));
        var d = Vector128.Create(from.Slice(stride * 3, 16));
        // The columns first.
        var (upper, lower) = (Vector128.Create(Pairs[py * 2]).AsInt16(), Vector128.Create(Pairs[py * 2 + 1]).AsInt16());
        var half = Vector128.Create(1 << Bits - Kept - 1);
        var (abLow, abHigh, cdLow, cdHigh) = (Lanes.Low(a, b), Lanes.High(a, b), Lanes.Low(c, d), Lanes.High(c, d));
        var one = Lanes.SumPairs(Vector128.WidenLower(abLow).AsInt16(), upper) + Lanes.SumPairs(Vector128.WidenLower(cdLow).AsInt16(), lower) + half >> Bits - Kept;
        var two = Lanes.SumPairs(Vector128.WidenUpper(abLow).AsInt16(), upper) + Lanes.SumPairs(Vector128.WidenUpper(cdLow).AsInt16(), lower) + half >> Bits - Kept;
        var three = Lanes.SumPairs(Vector128.WidenLower(abHigh).AsInt16(), upper) + Lanes.SumPairs(Vector128.WidenLower(cdHigh).AsInt16(), lower) + half >> Bits - Kept;
        var four = Lanes.SumPairs(Vector128.WidenUpper(abHigh).AsInt16(), upper) + Lanes.SumPairs(Vector128.WidenUpper(cdHigh).AsInt16(), lower) + half >> Bits - Kept;
        // Then the four pixels that are left.
        var (left, right) = (Lanes.Low(Lanes.Pack(one, one), Lanes.Pack(two, two)), Lanes.Low(Lanes.Pack(three, three), Lanes.Pack(four, four)));
        var sum = Lanes.SumPairs(left, Vector128.Create(Pairs[px * 2]).AsInt16()) + Lanes.SumPairs(right, Vector128.Create(Pairs[px * 2 + 1]).AsInt16());
        var words = Lanes.Pack(sum + Vector128.Create(1 << Bits + Kept - 1) >> Bits + Kept, default);
        return Lanes.Pack(words, words).AsUInt32().ToScalar() | 0xFF000000;
    }

    private static int[] Weights()
    {
        var pairs = new int[Places * 2];
        for (var i = 0; i < Places; i++)
        {
            // Catmull-Rom.
            var t = i / (double)Places;
            const double Whole = 1 << Bits;
            var a = (int)Math.Round((((-0.5 * t + 1) * t - 0.5) * t) * Whole);
            var c = (int)Math.Round((((-1.5 * t + 2) * t + 0.5) * t) * Whole);
            var d = (int)Math.Round(((0.5 * t - 0.5) * t * t) * Whole);
            var b = (1 << Bits) - a - c - d;
            (pairs[i * 2], pairs[i * 2 + 1]) = (a & 0xFFFF | b << 16, c & 0xFFFF | d << 16);
        }
        return pairs;
    }
}
