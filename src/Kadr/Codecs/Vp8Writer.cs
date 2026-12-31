using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>
/// Writes lossy WebP pictures: one key frame of VP8 (RFC 6386). Every macroblock is tried in all ways the format has, and the one with the least error for its
/// price in bits wins. Calm and busy macroblocks get steps of their own, and the chances of the arithmetic coder are fitted to the picture. Pictures are worked on
/// in whole numbers only, one row of macroblocks at a time, and every processor writes the same file.
/// </summary>
internal sealed class Vp8Writer
{
    private const int Dc = 0, Motion = 1, Up = 2, Across = 3; // the four ways to guess a whole block
    private const int SmallModes = 10;
    private const int Border = 16, Contexts = 9;
    private const int ErrorShift = 14;       // errors are multiplied by this power of two to meet prices, which come in 1/256 bits
    private const int MaxSide = 16_383;
    private const int MostModes = 1 << 19;   // bytes of the first part of the file
    private const int Doubtless = 66;        // of 64: beyond this the first part is taken to be too long, as prices were true to far less than that in every trial

    private readonly int _wide, _high, _stride, _red;
    // One row of macroblocks, with one line above it and one column to the left.
    private readonly byte[] _luma, _chroma;         // the picture, blue on the left, red on the right
    private readonly byte[] _lumaDone, _chromaDone; // what a decoder will see before it smooths the edges
    private readonly byte[] _modesAbove, _above;
    private readonly Macroblock[] _blocks;
    private readonly byte[] _smallModes;
    private Segment[] _segments = [];
    private byte[]? _segmentOf;            // for every macroblock, when there is more than one segment
    private Segment _now = null!;          // that of the current macroblock
    private readonly Tokens _tokens;
    private readonly Prices _prices = new();
    private readonly int _index;
    private readonly bool _mayBeSmall;
    private long _said;    // what it takes to say how small blocks were guessed, in 1/256 bits
    private int _saidNow;  // the same for the current macroblock

    // Work space of one macroblock.
    private readonly short[] _coefficients = new short[4 * 256], _averages = new short[4 * 16], _levels = new short[25 * 16], _bestLevels = new short[17 * 16];
    private readonly short[] _sizes = new short[16], _chosen = new short[32];
    private readonly byte[] _from = new byte[32];
    private readonly byte[] _modesLeft = new byte[4], _left = new byte[Contexts];

    private readonly record struct Macroblock(bool Small, byte Mode, byte Chroma, bool Empty);

    private Vp8Writer(int width, int height, int quality, bool small, Stack<ushort[]> pages)
    {
        _tokens = new(pages);
        _mayBeSmall = small;
        (_wide, _high) = (width + 15 >> 4, height + 15 >> 4);
        _stride = _wide * 16 + 2 * Border;
        _red = _wide * 8 + Border / 2;
        (_luma, _lumaDone, _chroma, _chromaDone) = (new byte[_stride * 17], new byte[_stride * 17], new byte[_stride * 9], new byte[_stride * 9]);
        // What the format says lies above the picture and to its left.
        _lumaDone.AsSpan(0, _stride).Fill(127);
        _chromaDone.AsSpan(0, _stride).Fill(127);
        for (var y = 1; y <= 16; y++) _lumaDone[y * _stride + Border - 1] = 129;
        for (var y = 1; y <= 8; y++) _chromaDone[y * _stride + Border / 2 - 1] = _chromaDone[y * _stride + Border / 2 + _red - 1] = 129;
        (_modesAbove, _above) = (new byte[_wide * 4], new byte[_wide * Contexts]);
        (_blocks, _smallModes) = (new Macroblock[_wide * _high], small ? new byte[_wide * _high * 16] : []);

        _index = Index(quality);
    }

    /// <summary>Macroblocks that are quantised alike.</summary>
    private sealed class Segment
    {
        public readonly int Index;
        public readonly Quantizer Luma, Averages, Chroma;
        public readonly long PriceSmall, PriceWhole, PriceChroma; // what one bit is worth, as an error in squared steps
        public readonly long SlopeSmall, SlopeWhole, SlopeChroma; // about what a coefficient costs for each unit of its size

        public Segment(int index)
        {
            Index = index;
            Luma = new(Vp8Tables.DcSteps[index], Vp8Tables.AcSteps[index]);
            Averages = new(Vp8Tables.DcSteps[index] * 2, Math.Max(Vp8Tables.AcSteps[index] * 155 / 100, 8));
            Chroma = new(Math.Min((int)Vp8Tables.DcSteps[index], 132), Vp8Tables.AcSteps[index]);
            long square = Luma.Others * Luma.Others;
            (PriceSmall, PriceWhole, PriceChroma) = (Price(square, SmallWorth), Price(square, WholeWorth), Price(square, ChromaWorth));
            (SlopeSmall, SlopeWhole, SlopeChroma) = (PriceSmall * Slope / Luma.Others, PriceWhole * Slope / Luma.Others, PriceChroma * Slope / Chroma.Others);
        }

        private static long Price(long square, int worth) => Math.Max(square * worth >> 10 - (ErrorShift - 8), 1);
    }

    private const int Slope = 600; // 1/256 bits for every step a coefficient is large
    private const int SmallWorth = 16, WholeWorth = 16, ChromaWorth = 16; // in 1/1024 of the squared step per bit
    // How many of the ways that look best at first are worked out in full, and how much worse than the first of them the others may look, in 1/64.
    private const int SmallTries = 4, ChromaTries = 2, Doubt = 12, ChromaDoubt = 8;
    // How far from what is expected of a whole block small ones must lie, in 1/64, for the choice to be made without working out the whole one.
    private const int SureWhole = 13, SureSmall = 13;

    /// <summary>The body of a <c>VP8 </c> chunk. Null when a side, or what has to be said about the blocks, is too long for the format.</summary>
    public static byte[]? Encode(Pixels picture, int quality, CancellationToken ct = default, int mostModes = MostModes)
    {
        if (picture.Width > MaxSide || picture.Height > MaxSide) return null;
        return Encode(Hide(picture, ct), null, picture.Width, picture.Height, quality, new(), ct, mostModes);
    }

    /// <summary>The same for a picture without transparency that comes row by row. Null as well when the file it comes from is damaged.</summary>
    public static byte[]? Encode(Rows picture, ReadOnlySpan<byte> source, int quality, CancellationToken ct)
    {
        var (width, height) = (picture.Width, picture.Height);
        if (width > MaxSide || height > MaxSide) return null;
        // The picture is needed at least twice. As luma and chroma it takes 1.5 bytes a pixel and not four.
        var pages = new Stack<ushort[]>();
        return new Vp8Writer(width, height, quality, small: false, pages).Collect(picture, source, ct) is { } planes ? Encode(null, planes, width, height, quality, pages, ct, MostModes) : null;
    }

    private static byte[]? Encode(Pixels? visible, byte[]? planes, int width, int height, int quality, Stack<ushort[]> pages, CancellationToken ct, int mostModes)
    {
        // The part of the file that says how every block was guessed may take half a megabyte. A picture of tens of megapixels at a high quality can need more.
        // Then blocks are guessed only as a whole, which takes a few bits each. The file grows by some percent, but there is one.
        // The first attempt leaves its pages for the second.
        return Write(small: true) ?? Write(small: false);

        byte[]? Write(bool small)
        {
            var writer = new Vp8Writer(width, height, quality, small, pages);
            writer.Divide(visible, planes, ct);
            var most = mostModes * 8L * 256 * Doubtless / 64;
            for (var row = 0; row < writer._high && writer._said <= most; row++)
            {
                ct.ThrowIfCancellationRequested();
                writer.Take(visible, planes, row);
                writer.Row(row);
            }
            if (writer._said <= most && writer.File(width, height, mostModes) is { } file) return file;
            writer._tokens.Leave();
            return null;
        }
    }

