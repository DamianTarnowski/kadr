using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>
/// Where the table of each page begins, and what the file has that cannot be read here. There are none when something is missing, and when the file is damaged. Every table
/// leads to the next, so to find one all before it have to be gone through. That is why this is made once and handed on.
/// </summary>
internal sealed record TiffPages(List<int> Tables, string? Missing)
{
    /// <summary>The table of the first page, or zero.</summary>
    public int First => Tables.Count > 0 ? Tables[0] : 0;

    public static TiffPages Of(ReadOnlySpan<byte> file) => new(new TiffFile(file).Pages(out var missing), missing);
}

/// <summary>
/// The tables of a TIFF 6.0 file: which pages there are and what is said about each. A table may lie anywhere and leads to the next one, so nothing here trusts a
/// number before it has been compared with the length of the file.
/// </summary>
internal readonly ref struct TiffFile(ReadOnlySpan<byte> file)
{
    private const int MostPages = 10_000;

    private readonly ReadOnlySpan<byte> _file = file;
    private readonly bool _little = file.StartsWith("II*\0"u8);

    /// <summary>Goes through the tables from the first to the last.</summary>
    [MethodImpl(Lanes.Hot)]
    public List<int> Pages(out string? missing)
    {
        missing = null;
        if (_file.Length < 8 || !_little && !_file.StartsWith("MM\0*"u8)) return [];
        List<int> all = [], whole = [];
        var taken = 8L;
        for (var next = Long(4); next != 0;)
        {
            if (next < 8 || next > _file.Length - 6) return [];
            var at = (int)next;
            var size = 2 + Short(at) * 12 + 4;
            // Tables do not lie on each other. When all of them together are longer than the file, the chain leads back into itself.
            if (size == 6 || size > _file.Length - at || (taken += size) > _file.Length) return [];
            if (all.Count == MostPages)
            {
                missing = $"more than {MostPages} pages";
                return [];
            }
            all.Add(at);
            // A small copy of a page and a mask for one are not pages. The second tag is the older way to say it.
            if ((Number(at, 254) & 5) == 0 && Number(at, 255) != 2) whole.Add(at);
            next = Long(at + size - 4);
        }
        if (all.Count == 0) return [];
        // Cameras keep their raw photos in tables like these, with a small picture in place of the first page.
        if (Find(all[0], 50_706).Count > 0 || whole.Count == 0 && Find(all[0], 330).Count > 0 || _file[8..].StartsWith("CR\u0002"u8))
        {
            missing = "a raw photo of a camera";
            return [];
        }
        return whole.Count > 0 ? whole : all;
    }

    /// <summary>Whether the lower byte of a number comes first.</summary>
    public bool Little => _little;

    /// <summary>The values under one tag: how many, of how many bytes each, and where. None when there is no such tag or its values reach out of the file.</summary>
    public readonly record struct Field(int Type, int Count, int At)
    {
        public int Size => SizeOf(Type);

        public static int SizeOf(int type) => type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 11 or 13 => 4, 5 or 10 or 12 => 8, _ => 0 };
    }

    [MethodImpl(Lanes.Hot)]
    public Field Find(int table, int tag)
    {
        var count = Short(table);
        for (int i = 0, at = table + 2; i < count; i++, at += 12)
        {
            if (Short(at) != tag) continue;
            var type = Short(at + 2);
            var (values, bytes) = (Long(at + 4), Field.SizeOf(type) * (long)Long(at + 4));
            var from = bytes <= 4 ? (uint)at + 8 : Long(at + 8);
            return bytes == 0 || from > _file.Length - bytes ? default : new(type, (int)values, (int)from);
        }
        return default;
    }

    /// <summary>One of the whole numbers of a field, which has as many. Other types give a number that nothing accepts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Value(Field field, int index) => field.Type switch
    {
        3 => (uint)Short(field.At + index * 2),
        4 or 13 => Long(field.At + index * 4),
        1 => _file[field.At + index],
        _ => uint.MaxValue,
    };

    /// <summary>The first number under a tag, or another one when there is none.</summary>
    public uint Number(int table, int tag, uint otherwise = 0) => Find(table, tag) is { Count: > 0 } field ? Value(field, 0) : otherwise;

    /// <summary>The first fraction under a tag, or not a number.</summary>
    public double Fraction(int table, int tag) => Find(table, tag) is { Type: 5, Count: > 0 } field ? Long(field.At) / (double)Long(field.At + 4) : double.NaN;

    /// <summary>The values of a field as they are, when they are bytes.</summary>
    public ReadOnlySpan<byte> Bytes(Field field) => field.Size == 1 ? _file.Slice(field.At, field.Count) : default;

    private uint Long(int at) => _little ? BinaryPrimitives.ReadUInt32LittleEndian(_file[at..]) : BinaryPrimitives.ReadUInt32BigEndian(_file[at..]);

    private int Short(int at) => _little ? BinaryPrimitives.ReadUInt16LittleEndian(_file[at..]) : BinaryPrimitives.ReadUInt16BigEndian(_file[at..]);
}

