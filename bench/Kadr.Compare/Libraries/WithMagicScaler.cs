using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libjpeg;
using PhotoSauce.NativeCodecs.Libpng;
using PhotoSauce.NativeCodecs.Libwebp;

namespace Kadr.Compare;

/// <summary>Its default settings, which resize in linear light, and turn the photo, but without the sharpening, as nobody else sharpens here.</summary>
public sealed class WithMagicScaler : ILibrary
{
    public WithMagicScaler() => CodecManager.Configure(codecs =>
    {
        codecs.UseLibjpeg();
        codecs.UseLibpng();
        codecs.UseLibwebp();
    });

    public void OneThread() { } // there is no setting

    public byte[] Make(byte[] photo, int side, Format format, int quality)
    {
        var settings = new ProcessImageSettings { Width = side, Height = side, ResizeMode = CropScaleMode.Max, ColorProfileMode = ColorProfileMode.ConvertToSrgb, Sharpen = false };
        SetFormat(settings, format switch
        {
            Format.Jpeg => ImageMimeTypes.Jpeg,
            Format.WebP or Format.WebPLossless => ImageMimeTypes.Webp,
            Format.Avif => ImageMimeTypes.Avif,
            _ => ImageMimeTypes.Png,
        });
        if (format == Format.Jpeg) settings.EncoderOptions = new JpegEncoderOptions(quality, ChromaSubsampleMode.Default);
        if (format == Format.WebP) settings.EncoderOptions = new WebpLossyEncoderOptions(quality);
        if (format == Format.WebPLossless) settings.EncoderOptions = new WebpLosslessEncoderOptions(6); // as hard as libwebp tries by default; the default here is the fastest, and the file more than twice as large
        return Save(photo, settings);
    }

    public byte[][] MakeMany(byte[] photo, int[] sides, int quality) => [.. sides.Select(side => Make(photo, side, Format.WebP, quality))];

    public byte[] Shortest(byte[] photo)
    {
        var settings = new ProcessImageSettings { Width = 480 };
        SetFormat(settings, ImageMimeTypes.Jpeg);
        return Save(photo, settings);
    }

    private static void SetFormat(ProcessImageSettings settings, string mime)
    {
        if (!settings.TrySetEncoderFormat(mime)) throw new NotSupportedException();
    }

    private static byte[] Save(byte[] photo, ProcessImageSettings settings)
    {
        using var to = new MemoryStream();
        MagicImageProcessor.ProcessImage(photo, to, settings);
        return to.ToArray();
    }
}
