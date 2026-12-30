using SkiaSharp;

namespace Kadr;

/// <summary>The only file that knows about Skia, so a codec of our own can replace it one format at a time.</summary>
internal static class SkiaEngine
{
    private const int WebPMaxSide = 16_383;

    public static PhotoResult Process(ReadOnlySpan<byte> data, PhotoHeader header, PhotoRequest request, CancellationToken ct)
    {
        using var encoded = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(encoded);
        // The limits were checked against our own reading of the header, so the decoder has to see the same picture.
        if (codec is null || codec.EncodedFormat != Expected(header.Format) || codec.Info.Width != header.Width || codec.Info.Height != header.Height)
            return Damaged(header);

        var origin = codec.EncodedOrigin;
        var sideways = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (width, height) = sideways ? (header.Height, header.Width) : (header.Width, header.Height);
        if (request.Crop is { } wanted && ((long)wanted.X + wanted.Width > width || (long)wanted.Y + wanted.Height > height))
            return new PhotoResult.Rejected(PhotoRejection.CropOutside, $"The crop reaches outside the {width}×{height} photo.");

        var part = request.Crop is { } crop ? SKRectI.Create(crop.X, crop.Y, crop.Width, crop.Height) : SKRectI.Create(width, height);
        var (source, target) = Plan(part, request);
        if (request.Output == PhotoOutput.WebP && Math.Max(target.Width, target.Height) > WebPMaxSide)
            return new PhotoResult.Rejected(PhotoRejection.TooLarge, $"{target.Width}×{target.Height} does not fit in WebP, which ends at {WebPMaxSide} pixels a side.");

        // JPEG can be decoded at a fraction of its size. Twice the target keeps the detail that the final resize needs.
        var stored = codec.Info.Size;
        if (header.Format == PhotoFormat.Jpeg)
        {
            var scale = Math.Max(target.Width / source.Width, target.Height / source.Height) * 2;
            if (scale < 1) stored = codec.GetScaledDimensions(MathF.Ceiling(scale * 8) / 8);
        }

        using var srgb = SKColorSpace.CreateSrgb();
        using var bitmap = new SKBitmap();
        var decodeInfo = new SKImageInfo(stored.Width, stored.Height, SKColorType.Rgba8888, SKAlphaType.Premul, srgb);
        if (!bitmap.TryAllocPixels(decodeInfo)) return new PhotoResult.Rejected(PhotoRejection.TooLarge, "Not enough memory for this photo.");
        ct.ThrowIfCancellationRequested();
        if (codec.GetPixels(decodeInfo, bitmap.GetPixels()) != SKCodecResult.Success) return Damaged(header);
        ct.ThrowIfCancellationRequested();

        var opaque = request.Output == PhotoOutput.Jpeg;
        // Nothing to draw: encode the decoded pixels as they are and save the memory of a second full-size picture.
        if (origin == SKEncodedOrigin.TopLeft && target == stored && source == SKRect.Create(stored.Width, stored.Height)
            && (!opaque || codec.Info.AlphaType == SKAlphaType.Opaque))
        {
            using var decoded = bitmap.PeekPixels();
            using var plain = decoded.WithColorSpace(null!);
            return Encode(plain, request, header);
        }

        // No colour space on the output: the pixels are already sRGB and the encoders would add a profile to every thumbnail.
        using var surface = SKSurface.Create(new SKImageInfo(target.Width, target.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null) return new PhotoResult.Rejected(PhotoRejection.TooLarge, "Not enough memory for this photo.");
        var canvas = surface.Canvas;
        canvas.Clear(opaque ? new SKColor(request.Background.Red, request.Background.Green, request.Background.Blue) : SKColors.Transparent);
        canvas.Scale(target.Width / source.Width, target.Height / source.Height);
        canvas.Translate(-source.Left, -source.Top);
        canvas.Concat(Orientation(origin, header.Width, header.Height));
        canvas.Scale((float)header.Width / stored.Width, (float)header.Height / stored.Height);
        bitmap.SetImmutable();
        using var image = SKImage.FromBitmap(bitmap);
        using var paint = new SKPaint { BlendMode = opaque ? SKBlendMode.SrcOver : SKBlendMode.Src };
        // Measured against Lanczos: a cubic filter wins by 1 dB at 75% of the size and loses by 4 dB at 51%, so this one stays.
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        ct.ThrowIfCancellationRequested();

        using var pixels = surface.PeekPixels();
        return Encode(pixels, request, header);
    }

    private static PhotoResult Encode(SKPixmap pixels, PhotoRequest request, PhotoHeader header)
    {
        using var file = request.Output switch
        {
            PhotoOutput.Jpeg => pixels.Encode(new SKJpegEncoderOptions(request.Quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore)),
            PhotoOutput.Png => pixels.Encode(SKPngEncoderOptions.Default),
            _ => pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, request.Quality)),
        };
        return file is null
            ? new PhotoResult.Rejected(PhotoRejection.TooLarge, $"{pixels.Width}×{pixels.Height} cannot be saved as {request.Output}.")
            : new PhotoResult.Done(file.ToArray(), request.Output, pixels.Width, pixels.Height, header);
    }

    /// <summary>Which part of the photo is read and how big the result is. Never larger than the part itself.</summary>
    internal static (SKRect Source, SKSizeI Target) Plan(SKRectI part, PhotoRequest request)
    {
        if (request.Fit == PhotoFit.Inside)
        {
            var scale = Math.Min(1d, Math.Min((request.Width ?? part.Width) / (double)part.Width, (request.Height ?? part.Height) / (double)part.Height));
            return (part, new(Side(part.Width * scale), Side(part.Height * scale)));
        }
        double wantedWidth = request.Width!.Value, wantedHeight = request.Height!.Value;
        var cover = Math.Max(wantedWidth / part.Width, wantedHeight / part.Height);
        var (width, height) = (wantedWidth / cover, wantedHeight / cover);
        var source = SKRect.Create((float)(part.Left + (part.Width - width) / 2), (float)(part.Top + (part.Height - height) / 2), (float)width, (float)height);
        var shrink = Math.Min(1d, cover);
        return (source, new(Side(width * shrink), Side(height * shrink)));

        static int Side(double value) => Math.Max(1, (int)Math.Round(value));
    }

    private static SKEncodedImageFormat Expected(PhotoFormat format) => format switch
    {
        PhotoFormat.Jpeg => SKEncodedImageFormat.Jpeg,
        PhotoFormat.Png => SKEncodedImageFormat.Png,
        PhotoFormat.WebP => SKEncodedImageFormat.Webp,
        PhotoFormat.Gif => SKEncodedImageFormat.Gif,
        _ => SKEncodedImageFormat.Bmp,
    };

    private static PhotoResult.Rejected Damaged(PhotoHeader header) => new(PhotoRejection.Damaged, $"The {header.Format} file is damaged or cut short.");

    private static SKMatrix Orientation(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => Matrix(-1, 0, width, 0, 1, 0),
        SKEncodedOrigin.BottomRight => Matrix(-1, 0, width, 0, -1, height),
        SKEncodedOrigin.BottomLeft => Matrix(1, 0, 0, 0, -1, height),
        SKEncodedOrigin.LeftTop => Matrix(0, 1, 0, 1, 0, 0),
        SKEncodedOrigin.RightTop => Matrix(0, -1, height, 1, 0, 0),
        SKEncodedOrigin.RightBottom => Matrix(0, -1, height, -1, 0, width),
        SKEncodedOrigin.LeftBottom => Matrix(0, 1, 0, -1, 0, width),
        _ => SKMatrix.Identity,
    };

    private static SKMatrix Matrix(float scaleX, float skewX, float moveX, float skewY, float scaleY, float moveY) => new()
    {
        ScaleX = scaleX, SkewX = skewX, TransX = moveX,
        SkewY = skewY, ScaleY = scaleY, TransY = moveY, Persp2 = 1,
    };
}
