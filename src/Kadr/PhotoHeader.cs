using System.Buffers.Binary;

namespace Kadr;

/// <summary>Image formats that Kadr reads.</summary>
public enum PhotoFormat
{
    /// <summary>JPEG.</summary>
    Jpeg = 0,

    /// <summary>PNG.</summary>
    Png = 1,

    /// <summary>WebP.</summary>
    WebP = 2,

    /// <summary>GIF; only the first frame is used, unless <see cref="PhotoRequest.KeepAnimation"/> is set.</summary>
    Gif = 3,

    /// <summary>Windows bitmap.</summary>
    Bmp = 4,

    /// <summary>AVIF; of an animation only the picture that stands for it is used.</summary>
    Avif = 5,

    /// <summary>TIFF, mostly scans and faxes. Browsers do not show it, so <see cref="PhotoLimits.Formats"/> leaves it out until an application asks for it.</summary>
    Tiff = 6,

    /// <summary>No file at all, but <see cref="PhotoPixels"/> from the program.</summary>
    Pixels = 7,
}

/// <summary>Several formats at once, for <see cref="PhotoLimits.Formats"/>: <c>PhotoFormats.Jpeg | PhotoFormats.Png</c>, and the one text <c>"Jpeg, Png"</c> in a file with settings, where .NET ignores a list.</summary>
[Flags]
public enum PhotoFormats
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary><see cref="PhotoFormat.Jpeg"/>.</summary>
    Jpeg = 1 << PhotoFormat.Jpeg,

    /// <summary><see cref="PhotoFormat.Png"/>.</summary>
    Png = 1 << PhotoFormat.Png,

    /// <summary><see cref="PhotoFormat.WebP"/>.</summary>
    WebP = 1 << PhotoFormat.WebP,

    /// <summary><see cref="PhotoFormat.Gif"/>.</summary>
    Gif = 1 << PhotoFormat.Gif,

    /// <summary><see cref="PhotoFormat.Bmp"/>.</summary>
    Bmp = 1 << PhotoFormat.Bmp,

    /// <summary><see cref="PhotoFormat.Avif"/>.</summary>
    Avif = 1 << PhotoFormat.Avif,

    /// <summary><see cref="PhotoFormat.Tiff"/>.</summary>
    Tiff = 1 << PhotoFormat.Tiff,
}

