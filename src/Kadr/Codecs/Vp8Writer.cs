using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>
/// Writes lossy WebP pictures: one key frame of VP8 (RFC 6386). Every macroblock is tried in all ways the format has, and the one with the least error for its
/// price in bits wins. The chances of the arithmetic coder are fitted to the picture. Pictures are worked on in whole numbers only, and every processor writes
/// the same file.
/// </summary>
internal sealed class Vp8Writer
{
    private const int Dc = 0, Motion = 1, Up = 2, Across = 3; // the four ways to guess a whole block
    private const int SmallModes = 10;
    private const int Border = 16, Contexts = 9;
    private const int ErrorShift = 14;       // errors are multiplied by this power of two to meet prices, which come in 1/256 bits
    private const int MostModes = 1 << 19;   // bytes of the first part of the file

    private readonly int _wide, _high, _stride, _red;
    private readonly byte[] _luma, _chroma;         // the picture, blue on the left, red on the right
    private readonly byte[] _lumaDone, _chromaDone; // what a decoder will see before it smooths the edges
    private readonly byte[] _modesAbove, _above;
    private readonly Macroblock[] _blocks;
    private readonly byte[] _smallModes;
    private readonly Quantizer _lumaSteps, _averageSteps, _chromaSteps;
    private readonly long _priceSmall, _priceWhole, _priceChroma;
    private readonly Tokens _tokens = new();
    private readonly Prices _prices = new();
    private readonly int _index;
    private readonly bool _mayBeSmall;

    // Work space of one macroblock.
    private readonly byte[] _bestWhole = new byte[256], _bestChroma = new byte[128];
    private readonly short[] _coefficients = new short[4 * 256], _averages = new short[4 * 16], _levels = new short[25 * 16], _bestLevels = new short[25 * 16];
    private readonly byte[] _modesLeft = new byte[4], _left = new byte[Contexts];

    private readonly record struct Macroblock(bool Small, byte Mode, byte Chroma, bool Empty);

    private Vp8Writer(int width, int height, int quality, bool small)
    {
        _mayBeSmall = small;
        (_wide, _high) = (width + 15 >> 4, height + 15 >> 4);
        _stride = _wide * 16 + 2 * Border;
        _red = _wide * 8 + Border / 2;
        // One row above the picture and one column to the left hold what the format says is there.
        (_luma, _lumaDone) = (new byte[_stride * (_high * 16 + 1)], new byte[_stride * (_high * 16 + 1)]);
        (_chroma, _chromaDone) = (new byte[_stride * (_high * 8 + 1)], new byte[_stride * (_high * 8 + 1)]);
        _lumaDone.AsSpan(0, _stride).Fill(127);
        _chromaDone.AsSpan(0, _stride).Fill(127);
        for (var y = 1; y <= _high * 16; y++) _lumaDone[y * _stride + Border - 1] = 129;
        for (var y = 1; y <= _high * 8; y++) _chromaDone[y * _stride + Border / 2 - 1] = _chromaDone[y * _stride + Border / 2 + _red - 1] = 129;
        (_modesAbove, _above) = (new byte[_wide * 4], new byte[_wide * Contexts]);
        (_blocks, _smallModes) = (new Macroblock[_wide * _high], new byte[_wide * _high * 16]);

        _index = Index(quality);
        _lumaSteps = new(Vp8Tables.DcSteps[_index], Vp8Tables.AcSteps[_index]);
        _averageSteps = new(Vp8Tables.DcSteps[_index] * 2, Math.Max(Vp8Tables.AcSteps[_index] * 155 / 100, 8));
        _chromaSteps = new(Math.Min((int)Vp8Tables.DcSteps[_index], 132), Vp8Tables.AcSteps[_index]);
        // What one bit is worth, as an error in squared steps.
        long square = _lumaSteps.Others * _lumaSteps.Others;
        _priceSmall = Price(square, SmallWorth);
        _priceWhole = Price(square, WholeWorth);
        _priceChroma = Price((long)_chromaSteps.Others * _chromaSteps.Others, ChromaWorth);

        static long Price(long square, int worth) => Math.Max(square * worth >> 10 - (ErrorShift - 8), 1);
    }

    private const int SmallWorth = 16, WholeWorth = 16, ChromaWorth = 16; // in 1/1024 of the squared step per bit
    // How many of the ways that look best at first are worked out in full.
    private const int SmallTries = 3, ChromaTries = 2;

    /// <summary>The body of a <c>VP8 </c> chunk. Null when a side, or what has to be said about the blocks, is too long for the format.</summary>
    public static byte[]? Encode(Pixels picture, int quality, CancellationToken ct = default, int mostModes = MostModes)
    {
        if (picture.Width > 16_383 || picture.Height > 16_383) return null;
        var visible = Hide(picture);
        // The part of the file that says how every block was guessed may take half a megabyte. A picture of tens of megapixels at a high quality can need more.
        // Then blocks are guessed only as a whole, which takes a few bits each. The file grows by some percent, but there is one.
        return Write(small: true) ?? Write(small: false);

        byte[]? Write(bool small)
        {
            var writer = new Vp8Writer(visible.Width, visible.Height, quality, small);
            writer.Take(visible);
            for (var row = 0; row < writer._high; row++)
            {
                ct.ThrowIfCancellationRequested();
                writer.Row(row);
            }
            return writer.File(visible.Width, visible.Height, mostModes);
        }
    }

    /// <summary>Quality to the index of the step tables, on the same scale as libwebp.</summary>
    private static int Index(int quality)
    {
        var part = quality / 100.0;
        var even = part < 0.75 ? part * 2 / 3 : 2 * part - 1;
        return Math.Clamp((int)(127 * (1 - Math.Cbrt(even))), 0, 127);
    }

    // ---- The picture as luma and chroma ----

