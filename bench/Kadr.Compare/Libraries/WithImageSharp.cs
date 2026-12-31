using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace Kadr.Compare;

/// <summary>
/// DecoderOptions.TargetSize lets a JPEG be decoded small: https://docs.sixlabors.com/articles/imagesharp/resize.html. The filter is the library's default for resizing, because the one
/// for decoding, Box, is coarser. Version 3 cannot convert a colour profile, so a photo that has one keeps it.
/// </summary>
public sealed class WithImageSharp : ILibrary
{
    public void OneThread() => Configuration.Default.MaxDegreeOfParallelism = 1;

    public byte[] Make(byte[] photo, int side, Format format, int quality)
    {
        using var image = Read(photo, side);
        return Save(image, format, quality);
    }

    public byte[][] MakeMany(byte[] photo, int[] sides, int quality)
    {
        using var largest = Read(photo, sides[0]);
        return [.. sides.Select(side =>
        {
            using var image = largest.Clone(x => x.Resize(Inside(side)));
            return Save(image, Format.WebP, quality);
        })];
    }

    public byte[] Shortest(byte[] photo)
    {
        using var image = Image.Load(photo);
        image.Mutate(x => x.Resize(Inside(480)));
        using var to = new MemoryStream();
        image.SaveAsJpeg(to);
        return to.ToArray();
    }

    private static Image Read(byte[] photo, int side)
    {
        var image = Image.Load(new DecoderOptions { TargetSize = side == 0 ? null : new Size(side, side), Sampler = KnownResamplers.Bicubic }, photo);
        image.Mutate(x => x.AutoOrient());
        // In 3.1.12 the encoder for JPEG keeps EXIF even with SkipMetadata.
        (image.Metadata.ExifProfile, image.Metadata.XmpProfile, image.Metadata.IptcProfile) = (null, null, null);
        return image;
    }

    private static ResizeOptions Inside(int side) => new() { Mode = ResizeMode.Max, Size = new(side, side) };

    private static byte[] Save(Image image, Format format, int quality)
    {
        using var to = new MemoryStream();
        image.Save(to, format switch
        {
            Format.Jpeg => new JpegEncoder { Quality = quality, SkipMetadata = true },
            Format.WebP => new WebpEncoder { Quality = quality, FileFormat = WebpFileFormatType.Lossy, SkipMetadata = true },
            Format.WebPLossless => new WebpEncoder { Quality = quality, FileFormat = WebpFileFormatType.Lossless, SkipMetadata = true },
            Format.Png => new PngEncoder { SkipMetadata = true },
            _ => throw new NotSupportedException(),
        });
        return to.ToArray();
    }
}
