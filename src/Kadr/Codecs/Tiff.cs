using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>
/// One page of a TIFF, written from the specification of TIFF 6.0 and its supplements: scans and faxes above all. Samples of 1 to 16 bits, of which the upper eight
/// are used; grey, palette, RGB, CMYK, opacity; strips and tiles; unpacked, PackBits, LZW, Deflate, fax of group 3 and 4, and JPEG.
/// </summary>
internal static class Tiff
{
    /// <summary>Size of a page as it is stored, or null when there is none to read.</summary>
    public static (int Width, int Height)? Size(ReadOnlySpan<byte> data, int page, out string? missing)
    {
        var file = new TiffFile(data);
        missing = file.Missing;
        return page < file.Pages.Count && TiffPage.Size(file, file.Pages[page]) is { } found ? (found.Width, found.Height) : null;
    }

    /// <summary>How many pages there are, and whether the first may leave something transparent.</summary>
    public static bool Kind(ReadOnlySpan<byte> data, out int pages)
    {
        var file = new TiffFile(data);
        pages = file.Pages.Count;
        return pages > 0 && TiffPage.Read(file, file.Pages[0], out _) is { Alpha: >= 0 };
    }

    /// <summary>Where the table of a page begins, which has the same form as EXIF, or zero.</summary>
    public static int Table(ReadOnlySpan<byte> data, int page) => new TiffFile(data).Pages is var pages && page < pages.Count ? pages[page] : 0;

    /// <summary>The colour profile of a page, and whether its colours are four inks.</summary>
    public static ReadOnlySpan<byte> Profile(ReadOnlySpan<byte> data, int page, out bool inks)
    {
        inks = false;
        var file = new TiffFile(data);
        if (page >= file.Pages.Count) return default;
        inks = file.Number(file.Pages[page], 262) == TiffPage.Inks;
        return file.Bytes(file.Find(file.Pages[page], 34_675));
    }

