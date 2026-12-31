using System.IO.Compression;
using Kadr.Codecs;
using SkiaSharp;

namespace Kadr.Tests;

/// <summary>
/// One page to write as TIFF. Nothing in .NET or Skia reads the format, so the judge is the picture that a file was made of. The packing is written here from the same
/// specifications as the reader but with none of its code, except for the table of fax codes, which has been checked with libtiff.
/// </summary>
internal sealed record TiffSample(int Width, int Height, Func<int, int, int, int> Value)
{
    public int Bits { get; init; } = 8;
    public int Samples { get; init; } = 3;
    public int Meaning { get; init; } = TiffPage.Rgb;
    public int Packing { get; init; } = TiffPage.Plain;
    public int Rows { get; init; }
    public (int Width, int Height) Tile { get; init; }
    public bool Apart { get; init; }
    public bool Differences { get; init; }
    public bool LowFirst { get; init; }
    public int FaxOptions { get; init; }

    /// <summary>Rows of a fax with something in their place that no code begins with, and rows with a few bits too many.</summary>
    public int[] Lost { get; init; } = [];
    public int[] Longer { get; init; } = [];

    /// <summary>The bits in the place of a lost row, and how many. Without any, the mark of the next one follows at once.</summary>
    public (int Bits, int Count) Instead { get; init; } = (1, 9);
    public int Orientation { get; init; }

    /// <summary>Columns and rows to the inch, each as a fraction.</summary>
    public (long, long, long, long) Resolution { get; init; }
    public int[] Others { get; init; } = [];
    public ushort[] Palette { get; init; } = [];
    public byte[] Profile { get; init; } = [];

    /// <summary>Tags with one number, also in place of those written anyway. Less than zero leaves one out.</summary>
    public (int Tag, long Number)[] Tags { get; init; } = [];

    /// <summary>The data in place of what would be made of the picture.</summary>
    public byte[][]? Pieces { get; init; }

    private bool Tiled => Tile.Width > 0;

    private (int Width, int Height) Piece => Tiled ? Tile : (Width, Rows > 0 ? Rows : Height);

    /// <summary>Every strip or tile as a JPEG, and the tables that they have in common.</summary>
    private byte[] Tables { get; set; } = [];

    /// <summary>What a reader has to give, computed pixel by pixel.</summary>
    public byte[] Expected()
    {
        var rgba = new byte[Width * Height * 4];
        var most = (1 << Bits) - 1;
        for (var i = 0; i < Width * Height; i++)
        {
            var (x, y) = (i % Width, i / Width);
            int Byte(int sample) => Bits == 16 ? Value(x, y, sample) >> 8 : Value(x, y, sample) * 255 / most;
            int[] pixel = Meaning switch
            {
                TiffPage.White => [255 - Byte(0), 255 - Byte(0), 255 - Byte(0)],
                TiffPage.Black => [Byte(0), Byte(0), Byte(0)],
                TiffPage.Palette => [Palette[Value(x, y, 0)] >> 8, Palette[Value(x, y, 0) + most + 1] >> 8, Palette[Value(x, y, 0) + 2 * most + 2] >> 8],
                TiffPage.Inks => [Ink(Byte(0), Byte(3)), Ink(Byte(1), Byte(3)), Ink(Byte(2), Byte(3))],
                _ => [Byte(0), Byte(1), Byte(2)],
            };
            var alpha = 255;
            for (var k = 0; k < Others.Length && Meaning != TiffPage.Inks; k++)
                if (Others[k] is 1 or 2)
                {
                    alpha = Byte((Meaning == TiffPage.Rgb ? 3 : 1) + k);
                    if (Others[k] == 1) pixel = Array.ConvertAll(pixel, c => alpha == 0 ? 0 : Math.Min(255, (int)Math.Round(c * 255d / alpha, MidpointRounding.AwayFromZero)));
                    break;
                }
            for (var c = 0; c < 3; c++) rgba[i * 4 + c] = (byte)pixel[c];
            rgba[i * 4 + 3] = (byte)alpha;
        }
        return rgba;

        static int Ink(int ink, int black) => (int)Math.Round((255 - ink) * (255 - black) / 255d);
    }

    public static byte[] Write(params TiffSample[] pages) => Write(false, pages);