/// <summary>What the table of one page says about its picture, checked as far as it can be without its data.</summary>
internal sealed class TiffPage
{
    /// <summary>Strips or tiles. Every one is unpacked on its own, which takes some microseconds however small it is. A page of 64 megapixels in tiles of 64 × 64 has 16,000.</summary>
    private const int MostPieces = 100_000;

    public const int White = 0, Black = 1, Rgb = 2, Palette = 3, Inks = 5, Luma = 6; // what zero or the colours mean
    public const int Plain = 1, FaxRows = 2, Fax3 = 3, Fax4 = 4, Lzw = 5, Jpeg = 7, Deflate = 8, OldDeflate = 32_946, PackBits = 32_773;

    public int Width { get; private init; }
    public int Height { get; private init; }

    /// <summary>
    /// How often every row is shown. The usual faxes have 204 columns to the inch and only 98 rows. Shown once, a page would be half as high as it was, and a file made of it
    /// could not say so. Twice is what the finer faxes have, 196.
    /// </summary>
    public int Times { get; private init; } = 1;

    /// <summary>The height with every row shown as often as it has to be.</summary>
    public int Tall => Height * Times;

    /// <summary>Bits of a sample, samples of a pixel, and how many of those say its colour.</summary>
    public int Bits { get; private set; }
    public int Samples { get; private set; }
    public int Channels { get; private set; }

    /// <summary>Which sample is opacity, or none below zero, and whether the colours are already multiplied by it.</summary>
    public int Alpha { get; private set; } = -1;
    public bool Multiplied { get; private set; }

    public int Packing { get; private set; }
    public int Meaning { get; private set; }

    /// <summary>Whether every sample has strips or tiles of its own.</summary>
    public bool Apart { get; private set; }

    /// <summary>Whether each sample is stored as the difference to the one on the left.</summary>
    public bool Differences { get; private set; }

    /// <summary>Whether the lowest bit of a byte comes first.</summary>
    public bool LowFirst { get; private set; }

    public int FaxOptions { get; private set; }

    /// <summary>Size of a strip or tile, and how many there are in a row and in a column.</summary>
    public int PieceWidth { get; private set; }
    public int PieceHeight { get; private set; }
    public int Across { get; private set; }
    public int Down { get; private set; }

    /// <summary>Bytes of one row of a strip or tile when it is unpacked.</summary>
    public int Stride { get; private set; }

    public TiffFile.Field Places { get; private set; }
    public TiffFile.Field Lengths { get; private set; }
    public TiffFile.Field Colours { get; private set; }
    public TiffFile.Field Tables { get; private set; }

    /// <summary>Only the size of the page, or null when it has none.</summary>
    public static TiffPage? Size(TiffFile file, int table)
    {
        var (width, height) = (file.Number(table, 256), file.Number(table, 257));
        if (width is 0 or > int.MaxValue || height is 0 or > int.MaxValue) return null;
        // Only of faxes is it known that their rows are that far apart.
        var flat = file.Number(table, 259) is FaxRows or Fax3 or Fax4 && file.Fraction(table, 282) / file.Fraction(table, 283) is > 1.8 and < 2.3;
        return flat && height > int.MaxValue / 2 ? null : new() { Width = (int)width, Height = (int)height, Times = flat ? 2 : 1 };
    }

