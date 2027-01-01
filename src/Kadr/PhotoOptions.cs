using System.Text.Json.Serialization;

namespace Kadr;

/// <summary>What an uploaded file may be. Checked before any decoder sees it.</summary>
public sealed record PhotoLimits
{
    private const int MostSide = 65_535;

    /// <summary>
    /// The defaults: 30 MB, 64 million pixels, up to 16,384 pixels a side, every format but TIFF, and animations of up to 1000 frames with 250 million pixels in all of them.
    /// Where TIFF is let in, a call reads pages with up to 1000 million pixels in all.
    /// </summary>
    public static PhotoLimits Default { get; } = new();

    /// <summary>Largest accepted file, by default 30 × 1024 × 1024 bytes.</summary>
    public int MaxBytes { get; init; } = 30 * 1024 * 1024;

    /// <summary>Longest accepted side, at most 65,535.</summary>
    public int MaxSide { get; init; } = 16_384;

    /// <summary>
    /// Most accepted pixels, at most about 536 million. A picture takes 4 bytes a pixel, so about 256 MB at the default, a GIF 380 and an AVIF 520, or 880 with
    /// 4:4:4 colours and transparency. A JPEG is read row by row and takes far less, but a progressive one inside a TIFF up to 820. Saving a result as large as the original may take up to seven times that of
    /// the picture in a lossless format or with transparency. Lower the limit where many photos are processed at once.
    /// </summary>
    public long MaxPixels { get; init; } = 64_000_000;

    /// <summary>Most frames of an animation that is kept with <see cref="PhotoRequest.KeepAnimation"/>. Without that only the first frame is used, and there may be any number.</summary>
    public int MaxFrames { get; init; } = 1000;

    /// <summary>
    /// Most pixels in all frames of an animation that is kept, each frame counted as large as the whole picture, however little of it changes. The work grows with this number,
    /// and a file of a few kilobytes can ask for a lot of it. The frames of a result may not have more either.
    /// </summary>
    public long MaxAnimationPixels { get; init; } = 250_000_000;

    /// <summary>
    /// Most pixels in all pages of a TIFF that one call reads, each page counted once however many results are made of it. A file of a few kilobytes can have thousands of
    /// pages as large as <see cref="MaxPixels"/> lets each of them be. Pages are read in the order in which they are first asked for. One that no longer fits is refused with
    /// <see cref="PhotoRejection.TooManyPages"/>, the others are not affected, and it can be asked for in another call, unless it is larger than all of them together may be. The default is enough for 114 pages of A4 at 300 dpi,
    /// or 28 at 600.
    /// </summary>
    public long MaxTotalPagePixels { get; init; } = 1_000_000_000;

    // Written out, so that a new format is let in only by a decision, which the changelog then tells.
    /// <summary>
    /// Accepted formats: by default those that browsers show. TIFF is read as well, but only where an application asks for it, because few of them expect scans
    /// and faxes: <c>PhotoLimits.Default.Accepting(PhotoFormats.Tiff)</c>.
    /// </summary>
    public PhotoFormats Formats { get; init; } = PhotoFormats.Jpeg | PhotoFormats.Png | PhotoFormats.WebP | PhotoFormats.Gif | PhotoFormats.Bmp | PhotoFormats.Avif;

    /// <summary>The same limits with more formats accepted.</summary>
    public PhotoLimits Accepting(PhotoFormats formats) => this with { Formats = Formats | formats };

    internal bool Accepts(PhotoFormat format) => ((int)Formats >> (int)format & 1) != 0;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxSide);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxSide, MostSide);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPixels);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxPixels, Array.MaxLength / 4, nameof(MaxPixels)); // one array holds the whole picture
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxFrames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxAnimationPixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTotalPagePixels);
        if ((int)Formats is < 0 or >= (int)PhotoFormats.Tiff * 2) throw new ArgumentOutOfRangeException(nameof(Formats), Formats, "There is no such format.");
    }
}

/// <summary>Format of the saved photo.</summary>
public enum PhotoOutput
{
    /// <summary>Lossy WebP, the smallest for photos. At most 16,383 pixels a side, one less than <see cref="PhotoLimits.MaxSide"/> lets in by default.</summary>
    WebP = 0,

    /// <summary>JPEG, without transparency.</summary>
    Jpeg = 1,

    /// <summary>PNG, lossless.</summary>
    Png = 2,