    public static byte[] Write(bool big, params TiffSample[] pages)
    {
        List<byte> file = [.. big ? "MM\0*"u8 : "II*\0"u8, 0, 0, 0, 0];
        var link = 4;
        foreach (var page in pages)
        {
            var pieces = page.Pieces ?? page.Pack(big);
            List<long> places = [];
            foreach (var piece in pieces)
            {
                places.Add(file.Count);
                file.AddRange(piece);
            }
            var fields = new SortedDictionary<int, (int Type, long[] Numbers)>
            {
                [256] = (4, [page.Width]), [257] = (4, [page.Height]), [258] = (3, [.. Enumerable.Repeat((long)page.Bits, page.Samples)]), [259] = (3, [page.Packing]), [262] = (3, [page.Meaning]),
                [277] = (3, [page.Samples]), [page.Tiled ? 324 : 273] = (4, [.. places]), [page.Tiled ? 325 : 279] = (4, [.. pieces.Select(p => (long)p.Length)]),
            };
            if (page.Tiled) (fields[322], fields[323]) = ((4, [page.Tile.Width]), (4, [page.Tile.Height]));
            else if (page.Rows > 0) fields[278] = (3, [page.Rows]);
            if (page.Apart) fields[284] = (3, [2]);
            if (page.Differences) fields[317] = (3, [2]);
            if (page.LowFirst) fields[266] = (3, [2]);
            if (page.FaxOptions > 0) fields[292] = (4, [page.FaxOptions]);
            if (page.Orientation > 0) fields[274] = (3, [page.Orientation]);
            if (page.Resolution is not (0, 0, 0, 0) and var (x, partX, y, partY)) (fields[282], fields[283]) = ((5, [x, partX]), (5, [y, partY]));
            if (page.Others.Length > 0) fields[338] = (3, [.. page.Others.Select(o => (long)o)]);
            if (page.Palette.Length > 0) fields[320] = (3, [.. page.Palette.Select(p => (long)p)]);
            if (page.Profile.Length > 0) fields[34675] = (7, [.. page.Profile.Select(p => (long)p)]);
            if (page.Tables.Length > 0) fields[347] = (7, [.. page.Tables.Select(p => (long)p)]);
            foreach (var (tag, number) in page.Tags) if (number < 0) fields.Remove(tag); else fields[tag] = (4, [number]);

            List<byte> table = [.. Number(fields.Count, 2)];
            foreach (var (tag, (type, numbers)) in fields)
            {
                byte[] values = [.. numbers.SelectMany(n => Number(n, type == 7 ? 1 : type == 3 ? 2 : 4))];
                if (values.Length > 4)
                {
                    if (file.Count % 2 == 1) file.Add(0);
                    var at = file.Count;
                    file.AddRange(values);
                    values = Number(at, 4);
                }
                table.AddRange([.. Number(tag, 2), .. Number(type, 2), .. Number(type == 5 ? numbers.Length / 2 : numbers.Length, 4), .. values, .. new byte[4 - values.Length]]);
            }
            if (file.Count % 2 == 1) file.Add(0);
            var first = Number(file.Count, 4);
            for (var i = 0; i < 4; i++) file[link + i] = first[i];
            file.AddRange(table);
            link = file.Count;
            file.AddRange(new byte[4]);
        }
        return [.. file];

        byte[] Number(long value, int bytes)
        {
            var number = new byte[bytes];
            for (var i = 0; i < bytes; i++) number[big ? bytes - 1 - i : i] = (byte)(value >> i * 8);
            return number;
        }
    }