    /// <summary>
    /// Null when the page is damaged, and when something is <paramref name="missing"/> here to read it. With <paramref name="inks"/> a CMYK page comes back as a JPEG
    /// would store it, 255 meaning none and black in place of opacity, for a colour profile to turn into something visible.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static Pixels? Decode(ReadOnlySpan<byte> data, int number, bool inks, long maxPixels, out string? missing, CancellationToken ct = default)
    {
        var file = new TiffFile(data);
        missing = file.Missing;
        if (number >= file.Pages.Count || TiffPage.Read(file, file.Pages[number], out missing) is not { } page) return null;
        var (width, height) = (page.Width, page.Height);
        if ((long)width * height > Math.Min(maxPixels, Array.MaxLength / 4)) return null;
        // Nothing is taken for the picture before it is known that the file can hold one of this size.
        if (!Enough(file, data, page)) return null;

        var fax = page.Packing is TiffPage.FaxRows or TiffPage.Fax3 or TiffPage.Fax4 ? new Fax(page.PieceWidth, page.Packing, page.FaxOptions) : null;
        using var deflate = page.Packing is TiffPage.Deflate or TiffPage.OldDeflate ? new TiffDeflate() : null;
        TiffPacking packing = fax ?? deflate ?? page.Packing switch
        {
            TiffPage.PackBits => new TiffRuns(),
            TiffPage.Lzw => new TiffLzw(),
            TiffPage.Jpeg => new TiffJpeg(page, file.Bytes(page.Tables), maxPixels, ct),
            _ => (TiffPacking)new TiffPlain(),
        };
        var photo = packing is TiffJpeg { Paints: true } one ? one : null;
        var shades = Shades(file, page);
        var upper = file.Little ? 1 : 0; // where the upper byte of a sample lies
        var row = GC.AllocateUninitializedArray<byte>(page.Stride);
        byte[] turned = [];
        var rgba = GC.AllocateUninitializedArray<byte>(width * height * 4); // every pixel is written, or null returned
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        if (page.Apart) pixels.Fill(0xFF000000); // then the samples come one by one
        for (var plane = 0; plane < (page.Apart ? page.Samples : 1); plane++)
        {
            if (page.Apart && plane >= page.Channels && plane != page.Alpha) continue;
            for (var piece = 0; piece < page.Across * page.Down; piece++)
            {
                ct.ThrowIfCancellationRequested();
                var packed = Piece(file, data, page, plane * page.Across * page.Down + piece);
                if (page.LowFirst)
                {
                    // On purpose for every packing and depth, as the common readers do it: the bits of all the data are turned, before anything is unpacked.
                    if (turned.Length < packed.Length) turned = GC.AllocateUninitializedArray<byte>(packed.Length);
                    TurnBits(packed, turned);
                    packed = turned.AsSpan(0, packed.Length);
                }
                if (page.Packing == TiffPage.Lzw && TiffLzw.IsOld(packed))
                {
                    missing = "a page packed with LZW in the old order of bits";
                    return null;
                }
                if (!packing.Start(packed)) return null;
                var (left, top) = (piece % page.Across * page.PieceWidth, piece / page.Across * page.PieceHeight);
                var (across, down) = (Math.Min(page.PieceWidth, width - left), Math.Min(page.PieceHeight, height - top));
                for (var y = top; y < top + down; y++)
                {
                    if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                    if (photo is not null)
                    {
                        if (!photo.Paint(packed, pixels.Slice(y * width + left, across))) return null;
                        continue;
                    }
                    if (!packing.Next(packed, row))
                    {
                        if (fax is { Uncompressed: true }) missing = "a fax with pixels that are not packed";
                        return null;
                    }
                    if (page.Differences) Add(row, page.Bits == 16, page.Apart ? 1 : page.Samples, file.Little);
                    var to = pixels.Slice(y * width + left, across);
                    if (shades is not null && plane == 0) Shade(row, page.Bits, page.Apart ? 1 : page.Samples, upper, shades, to);
                    if (page.Channels > 1 || page.Alpha >= 0) Spread(row, page, plane, upper, to);
                }
                if (!packing.End(packed)) return null;
            }
        }
        if (page.Meaning == TiffPage.Inks) FromInks(pixels, inks);
        else if (page.Multiplied) Divide(rgba);
        return new(width, height, rgba);
    }

    /// <summary>The data of a strip or tile. What the file does not have is left out, and then there are too few rows.</summary>
    [MethodImpl(Lanes.Hot)]
    private static ReadOnlySpan<byte> Piece(TiffFile file, ReadOnlySpan<byte> data, TiffPage page, int number)
    {
        var place = file.Value(page.Places, number);
        if (place >= data.Length) return default;
        var rest = data[(int)place..];
        // Old programs leave the lengths out. Of rows that are not packed they are known anyway, and one strip goes on to the end.
        var known = page.Lengths.Count > 0 ? file.Value(page.Lengths, number) : page.Packing == TiffPage.Plain || page.Places.Count == 1 ? uint.MaxValue : 0;
        if (page.Packing == TiffPage.Plain) known = (uint)Math.Min(known, (long)page.Stride * Rows(page, number));
        return known < rest.Length ? rest[..(int)known] : rest;
    }

    /// <summary>How many rows of a strip or tile lie in the picture.</summary>
    private static int Rows(TiffPage page, int number) => Math.Min(page.PieceHeight, page.Height - number / page.Across % page.Down * page.PieceHeight);

