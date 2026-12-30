using System.Collections.Frozen;

namespace Kadr;

/// <summary>What an uploaded file may be. Checked before any decoder sees it.</summary>
public sealed record PhotoLimits
{
    private const int MostSide = 65_535;

    // Written out, so that a format added one day is not let in by programs that never heard of it.
    private static readonly FrozenSet<PhotoFormat> All = [PhotoFormat.Jpeg, PhotoFormat.Png, PhotoFormat.WebP, PhotoFormat.Gif, PhotoFormat.Bmp];

    /// <summary>The defaults: 30 MB, 64 million pixels, up to 16,384 pixels a side, all five formats.</summary>
    public static PhotoLimits Default { get; } = new();

    /// <summary>Largest accepted file.</summary>
    public int MaxBytes { get; init; } = 30 * 1024 * 1024;

    /// <summary>Longest accepted side, at most 65,535.</summary>
    public int MaxSide { get; init; } = 16_384;

    /// <summary>
    /// Most accepted pixels, at most about 536 million. The picture takes 4 bytes a pixel, so about 256 MB at the default. A progressive JPEG or a GIF of that
    /// size takes up to two and a half times as much to read, and saving a result as large as the original two to four times as much, or up to eight times
    /// for a transparent WebP and for a grey or smooth photo as a lossless WebP. Lower the limit where many photos are processed at once.
    /// </summary>
    public long MaxPixels { get; init; } = 64_000_000;

    /// <summary>Accepted formats.</summary>
    public IReadOnlySet<PhotoFormat> Formats { get; init; } = All;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxSide);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxSide, MostSide);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPixels);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxPixels, Array.MaxLength / 4, nameof(MaxPixels)); // one array holds the whole picture
        ArgumentNullException.ThrowIfNull(Formats);
    }
}

/// <summary>Format of the saved photo.</summary>
public enum PhotoOutput
{
    /// <summary>Lossy WebP, the smallest for photos. At most 16,383 pixels a side, one less than <see cref="PhotoLimits.MaxSide"/> lets in by default.</summary>
    WebP,

    /// <summary>JPEG, without transparency.</summary>
    Jpeg,

    /// <summary>PNG, lossless.</summary>
    Png,

    /// <summary>Lossless WebP, usually smaller than PNG. The choice for screenshots, drawings and scanned text. Slow for a large photo, so ask for a smaller size as well.</summary>
    WebPLossless,
}

/// <summary>How the photo meets the requested size. Neither way enlarges it.</summary>
public enum PhotoFit
{
    /// <summary>The whole photo, inside the requested size.</summary>
    Inside,

    /// <summary>The requested proportions, with the rest cut off. The middle of the photo is kept, or what <see cref="PhotoRequest.Focus"/> points at.</summary>
    Cover,
}

/// <summary>Part of the photo to keep, in pixels of the photo as people see it (after EXIF orientation).</summary>
public readonly record struct PhotoCrop(int X, int Y, int Width, int Height);

/// <summary>A place in the photo as people see it (after EXIF orientation), from 0, 0 in the upper left corner to 1, 1 in the lower right one.</summary>
public readonly record struct PhotoPoint(double X, double Y);

/// <summary>Colour placed under transparent areas when the output has no transparency.</summary>
public readonly record struct PhotoColor(byte Red, byte Green, byte Blue)
{
    /// <summary>White.</summary>
    public static PhotoColor White { get; } = new(255, 255, 255);
}

/// <summary>What to make of the photo. EXIF orientation is always applied, and metadata and colours hidden under full transparency are always removed.</summary>
public sealed record PhotoRequest
{
    /// <summary>Largest width of the result; null keeps it free.</summary>
    public int? Width { get; init; }

    /// <summary>Largest height of the result; null keeps it free.</summary>
    public int? Height { get; init; }

    /// <summary>How the photo meets <see cref="Width"/> and <see cref="Height"/>.</summary>
    public PhotoFit Fit { get; init; } = PhotoFit.Inside;

    /// <summary>Part to keep, applied before resizing; null keeps everything.</summary>
    public PhotoCrop? Crop { get; init; }

    /// <summary>
    /// What <see cref="PhotoFit.Cover"/> brings as near the middle of the result as the edges allow, for example a face; null is the middle of what
    /// <see cref="Crop"/> keeps. The place is counted in the whole photo, whatever is cropped. <see cref="PhotoFit.Inside"/> cuts nothing off and does not use it.
    /// </summary>
    public PhotoPoint? Focus { get; init; }

    /// <summary>Output format.</summary>
    public PhotoOutput Output { get; init; } = PhotoOutput.WebP;

    /// <summary>Quality from 1 to 100 for WebP and JPEG, which keeps colour at full resolution from 90 up. Any value in that range gives the same lossless file.</summary>
    public int Quality { get; init; } = 80;

    /// <summary>Background for JPEG, which has no transparency.</summary>
    public PhotoColor Background { get; init; } = PhotoColor.White;

    internal void Validate()
    {
        if (Width is { } width) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width, nameof(Width));
        if (Height is { } height) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height, nameof(Height));
        if (!Enum.IsDefined(Fit)) throw new ArgumentOutOfRangeException(nameof(Fit), Fit, "There is no such way to fit.");
        if (!Enum.IsDefined(Output)) throw new ArgumentOutOfRangeException(nameof(Output), Output, "There is no such output.");
        ArgumentOutOfRangeException.ThrowIfLessThan(Quality, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Quality, 100);
        if (Fit == PhotoFit.Cover && (Width is null || Height is null))
            throw new ArgumentException("Cover needs both Width and Height.");
        if (Crop is { } crop && (crop.X < 0 || crop.Y < 0 || crop.Width <= 0 || crop.Height <= 0))
            throw new ArgumentException("Crop must have a positive size and start inside the photo.");
        if (Focus is { } focus && !(focus is { X: >= 0 and <= 1, Y: >= 0 and <= 1 }))
            throw new ArgumentOutOfRangeException(nameof(Focus), focus, "The place must lie between 0, 0 and 1, 1.");
    }
}
