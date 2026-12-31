using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>Lossless WebP (VP8L, RFC 9649 section 3). The same coding also carries the transparency of lossy files.</summary>
internal static class Vp8L
{
    private const int Root = 8;          // bits looked up at once
    private const int Literals = 256, Lengths = 24, Distances = 40;
    private const uint Black = 0xFF000000;
    private const int MostEntries = 16_000_000; // 64 MB of code tables, more than the slowest setting of libwebp can ask for

    private enum Step { Predict, Colour, Green, Palette }

    /// <summary>One way in which the encoder changed the picture. <paramref name="Bits"/> is the size of its blocks, or how tightly numbers of colours are packed.</summary>
    private readonly record struct Transform(Step Kind, int Bits, int Width, uint[] Data);

    /// <summary>Where the lookup table of a prefix code starts, and which bits of the file index it.</summary>
    private readonly record struct Code(int Start, int Mask);

    /// <summary>The five codes one block of the picture uses. <c>Rest</c> holds the other three channels when only green varies, and alpha when that does not.</summary>
    private struct Group
    {
        public Code Green, Red, Blue, Alpha, Distance;
        public uint Rest;
        public bool OnlyGreen, SameAlpha;
    }

    // Order in which lengths of the code for code lengths are stored.
    internal static ReadOnlySpan<byte> LengthOrder => [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    // The 120 nearest pixels as (rows up) * 16 + 8 - (columns to the left).
    internal static ReadOnlySpan<byte> Near =>
    [
        0x18, 0x07, 0x17, 0x19, 0x28, 0x06, 0x27, 0x29, 0x16, 0x1a, 0x26, 0x2a, 0x38, 0x05, 0x37, 0x39, 0x15, 0x1b, 0x36, 0x3a,
        0x25, 0x2b, 0x48, 0x04, 0x47, 0x49, 0x14, 0x1c, 0x35, 0x3b, 0x46, 0x4a, 0x24, 0x2c, 0x58, 0x45, 0x4b, 0x34, 0x3c, 0x03,
        0x57, 0x59, 0x13, 0x1d, 0x56, 0x5a, 0x23, 0x2d, 0x44, 0x4c, 0x55, 0x5b, 0x33, 0x3d, 0x68, 0x02, 0x67, 0x69, 0x12, 0x1e,
        0x66, 0x6a, 0x22, 0x2e, 0x54, 0x5c, 0x43, 0x4d, 0x65, 0x6b, 0x32, 0x3e, 0x78, 0x01, 0x77, 0x79, 0x53, 0x5d, 0x11, 0x1f,
        0x64, 0x6c, 0x42, 0x4e, 0x76, 0x7a, 0x21, 0x2f, 0x75, 0x7b, 0x31, 0x3f, 0x63, 0x6d, 0x52, 0x5e, 0x00, 0x74, 0x7c, 0x41,
        0x4f, 0x10, 0x20, 0x62, 0x6e, 0x30, 0x73, 0x7d, 0x51, 0x5f, 0x40, 0x72, 0x7e, 0x61, 0x6f, 0x50, 0x71, 0x7f, 0x60, 0x70,
    ];

    /// <summary>Fills <paramref name="pixels"/> with ARGB values. <paramref name="data"/> starts after the signature and the size. False for a damaged file.</summary>
    [MethodImpl(Lanes.Hot)]
    public static bool Decode(ReadOnlySpan<byte> data, int width, int height, Span<uint> pixels, out bool spare, CancellationToken ct)
    {
        spare = false;
        var bits = new Bits(data);
        var transforms = new List<Transform>(4);
        var (used, stored) = (0, width);
        while (bits.Read(1) == 1)
        {
            var kind = (Step)bits.Read(2);
            if ((used & 1 << (int)kind) != 0) return false; // each at most once, so the loop ends
            used |= 1 << (int)kind;
            switch (kind)
            {
                case Step.Green:
                    transforms.Add(new(kind, 0, stored, []));
                    break;
                case Step.Palette:
                    var colours = bits.Read(8) + 1;
                    var palette = new uint[256]; // numbers past the end stand for transparent black
                    if (!Picture(ref bits, colours, 1, palette.AsSpan(0, colours), false, ct)) return false;
                    for (var i = 1; i < colours; i++) palette[i] = Add(palette[i], palette[i - 1]);
                    var packing = colours switch { <= 2 => 3, <= 4 => 2, <= 16 => 1, _ => 0 };
                    transforms.Add(new(kind, packing, stored, palette));
                    stored = Blocks(stored, packing);
                    break;
                default:
                    var size = bits.Read(3) + 2;
                    var (across, down) = (Blocks(stored, size), Blocks(height, size));
                    var blocks = new uint[across * down];
                    if (!Picture(ref bits, across, down, blocks, false, ct)) return false;
                    transforms.Add(new(kind, size, stored, blocks));
                    break;
            }
        }
        if (!Picture(ref bits, stored, height, pixels[..(stored * height)], true, ct)) return false;
        spare = bits.Left > 3; // old writers fill up to three with zeros
        Undo(transforms, pixels, height, ct);
        return true;
    }

    private static int Blocks(int length, int bits) => length + (1 << bits) - 1 >> bits;

    /// <summary>One entropy-coded picture: the photo itself, a palette, or the settings of blocks. Only the photo may switch codes between blocks.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Picture(ref Bits bits, int width, int height, Span<uint> pixels, bool photo, CancellationToken ct)
    {
        var cacheBits = 0;
        if (bits.Read(1) == 1 && (cacheBits = bits.Read(4)) is 0 or > 11) return false;
        var (blockBits, across, last) = (0, 0, 0);
        uint[] blocks = [];
        if (photo && bits.Read(1) == 1)
        {
            blockBits = bits.Read(3) + 2;
            across = Blocks(width, blockBits);
            blocks = new uint[across * Blocks(height, blockBits)];
            if (!Picture(ref bits, across, Blocks(height, blockBits), blocks, false, ct)) return false;
            for (var i = 0; i < blocks.Length; i++)
            {
                blocks[i] = blocks[i] >> 8 & 0xFFFF;
                last = Math.Max(last, (int)blocks[i]);
            }
        }
        // Up to 65,536 groups may follow. Only those in use are kept, and they are numbered again without gaps.
        var numbers = new int[last + 1];
        foreach (var block in blocks) numbers[block] = 1;
        if (blocks.Length == 0) numbers[0] = 1;
        var kept = 0;
        for (var i = 0; i < numbers.Length; i++) numbers[i] = numbers[i] == 1 ? kept++ : -1;
        for (var i = 0; i < blocks.Length; i++) blocks[i] = (uint)numbers[blocks[i]];
        var groups = new Group[kept];
        // A few bits can describe a full table, so the tables may take only so much memory for every pixel.
        if (!ReadGroups(ref bits, numbers, groups, cacheBits, (int)Math.Min(MostEntries, 1_000_000 + pixels.Length * 4L), out var tables, ct)) return false;

        var cache = cacheBits > 0 ? new uint[1 << cacheBits] : [];
        var hash = 32 - cacheBits;
        var blockMask = blocks.Length > 0 ? (1 << blockBits) - 1 : -1;
        var r = bits; // a local copy stays in registers
        int at = 0, x = 0, y = 0;
        ref readonly var group = ref groups[0];
        while (at < pixels.Length)
        {
            if ((x & blockMask) == 0 && blocks.Length > 0) group = ref groups[blocks[(y >> blockBits) * across + (x >> blockBits)]];
            r.Refill();
            var symbol = r.Symbol(tables, group.Green);
            if (symbol < Literals)
            {
                var argb = group.Rest | symbol << 8;
                if (!group.OnlyGreen)
                {
                    argb |= r.Symbol(tables, group.Red) << 16;
                    argb |= r.Symbol(tables, group.Blue);
                    if (!group.SameAlpha)
                    {
                        if (r.Count < 15) r.Refill();
                        argb |= r.Symbol(tables, group.Alpha) << 24;
                    }
                }
                pixels[at++] = argb;
                if (cache.Length > 0) cache[argb * 0x1E35A7BD >> hash] = argb;
                if (++x < width) continue;
            }
            else if (symbol < Literals + Lengths)
            {
                var length = r.Value((int)symbol - Literals);
                r.Refill();
                var distance = r.Value((int)r.Symbol(tables, group.Distance));
                if (distance > 120) distance -= 120;
                else
                {
                    int near = Near[distance - 1];
                    distance = Math.Max(1, (near >> 4) * width + 8 - (near & 15));
                }
                if (distance > at || length > pixels.Length - at) return false;
                Repeat(pixels, at, distance, length);
                if (cache.Length > 0) foreach (var argb in pixels.Slice(at, length)) cache[argb * 0x1E35A7BD >> hash] = argb;
                at += length;
                x += length;
                if (x < width)
                {
                    if ((x & blockMask) != 0 && blocks.Length > 0) group = ref groups[blocks[(y >> blockBits) * across + (x >> blockBits)]];
                    continue;
                }
            }
            else
            {
                var index = (int)symbol - Literals - Lengths;
                if (index >= cache.Length) return false;
                var argb = cache[index];
                pixels[at++] = argb;
                cache[argb * 0x1E35A7BD >> hash] = argb; // not always the same place: a slot never written holds a zero
                if (++x < width) continue;
            }
            // The end of a row, or of several.
            if (r.Count < 0) return false;
            ct.ThrowIfCancellationRequested();
            y += x / width;
            x %= width;
            if (at < pixels.Length && blocks.Length > 0) group = ref groups[blocks[(y >> blockBits) * across + (x >> blockBits)]];
        }
        bits = r;
        return r.Count >= 0;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Repeat(Span<uint> pixels, int at, int distance, int length)
    {
        if (distance >= length) pixels.Slice(at - distance, length).CopyTo(pixels[at..]);
        else if (distance == 1) pixels.Slice(at, length).Fill(pixels[at - 1]);
        else for (var i = at; i < at + length; i++) pixels[i] = pixels[i - distance];
    }

    [MethodImpl(Lanes.Hot)]
    private static bool ReadGroups(ref Bits bits, int[] numbers, Group[] groups, int cacheBits, int mostEntries, out uint[] tables, CancellationToken ct)
    {
        // Room for the largest possible table is kept ahead of every code.
        const int Spare = (1 << Root) + (1 << Root) * (1 << 15 - Root);
        tables = new uint[Spare + Math.Min(groups.Length, 256) * 1024];
        Span<byte> lengths = stackalloc byte[Literals + Lengths + (cacheBits > 0 ? 1 << cacheBits : 0)];
        var end = 0;
        foreach (var number in numbers)
        {
            ct.ThrowIfCancellationRequested();
            var group = new Group();
            var start = end;
            for (var kind = 0; kind < 5; kind++)
            {
                var own = kind switch { 0 => lengths, 4 => lengths[..Distances], _ => lengths[..Literals] };
                if (!ReadLengths(ref bits, own)) return false;
                if (end > mostEntries) return false;
                if (tables.Length - end < Spare) Array.Resize(ref tables, Math.Min(tables.Length * 2, mostEntries + Spare));
                var (size, mask) = Build(own, tables.AsSpan(end), Root);
                if (size == 0) return false;
                var code = new Code(end, mask);
                switch (kind)
                {
                    case 0: group.Green = code; break;
                    case 1: group.Red = code; break;
                    case 2: group.Blue = code; break;
                    case 3: group.Alpha = code; break;
                    default: group.Distance = code; break;
                }
                end += size;
            }
            if (number < 0) { end = start; continue; }
            if (group.Alpha.Mask == 0) (group.SameAlpha, group.Rest) = (true, tables[group.Alpha.Start] >> 8 << 24);
            if (group.Red.Mask == 0 && group.Blue.Mask == 0 && group.Alpha.Mask == 0)
                (group.OnlyGreen, group.Rest) = (true, (tables[group.Alpha.Start] >> 8) << 24 | (tables[group.Red.Start] >> 8) << 16 | tables[group.Blue.Start] >> 8);
            groups[number] = group;
        }
        return bits.Count >= 0;
    }

    /// <summary>How long the code of every symbol is.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool ReadLengths(ref Bits bits, scoped Span<byte> lengths)
    {
        lengths.Clear();
        if (bits.Read(1) == 1)
        {
            var two = bits.Read(1) == 1;
            var first = bits.Read(bits.Read(1) == 1 ? 8 : 1);
            var second = two ? bits.Read(8) : first;
            if (Math.Max(first, second) >= lengths.Length) return false;
            lengths[first] = lengths[second] = 1;
            return bits.Count >= 0;
        }
        Span<byte> small = stackalloc byte[19];
        small.Clear();
        for (int i = 0, count = bits.Read(4) + 4; i < count; i++) small[LengthOrder[i]] = (byte)bits.Read(3);
        Span<uint> table = stackalloc uint[128];
        var (size, mask) = Build(small, table, 7);
        if (size == 0) return false;
        var left = bits.Read(1) == 1 ? 2 + bits.Read(2 + 2 * bits.Read(3)) : lengths.Length;
        if (left > lengths.Length) return false;
        byte previous = 8;
        for (var at = 0; at < lengths.Length && left > 0; left--)
        {
            bits.Refill();
            var symbol = bits.Symbol(table, new(0, mask));
            if (symbol < 16)
            {
                lengths[at++] = (byte)symbol;
                if (symbol != 0) previous = (byte)symbol;
                continue;
            }
            var repeat = symbol switch { 16 => 3 + bits.Read(2), 17 => 3 + bits.Read(3), _ => 11 + bits.Read(7) };
            if (repeat > lengths.Length - at) return false;
            if (symbol == 16) lengths.Slice(at, repeat).Fill(previous); // zeros are there already
            at += repeat;
        }
        return bits.Count >= 0;
    }

    /// <summary>
    /// Lookup table of a prefix code: symbol * 256 + length. Codes longer than <paramref name="root"/> bits continue in a second table, whose place and
    /// total length stand in the first one. Returns the size, or 0 for a code that has gaps or overlaps.
    /// </summary>
    private static (int Size, int Mask) Build(ReadOnlySpan<byte> lengths, Span<uint> table, int root)
    {
        Span<int> count = stackalloc int[16], next = stackalloc int[16];
        count.Clear();
        foreach (var length in lengths) count[length]++;
        var symbols = lengths.Length - count[0];
        if (symbols == 0) return default;
        if (symbols == 1)
        {
            table[0] = (uint)lengths.IndexOfAnyExcept((byte)0) << 8; // the only symbol takes no bits at all
            return (1, 0);
        }
        count[0] = 0;
        var (most, open) = (0, 1);
        next[0] = 0;
        for (var length = 1; length < 16; length++)
        {
            next[length] = next[length - 1] + count[length - 1];
            open = open * 2 - count[length];
            if (open < 0) return default;
            if (count[length] > 0) most = length;
        }
        if (open != 0) return default;
        Span<ushort> sorted = stackalloc ushort[symbols];
        for (var symbol = 0; symbol < lengths.Length; symbol++) if (lengths[symbol] != 0) sorted[next[lengths[symbol]]++] = (ushort)symbol;

        root = Math.Min(root, most);
        var (size, mask) = (1 << root, (1 << root) - 1);
        // The file stores codes from the lowest bit, so they are counted up in reversed order.
        uint code = 0;
        int at = 0, prefix = -1, second = 0, secondBits = 0;
        for (var length = 1; length <= most; length++)
            for (var left = count[length]; left > 0; left--)
            {
                var symbol = (uint)sorted[at++] << 8;
                if (length <= root)
                {
                    for (var i = (int)code; i <= mask; i += 1 << length) table[i] = symbol | (uint)length;
                }
                else
                {
                    if (((int)code & mask) != prefix)
                    {
                        // The first code with this beginning. Its table has to fit the longest one.
                        prefix = (int)code & mask;
                        second = size;
                        secondBits = length - root;
                        for (var room = (1 << secondBits) - left; room > 0 && root + secondBits < most; room = room * 2 - count[root + secondBits]) secondBits++;
                        size += 1 << secondBits;
                        table[prefix] = (uint)second << 8 | (uint)(root + secondBits);
                    }
                    for (var i = (int)code >> root; i < 1 << secondBits; i += 1 << length - root) table[second + i] = symbol | (uint)(length - root);
                }
                var step = 1u << length - 1;
                while ((code & step) != 0) step >>= 1;
                code = step == 0 ? 0 : (code & step - 1) + step;
            }
        return (size, mask);
    }

    /// <summary>Undoes the transforms, the last one first.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Undo(List<Transform> transforms, Span<uint> pixels, int height, CancellationToken ct)
    {
        for (var i = transforms.Count - 1; i >= 0;)
        {
            var width = transforms[i].Width;
            if (transforms[i].Kind == Step.Palette)
            {
                Unpack(transforms[i--], pixels, height, ct);
                continue;
            }
            // Neighbouring transforms share one pass over the rows. Prediction reads the finished row above, so nothing may follow it in the same pass.
            var end = i;
            while (end > 0 && transforms[end].Kind != Step.Predict && transforms[end - 1].Kind != Step.Palette) end--;
            for (var y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                for (var k = i; k >= end; k--)
                {
                    var (kind, bits, _, data) = transforms[k];
                    var settings = kind == Step.Green ? default : data.AsSpan((y >> bits) * Blocks(width, bits), Blocks(width, bits));
                    if (kind == Step.Green) AddGreen(pixels.Slice(y * width, width));
                    else if (kind == Step.Colour) AddColour(settings, bits, pixels.Slice(y * width, width));
                    else if (y > 0) AddPrediction(settings, bits, pixels.Slice((y - 1) * width, width * 2), width);
                    else
                    {
                        pixels[0] = Add(pixels[0], Black);
                        for (var x = 1; x < width; x++) pixels[x] = Add(pixels[x], pixels[x - 1]);
                    }
                }
            }
            i = end - 1;
        }
    }

    /// <summary>Numbers to colours. It goes backwards, because the unpacked rows take the place of the packed ones.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Unpack(Transform transform, Span<uint> pixels, int height, CancellationToken ct)
    {
        var (_, bits, width, palette) = transform;
        var packed = Blocks(width, bits);
        var (together, each, mask) = (1 << bits, 8 >> bits, (1u << (8 >> bits)) - 1);
        // The pixels that lie together in one number, kept because the next number is often the same.
        Span<uint> group = stackalloc uint[8];
        var kept = uint.MaxValue;
        for (var y = height - 1; y >= 0; y--)
        {
            ct.ThrowIfCancellationRequested();
            var (from, to) = (y * packed, y * width);
            for (var x = packed - 1; x >= 0; x--)
            {
                var numbers = pixels[from + x] >> 8 & 255;
                if (numbers != kept)
                {
                    kept = numbers;
                    for (var i = 0; i < together; i++, numbers >>= each) group[i] = palette[numbers & mask];
                }
                var into = pixels.Slice(to + (x << bits), Math.Min(together, width - (x << bits)));
                if (into.Length == 8) Vector256.Create(group).CopyTo(into);
                else group[..into.Length].CopyTo(into);
            }
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void AddGreen(Span<uint> row)
    {
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var green = Vector128.Create((byte)1, 255, 1, 255, 5, 255, 5, 255, 9, 255, 9, 255, 13, 255, 13, 255);
            for (; x <= row.Length - 4; x += 4)
            {
                var four = Vector128.Create(row.Slice(x, 4)).AsByte();
                (four + Vector128.Shuffle(four, green)).AsUInt32().CopyTo(row.Slice(x, 4));
            }
        }
        for (; x < row.Length; x++)
        {
            var green = row[x] >> 8 & 0xFF;
            row[x] = Add(row[x], green << 16 | green);
        }
    }

    /// <summary>Red and blue were stored as differences from what green, and for blue also red, suggests.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void AddColour(ReadOnlySpan<uint> settings, int bits, Span<uint> row)
    {
        for (var block = 0; block < settings.Length; block++)
        {
            var part = row.Slice(block << bits, Math.Min(1 << bits, row.Length - (block << bits)));
            int greenToRed = (sbyte)settings[block], greenToBlue = (sbyte)(settings[block] >> 8), redToBlue = (sbyte)(settings[block] >> 16);
            var x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                // Each pixel is two 16-bit numbers. The colour that suggests goes into the upper byte of both, and a shift brings back its sign.
                var takeGreen = Vector128.Create((byte)255, 1, 255, 1, 255, 5, 255, 5, 255, 9, 255, 9, 255, 13, 255, 13);
                var takeRed = Vector128.Create((byte)255, 2, 255, 255, 255, 6, 255, 255, 255, 10, 255, 255, 255, 14, 255, 255);
                var byGreen = Vector128.Create(greenToBlue & 0xFFFF | greenToRed << 16).AsInt16();
                var byRed = Vector128.Create((short)redToBlue);
                var low = Vector128.Create((short)0xFF);
                for (; x <= part.Length - 4; x += 4)
                {
                    var four = Vector128.Create(part.Slice(x, 4)).AsByte();
                    four += ((Vector128.Shuffle(four, takeGreen).AsInt16() >> 8) * byGreen >> 5 & low).AsByte();
                    four += ((Vector128.Shuffle(four, takeRed).AsInt16() >> 8) * byRed >> 5 & low).AsByte();
                    four.AsUInt32().CopyTo(part.Slice(x, 4));
                }
            }
            for (; x < part.Length; x++)
            {
                var argb = part[x];
                int green = (sbyte)(argb >> 8);
                var red = (int)(argb >> 16) + (greenToRed * green >> 5);
                var blue = (int)argb + (greenToBlue * green >> 5) + (redToBlue * (sbyte)red >> 5);
                part[x] = argb & 0xFF00FF00 | (uint)(red & 0xFF) << 16 | (uint)(blue & 0xFF);
            }
        }
    }

    /// <summary>The second of <paramref name="rows"/> gets its predictions added. The first is the finished row above.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void AddPrediction(ReadOnlySpan<uint> settings, int bits, Span<uint> rows, int width)
    {
        rows[width] = Add(rows[width], rows[0]);
        for (var x = 1; x < width;)
        {
            var end = Math.Min((x >> bits) + 1 << bits, width);
            // Above and to the right of the last pixel lies the first one of its own row, as the format wants.
            Predict((int)(settings[x >> bits] >> 8 & 15), rows, x, end, width);
            x = end;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Predict(int mode, Span<uint> rows, int x, int end, int width)
    {
        if (Vector128.IsHardwareAccelerated && mode is 2 or 3 or 4 or 8 or 9)
        {
            // These look only at the row above.
            var (first, second) = mode switch { 2 => (0, 0), 3 => (1, 1), 4 => (-1, -1), 8 => (-1, 0), _ => (0, 1) };
            // The last pixel of a row may look at the first one of the same row, which is ready by then.
            for (; x <= end - 4; x += 4)
            {
                var a = Vector128.Create(rows.Slice(x + first, 4)).AsByte();
                var b = Vector128.Create(rows.Slice(x + second, 4)).AsByte();
                (Vector128.Create(rows.Slice(width + x, 4)).AsByte() + Lanes.Middle(a, b)).AsUInt32().CopyTo(rows.Slice(width + x, 4));
            }
        }
        // The row above from one pixel to the left to one to the right, and what is to be finished with the pixel before it.
        var above = rows.Slice(x - 1, end - x + 2);
        var now = rows.Slice(width + x - 1, end - x + 1);
        switch (mode)
        {
            case 1: Go<Left>(above, now); break;
            case 2: Go<Above>(above, now); break;
            case 3: Go<Right>(above, now); break;
            case 4: Go<Corner>(above, now); break;
            case 5: Go<LeftRightAbove>(above, now); break;
            case 6: Go<LeftCorner>(above, now); break;
            case 7: Go<LeftAbove>(above, now); break;
            case 8: Go<CornerAbove>(above, now); break;
            case 9: Go<AboveRight>(above, now); break;
            case 10: Go<AllFour>(above, now); break;
            case 11: Go<Closer>(above, now); break;
            case 12: Go<Slope>(above, now); break;
            case 13: Go<HalfSlope>(above, now); break;
            default: Go<Opaque>(above, now); break;
        }
    }

    /// <summary>What a pixel is expected to be. The four bytes of each neighbour come first in their vector, and zeros after them.</summary>
    private interface IGuess
    {
        static abstract Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right);
    }

    private readonly struct Opaque : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => Vector128.CreateScalar(Black).AsByte(); }

    private readonly struct Left : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => left; }

    private readonly struct Above : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => above; }