    /// <summary>Quality to the index of the step tables, on the same scale as libwebp.</summary>
    private static int Index(int quality)
    {
        var part = quality / 100.0;
        var even = part < 0.75 ? part * 2 / 3 : 2 * part - 1;
        return Math.Clamp((int)(127 * (1 - Math.Cbrt(even))), 0, 127);
    }

    /// <summary>The step between the values kept at a quality.</summary>
    public static int Step(int quality) => Vp8Tables.AcSteps[Index(quality)];

    // ---- The picture as luma and chroma ----

    /// <summary>
    /// Nobody sees the colour of a fully transparent pixel, so it takes one that is cheap to write and does no harm next to visible pixels: the mean of what
    /// is visible in its square of 8×8 or in one beside it, and farther away the mean of all that is visible. Without such pixels the picture itself comes back.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    internal static Pixels Hide(Pixels picture, CancellationToken ct)
    {
        const int Side = 8;
        var (width, height, rgba) = picture;
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        if (pixels.IndexOfAnyInRange(0u, 0x00FFFFFFu) < 0) return picture;
        var hidden = rgba.ToArray();
        pixels = MemoryMarshal.Cast<byte, uint>(hidden.AsSpan());
        var (wide, high) = ((width + Side - 1) / Side, (height + Side - 1) / Side);
        var means = new uint[wide * high]; // with the upper byte set where the colour is known
        var seen = new List<int>();
        ulong reds = 0, greens = 0, blues = 0, total = 0;
        for (var y = 0; y < height; y += Side)
        {
            ct.ThrowIfCancellationRequested();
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
                (reds, greens, blues, total) = (reds + red, greens + green, blues + blue, total + all);
                seen.Add(square);
            }
        }
        foreach (var square in seen)
        {
            var (x, y, mean) = (square % wide, square / wide, means[square]);
            if (x > 0) Spread(square - 1, mean);
            if (x < wide - 1) Spread(square + 1, mean);
            if (y > 0) Spread(square - wide, mean);
            if (y < high - 1) Spread(square + wide, mean);
        }
        // One colour for all the rest, which leaves nothing to write there.
        total = Math.Max(total, 1);
        means.AsSpan().Replace(0u, (uint)(reds / total | greens / total << 8 | blues / total << 16));
        for (var i = 0; i < pixels.Length; i++) if (pixels[i] >> 24 == 0) pixels[i] = means[i / width / Side * wide + i % width / Side] & 0x00FFFFFF;
        return new(width, height, hidden);