/// <summary>
/// Format and size read from the first bytes, in managed code and without decoding. The declared content type and the file
/// extension play no part, so a TIFF named <c>photo.png</c> is a TIFF. Of a file with several pages it is the size of the first.
/// </summary>
/// <param name="Format">Format found in the bytes.</param>
/// <param name="Width">Width in pixels as people see the photo, turned the right way up.</param>
/// <param name="Height">Height in pixels as people see the photo. Of a fax in TIFF with half as many rows to the inch as columns, 204 × 98, every row counts twice, because it is read that way.</param>
public readonly record struct PhotoHeader(PhotoFormat Format, int Width, int Height)
{
    /// <summary>Total number of pixels.</summary>
    public long Pixels => (long)Width * Height;

    /// <summary>Recognises the format by its signature only.</summary>
    public static PhotoFormat? DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return PhotoFormat.Jpeg;
        if (data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return PhotoFormat.Png;
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)) return PhotoFormat.WebP;
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return PhotoFormat.Gif;
        // "BM" alone is two letters of ordinary text, so the info header size has to make sense as well.
        if (data.Length >= 26 && data.StartsWith("BM"u8)
            && BinaryPrimitives.ReadUInt32LittleEndian(data[14..]) is 12 or 40 or 52 or 56 or 64 or 108 or 124) return PhotoFormat.Bmp;
        if (data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8)) return PhotoFormat.Tiff;
        return Other(data) == "AVIF" ? PhotoFormat.Avif : null;
    }

    /// <summary>The name of a picture format that is known but not read.</summary>
    internal static string? Other(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("II+\0"u8) || data.StartsWith("MM\0+"u8)) return "BigTIFF";
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x0A]) || data.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 12, 0x4A, 0x58, 0x4C, 0x20])) return "JPEG XL";
        if (data.Length < 12 || !data[4..8].SequenceEqual("ftyp"u8)) return null;
        // The first brand may say only that it is a picture of this family. Then one of the next tells which.
        var end = Math.Min(Math.Min(data.Length, 64), BinaryPrimitives.ReadUInt32BigEndian(data));
        for (var at = 8; at + 4 <= end; at += at == 8 ? 8 : 4)
        {
            var brand = data.Slice(at, 4);
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return "AVIF";
            if (brand.StartsWith("hei"u8) || brand.StartsWith("hev"u8)) return "HEIC";
        }
        return data[8..12].SequenceEqual("mif1"u8) || data[8..12].SequenceEqual("msf1"u8) ? "HEIF" : null;
    }

    /// <summary>
    /// Reads the format and size. False for an unknown format and for a header that is cut short or has no size. The first bytes of a file are enough, but a PNG or WebP may say only
    /// at its end that it was stored on its side.
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> data, out PhotoHeader header)
    {
        Codecs.TiffPages? pages = null;
        var read = Stored(data, out header, ref pages);
        if (read) header = header.Seen(data, pages?.First ?? 0);
        return read;
    }

    /// <summary>The same size as people see it, when this one is as it is stored. The <paramref name="table"/> is that of the page of a TIFF.</summary>
    internal PhotoHeader Seen(ReadOnlySpan<byte> data, int table) => Width > 0 && new Exif(data, Format, table).Orientation >= 5 ? new(Format, Height, Width) : this;

    /// <summary>The format and the size as it is stored, before the photo is turned the right way up.</summary>
    internal static bool Stored(ReadOnlySpan<byte> data, out PhotoHeader header)
    {
        Codecs.TiffPages? pages = null;
        return Stored(data, out header, ref pages);
    }

    /// <summary>The same. The <paramref name="pages"/> of a TIFF are looked for when they are not known yet.</summary>
    internal static bool Stored(ReadOnlySpan<byte> data, out PhotoHeader header, ref Codecs.TiffPages? pages)
    {
        header = default;
        if (DetectFormat(data) is not { } format) return false;
        (int Width, int Height)? size = format switch
        {
            PhotoFormat.Jpeg => Jpeg(data, out _),
            PhotoFormat.Png => Png(data),
            PhotoFormat.WebP => WebP(data),
            PhotoFormat.Gif => data.Length < 10 ? null
                : (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..])),
            PhotoFormat.Avif => Codecs.Avif.Size(data, out _, out _),
            PhotoFormat.Tiff => Codecs.Tiff.Size(data, (pages ??= Codecs.TiffPages.Of(data)).First),
            _ => Bmp(data),
        };
        if (size is not { Width: > 0, Height: > 0 } found) return false;
        header = new(format, found.Width, found.Height);
        return true;
    }

    private static (int, int)? Png(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24 || !data[12..16].SequenceEqual("IHDR"u8)) return null;
        var width = BinaryPrimitives.ReadUInt32BigEndian(data[16..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(data[20..]);
        return width > int.MaxValue || height > int.MaxValue ? null : ((int)width, (int)height);
    }

    private static (int, int)? Bmp(ReadOnlySpan<byte> data)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[14..]) == 12)
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[18..]), BinaryPrimitives.ReadUInt16LittleEndian(data[20..]));
        var width = BinaryPrimitives.ReadInt32LittleEndian(data[18..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
        return height == int.MinValue ? null : (width, Math.Abs(height)); // a negative height means rows stored top to bottom
    }

    private static (int, int)? WebP(ReadOnlySpan<byte> data)
    {
        if (data.Length < 25) return null; // a tiny lossless file ends before byte 30
        var chunk = data[12..16];
        if (chunk.SequenceEqual("VP8X"u8)) return data.Length < 30 ? null : (1 + UInt24(data[24..]), 1 + UInt24(data[27..]));
        if (chunk.SequenceEqual("VP8L"u8))
        {
            if (data[20] != 0x2F) return null;
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..]);
            return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
        }
        if (data.Length < 30 || !chunk.SequenceEqual("VP8 "u8) || !data[23..26].SequenceEqual((ReadOnlySpan<byte>)[0x9D, 0x01, 0x2A])) return null;
        return (BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3FFF);

        static int UInt24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1] << 8 | bytes[2] << 16;
    }

    /// <summary>The size of a JPEG, and what it has that is <paramref name="missing"/> here to read it.</summary>
    internal static (int, int)? Jpeg(ReadOnlySpan<byte> data, out string? missing)
    {
        missing = null;
        // Every turn moves forward by at least one byte, so a crafted file cannot keep the loop alive.
        for (var at = 2; data.Length - at >= 4;)
        {
            if (data[at] != 0xFF) return null;
            var marker = data[at + 1];
            if (marker == 0xFF) { at++; continue; }                       // padding
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) { at += 2; continue; }
            if (marker is 0x00 or 0xD8 or 0xD9 or 0xDA) return null;      // not a marker, or the scan started and there was no frame header
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 2)..]);
            if (length < 2 || length > data.Length - at - 2) return null;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (length < 8 || data[at + 9] is var parts && (parts == 0 || length < 8 + 3 * parts)) return null;
                missing = marker switch
                {
                    0xC3 => "lossless compression",
                    0xC9 or 0xCA or 0xCB => "arithmetic coding",
                    > 0xC2 => "several pictures that build on each other",
                    _ => data[at + 4] == 12 ? "12 bits a colour" : null,
                };
                return (BinaryPrimitives.ReadUInt16BigEndian(data[(at + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(at + 5)..]));
            }
            at += 2 + length;
        }
        return null;
    }
}