    /// <summary>
    /// Nobody sees the colour of a fully transparent pixel, so it takes one that is cheap to write and does no harm next to visible pixels: the mean of what
    /// is visible in its square of 8×8, or in the nearest square where anything is. Without such pixels the picture itself comes back.
    /// </summary>
    private static Pixels Hide(Pixels picture)
    {
        const int Side = 8;
        var (width, height, rgba) = picture;
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        if (pixels.IndexOfAnyInRange(0u, 0x00FFFFFFu) < 0) return picture;
        pixels = pixels.ToArray();
        var (wide, high) = ((width + Side - 1) / Side, (height + Side - 1) / Side);
        var means = new uint[wide * high]; // with the upper byte set where the colour is known
        var queue = new Queue<int>();
        for (var y = 0; y < height; y += Side)
            for (var x = 0; x < width; x += Side)
            {
                uint red = 0, green = 0, blue = 0, all = 0;
                for (var line = y; line < Math.Min(y + Side, height); line++)
                    foreach (var pixel in pixels[(line * width + x)..(line * width + Math.Min(x + Side, width))])
                    {
                        var alpha = pixel >> 24;
                        (red, green, blue, all) = (red + (pixel & 0xFF) * alpha, green + (pixel >> 8 & 0xFF) * alpha, blue + (pixel >> 16 & 0xFF) * alpha, all + alpha);
                    }
                if (all == 0) continue;
                var square = y / Side * wide + x / Side;
                means[square] = 0xFF000000 | (red + all / 2) / all | (green + all / 2) / all << 8 | (blue + all / 2) / all << 16;
                queue.Enqueue(square);
            }
        while (queue.TryDequeue(out var square))
        {
            var (x, y, mean) = (square % wide, square / wide, means[square]);
            if (x > 0) Spread(square - 1, mean);
            if (x < wide - 1) Spread(square + 1, mean);
            if (y > 0) Spread(square - wide, mean);
            if (y < high - 1) Spread(square + wide, mean);
        }
        for (var i = 0; i < pixels.Length; i++) if (pixels[i] >> 24 == 0) pixels[i] = means[i / width / Side * wide + i % width / Side] & 0x00FFFFFF;
        return new(width, height, MemoryMarshal.AsBytes(pixels).ToArray());

        void Spread(int to, uint mean)
        {
            if (means[to] != 0) return;
            means[to] = mean;
            queue.Enqueue(to);
        }
    }

    private void Take(Pixels picture)
    {
        var (width, height, rgba) = picture;
        for (var y = 0; y < _high * 16; y++)
        {
            var line = _luma.AsSpan((y + 1) * _stride + Border, _wide * 16);
            if (y >= height) { _luma.AsSpan(y * _stride + Border, _wide * 16).CopyTo(line); continue; }
            var from = rgba.AsSpan(y * width * 4, width * 4);
            for (var x = 0; x < width; x++) line[x] = (byte)(16_839 * from[x * 4] + 33_059 * from[x * 4 + 1] + 6_420 * from[x * 4 + 2] + (16 << 16) + (1 << 15) >> 16);
            line[width..].Fill(line[width - 1]);
        }
        var (half, rows) = (width + 1 >> 1, height + 1 >> 1);
        for (var y = 0; y < _high * 8; y++)
        {
            var blue = _chroma.AsSpan((y + 1) * _stride + Border / 2, _wide * 8);
            var red = _chroma.AsSpan((y + 1) * _stride + Border / 2 + _red, _wide * 8);
            if (y >= rows)
            {
                _chroma.AsSpan(y * _stride, _stride).CopyTo(_chroma.AsSpan((y + 1) * _stride));
                continue;
            }
            var upper = rgba.AsSpan(y * 2 * width * 4, width * 4);
            var lower = rgba.AsSpan(Math.Min(y * 2 + 1, height - 1) * width * 4, width * 4);
            for (var x = 0; x < half; x++)
            {
                var (a, b) = (x * 8, Math.Min(x * 2 + 1, width - 1) * 4);
                int r = upper[a] + upper[b] + lower[a] + lower[b], g = upper[a + 1] + upper[b + 1] + lower[a + 1] + lower[b + 1], v = upper[a + 2] + upper[b + 2] + lower[a + 2] + lower[b + 2];
                // A pixel that can hardly be seen must not tint the one beside it.
                var opacity = upper[a + 3] + upper[b + 3] + lower[a + 3] + lower[b + 3];
                if (opacity is > 0 and < 4 * 255) (r, g, v) = (Seen(upper, lower, a, b, opacity), Seen(upper, lower, a + 1, b + 1, opacity), Seen(upper, lower, a + 2, b + 2, opacity));
                blue[x] = (byte)(-9_719 * r - 19_081 * g + 28_800 * v + (128 << 18) + (1 << 17) >> 18);
                red[x] = (byte)(28_800 * r - 24_116 * g - 4_684 * v + (128 << 18) + (1 << 17) >> 18);
            }
            blue[half..].Fill(blue[half - 1]);
            red[half..].Fill(red[half - 1]);
        }

        // Four times the mean of a colour in a square of 2×2, by opacity.
        static int Seen(ReadOnlySpan<byte> upper, ReadOnlySpan<byte> lower, int a, int b, int opacity) =>
            ((upper[a] * upper[a | 3] + upper[b] * upper[b | 3] + lower[a] * lower[a | 3] + lower[b] * lower[b | 3]) * 4 + opacity / 2) / opacity;
    }

    // ---- Choices ----

    private void Row(int row)
    {
        _modesLeft.AsSpan().Clear();
        _left.AsSpan().Clear();
        for (var x = 0; x < _wide; x++)
        {
            Block(x, row);
            if (_tokens.Grown(_wide * _high)) _prices.Follow(_tokens);
        }
        // Beyond the right edge the last pixel goes on.
        var end = (row * 16 + 16) * _stride + Border + _wide * 16;
        _lumaDone.AsSpan(end, 4).Fill(_lumaDone[end - 1]);
    }

    private void Block(int x, int row)
    {
        var at = (row * 16 + 1) * _stride + Border + x * 16;
        var number = row * _wide + x;
        var above = _above.AsSpan(x * Contexts, Contexts);
        var (mode, whole) = Whole(at, row > 0, x > 0, above);
        var small = _mayBeSmall && Small(at, x, above, _smallModes.AsSpan(number * 16, 16), whole);
        Span<short> levels = _levels;
        if (!small)
        {
            for (var y = 0; y < 16; y++) _bestWhole.AsSpan(y * 16, 16).CopyTo(_lumaDone.AsSpan(at + y * _stride));
            _bestLevels.AsSpan(0, 17 * 16).CopyTo(levels);
            _modesAbove.AsSpan(x * 4, 4).Fill((byte)mode);
            _modesLeft.AsSpan().Fill((byte)mode);
        }
        else
            for (var i = 0; i < 4; i++) (_modesAbove[x * 4 + i], _modesLeft[i]) = (_smallModes[number * 16 + 12 + i], _smallModes[number * 16 + i * 4 + 3]);
        var chroma = Chroma((row * 8 + 1) * _stride + Border / 2 + x * 8, row > 0, x > 0, above);

        var empty = !levels.ContainsAnyExcept((short)0);
        _blocks[number] = new(small, (byte)mode, (byte)chroma, empty);
        if (empty)
        {
            above[..(small ? 8 : 9)].Clear();
            _left.AsSpan(0, small ? 8 : 9).Clear();
            return;
        }
        var (type, first) = (3, 0);
        if (!small)
        {
            above[8] = _left[8] = _tokens.Add(1, above[8] + _left[8], 0, levels.Slice(16 * 16, 16));
            (type, first) = (0, 1);
        }
        for (var i = 0; i < 24; i++)
        {
            if (i == 16) (type, first) = (2, 0);
            var (column, line) = Place(i);
            above[column] = _left[line] = _tokens.Add(type, above[column] + _left[line], first, levels.Slice((i < 16 ? i : i + 1) * 16, 16));
        }
    }

