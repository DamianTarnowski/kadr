using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kadr.Codecs;

namespace Kadr;

/// <summary>Decode, shrink the wanted part, turn the small picture upright, encode. Everything except the codecs is ours.</summary>
internal static class Engine
{
    private const int LossyWebPMaxSide = 16_383;

    [MethodImpl(Lanes.Hot)]
    public static PhotoResult Process(ReadOnlySpan<byte> data, PhotoHeader header, PhotoRequest request, CancellationToken ct)
    {
        var orientation = Exif.Orientation(data, header.Format);
        var (width, height) = orientation >= 5 ? (header.Height, header.Width) : (header.Width, header.Height);
        var crop = request.Crop ?? new(0, 0, width, height);
        if ((long)crop.X + crop.Width > width || (long)crop.Y + crop.Height > height)
            return new PhotoResult.Rejected(PhotoRejection.CropOutside, $"The crop reaches outside the {width}×{height} photo.");
        var (part, targetWidth, targetHeight) = Plan(crop, request, width, height);
        var maxSide = request.Output switch { PhotoOutput.WebP => LossyWebPMaxSide, PhotoOutput.WebPLossless => Vp8LWriter.MaxSide, _ => int.MaxValue };
        if (Math.Max(targetWidth, targetHeight) > maxSide)
            return new PhotoResult.Rejected(PhotoRejection.TooLarge, $"{targetWidth}×{targetHeight} does not fit in {request.Output}, which ends at {maxSide} pixels a side.");

        // Twice the target keeps the detail that the final resize needs.
        var scale = Math.Max(targetWidth / part.Width, targetHeight / part.Height) * 2;
        var colour = Colour.Of(data, header.Format);
        // A decoder that shrinks mixes pixels before their colours can be converted. In a scale as different as a linear one that would show.
        if (colour is { LevelsFromSrgb: > 12 }) scale = 1;
        var stored = Turn.Back(part, orientation, header.Width, header.Height);
        Frame? cut = null;
        var picture = header.Format switch
        {
            PhotoFormat.Jpeg => Jpeg.Decode(data, scale, header.Pixels, ct, colour is { Ink: true }, stored, out cut),
            PhotoFormat.Png => Png.Decode(data, header.Pixels, ct),
            PhotoFormat.WebP => WebP.Decode(data, header.Pixels, ct),
            PhotoFormat.Gif => Gif.Decode(data, header.Pixels, ct),
            PhotoFormat.Bmp => Bmp.Decode(data, header.Pixels, ct),
            _ => null,
        };
        var frame = cut ?? new(0, 0, picture?.Width ?? 0, picture?.Height ?? 0);
        // The decoder must have seen the picture that was checked against the limits, not another one hidden in the same file.
        if (picture is null || Shrunk(header, frame) is not { } shrunk) return new PhotoResult.Rejected(PhotoRejection.Damaged, $"The {header.Format} file is damaged or cut short.");
        ct.ThrowIfCancellationRequested();

        if (colour is { LevelsFromSrgb: > 2 })
        {
            // Mixing pixels in a scale that differs a lot from sRGB would make the small photo lighter or darker than the large one.
            colour.Apply(picture, ct);
            colour = null;
        }

        var (across, down) = orientation >= 5 ? (targetHeight, targetWidth) : (targetWidth, targetHeight);
        picture = Resizer.Resize(picture, stored.Scale(shrunk), header.Width * shrunk, header.Height * shrunk, across, down, ct, frame);
        colour?.Apply(picture, ct); // on fewer pixels than before the resize
        picture = Turn.Upright(picture, orientation);
        if (request.Output == PhotoOutput.Jpeg) picture = Flatten(picture, request.Background);
        else Erase(picture);
        ct.ThrowIfCancellationRequested();

        var file = request.Output switch
        {
            PhotoOutput.Png => Png.Encode(picture, ct: ct),
            PhotoOutput.Jpeg => JpegWriter.Encode(picture, request.Quality, fullChroma: request.Quality >= 90, ct),
            PhotoOutput.WebPLossless => WebP.EncodeLossless(picture, ct),
            _ => WebP.EncodeLossy(picture, request.Quality, ct),
        };
        return file is null
            ? new PhotoResult.Rejected(PhotoRejection.TooLarge, $"{targetWidth}×{targetHeight} cannot be saved as {request.Output}.")
            : new PhotoResult.Done(file, request.Output, targetWidth, targetHeight, header);
    }

    /// <summary>
    /// By how much a decoder has shrunk the photo. It works in eighths and rounds sides up, so 97 pixels become 13 at 1/8, and the sizes alone would put
    /// everything in a slightly wrong place.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static double? Shrunk(PhotoHeader header, Frame picture)
    {
        foreach (var eighths in header.Format == PhotoFormat.Jpeg ? (ReadOnlySpan<int>)[8, 4, 2, 1] : [8])
            if ((header.Width * eighths + 7) / 8 == picture.Width && (header.Height * eighths + 7) / 8 == picture.Height) return eighths / 8d;
        return null;
    }

