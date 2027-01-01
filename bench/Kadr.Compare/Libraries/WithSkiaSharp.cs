using SkiaSharp;

namespace Kadr.Compare;

/// <summary>SKCodec.GetScaledDimensions tells in which smaller sizes a JPEG can be decoded. Orientation has to be applied by hand.</summary>
public sealed class WithSkiaSharp : ILibrary
{
    public void OneThread() { } // it never uses more

    public byte[] Make(byte[] photo, int side, Format format, int quality)
    {
        var (bitmap, origin) = Read(photo, side);
        using (bitmap) return Save(bitmap, origin, side, format, quality);
    }

    public byte[][] MakeMany(byte[] photo, int[] sides, int quality)
    {
        var (bitmap, origin) = Read(photo, sides[0]);
        using (bitmap) return [.. sides.Select(side => Save(bitmap, origin, side, Format.WebP, quality))];
    }

    public byte[] Shortest(byte[] photo)
    {
        using var bitmap = SKBitmap.Decode(photo) ?? throw new InvalidDataException("Decode returned null");
        var scale = 480.0 / Math.Max(bitmap.Width, bitmap.Height);
        using var small = bitmap.Resize(new SKImageInfo((int)(bitmap.Width * scale), (int)(bitmap.Height * scale)), new SKSamplingOptions(SKCubicResampler.Mitchell));
        using var file = small.Encode(SKEncodedImageFormat.Jpeg, 80);
        return file.ToArray();
    }

    private static (SKBitmap, SKEncodedOrigin) Read(byte[] photo, int side)
    {
        using var data = SKData.CreateCopy(photo);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("not a picture");
        var size = codec.Info.Size;
        var needed = Inside(size, side);
        for (var eighths = 1; eighths < 8; eighths++)
            if (codec.GetScaledDimensions(eighths / 8f) is var smaller && smaller.Width >= needed.Width && smaller.Height >= needed.Height) { size = smaller; break; }
        using var srgb = SKColorSpace.CreateSrgb();
        var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, codec.Info.IsOpaque ? SKAlphaType.Opaque : SKAlphaType.Premul, srgb));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) is var result and not SKCodecResult.Success)
        {
            bitmap.Dispose();
            throw new InvalidDataException(result.ToString());
        }
        return (bitmap, codec.EncodedOrigin);
    }

    private static byte[] Save(SKBitmap bitmap, SKEncodedOrigin origin, int side, Format format, int quality)
    {
        var size = Inside(bitmap.Info.Size, side);
        var (w, h) = (size.Width, size.Height);
        var turned = origin >= SKEncodedOrigin.LeftTop;
        // Without a colour space, so that no sRGB profile goes into the file.
        using var surface = SKSurface.Create(new SKImageInfo(turned ? h : w, turned ? w : h, SKColorType.Rgba8888, bitmap.AlphaType));
        surface.Canvas.SetMatrix(origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity,
        });
        // The cubic filter looks at four pixels in a row, so for less than half the size mipmaps are needed.
        var sampling = bitmap.Width == w ? default : bitmap.Width < 2 * w ? new SKSamplingOptions(SKCubicResampler.Mitchell) : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        using (var image = SKImage.FromPixels(bitmap.PeekPixels())) surface.Canvas.DrawImage(image, new SKRect(0, 0, w, h), sampling);
        using var result = surface.Snapshot();
        using var pixels = result.PeekPixels();
        using var file = format switch
        {
            Format.Jpeg => pixels.Encode(SKEncodedImageFormat.Jpeg, quality),
            Format.WebP => pixels.Encode(SKEncodedImageFormat.Webp, quality),
            Format.WebPLossless => pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, quality)),
            Format.Avif => pixels.Encode(SKEncodedImageFormat.Avif, quality),
            _ => pixels.Encode(SKEncodedImageFormat.Png, 100),
        };
        return file?.ToArray() ?? throw new NotSupportedException();
    }

    private static SKSizeI Inside(SKSizeI size, int side)
    {
        var scale = side == 0 ? 1 : Math.Min(1.0, (double)side / Math.Max(size.Width, size.Height));
        return new(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
    }
}
