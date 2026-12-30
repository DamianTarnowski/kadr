using System.Buffers.Binary;
using System.IO.Compression;

namespace Kadr.Codecs;

/// <summary>Decoded picture: 8-bit RGBA, not premultiplied, rows from the top.</summary>
internal sealed record Pixels(int Width, int Height, byte[] Rgba);

/// <summary>
/// PNG in managed code without <c>unsafe</c>: a damaged file ends in null, never in memory it should not touch. Colour
/// profiles are not applied; <see cref="HasColourProfile"/> tells when they would matter.
/// </summary>
internal static class Png
{
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    // Adam7: first column, first row, column step, row step.
    private static readonly (int X, int Y, int StepX, int StepY)[] Passes = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    /// <summary>Looks at the chunks before the picture data, where every colour description has to be.</summary>
    public static bool HasColourProfile(ReadOnlySpan<byte> file)
    {
        bool plain = false, described = false;
        for (var at = 8; file.Length - at >= 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            var type = file.Slice(at + 4, 4);
            if (length > file.Length - at - 12 || type.SequenceEqual("IDAT"u8)) break;
            if (type.SequenceEqual("iCCP"u8) || type.SequenceEqual("cICP"u8)) return true;
            plain |= type.SequenceEqual("sRGB"u8);
            described |= type.SequenceEqual("gAMA"u8) || type.SequenceEqual("cHRM"u8);
            at += 12 + (int)length;
        }
        return described && !plain;
    }

    public static Pixels? Decode(ReadOnlySpan<byte> file, long maxPixels = 64_000_000)
    {
        if (!file.StartsWith(Signature)) return null;
        Header? header = null;
        ReadOnlySpan<byte> palette = default, transparency = default;
        using var packed = new MemoryStream();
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
            else if (type.SequenceEqual("IDAT"u8)) packed.Write(body);
            else if (type.SequenceEqual("IEND"u8)) ended = true;
            else if (critical) return null;
        }
        if (header is not { } h || (h.Colour == 3 && palette.IsEmpty)) return null;
        packed.Position = 0;
        try
        {
            return Unpack(h, palette, transparency, packed);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static Pixels? Unpack(Header h, ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency, Stream packed)
    {
        var lookup = Lookup(h, palette, transparency);
        var result = new byte[h.Width * h.Height * 4];
        using var data = new ZLibStream(packed, CompressionMode.Decompress);
        foreach (var (x, y, stepX, stepY) in h.Interlaced ? Passes : [(0, 0, 1, 1)])
        {
            var width = (h.Width - x + stepX - 1) / stepX;
            if (width <= 0 || h.Height <= y) continue;
            var stride = (int)(((long)width * h.BitsPerPixel + 7) / 8);
            byte[] row = new byte[stride + 1], above = new byte[stride + 1];
            for (var line = y; line < h.Height; line += stepY)
            {
                if (data.ReadAtLeast(row, row.Length, throwOnEndOfStream: false) < row.Length) return null; // only as much as the picture needs
                if (!Unfilter(row[0], row.AsSpan(1), above.AsSpan(1), Math.Max(1, h.BitsPerPixel / 8))) return null;
                var target = result.AsSpan(line * h.Width * 4, h.Width * 4);
                if (!Expand(h, row.AsSpan(1), lookup, transparency, target[(x * 4)..], width, stepX * 4)) return null;
                (row, above) = (above, row);
            }
        }
        // The checksum of the whole picture is verified only when the stream is read to its end. Extra data after the picture is harmless.
        _ = data.ReadByte();
        return new(h.Width, h.Height, result);
    }

    /// <summary>Grey and palette pictures of up to 8 bits: every possible sample as RGBA.</summary>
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

    private static bool Expand(Header h, ReadOnlySpan<byte> row, uint[]? lookup, ReadOnlySpan<byte> transparency, Span<byte> target, int width, int step)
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
        if (h.Depth == 8 && h.Colour == 6 && step == 4)
        {
            row[..(width * 4)].CopyTo(target);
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
    public static byte[] Encode(Pixels picture, CompressionLevel level = CompressionLevel.Optimal)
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

        using var packed = new MemoryStream();
        using (var data = new ZLibStream(packed, level, leaveOpen: true))
        {
            byte[] row = new byte[stride], above = new byte[stride], best = new byte[stride + 1], attempt = new byte[stride + 1];
            for (var y = 0; y < height; y++)
            {
                var source = rgba.AsSpan(y * width * 4, width * 4);
                if (palette is not null)
                {
                    row.AsSpan().Clear();
                    for (var x = 0; x < width; x++) row[x * depth >> 3] |= (byte)(palette[BinaryPrimitives.ReadUInt32LittleEndian(source[(x * 4)..])] << 8 - depth - (x * depth & 7));
                    data.WriteByte(0); // neighbouring palette numbers mean nothing to each other, so filters only get in the way
                    data.Write(row);
                    continue;
                }
                if (opaque) for (int x = 0, to = 0; to < stride; x += 4, to += 3) (row[to], row[to + 1], row[to + 2]) = (source[x], source[x + 1], source[x + 2]);
                else source.CopyTo(row);
                // The usual rule of thumb: the filter whose output stays closest to zero packs best.
                var lowest = long.MaxValue;
                for (byte filter = 0; filter <= 4; filter++)
                {
                    var cost = Filter(filter, row, above, size, attempt, lowest);
                    if (cost < lowest) (lowest, best, attempt) = (cost, attempt, best);
                }
                data.Write(best);
                (row, above) = (above, row);
            }
        }
        WriteChunk(file, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
        WriteChunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    private static long Filter(byte filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> above, int size, Span<byte> into, long stopAt)
    {
        into[0] = filter;
        long cost = 0;
        for (var i = 0; i < row.Length; i++)
        {
            int left = i < size ? 0 : row[i - size], up = above[i];
            var value = (byte)(row[i] - filter switch { 0 => 0, 1 => left, 2 => up, 3 => left + up >> 1, _ => Paeth(left, up, i < size ? 0 : above[i - size]) });
            into[i + 1] = value;
            cost += value < 128 ? value : 256 - value;
            if (cost >= stopAt) return cost;
        }
        return cost;
    }

    private static Dictionary<uint, int>? FindPalette(ReadOnlySpan<byte> rgba, out bool opaque)
    {
        Dictionary<uint, int>? colours = [];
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

    private static uint Crc(ReadOnlySpan<byte> data, uint previous = 0)
    {
        var crc = ~previous;
        foreach (var value in data) crc = CrcTable[(byte)(crc ^ value)] ^ crc >> 8;
        return ~crc;
    }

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
