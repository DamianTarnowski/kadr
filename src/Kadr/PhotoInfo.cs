using System.Buffers.Binary;
using Kadr.Codecs;

namespace Kadr;

/// <summary>A place on Earth in degrees, north and east positive.</summary>
public readonly record struct PhotoLocation(double Latitude, double Longitude);

/// <summary>
/// What a file says about its photo, read by <see cref="Photo.Inspect"/> without decoding the picture. It is what the file claims: that the picture can be read is known
/// only after <see cref="Photo.Process(ReadOnlySpan{byte}, PhotoRequest, PhotoLimits?, CancellationToken)"/>, whose results carry none of this any more.
/// </summary>
public sealed record PhotoInfo
{
    /// <summary>Format found in the bytes.</summary>
    public required PhotoFormat Format { get; init; }

    /// <summary>Width as people see the photo, turned the right way up. <see cref="PhotoRequest.Crop"/> counts in the same pixels.</summary>
    public required int Width { get; init; }

    /// <summary>Height as people see the photo.</summary>
    public required int Height { get; init; }

    /// <summary>Whether the picture is stored another way up, so that a program which leaves out the metadata has to turn its pixels.</summary>
    public bool IsTurned { get; init; }
    /// <summary>How many pages the file has: scans and faxes kept as TIFF may have several, everything else has one. The size and the rest are those of the first page.</summary>
    public int Pages { get; init; } = 1;

    /// <summary>Whether there is more than one frame. Kadr uses only the first.</summary>
    public bool IsAnimated { get; init; }

    /// <summary>Whether the file leaves room for transparent pixels. Many a PNG does without having any.</summary>
    public bool MayBeTransparent { get; init; }

    /// <summary>When the photo was taken by the clock of the camera, or null when the file does not tell.</summary>
    public DateTime? Taken { get; init; }

    /// <summary>How far that clock was ahead of UTC. Older cameras do not write it.</summary>
    public TimeSpan? TakenOffset { get; init; }

    /// <summary>Where the photo was taken. It may be somebody's home, so ask before showing or keeping it.</summary>
    public PhotoLocation? Location { get; init; }

    internal static PhotoInfo? Of(ReadOnlySpan<byte> file)
    {
        if (!PhotoHeader.TryRead(file, out var header)) return null;
        var exif = new Exif(file, header.Format);
        var turned = exif.Orientation >= 5;
        var pages = 1;
        var (animated, clear) = header.Format switch
        {
            PhotoFormat.Png => InPng(file),
            PhotoFormat.WebP => InWebP(file),
            PhotoFormat.Gif => Gif.Kind(file),
            PhotoFormat.Bmp => (false, Bmp.Alpha(file) != 0),
            PhotoFormat.Avif => Avif.Kind(file),
            PhotoFormat.Tiff => (false, Tiff.Kind(file, out pages)),
            _ => (false, false),
        };
        return new()
        {
            Format = header.Format, Width = turned ? header.Height : header.Width, Height = turned ? header.Width : header.Height,
            Pages = pages, IsTurned = exif.Orientation != 1, IsAnimated = animated, MayBeTransparent = clear, Taken = exif.Taken, TakenOffset = exif.TakenOffset, Location = exif.Location,
        };
    }

    private static (bool, bool) InPng(ReadOnlySpan<byte> file)
    {
        var (animated, clear) = (false, file.Length > 25 && file[25] is 4 or 6);
        for (var at = 8; file.Length - at >= 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            var type = file.Slice(at + 4, 4);
            if (length > file.Length - at - 12 || type.SequenceEqual("IDAT"u8)) break;
            clear |= type.SequenceEqual("tRNS"u8);
            animated |= type.SequenceEqual("acTL"u8) && length == 8 && BinaryPrimitives.ReadUInt32BigEndian(file[(at + 8)..]) > 1;
            at += 12 + (int)length;
        }
        return (animated, clear);
    }

    private static (bool, bool) InWebP(ReadOnlySpan<byte> file)
    {
        if (WebP.Find(file, "VP8X"u8) is { IsEmpty: false } extended) return (WebP.Frames(file) > 1, (extended[0] & WebP.HasAlpha) != 0);
        return (false, WebP.Find(file, "VP8L"u8) is { Length: >= 5 } lossless && (lossless[4] & 0x10) != 0);
    }
}
