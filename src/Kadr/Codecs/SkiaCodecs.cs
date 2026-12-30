using SkiaSharp;

namespace Kadr.Codecs;

/// <summary>Photos with colour profiles we cannot follow yet. The only file that knows about Skia; it goes away when we can.</summary>
internal static class SkiaCodecs
{
    /// <summary>
    /// Decodes to sRGB. A JPEG may come back at a fraction of its size, but never smaller than <paramref name="scale"/> of it.
    /// Null for a damaged file and for one that Skia reads differently than our own header reader did.
    /// </summary>
    public static Pixels? Decode(ReadOnlySpan<byte> data, PhotoHeader header, double scale)
    {
        using var encoded = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(encoded);
        // The limits were checked against our own reading of the header, so the decoder has to see the same picture.
        if (codec is null || codec.EncodedFormat != Expected(header.Format) || codec.Info.Width != header.Width || codec.Info.Height != header.Height) return null;
        var size = codec.Info.Size;
        if (header.Format == PhotoFormat.Jpeg && scale < 1) size = codec.GetScaledDimensions((float)(Math.Ceiling(scale * 8) / 8));
        using var srgb = SKColorSpace.CreateSrgb();
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul, srgb);
        return codec.GetPixels(info, out var rgba) == SKCodecResult.Success ? new(size.Width, size.Height, rgba) : null;
    }

    private static SKEncodedImageFormat Expected(PhotoFormat format) => format switch
    {
        PhotoFormat.Jpeg => SKEncodedImageFormat.Jpeg,
        PhotoFormat.Png => SKEncodedImageFormat.Png,
        PhotoFormat.WebP => SKEncodedImageFormat.Webp,
        PhotoFormat.Gif => SKEncodedImageFormat.Gif,
        _ => SKEncodedImageFormat.Bmp,
    };
}
