using System.Buffers.Binary;

namespace Kadr;

/// <summary>Finds one thing in EXIF: which way up the photo is. Anything odd means "as stored".</summary>
internal static class Exif
{
    /// <summary>EXIF orientation from 1 to 8.</summary>
    public static int Orientation(ReadOnlySpan<byte> file, PhotoFormat format)
    {
        var block = format switch
        {
            PhotoFormat.Jpeg => InJpeg(file),
            PhotoFormat.Png => InPng(file),
            PhotoFormat.WebP => InWebP(file),
            _ => default,
        };
        if (block.StartsWith("Exif\0\0"u8)) block = block[6..];
        if (block.Length < 8) return 1;
        var little = block.StartsWith("II*\0"u8);
        if (!little && !block.StartsWith("MM\0*"u8)) return 1;
        var at = Long(block[4..]);
        if (at > block.Length - 2) return 1;
        var entries = block[((int)at + 2)..];
        for (int left = Short(block[(int)at..]); left > 0 && entries.Length >= 12; left--, entries = entries[12..])
            if (Short(entries) == 0x0112) return Short(entries[2..]) == 3 && Long(entries[4..]) == 1 && Short(entries[8..]) is >= 1 and <= 8 and var found ? found : 1;
        return 1;

        uint Long(ReadOnlySpan<byte> from) => little ? BinaryPrimitives.ReadUInt32LittleEndian(from) : BinaryPrimitives.ReadUInt32BigEndian(from);

        int Short(ReadOnlySpan<byte> from) => little ? BinaryPrimitives.ReadUInt16LittleEndian(from) : BinaryPrimitives.ReadUInt16BigEndian(from);
    }

    private static ReadOnlySpan<byte> InJpeg(ReadOnlySpan<byte> file)
    {
        for (var at = 2; at + 4 <= file.Length && file[at] == 0xFF;)
        {
            var marker = file[at + 1];
            if (marker == 0xFF) { at++; continue; }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) { at += 2; continue; }
            if (marker is 0xD8 or 0xD9 or 0xDA) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(file[(at + 2)..]);
            if (length < 2 || at + 2 + length > file.Length) break;
            var body = file.Slice(at + 4, length - 2);
            if (marker == 0xE1 && body.StartsWith("Exif\0\0"u8)) return body;
            at += 2 + length;
        }
        return default;
    }

    private static ReadOnlySpan<byte> InPng(ReadOnlySpan<byte> file)
    {
        for (var at = 8; file.Length - at >= 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            if (length > file.Length - at - 12) break;
            if (file.Slice(at + 4, 4).SequenceEqual("eXIf"u8)) return file.Slice(at + 8, (int)length);
            at += 12 + (int)length;
        }
        return default;
    }

    private static ReadOnlySpan<byte> InWebP(ReadOnlySpan<byte> file)
    {
        for (var at = 12; file.Length - at >= 8;)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(file[(at + 4)..]);
            if (length > file.Length - at - 8) break;
            if (file.Slice(at, 4).SequenceEqual("EXIF"u8)) return file.Slice(at + 8, (int)length);
            if (length + (length & 1) >= file.Length - at - 8) break;
            at += 8 + (int)(length + (length & 1));
        }
        return default;
    }
}
