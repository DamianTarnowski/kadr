using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Kadr.Codecs;

/// <summary>Decoded picture: 8-bit RGBA, not premultiplied, rows from the top.</summary>
internal sealed record Pixels(int Width, int Height, byte[] Rgba)
{
    // A fully transparent source sample may have colour even if it rounded to black.
    public bool Hidden16 { get; init; }
}

/// <summary>
/// PNG in managed code without <c>unsafe</c>: a damaged file ends in null, never in memory it should not touch. Colours
/// come out as stored; <see cref="Colour"/> converts them.
/// </summary>
internal static class Png
{
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    // Adam7: first column, first row, column step, row step.
    private static readonly (int X, int Y, int StepX, int StepY)[] Passes = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    [MethodImpl(Lanes.Hot)]
    public static Pixels? Decode(ReadOnlySpan<byte> file, long maxPixels = 64_000_000, CancellationToken ct = default, HighRange? bright = null)
    {
        if (!file.StartsWith(Signature)) return null;
        Header? header = null;
        ReadOnlySpan<byte> palette = default, transparency = default;
        byte[] packed = [];
        var used = 0;
        var ended = false;
        for (var at = 8; !ended;)
        {
            if (file.Length - at < 12) return null;
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            if (length > file.Length - at - 12) return null;
            var type = file.Slice(at + 4, 4);
            var body = file.Slice(at + 8, (int)length);
            var critical = (type[0] & 0x20) == 0;
            if (critical && Crc(file.Slice(at + 4, (int)length + 4)) != BinaryPrimitives.ReadUInt32BigEndian(file[(at + 8 + (int)length)..])) return null;
            at += 12 + (int)length;
            if (header is null)
            {
                if (!type.SequenceEqual("IHDR"u8) || Header.Read(body) is not { } read || (long)read.Width * read.Height > Math.Min(maxPixels, Array.MaxLength / 4)) return null;
                header = read;
            }
            else if (type.SequenceEqual("PLTE"u8)) { if (length is 0 or > 768 || length % 3 != 0) return null; palette = body; }
            else if (type.SequenceEqual("tRNS"u8)) transparency = body;
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (packed.Length == 0) packed = GC.AllocateUninitializedArray<byte>(file.Length - at + body.Length); // room for all that can follow
                body.CopyTo(packed.AsSpan(used));
                used += body.Length;
            }
            else if (type.SequenceEqual("IEND"u8)) ended = true;
            else if (critical) return null;
        }
        if (header is not { } h || (h.Colour == 3 && palette.IsEmpty)) return null;
        // Deflate never packs better than 1032 to 1. A file too short for its picture is turned away before any memory is taken for it.
        if ((long)h.Width * h.Height * h.BitsPerPixel / 8 > used * 1032L) return null;
        try
        {
            var picture = Unpack(h, palette, transparency, new MemoryStream(packed, 0, used), bright, ct);
            if (picture is not null && h.Depth < 16) bright?.Apply(picture, ct);
            return picture;
        }
        catch (Exception e) when (e is InvalidDataException or IOException) // the second when the data ask for a dictionary, which PNG does not have
        {
            return null;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static Pixels? Unpack(Header h, ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency, Stream packed, HighRange? bright, CancellationToken ct)
    {
        var lookup = Lookup(h, palette, transparency);
        var hidden16 = false;
        var result = GC.AllocateUninitializedArray<byte>(h.Width * h.Height * 4); // every pixel is written, or null returned
        using var data = new ZLibStream(packed, CompressionMode.Decompress);
        if (h is { Depth: 8, Colour: 6, Interlaced: false } or { Depth: 8, Colour: 2, Interlaced: false } && (h.Colour == 6 || transparency.Length < 6))
        {
            if (!UnpackPhoto(h.Width, h.Height, h.Colour == 6, data, MemoryMarshal.Cast<byte, uint>(result.AsSpan()), ct)) return null;
            Finish(data);
            return new(h.Width, h.Height, result);
        }
        foreach (var (x, y, stepX, stepY) in h.Interlaced ? Passes : [(0, 0, 1, 1)])
        {
            var width = (h.Width - x + stepX - 1) / stepX;
            if (width <= 0 || h.Height <= y) continue;
            var stride = (int)(((long)width * h.BitsPerPixel + 7) / 8);
            byte[] row = new byte[stride + 1], above = new byte[stride + 1];
            var fine = new ushort[bright is not null && h.Depth == 16 ? width * 3 : 0];
            for (var line = y; line < h.Height; line += stepY)
            {
                ct.ThrowIfCancellationRequested();
                if (data.ReadAtLeast(row, row.Length, throwOnEndOfStream: false) < row.Length) return null; // only as much as the picture needs
                if (!Unfilter(row[0], row.AsSpan(1), above.AsSpan(1), Math.Max(1, h.BitsPerPixel / 8))) return null;
                var target = result.AsSpan(line * h.Width * 4, h.Width * 4);
                if (!Expand(h, row.AsSpan(1), lookup, transparency, target[(x * 4)..], width, stepX * 4, ref hidden16)) return null;
                if (fine.Length > 0)
                {
                    Fine(row.AsSpan(1), h.BitsPerPixel / 16, fine);
                    bright!.Convert(fine.AsSpan(0, width), fine.AsSpan(width, width), fine.AsSpan(width * 2), target[(x * 4)..], stepX);
                }
                (row, above) = (above, row);
            }
        }
        Finish(data);
        return new(h.Width, h.Height, result) { Hidden16 = hidden16 };
    }

    /// <summary>
    /// The checksum of the whole picture is verified only when the stream is read to its end. A little extra data after the picture is
    /// harmless; the limit is there for files that hide a flood of it.
    /// </summary>
    private static void Finish(Stream data)
    {
        Span<byte> rest = stackalloc byte[4096];
        for (var i = 0; i < 16 && data.Read(rest) > 0; i++) { }
    }

    /// <summary>
    /// Plain 8-bit RGB and RGBA, which is nearly every photo. A row is first spread into the picture and then unfiltered there, whole pixels at
    /// a time. Without an alpha channel everything around the picture counts as opaque, and so the filters keep alpha at 255 by themselves.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static bool UnpackPhoto(int width, int height, bool alpha, Stream data, Span<uint> picture, CancellationToken ct)
    {
        var size = alpha ? 4 : 3;
        var row = new byte[1 + width * size + 1]; // the spare byte lets the last RGB pixel be read as four
        var edge = alpha ? 0 : 0xFF000000;
        var first = new uint[width];
        first.AsSpan().Fill(edge);
        ReadOnlySpan<uint> above = first;
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (data.ReadAtLeast(row.AsSpan(0, row.Length - 1), row.Length - 1, throwOnEndOfStream: false) < row.Length - 1) return false;
            var line = picture.Slice(y * width, width);
            if (alpha) MemoryMarshal.Cast<byte, uint>(row.AsSpan(1, width * 4)).CopyTo(line);
            else Spread(row.AsSpan(1), line, row[0] == 0 ? edge : 0);
            switch (row[0])
            {
                case 0: break;
                case 1: Sub(line, edge); break;
                case 2: Up(line, above); break;
                case 3: Average(line, above, edge); break;
                case 4: Paeth(line, above, edge); break;
                default: return false;
            }
            above = line;
        }
        return true;

        static void Spread(ReadOnlySpan<byte> row, Span<uint> line, uint alpha)
        {
            var x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                var (order, opaque) = (Vector128.Create((byte)0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255), Vector128.Create(alpha));
                for (; x + 4 <= line.Length && x * 3 + 16 <= row.Length; x += 4)
                    (Vector128.Shuffle(Vector128.Create(row.Slice(x * 3, 16)), order).AsUInt32() | opaque).CopyTo(line[x..]);
            }
            for (; x < line.Length; x++) line[x] = BinaryPrimitives.ReadUInt32LittleEndian(row[(x * 3)..]) & 0xFFFFFF | alpha;
        }