    /// <summary>
    /// Whether every strip and tile can hold its rows, as well as each packing can do at best. A blank page packed as a fax of group 4 takes one bit a row, so there
    /// that bit is all that can be asked for. Pieces may share their data where they are equal, but a file must not have its bytes read again and again.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Enough(TiffFile file, ReadOnlySpan<byte> data, TiffPage page)
    {
        const int Again = 4;
        var all = 0L;
        for (var i = 0; i < page.Across * page.Down * (page.Apart ? page.Samples : 1); i++)
        {
            var length = (long)Piece(file, data, page, i).Length;
            var rows = Rows(page, i);
            var most = page.Packing switch
            {
                TiffPage.PackBits => length * 64, // two bytes for 128
                TiffPage.Lzw => length * 2731, // 12 bits for the longest text there can be
                TiffPage.Deflate or TiffPage.OldDeflate => length * 1032,
                TiffPage.Jpeg => length * 512 * page.Samples, // a bit for a block
                TiffPage.FaxRows => length * 214, // 12 bits for 2560 pixels
                TiffPage.Fax3 when (page.FaxOptions & 1) == 0 => length * 214,
                TiffPage.Fax3 or TiffPage.Fax4 => length * 8 * page.Stride,
                _ => length,
            };
            if (length == 0 || most < (long)page.Stride * rows || (all += length) > (long)data.Length * Again) return false;
        }
        return true;
    }