    /// <summary>Lossless WebP, usually smaller than PNG. The choice for screenshots, drawings and scanned text. Slow for a large photo, so ask for a smaller size as well.</summary>
    WebPLossless = 3,

    /// <summary>
    /// WebP of the kind that suits the picture: lossless for a screenshot, a drawing or text, where it takes no more than a quarter more room than the lossy one or
    /// where that would have to lose quality to keep to <see cref="PhotoRequest.MaxOutputBytes"/>, and lossy for everything else. The result tells which it was.
    /// At most 16,383 pixels a side, as for <see cref="WebP"/>.
    /// </summary>
    Auto = 4,

    /// <summary>
    /// AVIF: at the same <see cref="PhotoRequest.Quality"/> it looks like the lossy <see cref="WebP"/> and is about a fifth smaller, but takes some ten times as
    /// long to write: 4 to 6 seconds for a photo of 12 megapixels on a laptop, and two to three times as long for a full page of small text or for noise. For pictures that are read
    /// often. With files from strangers ask for a smaller size, and give a token that is cancelled after some time. A screenshot full of text is smaller, and exact, as <see cref="WebPLossless"/>.
    /// Transparency is kept to within a few of its 255 steps. At most 32,768 pixels a side.
    /// </summary>
    Avif = 5,
}

/// <summary>How the photo meets the requested size. None of the ways enlarges it.</summary>
public enum PhotoFit
{
    /// <summary>The whole photo, inside the requested size.</summary>
    Inside = 0,

    /// <summary>The requested proportions, with the rest cut off. The middle of the photo is kept, or what <see cref="PhotoRequest.Focus"/> points at.</summary>
    Cover = 1,

    /// <summary>
    /// The whole photo in the middle of a frame that has exactly the requested size, so that photos of different shapes line up. Its colour is
    /// <see cref="PhotoRequest.Background"/>. The frame may be larger than the photo, but not than <see cref="PhotoLimits"/> lets a photo be.
    /// </summary>
    Pad = 2,

    /// <summary>
    /// As <see cref="Cover"/>, with the part kept in which the subject seems to be: people and their faces, animals, things. A small neural network inside this
    /// library looks for it. It can be wrong, so <see cref="Cover"/> with a <see cref="PhotoRequest.Focus"/> is better where somebody can point at the subject.
    /// </summary>
    Smart = 3,
}

/// <summary>Part of the photo to keep, in pixels of the photo as people see it (after EXIF orientation).</summary>
public readonly record struct PhotoCrop(int X, int Y, int Width, int Height);

/// <summary>A place in the photo as people see it (after EXIF orientation), from 0, 0 in the upper left corner to 1, 1 in the lower right one.</summary>
public readonly record struct PhotoPoint(double X, double Y);

/// <summary>A colour in sRGB.</summary>
public readonly record struct PhotoColor(byte Red, byte Green, byte Blue)
{
    /// <summary>White.</summary>
    public static PhotoColor White { get; } = new(255, 255, 255);

    /// <summary>As CSS writes it, for example <c>#ff8000</c>.</summary>
    public override string ToString() => $"#{Red:x2}{Green:x2}{Blue:x2}";
}

/// <summary>
/// The corners of a sheet of paper, as places in the photo as people see it (after EXIF orientation). They are named by where they lie in the photo, so when the
/// sheet lies on its side or upside down, so does the text on it. A corner may lie outside of the photo, by up to half of its size, when the sheet does.
/// </summary>
public readonly record struct PhotoSheet(PhotoPoint TopLeft, PhotoPoint TopRight, PhotoPoint BottomRight, PhotoPoint BottomLeft)
{
    private const double Beyond = 0.5;

    internal bool Sensible
    {
        get
        {
            // Going round, every corner turns the same way, and none is so flat that the sheet would be seen from its edge.
            ReadOnlySpan<PhotoPoint> all = [TopLeft, TopRight, BottomRight, BottomLeft, TopLeft, TopRight];
            foreach (var corner in all) if (corner is not { X: >= -Beyond and <= 1 + Beyond, Y: >= -Beyond and <= 1 + Beyond }) return false;
            for (var i = 0; i < 4; i++)
                if ((all[i + 1].X - all[i].X) * (all[i + 2].Y - all[i + 1].Y) - (all[i + 1].Y - all[i].Y) * (all[i + 2].X - all[i + 1].X) < 1e-4) return false;
            return true;
        }
    }
}