    // Where the context of a block is kept. Luma has four blocks in a row, each chroma two.
    private static (int Column, int Line) Place(int i) => i < 16 ? (i & 3, i >> 2) : (4 + (i - 16 >> 2) * 2 + (i & 1), 4 + (i - 16 >> 2) * 2 + (i >> 1 & 1));

    /// <summary>The best way to guess all of the luma at once. Its pixels and levels are left in the work space.</summary>
    private (int Mode, long Cost) Whole(int at, bool hasAbove, bool hasLeft, ReadOnlySpan<byte> above)
    {
        ReadOnlySpan<int> modePrices = [Bool.One(145) + Bool.Zero(156) + Bool.Zero(163), Bool.One(145) + Bool.One(156) + Bool.One(128), Bool.One(145) + Bool.Zero(156) + Bool.One(163), Bool.One(145) + Bool.One(156) + Bool.Zero(128)];
        Span<long> guesses = [long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue];
        for (var mode = 0; mode < 4; mode++)
        {
            if (mode == Motion && !(hasAbove && hasLeft) || mode == Up && !hasAbove || mode == Across && !hasLeft) continue;
            Vp8.PredictWhole(_lumaDone, at, _stride, 16, mode, hasAbove, hasLeft);
            var guess = modePrices[mode] * _priceWhole;
            for (var i = 0; i < 16; i++)
            {
                var block = _coefficients.AsSpan(mode * 256 + i * 16, 16);
                Forward(_luma, _lumaDone, at + Offset(i), _stride, block);
                (_averages[mode * 16 + i], block[0]) = (block[0], 0);
                guess += Guess(block, _lumaSteps, _priceWhole);
            }
            guesses[mode] = guess;
        }
        var best = Least(guesses);
        var cost = modePrices[best] * _priceWhole;
        Span<short> averages = stackalloc short[16], spread = stackalloc short[256];
        Gather(_averages.AsSpan(best * 16, 16), averages);
        if (Best(averages, 1, above[8] + _left[8], 0, _averageSteps, _priceWhole, 4, _bestLevels.AsSpan(256, 16), averages, ref cost) > 0) Vp8.SpreadAverages(averages, spread);
        Vp8.PredictWhole(_lumaDone, at, _stride, 16, best, hasAbove, hasLeft);
        Span<byte> tops = stackalloc byte[4], lefts = stackalloc byte[4];
        above[..4].CopyTo(tops);
        _left.AsSpan(0, 4).CopyTo(lefts);
        for (var i = 0; i < 16; i++)
        {
            var block = spread.Slice(i * 16, 16);
            var average = block[0];
            var used = Best(_coefficients.AsSpan(best * 256 + i * 16, 16), 0, tops[i & 3] + lefts[i >> 2], 1, _lumaSteps, _priceWhole, 2, _bestLevels.AsSpan(i * 16, 16), block, ref cost);
            block[0] = average;
            tops[i & 3] = lefts[i >> 2] = used > 1 ? (byte)1 : (byte)0;
            if (used > 1 || average != 0) Vp8.Correct(block, used > 1 ? 2 : 1, _lumaDone, at + Offset(i), _stride);
        }
        for (var y = 0; y < 16; y++) _lumaDone.AsSpan(at + y * _stride, 16).CopyTo(_bestWhole.AsSpan(y * 16));
        return (best, cost);
    }

    private static int Least(ReadOnlySpan<long> values)
    {
        var least = 0;
        for (var i = 1; i < values.Length; i++) if (values[i] < values[least]) least = i;
        return least;
    }

    /// <summary>
    /// About what a block will cost: small coefficients as the error they leave, larger ones as an error of about half a step and as bits that grow with them.
    /// </summary>
    private static long Guess(ReadOnlySpan<short> coefficients, Quantizer steps, long price)
    {
        const int Cap = 28, Slope = 600; // in 1/64 of a step, and in 1/256 bits for every step
        var (a, b) = (Vector128.Abs(Vector128.Create(coefficients[..8])), Vector128.Abs(Vector128.Create(coefficients[8..16])));
        var most = Vector128.Create((short)(steps.Others * Cap >> 6));
        var (lowA, lowB) = (Vector128.Min(a, most), Vector128.Min(b, most));
        var error = Vector128.Sum(Lanes.SumPairs(lowA, lowA) + Lanes.SumPairs(lowB, lowB));
        var size = Vector128.Sum(Lanes.SumPairs(a, Vector128<short>.One) + Lanes.SumPairs(b, Vector128<short>.One));
        return ((long)error << ErrorShift - 2) + (long)size * Slope / steps.Others * price;
    }

    private int Offset(int i) => (i >> 2) * 4 * _stride + (i & 3) * 4;

