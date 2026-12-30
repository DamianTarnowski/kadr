using System.Buffers.Binary;
using System.Numerics;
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

    /// <summary>A stretch copied from some distance back, or, with no distance, one pixel written out. Both in one number, as a large photo has millions of them.</summary>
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
        var body = Encode(pixels, width, height, colour: true, ct);
        var file = new byte[body.Length + 5];
        file[0] = 0x2F;
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(1), (uint)(width - 1) | (uint)(height - 1) << 14 | (clear ? 1u << 28 : 0));
        body.CopyTo(file, 5);
        return file;
    }

    /// <summary>The stream after signature and size. Without <paramref name="colour"/> only green counts, as in the transparency of lossy files.</summary>
    public static byte[] Encode(ReadOnlySpan<uint> pixels, int width, int height, bool colour, CancellationToken ct)
    {
        var palette = Palette(pixels);
        var repeats = Repeats(pixels, width);
        var photo = palette is null && repeats < 0.25;
        var best = photo ? Predicted(pixels, width, height, colour, ct) : palette is null ? Plain(pixels, width, false, ct) : Numbered(pixels, width, height, palette, ct);
        // Drawings and screens are often smallest as they are, or with prediction alone in spite of few colours.
        if (!photo && palette is null && colour) Try(Plain(pixels, width, true, ct));
        if (!photo && palette is not { Length: <= 16 } && repeats < 0.75) Try(Predicted(pixels, width, height, colour, ct));
        Picture(best.File, best.Plan, ct);
        return best.File.ToArray();

        void Try((Bits File, Plan Plan) other)
        {
            if (other.File.Length * 8 + other.Plan.Size < best.File.Length * 8 + best.Plan.Size) best = other;
        }
    }

    // ---- Transforms ----

    /// <summary>All colours in order, or null when there are more than 256.</summary>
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
    private static double Repeats(ReadOnlySpan<uint> pixels, int width)
    {
        var same = 0;
        for (var i = width; i < pixels.Length; i++) if (pixels[i] == pixels[i - 1] || pixels[i] == pixels[i - width]) same++;
        return (double)same / pixels.Length;
    }

    private static (Bits File, Plan Plan) Plain(ReadOnlySpan<uint> pixels, int width, bool lessGreen, CancellationToken ct)
    {
        var file = new Bits();
        if (lessGreen) file.Write(1 | 2 << 1, 3);
        file.Write(0, 1);
        return (file, new(lessGreen ? LessGreen(pixels) : pixels.ToArray(), width, true, ct));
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
        Picture(file, new(steps, steps.Length, false, ct), ct);
        file.Write(0, 1);
        return (file, new(rows, packed, true, ct));
    }

    /// <summary>Red and blue as their difference from green.</summary>
    private static uint[] LessGreen(ReadOnlySpan<uint> pixels)
    {
        var less = new uint[pixels.Length];
        for (var i = 0; i < less.Length; i++)
        {
            var green = pixels[i] >> 8 & 0xFF;
            less[i] = Subtract(pixels[i], green << 16 | green);
        }
        return less;
    }

    private static (Bits File, Plan Plan) Predicted(ReadOnlySpan<uint> pixels, int width, int height, bool colour, CancellationToken ct)
    {
        var file = new Bits();
        if (colour)
        {
            pixels = LessGreen(pixels);
            file.Write(1 | 2 << 1, 3);
        }
        var (across, down) = (width + (1 << Block) - 1 >> Block, height + (1 << Block) - 1 >> Block);
        var modes = new uint[across * down];
        var rest = new uint[pixels.Length];
        // The corner is taken as black, the first row looks to the left and the first column up.
        rest[0] = Subtract(pixels[0], Black);
        for (var x = 1; x < width; x++) rest[x] = Subtract(pixels[x], pixels[x - 1]);
        for (var y = 1; y < height; y++) rest[y * width] = Subtract(pixels[y * width], pixels[(y - 1) * width]);
        const int Tried = 4;
        Span<long> sizes = stackalloc long[14];
        var (trial, chosen) = (new uint[1 << 2 * Block], new uint[1 << 2 * Block]);
        // What is left of each channel so far, and what it costs. To begin with, the cost grows with the size.
        var (counts, prices) = (new int[1024], new float[1024]);
        for (var i = 0; i < 1024; i++) prices[i] = 1 + 2 * MathF.Log2(1 + Math.Abs((int)(sbyte)i));
        for (var row = 0; row < down; row++)
        {
            ct.ThrowIfCancellationRequested();
            var (top, bottom) = (Math.Max(row << Block, 1), Math.Min(row + 1 << Block, height));
            for (var column = 0; column < across; column++)
            {
                var (left, right) = (Math.Max(column << Block, 1), Math.Min(column + 1 << Block, width));
                if (right <= left || bottom <= top) { modes[row * across + column] = Black | 1 << 8; continue; }
                sizes.Fill(long.MaxValue);
                var tries = Tried;
                for (var mode = 1; mode <= 13 && tries == Tried; mode++)
                {
                    sizes[mode] = 0;
                    for (var y = top; y < bottom; y++) sizes[mode] += Differences(pixels, y * width + left, right - left, width, mode, default);
                    if (sizes[mode] == 0) tries = 1; // nothing can be better
                }
                // Of those that leave the least, the one whose remains are the cheapest to write.
                var (best, least) = (0, float.MaxValue);
                for (var i = 0; i < tries; i++)
                {
                    var mode = Smallest(sizes);
                    sizes[mode] = long.MaxValue;
                    var cost = 0f;
                    for (var y = top; y < bottom; y++)
                    {
                        var line = trial.AsSpan((y - top) * (1 << Block), right - left);
                        Differences(pixels, y * width + left, right - left, width, mode, line);
                        foreach (var pixel in line) cost += prices[pixel & 0xFF] + prices[256 + (pixel >> 8 & 0xFF)] + prices[512 + (pixel >> 16 & 0xFF)] + prices[768 + (pixel >> 24)];
                    }
                    if (cost >= least) continue;
                    (best, least) = (mode, cost);
                    (trial, chosen) = (chosen, trial);
                }
                modes[row * across + column] = Black | (uint)best << 8;
                for (var y = top; y < bottom; y++)
                {
                    var line = chosen.AsSpan((y - top) * (1 << Block), right - left);
                    line.CopyTo(rest.AsSpan(y * width + left));
                    foreach (var pixel in line) (counts[pixel & 0xFF], counts[256 + (pixel >> 8 & 0xFF)], counts[512 + (pixel >> 16 & 0xFF)], counts[768 + (pixel >> 24)]) = (counts[pixel & 0xFF] + 1, counts[256 + (pixel >> 8 & 0xFF)] + 1, counts[512 + (pixel >> 16 & 0xFF)] + 1, counts[768 + (pixel >> 24)] + 1);
                }
            }
            for (var i = 0; i < 1024; i += 256) Counts.Price(counts.AsSpan(i, 256), prices.AsSpan(i, 256));
        }
        file.Write(1 | 0 << 1, 3);
        file.Write(Block - 2, 3);
        Picture(file, new(modes, across, false, ct), ct);
        if (colour)
        {
            file.Write(1 | 1 << 1, 3);
            file.Write(ColourBlock - 2, 3);
            Picture(file, new(Colours(rest, width, height, ct), width + (1 << ColourBlock) - 1 >> ColourBlock, false, ct), ct);
        }
        file.Write(0, 1);
        return (file, new(rest, width, true, ct));
    }

    private static int Smallest(ReadOnlySpan<long> sizes)
    {
        var best = 0;
        for (var i = 1; i < sizes.Length; i++) if (sizes[i] < sizes[best]) best = i;
        return best;
    }

    /// <summary>What is left of a row of pixels after prediction, and how much that is altogether. The pixels are kept when there is room for them.</summary>
    private static long Differences(ReadOnlySpan<uint> pixels, int at, int count, int width, int mode, Span<uint> into)
    {
        var sum = 0L;
        Span<uint> few = stackalloc uint[4];
        // Four at a time everywhere: the last ones go through a small buffer.
        for (var i = 0; i < count; i += 4)
        {
            var take = Math.Min(4, count - i);
            var guess = Guess(Four(pixels, at + i - 1), Four(pixels, at + i - width), Four(pixels, at + i - width - 1), Four(pixels, at + i - width + 1), mode);
            var rest = Four(pixels, at + i) - guess;
            if (take < 4)
            {
                rest.AsUInt32().CopyTo(few);
                few[take..].Clear();
                rest = Vector128.Create<uint>(few).AsByte();
            }
            // Small steps up and down count the same.
            var size = Vector128.Min(rest, Vector128<byte>.Zero - rest);
            sum += Vector128.Sum(Vector128.WidenLower(size) + Vector128.WidenUpper(size));
            if (into.Length >= i + take)
            {
                if (take == 4) rest.AsUInt32().CopyTo(into[i..]);
                else few[..take].CopyTo(into[i..]);
            }
        }
        return sum;

        static Vector128<byte> Four(ReadOnlySpan<uint> pixels, int at)
        {
            if (at + 4 <= pixels.Length) return Vector128.Create(pixels.Slice(at, 4)).AsByte();
            Span<uint> last = stackalloc uint[4];
            last.Clear();
            pixels[Math.Min(at, pixels.Length)..].CopyTo(last);
            return Vector128.Create<uint>(last).AsByte();
        }
    }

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
        public Plan(uint[] pixels, int width, bool main, CancellationToken ct)
        {
            (Pixels, Width, Main) = (pixels, width, main);
            Copies = Vp8LWriter.Copies(pixels, width, ct);
            Tokens = Longest(Copies);
            if (!main) return;
            Size = new Counts(new(Tokens, pixels, width, 0)).Size;
            foreach (var bits in (ReadOnlySpan<int>)[2, 5, 8, 10]) if (new Counts(new(Tokens, pixels, width, bits)).Size is var size && size < Size) (CacheBits, Size) = (bits, size);
        }

        public uint[] Pixels { get; }

        public int Width { get; }

        public bool Main { get; }

        public uint[] Copies { get; }

        public List<Token> Tokens { get; }

        /// <summary>The size of the memory for recent colours.</summary>
        public int CacheBits { get; }

        public double Size { get; }
    }

    /// <summary>One entropy-coded picture: the main one, a palette or the settings of blocks.</summary>
    private static void Picture(Bits file, Plan plan, CancellationToken ct)
    {
        var (pixels, width, main, cacheBits) = (plan.Pixels, plan.Width, plan.Main, plan.CacheBits);
        var (tokens, groups) = Divide(plan, ct);
        file.Write(cacheBits > 0 ? 1u : 0, 1);
        if (cacheBits > 0) file.Write((uint)cacheBits, 4);
        var symbols = new Symbols(tokens, pixels, width, cacheBits);
        if (main)
        {
            file.Write(groups.All.Length > 1 ? 1u : 0, 1);
            if (groups.All.Length > 1)
            {
                file.Write((uint)groups.Bits - 2, 3);
                Picture(file, new(Array.ConvertAll(groups.OfBlock, g => Black | (uint)g << 8), width + (1 << groups.Bits) - 1 >> groups.Bits, false, ct), ct);
            }
        }
        var codes = new uint[groups.All.Length][];
        for (var i = 0; i < codes.Length; i++)
        {
            codes[i] = new uint[symbols.Size];
            for (var kind = 0; kind < 5; kind++) WriteCode(file, groups.All[i].AsSpan(symbols.Kind(kind)), codes[i].AsSpan(symbols.Kind(kind)));
        }
        var across = width + (1 << groups.Bits) - 1 >> groups.Bits;
        var writer = new Writer(file, codes, groups, width, across);
        symbols.Each(ref writer);
    }

    private static (List<Token> Tokens, Groups Groups) Divide(Plan plan, CancellationToken ct)
    {
        var (pixels, width, main, cacheBits, tokens) = (plan.Pixels, plan.Width, plan.Main, plan.CacheBits, plan.Tokens);
        var counts = new Counts(new(tokens, pixels, width, cacheBits));
        for (var round = 0; round < (main ? 2 : 1); round++)
        {
            // Now that the price of everything is roughly known, take the cheapest way through.
            var again = Cheapest(plan.Copies, pixels, width, counts, ct);
            var better = new Counts(new(again, pixels, width, cacheBits));
            if (better.Size >= counts.Size) break;
            (tokens, counts) = (again, better);
        }
        return (tokens, Groups.Find(new(tokens, pixels, width, cacheBits), width, pixels.Length / width, main, ct));
    }

    private readonly struct Writer(Bits file, uint[][] codes, Groups groups, int width, int across) : IVisitor
    {
        public void See(int at, ReadOnlySpan<int> symbols, uint extra, int extraBits, uint more, int moreBits)
        {
            var code = codes[codes.Length == 1 ? 0 : groups.OfBlock[(at / width >> groups.Bits) * across + (at % width >> groups.Bits)]];
            file.Code(code[symbols[0]]);
            file.Write(extra, extraBits);
            foreach (var symbol in symbols[1..]) file.Code(code[symbol]);
            file.Write(more, moreBits);
        }
    }

    /// <summary>
    /// For every pixel the longest stretch from there on that came up before, as distance * 4096 + length. Found by a hash of two pixels and a chain of the
    /// places where it was seen. Among equal pixels the hash is that of the colour and how long it goes on, or an even background would hide everything.
    /// </summary>
    private static uint[] Copies(ReadOnlySpan<uint> pixels, int width, CancellationToken ct)
    {
        const int HashBits = 16, MostTries = 16, GoodEnough = 128;
        var found = new uint[pixels.Length];
        var (seen, before) = (new int[1 << HashBits], new int[pixels.Length]);
        Array.Fill(seen, -1);
        var (length, back, even) = (0, 0, 0);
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
            var most = Math.Min(LongestCopy, pixels.Length - at);
            // What was found one pixel earlier goes on here.
            (length, back) = length > 2 ? (length - 1, back) : (0, 0);
            var place = seen[hash];
            if (length < GoodEnough)
            {
                // The pixel to the left and the one above are the cheapest to name.
                if (at > 0) Try(pixels, at, at - 1, most, ref length, ref back);
                if (at >= width) Try(pixels, at, at - width, most, ref length, ref back);
                for (var tries = MostTries; place >= 0 && at - place <= FarthestCopy && tries > 0 && length < GoodEnough && length < most; place = before[place], tries--)
                    Try(pixels, at, place, most, ref length, ref back);
            }
            if (length >= 2) found[at] = (uint)back << 12 | (uint)length;
            (before[at], seen[hash]) = (seen[hash], at);
        }
        return found;

        static void Try(ReadOnlySpan<uint> pixels, int at, int place, int most, ref int length, ref int back)
        {
            if (length >= most || length > 0 && pixels[place + length] != pixels[at + length] || pixels[place] != pixels[at]) return;
            var same = pixels.Slice(place, most).CommonPrefixLength(pixels.Slice(at, most));
            if (same > length) (length, back) = (same, at - place);
        }
    }

    /// <summary>The first guess: every copy of three pixels or more, unless a longer one starts at the next pixel.</summary>
    private static List<Token> Longest(uint[] copies)
    {
        var tokens = new List<Token>(copies.Length / 4 + 16);
        for (var at = 0; at < copies.Length;)
        {
            var length = (int)(copies[at] & 0xFFF);
            var take = length >= 3 && (at + 1 == copies.Length || (copies[at + 1] & 0xFFF) <= length);
            tokens.Add(take ? new(length, (int)(copies[at] >> 12)) : new(1, 0));
            at += take ? length : 1;
        }
        return tokens;
    }

    /// <summary>The cheapest way through the picture at the given prices, stretch by stretch. A copy is the longest one, one from the left or one from above.</summary>
    private static List<Token> Cheapest(uint[] copies, ReadOnlySpan<uint> pixels, int width, Counts prices, CancellationToken ct)
    {
        const int Stretch = 1 << 16;
        var tokens = new List<Token>(copies.Length / 4 + 16);
        // How far the pixels go on like those one to the left and one above, and the best step to every place, as distance * 4096 + length.
        var (lefts, aboves, cost, step) = (new int[Stretch + 1], new int[Stretch + 1], new float[Stretch + 1], new uint[Stretch + 1]);
        var path = new List<uint>();
        var cache = new uint[1 << prices.CacheBits];
        var (left, above) = (prices.Distance(Near(1, width)), prices.Distance(Near(width, width)));
        for (var start = 0; start < copies.Length; start += Stretch)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(Stretch, copies.Length - start);
            for (var i = count - 1; i >= 0; i--)
            {
                var at = start + i;
                lefts[i] = at >= 1 && pixels[at] == pixels[at - 1] ? Math.Min(i + 1 < count ? lefts[i + 1] + 1 : 1, LongestCopy) : 0;
                aboves[i] = at >= width && pixels[at] == pixels[at - width] ? Math.Min(i + 1 < count ? aboves[i + 1] + 1 : 1, LongestCopy) : 0;
            }
            Array.Fill(cost, float.MaxValue);
            cost[0] = 0;
            var (last, price) = (0, 0f);
            for (var i = 0; i < count; i++)
            {
                var one = cost[i] + prices.Pixel(pixels[start + i], cache);
                if (one < cost[i + 1]) (cost[i + 1], step[i + 1]) = (one, 1);
                var copy = copies[start + i];
                var back = (int)(copy >> 12);
                if (copy != 0)
                {
                    // Where a copy only goes on and it was no cheaper to get here, it had better begin earlier.
                    var no = i > 0 && cost[i] >= cost[i - 1];
                    if (back != last) price = prices.Distance(Near(back, width));
                    Copy(cost, step, prices, i, Math.Min((int)(copy & 0xFFF), count - i), back, price, no && back == last);
                    if (back != 1) Copy(cost, step, prices, i, lefts[i], 1, left, no && lefts[i - 1] > 0);
                    if (back != width) Copy(cost, step, prices, i, aboves[i], width, above, no && aboves[i - 1] > 0);
                }
                last = back;
            }
            path.Clear();
            for (var i = count; i > 0; i -= (int)(step[i] & 0xFFF)) path.Add(step[i]);
            for (var i = path.Count - 1; i >= 0; i--) tokens.Add(new((int)(path[i] & 0xFFF), (int)(path[i] >> 12)));
        }
        return tokens;

        static void Copy(float[] cost, uint[] step, Counts prices, int from, int length, int back, float distance, bool late)
        {
            if (length < 2) return;
            var price = cost[from] + distance;
            // Lengths that are written with the same symbol cost the same, so only the longest of them counts. A late start pays only when it saves a symbol.
            if (late)
            {
                if (LengthEnds.Contains((short)length)) To(length);
                return;
            }
            foreach (var end in LengthEnds)
            {
                if (end >= length) break;
                To(end);
            }
            To(length);

            void To(int part)
            {
                var whole = price + prices.Length(part);
                if (whole < cost[from + part]) (cost[from + part], step[from + part]) = (whole, (uint)back << 12 | (uint)part);
            }
        }
    }

    // The longest lengths of every symbol, from two pixels on.
    private static ReadOnlySpan<short> LengthEnds => [2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 256, 384, 512, 768, 1024, 1536, 2048, 3072, LongestCopy];

    /// <summary>A distance the way it is stored: near places have short numbers of their own.</summary>
    private static int Near(int back, int width)
    {
        var (up, left) = (back / width, back % width);
        if (up < 8 && left <= 8 && NearCodes[up * 16 + 8 - left] is > 0 and var code) return code;
        // A little to the right in a higher row.
        if (up < 7 && width - left < 8 && NearCodes[(up + 1) * 16 + 8 + width - left] is > 0 and var other) return other;
        return back + 120;
    }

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

    private interface IVisitor
    {
        /// <summary>One token: its symbols, the extra bits after the first and those after the last.</summary>
        void See(int at, ReadOnlySpan<int> symbols, uint extra, int extraBits, uint more, int moreBits);
    }

    /// <summary>
    /// The picture as symbols. The five codes lie one after another in one numbering: green with lengths and recent colours, red, blue, alpha, distances.
    /// </summary>
    private readonly ref struct Symbols(List<Token> tokens, ReadOnlySpan<uint> pixels, int width, int cacheBits)
    {
        private readonly ReadOnlySpan<uint> _pixels = pixels;
        private readonly int _greens = Greens(cacheBits);

        public int CacheBits => cacheBits;

        public int Size => _greens + 3 * Literals + Distances;

        public Range Kind(int kind) => kind == 0 ? .._greens : (_greens + (kind - 1) * Literals)..(kind == 4 ? Size : _greens + kind * Literals);

        public static int Greens(int cacheBits) => Literals + Lengths + (cacheBits > 0 ? 1 << cacheBits : 0);

        public static int Slot(uint pixel, int bits) => (int)(pixel * 0x1E35A7BD >> 32 - bits);

        public int[] Count()
        {
            var counter = new Counter(new int[Size]);
            Each(ref counter);
            return counter.Counts;
        }

        public void Each<T>(ref T visitor) where T : struct, IVisitor
        {
            var cache = new uint[1 << cacheBits];
            Span<int> symbols = stackalloc int[4];
            var at = 0;
            foreach (var (length, back) in tokens)
            {
                if (back > 0)
                {
                    var (first, extra, extraBits) = Split(length);
                    var (second, more, moreBits) = Split(Near(back, width));
                    (symbols[0], symbols[1]) = (Literals + first, _greens + 3 * Literals + second);
                    visitor.See(at, symbols[..2], extra, extraBits, more, moreBits);
                }
                else
                {
                    var pixel = _pixels[at];
                    symbols[0] = (int)(pixel >> 8 & 0xFF);
                    var known = false;
                    if (cacheBits > 0 && cache[Slot(pixel, cacheBits)] == pixel) (symbols[0], known) = (Literals + Lengths + Slot(pixel, cacheBits), true);
                    (symbols[1], symbols[2], symbols[3]) = (_greens + (int)(pixel >> 16 & 0xFF), _greens + Literals + (int)(pixel & 0xFF), _greens + 2 * Literals + (int)(pixel >> 24));
                    visitor.See(at, known ? symbols[..1] : symbols, 0, 0, 0, 0);
                }
                if (cacheBits > 0) foreach (var pixel in _pixels.Slice(at, length)) cache[Slot(pixel, cacheBits)] = pixel;
                at += length;
            }
        }
    }

    private struct Counter(int[] counts) : IVisitor
    {
        public long Extra;

        public readonly int[] Counts => counts;

        public void See(int at, ReadOnlySpan<int> symbols, uint extra, int extraBits, uint more, int moreBits)
        {
            foreach (var symbol in symbols) counts[symbol]++;
            Extra += extraBits + moreBits;
        }
    }

    /// <summary>What each symbol costs in bits, and what the whole picture does.</summary>
    private sealed class Counts
    {
        private readonly float[] _prices, _lengths = new float[LongestCopy + 1];
        private readonly int _greens, _distances;

        public Counts(Symbols symbols)
        {
            CacheBits = symbols.CacheBits;
            var counter = new Counter(new int[symbols.Size]);
            symbols.Each(ref counter);
            _prices = new float[symbols.Size];
            (_greens, _distances) = (symbols.Kind(0).End.Value, symbols.Kind(4).Start.Value);
            Size = counter.Extra;
            for (var kind = 0; kind < 5; kind++) Size += Price(counter.Counts.AsSpan(symbols.Kind(kind)), _prices.AsSpan(symbols.Kind(kind)));
            for (var length = 1; length < _lengths.Length; length++)
            {
                var (symbol, _, bits) = Split(length);
                _lengths[length] = _prices[Literals + symbol] + bits;
            }
        }

        public int CacheBits { get; }

        /// <summary>About how many bits the picture takes.</summary>
        public double Size { get; }

        /// <summary>The price of every symbol of one code. Returns that of all together, with the code itself.</summary>
        public static double Price(ReadOnlySpan<int> counts, Span<float> prices)
        {
            var total = 0L;
            var (used, gaps, wide, next) = (0, 0, 0, 0);
            for (var i = 0; i < counts.Length; i++)
            {
                if (counts[i] == 0) continue;
                if (i > next) gaps++;
                if (i > next + 10) wide++;
                (total, used, next) = (total + counts[i], used + 1, i + 1);
            }
            var whole = Math.Log2(Math.Max(total, 1));
            // The description of the code, fitted to a thousand real ones.
            var size = used > 2 ? 75 + 2.4 * used + 4.9 * gaps + 8.8 * wide : 12;
            prices.Fill((float)whole + 3);
            for (var i = 0; i < next; i++)
            {
                if (counts[i] == 0) continue;
                var price = whole - Math.Log2(counts[i]);
                prices[i] = (float)price;
                size += counts[i] * price;
            }
            return size;
        }

        public float Length(int length) => _lengths[length];

        public float Distance(int distance)
        {
            var (symbol, _, bits) = Split(distance);
            return _prices[_distances + symbol] + bits;
        }

        /// <summary>One pixel written out, or named when it is among the recent ones. It is one of them afterwards.</summary>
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
        private const int Most = 24, Rounds = 3, Room = 24 + 3 & ~3;

        public static Groups Find(Symbols symbols, int width, int height, bool main, CancellationToken ct)
        {
            var kinds = new Range[5];
            for (var i = 0; i < 5; i++) kinds[i] = symbols.Kind(i);
            var prices = new float[symbols.Size];
            if (!main) return new(0, [0], [symbols.Count()], 0);
            var bits = 4;
            while (((width >> bits) + 1L) * ((height >> bits) + 1) > 2600 && bits < 9) bits++;
            var across = width + (1 << bits) - 1 >> bits;
            var all = new List<int>[across * (height + (1 << bits) - 1 >> bits)];
            var blocks = new Blocks(all, width, across, bits);
            symbols.Each(ref blocks);
            var whole = new int[symbols.Size];
            var (lists, times) = (new (int Symbol, int Count)[all.Length][], new int[symbols.Size]);
            for (var i = 0; i < all.Length; i++)
            {
                var different = 0;
                foreach (var symbol in all[i] ?? []) if (times[symbol]++ == 0) different++;
                lists[i] = new (int, int)[different];
                foreach (var symbol in all[i] ?? [])
                    if (times[symbol] > 0)
                    {
                        lists[i][--different] = (symbol, times[symbol]);
                        whole[symbol] += times[symbol];
                        times[symbol] = 0;
                    }
            }

            // Blocks sorted by how much a symbol costs in them, cut into groups of the same size. Then every block moves to the group in which it is cheapest.
            var alone = Price(whole, kinds, prices);
            var order = Enumerable.Range(0, lists.Length).Where(i => lists[i].Length > 0).OrderBy(i => Cost(lists[i], prices) / lists[i].Sum(p => p.Count)).ToArray();
            var count = Math.Min(Most, order.Length / 4);
            if (count < 2) return new(0, [0], [whole], alone);
            var of = new int[lists.Length];
            for (var i = 0; i < order.Length; i++) of[order[i]] = (int)((long)i * count / order.Length);
            var groups = Add(of, lists, count, whole.Length);
            var each = new float[whole.Length * Room];
            Span<float> cost = stackalloc float[Room];
            for (var round = 0; round < Rounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                // The prices of a symbol in all groups lie side by side, so that one pass over a block gives its cost in every group.
                for (var group = 0; group < count; group++)
                {
                    _ = Price(groups[group], kinds, prices);
                    for (var symbol = 0; symbol < prices.Length; symbol++) each[symbol * Room + group] = prices[symbol];
                }
                foreach (var block in order)
                {
                    cost.Clear();
                    foreach (var (symbol, often) in lists[block])
                    {
                        var own = each.AsSpan(symbol * Room, Room);
                        var by = Vector128.Create((float)often);
                        for (var i = 0; i < Room; i += 4) (Vector128.Create<float>(cost.Slice(i, 4)) + Vector128.Create<float>(own.Slice(i, 4)) * by).CopyTo(cost[i..]);
                    }
                    var least = 0;
                    for (var group = 1; group < count; group++) if (cost[group] < cost[least]) least = group;
                    of[block] = least;
                }
                groups = Add(of, lists, count, whole.Length);
            }
            return Join(groups, of, kinds, bits, ct);
        }

        /// <summary>Joins two groups as long as that makes the file smaller.</summary>
        private static Groups Join(int[][] groups, int[] of, Range[] kinds, int bits, CancellationToken ct)
        {
            const double Named = 40; // about what one more group adds besides its codes
            var scratch = new float[groups[0].Length];
            var joined = new int[groups[0].Length];
            var sizes = Array.ConvertAll(groups, g => Price(g, kinds, scratch));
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
                sizes[a] = Price(groups[a], kinds, scratch);
                alive.Remove(b);
                for (var i = 0; i < of.Length; i++) if (of[i] == b) of[i] = a;
                foreach (var other in alive) if (other != a) gains[Math.Min(a, other), Math.Max(a, other)] = Gain(a, other);
            }
            return new(bits, Array.ConvertAll(of, g => Math.Max(alive.IndexOf(g), 0)), [.. alive.Select(g => groups[g])], alive.Sum(g => sizes[g] + Named));

            double Gain(int a, int b)
            {
                for (var i = 0; i < joined.Length; i++) joined[i] = groups[a][i] + groups[b][i];
                return sizes[a] + sizes[b] + Named - Price(joined, kinds, scratch);
            }
        }

        private static double Price(int[] counts, Range[] kinds, float[] prices)
        {
            var size = 0.0;
            foreach (var kind in kinds) size += Counts.Price(counts.AsSpan(kind), prices.AsSpan(kind));
            return size;
        }

        private static float Cost((int Symbol, int Count)[] block, float[] prices)
        {
            var cost = 0f;
            foreach (var (symbol, count) in block) cost += prices[symbol] * count;
            return cost;
        }

        private static int[][] Add(int[] of, (int Symbol, int Count)[][] blocks, int count, int size)
        {
            var groups = new int[count][];
            for (var i = 0; i < count; i++) groups[i] = new int[size];
            for (var i = 0; i < blocks.Length; i++) foreach (var (symbol, times) in blocks[i]) groups[of[i]][symbol] += times;
            return groups;
        }

        /// <summary>The symbols of every block, one after another.</summary>
        private readonly struct Blocks(List<int>[] all, int width, int across, int bits) : IVisitor
        {
            public void See(int at, ReadOnlySpan<int> symbols, uint extra, int extraBits, uint more, int moreBits) =>
                (all[(at / width >> bits) * across + (at % width >> bits)] ??= new(1 << 2 * bits)).AddRange(symbols);
        }
    }

    /// <summary>Writes a prefix code fitted to the counts, and gives the code of every symbol as bits * 16 + length.</summary>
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

        public void Write(uint value, int bits)
        {
            _window |= (ulong)value << _count;
            _count += bits;
            if (_count < 32) return;
            if (_bytes.Length - _length < 4) Array.Resize(ref _bytes, _bytes.Length * 2);
            BinaryPrimitives.WriteUInt32LittleEndian(_bytes.AsSpan(_length), (uint)_window);
            _length += 4;
            _window >>= 32;
            _count -= 32;
        }

        public byte[] ToArray()
        {
            var rest = _count + 7 >> 3;
            var result = new byte[_length + rest];
            _bytes.AsSpan(0, _length).CopyTo(result);
            for (var i = 0; i < rest; i++) result[_length + i] = (byte)(_window >> i * 8);
            return result;
        }
    }
}
