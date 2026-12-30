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
                bitmap.SetPixel(x, y, (y < height / 2 ? x < width / 2 ? TopLeft : TopRight : x < width / 2 ? BottomLeft : BottomRight).WithAlpha(alpha));
        return bitmap;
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
            _ => Bmp(bitmap),
        };
    }

    /// <summary>The classic 1×1 GIF.</summary>
    public static byte[] Gif() => Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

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
        var text = System.Text.Encoding.ASCII.GetBytes(make + "\0");
        var tiff = new byte[8 + 2 + 2 * 12 + 4 + text.Length];
        "II*\0"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 2);
        Entry(tiff.AsSpan(10), 0x010F, 2, (uint)text.Length, 38);
        Entry(tiff.AsSpan(22), 0x0112, 3, 1, orientation);
        text.CopyTo(tiff, 38);
        var block = new byte[4 + 6 + tiff.Length];
        block[0] = 0xFF; block[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(2), (ushort)(block.Length - 2));
        "Exif\0\0"u8.CopyTo(block.AsSpan(4));
        tiff.CopyTo(block, 10);
        return [.. jpeg.AsSpan(0, 2), .. block, .. jpeg.AsSpan(2)];

        static void Entry(Span<byte> at, ushort tag, ushort type, uint count, uint value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(at, tag);
            BinaryPrimitives.WriteUInt16LittleEndian(at[2..], type);
            BinaryPrimitives.WriteUInt32LittleEndian(at[4..], count);
            BinaryPrimitives.WriteUInt32LittleEndian(at[8..], value);
        }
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
}