    /// <summary>Guesses the luma in 16 small blocks. False as soon as that costs more than <paramref name="most"/>.</summary>
    private bool Small(int at, int x, ReadOnlySpan<byte> above, Span<byte> modes, long most)
    {
        Span<byte> done = _lumaDone;
        // Blocks at the right edge look at the pixels above the next macroblock, also in the lower rows.
        var corner = done.Slice(at - _stride + 16, 4);
        for (var y = 3; y < 12; y += 4) corner.CopyTo(done[(at + y * _stride + 16)..]);
        Span<byte> tops = stackalloc byte[4], lefts = stackalloc byte[4], modeTops = stackalloc byte[4], modeLefts = stackalloc byte[4];
        above[..4].CopyTo(tops);
        _left.AsSpan(0, 4).CopyTo(lefts);
        _modesAbove.AsSpan(x * 4, 4).CopyTo(modeTops);
        _modesLeft.CopyTo(modeLefts);
        Span<short> all = stackalloc short[SmallModes * 16], levels = stackalloc short[16], back = stackalloc short[16], bestBack = stackalloc short[16];
        Span<long> guesses = stackalloc long[SmallModes];
        var total = Bool.Zero(145) * _priceSmall;
        for (var i = 0; i < 16; i++)
        {
            var place = at + Offset(i);
            var context = tops[i & 3] + lefts[i >> 2];
            var prices = _prices.Modes.AsSpan((modeTops[i & 3] * SmallModes + modeLefts[i >> 2]) * SmallModes, SmallModes);
            for (var mode = 0; mode < SmallModes; mode++)
            {
                var some = all.Slice(mode * 16, 16);
                Vp8.PredictSmall(done, place, _stride, mode);
                Forward(_luma, done, place, _stride, some);
                guesses[mode] = Guess(some, _lumaSteps, _priceSmall) + prices[mode] * _priceSmall;
            }
            var (best, least, bestUsed) = (0, long.MaxValue, 0);
            for (var tries = 0; tries < SmallTries; tries++)
            {
                var mode = Least(guesses);
                guesses[mode] = long.MaxValue;
                var cost = prices[mode] * _priceSmall;
                var used = Best(all.Slice(mode * 16, 16), 3, context, 0, _lumaSteps, _priceSmall, 2, levels, back, ref cost);
                if (cost >= least) continue;
                (best, least, bestUsed) = (mode, cost, used);
                levels.CopyTo(_levels.AsSpan(i * 16));
                back.CopyTo(bestBack);
            }
            total += least;
            if (total >= most) return false;
            Vp8.PredictSmall(done, place, _stride, best);
            if (bestUsed > 0) Vp8.Correct(bestBack, bestUsed > 1 ? 2 : 1, done, place, _stride);
            modes[i] = modeTops[i & 3] = modeLefts[i >> 2] = (byte)best;
            tops[i & 3] = lefts[i >> 2] = bestUsed > 0 ? (byte)1 : (byte)0;
        }
        _levels.AsSpan(256, 16).Clear();
        return true;
    }

    private int Chroma(int at, bool hasAbove, bool hasLeft, ReadOnlySpan<byte> above)
    {
        ReadOnlySpan<int> modePrices = [Bool.Zero(142), Bool.One(142) + Bool.One(114) + Bool.One(183), Bool.One(142) + Bool.Zero(114), Bool.One(142) + Bool.One(114) + Bool.Zero(183)];
        Span<long> guesses = [long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue];
        for (var mode = 0; mode < 4; mode++)
        {
            if (mode == Motion && !(hasAbove && hasLeft) || mode == Up && !hasAbove || mode == Across && !hasLeft) continue;
            var guess = modePrices[mode] * _priceChroma;
            for (var plane = 0; plane < 2; plane++)
            {
                Vp8.PredictWhole(_chromaDone, at + plane * _red, _stride, 8, mode, hasAbove, hasLeft);
                for (var i = 0; i < 4; i++)
                {
                    var block = _coefficients.AsSpan(mode * 128 + (plane * 4 + i) * 16, 16);
                    Forward(_chroma, _chromaDone, at + plane * _red + (i >> 1) * 4 * _stride + (i & 1) * 4, _stride, block);
                    guess += Guess(block, _chromaSteps, _priceChroma);
                }
            }
            guesses[mode] = guess;
        }
        var (best, least) = (0, long.MaxValue);
        Span<byte> tops = stackalloc byte[4], lefts = stackalloc byte[4], used = stackalloc byte[8], bestUsed = stackalloc byte[8];
        Span<short> levels = stackalloc short[8 * 16], back = stackalloc short[8 * 16], bestBack = stackalloc short[8 * 16];
        for (var tries = 0; tries < ChromaTries; tries++)
        {
            var mode = Least(guesses);
            if (guesses[mode] == long.MaxValue) break;
            guesses[mode] = long.MaxValue;
            above.Slice(4, 4).CopyTo(tops);
            _left.AsSpan(4, 4).CopyTo(lefts);
            var cost = modePrices[mode] * _priceChroma;
            for (var i = 0; i < 8; i++)
            {
                ref var top = ref tops[(i >> 2) * 2 + (i & 1)];
                ref var left = ref lefts[(i >> 2) * 2 + (i >> 1 & 1)];
                used[i] = (byte)Best(_coefficients.AsSpan(mode * 128 + i * 16, 16), 2, top + left, 0, _chromaSteps, _priceChroma, 2, levels.Slice(i * 16, 16), back.Slice(i * 16, 16), ref cost);
                top = left = used[i] > 0 ? (byte)1 : (byte)0;
            }
            if (cost >= least) continue;
            (best, least) = (mode, cost);
            levels.CopyTo(_levels.AsSpan(17 * 16));
            back.CopyTo(bestBack);
            used.CopyTo(bestUsed);
        }
        for (var i = 0; i < 8; i++)
        {
            if ((i & 3) == 0) Vp8.PredictWhole(_chromaDone, at + (i >> 2) * _red, _stride, 8, best, hasAbove, hasLeft);
            if (bestUsed[i] > 0) Vp8.Correct(bestBack.Slice(i * 16, 16), bestUsed[i] > 1 ? 2 : 1, _chromaDone, at + (i >> 2) * _red + (i >> 1 & 1) * 4 * _stride + (i & 1) * 4, _stride);
        }
        return best;
    }

    // ---- Transforms ----

    /// <summary>The DCT of what the guess missed in one block of 4×4 pixels, scaled as the inverse one expects it: a difference of 1 everywhere gives 8.</summary>
    private static void Forward(ReadOnlySpan<byte> picture, ReadOnlySpan<byte> guess, int at, int stride, Span<short> into)
    {
        var (r01, r23) = (Rows(picture, at, stride) - Rows(guess, at, stride), Rows(picture, at + 2 * stride, stride) - Rows(guess, at + 2 * stride, stride));
        (r01, r23) = Half(r01, r23, 3, 0, 9);
        (r01, r23) = Turn(r01, r23);
        (r01, r23) = Half(r01, r23, 0, 4, 16);
        (r01, r23) = Turn(r01, r23);
        r01.CopyTo(into);
        r23.CopyTo(into[8..]);

        static Vector128<short> Rows(ReadOnlySpan<byte> from, int at, int stride) =>
            Vector128.WidenLower(Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(from[at..]), BinaryPrimitives.ReadUInt32LittleEndian(from[(at + stride)..]), 0, 0).AsByte()).AsInt16();

