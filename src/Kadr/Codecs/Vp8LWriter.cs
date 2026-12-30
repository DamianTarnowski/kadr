using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>
/// Writes lossless WebP (VP8L, RFC 9649 section 3): a palette or predictions from the neighbours, then repeated stretches, recent colours and prefix codes
/// fitted to the picture, with codes of their own for parts that differ.
/// </summary>
internal static class Vp8LWriter
{
    public const int MaxSide = 16_384;
    private const int Literals = 256, Lengths = 24, Distances = 40;
    private const int LongestCopy = 4095, FarthestCopy = (1 << 20) - 121; // both together fit 32 bits
    private const int Block = 4, ColourBlock = 5; // predictions are chosen for squares of 16 pixels, colour factors for squares of 32
    private const uint Black = 0xFF000000;

    /// <summary>A stretch copied from some distance back, or, with no distance, pixels written out one by one. Both in one number, as a large picture has many of them.</summary>
    private readonly struct Token(int length, int distance)
    {
        private readonly uint _both = (uint)distance << 12 | (uint)length;

        public int Length => (int)(_both & 0xFFF);

        public int Distance => (int)(_both >> 12);

        public void Deconstruct(out int length, out int distance) => (length, distance) = (Length, Distance);
    }

    // Which of the 120 near places lies (rows up) * 16 + 8 - (columns to the left).
    private static readonly byte[] NearCodes = BuildNearCodes();

