using NetVips;

namespace Kadr.Compare;

/// <summary>Thumbnail decodes a JPEG small, resizes and turns it in one go: https://www.libvips.org/API/current/ctor.Image.thumbnail.html.</summary>
public sealed class WithNetVips : ILibrary
{
    // libvips remembers its last operations. A server never gets the same upload twice in a row, so here that would only spoil the measurement.
    public WithNetVips() => Cache.Max = 0;

    public void OneThread() => NetVips.NetVips.Concurrency = 1;

    public byte[] Make(byte[] photo, int side, Format format, int quality)
    {
        using var image = side == 0 ? Image.NewFromBuffer(photo, access: Enums.Access.Sequential, failOn: Enums.FailOn.Truncated) : Small(photo, side);
        return Save(image, format, quality);
    }

    public byte[][] MakeMany(byte[] photo, int[] sides, int quality)
    {
        using var read = Small(photo, sides[0]);
        using var largest = read.CopyMemory();
        return [.. sides.Select(side =>
        {
            using var image = largest.ThumbnailImage(side, height: side, size: Enums.Size.Down);
            return Save(image, Format.WebP, quality);
        })];
    }

    public byte[] Shortest(byte[] photo)
    {
        using var image = Image.ThumbnailBuffer(photo, 480);
        return image.JpegsaveBuffer();
    }

    // In libvips 8.18.8 failOn changes nothing here: a photo that was cut off still becomes a thumbnail. NewFromBuffer respects it, but does not decode small.
    private static Image Small(byte[] photo, int side) => Image.ThumbnailBuffer(photo, side, height: side, size: Enums.Size.Down, outputProfile: "srgb", failOn: Enums.FailOn.Truncated);

    private static byte[] Save(Image image, Format format, int quality) => format switch
    {
        Format.Jpeg => image.JpegsaveBuffer(q: quality, keep: Enums.ForeignKeep.None),
        Format.WebP => image.WebpsaveBuffer(q: quality, keep: Enums.ForeignKeep.None),
        Format.WebPLossless => image.WebpsaveBuffer(q: quality, lossless: true, keep: Enums.ForeignKeep.None),
        Format.Avif => image.HeifsaveBuffer(q: quality, compression: Enums.ForeignHeifCompression.Av1, keep: Enums.ForeignKeep.None),
        _ => image.PngsaveBuffer(keep: Enums.ForeignKeep.None),
    };
}