/// <summary>
/// How to treat a photo of a paper document: an invoice, a receipt, a letter. The sheet is found and laid flat, as if it had been scanned, its paper becomes white
/// and its letters crisp. What <see cref="PhotoRequest"/> says about sizes and fitting then applies to the sheet.
/// </summary>
public sealed record PhotoDocument
{
    /// <summary>
    /// Where the sheet lies, for example where a person has moved the corners; null finds it. Corners that do not go round a sheet in this order, or lie far outside the photo,
    /// are an <see cref="ArgumentException"/>, so catch it when they come from outside.
    /// </summary>
    public PhotoSheet? Sheet { get; init; }

    /// <summary>
    /// Whether to cut out the sheet and lay it flat. When none is seen clearly, when it fills the whole photo, and when there are several, the photo keeps its shape.
    /// <see cref="PhotoResult.Done.Sheet"/> tells which it was. A bent or crumpled sheet stays bent.
    /// </summary>
    public bool Straighten { get; init; } = true;

    /// <summary>
    /// Whether to take away shadows and the colour of the light, so that paper is white. Coloured ink, stamps and photos on the page stay in colour. Coloured paper becomes white as
    /// well. A picture that does not look like paper is left as it is.
    /// </summary>
    public bool EvenLight { get; init; } = true;

    /// <summary>
    /// Whether to turn the page by quarters until its text is upright, also when no sheet was straightened. It works for print in Latin, Cyrillic and Greek letters. When it is not
    /// clear which way up the text is, as in a blurred photo or without print, the page stays as it was. <see cref="PhotoResult.Done.DocumentTurn"/> tells what was done.
    /// </summary>
    public bool Upright { get; init; }

    /// <summary>Whether to make letters crisper.</summary>
    public bool Sharpen { get; init; } = true;

    internal void Validate()
    {
        if (Sheet is not { } sheet) return;
        if (!Straighten) throw new ArgumentException("Sheet says where the sheet to straighten lies, so it makes no sense without Straighten.");
        if (!sheet.Sensible) throw new ArgumentException("The corners of Sheet must lie in the photo or near it and go round a sheet: upper left, upper right, lower right, lower left.");
    }
}

/// <summary>What to make of the photo. EXIF orientation is always applied, and metadata and colours hidden under full transparency are always removed.</summary>
public sealed record PhotoRequest
{
    /// <summary>Largest width of the result; null keeps it free.</summary>
    public int? Width { get; init; }

    /// <summary>Largest height of the result; null keeps it free.</summary>
    public int? Height { get; init; }

    /// <summary>
    /// Which page of a TIFF to take, counted from 0; <see cref="PhotoInfo.Pages"/> tells how many there are. Everything else has one page. For a page that is not there the
    /// answer is <see cref="PhotoRejection.NoSuchPage"/>.
    /// </summary>
    public int PageIndex { get; init; }

    /// <summary>How the photo meets <see cref="Width"/> and <see cref="Height"/>.</summary>
    public PhotoFit Fit { get; init; } = PhotoFit.Inside;

    /// <summary>Part to keep, applied before resizing; null keeps everything. One that reaches outside of the photo is answered with <see cref="PhotoRejection.CropOutside"/>.</summary>
    public PhotoCrop? Crop { get; init; }

    /// <summary>
    /// What <see cref="PhotoFit.Cover"/> brings as near the middle of the result as the edges allow, for example a face; null is the middle of what
    /// <see cref="Crop"/> keeps. The place is counted in the whole photo, whatever is cropped. The other ways to fit do not use it.
    /// </summary>
    public PhotoPoint? Focus { get; init; }

    /// <summary>
    /// Treats the photo as one of a paper document; null leaves it a photo. <see cref="Crop"/> comes first, and the sheet is looked for in what it keeps. A JPEG then keeps
    /// colour at full resolution at any quality, and transparent areas become <see cref="Background"/> or white.
    /// </summary>
    public PhotoDocument? Document { get; init; }

    /// <summary>
    /// Whether an animated GIF or WebP stays animated; otherwise the result is its first frame. <see cref="Output"/> must be one of the kinds of WebP then, and there can be no
    /// <see cref="Document"/>. A picture that does not move, and an animated PNG or AVIF, give an ordinary result. <see cref="PhotoResult.Done.Frames"/> tells which it was.
    /// Every frame is treated alike: <see cref="Overlay"/> lies on all of them, <see cref="PhotoFit.Smart"/> looks at the first one, and <see cref="MaxOutputBytes"/> is
    /// for the whole file, with one quality for all frames. For that the animation has to be made again for every try.
    /// </summary>
    public bool KeepAnimation { get; init; }

