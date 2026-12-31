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
    /// <summary>Of a file with 16 bits a sample: whether the decoder saw that no pixel without opacity has a colour. In these 8 bits a dark one could no longer be seen.</summary>
    public bool NothingHidden { get; init; }

    /// <summary>Whether more lies in the compressed data than the picture. It does no harm here, but must not be handed on with them.</summary>
    public bool Spare { get; init; }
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
        var packed = new List<(int At, int Length)>();
        var used = 0L;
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
                packed.Add((at - 4 - body.Length, body.Length));
                used += body.Length;
            }
            else if (type.SequenceEqual("IEND"u8)) ended = true;
            else if (critical) return null;
        }
        if (header is not { } h || (h.Colour == 3 && palette.IsEmpty)) return null;
        // Deflate never packs better than 1032 to 1. A file too short for its picture is turned away before any memory is taken for it.
        if ((long)h.Width * h.Height * h.BitsPerPixel / 8 > used * 1032) return null;
        var picture = Unpack(h, palette, transparency, file, packed, bright, ct);
        if (picture is not null && h.Depth < 16) bright?.Apply(picture, ct);
        return picture;
    }

    [MethodImpl(Lanes.Hot)]
    private static Pixels? Unpack(Header h, ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency, ReadOnlySpan<byte> file, List<(int At, int Length)> packed, HighRange? bright, CancellationToken ct)
    {
        var lookup = Lookup(h, palette, transparency);
        var hidden = false;
        var result = GC.AllocateUninitializedArray<byte>(h.Width * h.Height * 4); // every pixel is written, or null returned
        var longest = (int)(((long)h.Width * h.BitsPerPixel + 7) / 8 + 1);
        var data = new Inflate(file, packed, longest, (long)longest * h.Height, ct);
        if (h is { Depth: 8, Colour: 6, Interlaced: false } or { Depth: 8, Colour: 2, Interlaced: false } && (h.Colour == 6 || transparency.Length < 6))
        {
            if (!UnpackPhoto(h.Width, h.Height, h.Colour == 6, ref data, MemoryMarshal.Cast<byte, uint>(result.AsSpan()), ct)) return null;
            return data.Sound() ? new(h.Width, h.Height, result) { Spare = data.Spare } : null;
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
                if (!data.Take(row.Length, out var bytes)) return null;
                bytes.CopyTo(row);
                if (!Unfilter(row[0], row.AsSpan(1), above.AsSpan(1), Math.Max(1, h.BitsPerPixel / 8))) return null;
                var target = result.AsSpan(line * h.Width * 4, h.Width * 4);
                if (!Expand(h, row.AsSpan(1), lookup, transparency, target[(x * 4)..], width, stepX * 4)) return null;
                if (h.Depth == 16 && !hidden && (h.Colour is 4 or 6 || !transparency.IsEmpty)) hidden = Hides(row.AsSpan(1), h.BitsPerPixel / 8, h.Colour is 0 or 4 ? 2 : 6, target[(x * 4)..], width, stepX * 4);
                if (fine.Length > 0)
                {
                    Fine(row.AsSpan(1), h.BitsPerPixel / 16, fine);
                    bright!.Convert(fine.AsSpan(0, width), fine.AsSpan(width, width), fine.AsSpan(width * 2), target[(x * 4)..], stepX);
                }
                (row, above) = (above, row);
            }
        }
        return data.Sound() ? new(h.Width, h.Height, result) { NothingHidden = h.Depth == 16 && !hidden, Spare = data.Spare } : null;
    }

    /// <summary>
    /// Plain 8-bit RGB and RGBA, which is nearly every photo. A row is first spread into the picture and then unfiltered there, whole pixels at
    /// a time. Without an alpha channel everything around the picture counts as opaque, and so the filters keep alpha at 255 by themselves.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static bool UnpackPhoto(int width, int height, bool alpha, ref Inflate data, Span<uint> picture, CancellationToken ct)
    {
        var size = alpha ? 4 : 3;
        var edge = alpha ? 0 : 0xFF000000;
        var first = new uint[width];
        first.AsSpan().Fill(edge);
        ReadOnlySpan<uint> above = first;
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (!data.Take(1 + width * size, out var row)) return false;
            var line = picture.Slice(y * width, width);
            if (alpha) MemoryMarshal.Cast<byte, uint>(row[1..]).CopyTo(line);
            else Spread(row[1..], line, row[0] == 0 ? edge : 0);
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
            for (; x < line.Length; x++) line[x] = (uint)(row[x * 3] | row[x * 3 + 1] << 8 | row[x * 3 + 2] << 16) | alpha;
        }

        static void Sub(Span<uint> line, uint left)
        {
            var x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                // Each pixel is the sum of all before it, so four of them take two additions among themselves and one of what lies to the left.
                var byOne = Vector128.Create(255, 255, 255, 255, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, (byte)11);
                var byTwo = Vector128.Create(255, 255, 255, 255, 255, 255, 255, 255, 0, 1, 2, 3, 4, 5, 6, (byte)7);
                var before = Vector128.Create(left);
                for (; x <= line.Length - 4; x += 4)
                {
                    var four = Vector128.Create(line.Slice(x, 4)).AsByte();
                    four += Vector128.Shuffle(four, byOne);
                    four += Vector128.Shuffle(four, byTwo) + before.AsByte();
                    four.AsUInt32().CopyTo(line.Slice(x, 4));
                    before = Vector128.Shuffle(four.AsUInt32(), Vector128.Create(3u));
                }
                left = before.ToScalar();
            }
            for (; x < line.Length; x++) line[x] = left = Add(line[x], left);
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

        static void Average(Span<uint> line, ReadOnlySpan<uint> above, uint edge)
        {
            var left = Vector128.CreateScalar(edge).AsByte();
            var x = 0;
            for (; x <= Math.Min(line.Length, above.Length) - 4; x += 4)
            {
                var (up, change) = (Vector128.Create(above.Slice(x, 4)), Vector128.Create(line.Slice(x, 4)));
                var first = Lanes.Middle(left, up.AsByte()) + change.AsByte();
                var second = Lanes.Middle(first, Vector128.Shuffle(up, Vector128.Create(1u)).AsByte()) + Vector128.Shuffle(change, Vector128.Create(1u)).AsByte();
                var third = Lanes.Middle(second, Vector128.Shuffle(up, Vector128.Create(2u)).AsByte()) + Vector128.Shuffle(change, Vector128.Create(2u)).AsByte();
                left = Lanes.Middle(third, Vector128.Shuffle(up, Vector128.Create(3u)).AsByte()) + Vector128.Shuffle(change, Vector128.Create(3u)).AsByte();
                Lanes.Low(Lanes.Low(first.AsInt32(), second.AsInt32()).AsInt64(), Lanes.Low(third.AsInt32(), left.AsInt32()).AsInt64()).AsUInt32().CopyTo(line.Slice(x, 4));
            }
            for (; x < line.Length && x < above.Length; x++)
            {
                left = Lanes.Middle(left, Vector128.CreateScalar(above[x]).AsByte()) + Vector128.CreateScalar(line[x]).AsByte();
                line[x] = left.AsUInt32().ToScalar();
            }
        }

        static void Paeth(Span<uint> line, ReadOnlySpan<uint> above, uint edge)
        {
            Vector128<short> left = Wide(edge), corner = left;
            // One pixel alone, so that afterwards there is always one above to the left. Then four at a time, and the rest.
            for (var x = 0; x < line.Length && x < above.Length;)
            {
                if (x > 0 && x <= Math.Min(line.Length, above.Length) - 4)
                {
                    var (ups, corners, changes) = (Vector128.Create(above.Slice(x, 4)).AsByte(), Vector128.Create(above.Slice(x - 1, 4)).AsByte(), Vector128.Create(line.Slice(x, 4)).AsByte());
                    var (low, high) = (Vector128.WidenLower(changes).AsInt16(), Vector128.WidenUpper(changes).AsInt16());
                    var (up, by) = (Vector128.WidenLower(ups).AsInt16(), Vector128.WidenLower(corners).AsInt16());
                    var turn = by + by + by - up;
                    var first = Next(left, up, by, turn, low);
                    var second = Next(first, Upper(up), Upper(by), Upper(turn), Upper(low));
                    (up, by) = (Vector128.WidenUpper(ups).AsInt16(), Vector128.WidenUpper(corners).AsInt16());
                    turn = by + by + by - up;
                    var third = Next(second, up, by, turn, high);
                    left = Next(third, Upper(up), Upper(by), Upper(turn), Upper(high));
                    Lanes.Pack(Lanes.Low(first.AsInt64(), second.AsInt64()).AsInt16(), Lanes.Low(third.AsInt64(), left.AsInt64()).AsInt16()).AsUInt32().CopyTo(line.Slice(x, 4));
                    x += 4;
                    corner = Wide(above[x - 1]);
                    continue;
                }
                var over = Wide(above[x]);
                left = Next(left, over, corner, corner + corner + corner - over, Wide(line[x]));
                corner = over;
                line[x++] = Vector128.Narrow(left, left).AsUInt32().ToScalar();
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
    private static bool Expand(Header h, ReadOnlySpan<byte> row, uint[]? lookup, ReadOnlySpan<byte> transparency, Span<byte> target, int width, int step)
    {
        if (lookup is not null)
        {
            if (h.Depth == 8 && step == 4)
            {
                var pixels = MemoryMarshal.Cast<byte, uint>(target)[..width];
                for (var i = 0; i < row.Length && i < pixels.Length; i++)
                {
                    if (row[i] >= lookup.Length) return false;
                    pixels[i] = lookup[row[i]];
                }
                return true;
            }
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
        var done = 0;
        if (Vector128.IsHardwareAccelerated && wide && !grey && !clear && step == 4)
        {
            // Two pixels at a time, with the bytes of each sample put in order. What stands for alpha where there is none is written over.
            var order = channels == 4 ? Vector128.Create(1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, (byte)14) : Vector128.Create(1, 0, 3, 2, 5, 4, 255, 255, 7, 6, 9, 8, 11, 10, 255, (byte)255);
            var alpha = channels == 4 ? 0 : 0xFF000000;
            var (all, half) = (Vector128.Create(255u), Vector128.Create(32_895u));
            for (; done <= width - 2 && (done * channels * 2) + 16 <= row.Length; done += 2)
            {
                var two = Vector128.Shuffle(Vector128.Create(row.Slice(done * channels * 2, 16)), order).AsUInt16();
                var samples = Vector128.Narrow(Vector128.WidenLower(two) * all + half >>> 16, Vector128.WidenUpper(two) * all + half >>> 16);
                (Vector128.Narrow(samples, samples).AsUInt32() | Vector128.Create(alpha)).GetLower().AsByte().CopyTo(target.Slice(done * 4, 8));
            }
        }
        for (int i = done, from = i * h.BitsPerPixel / 8, to = i * step; i < width; i++, from += h.BitsPerPixel / 8, to += step)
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

    /// <summary>Whether a pixel of a row with 16 bits has no opacity in <paramref name="target"/> but a colour in the file, where it comes first.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Hides(ReadOnlySpan<byte> row, int size, int colour, ReadOnlySpan<byte> target, int width, int step)
    {
        for (var i = 0; i < width; i++)
        {
            if (target[i * step + 3] != 0) continue;
            var pixel = row.Slice(i * size, size);
            // An opacity of up to 128 of 65,535 is none in 8 bits, but soft edges are made of it and their colour is seen.
            if (size > colour && pixel[^2..].ContainsAnyExcept((byte)0)) continue;
            if (pixel[..colour].ContainsAnyExcept((byte)0)) return true;
        }
        return false;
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
        if (filter > 4) return false;
        if (above.Length != row.Length) return false; // never so; it tells .NET that one check of the place is enough
        if (filter == 2) for (var i = 0; i < row.Length; i++) row[i] += above[i];
        if (filter is 0 or 2) return true;
        if (filter == 4 && size is 6 or 8) return Paeth(row, above, size);
        // Each byte needs the one before it of the same channel, so the channels go one after another, and that byte stays in a register.
        for (var channel = 0; channel < size; channel++)
        {
            int left = 0, corner = 0;
            if (filter == 1) for (var i = channel; i < row.Length; i += size) row[i] = (byte)(left += row[i]);
            else if (filter == 3) for (var i = channel; i < row.Length; i += size) row[i] = (byte)(left = (left + above[i] >> 1) + row[i] & 255);
            else
                for (var i = channel; i < row.Length; i += size)
                {
                    int up = above[i], turn = corner * 3 - up - left, low = Math.Min(left, up), high = Math.Max(left, up);
                    var guess = high > turn ? corner : low;
                    guess = turn > low ? guess : high;
                    row[i] = (byte)(left = row[i] + guess & 255);
                    corner = up;
                }
        }
        return true;

        // Three or four channels of 16 bits.
        static bool Paeth(Span<byte> row, ReadOnlySpan<byte> above, int size)
        {
            Vector128<short> left = default, corner = default;
            Span<byte> last = stackalloc byte[8], lastAbove = stackalloc byte[8];
            for (var i = 0; i < row.Length; i += size)
            {
                var whole = row.Length - i >= 8;
                if (!whole)
                {
                    last.Clear();
                    lastAbove.Clear();
                    row[i..].CopyTo(last);
                    above[i..].CopyTo(lastAbove);
                }
                var up = Wide(whole ? above[i..] : lastAbove);
                left = Next(left, up, corner, corner + corner + corner - up, Wide(whole ? row[i..] : last));
                corner = up;
                var result = Vector128.Narrow(left, left);
                BinaryPrimitives.WriteUInt32LittleEndian(row[i..], result.AsUInt32().ToScalar());
                if (size == 8) BinaryPrimitives.WriteUInt32LittleEndian(row[(i + 4)..], result.AsUInt32().GetElement(1));
                else BinaryPrimitives.WriteUInt16LittleEndian(row[(i + 4)..], result.AsUInt16().GetElement(2));
            }
            return true;
        }

        static Vector128<short> Wide(ReadOnlySpan<byte> from) => Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(from)).AsByte()).AsInt16();
    }

    /// <summary>
    /// The next pixel of a row under the Paeth filter, each byte as 16 bits. Of left, up and corner the filter takes the one closest to left + up - corner. That is the
    /// corner when it lies between the other two and not too near to either, otherwise the one of them on the far side. Where "too near" begins is told by
    /// <paramref name="turn"/>, three times the corner less what is above. Asked this way, few steps wait for the pixel to the left.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Next(Vector128<short> left, Vector128<short> up, Vector128<short> corner, Vector128<short> turn, Vector128<short> change)
    {
        turn -= left;
        var (low, high) = (Vector128.Min(left, up), Vector128.Max(left, up));
        var guess = Vector128.ConditionalSelect(Vector128.GreaterThan(high, turn), corner, low);
        guess = Vector128.ConditionalSelect(Vector128.GreaterThan(turn, low), guess, high);
        return (change.AsByte() + guess.AsByte()).AsInt16(); // as bytes, so the sum wraps the way the format wants
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Upper(Vector128<short> values) => Vector128.Shuffle(values.AsInt64(), Vector128.Create(1L, 1)).AsInt16();

    /// <summary>Writes the smallest layout that loses nothing: a palette for up to 256 colours, RGB when nothing is transparent, RGBA otherwise.</summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[] Encode(Pixels picture, CancellationToken ct = default)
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

        // Ours is made for photos. Flat pictures are what zlib is best at.
        using var ours = palette is null && !IsFlat(picture) ? new Deflate() : null;
        using var packed = ours is null ? new MemoryStream() : null;
        using var theirs = packed is null ? null : new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true);
        // One pixel of zeros in front of each row stands for what lies left of the picture.
        byte[] row = new byte[size + stride], above = new byte[size + stride], best = new byte[1 + stride], attempt = new byte[1 + stride];
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var source = rgba.AsSpan(y * width * 4, width * 4);
            if (palette is not null)
            {
                // Neighbouring palette numbers mean nothing to each other, so filters only get in the way, and the first byte stays zero.
                var now = best.AsSpan(1);
                now.Clear();
                for (var x = 0; x < width; x++) now[x * depth >> 3] |= (byte)(palette[BinaryPrimitives.ReadUInt32LittleEndian(source[(x * 4)..])] << 8 - depth - (x * depth & 7));
                theirs!.Write(best);
                continue;
            }
            if (opaque) Squeeze(source, row.AsSpan(size));
            else source.CopyTo(row.AsSpan(size));
            // The filter whose output stays closest to zero packs best.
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
            if (ours is not null) ours.Write(best);
            else theirs!.Write(best);
            (row, above) = (above, row);
        }
        theirs?.Dispose();
        WriteChunk(file, "IDAT"u8, ours is not null ? ours.Finish() : packed!.GetBuffer().AsSpan(0, (int)packed.Length));
        WriteChunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    /// <summary>Whether a quarter of the pixels are the same as the one to the left, as in screenshots and drawings. Every eighth row is looked at.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool IsFlat(Pixels picture)
    {
        var (width, height, rgba) = picture;
        var (same, all) = (0L, 0L);
        for (var y = 0; y < height; y += 8)
        {
            var row = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan(y * width * 4, width * 4));
            for (var x = 1; x < row.Length; x++) if (row[x] == row[x - 1]) same++;
            all += width;
        }
        return same * 4 >= all;
    }

    /// <summary>Leaves out every fourth byte.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Squeeze(ReadOnlySpan<byte> rgba, Span<byte> rgb)
    {
        var (from, to) = (0, 0);
        if (Vector128.IsHardwareAccelerated)
        {
            var order = Vector128.Create(0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, (byte)255);
            for (; to <= rgb.Length - 16; from += 16, to += 12) Vector128.Shuffle(Vector128.Create(rgba.Slice(from, 16)), order).CopyTo(rgb.Slice(to, 16));
        }
        for (; to + 2 < rgb.Length; from += 4, to += 3) (rgb[to], rgb[to + 1], rgb[to + 2]) = (rgba[from], rgba[from + 1], rgba[from + 2]);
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

    /// <summary>How many bits a distance from zero has, about as many as it takes in the file. Their sum tells more about the size than that of the distances does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<byte> Bits(Vector<byte> distance)
    {
        var some = Vector.AsVectorSByte(Vector.Min(distance, new Vector<byte>(127)));
        var bits = Vector.GreaterThan(some, Vector<sbyte>.Zero) + Vector.GreaterThan(some, new Vector<sbyte>(1)) + Vector.GreaterThan(some, new Vector<sbyte>(3)) + Vector.GreaterThan(some, new Vector<sbyte>(7))
            + Vector.GreaterThan(some, new Vector<sbyte>(15)) + Vector.GreaterThan(some, new Vector<sbyte>(31)) + Vector.GreaterThan(some, new Vector<sbyte>(63));
        return Vector.AsVectorByte(-bits);
    }

    /// <summary>Returns about how many bits the row will take.</summary>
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
                Vector.Widen(Bits(Vector.Min(value, Vector<byte>.Zero - value)), out var low, out var high);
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
            cost += Math.Min(32 - BitOperations.LeadingZeroCount((uint)Math.Abs((int)(sbyte)now[x])), 7);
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