    /// <summary>Null when the table makes no sense, and when something is <paramref name="missing"/> here to read the page.</summary>
    [MethodImpl(Lanes.Hot)]
    public static TiffPage? Read(TiffFile file, int table, out string? missing)
    {
        missing = null;
        if (Size(file, table) is not { } page) return null;
        var packing = file.Number(table, 259, Plain);
        missing = packing switch
        {
            Plain or FaxRows or Fax3 or Fax4 or Lzw or Jpeg or Deflate or OldDeflate or PackBits => null,
            6 => "a page packed as JPEG in the old way",
            34_712 or 33_003 or 33_005 => "a page packed as JPEG 2000",
            50_000 => "a page packed with Zstandard",
            50_001 => "a page packed as WebP",
            34_925 => "a page packed with LZMA",
            _ => $"a page packed in a way with the number {packing}",
        };
        if (missing is not null) return null;
        page.Packing = (int)packing;
        var fax = page.Packing is FaxRows or Fax3 or Fax4;

        var samples = file.Number(table, 277, 1);
        if (samples == 0) return null;
        if (samples > 8) missing = $"{samples} channels";
        var depths = file.Find(table, 258);
        var bits = depths.Count > 0 ? file.Value(depths, 0) : 1;
        for (var i = 1; i < depths.Count && i < samples; i++) if (file.Value(depths, i) != bits) missing = "channels of different depths";
        if (bits is not (1 or 2 or 4 or 8 or 16)) missing = $"samples of {bits} bits";
        var formats = file.Find(table, 339);
        for (var i = 0; i < formats.Count && i < samples; i++) if (file.Value(formats, i) is not (1 or 4)) missing = "samples that are not whole numbers above zero";
        if (missing is not null) return null;
        (page.Samples, page.Bits) = ((int)samples, (int)bits);

        var meaning = file.Number(table, 262, (uint)(samples >= 3 ? Rgb : fax ? White : Black));
        missing = meaning switch
        {
            White or Black or Rgb or Inks => null,
            Palette => bits == 16 ? "a palette of 16 bits" : null,
            Luma => page.Packing == Jpeg ? null : "colours stored as YCbCr without JPEG",
            4 => "a mask in place of a page",
            8 or 9 or 10 => "colours stored as Lab",
            32_803 or 34_892 => "a raw photo of a camera",
            32_844 or 32_845 => "colours stored as logarithms",
            _ => $"colours of a kind with the number {meaning}",
        };
        if (meaning == Inks && file.Number(table, 332, 1) != 1) missing = "inks other than cyan, magenta, yellow and black";
        if (missing is not null) return null;
        page.Meaning = (int)meaning;
        page.Channels = page.Meaning switch { Rgb or Luma => 3, Inks => 4, _ => 1 };
        if (page.Samples < page.Channels || fax && (page.Bits, page.Samples) != (1, 1) || page.Packing == Jpeg && page.Bits != 8) return null;
        page.Apart = page.Samples > 1 && file.Number(table, 284, 1) == 2;
        if (page.Meaning == Luma && page.Apart) missing = "colours stored as YCbCr in separate planes";

        // What the other samples are has to be said. When it is not, they are no reason to hide anything of the picture.
        var others = file.Find(table, 338);
        if (page.Meaning != Inks)
            for (var i = 0; i < others.Count && page.Alpha < 0 && page.Channels + i < page.Samples; i++)
                if (file.Value(others, i) is (1 or 2) and var kind) (page.Alpha, page.Multiplied) = (page.Channels + i, kind == 1);

        if (page.Packing is Lzw or Deflate or OldDeflate)
        {
            var guess = file.Number(table, 317, 1);
            page.Differences = guess == 2;
            if (guess is not (1 or 2) || page.Differences && page.Bits < 8) missing = $"a predictor with the number {guess} for samples of {page.Bits} bits";
        }
        if (missing is not null) return null;
        page.LowFirst = file.Number(table, 266, 1) == 2 && page.Packing != Jpeg;
        page.FaxOptions = page.Packing switch { Fax3 => (int)file.Number(table, 292), Fax4 => (int)file.Number(table, 293), _ => 0 };
        page.Colours = file.Find(table, 320);
        if (page.Meaning == Palette && page.Colours is not { Type: 3 } || page.Meaning == Palette && page.Colours.Count < 3 << page.Bits) return null;
        page.Tables = file.Find(table, 347);

        long wide = file.Number(table, 322), high = file.Number(table, 323);
        var tiled = wide > 0 || high > 0;
        // Tiles come in steps of 16, so there are never as many as there are pixels.
        if (tiled && (wide is 0 or > 65_536 || high is 0 or > 65_536 || (wide | high) % 16 != 0)) return null;
        if (!tiled) (wide, high) = (page.Width, Math.Min(file.Number(table, 278, uint.MaxValue), page.Height));
        if (high == 0) return null;
        (page.PieceWidth, page.PieceHeight) = ((int)wide, (int)high);
        var (across, down) = ((page.Width + wide - 1) / wide, (page.Height + high - 1) / high);
        var pieces = across * down * (page.Apart ? page.Samples : 1); // each of the three is small enough for this
        // The first programs with tiles listed them under the tags of strips.
        if (tiled) (page.Places, page.Lengths) = (file.Find(table, 324), file.Find(table, 325));
        if (page.Places.Count == 0) (page.Places, page.Lengths) = (file.Find(table, 273), file.Find(table, 279));
        if (pieces > page.Places.Count || page.Lengths.Count > 0 && pieces > page.Lengths.Count) return null;
        if (pieces > MostPieces)
        {
            missing = $"a page in {pieces} pieces";
            return null;
        }
        // A tile is unpacked over its whole width, however little of it lies in the page, so a small page must not stand for a huge one. Tiles no larger than the page
        // never cover four times as much, and the usual ones may be larger than a small page.
        if (across * wide * (down * high) > Math.Max(4L * page.Width * page.Height, 1 << 24))
        {
            missing = "tiles far larger than the page";
            return null;
        }
        (page.Across, page.Down) = ((int)across, (int)down);
        var stride = (wide * page.Bits * (page.Apart ? 1 : page.Samples) + 7) / 8;
        if (stride > Array.MaxLength) return null;
        page.Stride = (int)stride;
        return page;
    }
}