        static void Sub(Span<uint> line, uint left)
        {
            for (var x = 0; x < line.Length; x++) line[x] = left = Add(line[x], left);
        }

        static void Up(Span<uint> line, ReadOnlySpan<uint> above)
        {
            var to = MemoryMarshal.AsBytes(line);
            var from = MemoryMarshal.AsBytes(above);
            var i = 0;
            for (; i + Vector<byte>.Count <= to.Length && i + Vector<byte>.Count <= from.Length; i += Vector<byte>.Count)
                (new Vector<byte>(to[i..]) + new Vector<byte>(from[i..])).CopyTo(to[i..]);
            for (; i < to.Length; i++) to[i] += from[i];
        }

        static void Average(Span<uint> line, ReadOnlySpan<uint> above, uint left)
        {
            for (var x = 0; x < line.Length && x < above.Length; x++)
            {
                var up = above[x];
                line[x] = left = Add(line[x], (left & up) + (((left ^ up) & 0xFEFEFEFE) >> 1));
            }
        }

        static void Paeth(Span<uint> line, ReadOnlySpan<uint> above, uint edge)
        {
            Vector128<short> left = Wide(edge), corner = left;
            for (var x = 0; x < line.Length && x < above.Length; x++)
            {
                var up = Wide(above[x]);
                Vector128<short> byLeft = up - corner, byUp = left - corner, byCorner = Vector128.Abs(byLeft + byUp);
                (byLeft, byUp) = (Vector128.Abs(byLeft), Vector128.Abs(byUp));
                var least = Vector128.Min(byCorner, Vector128.Min(byLeft, byUp));
                var guess = Vector128.ConditionalSelect(Vector128.Equals(least, byLeft), left, Vector128.ConditionalSelect(Vector128.Equals(least, byUp), up, corner));
                left = (Wide(line[x]).AsByte() + guess.AsByte()).AsInt16(); // as bytes, so the sum wraps the way the format wants
                corner = up;
                line[x] = Vector128.Narrow(left, left).AsUInt32().ToScalar();
            }
        }