    private readonly struct Right : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => right; }

    private readonly struct Corner : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => corner; }

    private readonly struct LeftRightAbove : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => Lanes.Middle(Lanes.Middle(left, right), above); }

    private readonly struct LeftCorner : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => Lanes.Middle(left, corner); }

    private readonly struct LeftAbove : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => Lanes.Middle(left, above); }

    private readonly struct CornerAbove : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => Lanes.Middle(corner, above); }

    private readonly struct AboveRight : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => Lanes.Middle(above, right); }

    private readonly struct AllFour : IGuess { public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) => Lanes.Middle(Lanes.Middle(left, corner), Lanes.Middle(above, right)); }

    /// <summary>The left pixel or the one above, whichever is closer to left plus above minus corner. That lies as far from the left one as the one above from the corner.</summary>
    private readonly struct Closer : IGuess
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right) =>
            Vector128.ConditionalSelect(Vector128.GreaterThan(Lanes.Apart(left, corner), Lanes.Apart(above, corner)).AsByte(), left, above);
    }

    /// <summary>Left plus above minus corner, cut to a byte in every channel.</summary>
    private readonly struct Slope : IGuess
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right)
        {
            var sum = Vector128.WidenLower(left).AsInt16() + (Vector128.WidenLower(above) - Vector128.WidenLower(corner)).AsInt16();
            return Lanes.Pack(sum, Vector128<short>.Zero);
        }
    }

    /// <summary>The middle between left and above, and half the way on from the corner to it.</summary>
    private readonly struct HalfSlope : IGuess
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Of(Vector128<byte> left, Vector128<byte> above, Vector128<byte> corner, Vector128<byte> right)
        {
            var middle = Vector128.WidenLower(Lanes.Middle(left, above)).AsInt16();
            var way = middle - Vector128.WidenLower(corner).AsInt16();
            return Lanes.Pack(middle + (way + (way >>> 15) >> 1), Vector128<short>.Zero); // halves round towards zero
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Go<T>(ReadOnlySpan<uint> above, Span<uint> now) where T : IGuess
    {
        if (now.Length < 2 || above.Length <= now.Length) return;
        var left = Vector128.CreateScalar(now[0]).AsByte();
        var corner = Vector128.CreateScalar(above[0]).AsByte();
        var over = Vector128.CreateScalar(above[1]).AsByte();
        for (var x = 1; x < now.Length; x++)
        {
            var right = Vector128.CreateScalar(above[x + 1]).AsByte();
            left = T.Of(left, over, corner, right) + Vector128.CreateScalar(now[x]).AsByte();
            now[x] = left.AsUInt32().ToScalar();
            (corner, over) = (over, right);
        }
    }

    private static uint Add(uint a, uint b) => (a & 0xFF00FF00) + (b & 0xFF00FF00) & 0xFF00FF00 | (a & 0x00FF00FF) + (b & 0x00FF00FF) & 0x00FF00FF;

    /// <summary>Reads from the lowest bit up. Past the end come zeros, and <see cref="Count"/> goes below zero.</summary>
    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private ulong _value;
        private int _at;

        /// <summary>Bits ready to be read. Below zero, more was read than the file has.</summary>
        public int Count { get; private set; }

        /// <summary>Whole bytes that nothing has asked for.</summary>
        public readonly int Left => _data.Length - _at + (Count >> 3);

        /// <summary>At least 56 bits are ready afterwards, unless the file ends.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Refill()
        {
            if (_data.Length - _at >= 8)
            {
                _value |= BinaryPrimitives.ReadUInt64LittleEndian(_data[_at..]) << Count;
                _at += 63 - Count >> 3;
                Count |= 56;
            }
            else RefillLast();
        }

        private void RefillLast()
        {
            for (; Count is >= 0 and <= 55 && _at < _data.Length; Count += 8) _value |= (ulong)_data[_at++] << Count;
        }

        [MethodImpl(Lanes.Hot)]
        public int Read(int count)
        {
            if (Count < count) Refill();
            var value = (int)(_value & (1u << count) - 1);
            Skip(count);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Symbol(scoped ReadOnlySpan<uint> tables, Code code)
        {
            var entry = tables[code.Start + ((int)_value & code.Mask)];
            var length = (int)(entry & 0xFF);
            if (length > Root)
            {
                Skip(Root);
                entry = tables[code.Start + (int)(entry >> 8) + ((int)_value & (1 << length - Root) - 1)];
                length = (int)(entry & 0xFF);
            }
            Skip(length);
            return entry >> 8;
        }

        /// <summary>A length or a distance: the symbol gives its size, further bits the exact number. At most 18 of them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Value(int symbol)
        {
            if (symbol < 4) return symbol + 1;
            var extra = symbol - 2 >> 1;
            var value = (2 + (symbol & 1) << extra) + (int)(_value & (1u << extra) - 1) + 1;
            Skip(extra);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Skip(int count)
        {
            _value >>= count;
            Count -= count;
        }
    }
}
