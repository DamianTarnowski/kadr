using System.Runtime.CompilerServices;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// A picture to lay over the result, such as a logo. It is decoded once, here, so one overlay is best kept and used for all photos; threads can share it.
/// </summary>
public sealed class PhotoOverlay
{
    private readonly Pixels _picture;

    /// <summary>Reads the picture: any format that <see cref="PhotoLimits"/> lets in by default, usually a PNG or a lossless WebP with transparency.</summary>
    /// <exception cref="ArgumentException">The picture cannot be read. It comes from the application and not from its users, so that is a mistake and not a result.</exception>
    public PhotoOverlay(ReadOnlySpan<byte> file)
    {
        // Upright and in sRGB, as every result is.
        _picture = Photo.Process(file, new() { Output = PhotoOutput.Png }) switch
        {
            PhotoResult.Done done => Png.Decode(done.Bytes)!,
            var no => throw new ArgumentException($"The overlay cannot be used: {((PhotoResult.Rejected)no).Message}", nameof(file)),
        };
    }

    /// <summary>The longer side of the overlay as a share of the shorter side of the result, above 0 and up to 1. An overlay is never enlarged, so its picture has to be large enough.</summary>
    public double Size { get; init; } = 0.25;

    /// <summary>Where it lies: 0, 0 is the upper left corner, 0.5, 0.5 the middle and 1, 1 the lower right corner.</summary>
    public PhotoPoint Place { get; init; } = new(1, 1);

    /// <summary>Space between the overlay and the edges of the result, as a share of its shorter side, from 0 up to 0.5.</summary>
    public double Margin { get; init; } = 0.03;

    /// <summary>How much the overlay covers, above 0 and up to 1. What is transparent in its picture stays so.</summary>
    public double Opacity { get; init; } = 1;

    internal void Validate()
    {
        // Written so that something that is not a number fails as well.
        if (!(Size is > 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(Size), Size, "The size must lie above 0 and up to 1.");
        if (!(Margin is >= 0 and <= 0.5)) throw new ArgumentOutOfRangeException(nameof(Margin), Margin, "The margin must lie between 0 and 0.5.");
        if (!(Opacity is > 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(Opacity), Opacity, "The opacity must lie above 0 and up to 1.");
        if (Place is not { X: >= 0 and <= 1, Y: >= 0 and <= 1 }) throw new ArgumentOutOfRangeException(nameof(Place), Place, "The place must lie between 0, 0 and 1, 1.");
    }

    /// <summary>The overlay as large as a result of this size needs it.</summary>
    internal Fitted For(int width, int height, CancellationToken ct)
    {
        double side = Math.Min(width, height);
        var scale = Math.Min(1, Size * side / Math.Max(_picture.Width, _picture.Height));
        var (across, down) = (Math.Max(1, (int)Math.Round(_picture.Width * scale)), Math.Max(1, (int)Math.Round(_picture.Height * scale)));
        var small = Resizer.Resize(_picture, new(0, 0, _picture.Width, _picture.Height), _picture.Width, _picture.Height, across, down, ct);
        return new(small, Start(width, across, Place.X), Start(height, down, Place.Y), (int)Math.Round(Opacity * 256));

        int Start(int all, int own, double place)
        {
            // Margins that leave no room for the overlay give way evenly.
            var margin = Math.Min(Margin * side, (all - own) / 2d);
            return (int)Math.Round(margin + place * (all - own - 2 * margin));
        }
    }

    /// <summary>An overlay with its place in one result.</summary>
    internal sealed class Fitted(Pixels picture, int left, int top, int opacity)
    {
        public void Cover(Pixels result)
        {
            for (var y = top; y < top + picture.Height; y++) Cover(result.Rgba.AsSpan(y * result.Width * 4, result.Width * 4), y);
        }

        /// <summary>Covers what lies in this row of the result.</summary>
        [MethodImpl(Lanes.Hot)]
        public void Cover(Span<byte> row, int y)
        {
            if (y < top || y >= top + picture.Height) return;
            var over = picture.Rgba.AsSpan((y - top) * picture.Width * 4, picture.Width * 4);
            row = row.Slice(left * 4, over.Length);
            for (var x = 0; x + 3 < over.Length; x += 4)
            {
                var alpha = over[x + 3] * opacity + 128 >> 8;
                if (alpha == 0) continue;
                // How much of the pixel each of the two makes, in parts of 255 × 255.
                var (own, below) = (alpha * 255, row[x + 3] * (255 - alpha));
                var all = own + below;
                for (var c = 0; c < 3; c++) row[x + c] = (byte)((over[x + c] * own + row[x + c] * below + all / 2) / all);
                row[x + 3] = (byte)((all + 127) / 255);
            }
        }
    }
}
