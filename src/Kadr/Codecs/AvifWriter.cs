using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>An AVIF file with one picture in AV1. Written from the AV1 Image File Format of the Alliance for Open Media.</summary>
internal static class AvifWriter
{
    private const int MaxSide = 65_536;

    /// <summary>Null when a side is longer than the format can hold.</summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[]? Encode(Pixels picture, int quality, CancellationToken ct = default) =>
        picture.Width > MaxSide || picture.Height > MaxSide ? null : Encode(picture, Quantizer(quality), out _, ct);

    internal static byte[] Encode(Pixels picture, int quantizer, out Av1Writer writer, CancellationToken ct)
    {
        var data = Av1Writer.Encode(Planes(picture, ct), picture.Width, picture.Height, quantizer, out writer, ct);
        return File(picture.Width, picture.Height, writer.SequenceUnit(), data);
    }

    /// <summary>
    /// Quality to the number AV1 has for a step. A quality looks like the same one of our WebP: over photos that is so where the step, which is eight times as
    /// large here, is not quite half of that of WebP.
    /// </summary>
    public static int Quantizer(int quality)
    {
        var (step, number) = (Vp8Writer.Step(quality) * 3.8, 1);
        while (Av1Tables.Ac[number] < step) number++;
        return number;
    }

    /// <summary>The step between the values kept at a quality.</summary>
    public static int Step(int quality) => Av1Tables.Ac[Quantizer(quality)];

    /// <summary>
    /// Brightness and colours in the full range, by the weights of ITU-R BT.601. Each plane has the size of whole blocks of 64 pixels, and beyond the picture its
    /// last row and column are repeated.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static ushort[][] Planes(Pixels picture, CancellationToken ct)
    {
        var (width, height, rgba) = picture;
        var (stride, lines) = (width + 63 & ~63, height + 63 & ~63);
        ushort[][] planes = [new ushort[stride * lines], new ushort[stride * lines >> 2], new ushort[stride * lines >> 2]];
        for (var y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            var from = rgba.AsSpan(y * width * 4, width * 4);
            var line = planes[0].AsSpan(y * stride, stride);
            for (var x = 0; x < width; x++) line[x] = (ushort)(19_595 * from[x * 4] + 38_470 * from[x * 4 + 1] + 7_471 * from[x * 4 + 2] + 32_768 >> 16);
            line[width..].Fill(line[width - 1]);
        }
        for (var y = height; y < lines; y++) planes[0].AsSpan((height - 1) * stride, stride).CopyTo(planes[0].AsSpan(y * stride));
        var (half, rows, step) = (width + 1 >> 1, height + 1 >> 1, stride >> 1);
        for (var y = 0; y < rows; y++)
        {
            var upper = rgba.AsSpan(y * 2 * width * 4, width * 4);
            var lower = rgba.AsSpan(Math.Min(y * 2 + 1, height - 1) * width * 4, width * 4);
            var blue = planes[1].AsSpan(y * step, step);
            var red = planes[2].AsSpan(y * step, step);
            for (var x = 0; x < half; x++)
            {
                var (a, b) = (x * 8, Math.Min(x * 2 + 1, width - 1) * 4);
                int r = upper[a] + upper[b] + lower[a] + lower[b], g = upper[a + 1] + upper[b + 1] + lower[a + 1] + lower[b + 1], v = upper[a + 2] + upper[b + 2] + lower[a + 2] + lower[b + 2];
                blue[x] = (ushort)Math.Min(-11_058 * r - 21_710 * g + 32_768 * v + (128 << 18) + (1 << 17) >> 18, 255);
                red[x] = (ushort)Math.Min(32_768 * r - 27_439 * g - 5_329 * v + (128 << 18) + (1 << 17) >> 18, 255);
            }
            blue[half..].Fill(blue[half - 1]);
            red[half..].Fill(red[half - 1]);
        }
        for (var y = rows; y < lines >> 1; y++)
            for (var plane = 1; plane < 3; plane++) planes[plane].AsSpan((rows - 1) * step, step).CopyTo(planes[plane].AsSpan(y * step));
        return planes;
    }

    /// <summary>One picture and what a reader has to know of it, in the boxes of the format, each inside another.</summary>
    private static byte[] File(int width, int height, byte[] sequence, byte[] data)
    {
        var to = new List<byte>(data.Length + 400);
        var box = Open("ftyp", null);
        Text("avif");
        Number(0, 4);
        Text("avifmif1miafMA1B");
        Close(box);
        var meta = Open("meta", 0);
        box = Open("hdlr", 0);
        Number(0, 4);
        Text("pict");
        Number(0, 13);
        Close(box);
        box = Open("pitm", 0);
        Number(1, 2);
        Close(box);
        box = Open("iloc", 0);
        Number(0x4400, 2); // the place and the length take four bytes each
        Number(1, 2);
        Number(1, 2);
        Number(0, 2);
        Number(1, 2);
        var place = to.Count;
        Number(0, 4);
        Number(data.Length, 4);
        Close(box);
        box = Open("iinf", 0);
        Number(1, 2);
        var entry = Open("infe", 2 << 24);
        Number(1, 2);
        Number(0, 2);
        Text("av01");
        Number(0, 1);
        Close(entry);
        Close(box);
        var properties = Open("iprp", null);
        var list = Open("ipco", null);
        box = Open("ispe", 0);
        Number(width, 4);
        Number(height, 4);
        Close(box);
        box = Open("pixi", 0);
        Number(0x03080808, 4);
        Close(box);
        box = Open("av1C", null);
        Number(0x81, 1);
        Number(Av1Writer.Level(width, height), 1);
        Number(0x0C, 1); // 8 bits, colours of half the width and height
        Number(0, 1);
        to.AddRange(sequence);
        Close(box);
        box = Open("colr", null);
        Text("nclx");
        Number(1, 2);
        Number(13, 2);
        Number(6, 2);
        Number(0x80, 1);
        Close(box);
        Close(list);
        box = Open("ipma", 0);
        Number(1, 4);
        Number(1, 2);
        Number(4, 1);
        Number(0x01028304, 4); // a reader has to understand the third, the way of coding
        Close(box);
        Close(properties);
        Close(meta);
        Number(data.Length + 8, 4);
        Text("mdat");
        var file = new byte[to.Count + data.Length];
        to.CopyTo(file);
        data.CopyTo(file, to.Count);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(place), to.Count);
        return file;

        void Number(int value, int bytes)
        {
            for (var i = bytes - 1; i >= 0; i--) to.Add(i > 3 ? (byte)0 : (byte)(value >> i * 8));
        }

        void Text(string text)
        {
            foreach (var letter in text) to.Add((byte)letter);
        }

        int Open(string type, int? version)
        {
            var at = to.Count;
            Number(0, 4);
            Text(type);
            if (version is { } number) Number(number, 4);
            return at;
        }

        void Close(int at)
        {
            var length = to.Count - at;
            for (var i = 0; i < 4; i++) to[at + i] = (byte)(length >> 24 - i * 8);
        }
    }
}
