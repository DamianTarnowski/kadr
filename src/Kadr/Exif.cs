using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Kadr;

/// <summary>Reads a few things from EXIF: which way up the photo is, when it was taken and where. Whatever is odd counts as not there.</summary>
internal readonly ref struct Exif
{
    private readonly ReadOnlySpan<byte> _block;
    private readonly bool _little;
    private readonly int _turned, _main;

    /// <summary>A TIFF is made of the same tables as EXIF, and the first <paramref name="table"/> is that of the page.</summary>
    public Exif(ReadOnlySpan<byte> file, PhotoFormat format, int table = 0)
    {
        var block = format switch
        {
            PhotoFormat.Jpeg => InJpeg(file, out _),
            PhotoFormat.Png => InPng(file, out _),
            PhotoFormat.WebP => Codecs.WebP.Find(file, "EXIF"u8),
            PhotoFormat.Avif => Codecs.Avif.Exif(file),
            PhotoFormat.Tiff => file,
            _ => default,
        };
        if (format == PhotoFormat.Tiff) _main = table;
        if (format == PhotoFormat.Avif) _turned = Codecs.Avif.Orientation(file);
        if (block.StartsWith("Exif\0\0"u8)) block = block[6..];
        _little = block.StartsWith("II*\0"u8);
        if (block.Length >= 8 && (_little || block.StartsWith("MM\0*"u8))) _block = block;
    }

    /// <summary>EXIF orientation from 1 to 8. AVIF has its own way to say it, and there that of EXIF does not count.</summary>
    public int Orientation => _turned > 0 ? _turned : Find(Main, 0x0112) is { IsEmpty: false } entry && Short(entry[2..]) == 3 && Long(entry[4..]) == 1 && Short(entry[8..]) is >= 1 and <= 8 and var found ? found : 1;

    public DateTime? Taken => DateTime.TryParseExact(Text(Find(Table(0x8769), 0x9003)), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var when) ? when : null;

    public TimeSpan? TakenOffset
    {
        get
        {
            var text = Text(Find(Table(0x8769), 0x9011));
            if (Taken is null || text is not ['+' or '-', ..] || !TimeSpan.TryParseExact(text[1..], "hh\\:mm", CultureInfo.InvariantCulture, out var offset) || offset.TotalHours > 14) return null;
            return text[0] == '-' ? -offset : offset;
        }
    }

    public PhotoLocation? Location
    {
        get
        {
            var table = Table(0x8825);
            if (Degrees(Find(table, 2)) is not { } north || Degrees(Find(table, 4)) is not { } east || north > 90 || east > 180) return null;
            if (north == 0 && east == 0) return null; // cameras write this when they do not know
            var (up, side) = (Text(Find(table, 1)), Text(Find(table, 3)));
            return up is "N" or "S" && side is "E" or "W" ? new(up == "S" ? -north : north, side == "W" ? -east : east) : null;
        }
    }

    private uint Main => _main > 0 ? (uint)_main : _block.IsEmpty ? 0 : Long(_block[4..]);

    /// <summary>Where another table begins, named by an entry of the first one.</summary>
    private uint Table(int tag) => Find(Main, tag) is { IsEmpty: false } entry && Short(entry[2..]) is 4 or 13 && Long(entry[4..]) == 1 ? Long(entry[8..]) : 0;

    /// <summary>The twelve bytes of an entry, or nothing.</summary>
    private ReadOnlySpan<byte> Find(uint table, int tag)
    {
        if (table < 8 || table > _block.Length - 2) return default;
        var entries = _block[((int)table + 2)..];
        for (var left = Short(_block[(int)table..]); left > 0 && entries.Length >= 12; left--, entries = entries[12..]) if (Short(entries) == tag) return entries[..12];
        return default;
    }

    /// <summary>What an entry says, when it is of this type and not longer than expected.</summary>
    private ReadOnlySpan<byte> Value(ReadOnlySpan<byte> entry, int type, int size, int most)
    {
        if (entry.IsEmpty || Short(entry[2..]) != type || Long(entry[4..]) is var count && (count == 0 || count > most)) return default;
        var length = (int)count * size;
        if (length <= 4) return entry.Slice(8, length);
        return Long(entry[8..]) is var at && at <= _block.Length - length ? _block.Slice((int)at, length) : default;
    }

    /// <summary>Text ends at the first zero, and some cameras leave other bytes behind it.</summary>
    private string Text(ReadOnlySpan<byte> entry)
    {
        var text = Value(entry, 2, 1, 32);
        return Encoding.ASCII.GetString(text.IndexOf((byte)0) is >= 0 and var end ? text[..end] : text).TrimEnd(' ');
    }

    private double? Degrees(ReadOnlySpan<byte> entry)
    {
        var parts = Value(entry, 5, 8, 3);
        if (parts.Length != 24) return null;
        var degrees = 0d;
        for (var (i, unit) = (0, 1); i < 24; i += 8, unit *= 60)
        {
            var (over, under) = (Long(parts[i..]), Long(parts[(i + 4)..]));
            if (under == 0 && over > 0 || under == 0 && i == 0) return null;
            degrees += under == 0 ? 0 : (double)over / under / unit;
        }
        return degrees;
    }

    private uint Long(ReadOnlySpan<byte> from) => _little ? BinaryPrimitives.ReadUInt32LittleEndian(from) : BinaryPrimitives.ReadUInt32BigEndian(from);

    private int Short(ReadOnlySpan<byte> from) => _little ? BinaryPrimitives.ReadUInt16LittleEndian(from) : BinaryPrimitives.ReadUInt16BigEndian(from);

    private static ReadOnlySpan<byte> InJpeg(ReadOnlySpan<byte> file, out bool settled)
    {
        settled = false;
        for (var at = 2; file.Length - at >= 4 && file[at] == 0xFF;)
        {
            var marker = file[at + 1];
            if (marker == 0xFF) { at++; continue; }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) { at += 2; continue; }
            settled = marker is 0xD8 or 0xD9 or 0xDA;
            if (settled) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(file[(at + 2)..]);
            if (length < 2 || length > file.Length - at - 2) break;
            var body = file.Slice(at + 4, length - 2);
            if (marker == 0xE1 && body.StartsWith("Exif\0\0"u8))
            {
                settled = true;
                return body;
            }
            at += 2 + length;
        }
        return default;
    }

    /// <summary>
    /// Whether a file of which only the <paramref name="start"/> has come may still say that it lies on its side. A JPEG and a PNG have to say so before their pixels, and a WebP
    /// says at the beginning that EXIF will follow at the end.
    /// </summary>
    public static bool MayStillTurn(ReadOnlySpan<byte> start, PhotoFormat format)
    {
        if (format == PhotoFormat.WebP)
            return start.Length > 20 && start[12..16].SequenceEqual("VP8X"u8) && (start[20] & 8) != 0 && BinaryPrimitives.ReadUInt32LittleEndian(start[4..]) > start.Length - 8
                && Codecs.WebP.Find(start, "EXIF"u8).IsEmpty;
        var settled = true;
        if (format == PhotoFormat.Jpeg) InJpeg(start, out settled);
        else if (format == PhotoFormat.Png) InPng(start, out settled);
        return !settled;
    }

    private static ReadOnlySpan<byte> InPng(ReadOnlySpan<byte> file, out bool settled)
    {
        settled = false;
        for (var at = 8; file.Length - at >= 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            var type = file.Slice(at + 4, 4);
            settled |= type.SequenceEqual("IDAT"u8);
            if (length > file.Length - at - 12 || type.SequenceEqual("IEND"u8)) break; // what follows the end is no part of the picture
            if (type.SequenceEqual("eXIf"u8))
            {
                settled = true;
                return file.Slice(at + 8, (int)length);
            }
            at += 12 + (int)length;
        }
        return default;
    }
}