        void Spread(int to, uint mean)
        {
            if (means[to] == 0) means[to] = mean;
        }
    }

    /// <summary>All rows of macroblocks as luma and chroma, one after another, the way they lie in the work space.</summary>
    private byte[]? Collect(Rows picture, ReadOnlySpan<byte> source, CancellationToken ct)
    {
        var planes = GC.AllocateUninitializedArray<byte>(_high * 24 * _stride);
        var (width, some) = (picture.Width, new byte[picture.Width * 4 * 16]);
        for (var row = 0; row < _high; row++)
        {
            ct.ThrowIfCancellationRequested();
            var lines = Math.Min(16, picture.Height - row * 16);
            for (var y = 0; y < lines; y++) if (!picture.Next(source, some.AsSpan(y * width * 4, width * 4))) return null;
            TakeLuma(new(width, lines, some), 0);
            TakeChroma(new(width, lines, some), 0);
            _luma.AsSpan(_stride).CopyTo(planes.AsSpan(row * 24 * _stride));
            _chroma.AsSpan(_stride).CopyTo(planes.AsSpan((row * 24 + 16) * _stride));
        }
        return planes;
    }

    /// <summary>One row of macroblocks, from the picture or from what has been collected of it.</summary>
    private void Take(Pixels? picture, ReadOnlySpan<byte> planes, int row)
    {
        if (picture is null)
        {
            planes.Slice(row * 24 * _stride, 16 * _stride).CopyTo(_luma.AsSpan(_stride));
            planes.Slice((row * 24 + 16) * _stride, 8 * _stride).CopyTo(_chroma.AsSpan(_stride));
            return;
        }
        TakeLuma(picture, row);
        TakeChroma(picture, row);
    }

    [MethodImpl(Lanes.Hot)]
    private void TakeLuma(Pixels picture, int row)
    {
        var (width, height, rgba) = picture;
        for (var y = 0; y < 16; y++)
        {
            var line = _luma.AsSpan((y + 1) * _stride + Border, _wide * 16);
            if (row * 16 + y >= height) { _luma.AsSpan(y * _stride + Border, _wide * 16).CopyTo(line); continue; }
            var from = rgba.AsSpan((row * 16 + y) * width * 4, width * 4);
            var x = 0;
            for (; x <= width - 8; x += 8)
            {
                var eight = Lanes.Pack(Four(Vector128.Create(from.Slice(x * 4, 16))), Four(Vector128.Create(from.Slice(x * 4 + 16, 16))));
                BinaryPrimitives.WriteUInt64LittleEndian(line[x..], Lanes.Pack(eight, eight).AsUInt64().ToScalar());
            }
            for (; x < width; x++) line[x] = (byte)(16_839 * from[x * 4] + 33_059 * from[x * 4 + 1] + 6_420 * from[x * 4 + 2] + (16 << 16) + (1 << 15) >> 16);
            line[width..].Fill(line[width - 1]);
        }

        // The same for four pixels. The share of green does not fit 16 bits, so it is taken in two parts.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Four(Vector128<byte> pixels)
        {
            var twice = Vector128.Shuffle(pixels, Vector128.Create((byte)0, 1, 4, 5, 8, 9, 12, 13, 2, 1, 6, 5, 10, 9, 14, 13)); // red and green of all, then blue and green
            var sum = Lanes.SumPairs(Vector128.WidenLower(twice).AsInt16(), Vector128.Create(16_839 | 16_675 << 16).AsInt16()) + Lanes.SumPairs(Vector128.WidenUpper(twice).AsInt16(), Vector128.Create(6_420 | 16_384 << 16).AsInt16());
            return sum + Vector128.Create((16 << 16) + (1 << 15)) >> 16;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private void TakeChroma(Pixels picture, int row)
    {
        var (width, height, rgba) = picture;
        var (half, rows) = (width + 1 >> 1, height + 1 >> 1);
        for (var line = 0; line < 8; line++)
        {
            var blue = _chroma.AsSpan((line + 1) * _stride + Border / 2, _wide * 8);
            var red = _chroma.AsSpan((line + 1) * _stride + Border / 2 + _red, _wide * 8);
            var y = row * 8 + line;
            if (y >= rows)
            {
                _chroma.AsSpan(line * _stride, _stride).CopyTo(_chroma.AsSpan((line + 1) * _stride));
                continue;
            }
            var upper = rgba.AsSpan(y * 2 * width * 4, width * 4);
            var lower = rgba.AsSpan(Math.Min(y * 2 + 1, height - 1) * width * 4, width * 4);
            for (var x = 0; x < half; x++)
            {
                var (a, b) = (x * 8, Math.Min(x * 2 + 1, width - 1) * 4);
                int r = upper[a] + upper[b] + lower[a] + lower[b], g = upper[a + 1] + upper[b + 1] + lower[a + 1] + lower[b + 1], v = upper[a + 2] + upper[b + 2] + lower[a + 2] + lower[b + 2];
                var opacity = upper[a + 3] + upper[b + 3] + lower[a + 3] + lower[b + 3];
                if (opacity is > 0 and < 4 * 255) (r, g, v) = (Seen(upper, lower, a, b, opacity), Seen(upper, lower, a + 1, b + 1, opacity), Seen(upper, lower, a + 2, b + 2, opacity));
                blue[x] = (byte)(-9_719 * r - 19_081 * g + 28_800 * v + (128 << 18) + (1 << 17) >> 18);
                red[x] = (byte)(28_800 * r - 24_116 * g - 4_684 * v + (128 << 18) + (1 << 17) >> 18);
            }
            blue[half..].Fill(blue[half - 1]);
            red[half..].Fill(red[half - 1]);
        }
    }

    /// <summary>Four times the mean of a colour in a square of 2×2, by opacity, which is the sum for all four. A pixel that can hardly be seen must not tint the one beside it.</summary>
    internal static int Seen(ReadOnlySpan<byte> upper, ReadOnlySpan<byte> lower, int a, int b, int opacity) =>
        ((upper[a] * upper[a | 3] + upper[b] * upper[b | 3] + lower[a] * lower[a | 3] + lower[b] * lower[b | 3]) * 4 + opacity / 2) / opacity;

    // ---- Segments ----

    private const int Strength = 20;  // in 1/64. At 64 the step would grow with the square root of the variance, best for SSIM and bad for everything else
    private const int Flat = 43;      // the constant SSIM adds to variances, for luma from 16 to 235
    private const int Anchor = 1500;  // what a macroblock hides beyond this goes roughly with the bits it takes

    /// <summary>
    /// The eye, and SSIM as its stand-in, sees an error sooner where the picture is calm. Macroblocks are therefore put into four groups by how much they hide, and
    /// the calmer ones get smaller steps. Those in the middle, by the bits they take, keep the step of the quality asked for, so that the file stays as long as it was.
    /// Macroblocks of which nothing is seen have no say in that, and get the largest step.
    /// </summary>
    private void Divide(Pixels? picture, byte[]? planes, CancellationToken ct)
    {
        const int Unseen = -1;
        var busy = new int[_blocks.Length];
        var (least, most) = (int.MaxValue, 0);
        long sum = 0, weights = 0;
        for (var i = 0; i < busy.Length; i++)
        {
            if (i % _wide == 0)
            {
                ct.ThrowIfCancellationRequested();
                if (picture is not null) TakeLuma(picture, i / _wide);
                else Take(null, planes, i / _wide);
            }
            if (picture is not null && Transparent(picture, i % _wide * 16, i / _wide * 16)) { busy[i] = Unseen; continue; }
            busy[i] = Busy(_stride + Border + i % _wide * 16);
            (least, most) = (Math.Min(least, busy[i]), Math.Max(most, busy[i]));
            var weight = Math.Max(busy[i] - Anchor, 1);
            (sum, weights) = (sum + (long)busy[i] * weight, weights + weight);
        }
        if (weights == 0) { _segments = [new(_index)]; return; }
        var (middle, range) = ((int)(sum / weights), most - least + 1);
        var (sums, counts) = (new long[4], new long[4]);
        foreach (var value in busy)
        {
            if (value == Unseen) continue;
            var group = (value - least) * 4 / range;
            (sums[group], counts[group]) = (sums[group] + value, counts[group] + 1);
        }
        var groups = new byte[4];
        var segments = new List<Segment>();
        for (var group = 0; group < 4; group++)
        {
            if (counts[group] == 0) continue;
            // The error goes with the square of the step, so its logarithm moves half as far as that of the variance.
            var step = Log(Vp8Tables.AcSteps[_index]) + ((int)(sums[group] / counts[group]) - middle) * Strength / 128;
            var index = 0;
            while (index < 127 && Log(Vp8Tables.AcSteps[index]) + Log(Vp8Tables.AcSteps[index + 1]) <= 2 * step) index++;
            if (segments.Count == 0 || segments[^1].Index != index) segments.Add(new(index));
            groups[group] = (byte)(segments.Count - 1);
        }
        _segments = [.. segments];
        if (_segments.Length > 1)
        {
            _segmentOf = new byte[busy.Length];
            for (var i = 0; i < busy.Length; i++) _segmentOf[i] = busy[i] == Unseen ? (byte)(segments.Count - 1) : groups[(busy[i] - least) * 4 / range];
        }

        static bool Transparent(Pixels picture, int left, int top)
        {
            var width = Math.Min(16, picture.Width - left);
            for (var y = top; y < Math.Min(top + 16, picture.Height); y++)
                if (MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan((y * picture.Width + left) * 4, width * 4)).ContainsAnyInRange(1u << 24, uint.MaxValue)) return false;
            return true;
        }
    }

    /// <summary>How much a macroblock hides: the logarithm to base 2 of twice the variance and a constant, as SSIM has them, over its quarters. In 1/256, and 768 more.</summary>
    [MethodImpl(Lanes.Hot)]
    private int Busy(int at)
    {
        uint weight = 0;
        for (var quarter = 0; quarter < 4; quarter++)
        {
            var (sums, squares) = (Vector128<short>.Zero, Vector128<int>.Zero);
            for (var y = 0; y < 8; y++)
            {
                var pixels = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(_luma.AsSpan(at + ((quarter >> 1) * 8 + y) * _stride + (quarter & 1) * 8, 8))).AsByte()).AsInt16();
                (sums, squares) = (sums + pixels, squares + Lanes.SumPairs(pixels, pixels));
            }
            var sum = Vector128.Sum(Lanes.SumPairs(sums, Vector128<short>.One));
            weight += (1u << 28) / (uint)(Vector128.Sum(squares) - sum * sum / 64 + 32 * Flat);
        }
        return 28 * 256 - Log(weight);
    }

    /// <summary>The logarithm to base 2, in 1/256.</summary>
    private static int Log(uint value)
    {
        var shift = Math.Max(BitOperations.Log2(value | 1) - 7, 0);
        return (8 + shift) * 256 - Bool.Zero(Math.Max((int)(value >> shift), 1));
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
        var end = 16 * _stride + Border + _wide * 16;
        _lumaDone.AsSpan(end, 4).Fill(_lumaDone[end - 1]);
        // The last line is all the next row needs of this one.
        _lumaDone.AsSpan(16 * _stride).CopyTo(_lumaDone);
        _chromaDone.AsSpan(8 * _stride).CopyTo(_chromaDone);
    }

    [MethodImpl(Lanes.Hot)]
    private void Block(int x, int row)
    {
        var at = _stride + Border + x * 16;
        var number = row * _wide + x;
        _now = _segments[_segmentOf?[number] ?? 0];
        var above = _above.AsSpan(x * Contexts, Contexts);
        var (mode, guess) = Whole(at, row > 0, x > 0);
        // Only when the guess does not settle it the whole block is worked out as well.
        var total = _mayBeSmall ? Small(at, x, above, _smallModes.AsSpan(number * 16, 16), guess + (guess * SureWhole >> 6)) : long.MaxValue;
        var small = total < guess - (guess * SureSmall >> 6) || total <= Whole(at, mode, row > 0, x > 0, above, total);
        Span<short> levels = _levels;
        if (!small)
        {
            _bestLevels.AsSpan(0, 17 * 16).CopyTo(levels);
            _modesAbove.AsSpan(x * 4, 4).Fill((byte)mode);
            _modesLeft.AsSpan().Fill((byte)mode);
        }
        else
        {
            _said += _saidNow;
            for (var i = 0; i < 4; i++) (_modesAbove[x * 4 + i], _modesLeft[i]) = (_smallModes[number * 16 + 12 + i], _smallModes[number * 16 + i * 4 + 3]);
        }
        var chroma = Chroma(_stride + Border / 2 + x * 8, row > 0, x > 0, above);

        var any = Vector128<short>.Zero;
        for (var i = 0; i < 25 * 16; i += 8) any |= Vector128.Create<short>(levels.Slice(i, 8));
        var empty = any == Vector128<short>.Zero;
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

    private static readonly int[] WholePrices = [Bool.One(145) + Bool.Zero(156) + Bool.Zero(163), Bool.One(145) + Bool.One(156) + Bool.One(128), Bool.One(145) + Bool.Zero(156) + Bool.One(163), Bool.One(145) + Bool.One(156) + Bool.Zero(128)];

    /// <summary>What looks like the best way to guess all of the luma at once, and about what it costs.</summary>
    [MethodImpl(Lanes.Hot)]
    private (int Mode, long Guess) Whole(int at, bool hasAbove, bool hasLeft)
    {
        Span<long> guesses = [long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue];
        for (var mode = 0; mode < 4; mode++)
        {
            if (mode == Motion && !(hasAbove && hasLeft) || mode == Up && !hasAbove || mode == Across && !hasLeft) continue;
            Vp8.PredictWhole(_lumaDone, at, _stride, 16, mode, hasAbove, hasLeft);
            var guess = WholePrices[mode] * _now.PriceWhole;
            for (var i = 0; i < 16; i += 2)
            {
                var two = _coefficients.AsSpan(mode * 256 + i * 16, 32);
                var place = at + Offset(i);
                Forward(Square(_luma, place, _stride), Square(_lumaDone, place, _stride), Square(_luma, place + 4, _stride), Square(_lumaDone, place + 4, _stride), two);
                (_averages[mode * 16 + i], _averages[mode * 16 + i + 1], two[0], two[16]) = (two[0], two[16], 0, 0);
                guess += Guess(two, _now.Luma, _now.SlopeWhole) + Guess(two[16..], _now.Luma, _now.SlopeWhole);
            }
            guesses[mode] = guess;
        }
        var best = Least(guesses);
        return (best, guesses[best]);
    }

    /// <summary>What it really costs. Its pixels and levels are left in the work space.</summary>
    [MethodImpl(Lanes.Hot)]
    private long Whole(int at, int best, bool hasAbove, bool hasLeft, ReadOnlySpan<byte> above, long most)
    {
        var cost = WholePrices[best] * _now.PriceWhole;
        Span<short> averages = stackalloc short[16], averagesBack = stackalloc short[16], spread = stackalloc short[256];
        Gather(_averages.AsSpan(best * 16, 16), averages);
        if (Best(averages, 1, above[8] + _left[8], 0, _now.Averages, _now.PriceWhole, 4, _bestLevels.AsSpan(256, 16), averagesBack, ref cost) > 0) Vp8.SpreadAverages(averagesBack, spread);
        Span<short> back = stackalloc short[256];
        Span<byte> tops = stackalloc byte[4], lefts = stackalloc byte[4];
        above[..4].CopyTo(tops);
        _left.AsSpan(0, 4).CopyTo(lefts);
        for (var i = 0; i < 16; i++)
        {
            var used = Best(_coefficients.AsSpan(best * 256 + i * 16, 16), 0, tops[i & 3] + lefts[i >> 2], 1, _now.Luma, _now.PriceWhole, 2, _bestLevels.AsSpan(i * 16, 16), back.Slice(i * 16, 16), ref cost);
            if (cost >= most) return cost;
            tops[i & 3] = lefts[i >> 2] = used > 1 ? (byte)1 : (byte)0;
        }
        Vp8.PredictWhole(_lumaDone, at, _stride, 16, best, hasAbove, hasLeft);
        for (var i = 0; i < 16; i++)
        {
            var block = back.Slice(i * 16, 16);
            block[0] = 0;
            var more = (Vector128.Create<short>(block[..8]) | Vector128.Create<short>(block.Slice(8, 8))) != Vector128<short>.Zero;
            block[0] = spread[i * 16];
            if (more || block[0] != 0) Vp8.Correct(block, more ? 2 : 1, _lumaDone, at + Offset(i), _stride);
        }
        return cost;
    }

    [MethodImpl(Lanes.Hot)]
    private static int Least(ReadOnlySpan<long> values)
    {
        var least = 0;
        for (var i = 1; i < values.Length; i++) if (values[i] < values[least]) least = i;
        return least;
    }

    /// <summary>
    /// About what a block will cost: small coefficients as the error they leave, larger ones as an error of about half a step and as bits that grow with them.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static long Guess(ReadOnlySpan<short> coefficients, in Quantizer steps, long slope)
    {
        var (a, b) = (Vector128.Abs(Vector128.Create(coefficients[..8])), Vector128.Abs(Vector128.Create(coefficients[8..16])));
        var most = Vector128.Create(steps.Cap);
        var (lowA, lowB) = (Vector128.Min(a, most), Vector128.Min(b, most));
        var error = Vector128.Sum(Lanes.SumPairs(lowA, lowA) + Lanes.SumPairs(lowB, lowB));
        var size = Vector128.Sum(Lanes.SumPairs(a, Vector128<short>.One) + Lanes.SumPairs(b, Vector128<short>.One));
        return ((long)error << ErrorShift - 2) + size * slope;
    }

    private int Offset(int i) => (i >> 2) * 4 * _stride + (i & 3) * 4;

    /// <summary>Guesses the luma in 16 small blocks and returns what they cost, or the highest number as soon as that is more than <paramref name="most"/>.</summary>
    [MethodImpl(Lanes.Hot)]
    private long Small(int at, int x, ReadOnlySpan<byte> above, Span<byte> modes, long most)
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
        Span<Vector128<byte>> pictures = stackalloc Vector128<byte>[SmallModes];
        var total = Bool.Zero(145) * _now.PriceSmall;
        _saidNow = 0;
        for (var i = 0; i < 16; i++)
        {
            var place = at + Offset(i);
            var context = tops[i & 3] + lefts[i >> 2];
            var prices = _prices.Modes.AsSpan((modeTops[i & 3] * SmallModes + modeLefts[i >> 2]) * SmallModes, SmallModes);
            PredictAll(done, place, _stride, pictures);
            var original = Square(_luma, place, _stride);
            for (var mode = 0; mode < SmallModes; mode += 2)
            {
                var two = all.Slice(mode * 16, 32);
                Forward(original, pictures[mode], original, pictures[mode + 1], two);
                guesses[mode] = Guess(two, _now.Luma, _now.SlopeSmall) + prices[mode] * _now.PriceSmall;
                guesses[mode + 1] = Guess(two[16..], _now.Luma, _now.SlopeSmall) + prices[mode + 1] * _now.PriceSmall;
            }
            var (best, least, bestUsed) = (0, long.MaxValue, 0);
            var enough = long.MaxValue;
            for (var tries = 0; tries < SmallTries; tries++)
            {
                var mode = Least(guesses);
                if (guesses[mode] > enough) break;
                if (tries == 0) enough = guesses[mode] + (guesses[mode] * Doubt >> 6);
                guesses[mode] = long.MaxValue;
                var cost = prices[mode] * _now.PriceSmall;
                var used = Best(all.Slice(mode * 16, 16), 3, context, 0, _now.Luma, _now.PriceSmall, 2, levels, back, ref cost);
                if (cost >= least) continue;
                (best, least, bestUsed) = (mode, cost, used);
                levels.CopyTo(_levels.AsSpan(i * 16));
                back.CopyTo(bestBack);
            }
            total += least;
            _saidNow += prices[best];
            if (total >= most) return long.MaxValue;
            Vp8.PredictSmall(done, place, _stride, best);
            if (bestUsed > 0) Vp8.Correct(bestBack, bestUsed > 1 ? 2 : 1, done, place, _stride);
            modes[i] = modeTops[i & 3] = modeLefts[i >> 2] = (byte)best;
            tops[i & 3] = lefts[i >> 2] = bestUsed > 0 ? (byte)1 : (byte)0;
        }
        _levels.AsSpan(256, 16).Clear();
        return total;
    }

    [MethodImpl(Lanes.Hot)]
    private int Chroma(int at, bool hasAbove, bool hasLeft, ReadOnlySpan<byte> above)
    {
        ReadOnlySpan<int> modePrices = [Bool.Zero(142), Bool.One(142) + Bool.One(114) + Bool.One(183), Bool.One(142) + Bool.Zero(114), Bool.One(142) + Bool.One(114) + Bool.Zero(183)];
        Span<long> guesses = [long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue];
        for (var mode = 0; mode < 4; mode++)
        {
            if (mode == Motion && !(hasAbove && hasLeft) || mode == Up && !hasAbove || mode == Across && !hasLeft) continue;
            var guess = modePrices[mode] * _now.PriceChroma;
            for (var plane = 0; plane < 2; plane++)
            {
                Vp8.PredictWhole(_chromaDone, at + plane * _red, _stride, 8, mode, hasAbove, hasLeft);
                for (var i = 0; i < 4; i += 2)
                {
                    var two = _coefficients.AsSpan(mode * 128 + (plane * 4 + i) * 16, 32);
                    var place = at + plane * _red + i * 2 * _stride;
                    Forward(Square(_chroma, place, _stride), Square(_chromaDone, place, _stride), Square(_chroma, place + 4, _stride), Square(_chromaDone, place + 4, _stride), two);
                    guess += Guess(two, _now.Chroma, _now.SlopeChroma) + Guess(two[16..], _now.Chroma, _now.SlopeChroma);
                }
            }
            guesses[mode] = guess;
        }
        var (best, least) = (0, long.MaxValue);
        Span<byte> tops = stackalloc byte[4], lefts = stackalloc byte[4], used = stackalloc byte[8], bestUsed = stackalloc byte[8];
        Span<short> levels = stackalloc short[8 * 16], back = stackalloc short[8 * 16], bestBack = stackalloc short[8 * 16];
        var enough = long.MaxValue - 1;
        for (var tries = 0; tries < ChromaTries; tries++)
        {
            var mode = Least(guesses);
            if (guesses[mode] > enough) break;
            if (tries == 0) enough = guesses[mode] + (guesses[mode] * ChromaDoubt >> 6);
            guesses[mode] = long.MaxValue;
            above.Slice(4, 4).CopyTo(tops);
            _left.AsSpan(4, 4).CopyTo(lefts);
            var cost = modePrices[mode] * _now.PriceChroma;
            for (var i = 0; i < 8; i++)
            {
                ref var top = ref tops[(i >> 2) * 2 + (i & 1)];
                ref var left = ref lefts[(i >> 2) * 2 + (i >> 1 & 1)];
                used[i] = (byte)Best(_coefficients.AsSpan(mode * 128 + i * 16, 16), 2, top + left, 0, _now.Chroma, _now.PriceChroma, 2, levels.Slice(i * 16, 16), back.Slice(i * 16, 16), ref cost);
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

    /// <summary>A block of 4×4 pixels, row after row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Square(ReadOnlySpan<byte> plane, int at, int stride)
    {
        var rows = plane.Slice(at, 3 * stride + 4);
        return Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(rows), BinaryPrimitives.ReadUInt32LittleEndian(rows[stride..]), BinaryPrimitives.ReadUInt32LittleEndian(rows[(2 * stride)..]), BinaryPrimitives.ReadUInt32LittleEndian(rows[(3 * stride)..])).AsByte();
    }

    /// <summary>What <see cref="Vp8.PredictSmall"/> makes in each of the ten modes. Most are the same means of neighbours in another order.</summary>
    [MethodImpl(Lanes.Hot)]
    internal static void PredictAll(ReadOnlySpan<byte> plane, int at, int stride, Span<Vector128<byte>> into)
    {
        into = into[..SmallModes];
        // The edge as one line: up the left side (0 to 3), the corner (4), then along the top and beyond it (5 to 12).
        var left = plane[at + 3 * stride - 1] | (uint)plane[at + 2 * stride - 1] << 8 | (uint)plane[at + stride - 1] << 16 | (uint)plane[at - 1] << 24;
        var above = plane.Slice(at - stride - 1, 12);
        var top = BinaryPrimitives.ReadUInt32LittleEndian(above[1..]);
        var pairs = (left & 0xFF00FF) + (left >> 8 & 0xFF00FF) + (top & 0xFF00FF) + (top >> 8 & 0xFF00FF);
        into[Dc] = Vector128.Create((byte)((pairs & 0xFFFF) + (pairs >> 16) + 4 >> 3));

        var edge = Vector128.Create(left | (ulong)BinaryPrimitives.ReadUInt32LittleEndian(above) << 32, BinaryPrimitives.ReadUInt64LittleEndian(above[4..])).AsByte();
        var tops = Vector128.WidenLower(Vector128.CreateScalar(top).AsByte()).AsInt16() - Vector128.Create((short)above[0]);
        tops = Lanes.Low(tops.AsInt64(), tops.AsInt64()).AsInt16();
        var sides = Vector128.WidenLower(edge).AsInt16();
        into[Motion] = Lanes.Pack(tops + Vector128.Shuffle(sides, Vector128.Create((short)3, 3, 3, 3, 2, 2, 2, 2)), tops + Vector128.Shuffle(sides, Vector128.Create((short)1, 1, 1, 1, 0, 0, 0, 0)));

        // Before the first pixel and beyond the last one lies the same again.
        var next = Vector128.Shuffle(edge, Vector128.Create((byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 12, 13, 14, 0));
        var second = Vector128.Shuffle(edge, Vector128.Create((byte)2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 12, 13, 14, 15, 1));
        edge = Vector128.Shuffle(edge, Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 0));
        var half = Vector128.Create((byte)0x7F);
        // Byte i of the first is the mean of pixels i and i + 1. Byte i of the second takes i, twice i + 1, and i + 2. Byte 15 takes twice the first and the second.
        var twos = (edge | next) - ((edge ^ next) >>> 1 & half);
        var outer = (edge & second) + ((edge ^ second) >>> 1 & half);
        var threes = (outer | next) - ((outer ^ next) >>> 1 & half);
        into[Up] = Vector128.Shuffle(threes, Vector128.Create((byte)4, 5, 6, 7, 4, 5, 6, 7, 4, 5, 6, 7, 4, 5, 6, 7));
        into[Across] = Vector128.Shuffle(threes, Vector128.Create((byte)2, 2, 2, 2, 1, 1, 1, 1, 0, 0, 0, 0, 15, 15, 15, 15));
        into[4] = Vector128.Shuffle(threes, Vector128.Create((byte)5, 6, 7, 8, 6, 7, 8, 9, 7, 8, 9, 10, 8, 9, 10, 11));
        into[5] = Vector128.Shuffle(threes, Vector128.Create((byte)3, 4, 5, 6, 2, 3, 4, 5, 1, 2, 3, 4, 0, 1, 2, 3));
        // The other four mix both, so they get them taking turns: 0 to 7, 4 to 11, and 0 to 2 with 15, where the first is the first pixel itself.
        var low = Lanes.Low(twos, threes);
        into[6] = Vector128.Shuffle(low, Vector128.Create((byte)8, 10, 12, 14, 7, 9, 11, 13, 5, 8, 10, 12, 3, 7, 9, 11));
        into[8] = Vector128.Shuffle(low, Vector128.Create((byte)6, 7, 9, 11, 4, 5, 6, 7, 2, 3, 4, 5, 0, 1, 2, 3));
        var later = Vector128.Create(1, 2, 3, 3);
        var high = Lanes.Low(Vector128.Shuffle(twos.AsInt32(), later).AsByte(), Vector128.Shuffle(threes.AsInt32(), later).AsByte());
        into[7] = Vector128.Shuffle(high, Vector128.Create((byte)2, 4, 6, 8, 3, 5, 7, 9, 4, 6, 8, 11, 5, 7, 9, 13));
        var ends = Vector128.Create((byte)0, 1, 2, 15, 0, 1, 2, 15, 0, 1, 2, 15, 0, 1, 2, 15);
        into[9] = Vector128.Shuffle(Lanes.Low(Vector128.Shuffle(twos, ends), Vector128.Shuffle(threes, ends)), Vector128.Create((byte)4, 3, 2, 1, 2, 1, 0, 7, 0, 7, 6, 6, 6, 6, 6, 6));
    }

    /// <summary>
    /// The DCT of what two guesses missed in one block of 4×4 pixels each, scaled as the inverse one expects it: a difference of 1 everywhere gives 8.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static void Forward(Vector128<byte> pictureA, Vector128<byte> guessA, Vector128<byte> pictureB, Vector128<byte> guessB, Span<short> into)
    {
        into = into[..32];
        var (a01, a23) = (Vector128.WidenLower(pictureA).AsInt16() - Vector128.WidenLower(guessA).AsInt16(), Vector128.WidenUpper(pictureA).AsInt16() - Vector128.WidenUpper(guessA).AsInt16());
        var (b01, b23) = (Vector128.WidenLower(pictureB).AsInt16() - Vector128.WidenLower(guessB).AsInt16(), Vector128.WidenUpper(pictureB).AsInt16() - Vector128.WidenUpper(guessB).AsInt16());
        // One row of both blocks in each.
        var (r0, r1, r2, r3) = (LowHalves(a01, b01), HighHalves(a01, b01), LowHalves(a23, b23), HighHalves(a23, b23));
        // Columns, on eight at once.
        var (sum0, sum1, apart0, apart1) = (r0 + r3, r1 + r2, r0 - r3, r1 - r2);
        var (one, three) = Odd(apart0, apart1, 9);
        (r0, r1, r2, r3) = (sum0 + sum1 << 3, one, sum0 - sum1 << 3, three);
        // Rows become columns, still of both blocks.
        (a01, a23, b01, b23) = Turn(r0, r1, r2, r3);
        (r0, r1, r2, r3) = (LowHalves(a01, b01), HighHalves(a01, b01), LowHalves(a23, b23), HighHalves(a23, b23));
        (sum0, sum1, apart0, apart1) = (r0 + r3, r1 + r2, r0 - r3, r1 - r2);
        (one, three) = Odd(apart0, apart1, 16);
        var eight = Vector128.Create((short)8);
        (a01, a23, b01, b23) = Turn(sum0 + sum1 + eight >> 4, one, sum0 - sum1 + eight >> 4, three);
        a01.CopyTo(into);
        a23.CopyTo(into[8..]);
        b01.CopyTo(into[16..]);
        b23.CopyTo(into[24..]);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> LowHalves(Vector128<short> a, Vector128<short> b) => Lanes.Low(a.AsInt64(), b.AsInt64()).AsInt16();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> HighHalves(Vector128<short> a, Vector128<short> b) => Lanes.High(a.AsInt64(), b.AsInt64()).AsInt16();

        // The two odd coefficients of eight columns, from rows 0 - 3 and 1 - 2.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector128<short>, Vector128<short>) Odd(Vector128<short> outer, Vector128<short> inner, int shift)
        {
            // √2·cos(π/8) and √2·sin(π/8), times 4096.
            var (first, second, half) = (Vector128.Create(5352 | 2217 << 16).AsInt16(), Vector128.Create(2217 | -5352 << 16).AsInt16(), Vector128.Create(1 << shift - 1));
            var (low, high) = (Lanes.Low(outer, inner), Lanes.High(outer, inner));
            return (Lanes.Pack(Lanes.SumPairs(low, first) + half >> shift, Lanes.SumPairs(high, first) + half >> shift), Lanes.Pack(Lanes.SumPairs(low, second) + half >> shift, Lanes.SumPairs(high, second) + half >> shift));
        }

        // From one row of both blocks in each to two columns of one block in each, and back.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector128<short>, Vector128<short>, Vector128<short>, Vector128<short>) Turn(Vector128<short> r0, Vector128<short> r1, Vector128<short> r2, Vector128<short> r3)
        {
            var (a, b, c, d) = (Lanes.Low(r0, r2), Lanes.Low(r1, r3), Lanes.High(r0, r2), Lanes.High(r1, r3));
            return (Lanes.Low(a, b), Lanes.High(a, b), Lanes.Low(c, d), Lanes.High(c, d));
        }
    }

    /// <summary>The Walsh-Hadamard transform of the averages of the sixteen luma blocks.</summary>
    [MethodImpl(Lanes.Hot)]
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
        public readonly short Cap = (short)(others * 28 >> 6); // see Guess
        public readonly ulong PerFirst = (1ul << 32) / (uint)first + 1, PerOthers = (1ul << 32) / (uint)others + 1;
    }

    /// <summary>
    /// The levels with the least error for their price. Where a coefficient lies between two levels, both may be right, and as the price depends on the level
    /// before, the best way through all of them is searched. Levels come in the order of the file, and in back is what a decoder makes of them. Returns the
    /// place after the last one that is not zero, and adds error and price. Squared errors of coefficients are larger than those of pixels by the power of
    /// two in scale.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private int Best(ReadOnlySpan<short> coefficients, int type, int context, int first, in Quantizer steps, long price, int scale, Span<short> levels, Span<short> back, ref long cost)
    {
        var (upper, lower) = (Vector128.Create(coefficients[..8]), Vector128.Create(coefficients[8..16]));
        var shift = ErrorShift - scale;
        // The error when everything is left out. What is found below is always counted from there.
        var nothing = (long)Vector128.Sum(Lanes.SumPairs(upper, upper) + Lanes.SumPairs(lower, lower)) << shift;
        levels = levels[..16];
        back = back[..16];
        levels.Clear();
        back.Clear();
        var prices = _prices.Of(type);
        var row = Prices.Rows[first] + context * Prices.Row;
        // Nothing below half a step is worth writing, and where the first step is the smaller one it is looked at alone.
        var half = Vector128.Create((short)(steps.Others >> 1));
        var (a, b) = (Vector128.Abs(upper), Vector128.Abs(lower));
        if (!Vector128.GreaterThanAny(Vector128.Max(a, b), half) && Math.Abs((int)coefficients[0]) * 2 <= steps.First)
        {
            cost += nothing + prices[row + Prices.End] * price;
            return first;
        }
        // In the order of the file.
        var (early, late) = (Vector128.Shuffle(a, Vector128.Create((short)0, 1, 4, 0, 5, 2, 3, 6)).WithElement(3, b[0]), Vector128.Shuffle(b, Vector128.Create((short)1, 4, 5, 2, 0, 3, 6, 7)).WithElement(4, a[7]));
        early.CopyTo(_sizes);
        late.CopyTo(_sizes, 8);
        var large = Lanes.Pack(Vector128.GreaterThan(early, half) & Vector128<short>.One, Vector128.GreaterThan(late, half) & Vector128<short>.One);
        var last = BitOperations.Log2(Vector128.GreaterThan(large, default).ExtractMostSignificantBits() | 1u << first);

        var (end, way) = Search(prices, row, first, last, steps, price, shift, context == 0 ? prices[row + Prices.Goes] * price : 0, out var least);
        cost += nothing + least;
        for (var n = end; n >= first; way = _from[n * 2 + way], n--)
        {
            int raster = Vp8.ZigZag[n], level = _chosen[n * 2 + way];
            if (level == 0) continue;
            if (coefficients[raster] < 0) level = -level;
            levels[n] = (short)level;
            back[raster] = (short)(level * (n == 0 ? steps.First : steps.Others));
        }
        return end + 1;
    }

    private const int OneForSure = 15, MoreForSure = 11; // in 1/16 of a step

    /// <summary>Where the levels should end, and on which of the two ways. The levels are in the work space.</summary>
    [MethodImpl(Lanes.Hot)]
    private (int End, int Way) Search(ReadOnlySpan<ushort> prices, int row, int first, int last, in Quantizer steps, long price, int shift, long start, out long least)
    {
        ReadOnlySpan<ushort> rows = Prices.Rows;
        Span<short> sizes = _sizes, chosen = _chosen;
        Span<byte> from = _from;
        least = prices[row + Prices.End] * price;
        var (step, per) = first == 0 ? (steps.First, steps.PerFirst) : (steps.Others, steps.PerOthers);
        // After each coefficient there are one or two ways that may still be the best: over the lower level and over the upper one.
        var (costA, costB, rowA, rowB, two) = (start, 0L, row, 0, false);
        var (bestEnd, bestWay) = (first - 1, 0);
        for (var n = first; n <= last; n++)
        {
            int size = sizes[n], next = rows[n + 1];
            var (level, wayA) = (0, 0);
            if (size * 2 <= step)
            {
                costA += prices[rowA] * price;
                if (two && costB + prices[rowB] * price is var other && other < costA) (costA, wayA) = (other, 1);
                two = false;
            }
            else
            {
                level = Math.Min((int)((ulong)size * per >> 32), 2046);
                var rest = size - level * step;
                // Up to half a step the lower level is always better. Far above it the upper one is, the sooner the larger the levels are.
                var both = rest * 2 > step;
                if (both && rest * 16 > step * (level == 0 ? OneForSure : MoreForSure)) (level, rest, both) = (level + 1, rest - step, false);
                var (a, b) = (costA + Prices.Level(prices, rowA, level) * price, both ? costA + Prices.Level(prices, rowA, level + 1) * price : 0);
                var wayB = 0;
                if (two)
                {
                    var other = costB + Prices.Level(prices, rowB, level) * price;
                    if (other < a) (a, wayA) = (other, 1);
                    if (both && costB + Prices.Level(prices, rowB, level + 1) * price is var more && more < b) (b, wayB) = (more, 1);
                }
                var whole = (long)size * size;
                if (level > 0) a += rest * (long)rest - whole << shift;
                two = both;
                if (both)
                {
                    long miss = step - rest;
                    b += miss * miss - whole << shift;
                    // From two on it makes no difference to what follows how large a level was, so one way is enough.
                    if (level > 1)
                    {
                        two = false;
                        if (b < a) (a, wayA, level) = (b, wayB, level + 1);
                    }
                    else
                    {
                        (chosen[n * 2 + 1], from[n * 2 + 1]) = ((short)(level + 1), (byte)wayB);
                        rowB = next + (level + 1) * Prices.Row;
                        var end = n < 15 ? b + prices[rowB + Prices.End] * price : b;
                        if (end < least) (least, bestEnd, bestWay) = (end, n, 1);
                        costB = b;
                    }
                }
                costA = a;
            }
            (chosen[n * 2], from[n * 2]) = ((short)level, (byte)wayA);
            rowA = next + Math.Min(level, 2) * Prices.Row;
            if (level > 0)
            {
                var end = n < 15 ? costA + prices[rowA + Prices.End] * price : costA;
                if (end < least) (least, bestEnd, bestWay) = (end, n, 0);
            }
            (step, per) = (steps.Others, steps.PerOthers);
        }
        return (bestEnd, bestWay);
    }

    // ---- The file ----

    private byte[]? File(int width, int height, int mostModes)
    {
        var chances = _tokens.Fit(out var updates);
        var header = new Bool(_blocks.Length * 4);
        header.Bits(0, 2);                 // colours as usual, and the decoder has to clamp them
        var counts = new int[4];
        if (_segmentOf is { } map) foreach (var segment in map) counts[segment]++;
        ReadOnlySpan<byte> segmentChances = [Chance(counts[0] + counts[1], counts[2] + counts[3]), Chance(counts[0], counts[1]), Chance(counts[2], counts[3])];
        header.Bit(128, _segmentOf is not null);
        if (_segmentOf is not null)
        {
            header.Bits(0b111, 3);         // which block is in which, and numbers that stand for themselves
            for (var i = 0; i < 4; i++) Optional(i < _segments.Length ? _segments[i].Index : 0, 7);
            for (var i = 0; i < 4; i++) Optional(i < _segments.Length ? Smoothing(_segments[i].Index) : 0, 6);
            foreach (var chance in segmentChances) { header.Bit(128, true); header.Bits(chance, 8); }
        }
        header.Bit(128, false);            // the better of the two filters for edges
        var smoothing = 0;
        foreach (var segment in _segments) smoothing = Math.Max(smoothing, Smoothing(segment.Index));
        header.Bits(smoothing, 6);
        header.Bits(0, 3);
        header.Bit(128, false);            // the same smoothing for all blocks
        header.Bits(0, 2);                 // one part with coefficients
        header.Bits(_segments[0].Index, 7);
        for (var i = 0; i < 5; i++) header.Bit(128, false); // no steps of their own for the kinds of coefficients
        header.Bit(128, false);
        for (var i = 0; i < chances.Length; i++)
        {
            header.Bit(Vp8Tables.CoefficientUpdates[i], updates[i]);
            if (updates[i]) header.Bits(chances[i], 8);
        }
        var empty = 0;
        foreach (var block in _blocks) if (block.Empty) empty++;
        var skip = Math.Clamp((int)(255L * (_blocks.Length - empty) / _blocks.Length), 1, 255);
        header.Bit(128, empty > 0);
        if (empty > 0) header.Bits(skip, 8);
        Modes(header, segmentChances, empty > 0 ? skip : -1);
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

        static byte Chance(int no, int yes) => (byte)(no + yes == 0 ? 255 : Math.Clamp((no * 256L + (no + yes) / 2) / (no + yes), 1, 255));

        void Optional(int value, int bits)
        {
            header.Bit(128, value != 0);
            if (value == 0) return;
            header.Bits(value, bits);
            header.Bit(128, false); // not below zero
        }
    }

    /// <summary>How every macroblock was guessed. With a <paramref name="skip"/> of zero or more it is also said whether there is anything in it.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Modes(Bool header, ReadOnlySpan<byte> segmentChances, int skip)
    {
        var above = new byte[_wide * 4];
        Span<byte> left = stackalloc byte[4];
        for (var i = 0; i < _blocks.Length; i++)
        {
            var x = i % _wide;
            if (x == 0) left.Clear();
            var block = _blocks[i];
            if (_segmentOf is not null)
            {
                var segment = _segmentOf[i];
                header.Bit(segmentChances[0], segment > 1);
                header.Bit(segmentChances[1 + (segment >> 1)], (segment & 1) != 0);
            }
            if (skip >= 0) header.Bit(skip, block.Empty);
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
    }

    /// <summary>How strongly a decoder smooths the edges of blocks.</summary>
    private static int Smoothing(int index) => Math.Clamp(Vp8Tables.AcSteps[index] * SmoothingPart / 64 - 2, 0, 63);

    private const int SmoothingPart = 20;

    // ---- Coefficients as decisions of the arithmetic coder ----

    /// <summary>Every decision in the order of the file, with its place in the table of chances, so that the chances can be fitted before anything is written.</summary>
    private sealed class Tokens(Stack<ushort[]> pages)
    {
        private const int Fixed = 1 << 15; // in place of the place there is a chance

        // The lowest bit of a decision is the answer, and above it lies the place.
        private readonly int[] _counts = new int[2 * Chances];
        // In pages, so that nothing is copied when more comes in. A large photo makes over a hundred million decisions.
        private const int Page = 1 << 16;
        private readonly List<ushort[]> _full = [];
        private readonly List<int> _lengths = [];
        private ushort[] _page = Next(pages);
        private int _count, _blocks, _next = 64;

        public const int Chances = 4 * 8 * 3 * 11;

        private static ushort[] Next(Stack<ushort[]> pages) => pages.TryPop(out var page) ? page : new ushort[Page];

        /// <summary>Gives the pages away. Nothing can be added or written after that.</summary>
        public void Leave()
        {
            foreach (var page in _full) pages.Push(page);
            pages.Push(_page);
            _full.Clear();
        }

        /// <summary>Whether so much has come in that the prices should be looked at again. Asked once for every macroblock.</summary>
        [MethodImpl(Lanes.Hot)]
        public bool Grown(int blocks)
        {
            if (++_blocks < _next) return false;
            _next += Math.Clamp(_blocks, 64, Math.Max(blocks / 8, 64));
            return true;
        }

        /// <summary>One block of levels. Returns 1 when there is anything in it, which is the context for its neighbours.</summary>
        [MethodImpl(Lanes.Hot)]
        public byte Add(int type, int context, int first, ReadOnlySpan<short> levels)
        {
            if (Page - _count < 16 * 24)
            {
                _full.Add(_page);
                _lengths.Add(_count);
                (_page, _count) = (Next(pages), 0);
            }
            ReadOnlySpan<byte> bands = Vp8.Bands;
            var zeros = Vector128.Narrow(Vector128.Equals(Vector128.Create(levels[..8]), default), Vector128.Equals(Vector128.Create(levels.Slice(8, 8)), default)).ExtractMostSignificantBits();
            var end = 32 - BitOperations.LeadingZeroCount(~zeros & 0xFFFF); // behind the last one that is not zero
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Token(int place, bool yes)
        {
            var token = place * 2 + (yes ? 1 : 0);
            _counts[token]++;
            _page[_count++] = (ushort)token;
            return yes;
        }

        private void Raw(int chance, bool yes) => _page[_count++] = (ushort)(Fixed | chance * 2 | (yes ? 1 : 0));

        /// <summary>The chances that make the file smallest, together with what it costs to announce them.</summary>
        public byte[] Fit(out bool[] updates)
        {
            var chances = Vp8Tables.Coefficients.ToArray();
            updates = new bool[Chances];
            for (var i = 0; i < Chances; i++)
            {
                long no = _counts[i * 2], yes = _counts[i * 2 + 1];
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
            for (var i = 0; i < Chances; i++) chances[i] = Fitted(_counts[i * 2] * 256L + Held * chances[i], _counts[i * 2 + 1] * 256L + Held * (256 - chances[i]));
            return chances;
        }

        public byte[] Write(ReadOnlySpan<byte> chances)
        {
            var file = new Bool((int)((_full.Count * (long)Page + _count) / 6) + 64);
            // A decision without its answer to its chance, also for those that bring their own.
            var all = new byte[Fixed / 2 + 256];
            chances.CopyTo(all);
            for (var i = 0; i < 256; i++) all[Fixed / 2 + i] = (byte)i;
            for (var i = 0; i <= _full.Count; i++) file.Many(i < _full.Count ? _full[i].AsSpan(0, _lengths[i]) : _page.AsSpan(0, _count), all);
            return file.End().ToArray();
        }
    }

    /// <summary>What everything costs at the current chances, in 1/256 bits.</summary>
    private sealed class Prices
    {
        private const int Known = 68; // from 67 on only the extra bits differ, and they are added when asked for
        private static readonly ushort[] Extra = BuildExtra();
        private static readonly ushort[] ModePrices = BuildModes();

        /// <summary>In each row, after the levels, what it costs to end here and to go on. A row is made for a band and a context.</summary>
        public const int End = Known, Goes = Known + 1, Row = Known + 2;
        private const int Kind = 8 * 3 * Row;

        /// <summary>Where the rows for the sixteen places start, before the context.</summary>
        public static ReadOnlySpan<ushort> Rows => [0, 3 * Row, 6 * Row, 9 * Row, 18 * Row, 12 * Row, 15 * Row, 18 * Row, 18 * Row, 18 * Row, 18 * Row, 18 * Row, 18 * Row, 18 * Row, 18 * Row, 21 * Row, 0];

        private readonly ushort[] _levels = new ushort[4 * Kind];

        public Prices() => Set(Vp8Tables.Coefficients);

        public ReadOnlySpan<ushort> Of(int type) => _levels.AsSpan(type * Kind, Kind);

        /// <summary>Small modes: mode above, mode to the left, mode.</summary>
        public ushort[] Modes => ModePrices;

        public void Follow(Tokens tokens) => Set(tokens.SoFar());

        /// <summary>One level. After a level that is not zero this includes the decision to go on.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Level(ReadOnlySpan<ushort> prices, int row, int level) => level < Known - 1 ? prices[row + level] : prices[row + Known - 1] + Extra[level];

        [MethodImpl(Lanes.Hot)]
        private void Set(ReadOnlySpan<byte> chances)
        {
            for (var row = 0; row < 4 * 8 * 3; row++)
            {
                var p = chances.Slice(row * 11, 11);
                var into = _levels.AsSpan(row * Row, Row);
                (into[End], into[Goes]) = ((ushort)Bool.Zero(p[0]), (ushort)Bool.One(p[0]));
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
                for (var level = 1; level < Known - 1; level++) into[level] += Extra[level];
            }
        }

        [MethodImpl(Lanes.Hot)]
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
        private static readonly ushort[] Table = BuildTable();

        private static ushort[] BuildTable()
        {
            var table = new ushort[257];
            for (var i = 1; i < table.Length; i++) table[i] = (ushort)Math.Round(256 * Math.Log2(256.0 / i));
            return table;
        }

        private byte[] _bytes = new byte[Math.Max(room, 64)];
        private int _length, _waiting; // bits behind the first eight
        private ulong _low;
        private uint _range = 255;

        /// <summary>What it costs to say no, or yes, when no has this chance of 256.</summary>
        public static int Zero(int chance) => Table[chance];

        public static int One(int chance) => Table[256 - chance];

        public static int Price(int chance, bool yes) => yes ? One(chance) : Zero(chance);

        [MethodImpl(Lanes.Hot)]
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

        /// <summary>The same for many decisions, each with its answer in the lowest bit. No processor can guess the answers, so there is no jump.</summary>
        [MethodImpl(Lanes.Hot)]
        public void Many(ReadOnlySpan<ushort> tokens, ReadOnlySpan<byte> chances)
        {
            var (low, range, waiting) = (_low, _range, _waiting);
            foreach (var token in tokens)
            {
                var split = 1 + ((range - 1) * chances[token >> 1] >> 8);
                var yes = (uint)-(token & 1);
                low += split & yes;
                range = split + (range - 2 * split & yes);
                var shift = BitOperations.LeadingZeroCount(range) - 24;
                range <<= shift;
                low <<= shift;
                waiting += shift;
                if (waiting < 32) continue;
                (_low, _waiting) = (low, waiting);
                Flush();
                (low, waiting) = (_low, _waiting);
            }
            (_low, _range, _waiting) = (low, range, waiting);
        }

        public void Bits(int value, int count)
        {
            for (var i = count - 1; i >= 0; i--) Bit(128, (value >> i & 1) != 0);
        }

        // The upper four bytes are ready, but for a carry that may still run through bytes written before.
        [MethodImpl(Lanes.Hot)]
        private void Flush()
        {
            if (_bytes.Length - _length < 4) Array.Resize(ref _bytes, (int)Math.Min(_bytes.Length * 2L, Array.MaxLength));
            _waiting -= 32;
            var ready = _low >> _waiting + 8;
            _low &= (1ul << _waiting + 8) - 1;
            if (ready >> 32 != 0) Carry();
            BinaryPrimitives.WriteUInt32BigEndian(_bytes.AsSpan(_length), (uint)ready);
            _length += 4;
        }

        [MethodImpl(Lanes.Hot)]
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

        [MethodImpl(Lanes.Hot)]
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
