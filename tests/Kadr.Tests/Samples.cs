using System.Buffers.Binary;
using SkiaSharp;

namespace Kadr.Tests;

/// <summary>Small files built in code, so the repository holds nobody's photos.</summary>
internal static class Samples
{
    public static readonly SKColor TopLeft = new(220, 30, 30), TopRight = new(30, 180, 30), BottomLeft = new(30, 30, 220), BottomRight = new(230, 220, 40);

    /// <summary>Four coloured quarters, so every turn and mirror image is visible.</summary>
    public static SKBitmap Quarters(int width, int height, byte alpha = 255)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.Put(x, y, (y < height / 2 ? x < width / 2 ? TopLeft : TopRight : x < width / 2 ? BottomLeft : BottomRight).WithAlpha(alpha));
        return bitmap;
    }

    /// <summary>Waves of colour with noise, always the same.</summary>
    public static SKBitmap Rough(int width, int height)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var random = new Random(5);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.Put(x, y, new(Wave(x / 9d), Wave(y / 7d + 1), Wave((x + y) / 13d + 2)));
        return bitmap;

        byte Wave(double at) => (byte)(128 + 100 * Math.Sin(at) + random.Next(-20, 21));
    }

    /// <summary>A rough picture that fades out to the given alpha, lossless without a quality.</summary>
    public static byte[] WebP(int width, int height, byte alpha, int? quality)
    {
        using var rough = Rough(width, height);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.Put(x, y, rough.GetPixel(x, y).WithAlpha((byte)(255 - (255 - alpha) * x / width)));
        using var pixels = bitmap.PeekPixels();
        using var file = pixels.Encode(quality is { } lossy ? new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, lossy) : new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 60));
        return file!.ToArray();
    }

    /// <summary>The same as SetPixel, which draws a point on a new canvas every time and takes some twenty microseconds for that.</summary>
    public static void Put(this SKBitmap bitmap, int x, int y, SKColor colour)
    {
        if (bitmap.ColorType != SKColorType.Rgba8888 || (colour.Alpha < 255 && bitmap.AlphaType != SKAlphaType.Unpremul)) throw new NotSupportedException($"{bitmap.ColorType}, {bitmap.AlphaType}");
        BinaryPrimitives.WriteUInt32BigEndian(bitmap.GetPixelSpan()[(y * bitmap.RowBytes + x * 4)..], (uint)(colour.Red << 24 | colour.Green << 16 | colour.Blue << 8 | colour.Alpha));
    }

    public static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality = 95)
    {
        using var data = bitmap.Encode(format, quality);
        return data.ToArray();
    }

    public static byte[] File(PhotoFormat format, int width = 64, int height = 48)
    {
        using var bitmap = Quarters(width, height);
        return format switch
        {
            PhotoFormat.Jpeg => Encode(bitmap, SKEncodedImageFormat.Jpeg),
            PhotoFormat.Png => Encode(bitmap, SKEncodedImageFormat.Png),
            PhotoFormat.WebP => Encode(bitmap, SKEncodedImageFormat.Webp),
            PhotoFormat.Gif => Gif(),
            PhotoFormat.Avif => AvifTests.Sample("plain"), // always this one, because Skia cannot write any
            PhotoFormat.Tiff => Tiff(bitmap),
            _ => Bmp(bitmap),
        };
    }

    /// <summary>The classic 1×1 GIF.</summary>
    public static byte[] Gif() => Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

    /// <summary>A GIF of four colours with a pattern that fills the whole LZW table.</summary>
    public static byte[] Gif(int width, int height)
    {
        var data = Pack([.. Enumerable.Range(0, width * height).Select(i => (byte)((i % width * (i % width) / 7 + i / width * 3 + i % width * (i / width) / 5) & 3))], 2);
        return
        [
            .. "GIF89a"u8, (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0x81, 0, 0,
            220, 30, 30, 30, 180, 30, 30, 30, 220, 230, 220, 40,
            0x2C, 0, 0, 0, 0, (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0,
            2, .. data.Chunk(255).SelectMany(part => (byte[])[(byte)part.Length, .. part]), 0, 0x3B,
        ];
    }

    /// <summary>LZW as in a GIF, for numbers of so many bits.</summary>
    public static byte[] Pack(byte[] numbers, int width)
    {
        var (reset, stop) = (1 << width, (1 << width) + 1);
        var data = new List<byte>();
        var known = new Dictionary<(int, int), int>();
        var (bits, count, next, size, text) = (0, 0, stop + 1, width + 1, -1);
        Emit(reset);
        foreach (var colour in numbers)
        {
            if (text < 0) text = colour;
            else if (known.TryGetValue((text, colour), out var longer)) text = longer;
            else
            {
                Emit(text);
                known[(text, colour)] = next++;
                if (next > 1 << size && size < 12) size++;
                if (next == 4096)
                {
                    Emit(reset);
                    known.Clear();
                    (next, size) = (stop + 1, width + 1);
                }
                text = colour;
            }
        }
        Emit(text);
        Emit(stop);
        if (count > 0) data.Add((byte)bits);
        return [.. data];

        void Emit(int code)
        {
            bits |= code << count;
            for (count += size; count >= 8; count -= 8, bits >>= 8) data.Add((byte)bits);
        }
    }

    /// <summary>A progressive JPEG of 40×24 pixels in ten scans, four of them corrections.</summary>
    public static byte[] Progressive() => Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAA0JCgsKCA0LCgsODg0PEyAVExISEyccHhcgLikxMC4pLSwzOko+MzZGNywtQFdBRkxOUlNSMj5aYVpQYEpRUk//2wBDAQ4ODhMREyYVFSZPNS01T09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT0//wgARCAAYACgDAREAAhEBAxEB/8QAGQABAQADAQAAAAAAAAAAAAAAAgMAAQQF/8QAGQEAAwEBAQAAAAAAAAAAAAAAAgMEAQAF/9oADAMBAAIQAxAAAAHyRp7snbcTsbOlIyrFto6VsoTp6ZtYThIh2PH/xAAfEAACAAUFAAAAAAAAAAAAAAABAgADERMyEBIiIzP/2gAIAQEAAQUCkpVRIFq2mx1SjKoeQAigQRplAHCvaMkyHn//xAArEQABAwEFBQkAAAAAAAAAAAABAAIDERMiI0HwBBIyM3EhMUJDUZGh4fH/2gAIAQMBAT8Ba6jHBWzjEQ1PkfZgkqSR101Uj3GQUKnqw7o8SNzBb1qqeU3LPXsrK1uffwuPE9O3WS2nndEW1lDU3mlx71GeLX6ozhklf//EACARAAEEAgIDAQAAAAAAAAAAAAEAAgMSESEEIjFBQlH/2gAIAQIBAT8BdooONsBNtnajDslNzU7UjbHAQb6amt+gpOSyLxsqSV8h7KuyU+WOJuCpeRJIPxU0FTsv/8QAIhAAAgICAQMFAAAAAAAAAAAAAAECESExUSJxkQMSMkFh/9oACAEBAAY/AmNywdMXIj0xT8iuMe9FvTL9TLej2S8LRV64wX8SEeWKWOF2GlqsIkxr6X4f/8QAIRAAAgICAgEFAAAAAAAAAAAAAREAITFRQWGxcYGh4fD/2gAIAQEAAT8hTOoOoDF7hKGWopAwJQA3fgIVUkBgD1ZhzeCJ7GA8QpOcgXQHrGDqJcVd5OIqpsgF77jgzY66hHkC6cDzLqHbA1yeo1gEhB4P1BQAWQD8+buf/9oADAMBAAIAAwAAABD5Gy0sZaf/xAAiEQACAQMEAwEBAAAAAAAAAAABESEAMUFRYYGhcZHwwdH/2gAIAQMBAT8Q24B7BX5SpMwOWPnalNAN6mHi3dEBwgAmyulJg4oHEaATcvYGsjGHhe9eFWTgy8onUw/4BQEhia4Ml6DZ5dugR4KGQxUOwC3HdAhjPI7SQ4D0buogeGxJA7DoJwFC+5RjpRpqXQ7BLO8IAWf0wKk2ljIl8ldyhbShGQZIvhW7whEmv//EACIRAAEDAwQDAQAAAAAAAAAAAAEAESExQWFRkaHwcYHR8f/aAAgBAgEBPxAWCihkKZnA57uiJCRtyVMODOa21gFEuATlgCv3z2iEBq3Mn10I4QGCulbCrYZiykBxpYbw+59INPFAiE8hiQJLlox8pKaRg9svGS0GyIsNrn9zZBwE1Oe8MIkr/8QAHhABAQEAAwEBAQEBAAAAAAAAAREhADFBUWGBocH/2gAIAQEAAT8Qx7pj/Rn/ADiNFSl2Iw+uPOj8v0S96Z+cqLAK2U6gJs3i670ux8G487igesnh9WzkFvl7+DwO7++rupi1U2NC53fXPCcRAiq9sIzsOoUf5xcBghVRUEsu7nz3mZAWOxF/2cNQqtgsav4jvr8JxLXoBGG/ermWGCKLZwSQhtV6Lcy1vrD1gEwkJm4w9eAc/9k=");

    public static byte[] Bmp(SKBitmap bitmap)
    {
        var stride = (bitmap.Width * 3 + 3) & ~3;
        var file = new byte[54 + stride * bitmap.Height];
        "BM"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(18), bitmap.Width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(22), bitmap.Height);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(28), 24);
        for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
            {
                var colour = bitmap.GetPixel(x, bitmap.Height - 1 - y);
                var at = 54 + y * stride + x * 3;
                (file[at], file[at + 1], file[at + 2]) = (colour.Blue, colour.Green, colour.Red);
            }
        return file;
    }

    /// <summary>Adds an EXIF block with the orientation and a camera name that must not survive.</summary>
    public static byte[] WithExif(byte[] jpeg, ushort orientation, string make = "TAJNY-APARAT")
    {
        byte[] body = [.. "Exif\0\0"u8, .. Tiff(orientation, make)];
        var start = new byte[4];
        (start[0], start[1]) = (0xFF, 0xE1);
        BinaryPrimitives.WriteUInt16BigEndian(start.AsSpan(2), (ushort)(body.Length + 2));
        return [.. jpeg.AsSpan(0, 2), .. start, .. body, .. jpeg.AsSpan(2)];
    }

    /// <summary>The same block as iPhones write it: big endian, orientation only.</summary>
    public static byte[] BigEndianExif(ushort orientation) =>
        [.. "MM\0*"u8, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0];

    /// <summary>Puts a raw EXIF block where each format keeps it.</summary>
    public static byte[] WithExif(PhotoFormat format, byte[] tiff, int width, int height)
    {
        var file = File(format, width, height);
        switch (format)
        {
            case PhotoFormat.Jpeg:
                return [.. file.AsSpan(0, 2), 0xFF, 0xE1, 0, (byte)(tiff.Length + 8), .. "Exif\0\0"u8, .. tiff, .. file.AsSpan(2)];
            case PhotoFormat.Png:
                byte[] chunk = [0, 0, 0, (byte)tiff.Length, .. "eXIf"u8, .. tiff, 0, 0, 0, 0];
                var crc = ~0u;
                foreach (var value in chunk.AsSpan(4, tiff.Length + 4))
                {
                    crc ^= value;
                    for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ crc >> 1 : crc >> 1;
                }
                BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), ~crc);
                return [.. file.AsSpan(0, 33), .. chunk, .. file.AsSpan(33)];
            default: // WebP needs the extended header to carry EXIF
                byte[] extended = [.. "VP8X"u8, 10, 0, 0, 0, 0x08, 0, 0, 0, (byte)(width - 1), 0, 0, (byte)(height - 1), 0, 0];
                byte[] webp = [.. file.AsSpan(0, 12), .. extended, .. file.AsSpan(12), .. "EXIF"u8, (byte)tiff.Length, 0, 0, 0, .. tiff];
                BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(4), webp.Length - 8);
                return webp;
        }
    }

    private static byte[] Tiff(ushort orientation, string make)
    {
        var text = System.Text.Encoding.ASCII.GetBytes(make + "\0");
        var tiff = new byte[8 + 2 + 2 * 12 + 4 + text.Length];
        "II*\0"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 2);
        Entry(tiff.AsSpan(10), 0x010F, 2, (uint)text.Length, 38);
        Entry(tiff.AsSpan(22), 0x0112, 3, 1, orientation);
        text.CopyTo(tiff, 38);
        return tiff;

        static void Entry(Span<byte> at, ushort tag, ushort type, uint count, uint value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(at, tag);
            BinaryPrimitives.WriteUInt16LittleEndian(at[2..], type);
            BinaryPrimitives.WriteUInt32LittleEndian(at[4..], count);
            BinaryPrimitives.WriteUInt32LittleEndian(at[8..], value);
        }
    }

    /// <summary>In colour, packed with LZW in strips of sixteen rows.</summary>
    public static byte[] Tiff(SKBitmap bitmap)
    {
        var pixels = bitmap.Bytes;
        return TiffSample.Write(new TiffSample(bitmap.Width, bitmap.Height, (x, y, c) => pixels[y * bitmap.RowBytes + x * 4 + c]) { Packing = Codecs.TiffPage.Lzw, Rows = 16 });
    }

    /// <summary>A valid 1×1 grey TIFF, little endian.</summary>
    public static byte[] Tiff()
    {
        (ushort Tag, ushort Type, uint Value)[] entries =
            [(256, 3, 1), (257, 3, 1), (258, 3, 8), (259, 3, 1), (262, 3, 1), (273, 4, 8), (277, 3, 1), (278, 3, 1), (279, 4, 1)];
        var file = new byte[10 + 2 + entries.Length * 12 + 4];
        "II*\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), 10);
        file[8] = 0x80;
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(10), (ushort)entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            var at = file.AsSpan(12 + i * 12);
            BinaryPrimitives.WriteUInt16LittleEndian(at, entries[i].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(at[2..], entries[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(at[4..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(at[8..], entries[i].Value);
        }
        return file;
    }

    /// <summary>One of the files with a piece missing, there twice, or taken from any of them. Something is always left.</summary>
    public static byte[] Patched(List<byte[]> files, int number, Random random)
    {
        byte[] file = files[number % files.Count], other = files[random.Next(files.Count)];
        var (at, from) = (random.Next(file.Length), random.Next(other.Length));
        var (length, taken) = (random.Next(Math.Min(300, file.Length - at)), random.Next(Math.Min(300, other.Length - from) + 1));
        return random.Next(4) switch
        {
            0 => [.. file.AsSpan(0, at), .. file.AsSpan(Math.Min(file.Length - 1, at + length))], // something always remains
            1 => [.. file.AsSpan(0, at + length), .. file.AsSpan(at)],
            2 => [.. file.AsSpan(0, at), .. other.AsSpan(from, taken), .. file.AsSpan(at)],
            _ => [.. file.AsSpan(0, at), .. other.AsSpan(from, taken), .. file.AsSpan(Math.Min(file.Length, at + taken))],
        };
    }
}
