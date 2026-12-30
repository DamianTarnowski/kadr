using System.Runtime.InteropServices;
using SkiaSharp;

namespace Kadr.Codecs;

/// <summary>Formats we cannot read or write ourselves yet. The only file that knows about Skia; it goes away when the last codec is ours.</summary>
internal static class SkiaCodecs
{
    /// <summary>
    /// Decodes to sRGB. A JPEG may come back at a fraction of its size, but never smaller than <paramref name="scale"/> of it.
    /// Null for a damaged file and for one that Skia reads differently than our own header reader did.
    /// </summary>
    public static Pixels? Decode(ReadOnlySpan<byte> data, PhotoHeader header, double scale)
    {
        var result = Decode(data, header, scale, out var picture);
        if (result == SKCodecResult.IncompleteInput && header.Format == PhotoFormat.Jpeg)
        {
            // Browsers show a photo that lacks only its end marker, and so do we. Whether anything else is missing shows in what the added
            // bytes change: nothing in a whole photo, the rest of the picture in one that was cut short. Our own decoder will simply know.
            byte[] marker = [0xFF, 0xD9], filler = new byte[64];
            filler.AsSpan().Fill(0x55);
            if (Decode([.. data, .. marker], header, scale, out picture) == SKCodecResult.Success
                && Decode([.. data, .. filler, .. marker], header, scale, out var other) == SKCodecResult.Success
                && picture!.Rgba.AsSpan().SequenceEqual(other!.Rgba)) return picture;
        }
        return result == SKCodecResult.Success ? picture : null;
    }

    private static SKCodecResult Decode(ReadOnlySpan<byte> data, PhotoHeader header, double scale, out Pixels? picture)
    {
        picture = null;
        using var encoded = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(encoded);
        // The limits were checked against our own reading of the header, so the decoder has to see the same picture.
        if (codec is null || codec.EncodedFormat != Expected(header.Format) || codec.Info.Width != header.Width || codec.Info.Height != header.Height)
            return SKCodecResult.InvalidInput;
        var size = codec.Info.Size;
        if (header.Format == PhotoFormat.Jpeg && scale < 1) size = codec.GetScaledDimensions((float)(Math.Ceiling(scale * 8) / 8));
        using var srgb = SKColorSpace.CreateSrgb();
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul, srgb);
        var result = codec.GetPixels(info, out var rgba);
        picture = new(size.Width, size.Height, rgba);
        return result;
    }

    /// <summary>Null when the format cannot hold a picture of this size.</summary>
    public static byte[]? Encode(Pixels picture, PhotoOutput output, int quality)
    {
        var pin = GCHandle.Alloc(picture.Rgba, GCHandleType.Pinned);
        try
        {
            // No colour space: the pixels are already sRGB and the encoders would add a profile to every thumbnail.
            using var pixels = new SKPixmap(new(picture.Width, picture.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul), pin.AddrOfPinnedObject());
            using var file = output == PhotoOutput.Jpeg
                ? pixels.Encode(new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore))
                : pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality));
            return file?.ToArray();
        }
        finally
        {
            pin.Free();
        }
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