    /// <summary>The strips or tiles, plane after plane. What a tile has outside of the picture repeats its last column and row.</summary>
    public byte[][] Pack(bool big)
    {
        List<byte[]> all = [];
        var (wide, high) = Piece;
        for (var plane = 0; plane < (Apart ? Samples : 1); plane++)
            for (var top = 0; top < Height; top += high)
                for (var left = 0; left < Width; left += wide)
                {
                    var rows = Tiled ? high : Math.Min(high, Height - top);
                    if (Packing == TiffPage.Jpeg)
                    {
                        all.Add(Photo(left, top, wide, rows, plane));
                        continue;
                    }
                    if (Packing is TiffPage.FaxRows or TiffPage.Fax3 or TiffPage.Fax4)
                    {
                        all.Add(Fax(left, top, wide, rows));
                        continue;
                    }
                    var step = Apart ? 1 : Samples;
                    var stride = (wide * step * Bits + 7) / 8;
                    var bytes = new byte[stride * rows];
                    for (var y = 0; y < rows; y++)
                        for (var i = 0; i < wide * step; i++)
                        {
                            var value = Sample(i / step, i % step);
                            if (Differences) value -= i < step ? 0 : Sample(i / step - 1, i % step);
                            var at = y * stride + i * Bits / 8;
                            if (Bits == 16) (bytes[at], bytes[at + 1]) = big ? ((byte)(value >> 8), (byte)value) : ((byte)value, (byte)(value >> 8));
                            else bytes[at] |= (byte)(value << 8 - Bits - i * Bits % 8);

                            int Sample(int x, int channel) => Value(Math.Min(left + x, Width - 1), Math.Min(top + y, Height - 1), Apart ? plane : channel);
                        }
                    all.Add(Packing switch
                    {
                        TiffPage.PackBits => [.. Enumerable.Range(0, rows).SelectMany(y => Runs(bytes.AsSpan(y * stride, stride).ToArray()))],
                        TiffPage.Lzw => Lzw(bytes),
                        TiffPage.Deflate or TiffPage.OldDeflate => Deflate(bytes),
                        _ => bytes,
                    });
                }
        if (Packing == TiffPage.Jpeg)
        {
            // The tables of the first are kept apart. The others leave out those that are the same, and replace the rest with their own.
            var shared = Segments(all[0]).Where(IsTable).ToArray();
            Tables = [0xFF, 0xD8, .. shared.SelectMany(s => s), 0xFF, 0xD9];
            all = all.ConvertAll(piece => (byte[])[0xFF, 0xD8, .. Segments(piece).Where(own => !IsTable(own) || !shared.Any(other => own.AsSpan().SequenceEqual(other))).SelectMany(s => s)]);
        }
        if (LowFirst) foreach (var piece in all) for (var i = 0; i < piece.Length; i++) piece[i] = (byte)Enumerable.Range(0, 8).Sum(bit => (piece[i] >> bit & 1) << 7 - bit);
        return [.. all];
    }

    private static bool IsTable(byte[] segment) => segment[1] is 0xC4 or 0xDB;

    /// <summary>The segments of a JPEG without those of applications. The last one is the scan with everything behind it.</summary>
    private static List<byte[]> Segments(byte[] jpeg)
    {
        List<byte[]> all = [];
        for (var at = 2; ;)
        {
            var length = jpeg[at + 1] == 0xDA ? jpeg.Length - at : 2 + (jpeg[at + 2] << 8 | jpeg[at + 3]);
            if (jpeg[at + 1] is < 0xE0 or > 0xEF) all.Add(jpeg[at..(at + length)]);
            if (jpeg[at + 1] == 0xDA) return all;
            at += length;
        }
    }

