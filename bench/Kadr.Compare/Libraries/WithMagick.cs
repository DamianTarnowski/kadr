using ImageMagick;
using ImageMagick.Formats;

namespace Kadr.Compare;

/// <summary>
/// The size hint for JPEG, twice as large as needed, and Thumbnail in place of Resize are what ImageMagick advises: https://usage.imagemagick.org/thumbnails/. The photo is turned
/// once it is small, which is cheaper.
/// </summary>
public sealed class WithMagick : ILibrary
{
    public void OneThread() => ResourceLimits.Thread = 1;

    public byte[] Make(byte[] photo, int side, Format format, int quality)
    {
        using var image = Read(photo, side);
        return Save(image, side, format, quality);
    }

    public byte[][] MakeMany(byte[] photo, int[] sides, int quality)
    {
        using var largest = Read(photo, sides[0]);
        largest.Thumbnail(Inside(sides[0]));
        return [.. sides.Select(side =>
        {
            using var image = largest.Clone();
            return Save(image, side, Format.WebP, quality);
        })];
    }

    public byte[] Shortest(byte[] photo)
    {
        using var image = new MagickImage(photo);
        image.Resize(480, 480);
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    private static MagickImage Read(byte[] photo, int side)
    {
        var settings = new MagickReadSettings();
        if (side > 0) settings.SetDefines(new JpegReadDefines { Size = new MagickGeometry((uint)side * 2, (uint)side * 2) });
        // A photo that was cut off is only a warning: https://github.com/dlemstra/Magick.NET/blob/main/docs/ExceptionHandling.md.
        var image = new MagickImage();
        image.Warning += (_, e) => throw new InvalidDataException(e.Message);
        image.Read(photo, settings);
        return image;
    }

    private static MagickGeometry Inside(int side) => new((uint)side, (uint)side) { Greater = true };

    private static byte[] Save(IMagickImage<byte> image, int side, Format format, int quality)
    {
        if (side > 0) image.Thumbnail(Inside(side));
        image.AutoOrient();
        if (image.GetColorProfile() is not null) image.TransformColorSpace(ColorProfiles.SRGB);
        image.Strip();
        image.Quality = (uint)quality;
        // Below 100 ImageMagick has libwebp change the pixels a little ("near lossless").
        if (format == Format.WebPLossless) image.Quality = 100;
        return image.ToByteArray(format switch
        {
            Format.Jpeg => MagickFormat.Jpeg,
            Format.WebP or Format.WebPLossless => MagickFormat.WebP,
            Format.Avif => MagickFormat.Avif,
            _ => MagickFormat.Png,
        });
    }
}
