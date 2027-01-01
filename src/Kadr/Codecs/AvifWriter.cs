using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kadr.Codecs;

/// <summary>An AVIF file with one picture in AV1, and another one for its transparency. Written from the AV1 Image File Format of the Alliance for Open Media.</summary>
internal static class AvifWriter
{
    public const int MaxSide = 32_768; // the format allows twice that, but libavif, which many programs read AVIF with, refuses more unless told otherwise
    private const int Baseline = 13; // level 5.1, the highest that the Baseline Profile of AVIF allows: up to 8,912,896 pixels, 8192 wide and 4352 high
    private const int Clear = 10; // the quantizer for transparency at any quality: no pixel is off by more than a few of 255

    /// <summary>Null when a side is longer than <see cref="MaxSide"/>.</summary>
    public static byte[]? Encode(Pixels picture, int quality, CancellationToken ct = default)
    {
        byte[]? alpha = null;
        return Encode(picture, quality, ref alpha, ct);
    }

    /// <summary>
    /// The same for a picture that may be saved more than once. Its transparency does not depend on the quality, so the first file leaves it in
    /// <paramref name="alpha"/> for the next ones: empty when there is none.
    /// </summary>
    public static byte[]? Encode(Pixels picture, int quality, ref byte[]? alpha, CancellationToken ct) =>
        picture.Width > MaxSide || picture.Height > MaxSide ? null : Encode(picture, Quantizer(quality), ref alpha, out _, ct);

    [MethodImpl(Lanes.Hot)]
    internal static byte[] Encode(Pixels picture, int quantizer, ref byte[]? alpha, out Av1Writer writer, CancellationToken ct)
    {
        alpha ??= Alpha(picture, ct);
        var work = Av1Writer.MostPerPixel - (alpha.Length == 0 ? 0 : Av1Writer.ClearPerPixel);
        var data = Av1Writer.Encode(Planes(alpha.Length == 0 ? picture : Vp8Writer.Hide(picture, ct), ct), picture.Width, picture.Height, quantizer, work, out writer, ct);
        return File(picture.Width, picture.Height, writer.SequenceUnit(), data, alpha);
    }

    /// <summary>How opaque each pixel is, as a picture of its own, or nothing when all of them are.</summary>
    [MethodImpl(Lanes.Hot)]
    private static byte[] Alpha(Pixels picture, CancellationToken ct)
    {
        var (width, height, _) = picture;
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        if (pixels.IndexOfAnyExceptInRange(0xFF000000, uint.MaxValue) < 0) return [];
        var (stride, lines) = (width + 63 & ~63, height + 63 & ~63);
        var plane = new ushort[stride * lines];
        for (var y = 0; y < height; y++)
        {
            var line = plane.AsSpan(y * stride, stride);
            var from = pixels.Slice(y * width, width);
            for (var x = 0; x < from.Length; x++) line[x] = (ushort)(from[x] >> 24);
            line[width..].Fill(line[width - 1]);
        }
        for (var y = height; y < lines; y++) plane.AsSpan((height - 1) * stride, stride).CopyTo(plane.AsSpan(y * stride));
        return Av1Writer.Encode([plane], width, height, Clear, Av1Writer.ClearPerPixel, out _, ct);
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
                var opacity = upper[a + 3] + upper[b + 3] + lower[a + 3] + lower[b + 3];
                if (opacity is > 0 and < 4 * 255) (r, g, v) = (Vp8Writer.Seen(upper, lower, a, b, opacity), Vp8Writer.Seen(upper, lower, a + 1, b + 1, opacity), Vp8Writer.Seen(upper, lower, a + 2, b + 2, opacity));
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

    /// <summary>
    /// One picture and what a reader has to know of it, in the boxes of the format, each inside another. Transparency is a second item that points at the first.
    /// </summary>
    private static byte[] File(int width, int height, byte[] sequence, byte[] data, byte[] alpha)
    {
        var items = alpha.Length > 0 ? 2 : 1;
        var to = new List<byte>(600);
        var box = Open("ftyp", null);
        Text("avif");
        Number(0, 4);
        Text("avifmif1miaf");
        if (Av1Writer.Level(width, height) <= Baseline) Text("MA1B");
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
        Number(items, 2);
        Span<int> places = stackalloc int[items];
        for (var i = 0; i < items; i++)
        {
            Number(i + 1, 2);
            Number(0, 2);
            Number(1, 2);
            places[i] = to.Count;
            Number(0, 4);
            Number(i == 0 ? data.Length : alpha.Length, 4);
        }
        Close(box);
        box = Open("iinf", 0);
        Number(items, 2);
        for (var i = 1; i <= items; i++)
        {
            var entry = Open("infe", 2 << 24);
            Number(i, 2);
            Number(0, 2);
            Text("av01");
            Number(0, 1);
            Close(entry);
        }
        Close(box);
        if (items > 1)
        {
            box = Open("iref", 0);
            var link = Open("auxl", null);
            Number(2, 2);
            Number(1, 2);
            Number(1, 2);
            Close(link);
            Close(box);
        }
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
        if (items > 1)
        {
            box = Open("pixi", 0);
            Number(0x0108, 2);
            Close(box);
            box = Open("av1C", null);
            Number(0x81, 1);
            Number(Av1Writer.Level(width, height), 1);
            Number(0x1C, 1); // 8 bits, without colours
            Number(0, 1);
            Close(box);
            box = Open("auxC", 0);
            Text("urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0");
            Close(box);
        }
        Close(list);
        box = Open("ipma", 0);
        Number(items, 4);
        Number(1, 2);
        Number(4, 1);
        Number(0x01028304, 4); // a reader has to understand the third, the way of coding
        if (items > 1)
        {
            Number(2, 2);
            Number(4, 1);
            Number(0x01058607, 4);
        }
        Close(box);
        Close(properties);
        Close(meta);
        Number(alpha.Length + data.Length + 8, 4);
        Text("mdat");
        var file = new byte[to.Count + alpha.Length + data.Length];
        to.CopyTo(file);
        // The small one first, so that a browser can show what it has of the large one.
        alpha.CopyTo(file, to.Count);
        data.CopyTo(file, to.Count + alpha.Length);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(places[0]), to.Count + alpha.Length);
        if (items > 1) BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(places[1]), to.Count);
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