        static Vector128<short> Wide(uint pixel) => Vector128.WidenLower(Vector128.CreateScalar(pixel).AsByte()).AsInt16();

        // Four bytes added at once, with nothing carried from one to the next.
        static uint Add(uint a, uint b) => (a & 0x7F7F7F7F) + (b & 0x7F7F7F7F) ^ (a ^ b) & 0x80808080;
    }

    /// <summary>Grey and palette pictures of up to 8 bits: every possible sample as RGBA.</summary>
    [MethodImpl(Lanes.Hot)]
    private static uint[]? Lookup(Header h, ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency)
    {
        if (h.Depth > 8 || h.Colour is not (0 or 3)) return null;
        var count = 1 << h.Depth;
        var table = new uint[h.Colour == 3 ? Math.Min(count, palette.Length / 3) : count];
        var clear = h.Colour == 0 && transparency.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(transparency) : -1;
        for (var i = 0; i < table.Length; i++)
        {
            var grey = i * 255 / (count - 1);
            table[i] = h.Colour == 3
                ? Pack(palette[i * 3], palette[i * 3 + 1], palette[i * 3 + 2], i < transparency.Length ? transparency[i] : 255)
                : Pack(grey, grey, grey, i == clear ? 0 : 255);
        }
        return table;
    }

    private static uint Pack(int red, int green, int blue, int alpha) => (uint)(red | green << 8 | blue << 16 | alpha << 24);

    [MethodImpl(Lanes.Hot)]
    private static bool Expand(Header h, ReadOnlySpan<byte> row, uint[]? lookup, ReadOnlySpan<byte> transparency, Span<byte> target, int width, int step, ref bool hidden16)
    {
        if (lookup is not null)
        {
            var mask = (1 << h.Depth) - 1;
            for (int i = 0, to = 0; i < width; i++, to += step)
            {
                var sample = h.Depth == 8 ? row[i] : row[i * h.Depth >> 3] >> 8 - h.Depth - (i * h.Depth & 7) & mask;
                if (sample >= lookup.Length) return false; // points outside the palette
                BinaryPrimitives.WriteUInt32LittleEndian(target[to..], lookup[sample]);
            }
            return true;
        }
        var wide = h.Depth == 16;
        var channels = h.BitsPerPixel / h.Depth;
        var grey = channels <= 2;
        // One colour of a picture without an alpha channel can be marked as transparent; 16-bit samples are compared in full.
        var clear = h.Colour is 0 or 2 && transparency.Length >= channels * 2;
        for (int i = 0, from = 0, to = 0; i < width; i++, from += h.BitsPerPixel / 8, to += step)
        {
            var pixel = row.Slice(from, h.BitsPerPixel / 8);
            var into = target.Slice(to, 4);
            into[0] = Sample(pixel, 0, wide);
            into[1] = grey ? into[0] : Sample(pixel, 1, wide);
            into[2] = grey ? into[0] : Sample(pixel, 2, wide);
            into[3] = h.Colour is 4 or 6 ? Sample(pixel, channels - 1, wide) : clear && Matches(pixel, transparency, channels, wide) ? (byte)0 : (byte)255;
            if (wide && into[3] == 0 && !hidden16 &&
                (clear || (pixel[^2] | pixel[^1]) == 0) && pixel[..(grey ? 2 : 6)].ContainsAnyExcept((byte)0))
                hidden16 = true;
        }
        return true;

        static byte Sample(ReadOnlySpan<byte> pixel, int channel, bool wide) =>
            wide ? (byte)((BinaryPrimitives.ReadUInt16BigEndian(pixel[(channel * 2)..]) * 255 + 32_895) >> 16) : pixel[channel];

        static bool Matches(ReadOnlySpan<byte> pixel, ReadOnlySpan<byte> clear, int channels, bool wide)
        {
            if (wide) return pixel.SequenceEqual(clear[..(channels * 2)]);
            for (var c = 0; c < channels; c++)
                if (pixel[c] != BinaryPrimitives.ReadUInt16BigEndian(clear[(c * 2)..])) return false;
            return true;
        }
    }

    /// <summary>The colours of a row with 16 bits as numbers up to <see cref="HighRange.Most"/>: first all red, then green, then blue.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Fine(ReadOnlySpan<byte> row, int channels, Span<ushort> to)
    {
        var width = to.Length / 3;
        for (var c = 0; c < 3; c++)
        {
            var from = row[(channels <= 2 ? 0 : c * 2)..];
            var into = to.Slice(c * width, width);
            for (var x = 0; x < into.Length; x++) into[x] = (ushort)((BinaryPrimitives.ReadUInt16BigEndian(from[(x * channels * 2)..]) * HighRange.Most + 32_767) / 65_535);
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static bool Unfilter(byte filter, Span<byte> row, ReadOnlySpan<byte> above, int size)
    {
        switch (filter)
        {
            case 0: return true;
            case 1:
                for (var i = size; i < row.Length; i++) row[i] += row[i - size];
                return true;
            case 2:
                for (var i = 0; i < row.Length && i < above.Length; i++) row[i] += above[i];
                return true;
            case 3:
                for (var i = 0; i < row.Length; i++) row[i] += (byte)((i < size ? 0 : row[i - size]) + above[i] >> 1);
                return true;
            case 4:
                for (var i = 0; i < size && i < row.Length; i++) row[i] += above[i];
                for (var i = size; i < row.Length; i++) row[i] += Paeth(row[i - size], above[i], above[i - size]);
                return true;
            default: return false;
        }
    }

    private static byte Paeth(int left, int up, int corner)
    {
        int byLeft = Math.Abs(up - corner), byUp = Math.Abs(left - corner), byCorner = Math.Abs(left + up - 2 * corner);
        return (byte)(byLeft <= byUp && byLeft <= byCorner ? left : byUp <= byCorner ? up : corner);
    }

    /// <summary>Writes the smallest layout that loses nothing: a palette for up to 256 colours, RGB when nothing is transparent, RGBA otherwise.</summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[] Encode(Pixels picture, CompressionLevel level = CompressionLevel.Optimal, CancellationToken ct = default)
    {
        var (width, height, rgba) = picture;
        ArgumentOutOfRangeException.ThrowIfNotEqual(rgba.Length, width * height * 4);
        var palette = FindPalette(rgba, out var opaque);
        var depth = palette is null ? 8 : palette.Count switch { <= 2 => 1, <= 4 => 2, <= 16 => 4, _ => 8 };
        var size = palette is not null ? 1 : opaque ? 3 : 4;
        var stride = palette is not null ? (width * depth + 7) / 8 : width * size;

        using var file = new MemoryStream();
        file.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        (header[8], header[9], header[10], header[11], header[12]) = ((byte)depth, (byte)(palette is not null ? 3 : opaque ? 2 : 6), 0, 0, 0);
        WriteChunk(file, "IHDR"u8, header);
        if (palette is not null) WritePalette(file, palette);

        var start = (int)file.Length;
        file.Write("\0\0\0\0IDAT"u8); // the length is filled in when it is known
        using (var data = new ZLibStream(file, level, leaveOpen: true))
        {
            // One pixel of zeros in front of each row stands for what lies left of the picture.
            byte[] row = new byte[size + stride], above = new byte[size + stride], best = new byte[1 + stride], attempt = new byte[1 + stride];
            for (var y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                var source = rgba.AsSpan(y * width * 4, width * 4);
                var now = row.AsSpan(size);
                if (palette is not null)
                {
                    now.Clear();
                    for (var x = 0; x < width; x++) now[x * depth >> 3] |= (byte)(palette[BinaryPrimitives.ReadUInt32LittleEndian(source[(x * 4)..])] << 8 - depth - (x * depth & 7));
                    data.WriteByte(0); // neighbouring palette numbers mean nothing to each other, so filters only get in the way
                    data.Write(now);
                    continue;
                }
                if (opaque) for (int x = 0, to = 0; to + 2 < now.Length; x += 4, to += 3) (now[to], now[to + 1], now[to + 2]) = (source[x], source[x + 1], source[x + 2]);
                else source.CopyTo(now);
                // The usual rule of thumb: the filter whose output stays closest to zero packs best.
                var lowest = long.MaxValue;
                for (byte filter = 0; filter <= 4; filter++)
                {
                    attempt[0] = filter;
                    var cost = filter switch
                    {
                        0 => Filter<None>(row, above, size, attempt.AsSpan(1)),
                        1 => Filter<Sub>(row, above, size, attempt.AsSpan(1)),
                        2 => Filter<Up>(row, above, size, attempt.AsSpan(1)),
                        3 => Filter<Average>(row, above, size, attempt.AsSpan(1)),
                        _ => Filter<PaethFilter>(row, above, size, attempt.AsSpan(1)),
                    };
                    if (cost < lowest) (lowest, best, attempt) = (cost, attempt, best);
                }
                data.Write(best);
                (row, above) = (above, row);
            }
        }
        var written = file.GetBuffer().AsSpan(start, (int)file.Length - start);
        BinaryPrimitives.WriteInt32BigEndian(written, written.Length - 8);
        Span<byte> checksum = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, Crc(written[4..]));
        file.Write(checksum);
        WriteChunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    /// <summary>What a filter expects a byte to be, given the bytes to the left, above, and above to the left.</summary>
    private interface IGuess
    {
        static abstract Vector<byte> Of(Vector<byte> left, Vector<byte> up, Vector<byte> corner);
    }

    private readonly struct None : IGuess { public static Vector<byte> Of(Vector<byte> left, Vector<byte> up, Vector<byte> corner) => Vector<byte>.Zero; }

    private readonly struct Sub : IGuess { public static Vector<byte> Of(Vector<byte> left, Vector<byte> up, Vector<byte> corner) => left; }

    private readonly struct Up : IGuess { public static Vector<byte> Of(Vector<byte> left, Vector<byte> up, Vector<byte> corner) => up; }

    private readonly struct Average : IGuess
    {
        public static Vector<byte> Of(Vector<byte> left, Vector<byte> up, Vector<byte> corner) =>
            (left & up) + (((left ^ up) & new Vector<byte>(0xFE)).As<byte, ushort>() >> 1).As<ushort, byte>();
    }

    private readonly struct PaethFilter : IGuess
    {
        [MethodImpl(Lanes.Hot)]
        public static Vector<byte> Of(Vector<byte> left, Vector<byte> up, Vector<byte> corner)
        {
            var byLeft = Vector.Max(up, corner) - Vector.Min(up, corner);
            var byUp = Vector.Max(left, corner) - Vector.Min(left, corner);
            // When both lie on the same side of the corner, the corner is the farthest of the three and cannot win.
            var sameSide = Vector.Equals(Vector.GreaterThanOrEqual(up, corner), Vector.GreaterThanOrEqual(left, corner));
            var byCorner = (Vector.Max(byLeft, byUp) - Vector.Min(byLeft, byUp)) | sameSide;
            var least = Vector.Min(byCorner, Vector.Min(byLeft, byUp));
            return Vector.ConditionalSelect(Vector.Equals(least, byLeft), left, Vector.ConditionalSelect(Vector.Equals(least, byUp), up, corner));
        }
    }

    /// <summary>Returns the sum of distances from zero.</summary>
    [MethodImpl(Lanes.Hot)]
    private static long Filter<T>(ReadOnlySpan<byte> row, ReadOnlySpan<byte> above, int size, Span<byte> into) where T : IGuess
    {
        long cost = 0;
        var i = 0;
        while (i + Vector<byte>.Count <= into.Length)
        {
            var sums = Vector<ushort>.Zero;
            for (var round = 0; round < 255 && i + Vector<byte>.Count <= into.Length; round++, i += Vector<byte>.Count)
            {
                var value = new Vector<byte>(row[(i + size)..]) - T.Of(new(row[i..]), new(above[(i + size)..]), new(above[i..]));
                value.CopyTo(into[i..]);
                Vector.Widen(Vector.Min(value, Vector<byte>.Zero - value), out var low, out var high);
                sums += low + high;
            }
            Vector.Widen(sums, out var few, out var rest);
            cost += Vector.Sum(few + rest);
        }
        if (i == into.Length) return cost;
        // The last few bytes go through the same code, padded with zeros.
        Span<byte> now = stackalloc byte[Vector<byte>.Count], left = stackalloc byte[Vector<byte>.Count], up = stackalloc byte[Vector<byte>.Count], corner = stackalloc byte[Vector<byte>.Count];
        row[(i + size)..].CopyTo(now);
        row[i..into.Length].CopyTo(left);
        above[(i + size)..].CopyTo(up);
        above[i..into.Length].CopyTo(corner);
        (new Vector<byte>(now) - T.Of(new(left), new(up), new(corner))).CopyTo(now);
        for (var x = 0; i < into.Length; x++, i++)
        {
            into[i] = now[x];
            cost += now[x] < 128 ? now[x] : 256 - now[x];
        }
        return cost;
    }

    /// <summary>Colours picked so that a plain hash puts all of them in one place would make every pixel a search through the whole palette.</summary>
    private sealed class Scattered : IEqualityComparer<uint>
    {
        public bool Equals(uint a, uint b) => a == b;

        public int GetHashCode(uint colour) => HashCode.Combine(colour); // different in every process
    }

    [MethodImpl(Lanes.Hot)]
    private static Dictionary<uint, int>? FindPalette(ReadOnlySpan<byte> rgba, out bool opaque)
    {
        var colours = new Dictionary<uint, int>(new Scattered());
        opaque = true;
        uint last = 0;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            var colour = BinaryPrimitives.ReadUInt32LittleEndian(rgba[i..]);
            if (i > 0 && colour == last) continue;
            last = colour;
            opaque &= colour >= 0xFF000000;
            if (colours is null) { if (!opaque) break; continue; }
            if (colours.TryAdd(colour, colours.Count) && colours.Count > 256) colours = null;
        }
        return colours;
    }

    [MethodImpl(Lanes.Hot)]
    private static void WritePalette(Stream file, Dictionary<uint, int> palette)
    {
        Span<byte> colours = stackalloc byte[palette.Count * 3], alphas = stackalloc byte[palette.Count];
        var used = 0;
        foreach (var (colour, index) in palette)
        {
            (colours[index * 3], colours[index * 3 + 1], colours[index * 3 + 2], alphas[index]) = ((byte)colour, (byte)(colour >> 8), (byte)(colour >> 16), (byte)(colour >> 24));
            if (alphas[index] != 255) used = Math.Max(used, index + 1);
        }
        WriteChunk(file, "PLTE"u8, colours);
        if (used > 0) WriteChunk(file, "tRNS"u8, alphas[..used]);
    }

    [MethodImpl(Lanes.Hot)]
    private static void WriteChunk(Stream file, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, body.Length);
        file.Write(number);
        file.Write(type);
        file.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc(body, Crc(type, 0)));
        file.Write(number);
    }

    [MethodImpl(Lanes.Hot)]
    private static uint Crc(ReadOnlySpan<byte> data, uint previous = 0)
    {
        var crc = ~previous;
        if (Pclmulqdq.IsSupported && data.Length >= 64)
        {
            // Carry-less multiplication folds 64 bytes at a time into 16 that leave the same remainder (Gopal et al., Intel, 2009).
            var (four, one) = (Vector128.Create(0x1_5444_2BD4ul, 0x1_C6E4_1596ul), Vector128.Create(0x1_7519_97D0ul, 0x0_CCAA_009Eul));
            var (a, b, c, d) = (Load(data) ^ Vector128.CreateScalar((ulong)crc), Load(data[16..]), Load(data[32..]), Load(data[48..]));
            for (data = data[64..]; data.Length >= 64; data = data[64..])
                (a, b, c, d) = (Fold(a, four) ^ Load(data), Fold(b, four) ^ Load(data[16..]), Fold(c, four) ^ Load(data[32..]), Fold(d, four) ^ Load(data[48..]));
            a = Fold(Fold(Fold(a, one) ^ b, one) ^ c, one) ^ d;
            for (; data.Length >= 16; data = data[16..]) a = Fold(a, one) ^ Load(data);
            Span<byte> rest = stackalloc byte[16];
            a.AsByte().CopyTo(rest);
            crc = Plain(rest, 0);
        }
        else if (Crc32.Arm64.IsSupported)
            for (; data.Length >= 8; data = data[8..]) crc = Crc32.Arm64.ComputeCrc32(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
        return ~Plain(data, crc);

        static uint Plain(ReadOnlySpan<byte> data, uint crc)
        {
            foreach (var value in data) crc = CrcTable[(byte)(crc ^ value)] ^ crc >> 8;
            return crc;
        }

        static Vector128<ulong> Load(ReadOnlySpan<byte> from) => Vector128.Create(from[..16]).AsUInt64();
        static Vector128<ulong> Fold(Vector128<ulong> value, Vector128<ulong> by) => Pclmulqdq.CarrylessMultiply(value, by, 0x00) ^ Pclmulqdq.CarrylessMultiply(value, by, 0x11);
    }

    [MethodImpl(Lanes.Hot)]
    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320 ^ value >> 1 : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private readonly record struct Header(int Width, int Height, int Depth, int Colour, bool Interlaced)
    {
        public int BitsPerPixel => Depth * Colour switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };

        [MethodImpl(Lanes.Hot)]
        public static Header? Read(ReadOnlySpan<byte> body)
        {
            if (body.Length != 13) return null;
            var (width, height) = (BinaryPrimitives.ReadInt32BigEndian(body), BinaryPrimitives.ReadInt32BigEndian(body[4..]));
            var (depth, colour) = (body[8], body[9]);
            var known = colour switch { 0 => depth is 1 or 2 or 4 or 8 or 16, 3 => depth is 1 or 2 or 4 or 8, 2 or 4 or 6 => depth is 8 or 16, _ => false };
            return width <= 0 || height <= 0 || !known || body[10] != 0 || body[11] != 0 || body[12] > 1 ? null : new(width, height, depth, colour, body[12] == 1);
        }
    }
}