    /// <summary>A picture to lay over the result, such as a logo; null for none. Everything else here can be kept as JSON, but this is left out of it.</summary>
    [JsonIgnore]
    public PhotoOverlay? Overlay { get; init; }

    /// <summary>Output format.</summary>
    public PhotoOutput Output { get; init; } = PhotoOutput.WebP;

    /// <summary>Quality from 1 to 100 for WebP, AVIF and JPEG, which alone keeps colour at full resolution, from 90 up. Any value in that range gives the same lossless file.</summary>
    public int Quality { get; init; } = 80;

    /// <summary>
    /// Leaves the picture as it is compressed in the file, so that it loses nothing, when nothing about it has to change: it is no larger than asked for, in the format of
    /// <see cref="Output"/>, upright, in sRGB, and within <see cref="MaxOutputBytes"/>. All else in the file is left out, such as the place where the photo was taken. It is still read
    /// in full first, and any other photo is saved anew at <see cref="Quality"/>. <see cref="PhotoResult.Done.Quality"/> is null when the picture was kept.
    /// An AVIF is always saved anew. The palette and the tables that its compression needs stay whole, also what the picture does not use of them. Frames of an animation are always compressed anew.
    /// </summary>
    public bool KeepEncoded { get; init; }

    /// <summary>
    /// Most bytes the result may take; null for no limit. A WebP, JPEG or AVIF that is larger is saved again at a lower quality, but no lower than
    /// <see cref="MinQuality"/>, until it fits, usually two to four times.
    /// The size in pixels stays. When it cannot be done, and for a lossless file that is too large, the answer is <see cref="PhotoRejection.OutputTooLarge"/>.
    /// </summary>
    public int? MaxOutputBytes { get; init; }

    /// <summary>The lowest quality that <see cref="MaxOutputBytes"/> may lead to; null is half of <see cref="Quality"/>.</summary>
    public int? MinQuality { get; init; }

    /// <summary>Colour under the transparent areas of the photo and around it in <see cref="PhotoFit.Pad"/>. Null leaves both transparent, and white in a JPEG.</summary>
    public PhotoColor? Background { get; init; }

    internal void Validate()
    {
        if (Width is { } width) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width, nameof(Width));
        if (Height is { } height) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height, nameof(Height));
        ArgumentOutOfRangeException.ThrowIfNegative(PageIndex);
        if (Fit is < PhotoFit.Inside or > PhotoFit.Smart) throw new ArgumentOutOfRangeException(nameof(Fit), Fit, "There is no such way to fit.");
        if (Output is < PhotoOutput.WebP or > PhotoOutput.Avif) throw new ArgumentOutOfRangeException(nameof(Output), Output, "There is no such output.");
        ArgumentOutOfRangeException.ThrowIfLessThan(Quality, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Quality, 100);
        if (MinQuality is { } lowest && (lowest < 1 || lowest > Quality)) throw new ArgumentOutOfRangeException(nameof(MinQuality), lowest, "MinQuality must lie between 1 and Quality.");
        if (MaxOutputBytes is { } most) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(most, nameof(MaxOutputBytes));
        if (Fit != PhotoFit.Inside && (Width is null || Height is null))
            throw new ArgumentException($"{Fit} needs both Width and Height.");
        if (Crop is { Width: <= 0 } or { Height: <= 0 }) throw new ArgumentException("Crop must have a positive size.");
        if (Focus is { } focus && !(focus is { X: >= 0 and <= 1, Y: >= 0 and <= 1 }))
            throw new ArgumentOutOfRangeException(nameof(Focus), focus, "The place must lie between 0, 0 and 1, 1.");
        if (KeepAnimation && Output is PhotoOutput.Jpeg or PhotoOutput.Png or PhotoOutput.Avif) throw new ArgumentException($"KeepAnimation needs WebP, WebPLossless or Auto as the output. {Output} cannot move.");
        if (KeepAnimation && Document is not null) throw new ArgumentException("KeepAnimation makes no sense together with Document.");
        Document?.Validate();
        Overlay?.Validate();
    }
}