        // One direction, on four columns at once.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector128<short>, Vector128<short>) Half(Vector128<short> r01, Vector128<short> r23, int up, int down, int shift)
        {
            var r32 = Vector128.Shuffle(r23.AsInt64(), Vector128.Create(1L, 0L)).AsInt16();
            var (sum, apart) = (r01 + r32, r01 - r32); // rows 0 + 3 and 1 + 2, rows 0 - 3 and 1 - 2
            var (a, b) = (Lanes.Low(sum.AsInt64(), sum.AsInt64()).AsInt16(), Lanes.High(sum.AsInt64(), sum.AsInt64()).AsInt16());
            var sign = Vector128.Create(0, 0, 0, 0, -1, -1, -1, -1);
            var even = (a + ((b ^ sign) - sign) << up) + Vector128.Create((short)(1 << down >> 1)) >> down; // rows 0 and 2
            // √2·cos(π/8) and √2·sin(π/8), times 4096.
            var pairs = Lanes.Low(apart, Vector128.Shuffle(apart.AsInt64(), Vector128.Create(1L, 0L)).AsInt16());
            var half = Vector128.Create(1 << shift - 1);
            var one = Lanes.SumPairs(pairs, Vector128.Create(5352 | 2217 << 16).AsInt16()) + half >> shift;
            var three = Lanes.SumPairs(pairs, Vector128.Create(2217 | -5352 << 16).AsInt16()) + half >> shift;
            var odd = Vector128.Narrow(one, three);
            return (Lanes.Low(even.AsInt64(), odd.AsInt64()).AsInt16(), Lanes.High(even.AsInt64(), odd.AsInt64()).AsInt16());
        }

