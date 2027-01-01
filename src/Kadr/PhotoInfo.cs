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

    /// <summary>How many pages the file has: scans and faxes kept as TIFF may have several, everything else has one. The size and the rest are those of the first page.
    /// A small file can have thousands of large ones. One call reads only as many as <see cref="PhotoLimits.MaxTotalPagePixels"/> lets it, but limit how many you ask for in all.</summary>
    public int Pages { get; init; } = 1;

    /// <summary>Whether there is more than one frame. Kadr uses only the first, unless <see cref="PhotoRequest.KeepAnimation"/> is set.</summary>
    public bool IsAnimated { get; init; }

    /// <summary>How many frames there are, 1 for a picture that stands still. Null for an animated AVIF, where they are not counted.</summary>
    public int? Frames { get; init; } = 1;

    /// <summary>How long an animation takes when played once, as browsers show it: a frame of a hundredth of a second or less takes a tenth. Null when nothing moves, and for an AVIF.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Whether the file leaves room for transparent pixels. Many a PNG does without having any.</summary>
    public bool MayBeTransparent { get; init; }

    /// <summary>When the photo was taken by the clock of the camera, or null when the file does not tell. Its kind is unspecified: <see cref="TakenOffset"/> tells what it is in UTC, when that is known.</summary>
    public DateTime? Taken { get; init; }

    /// <summary>How far that clock was ahead of UTC. Older cameras do not write it.</summary>
    public TimeSpan? TakenOffset { get; init; }

    /// <summary>Where the photo was taken. It may be somebody's home, so ask before showing or keeping it.</summary>
    public PhotoLocation? Location { get; init; }

    /// <summary>Format and size, for the log. When and where the photo was taken is left out, because logs are read by others and kept for long.</summary>
    public override string ToString() => $"{Format} {Width}×{Height}{(Pages > 1 ? $", {Pages} pages" : "")}{(IsAnimated ? ", animated" : "")}";

    internal static PhotoInfo? Of(ReadOnlySpan<byte> file)
    {
        TiffPages? pages = null;
        if (!PhotoHeader.Stored(file, out var header, ref pages)) return null;
        var table = pages?.First ?? 0;
        var exif = new Exif(file, header.Format, table);
        var turned = exif.Orientation >= 5;
        var reel = Reel.Of(file, header);
        var (frames, time, clear) = header.Format switch
        {
            PhotoFormat.Png => InPng(file),
            PhotoFormat.WebP => (reel.Frames, reel.Milliseconds, MayBeClear(file)),
            PhotoFormat.Gif => (reel.Frames, reel.Milliseconds, reel.Clear),
            PhotoFormat.Bmp => (1, 0, Bmp.Alpha(file) != 0),
            PhotoFormat.Avif when Avif.Kind(file) is var kind => (kind.Animated ? null : 1, 0, kind.Clear),
            PhotoFormat.Tiff => (1, 0, Tiff.Clear(file, table)),
            _ => ((int?)1, 0L, false),
        };
        if (frames == 0) frames = 1; // a WebP without an animation, or something damaged
        return new()
        {
            Format = header.Format, Width = turned ? header.Height : header.Width, Height = turned ? header.Width : header.Height, Pages = pages?.Tables.Count ?? 1, IsTurned = exif.Orientation != 1,
            IsAnimated = frames != 1, Frames = frames, Duration = frames > 1 && time <= TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond ? TimeSpan.FromMilliseconds(time) : null, MayBeTransparent = clear, Taken = exif.Taken, TakenOffset = exif.TakenOffset, Location = exif.Location,
        };
    }

    private static (int?, long, bool) InPng(ReadOnlySpan<byte> file)
    {
        var (frames, time, clear, begun) = (1, 0L, file.Length > 25 && file[25] is 4 or 6, false);
        for (var at = 8; file.Length - at >= 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            var type = file.Slice(at + 4, 4);
            if (length > file.Length - at - 12 || type.SequenceEqual("IEND"u8)) break;
            var body = file.Slice(at + 8, (int)length);
            begun |= type.SequenceEqual("IDAT"u8);
            if (begun && frames == 1) break;
            clear |= !begun && type.SequenceEqual("tRNS"u8);
            if (!begun && type.SequenceEqual("acTL"u8) && length == 8) frames = (int)Math.Clamp(BinaryPrimitives.ReadUInt32BigEndian(body), 1, int.MaxValue);
            // How long the frame is shown, as a part of a second. No number below means hundredths.
            if (type.SequenceEqual("fcTL"u8) && length == 26 && BinaryPrimitives.ReadUInt16BigEndian(body[22..]) is var parts)
                time += Step.Shown(BinaryPrimitives.ReadUInt16BigEndian(body[20..]) * 1000 / (parts == 0 ? 100 : parts));
            at += 12 + (int)length;
        }
        return (frames, time, clear);
    }

    private static bool MayBeClear(ReadOnlySpan<byte> file) =>
        WebP.Find(file, "VP8X"u8) is { IsEmpty: false } extended ? (extended[0] & WebP.HasAlpha) != 0 : WebP.Find(file, "VP8L"u8) is { Length: >= 5 } lossless && (lossless[4] & 0x10) != 0;
}