    /// <summary>A whole lossless picture: the body of a <c>VP8L</c> chunk. Null when a side is longer than the format can hold.</summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[]? Encode(Pixels picture, CancellationToken ct = default)
    {
        var (width, height, rgba) = picture;
        if (width > MaxSide || height > MaxSide) return null;
        var pixels = new uint[width * height];
        var clear = false;
        for (var i = 0; i < pixels.Length; i++)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(rgba.AsSpan(i * 4));
            pixels[i] = value & 0xFF00FF00 | value >> 16 & 0xFF | (value & 0xFF) << 16;
            clear |= value < Black;
        }
        var file = Encode(pixels, width, height, colour: true, ct, room: 5);
        file[0] = 0x2F;
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(1), (uint)(width - 1) | (uint)(height - 1) << 14 | (clear ? 1u << 28 : 0));
        return file;
    }

    /// <summary>
    /// The stream after signature and size, for which there may be <paramref name="room"/>. Without <paramref name="colour"/> only green counts, as in the
    /// transparency of lossy files. The pixels are worked on in place and are lost.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[] Encode(uint[] pixels, int width, int height, bool colour, CancellationToken ct, int room = 0)
    {
        var palette = Palette(pixels);
        var repeats = Repeats(pixels, width);
        var photo = palette is null && repeats < 0.25;
        var best = photo ? Predicted(pixels, width, height, colour, ct) : palette is null ? Plain(pixels, width, false, ct) : Numbered(pixels, width, height, palette, ct);
        // Drawings and screens are often smallest as they are, or with prediction alone in spite of few colours.
        if (!photo && palette is null && colour) Try(Plain([.. pixels], width, true, ct, best.Plan));
        if (!photo && palette is not { Length: <= 16 } && repeats < 0.75) Try(Predicted(best.Plan.Pixels == pixels ? [.. pixels] : pixels, width, height, colour, ct));
        Picture(best.File, best.Plan, ct);
        return best.File.ToArray(room);

        void Try((Bits File, Plan Plan) other)
        {
            if (other.File.Length * 8 + other.Plan.Size < best.File.Length * 8 + best.Plan.Size) best = other;
        }
    }

    // ---- Transforms ----

    /// <summary>All colours in order, or null when there are more than 256.</summary>
    [MethodImpl(Lanes.Hot)]
    private static uint[]? Palette(ReadOnlySpan<uint> pixels)
    {
        var colours = new HashSet<uint>();
        var last = ~pixels[0];
        foreach (var pixel in pixels)
        {
            if (pixel == last) continue;
            last = pixel;
            if (colours.Add(pixel) && colours.Count > 256) return null;
        }
        return [.. colours.Order()];
    }

    /// <summary>Which part of the pixels equals the one to the left or above.</summary>
    [MethodImpl(Lanes.Hot)]
    private static double Repeats(ReadOnlySpan<uint> pixels, int width)
    {
        var same = 0;
        for (var i = width; i < pixels.Length; i++) if (pixels[i] == pixels[i - 1] || pixels[i] == pixels[i - width]) same++;
        return (double)same / pixels.Length;
    }

    private static (Bits File, Plan Plan) Plain(uint[] pixels, int width, bool lessGreen, CancellationToken ct, Plan? before = null)
    {
        var file = new Bits();
        if (lessGreen)
        {
            LessGreen(pixels);
            file.Write(1 | 2 << 1, 3);
        }
        file.Write(0, 1);
        // Equal colours stay equal without their green.
        return (file, new(pixels, width, before?.Copies ?? Found.In(pixels, width, ct), ct));
    }

    private static (Bits File, Plan Plan) Numbered(ReadOnlySpan<uint> pixels, int width, int height, uint[] palette, CancellationToken ct)
    {
        var numbers = new Dictionary<uint, uint>(palette.Length);
        for (var i = 0; i < palette.Length; i++) numbers[palette[i]] = (uint)i;
        var packing = palette.Length switch { <= 2 => 3, <= 4 => 2, <= 16 => 1, _ => 0 };
        var packed = width + (1 << packing) - 1 >> packing;
        var rows = new uint[packed * height];
        var (last, number) = (palette[0], 0u);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var pixel = pixels[y * width + x];
                if (pixel != last) (last, number) = (pixel, numbers[pixel]);
                rows[y * packed + (x >> packing)] |= Black | number << 8 + (x & (1 << packing) - 1) * (8 >> packing);
            }

        var file = new Bits();
        file.Write(1 | 3 << 1, 3);
        file.Write((uint)palette.Length - 1, 8);
        var steps = new uint[palette.Length];
        for (var i = 0; i < steps.Length; i++) steps[i] = i == 0 ? palette[0] : Subtract(palette[i], palette[i - 1]);
        Picture(file, new(steps, steps.Length, ct), ct);
        file.Write(0, 1);
        return (file, new(rows, packed, Found.In(rows, packed, ct), ct));
    }

    /// <summary>Red and blue as their difference from green.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void LessGreen(Span<uint> pixels)
    {
        foreach (ref var pixel in pixels)
        {
            var green = pixel >> 8 & 0xFF;
            pixel = Subtract(pixel, green << 16 | green);
        }
    }

    private static (Bits File, Plan Plan) Predicted(uint[] pixels, int width, int height, bool colour, CancellationToken ct)
    {
        var file = new Bits();
        if (colour)
        {
            LessGreen(pixels);
            file.Write(1 | 2 << 1, 3);
        }
        file.Write(1 | 0 << 1, 3);
        file.Write(Block - 2, 3);
        Picture(file, new(Predict(pixels, width, height, ct), width + (1 << Block) - 1 >> Block, ct), ct);
        if (colour)
        {
            file.Write(1 | 1 << 1, 3);
            file.Write(ColourBlock - 2, 3);
            Picture(file, new(Colours(pixels, width, height, ct), width + (1 << ColourBlock) - 1 >> ColourBlock, ct), ct);
        }
        file.Write(0, 1);
        // In a small picture nothing is far away, and looking everywhere takes no time.
        return (file, new(pixels, width, pixels.Length < 1 << 16 ? Found.In(pixels, width, ct) : Found.InRest(pixels, width, ct), ct));
    }

    /// <summary>Leaves of every pixel what its neighbours do not foretell. Returns how that was done in every block.</summary>
    [MethodImpl(Lanes.Hot)]
    private static uint[] Predict(uint[] pixels, int width, int height, CancellationToken ct)
    {
        const int Side = 1 << Block, Tried = 4;
        var (across, down) = (width + Side - 1 >> Block, height + Side - 1 >> Block);
        var modes = new uint[across * down];
        // The pixels as they were: the last row of the blocks above, those of this row of blocks, and room for a whole vector at the end.
        var before = new uint[(Side + 1) * width + 4];
        Span<int> sizes = stackalloc int[14];
        var rests = new uint[15 * Side * Side]; // what every prediction leaves of a block, in rows 16 pixels apart
        // What is left of each channel so far, and what it costs. To begin with, the cost grows with the size.
        var (counts, prices) = (new int[1024], new float[1024]);
        for (var i = 0; i < 1024; i++) prices[i] = 1 + 2 * (float)Log2(1 + Math.Abs((int)(sbyte)i));
        for (var row = 0; row < down; row++)
        {
            ct.ThrowIfCancellationRequested();
            var (top, bottom) = (row * Side, Math.Min((row + 1) * Side, height));
            before.AsSpan(Side * width, width).CopyTo(before);
            pixels.AsSpan(top * width, (bottom - top) * width).CopyTo(before.AsSpan(width));
            // The corner is taken as black, the first row looks to the left and the first column up.
            if (row == 0) for (var x = 0; x < width; x++) pixels[x] = Subtract(before[width + x], x == 0 ? Black : before[width + x - 1]);
            for (var y = Math.Max(top, 1); y < bottom; y++) pixels[y * width] = Subtract(before[(y - top + 1) * width], before[(y - top) * width]);
            top = Math.Max(top, 1);
            for (var column = 0; column < across; column++)
            {
                var (left, right) = (Math.Max(column * Side, 1), Math.Min((column + 1) * Side, width));
                if (right <= left || bottom <= top) { modes[row * across + column] = Black | 1 << 8; continue; }
                var (first, count) = ((top - row * Side + 1) * width + left, right - left);
                Sizes(before, first, count, bottom - top, width, sizes, rests);
                // Of those that leave the least, the one whose remains are the cheapest to write.
                var (best, least) = (0, float.MaxValue);
                for (var i = 0; i < Tried; i++)
                {
                    var mode = Smallest(sizes);
                    var nothing = sizes[mode] == 0; // nothing can be better
                    sizes[mode] = int.MaxValue;
                    var trial = rests.AsSpan(mode * Side * Side, Side * Side);
                    var cost = 0f;
                    for (var y = 0; y < bottom - top; y++)
                        foreach (var pixel in trial.Slice(y * Side, count)) cost += prices[pixel & 0xFF] + prices[256 + (pixel >> 8 & 0xFF)] + (prices[512 + (pixel >> 16 & 0xFF)] + prices[768 + (pixel >> 24)]);
                    if (cost < least) (best, least) = (mode, cost);
                    if (nothing) break;
                }
                modes[row * across + column] = Black | (uint)best << 8;
                for (var y = top; y < bottom; y++)
                {
                    var line = rests.AsSpan((best * Side + y - top) * Side, count);
                    line.CopyTo(pixels.AsSpan(y * width + left));
                    foreach (var pixel in line)
                    {
                        counts[pixel & 0xFF]++;
                        counts[256 + (pixel >> 8 & 0xFF)]++;
                        counts[512 + (pixel >> 16 & 0xFF)]++;
                        counts[768 + (pixel >> 24)]++;
                    }
                }
            }
            for (var i = 0; i < 1024; i += 256) Counts.Price(counts.AsSpan(i, 256), prices.AsSpan(i, 256));
        }
        return modes;
    }

    [MethodImpl(Lanes.Hot)]
    private static int Smallest(ReadOnlySpan<int> sizes)
    {
        var best = 0;
        for (var i = 1; i < sizes.Length; i++) if (sizes[i] < sizes[best]) best = i;
        return best;
    }

    /// <summary>How much each of the 13 predictions leaves of a block, all in one go, as they share the neighbours.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Sizes(ReadOnlySpan<uint> pixels, int at, int count, int rows, int width, Span<int> sizes, Span<uint> rests)
    {
        const int Whole = 1 << 2 * Block;
        Span<Vector128<int>> sums = stackalloc Vector128<int>[14];
        sums.Clear();
        for (; rows > 0; rows--, at += width, rests = rests[(1 << Block)..])
        {
            var line = pixels.Slice(at - 1, count + 4);
            var over = pixels.Slice(at - width - 1, count + 5);
            for (var i = 0; i < count; i += 4)
            {
                var here = Vector128.Create(line.Slice(i + 1, 4)).AsByte();
                var left = Vector128.Create(line.Slice(i, 4)).AsByte();
                var corner = Vector128.Create(over.Slice(i, 4)).AsByte();
                var above = Vector128.Create(over.Slice(i + 1, 4)).AsByte();
                var right = Vector128.Create(over.Slice(i + 2, 4)).AsByte();
                // Beyond the end of the block nothing counts.
                var part = Vector128.LessThan(Vector128.Create(0, 1, 2, 3), Vector128.Create(count - i)).AsByte();
                Add(ref sums[1], here - Guess(left, above, corner, right, 1), part, rests.Slice(1 * Whole + i, 4));
                Add(ref sums[2], here - Guess(left, above, corner, right, 2), part, rests.Slice(2 * Whole + i, 4));
                Add(ref sums[3], here - Guess(left, above, corner, right, 3), part, rests.Slice(3 * Whole + i, 4));
                Add(ref sums[4], here - Guess(left, above, corner, right, 4), part, rests.Slice(4 * Whole + i, 4));
                Add(ref sums[5], here - Guess(left, above, corner, right, 5), part, rests.Slice(5 * Whole + i, 4));
                Add(ref sums[6], here - Guess(left, above, corner, right, 6), part, rests.Slice(6 * Whole + i, 4));
                Add(ref sums[7], here - Guess(left, above, corner, right, 7), part, rests.Slice(7 * Whole + i, 4));
                Add(ref sums[8], here - Guess(left, above, corner, right, 8), part, rests.Slice(8 * Whole + i, 4));
                Add(ref sums[9], here - Guess(left, above, corner, right, 9), part, rests.Slice(9 * Whole + i, 4));
                Add(ref sums[10], here - Guess(left, above, corner, right, 10), part, rests.Slice(10 * Whole + i, 4));
                Add(ref sums[11], here - Guess(left, above, corner, right, 11), part, rests.Slice(11 * Whole + i, 4));
                Add(ref sums[12], here - Guess(left, above, corner, right, 12), part, rests.Slice(12 * Whole + i, 4));
                Add(ref sums[13], here - Guess(left, above, corner, right, 13), part, rests.Slice(13 * Whole + i, 4));
            }
        }
        sizes[0] = int.MaxValue;
        for (var mode = 1; mode < 14; mode++) sizes[mode] = Vector128.Sum(sums[mode]);

        // Small steps up and down count the same.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Add(ref Vector128<int> sum, Vector128<byte> rest, Vector128<byte> part, Span<uint> into)
        {
            rest.AsUInt32().CopyTo(into);
            sum += Lanes.SumBytes(Vector128.Min(rest, Vector128<byte>.Zero - rest) & part);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Guess(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right, int mode)
    {
        switch (mode)
        {
            case 1: return left;
            case 2: return above;
            case 3: return right;
            case 4: return corner;
            case 5: return Mean(Mean(left, right), above);
            case 6: return Mean(left, corner);
            case 7: return Mean(left, above);
            case 8: return Mean(corner, above);
            case 9: return Mean(above, right);
            case 10: return Mean(Mean(left, corner), Mean(above, right));
            case 11:
                var closer = Vector128.LessThan(PerPixel(above, corner), PerPixel(left, corner)).AsByte();
                return Vector128.ConditionalSelect(closer, left, above);
            case 12:
                return Lanes.Pack(Low(left) + Low(above) - Low(corner), High(left) + High(above) - High(corner));
            default:
                var mean = Mean(left, above);
                return Lanes.Pack(Further(Low(mean), Low(corner)), Further(High(mean), High(corner)));
        }

        static Vector128<byte> Mean(Vector128<byte> a, Vector128<byte> b) => (a & b) + ((a ^ b) >>> 1 & Vector128.Create((byte)0x7F));

        static Vector128<short> Low(Vector128<byte> value) => Vector128.WidenLower(value).AsInt16();

        static Vector128<short> High(Vector128<byte> value) => Vector128.WidenUpper(value).AsInt16();

        static Vector128<short> Further(Vector128<short> mean, Vector128<short> corner)
        {
            var half = mean - corner;
            return mean + (half + (half >>> 15) >> 1); // halves round towards zero
        }

        static Vector128<int> PerPixel(Vector128<byte> a, Vector128<byte> b)
        {
            var apart = (Vector128.Max(a, b) - Vector128.Min(a, b)).AsUInt32();
            var two = (apart & Vector128.Create(0x00FF00FFu)) + (apart >>> 8 & Vector128.Create(0x00FF00FFu));
            return ((two & Vector128.Create(0xFFFFu)) + (two >>> 16)).AsInt32();
        }
    }

    /// <summary>Takes from red and blue what follows from green, and from blue what follows from red. Returns the factors of every block.</summary>
    [MethodImpl(Lanes.Hot)]
    private static uint[] Colours(Span<uint> pixels, int width, int height, CancellationToken ct)
    {
        const int Side = 1 << ColourBlock;
        var (across, down) = (width + Side - 1 >> ColourBlock, height + Side - 1 >> ColourBlock);
        var factors = new uint[across * down];
        var (reds, greens, blues) = (new short[Side * Side], new short[Side * Side], new short[Side * Side]);
        for (var row = 0; row < down; row++)
        {
            ct.ThrowIfCancellationRequested();
            for (var column = 0; column < across; column++)
            {
                var (left, wide) = (column * Side, Math.Min(Side, width - column * Side));
                var count = 0;
                for (var y = row * Side; y < Math.Min((row + 1) * Side, height); y++)
                    foreach (var pixel in pixels.Slice(y * width + left, wide)) (reds[count], greens[count], blues[count++]) = ((sbyte)(pixel >> 16), (sbyte)(pixel >> 8), (sbyte)pixel);
                // Whole vectors: what is left over from the block before is a few pixels of the same picture.
                var used = count + 7 & ~7;
                var greenToRed = Factor(reds.AsSpan(0, used), greens);
                var greenToBlue = Factor(blues.AsSpan(0, used), greens);
                for (var i = 0; i < used; i++) blues[i] = (sbyte)(blues[i] - (greenToBlue * greens[i] >> 5));
                var redToBlue = Factor(blues.AsSpan(0, used), reds);
                factors[row * across + column] = Black | (uint)(byte)redToBlue << 16 | (uint)(byte)greenToBlue << 8 | (byte)greenToRed;
                if ((greenToRed | greenToBlue | redToBlue) == 0) continue;
                for (var y = row * Side; y < Math.Min((row + 1) * Side, height); y++)
                    foreach (ref var pixel in pixels.Slice(y * width + left, wide))
                    {
                        int green = (sbyte)(pixel >> 8), red = (sbyte)(pixel >> 16);
                        var newRed = (byte)((pixel >> 16) - (greenToRed * green >> 5));
                        var newBlue = (byte)(pixel - (greenToBlue * green >> 5) - (redToBlue * red >> 5));
                        pixel = pixel & 0xFF00FF00 | (uint)newRed << 16 | newBlue;
                    }
            }
        }
        return factors;
    }

    /// <summary>The factor, in 32nds, of <paramref name="cause"/> that leaves the least of <paramref name="values"/>.</summary>
    [MethodImpl(Lanes.Hot)]
    private static int Factor(ReadOnlySpan<short> values, ReadOnlySpan<short> cause)
    {
        var (best, least) = (0, Left(values, cause, 0));
        for (var step = 16; step > 0; step >>= 1)
        {
            var (up, down) = (Left(values, cause, best + step), Left(values, cause, best - step));
            if (up < least && up <= down) (best, least) = (best + step, up);
            else if (down < least) (best, least) = (best - step, down);
        }
        return best;

        static int Left(ReadOnlySpan<short> values, ReadOnlySpan<short> cause, int factor)
        {
            var sum = Vector128<int>.Zero;
            var by = Vector128.Create((short)factor);
            for (var i = 0; i + 8 <= values.Length; i += 8)
            {
                var rest = Vector128.Create(values.Slice(i, 8)) - (Vector128.Create(cause.Slice(i, 8)) * by >> 5);
                rest = rest << 8 >> 8; // the format keeps the lowest byte
                sum += Lanes.SumPairs(Vector128.Abs(rest), Vector128<short>.One);
            }
            return Vector128.Sum(sum);
        }
    }

    // ---- Coding ----

    /// <summary>A picture ready to be coded, with a first guess at its size. Only the main picture has recent colours and several sets of codes.</summary>
    private sealed class Plan
    {
        /// <summary>A small picture: a palette or the settings of blocks.</summary>
        public Plan(uint[] pixels, int width, CancellationToken ct)
        {
            (Pixels, Width, Copies) = (pixels, width, Found.In(pixels, width, ct));
            Tokens = Longest(Copies, pixels.Length);
            Prices = new(new Symbols(Tokens, pixels, width, 0).Count(out var extra), extra, 0);
        }

        /// <summary>The main picture.</summary>
        public Plan(uint[] pixels, int width, Found copies, CancellationToken ct)
        {
            (Pixels, Width, Main, Copies) = (pixels, width, true, copies);
            Tokens = Longest(copies, pixels.Length);
            Prices = Recents(Tokens, pixels, width, ct);
        }

        public uint[] Pixels { get; }

        public int Width { get; }

        public bool Main { get; }

        public Found Copies { get; }

        /// <summary>The first guess.</summary>
        public List<Token> Tokens { get; }

        /// <summary>What everything costs in it, with the size of the memory for recent colours that suits the picture best.</summary>
        public Counts Prices { get; }

        public double Size => Prices.Size;
    }

    /// <summary>One entropy-coded picture: the main one, a palette or the settings of blocks.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Picture(Bits file, Plan plan, CancellationToken ct)
    {
        var (pixels, width, main, cacheBits) = (plan.Pixels, plan.Width, plan.Main, plan.Prices.CacheBits);
        var (tokens, prices) = (plan.Tokens, plan.Prices);
        for (var round = 0; round < 3; round++)
        {
            // Now that the price of everything is roughly known, take the cheapest way through. When that changes much, the prices do too.
            var again = Cheapest(plan.Copies, pixels, width, prices, ct);
            var better = new Counts(new Symbols(again, pixels, width, cacheBits).Count(out var extra), extra, cacheBits);
            if (better.Size >= prices.Size) break;
            var much = better.Size < prices.Size * 0.99;
            (tokens, prices) = (again, better);
            if (!much) break;
        }
        file.Write(cacheBits > 0 ? 1u : 0, 1);
        if (cacheBits > 0) file.Write((uint)cacheBits, 4);
        var symbols = new Symbols(tokens, pixels, width, cacheBits);
        var groups = Groups.Find(symbols, width, pixels.Length / width, main, ct);
        if (main)
        {
            file.Write(groups.All.Length > 1 ? 1u : 0, 1);
            if (groups.All.Length > 1)
            {
                file.Write((uint)groups.Bits - 2, 3);
                Picture(file, new(Array.ConvertAll(groups.OfBlock, g => Black | (uint)g << 8), width + (1 << groups.Bits) - 1 >> groups.Bits, ct), ct);
            }
        }
        var codes = new uint[groups.All.Length][];
        for (var i = 0; i < codes.Length; i++)
        {
            codes[i] = new uint[symbols.Size];
            for (var kind = 0; kind < 5; kind++) WriteCode(file, groups.All[i].AsSpan(symbols.Kind(kind)), codes[i].AsSpan(symbols.Kind(kind)));
        }
        var writer = new Writer(file, codes, groups.OfBlock, new(width, groups.Bits), symbols.Size);
        symbols.Each(ref writer);
    }

    /// <summary>Tries every size of the memory for recent colours, and gives the prices with the best. Only what is named instead of written out is counted anew.</summary>
    [MethodImpl(Lanes.Hot)]
    private static Counts Recents(List<Token> tokens, ReadOnlySpan<uint> pixels, int width, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ReadOnlySpan<int> sizes = [2, 5, 8, 10];
        var plain = new Symbols(tokens, pixels, width, 0).Count(out var extra);
        var best = new Counts(plain, extra, 0);
        var (caches, counts) = (new uint[sizes.Length][], new int[sizes.Length][]);
        for (var i = 0; i < sizes.Length; i++)
        {
            (caches[i], counts[i]) = (new uint[1 << sizes[i]], new int[Symbols.Greens(sizes[i]) + 3 * Literals + Distances]);
            plain.AsSpan(0, Literals + Lengths).CopyTo(counts[i]);
            plain.AsSpan(Literals + Lengths).CopyTo(counts[i].AsSpan(Symbols.Greens(sizes[i])));
        }
        for (var i = 0; i < sizes.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (cache, count, greens, bits, at) = (caches[i], counts[i], Symbols.Greens(sizes[i]), sizes[i], 0);
            foreach (var (length, back) in tokens)
            {
                foreach (var pixel in pixels.Slice(at, length))
                {
                    var slot = Symbols.Slot(pixel, bits);
                    if (cache[slot] != pixel) cache[slot] = pixel;
                    else if (back == 0)
                    {
                        // Named, not written out.
                        count[Literals + Lengths + slot]++;
                        count[pixel >> 8 & 0xFF]--;
                        count[greens + (pixel >> 16 & 0xFF)]--;
                        count[greens + Literals + (pixel & 0xFF)]--;
                        count[greens + 2 * Literals + (pixel >> 24)]--;
                    }
                }
                at += length;
            }
            if (new Counts(count, extra, bits) is var other && other.Size < best.Size) best = other;
        }
        return best;
    }

    private struct Writer(Bits file, uint[][] codes, int[] ofBlock, Place place, int size) : IVisitor
    {
        private readonly int _greens = size - 3 * Literals - Distances;

        [MethodImpl(Lanes.Hot)]
        public void Pixel(int at, uint pixel)
        {
            var code = Codes(at);
            file.Codes(code[pixel >> 8 & 0xFF], code[_greens + (pixel >> 16 & 0xFF)]);
            file.Codes(code[_greens + Literals + (pixel & 0xFF)], code[_greens + 2 * Literals + (pixel >> 24)]);
        }

        public void Recent(int at, int slot) => file.Code(Codes(at)[Literals + Lengths + slot]);

        [MethodImpl(Lanes.Hot)]
        public void Copy(int at, int length, int distance)
        {
            var code = Codes(at);
            var (symbol, extra, bits) = Split(length);
            file.Code(code[Literals + symbol]);
            file.Write(extra, bits);
            (symbol, extra, bits) = Split(distance);
            file.Code(code[_greens + 3 * Literals + symbol]);
            file.Write(extra, bits);
        }

        private uint[] Codes(int at) => codes.Length == 1 ? codes[0] : codes[ofBlock[place.Block(at)]];
    }

    /// <summary>Tells the block of a pixel to one who goes through the picture in order.</summary>
    private struct Place(int width, int bits)
    {
        private readonly int _across = width + (1 << bits) - 1 >> bits;
        private int _block, _end;

        [MethodImpl(Lanes.Hot)]
        public int Block(int at)
        {
            if (at < _end) return _block;
            var (y, x) = Math.DivRem(at, width);
            _block = (y >> bits) * _across + (x >> bits);
            _end = at - x + Math.Min(((x >> bits) + 1) << bits, width);
            return _block;
        }
    }

    /// <summary>
    /// For every pixel the longest stretch from there on that came up before, as distance * 4096 + length. Kept only where it is not simply the one of the
    /// pixel before going on, because one number for every pixel would take as much memory as the picture.
    /// </summary>
    private sealed class Found(int count)
    {
        private readonly ulong[] _starts = new ulong[(count >> 6) + 1];
        private readonly List<uint> _copies = [];

        /// <summary>
        /// Found by a hash of two pixels and a chain of the places where it was seen. Among equal pixels the hash is that of the colour and how long it goes on,
        /// or an even background would hide everything.
        /// </summary>
        [MethodImpl(Lanes.Hot)]
        public static Found In(ReadOnlySpan<uint> pixels, int width, CancellationToken ct)
        {
            const int HashBits = 16, MostTries = 16, Good = 128, GoodEnough = 1024, Far = 4096;
            var found = new Found(pixels.Length);
            // The chain needs to reach no further back than a copy does.
            var (seen, before) = (new int[1 << HashBits], new int[Math.Min((int)BitOperations.RoundUpToPowerOf2((uint)pixels.Length), 1 << 20)]);
            var last = before.Length - 1;
            Array.Fill(seen, -1);
            var (length, back, even, known) = (0, 0, 0, 0u);
            for (var at = 0; at + 1 < pixels.Length; at++)
            {
                if ((at & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                if (even > 0) even--;
                else if (pixels[at + 1] == pixels[at])
                {
                    even = pixels[at..].IndexOfAnyExcept(pixels[at]) - 1;
                    if (even < 0) even = pixels.Length - at - 1;
                }
                var hash = (int)((pixels[at] * 0x9E3779B1 ^ (even > 0 ? (uint)Math.Min(even, LongestCopy) * 0xC2B2AE35 + 1 : pixels[at + 1] * 0x85EBCA77)) >> 32 - HashBits);
                // What was found one pixel earlier goes on here.
                (length, back) = length > 2 ? (length - 1, back) : (0, 0);
                if (length < GoodEnough)
                {
                    NextToIt(pixels, at, width, ref length, ref back);
                    // The way to a far place takes more bits, so a copy from there has to be longer by two.
                    var place = seen[hash];
                    for (var tries = length < Good ? MostTries : 4; place >= 0 && at - place <= FarthestCopy && tries > 0 && length < GoodEnough; place = before[place & last], tries--)
                        Try(pixels, at, place, at - place > Far ? 2 : 1, ref length, ref back);
                }
                known = found.Add(at, known, length, back);
                (before[at & last], seen[hash]) = (seen[hash], at);
            }
            return found;
        }

        /// <summary>
        /// The same for what prediction leaves of a picture. That hardly ever repeats except next to itself, and short copies from afar cost more than the pixels.
        /// So only the last place with the same four pixels is looked at. It is kept with a part of their hash, which tells most others apart at once.
        /// </summary>
        [MethodImpl(Lanes.Hot)]
        public static Found InRest(ReadOnlySpan<uint> pixels, int width, CancellationToken ct)
        {
            const int HashBits = 16, GoodEnough = 128, Gain = 8;
            const ulong Part = 0xFFFFFFFF00000000;
            var found = new Found(pixels.Length);
            var seen = new ulong[1 << HashBits];
            var (length, back, known) = (0, 0, 0u);
            for (var at = 0; at + 4 <= pixels.Length; at++)
            {
                if ((at & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                (length, back) = length > 2 ? (length - 1, back) : (0, 0);
                if (length < GoodEnough) NextToIt(pixels, at, width, ref length, ref back);
                var four = pixels.Slice(at, 4);
                var hash = ((four[0] | (ulong)four[1] << 32) * 0x9E3779B97F4A7C15 ^ (four[2] | (ulong)four[3] << 32)) * 0xC2B2AE3D27D4EB4F;
                ref var last = ref seen[hash >> 64 - HashBits];
                var place = (int)(uint)last;
                if (((last ^ hash) & Part) == 0 && place < at && at - place <= FarthestCopy && length < GoodEnough) Try(pixels, at, place, Gain, ref length, ref back);
                last = hash & Part | (uint)at;
                known = found.Add(at, known, length, back);
            }
            return found;
        }

        /// <summary>The pixel to the left and the one above are the cheapest to name.</summary>
        private static void NextToIt(ReadOnlySpan<uint> pixels, int at, int width, ref int length, ref int back)
        {
            if (at > 0) Try(pixels, at, at - 1, 1, ref length, ref back);
            if (at >= width) Try(pixels, at, at - width, 1, ref length, ref back);
        }

        /// <summary>Takes a copy from this place when it is longer than the one at hand by <paramref name="gain"/> or more.</summary>
        [MethodImpl(Lanes.Hot)]
        private static void Try(ReadOnlySpan<uint> pixels, int at, int place, int gain, ref int length, ref int back)
        {
            var most = Math.Min(LongestCopy, pixels.Length - at);
            var needed = length + gain;
            if (needed > most || pixels[place + needed - 1] != pixels[at + needed - 1] || pixels[place] != pixels[at]) return;
            var same = pixels.Slice(place, most).CommonPrefixLength(pixels.Slice(at, most));
            if (same >= needed) (length, back) = (same, at - place);
        }

        [MethodImpl(Lanes.Hot)]
        private uint Add(int at, uint known, int length, int back)
        {
            var copy = length >= 2 ? (uint)back << 12 | (uint)length : 0;
            if (copy == Next(known)) return copy;
            _starts[at >> 6] |= 1UL << at;
            _copies.Add(copy);
            return copy;
        }

        private static uint Next(uint copy) => (copy & 0xFFF) > 2 ? copy - 1 : 0;

        /// <summary>Gives the copies of one pixel after the other, from the first on. After the last there are none.</summary>
        public struct Reader(Found found)
        {
            private int _at, _next;
            private uint _copy;

            public uint Read()
            {
                _copy = Next(_copy);
                if (_at >> 6 < found._starts.Length && (found._starts[_at >> 6] >> _at & 1) != 0) _copy = found._copies[_next++];
                _at++;
                return _copy;
            }
        }
    }

    /// <summary>The way through a picture as it is found. Pixels written out one after another are kept together.</summary>
    private readonly struct Way()
    {
        public List<Token> Tokens { get; } = [];

        public void Add(int length, int distance)
        {
            if (distance == 0 && Tokens.Count > 0 && Tokens[^1] is { Distance: 0, Length: < LongestCopy } last) Tokens[^1] = new(last.Length + 1, 0);
            else Tokens.Add(new(length, distance));
        }
    }

    /// <summary>The first guess: every copy of three pixels or more, unless a longer one starts at the next pixel.</summary>
    [MethodImpl(Lanes.Hot)]
    private static List<Token> Longest(Found copies, int count)
    {
        var way = new Way();
        var reader = new Found.Reader(copies);
        var copy = reader.Read();
        for (var at = 0; at < count;)
        {
            var next = reader.Read();
            var length = (int)(copy & 0xFFF);
            if (length >= 3 && (next & 0xFFF) <= length)
            {
                way.Add(length, (int)(copy >> 12));
                at += length;
                for (; length > 1; length--) next = reader.Read();
            }
            else
            {
                way.Add(1, 0);
                at++;
            }
            copy = next;
        }
        return way.Tokens;
    }

    /// <summary>The cheapest way through the picture at the given prices, stretch by stretch. A copy is the longest one, one from the left or one from above.</summary>
    [MethodImpl(Lanes.Hot)]
    private static List<Token> Cheapest(Found copies, ReadOnlySpan<uint> pixels, int width, Counts prices, CancellationToken ct)
    {
        var stretch = Math.Min(1 << 16, pixels.Length);
        var way = new Way();
        var reader = new Found.Reader(copies);
        // How far the pixels go on like those one to the left and one above, and the best step to every place, as distance * 4096 + length.
        var (lefts, aboves, cost, step) = (new int[stretch + 1], new int[stretch + 1], new float[stretch + 1], new uint[stretch + 1]);
        var path = new List<uint>();
        var cache = new uint[1 << prices.CacheBits];
        var (left, above) = (prices.Distance(Near(1, width)), prices.Distance(Near(width, width)));
        for (var start = 0; start < pixels.Length; start += stretch)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(stretch, pixels.Length - start);
            var line = pixels.Slice(start, count);
            for (var i = count - 1; i >= 0; i--)
            {
                var at = start + i;
                lefts[i] = at >= 1 && line[i] == pixels[at - 1] ? Math.Min(i + 1 < count ? lefts[i + 1] + 1 : 1, LongestCopy) : 0;
                aboves[i] = at >= width && line[i] == pixels[at - width] ? Math.Min(i + 1 < count ? aboves[i + 1] + 1 : 1, LongestCopy) : 0;
            }
            Array.Fill(cost, float.MaxValue);
            cost[0] = 0;
            var (last, price) = (0, 0f);
            for (var i = 0; i < line.Length; i++)
            {
                var one = cost[i] + prices.Pixel(line[i], cache);
                if (one < cost[i + 1]) (cost[i + 1], step[i + 1]) = (one, 1);
                var copy = reader.Read();
                var back = (int)(copy >> 12);
                if (copy != 0)
                {
                    // Where a copy only goes on and it was no cheaper to get here, it had better begin earlier.
                    var late = i > 0 && cost[i] >= cost[i - 1];
                    if (back != last) price = prices.Distance(Near(back, width));
                    var length = Math.Min((int)(copy & 0xFFF), count - i);
                    Copy(cost.AsSpan(i, length + 1), step.AsSpan(i, length + 1), prices.OfLengths, back, price, late && back == last);
                    if (back != 1 && lefts[i] > 1) Copy(cost.AsSpan(i, lefts[i] + 1), step.AsSpan(i, lefts[i] + 1), prices.OfLengths, 1, left, late && lefts[i - 1] > 0);
                    if (back != width && aboves[i] > 1) Copy(cost.AsSpan(i, aboves[i] + 1), step.AsSpan(i, aboves[i] + 1), prices.OfLengths, width, above, late && aboves[i - 1] > 0);
                }
                last = back;
            }
            path.Clear();
            for (var i = count; i > 0; i -= (int)(step[i] & 0xFFF)) path.Add(step[i]);
            for (var i = path.Count - 1; i >= 0; i--) way.Add((int)(path[i] & 0xFFF), (int)(path[i] >> 12));
        }
        return way.Tokens;

        static void Copy(Span<float> cost, Span<uint> step, ReadOnlySpan<float> lengths, int back, float distance, bool late)
        {
            var length = cost.Length - 1;
            // Lengths that are written with the same symbol cost the same, so only the longest of them counts. A late start pays only when it saves a symbol.
            if (length < 2 || late && !IsLengthEnd[length]) return;
            var (price, named) = (cost[0] + distance, (uint)back << 12);
            if (!late)
                foreach (var end in LengthEnds)
                {
                    if (end >= length) break;
                    var whole = price + lengths[end];
                    if (whole < cost[end]) (cost[end], step[end]) = (whole, named | (uint)end);
                }
            if (price + lengths[length] < cost[length]) (cost[length], step[length]) = (price + lengths[length], named | (uint)length);
        }
    }

    // The longest lengths of every symbol, from two pixels on.
    private static ReadOnlySpan<int> LengthEnds => [2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 256, 384, 512, 768, 1024, 1536, 2048, 3072, LongestCopy];

    private static readonly bool[] IsLengthEnd = [.. Enumerable.Range(0, LongestCopy + 1).Select(length => LengthEnds.Contains(length))];

    /// <summary>A distance the way it is stored: near places have short numbers of their own.</summary>
    [MethodImpl(Lanes.Hot)]
    private static int Near(int back, int width)
    {
        var (up, left) = (back / width, back % width);
        if (up < 8 && left <= 8 && NearCodes[up * 16 + 8 - left] is > 0 and var code) return code;
        // A little to the right in a higher row.
        if (up < 7 && width - left < 8 && NearCodes[(up + 1) * 16 + 8 + width - left] is > 0 and var other) return other;
        return back + 120;
    }

    [MethodImpl(Lanes.Hot)]
    private static byte[] BuildNearCodes()
    {
        var codes = new byte[128];
        for (var i = 0; i < Vp8L.Near.Length; i++) codes[Vp8L.Near[i]] = (byte)(i + 1);
        return codes;
    }

    /// <summary>Lengths and distances are stored as a rough size and the bits that make it exact.</summary>
    private static (int Symbol, uint Extra, int Bits) Split(int value)
    {
        if (value <= 4) return (value - 1, 0, 0);
        var rest = (uint)value - 1;
        var highest = BitOperations.Log2(rest);
        return (2 * highest + (int)(rest >> highest - 1 & 1), rest & (1u << highest - 1) - 1, highest - 1);
    }

    // Channel by channel, with nothing borrowed from one to the next.
    private static uint Subtract(uint a, uint b) => (a | 0x00FF00FF) - (b & 0xFF00FF00) & 0xFF00FF00 | (a | 0xFF00FF00) - (b & 0x00FF00FF) & 0x00FF00FF;

    /// <summary>The logarithm to base 2, the same on every machine to the last bit, which the one of the system is not.</summary>
    private static double Log2(int value) => value < SmallLogs.Length ? SmallLogs[value] : FullLog2(value);

    private static readonly double[] SmallLogs = [0, .. Enumerable.Range(1, 1023).Select(FullLog2)];

    [MethodImpl(Lanes.Hot)]
    private static double FullLog2(int value)
    {
        var whole = BitOperations.Log2((uint)value);
        var rest = value / (double)(1L << whole);
        if (rest > 1.4142135623730951) (rest, whole) = (rest / 2, whole + 1);
        // The series of the inverse hyperbolic tangent. What is cut off is less than 10^-11.
        var part = (rest - 1) / (rest + 1);
        var square = part * part;
        return whole + 2.8853900817779268 * part * (1 + square * (1 / 3d + square * (1 / 5d + square * (1 / 7d + square * (1 / 9d + square * (1 / 11d + square / 13))))));
    }

    /// <summary>One who goes through the picture symbol by symbol.</summary>
    private interface IVisitor
    {
        /// <summary>A pixel written out.</summary>
        void Pixel(int at, uint pixel);

        /// <summary>A pixel that is among the recent ones.</summary>
        void Recent(int at, int slot);

        /// <summary>A copy, with its distance the way it is stored.</summary>
        void Copy(int at, int length, int distance);
    }

    /// <summary>
    /// The picture as symbols. The five codes lie one after another in one numbering: green with lengths and recent colours, red, blue, alpha, distances.
    /// </summary>
    private readonly ref struct Symbols(List<Token> tokens, ReadOnlySpan<uint> pixels, int width, int cacheBits)
    {
        private readonly ReadOnlySpan<uint> _pixels = pixels;
        private readonly int _greens = Greens(cacheBits);

        public int Size => _greens + 3 * Literals + Distances;

        public Range Kind(int kind) => Kind(kind, _greens);

        public static Range Kind(int kind, int greens) => kind == 0 ? ..greens : (greens + (kind - 1) * Literals)..(greens + (kind == 4 ? 3 * Literals + Distances : kind * Literals));

        public static int Greens(int cacheBits) => Literals + Lengths + (cacheBits > 0 ? 1 << cacheBits : 0);

        public static int Slot(uint pixel, int bits) => (int)(pixel * 0x1E35A7BD >> 32 - bits);

        [MethodImpl(Lanes.Hot)]
        public int[] Count(out long extra)
        {
            var counter = new Counter(new int[Size], _greens);
            Each(ref counter);
            extra = counter.Extra;
            return counter.Counts;
        }

        public void Each<T>(ref T visitor) where T : struct, IVisitor
        {
            var cache = new uint[1 << cacheBits];
            var at = 0;
            foreach (var (length, back) in tokens)
            {
                var stretch = _pixels.Slice(at, length);
                if (back > 0)
                {
                    visitor.Copy(at, length, Near(back, width));
                    if (cacheBits > 0) foreach (var pixel in stretch) cache[Slot(pixel, cacheBits)] = pixel;
                }
                else if (cacheBits == 0) for (var i = 0; i < stretch.Length; i++) visitor.Pixel(at + i, stretch[i]);
                else
                    for (var i = 0; i < stretch.Length; i++)
                    {
                        var (pixel, slot) = (stretch[i], Slot(stretch[i], cacheBits));
                        if (cache[slot] == pixel) visitor.Recent(at + i, slot);
                        else
                        {
                            cache[slot] = pixel;
                            visitor.Pixel(at + i, pixel);
                        }
                    }
                at += length;
            }
        }
    }

    private struct Counter(int[] counts, int greens) : IVisitor
    {
        public long Extra;

        public readonly int[] Counts => counts;

        [MethodImpl(Lanes.Hot)]
        public readonly void Pixel(int at, uint pixel)
        {
            counts[pixel >> 8 & 0xFF]++;
            counts[greens + (pixel >> 16 & 0xFF)]++;
            counts[greens + Literals + (pixel & 0xFF)]++;
            counts[greens + 2 * Literals + (pixel >> 24)]++;
        }

        public readonly void Recent(int at, int slot) => counts[Literals + Lengths + slot]++;

        [MethodImpl(Lanes.Hot)]
        public void Copy(int at, int length, int distance)
        {
            var (first, _, bits) = Split(length);
            var (second, _, more) = Split(distance);
            counts[Literals + first]++;
            counts[greens + 3 * Literals + second]++;
            Extra += bits + more;
        }
    }

    /// <summary>What each symbol costs in bits, and what the whole picture does.</summary>
    private sealed class Counts
    {
        private readonly float[] _prices, _lengths = new float[LongestCopy + 1];
        private readonly int _greens, _distances;

        public Counts(int[] counts, long extra, int cacheBits)
        {
            (CacheBits, _greens) = (cacheBits, Symbols.Greens(cacheBits));
            _distances = _greens + 3 * Literals;
            _prices = new float[counts.Length];
            Size = extra;
            for (var kind = 0; kind < 5; kind++) Size += Price(counts.AsSpan(Symbols.Kind(kind, _greens)), _prices.AsSpan(Symbols.Kind(kind, _greens)));
            for (var length = 1; length < _lengths.Length; length++)
            {
                var (symbol, _, bits) = Split(length);
                _lengths[length] = _prices[Literals + symbol] + bits;
            }
        }

        public int CacheBits { get; }

        /// <summary>About how many bits the picture takes.</summary>
        public double Size { get; }

        /// <summary>The price of every symbol of one code, if there is room for it. Returns that of all together, with the code itself.</summary>
        [MethodImpl(Lanes.Hot)]
        public static double Price(ReadOnlySpan<int> counts, Span<float> prices)
        {
            var total = 0L;
            var (used, gaps, wide, next, saved, most) = (0, 0, 0, 0, 0.0, 0);
            for (var i = 0; i < counts.Length; i++)
            {
                var count = counts[i];
                if (count == 0) continue;
                if (i > next) gaps++;
                if (i > next + 10) wide++;
                (total, used, next) = (total + count, used + 1, i + 1);
                saved += count * Log2(count);
                if (count > counts[most]) most = i;
            }
            // No symbol takes less than a bit. One that makes up more than half of all takes just that, and the others share the other half.
            var often = used > 1 && counts[most] > total - counts[most];
            var shared = often ? total - counts[most] : total;
            var whole = Log2((int)Math.Max(shared, 1)) + (often ? 1 : 0);
            var size = shared * whole - saved + (often ? counts[most] * (1 + Log2(counts[most])) : 0);
            if (prices.Length > 0)
            {
                prices.Fill((float)whole + 3);
                for (var i = 0; i < next; i++) if (counts[i] > 0) prices[i] = (float)(whole - Log2(counts[i]));
                if (often) prices[most] = 1;
            }
            // The description of the code, fitted to a thousand real ones.
            return (used > 2 ? 75 + 2.4 * used + 4.9 * gaps + 8.8 * wide : 12) + size;
        }

        /// <summary>The price of every length of a copy.</summary>
        public ReadOnlySpan<float> OfLengths => _lengths;

        public float Distance(int distance)
        {
            var (symbol, _, bits) = Split(distance);
            return _prices[_distances + symbol] + bits;
        }

        /// <summary>One pixel written out, or named when it is among the recent ones. It is one of them afterwards.</summary>
        [MethodImpl(Lanes.Hot)]
        public float Pixel(uint pixel, uint[] cache)
        {
            if (CacheBits > 0)
            {
                ref var slot = ref cache[Symbols.Slot(pixel, CacheBits)];
                if (slot == pixel) return _prices[Literals + Lengths + Symbols.Slot(pixel, CacheBits)];
                slot = pixel;
            }
            return _prices[pixel >> 8 & 0xFF] + _prices[_greens + (pixel >> 16 & 0xFF)] + _prices[_greens + Literals + (pixel & 0xFF)] + _prices[_greens + 2 * Literals + (pixel >> 24)];
        }
    }

    /// <summary>Which blocks share a set of codes, and the counts of every set.</summary>
    private sealed record Groups(int Bits, int[] OfBlock, int[][] All, double Size)
    {
        private const int Most = 24, Rounds = 6;

        [MethodImpl(Lanes.Hot)]
        public static Groups Find(Symbols symbols, int width, int height, bool main, CancellationToken ct)
        {
            var kinds = new Range[5];
            for (var i = 0; i < 5; i++) kinds[i] = symbols.Kind(i);
            var prices = new float[symbols.Size];
            if (!main) return new(0, [0], [symbols.Count(out _)], 0);
            var bits = 4;
            while (((width >> bits) + 1L) * ((height >> bits) + 1) > 2600 && bits < 9) bits++;
            var blocks = new Blocks(symbols.Size, width, height, bits);
            symbols.Each(ref blocks);
            blocks.Finish();
            var (lists, whole) = (blocks.Lists, blocks.Whole);

            // Blocks sorted by how much a symbol costs in them, cut into groups of the same size. Then every block moves to the group in which it is cheapest.
            var alone = Price(whole, kinds, prices);
            var order = Enumerable.Range(0, lists.Length).Where(i => lists[i].Length > 0).OrderBy(i => Cost(lists[i], prices) / lists[i].Sum(p => p.Count)).ToArray();
            var count = Math.Min(Most, order.Length / 4);
            if (count < 2) return new(0, [0], [whole], alone);
            var of = new int[lists.Length];
            for (var i = 0; i < order.Length; i++) of[order[i]] = (int)((long)i * count / order.Length);
            var groups = Add(of, lists, count, whole.Length);
            var each = new float[whole.Length * Most];
            Span<float> cost = stackalloc float[Most];
            for (var round = 0; round < Rounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                // The prices of a symbol in all groups lie side by side, so that one pass over a block gives its cost in every group.
                for (var group = 0; group < count; group++)
                {
                    _ = Price(groups[group], kinds, prices);
                    for (var symbol = 0; symbol < prices.Length; symbol++) each[symbol * Most + group] = prices[symbol];
                }
                var moved = 0;
                foreach (var block in order)
                {
                    // Six vectors by hand: kept in memory instead, they took three times as long.
                    var (a, b, c, d, e, f) = (Vector128<float>.Zero, Vector128<float>.Zero, Vector128<float>.Zero, Vector128<float>.Zero, Vector128<float>.Zero, Vector128<float>.Zero);
                    foreach (var (symbol, often) in lists[block])
                    {
                        var own = each.AsSpan(symbol * Most, Most);
                        var by = Vector128.Create((float)often);
                        a += Vector128.Create(own[..4]) * by;
                        b += Vector128.Create(own.Slice(4, 4)) * by;
                        c += Vector128.Create(own.Slice(8, 4)) * by;
                        d += Vector128.Create(own.Slice(12, 4)) * by;
                        e += Vector128.Create(own.Slice(16, 4)) * by;
                        f += Vector128.Create(own.Slice(20, 4)) * by;
                    }
                    a.CopyTo(cost);
                    b.CopyTo(cost[4..]);
                    c.CopyTo(cost[8..]);
                    d.CopyTo(cost[12..]);
                    e.CopyTo(cost[16..]);
                    f.CopyTo(cost[20..]);
                    var least = 0;
                    for (var group = 1; group < count; group++) if (cost[group] < cost[least]) least = group;
                    if (of[block] != least) moved++;
                    of[block] = least;
                }
                groups = Add(of, lists, count, whole.Length);
                if (moved < order.Length / 50) break;
            }
            return Join(groups, of, kinds, bits, ct);
        }

        /// <summary>Joins two groups as long as that makes the file smaller.</summary>
        [MethodImpl(Lanes.Hot)]
        private static Groups Join(int[][] groups, int[] of, Range[] kinds, int bits, CancellationToken ct)
        {
            const double Named = 40; // about what one more group adds besides its codes
            var joined = new int[groups[0].Length];
            var sizes = Array.ConvertAll(groups, g => Price(g, kinds, []));
            var alive = Enumerable.Range(0, groups.Length).Where(g => Array.Exists(groups[g], c => c > 0)).ToList();
            var gains = new double[groups.Length, groups.Length];
            for (var i = 0; i < alive.Count; i++) for (var j = i + 1; j < alive.Count; j++) gains[alive[i], alive[j]] = Gain(alive[i], alive[j]);
            while (alive.Count > 1)
            {
                ct.ThrowIfCancellationRequested();
                var (most, a, b) = (0.0, -1, -1);
                for (var i = 0; i < alive.Count; i++) for (var j = i + 1; j < alive.Count; j++) if (gains[alive[i], alive[j]] > most) (most, a, b) = (gains[alive[i], alive[j]], alive[i], alive[j]);
                if (a < 0) break;
                for (var i = 0; i < joined.Length; i++) groups[a][i] += groups[b][i];
                sizes[a] = Price(groups[a], kinds, []);
                alive.Remove(b);
                for (var i = 0; i < of.Length; i++) if (of[i] == b) of[i] = a;
                foreach (var other in alive) if (other != a) gains[Math.Min(a, other), Math.Max(a, other)] = Gain(a, other);
            }
            return new(bits, Array.ConvertAll(of, g => Math.Max(alive.IndexOf(g), 0)), [.. alive.Select(g => groups[g])], alive.Sum(g => sizes[g] + Named));

            double Gain(int a, int b)
            {
                for (var i = 0; i < joined.Length; i++) joined[i] = groups[a][i] + groups[b][i];
                return sizes[a] + sizes[b] + Named - Price(joined, kinds, []);
            }
        }

        [MethodImpl(Lanes.Hot)]
        private static double Price(int[] counts, Range[] kinds, Span<float> prices)
        {
            var size = 0.0;
            foreach (var kind in kinds) size += Counts.Price(counts.AsSpan(kind), prices.IsEmpty ? [] : prices[kind]);
            return size;
        }

        [MethodImpl(Lanes.Hot)]
        private static float Cost((int Symbol, int Count)[] block, float[] prices)
        {
            var cost = 0f;
            foreach (var (symbol, count) in block) cost += prices[symbol] * count;
            return cost;
        }

        [MethodImpl(Lanes.Hot)]
        private static int[][] Add(int[] of, (int Symbol, int Count)[][] blocks, int count, int size)
        {
            var groups = new int[count][];
            for (var i = 0; i < count; i++) groups[i] = new int[size];
            for (var i = 0; i < blocks.Length; i++) foreach (var (symbol, times) in blocks[i]) groups[of[i]][symbol] += times;
            return groups;
        }

        /// <summary>Counts the symbols of every block, one row of blocks at a time.</summary>
        private struct Blocks(int size, int width, int height, int bits) : IVisitor
        {
            private readonly int _greens = size - 3 * Literals - Distances;
            private readonly int[] _counts = new int[(width + (1 << bits) - 1 >> bits) * size];
            private Place _place = new(width, bits);
            private int _block = -1, _first, _at;

            public readonly int[] Whole { get; } = new int[size];

            /// <summary>The symbols that occur in every block, and how often.</summary>
            public readonly (int Symbol, int Count)[][] Lists { get; } = [.. Enumerable.Repeat(Array.Empty<(int, int)>(), (width + (1 << bits) - 1 >> bits) * (height + (1 << bits) - 1 >> bits))];

            public void Pixel(int at, uint pixel)
            {
                Go(at);
                _counts[_at + (int)(pixel >> 8 & 0xFF)]++;
                _counts[_at + _greens + (int)(pixel >> 16 & 0xFF)]++;
                _counts[_at + _greens + Literals + (int)(pixel & 0xFF)]++;
                _counts[_at + _greens + 2 * Literals + (int)(pixel >> 24)]++;
            }

            public void Recent(int at, int slot)
            {
                Go(at);
                _counts[_at + Literals + Lengths + slot]++;
            }

            public void Copy(int at, int length, int distance)
            {
                Go(at);
                _counts[_at + Literals + Split(length).Symbol]++;
                _counts[_at + _greens + 3 * Literals + Split(distance).Symbol]++;
            }

            private void Go(int at)
            {
                var block = _place.Block(at);
                if (block == _block) return;
                var across = _counts.Length / size;
                if (block >= _first + across)
                {
                    Finish();
                    _first = block / across * across;
                }
                (_block, _at) = (block, (block - _first) * size);
            }

            /// <summary>Puts down what was counted in this row of blocks.</summary>
            public readonly void Finish()
            {
                for (var at = 0; at < _counts.Length; at += size)
                {
                    var counts = _counts.AsSpan(at, size);
                    var different = size - counts.Count(0);
                    if (different == 0) continue;
                    var list = Lists[_first + at / size] = new (int, int)[different];
                    for (var symbol = size - 1; symbol >= 0; symbol--)
                    {
                        if (counts[symbol] == 0) continue;
                        list[--different] = (symbol, counts[symbol]);
                        Whole[symbol] += counts[symbol];
                    }
                    counts.Clear();
                }
            }
        }
    }

    /// <summary>Writes a prefix code fitted to the counts, and gives the code of every symbol as bits * 16 + length.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void WriteCode(Bits file, ReadOnlySpan<int> counts, Span<uint> codes)
    {
        var used = counts.Length - counts.Count(0);
        var (first, last) = (Math.Max(counts.IndexOfAnyExcept(0), 0), Math.Max(counts.LastIndexOfAnyExcept(0), 0));
        if (used <= 2 && last < Literals)
        {
            file.Write(1, 1);
            file.Write(used == 2 ? 1u : 0, 1);
            file.Write(first > 1 ? 1u : 0, 1);
            file.Write((uint)first, first > 1 ? 8 : 1);
            if (used == 2)
            {
                file.Write((uint)last, 8);
                (codes[first], codes[last]) = (1, 1 << 4 | 1);
            }
            return; // a single symbol takes no bits at all
        }
        file.Write(0, 1);
        var lengths = Fit(counts, 15);

        // Lengths of the code, with repeats: 16 stands for the last one again, 17 and 18 for zeros.
        var runs = new List<(int Symbol, uint Extra, int Bits)>();
        byte previous = 8;
        for (var i = 0; i < lengths.Length;)
        {
            var length = lengths[i];
            var run = 1;
            while (i + run < lengths.Length && lengths[i + run] == length) run++;
            i += run;
            if (length == 0)
            {
                for (; run >= 11; run -= Math.Min(run, 138)) runs.Add((18, (uint)Math.Min(run, 138) - 11, 7));
                if (run >= 3) { runs.Add((17, (uint)run - 3, 3)); run = 0; }
            }
            else
            {
                if (length != previous) { runs.Add((length, 0, 0)); run--; }
                previous = length;
                for (; run >= 3; run -= Math.Min(run, 6)) runs.Add((16, (uint)Math.Min(run, 6) - 3, 2));
            }
            for (; run > 0; run--) runs.Add((length, 0, 0));
        }
        var end = runs.Count;
        while (runs[end - 1].Symbol is 0 or 17 or 18) end--; // zeros at the end need not be written
        var kinds = new int[19];
        foreach (var run in runs.Take(end)) kinds[run.Symbol]++;
        var small = Fit(kinds, 7);
        var most = 19;
        while (most > 4 && small[Vp8L.LengthOrder[most - 1]] == 0) most--;
        file.Write((uint)most - 4, 4);
        for (var i = 0; i < most; i++) file.Write(small[Vp8L.LengthOrder[i]], 3);
        end = Math.Max(end, 2);
        if (end == runs.Count) file.Write(0, 1);
        else
        {
            var bits = Math.Max((BitOperations.Log2((uint)end - 2 | 1) + 2) / 2 * 2, 2);
            file.Write(1, 1);
            file.Write((uint)(bits - 2) / 2, 3);
            file.Write((uint)end - 2, bits);
        }
        var smallCodes = Codes(small);
        foreach (var (symbol, extra, bits) in runs.Take(end))
        {
            file.Code(smallCodes[symbol]);
            file.Write(extra, bits);
        }
        Codes(lengths).CopyTo(codes);
    }

    /// <summary>Lengths of the best prefix code in which none is longer than <paramref name="most"/> bits. Huffman's method, with rare symbols counted as less rare until it fits.</summary>
    [MethodImpl(Lanes.Hot)]
    private static byte[] Fit(ReadOnlySpan<int> given, int most)
    {
        var counts = given.ToArray();
        var lengths = new byte[counts.Length];
        var symbols = Enumerable.Range(0, counts.Length).Where(i => counts[i] > 0).ToArray();
        if (symbols.Length == 1) lengths[symbols[0]] = 1;
        if (symbols.Length < 2) return lengths;
        for (var least = 1; ; least *= 2)
        {
            var leaves = symbols.OrderBy(i => Math.Max(counts[i], least)).ToArray();
            var count = leaves.Length;
            // Leaves in order, then joined nodes, which come out in order by themselves.
            var (weight, parent) = (new long[count * 2 - 1], new int[count * 2 - 1]);
            for (var i = 0; i < count; i++) weight[i] = Math.Max(counts[leaves[i]], least);
            var (leaf, node) = (0, count);
            for (var next = count; next < weight.Length; next++)
                for (var i = 0; i < 2; i++)
                {
                    var taken = node >= next || leaf < count && weight[leaf] <= weight[node] ? leaf++ : node++;
                    weight[next] += weight[taken];
                    parent[taken] = next;
                }
            var (depth, deepest) = (new int[weight.Length], 0);
            for (var i = weight.Length - 2; i >= 0; i--) deepest = Math.Max(deepest, depth[i] = depth[parent[i]] + 1);
            if (deepest > most) continue;
            for (var i = 0; i < count; i++) lengths[leaves[i]] = (byte)depth[i];
            return lengths;
        }
    }

    /// <summary>Codes in the order the format prescribes, with their bits reversed, because the file is read from the lowest bit.</summary>
    [MethodImpl(Lanes.Hot)]
    private static uint[] Codes(byte[] lengths)
    {
        var codes = new uint[lengths.Length];
        if (lengths.Count(l => l > 0) == 1) return codes; // the only symbol takes no bits
        uint next = 0;
        for (var length = 1; length < 16; length++, next <<= 1)
            for (var i = 0; i < lengths.Length; i++)
            {
                if (lengths[i] != length) continue;
                uint reversed = 0;
                for (var bit = 0; bit < length; bit++) reversed |= (next >> bit & 1) << length - 1 - bit;
                codes[i] = reversed << 4 | (uint)length;
                next++;
            }
        return codes;
    }

    /// <summary>A growing file filled from the lowest bit of every byte.</summary>
    private sealed class Bits
    {
        private byte[] _bytes = new byte[4096];
        private int _length, _count;
        private ulong _window;

        public int Length => _length + (_count + 7 >> 3);

        public void Code(uint code) => Write(code >> 4, (int)(code & 15));

        /// <summary>Two at once, which together have 30 bits at most.</summary>
        public void Codes(uint first, uint second) => Write(first >> 4 | second >> 4 << (int)(first & 15), (int)((first & 15) + (second & 15)));

        [MethodImpl(Lanes.Hot)]
        public void Write(uint value, int bits)
        {
            _window |= (ulong)value << _count;
            _count += bits;
            if (_count < 32) return;
            if (_bytes.Length - _length < 4) Array.Resize(ref _bytes, (int)Math.Min(_bytes.Length * 2L, Array.MaxLength));
            BinaryPrimitives.WriteUInt32LittleEndian(_bytes.AsSpan(_length), (uint)_window);
            _length += 4;
            _window >>= 32;
            _count -= 32;
        }

        /// <summary>The file, after some room left empty.</summary>
        [MethodImpl(Lanes.Hot)]
        public byte[] ToArray(int room)
        {
            var rest = _count + 7 >> 3;
            var result = new byte[room + _length + rest];
            _bytes.AsSpan(0, _length).CopyTo(result.AsSpan(room));
            for (var i = 0; i < rest; i++) result[room + _length + i] = (byte)(_window >> i * 8);
            return result;
        }
    }
}