    /// <summary>Which part of the photo is read and how big the result is. Never larger than the part itself.</summary>
    private static (Area Part, int Width, int Height) Plan(PhotoCrop crop, PhotoRequest request, int photoWidth, int photoHeight)
    {
        if (request.Fit == PhotoFit.Inside)
        {
            var scale = Math.Min(1d, Math.Min((request.Width ?? crop.Width) / (double)crop.Width, (request.Height ?? crop.Height) / (double)crop.Height));
            return (new(crop.X, crop.Y, crop.Width, crop.Height), Side(crop.Width * scale), Side(crop.Height * scale));
        }
        double wantedWidth = request.Width!.Value, wantedHeight = request.Height!.Value;
        var cover = Math.Max(wantedWidth / crop.Width, wantedHeight / crop.Height);
        var (width, height) = (wantedWidth / cover, wantedHeight / cover);
        var shrink = Math.Min(1d, cover);
        var (left, top) = (crop.X + (crop.Width - width) / 2, crop.Y + (crop.Height - height) / 2);
        if (request.Focus is { } focus)
        {
            left = Math.Max(crop.X, Math.Min(focus.X * photoWidth - width / 2, crop.X + crop.Width - width));
            top = Math.Max(crop.Y, Math.Min(focus.Y * photoHeight - height / 2, crop.Y + crop.Height - height));
        }
        return (new(left, top, width, height), Side(width * shrink), Side(height * shrink));

        static int Side(double value) => Math.Max(1, (int)Math.Round(value));
    }

    /// <summary>What was made transparent has usually been removed on purpose, but its colours are still in the file. They do not go into ours.</summary>
    private static void Erase(Pixels picture)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        for (var i = pixels.IndexOfAnyInRange(0u, 0xFFFFFFu); i >= 0 && i < pixels.Length; i++) if (pixels[i] <= 0xFFFFFF) pixels[i] = 0;
    }

    [MethodImpl(Lanes.Hot)]
    private static Pixels Flatten(Pixels picture, PhotoColor background)
    {
        var rgba = picture.Rgba;
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            if (alpha == 255) continue;
            rgba[i] = Mix(rgba[i], background.Red, alpha);
            rgba[i + 1] = Mix(rgba[i + 1], background.Green, alpha);
            rgba[i + 2] = Mix(rgba[i + 2], background.Blue, alpha);
            rgba[i + 3] = 255;
        }
        return picture;

        static byte Mix(int over, int under, int alpha) => (byte)((over * alpha + under * (255 - alpha) + 127) / 255);
    }
}

/// <summary>A rectangle with fractions of a pixel.</summary>
internal readonly record struct Area(double Left, double Top, double Width, double Height)
{
    public Area Scale(double by) => new(Left * by, Top * by, Width * by, Height * by);
}

/// <summary>Where the pixels at hand begin in the whole picture, and how large that is. A decoder may leave out what will not be used.</summary>
internal readonly record struct Frame(int Left, int Top, int Width, int Height);

/// <summary>The eight EXIF orientations.</summary>
internal static class Turn
{
    /// <summary>Where a part of the upright photo lies in the stored one.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Area Back(Area part, int orientation, int storedWidth, int storedHeight)
    {
        var (x, y, w, h) = part;
        var left = orientation switch { 1 or 4 => x, 2 or 3 => storedWidth - x - w, 5 or 6 => y, _ => storedWidth - y - h };
        var top = orientation switch { 1 or 2 => y, 3 or 4 => storedHeight - y - h, 5 or 8 => x, _ => storedHeight - x - w };
        return orientation >= 5 ? new(left, top, h, w) : new(left, top, w, h);
    }

    [MethodImpl(Lanes.Hot)]
    public static Pixels Upright(Pixels stored, int orientation)
    {
        if (orientation == 1) return stored;
        var (width, height) = orientation >= 5 ? (stored.Height, stored.Width) : (stored.Width, stored.Height);
        var result = new byte[stored.Rgba.Length];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var fromX = orientation switch { 4 => x, 2 or 3 => stored.Width - 1 - x, 5 or 6 => y, _ => stored.Width - 1 - y };
                var fromY = orientation switch { 2 => y, 3 or 4 => stored.Height - 1 - y, 5 or 8 => x, _ => stored.Height - 1 - x };
                stored.Rgba.AsSpan((fromY * stored.Width + fromX) * 4, 4).CopyTo(result.AsSpan((y * width + x) * 4));
            }
        return new(width, height, result);
    }
}