        static (Vector128<short>, Vector128<short>) Turn(Vector128<short> r01, Vector128<short> r23)
        {
            var (a, b) = (Lanes.Low(r01, r23), Lanes.High(r01, r23));
            return (Lanes.Low(a, b), Lanes.High(a, b));
        }
    }

    /// <summary>The Walsh-Hadamard transform of the averages of the sixteen luma blocks.</summary>
    private static void Gather(ReadOnlySpan<short> averages, Span<short> into)
    {
        Span<int> middle = stackalloc int[16];
        for (var i = 0; i < 4; i++)
        {
            var (a, b, c, d) = (averages[i], averages[4 + i], averages[8 + i], averages[12 + i]);
            (middle[i], middle[4 + i], middle[8 + i], middle[12 + i]) = (a + b + c + d, a + b - c - d, a - b - c + d, a - b + c - d);
        }
        for (var i = 0; i < 16; i += 4)
        {
            var (a, b, c, d) = (middle[i], middle[i + 1], middle[i + 2], middle[i + 3]);
            (into[i], into[i + 1], into[i + 2], into[i + 3]) = ((short)(a + b + c + d + 1 >> 1), (short)(a + b - c - d + 1 >> 1), (short)(a - b - c + d + 1 >> 1), (short)(a - b + c - d + 1 >> 1));
        }
    }

    // ---- Quantisation ----

    /// <summary>The two steps of a kind of coefficients, and 2³² divided by them.</summary>
    private readonly struct Quantizer(int first, int others)
    {
        public readonly int First = first, Others = others;
        public readonly ulong PerFirst = (1ul << 32) / (uint)first + 1, PerOthers = (1ul << 32) / (uint)others + 1;
    }

    /// <summary>
    /// The levels with the least error for their price. Where a coefficient lies between two levels, both may be right, and as the price depends on the level
    /// before, the best way through all of them is searched. Levels come in the order of the file, and in back is what a decoder makes of them. Returns the
    /// place after the last one that is not zero, and adds error and price. Squared errors of coefficients are larger than those of pixels by the power of
    /// two in scale.
    /// </summary>
    private int Best(ReadOnlySpan<short> coefficients, int type, int context, int first, in Quantizer steps, long price, int scale, Span<short> levels, Span<short> back, ref long cost)
    {
        var (upper, lower) = (Vector128.Create(coefficients[..8]), Vector128.Create(coefficients[8..16]));
        var shift = ErrorShift - scale;
        // The error when everything is left out. What is found below is always counted from there.
        var nothing = (long)Vector128.Sum(Lanes.SumPairs(upper, upper) + Lanes.SumPairs(lower, lower)) << shift;
        Vector128<short>.Zero.CopyTo(levels);
        Vector128<short>.Zero.CopyTo(levels[8..]);
        var rows = Rows;
        var base0 = type * 24;
        var row = base0 + rows[first] + context;
        var bestCost = _prices.End(row) * price;
        // Nothing below half a step is worth writing, and where the first step is the smaller one it is looked at alone.
        var half = Vector128.Create((short)(steps.Others >> 1));
        if (!Vector128.GreaterThanAny(Vector128.Abs(upper), half) && !Vector128.GreaterThanAny(Vector128.Abs(lower), half) && Math.Abs((int)coefficients[0]) * 2 <= steps.First)
        {
            Vector128<short>.Zero.CopyTo(back);
            Vector128<short>.Zero.CopyTo(back[8..]);
            cost += nothing + bestCost;
            return first;
        }
        Span<short> values = stackalloc short[16];
        upper.CopyTo(values);
        lower.CopyTo(values[8..]);
        Vector128<short>.Zero.CopyTo(back);
        Vector128<short>.Zero.CopyTo(back[8..]);
        ReadOnlySpan<byte> order = Vp8.ZigZag;
        ReadOnlySpan<ushort> prices = _prices.Levels;
        var last = 15;
        while (last > first && Math.Abs((int)values[order[last]]) * 2 <= steps.Others) last--;

        // After each coefficient there are one or two ways that may still be the best: over the lower level and over the upper one.
        Span<short> chosen = stackalloc short[32];
        Span<byte> from = stackalloc byte[32];
        var (costA, costB, rowA, rowB, two) = (context == 0 ? _prices.Goes(row) * price : 0, 0L, row, 0, false);
        var (bestEnd, bestWay) = (first - 1, 0);
        for (var n = first; n <= last; n++)
        {
            var size = Math.Abs((int)values[order[n]]);
            var (step, per) = n == 0 ? (steps.First, steps.PerFirst) : (steps.Others, steps.PerOthers);
            var low = Math.Min((int)((ulong)size * per >> 32), 2046);
            var rest = size - low * step;
            // Up to half a step the lower level is always better. Far above it the upper one is, the sooner the larger the levels are.
            var (one, other) = rest * 2 <= step ? (low, -1) : rest * 16 > step * (low == 0 ? OneForSure : MoreForSure) ? (low + 1, -1) : (low, low + 1);
            var next = n < 15 ? base0 + rows[n + 1] : -1;
            var (a, wayA) = Add(prices, one, costA, costB, rowA, rowB, two, size, step, price, shift);
            (chosen[n * 2], from[n * 2]) = ((short)one, (byte)wayA);
            var nextA = next + Math.Min(one, 2);
            if (one > 0)
            {
                var end = next < 0 ? a : a + _prices.End(nextA) * price;
                if (end < bestCost) (bestCost, bestEnd, bestWay) = (end, n, 0);
            }
            if (other < 0) { (costA, rowA, two) = (a, nextA, false); continue; }
            var (b, wayB) = Add(prices, other, costA, costB, rowA, rowB, two, size, step, price, shift);
            (chosen[n * 2 + 1], from[n * 2 + 1]) = ((short)other, (byte)wayB);
            rowB = next + Math.Min(other, 2);
            var endB = next < 0 ? b : b + _prices.End(rowB) * price;
            if (endB < bestCost) (bestCost, bestEnd, bestWay) = (endB, n, 1);
            (costA, costB, rowA, two) = (a, b, nextA, true);
        }
        cost += nothing + bestCost;
        for (int n = bestEnd, way = bestWay; n >= first; way = from[n * 2 + way], n--)
        {
            int raster = order[n], level = chosen[n * 2 + way];
            if (level == 0) continue;
            if (values[raster] < 0) level = -level;
            levels[n] = (short)level;
            back[raster] = (short)(level * (n == 0 ? steps.First : steps.Others));
        }
        return bestEnd < first ? first : bestEnd + 1;
    }

    private const int OneForSure = 15, MoreForSure = 11; // in 1/16 of a step

    // The rows of prices for the sixteen places, before the type and the context.
    private static ReadOnlySpan<byte> Rows => [0, 3, 6, 9, 18, 12, 15, 18, 18, 18, 18, 18, 18, 18, 18, 21];

    // One more level on the cheaper of the ways so far.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (long Cost, int Way) Add(ReadOnlySpan<ushort> prices, int level, long costA, long costB, int rowA, int rowB, bool two, int size, int step, long price, int shift)
    {
        var cost = costA + Prices.Level(prices, rowA, level) * price;
        var way = 0;
        if (two)
        {
            var b = costB + Prices.Level(prices, rowB, level) * price;
            way = b < cost ? 1 : 0;
            cost = Math.Min(cost, b);
        }
        if (level == 0) return (cost, way);
        long miss = size - level * step;
        return (cost + (miss * miss - (long)size * size << shift), way);
    }

    // ---- The file ----

    private byte[]? File(int width, int height, int mostModes)
    {
        var chances = _tokens.Fit(out var updates);
        var header = new Bool(_blocks.Length * 4);
        header.Bits(0, 2);                 // colours as usual, and the decoder has to clamp them
        header.Bit(128, false);            // no segments
        header.Bit(128, false);            // the better of the two filters for edges
        header.Bits(Smoothing(_index), 6);
        header.Bits(0, 3);
        header.Bit(128, false);            // the same smoothing for all blocks
        header.Bits(0, 2);                 // one part with coefficients
        header.Bits(_index, 7);
        for (var i = 0; i < 5; i++) header.Bit(128, false); // no steps of their own for the kinds of coefficients
        header.Bit(128, false);
        for (var i = 0; i < chances.Length; i++)
        {
            header.Bit(Vp8Tables.CoefficientUpdates[i], updates[i]);
            if (updates[i]) header.Bits(chances[i], 8);
        }
        var empty = _blocks.Count(b => b.Empty);
        var skip = Math.Clamp((int)(255L * (_blocks.Length - empty) / _blocks.Length), 1, 255);
        header.Bit(128, empty > 0);
        if (empty > 0) header.Bits(skip, 8);

        var above = new byte[_wide * 4];
        Span<byte> left = stackalloc byte[4];
        for (var i = 0; i < _blocks.Length; i++)
        {
            var x = i % _wide;
            if (x == 0) left.Clear();
            var block = _blocks[i];
            if (empty > 0) header.Bit(skip, block.Empty);
            header.Bit(145, !block.Small);
            if (block.Small)
                for (var k = 0; k < 16; k++)
                {
                    ref var top = ref above[x * 4 + (k & 3)];
                    var mode = _smallModes[i * 16 + k];
                    header.SmallMode(Vp8Tables.SmallModes.Slice(top * 90 + left[k >> 2] * 9, 9), mode);
                    top = left[k >> 2] = mode;
                }
            else
            {
                var far = block.Mode is Motion or Across;
                header.Bit(156, far);
                header.Bit(far ? 128 : 163, block.Mode is Motion or Up);
                above.AsSpan(x * 4, 4).Fill(block.Mode);
                left.Fill(block.Mode);
            }
            header.Bit(142, block.Chroma != Dc);
            if (block.Chroma == Dc) continue;
            header.Bit(114, block.Chroma != Up);
            if (block.Chroma != Up) header.Bit(183, block.Chroma == Motion);
        }
        // libwebp, when it gets a file piece by piece, refuses a first part of which nothing is left once the header has been read. One byte more is always enough.
        var first = header.End(spare: 1);
        if (first.Length >= mostModes) return null;
        var second = _tokens.Write(chances);

        var file = new byte[10 + first.Length + second.Length];
        var tag = 1 << 4 | first.Length << 5; // a key frame, meant to be shown
        (file[0], file[1], file[2]) = ((byte)tag, (byte)(tag >> 8), (byte)(tag >> 16));
        (file[3], file[4], file[5]) = (0x9D, 0x01, 0x2A);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(6), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), (ushort)height);
        first.CopyTo(file.AsSpan(10));
        second.CopyTo(file.AsSpan(10 + first.Length));
        return file;
    }

    /// <summary>How strongly a decoder smooths the edges of blocks.</summary>
    private static int Smoothing(int index) => Math.Min(Vp8Tables.AcSteps[index] * SmoothingPart / 64, 63);

    private const int SmoothingPart = 16;

    // ---- Coefficients as decisions of the arithmetic coder ----

    /// <summary>Every decision in the order of the file, with its place in the table of chances, so that the chances can be fitted before anything is written.</summary>
    private sealed class Tokens
    {
        private const int Yes = 1 << 15, Fixed = 1 << 14;

        private readonly int[] _no = new int[Chances], _yes = new int[Chances];
        // In pages, so that nothing is copied when more comes in. A large photo makes over a hundred million decisions.
        private const int Page = 1 << 16;
        private readonly List<ushort[]> _full = [];
        private readonly List<int> _lengths = [];
        private ushort[] _page = new ushort[Page];
        private int _count, _blocks, _next = 64;

        public const int Chances = 4 * 8 * 3 * 11;

        /// <summary>Whether so much has come in that the prices should be looked at again. Asked once for every macroblock.</summary>
        public bool Grown(int blocks)
        {
            if (++_blocks < _next) return false;
            _next += Math.Clamp(_blocks, 64, Math.Max(blocks / 8, 64));
            return true;
        }

        /// <summary>One block of levels. Returns 1 when there is anything in it, which is the context for its neighbours.</summary>
        public byte Add(int type, int context, int first, ReadOnlySpan<short> levels)
        {
            if (Page - _count < 16 * 24)
            {
                _full.Add(_page);
                _lengths.Add(_count);
                (_page, _count) = (new ushort[Page], 0);
            }
            ReadOnlySpan<byte> bands = Vp8.Bands;
            var end = levels.LastIndexOfAnyExcept((short)0) + 1;
            var start = type * 264;
            var n = first;
            var p = start + bands[n] + context * 11;
            if (!Token(p, end > first)) return 0;
            while (true)
            {
                int level = levels[n++], size = Math.Abs(level);
                if (!Token(p + 1, size != 0)) { p = start + bands[n]; continue; }
                if (!Token(p + 2, size > 1)) p = start + bands[n] + 11;
                else
                {
                    if (!Token(p + 3, size > 4)) { if (Token(p + 4, size != 2)) Token(p + 5, size == 4); }
                    else if (!Token(p + 6, size > 10))
                    {
                        if (!Token(p + 7, size > 6)) Raw(159, size == 6);
                        else
                        {
                            Raw(165, size >= 9);
                            Raw(145, (size & 1) == 0);
                        }
                    }
                    else
                    {
                        var kind = size < 19 ? 0 : size < 35 ? 1 : size < 67 ? 2 : 3;
                        Token(p + 8, kind > 1);
                        Token(p + 9 + (kind >> 1), (kind & 1) != 0);
                        var digits = Vp8.Digits(kind);
                        var rest = size - 3 - (8 << kind);
                        for (var i = 0; i < digits.Length; i++) Raw(digits[i], (rest >> digits.Length - 1 - i & 1) != 0);
                    }
                    p = start + bands[n] + 22;
                }
                Raw(128, level < 0);
                if (n == 16 || !Token(p, n < end)) return 1;
            }
        }

        private bool Token(int place, bool yes)
        {
            (yes ? _yes : _no)[place]++;
            _page[_count++] = (ushort)(place | (yes ? Yes : 0));
            return yes;
        }

        private void Raw(int chance, bool yes) => _page[_count++] = (ushort)(Fixed | chance | (yes ? Yes : 0));

        /// <summary>The chances that make the file smallest, together with what it costs to announce them.</summary>
        public byte[] Fit(out bool[] updates)
        {
            var chances = Vp8Tables.Coefficients.ToArray();
            updates = new bool[Chances];
            for (var i = 0; i < Chances; i++)
            {
                long no = _no[i], yes = _yes[i];
                if (no + yes == 0) continue;
                var fitted = Fitted(no, yes);
                var announce = Vp8Tables.CoefficientUpdates[i];
                var stay = no * Bool.Zero(chances[i]) + yes * Bool.One(chances[i]) + Bool.Zero(announce);
                var change = no * Bool.Zero(fitted) + yes * Bool.One(fitted) + Bool.One(announce) + 8 * 256;
                if (change < stay) (chances[i], updates[i]) = (fitted, true);
            }
            return chances;
        }

        private static byte Fitted(long no, long yes) => (byte)Math.Clamp((no * 256 + (no + yes >> 1)) / (no + yes), 1, 255);

        /// <summary>The chances so far, held back by the usual ones while there is little to go by.</summary>
        public byte[] SoFar()
        {
            const int Held = 16;
            var chances = Vp8Tables.Coefficients.ToArray();
            for (var i = 0; i < Chances; i++) chances[i] = Fitted(_no[i] * 256L + Held * chances[i], _yes[i] * 256L + Held * (256 - chances[i]));
            return chances;
        }

        public byte[] Write(ReadOnlySpan<byte> chances)
        {
            var file = new Bool((int)((_full.Count * (long)Page + _count) / 6) + 64);
            for (var i = 0; i <= _full.Count; i++)
                foreach (var token in i < _full.Count ? _full[i].AsSpan(0, _lengths[i]) : _page.AsSpan(0, _count))
                    file.Bit((token & Fixed) != 0 ? token & 0xFF : chances[token & 0x7FF], (token & Yes) != 0);
            return file.End().ToArray();
        }
    }

    /// <summary>What everything costs at the current chances, in 1/256 bits.</summary>
    private sealed class Prices
    {
        private const int Known = 68; // from 67 on only the extra bits differ
        private static readonly ushort[] Extra = BuildExtra();
        private static readonly ushort[] ModePrices = BuildModes();

        private readonly ushort[] _levels = new ushort[4 * 8 * 3 * Known], _end = new ushort[4 * 8 * 3], _goes = new ushort[4 * 8 * 3];

        public Prices() => Set(Vp8Tables.Coefficients);

        public ReadOnlySpan<ushort> Levels => _levels;

        /// <summary>Small modes: mode above, mode to the left, mode.</summary>
        public ushort[] Modes => ModePrices;

        public void Follow(Tokens tokens) => Set(tokens.SoFar());

        // The rows of a type lie band after band, three contexts each.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Row(int type, int place, int context) => type * 24 + Vp8.Bands[place] / 11 + context;

        /// <summary>One level. After a level that is not zero this includes the decision to go on.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Level(ReadOnlySpan<ushort> prices, int row, int level) => prices[row * Known + Math.Min(level, Known - 1)] + Extra[level];

        public int End(int row) => _end[row];

        public int Goes(int row) => _goes[row];

        private void Set(ReadOnlySpan<byte> chances)
        {
            for (var row = 0; row < _end.Length; row++)
            {
                var p = chances.Slice(row * 11, 11);
                (_end[row], _goes[row]) = ((ushort)Bool.Zero(p[0]), (ushort)Bool.One(p[0]));
                var into = _levels.AsSpan(row * Known, Known);
                var on = row % 3 > 0 ? Bool.One(p[0]) : 0;
                into[0] = (ushort)(on + Bool.Zero(p[1]));
                into[1] = (ushort)(on + Bool.One(p[1]) + Bool.Zero(p[2]));
                on += Bool.One(p[1]) + Bool.One(p[2]);
                into[2] = (ushort)(on + Bool.Zero(p[3]) + Bool.Zero(p[4]));
                into[3] = (ushort)(on + Bool.Zero(p[3]) + Bool.One(p[4]) + Bool.Zero(p[5]));
                into[4] = (ushort)(on + Bool.Zero(p[3]) + Bool.One(p[4]) + Bool.One(p[5]));
                on += Bool.One(p[3]);
                into[5..7].Fill((ushort)(on + Bool.Zero(p[6]) + Bool.Zero(p[7])));
                into[7..11].Fill((ushort)(on + Bool.Zero(p[6]) + Bool.One(p[7])));
                on += Bool.One(p[6]);
                into[11..19].Fill((ushort)(on + Bool.Zero(p[8]) + Bool.Zero(p[9])));
                into[19..35].Fill((ushort)(on + Bool.Zero(p[8]) + Bool.One(p[9])));
                into[35..67].Fill((ushort)(on + Bool.One(p[8]) + Bool.Zero(p[10])));
                into[67] = (ushort)(on + Bool.One(p[8]) + Bool.One(p[10]));
            }
        }

        private static ushort[] BuildExtra()
        {
            var extra = new ushort[2048];
            for (var level = 1; level < extra.Length; level++)
            {
                var bits = 256; // the sign
                if (level is 5 or 6) bits += Bool.Price(159, level == 6);
                else if (level is >= 7 and <= 10) bits += Bool.Price(165, level >= 9) + Bool.Price(145, (level & 1) == 0);
                else if (level > 10)
                {
                    var kind = level < 19 ? 0 : level < 35 ? 1 : level < 67 ? 2 : 3;
                    var digits = Vp8.Digits(kind);
                    var rest = level - 3 - (8 << kind);
                    for (var i = 0; i < digits.Length; i++) bits += Bool.Price(digits[i], (rest >> digits.Length - 1 - i & 1) != 0);
                }
                extra[level] = (ushort)bits;
            }
            return extra;
        }

        private static ushort[] BuildModes()
        {
            var prices = new ushort[SmallModes * SmallModes * SmallModes];
            for (var i = 0; i < prices.Length; i++) prices[i] = (ushort)Bool.SmallModePrice(Vp8Tables.SmallModes.Slice(i / 100 * 90 + i / 10 % 10 * 9, 9), i % 10);
            return prices;
        }
    }

    /// <summary>The arithmetic coder of VP8.</summary>
    private sealed class Bool(int room)
    {
        private static readonly ushort[] Table = [0, .. Enumerable.Range(1, 256).Select(i => (ushort)Math.Round(256 * Math.Log2(256.0 / i)))];

        private byte[] _bytes = new byte[Math.Max(room, 64)];
        private int _length, _waiting; // bits behind the first eight
        private ulong _low;
        private uint _range = 255;

        /// <summary>What it costs to say no, or yes, when no has this chance of 256.</summary>
        public static int Zero(int chance) => Table[chance];

        public static int One(int chance) => Table[256 - chance];

        public static int Price(int chance, bool yes) => yes ? One(chance) : Zero(chance);

        public void Bit(int chance, bool yes)
        {
            var split = 1 + ((_range - 1) * (uint)chance >> 8);
            if (yes) (_low, _range) = (_low + split, _range - split);
            else _range = split;
            var shift = BitOperations.LeadingZeroCount(_range) - 24;
            _range <<= shift;
            _low <<= shift;
            _waiting += shift;
            if (_waiting >= 32) Flush();
        }

        public void Bits(int value, int count)
        {
            for (var i = count - 1; i >= 0; i--) Bit(128, (value >> i & 1) != 0);
        }

        // The upper four bytes are ready, but for a carry that may still run through bytes written before.
        private void Flush()
        {
            if (_bytes.Length - _length < 4) Array.Resize(ref _bytes, _bytes.Length * 2);
            _waiting -= 32;
            var ready = _low >> _waiting + 8;
            _low &= (1ul << _waiting + 8) - 1;
            if (ready >> 32 != 0) Carry();
            BinaryPrimitives.WriteUInt32BigEndian(_bytes.AsSpan(_length), (uint)ready);
            _length += 4;
        }

        private void Carry()
        {
            var i = _length - 1;
            for (; _bytes[i] == 255; i--) _bytes[i] = 0;
            _bytes[i]++;
        }

        public ReadOnlySpan<byte> End(int spare = 0)
        {
            Array.Resize(ref _bytes, _length + 8 + spare);
            var bits = _waiting + 8;
            var ready = _low << 64 - 1 - bits; // the carry on top
            if (ready >> 63 != 0) Carry();
            BinaryPrimitives.WriteUInt64BigEndian(_bytes.AsSpan(_length), ready << 1);
            return _bytes.AsSpan(0, _length + (bits + 7 >> 3) + spare);
        }

        public void SmallMode(ReadOnlySpan<byte> chances, int mode)
        {
            foreach (var (place, yes) in Way(mode)) Bit(chances[place], yes);
        }

        public static int SmallModePrice(ReadOnlySpan<byte> chances, int mode)
        {
            var price = 0;
            foreach (var (place, yes) in Way(mode)) price += Price(chances[place], yes);
            return price;
        }

        // The way through the tree of modes, as Vp8.SmallMode reads it.
        private static (int Place, bool Yes)[] Way(int mode) => Ways[mode];

        private static readonly (int, bool)[][] Ways =
        [
            [(0, false)],
            [(0, true), (1, false)],
            [(0, true), (1, true), (2, false)],
            [(0, true), (1, true), (2, true), (3, false), (4, false)],
            [(0, true), (1, true), (2, true), (3, true), (6, false)],
            [(0, true), (1, true), (2, true), (3, false), (4, true), (5, false)],
            [(0, true), (1, true), (2, true), (3, false), (4, true), (5, true)],
            [(0, true), (1, true), (2, true), (3, true), (6, true), (7, false)],
            [(0, true), (1, true), (2, true), (3, true), (6, true), (7, true), (8, false)],
            [(0, true), (1, true), (2, true), (3, true), (6, true), (7, true), (8, true)],
        ];
    }
}