    /// <summary>Where one sample tells the colour: every value it may have, of 16 bits the upper eight, as RGBA.</summary>
    [MethodImpl(Lanes.Hot)]
    private static uint[]? Shades(TiffFile file, TiffPage page)
    {
        if (page.Channels > 1) return null;
        var shades = new uint[256];
        var count = 1 << Math.Min(page.Bits, 8);
        if (page.Meaning == TiffPage.Palette)
        {
            // Colours have 16 bits. Some programs put bytes there, and then all of them are small.
            var most = 0u;
            for (var i = 0; i < count * 3; i++) most = Math.Max(most, file.Value(page.Colours, i));
            var shift = most < 256 ? 0 : 8;
            for (var i = 0; i < count; i++)
                shades[i] = 0xFF000000 | file.Value(page.Colours, i) >> shift | file.Value(page.Colours, count + i) >> shift << 8 | file.Value(page.Colours, count * 2 + i) >> shift << 16;
            return shades;
        }
        for (var i = 0; i < count; i++) shades[page.Meaning == TiffPage.White ? count - 1 - i : i] = 0xFF000000 | (uint)(i * 255 / (count - 1)) * 0x010101;
        return shades;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Shade(ReadOnlySpan<byte> row, int bits, int step, int upper, ReadOnlySpan<uint> shades, Span<uint> to)
    {
        if (bits == 1 && step == 1)
        {
            var (zero, one) = (shades[0], shades[1]);
            for (var x = 0; x < to.Length; x += 8)
            {
                int eight = row[x >> 3];
                var some = to.Slice(x, Math.Min(8, to.Length - x));
                // Most of a page is blank.
                if (eight is 0 or 255) some.Fill(eight == 0 ? zero : one);
                else for (var i = 0; i < some.Length; i++) some[i] = (eight << i & 128) == 0 ? zero : one;
            }
        }
        else if (bits == 8) for (int x = 0, from = 0; x < to.Length; x++, from += step) to[x] = shades[row[from]];
        else if (bits == 16) for (int x = 0, from = upper; x < to.Length; x++, from += step * 2) to[x] = shades[row[from]];
        else for (int x = 0, from = 0; x < to.Length; x++, from += step) to[x] = shades[Few(row, from, bits)];
    }

    /// <summary>A sample of less than eight bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Few(ReadOnlySpan<byte> row, int number, int bits) => row[number * bits >> 3] >> 8 - bits - (number * bits & 7) & (1 << bits) - 1;

    /// <summary>Puts the colours and the opacity of a row where they belong. In separate planes there is only one of them at a time.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Spread(ReadOnlySpan<byte> row, TiffPage page, int plane, int upper, Span<uint> pixels)
    {
        var to = MemoryMarshal.AsBytes(pixels);
        if (page.Apart)
        {
            if (plane > 0 || page.Channels > 1) Channel(row, 0, 1, page.Bits, upper, to, plane == page.Alpha ? 3 : plane);
            return;
        }
        if (page.Channels > 1)
        {
            if (page.Bits == 8 && page.Samples == 3)
            {
                var i = 0;
                if (Vector128.IsHardwareAccelerated)
                {
                    var (order, opaque) = (Vector128.Create((byte)0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255), Vector128.Create(0xFF000000));
                    for (; i + 4 <= pixels.Length && i * 3 + 16 <= row.Length; i += 4) (Vector128.Shuffle(Vector128.Create(row.Slice(i * 3, 16)), order).AsUInt32() | opaque).CopyTo(pixels[i..]);
                }
                for (var from = i * 3; i < pixels.Length; i++, from += 3) pixels[i] = 0xFF000000 | (uint)(row[from] | row[from + 1] << 8 | row[from + 2] << 16);
                return;
            }
            pixels.Fill(0xFF000000);
            for (var c = 0; c < page.Channels; c++) Channel(row, c, page.Samples, page.Bits, upper, to, c);
        }
        if (page.Alpha >= 0) Channel(row, page.Alpha, page.Samples, page.Bits, upper, to, 3);
    }

    [MethodImpl(Lanes.Hot)]
    private static void Channel(ReadOnlySpan<byte> row, int first, int step, int bits, int upper, Span<byte> to, int channel)
    {
        if (bits == 8) for (int x = channel, from = first; x < to.Length; x += 4, from += step) to[x] = row[from];
        else if (bits == 16) for (int x = channel, from = first * 2 + upper; x < to.Length; x += 4, from += step * 2) to[x] = row[from];
        else for (int x = channel, from = first; x < to.Length; x += 4, from += step) to[x] = (byte)(Few(row, from, bits) * 255 / ((1 << bits) - 1));
    }

    /// <summary>Turns differences back into samples.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Add(Span<byte> row, bool wide, int step, bool little)
    {
        if (!wide && step == 3)
        {
            var (red, green, blue) = ((byte)0, (byte)0, (byte)0);
            for (var i = 0; i + 2 < row.Length; i += 3)
            {
                row[i] = red += row[i];
                row[i + 1] = green += row[i + 1];
                row[i + 2] = blue += row[i + 2];
            }
        }
        else if (!wide) for (var i = step; i < row.Length; i++) row[i] += row[i - step];
        else if (little) for (var i = step * 2; i + 1 < row.Length; i += 2) BinaryPrimitives.WriteUInt16LittleEndian(row[i..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(row[i..]) + BinaryPrimitives.ReadUInt16LittleEndian(row[(i - step * 2)..])));
        else for (var i = step * 2; i + 1 < row.Length; i += 2) BinaryPrimitives.WriteUInt16BigEndian(row[i..], (ushort)(BinaryPrimitives.ReadUInt16BigEndian(row[i..]) + BinaryPrimitives.ReadUInt16BigEndian(row[(i - step * 2)..])));
    }

    [MethodImpl(Lanes.Hot)]
    private static void TurnBits(ReadOnlySpan<byte> from, Span<byte> to)
    {
        for (var i = 0; i < from.Length; i++)
        {
            int value = from[i];
            value = value >> 4 | value << 4;
            value = value >> 2 & 0x33 | (value & 0x33) << 2;
            to[i] = (byte)(value >> 1 & 0x55 | (value & 0x55) << 1);
        }
    }

    /// <summary>Inks are stored with 0 for none. A JPEG has it the other way round, and so do its profiles here.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void FromInks(Span<uint> pixels, bool raw)
    {
        for (var i = 0; i < pixels.Length; i++)
        {
            var inks = ~pixels[i];
            pixels[i] = raw ? inks : Times(inks & 255, inks >> 24) | Times(inks >> 8 & 255, inks >> 24) << 8 | Times(inks >> 16 & 255, inks >> 24) << 16 | 0xFF000000;
        }

        static uint Times(uint ink, uint black) => (ink * black + 127) / 255;
    }

    /// <summary>Colours that were multiplied by their opacity become as they were.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Divide(Span<byte> rgba)
    {
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            if (alpha == 255) continue;
            for (var c = i; c < i + 3; c++) rgba[c] = alpha == 0 ? (byte)0 : (byte)Math.Min(255, (rgba[c] * 255 + alpha / 2) / alpha);
        }
    }
}