    /// <summary>A strip or tile as an ordinary JPEG.</summary>
    public byte[] Photo(int left, int top, int width, int height, int plane)
    {
        var grey = Apart || Samples == 1;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, grey ? SKColorType.Gray8 : SKColorType.Rgba8888, SKAlphaType.Opaque));
        var pixels = bitmap.GetPixelSpan();
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var (atX, atY) = (Math.Min(left + x, Width - 1), Math.Min(top + y, Height - 1));
                if (grey) pixels[y * bitmap.RowBytes + x] = (byte)Value(atX, atY, plane);
                else bitmap.Put(x, y, new((byte)Value(atX, atY, 0), (byte)Value(atX, atY, 1), (byte)Value(atX, atY, 2)));
            }
        return Kadr.Tests.Samples.Encode(bitmap, SKEncodedImageFormat.Jpeg, 85);
    }

    public static byte[] Deflate(byte[] bytes)
    {
        using var to = new MemoryStream();
        using (var zlib = new ZLibStream(to, CompressionLevel.Optimal)) zlib.Write(bytes);
        return to.ToArray();
    }

    private static List<byte> Runs(byte[] row)
    {
        List<byte> packed = [];
        for (var at = 0; at < row.Length;)
        {
            var same = 1;
            while (at + same < row.Length && same < 128 && row[at + same] == row[at]) same++;
            if (same > 1)
            {
                packed.AddRange([(byte)(1 - same), row[at]]);
                at += same;
                continue;
            }
            var other = 1;
            while (at + other < row.Length && other < 128 && (at + other + 1 == row.Length || row[at + other] != row[at + other + 1])) other++;
            packed.AddRange([(byte)(other - 1), .. row.AsSpan(at, other)]);
            at += other;
        }
        return packed;
    }

    private static byte[] Lzw(byte[] bytes)
    {
        var (to, known) = (new BitsOut(), new Dictionary<(int, byte), int>());
        var (next, size, text) = (258, 9, -1);
        to.Put(256, 9);
        foreach (var value in bytes)
        {
            if (text < 0) text = value;
            else if (known.TryGetValue((text, value), out var longer)) text = longer;
            else
            {
                Emit(text);
                known[(text, value)] = next - 1;
                if (next == 4094)
                {
                    to.Put(256, size);
                    known.Clear();
                    (next, size) = (258, 9);
                }
                text = value;
            }
        }
        if (text >= 0) Emit(text);
        to.Put(257, size);
        return to.Done();

        void Emit(int code)
        {
            to.Put(code, size);
            if (++next == 1 << size && size < 12) size++;
        }
    }

    /// <summary>Rows of black and white, where a value of one is black, however it is shown. The options are those of the tag for group 3.</summary>
    private byte[] Fax(int left, int top, int width, int height)
    {
        var to = new BitsOut();
        var above = new int[width];
        for (var y = 0; y < height; y++)
        {
            var row = new int[width];
            for (var x = 0; x < width; x++) row[x] = Value(Math.Min(left + x, Width - 1), Math.Min(top + y, Height - 1), 0);
            var flat = Packing != TiffPage.Fax4;
            if (Packing == TiffPage.FaxRows) to.Align(0);
            if (Packing == TiffPage.Fax3)
            {
                Mark();
                if (Instead.Count == 0 && Lost.Contains(top + y)) continue;
                if ((FaxOptions & 1) != 0) to.Put((flat = y % 4 == 0) ? 1 : 0, 1);
            }
            if (Lost.Contains(top + y)) to.Put(Instead.Bits, Instead.Count);
            else if (flat) Alone(row);
            else ByAbove(row, above);
            if (Longer.Contains(top + y)) to.Put(1, 3);
            above = row;
        }
        for (var i = 0; i < (Packing == TiffPage.Fax3 ? 6 : Packing == TiffPage.Fax4 ? 2 : 0); i++)
        {
            to.Put(1, 12);
            if (Packing == TiffPage.Fax3 && (FaxOptions & 1) != 0) to.Put(1, 1);
        }
        return to.Done();

        void Mark()
        {
            if ((FaxOptions & 4) != 0) to.Align(4);
            to.Put(1, 12);
        }

        void Alone(int[] row)
        {
            for (int at = 0, colour = 0; at < width; colour ^= 1)
            {
                var end = End(row, at, colour);
                Run(end - at, colour);
                at = end;
            }
        }

        void ByAbove(int[] row, int[] above)
        {
            for (int at = -1, colour = 0; at < width;)
            {
                var from = Math.Max(at, 0);
                var change = End(row, from, colour);
                var first = at + 1;
                while (first < width && !(above[first] != colour && (first == 0 ? 0 : above[first - 1]) == colour)) first++;
                var second = End(above, first, colour ^ 1);
                if (second < change)
                {
                    to.Put(1, 4);
                    at = second;
                }
                else if (Math.Abs(change - first) <= 3)
                {
                    var (code, bits) = (change - first) switch { 0 => (1, 1), 1 => (3, 3), 2 => (3, 6), 3 => (3, 7), -1 => (2, 3), -2 => (2, 6), _ => (2, 7) };
                    to.Put(code, bits);
                    (at, colour) = (change, colour ^ 1);
                }
                else
                {
                    var end = End(row, change, colour ^ 1);
                    to.Put(1, 3);
                    Run(change - from, colour);
                    Run(end - change, colour ^ 1);
                    at = end;
                }
            }
        }

        int End(int[] row, int at, int colour)
        {
            while (at < width && row[at] == colour) at++;
            return at;
        }

        void Run(int length, int colour)
        {
            var codes = colour == 0 ? Codecs.Fax.White : Codecs.Fax.Black;
            for (; length > 2560 + 63; length -= 2560) Put(Codecs.Fax.Long[^1]);
            if (length >= 1792) Put(Codecs.Fax.Long[length / 64 - 28]);
            else if (length >= 64) Put(codes[63 + length / 64]);
            Put(codes[length % 64]);
        }

        void Put(int code)
        {
            var bits = int.Log2(code);
            to.Put(code & (1 << bits) - 1, bits);
        }
    }

    /// <summary>Bits, the highest first.</summary>
    private sealed class BitsOut
    {
        private readonly List<byte> _bytes = [];
        private int _count;

        public void Put(int value, int bits)
        {
            for (var i = bits - 1; i >= 0; i--, _count++)
            {
                if (_count % 8 == 0) _bytes.Add(0);
                _bytes[^1] |= (byte)((value >> i & 1) << 7 - _count % 8);
            }
        }

        /// <summary>Zeros until this many bits of the last byte are used.</summary>
        public void Align(int used)
        {
            while (_count % 8 != used) Put(0, 1);
        }

        public byte[] Done() => [.. _bytes];
    }
}
