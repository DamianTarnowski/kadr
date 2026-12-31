namespace Kadr;

/// <summary>Why a file was turned away.</summary>
public enum PhotoRejection
{
    /// <summary>No bytes.</summary>
    Empty,

    /// <summary>More bytes than <see cref="PhotoLimits.MaxBytes"/>.</summary>
    TooManyBytes,

    /// <summary>Not a picture, or none that Kadr knows.</summary>
    UnknownFormat,

    /// <summary>
    /// A picture in a format that Kadr recognises but does not read: HEIC, JPEG XL or BigTIFF, or a rare kind of AVIF or TIFF. The message names it. HEIC is what iPhones take by default, so
    /// it is worth telling people to send a JPEG.
    /// </summary>
    NotSupported,

    /// <summary>A format that Kadr reads but <see cref="PhotoLimits.Formats"/> leaves out, by default TIFF.</summary>
    FormatNotAllowed,

    /// <summary>
    /// Too many pixels, too long a side or, when <see cref="PhotoRequest.KeepAnimation"/> is asked for, too many frames. Also a page of a TIFF for which
    /// <see cref="PhotoLimits.MaxTotalPagePixels"/> leaves no room after those read before it in the same call.
    /// </summary>
    TooLarge,

    /// <summary>The right signature, but the contents cannot be read in full.</summary>
    Damaged,

    /// <summary>The requested crop reaches outside this photo.</summary>
    CropOutside,

    /// <summary>The result would take more than <see cref="PhotoRequest.MaxOutputBytes"/>.</summary>
    OutputTooLarge,

    /// <summary>The file has no page with the number in <see cref="PhotoRequest.PageIndex"/>.</summary>
    NoSuchPage,
}

/// <summary>
/// A finished photo, <see cref="Done"/>, or the reason there is none, <see cref="Rejected"/>. There is no third kind. A bad file is an ordinary outcome
/// here, not an exception.
/// </summary>
public abstract class PhotoResult
{
    private PhotoResult() { }

    /// <summary>The finished photo.</summary>
    public sealed class Done : PhotoResult
    {
        internal Done(byte[] bytes, PhotoOutput output, int? quality, int width, int height, Look look, PhotoHeader source, PhotoSheet? sheet = null, int frames = 1) =>
            (Bytes, Output, Quality, Width, Height, AverageColor, Fingerprint, Source, Sheet, Frames) = (bytes, output, quality, width, height, look.Colour, look.Fingerprint(), source, sheet, frames);

        /// <summary>The encoded file, without metadata.</summary>
        public byte[] Bytes { get; }

        /// <summary>Its format.</summary>
        public PhotoOutput Output { get; }

        /// <summary>The quality it was saved with, lower than the one asked for when <see cref="PhotoRequest.MaxOutputBytes"/> required it; null for a lossless file and for one that <see cref="PhotoRequest.KeepEncoded"/> kept.</summary>
        public int? Quality { get; }

        /// <summary>Width in pixels.</summary>
        public int Width { get; }

        /// <summary>Height in pixels.</summary>
        public int Height { get; }

        /// <summary>
        /// The average colour, to fill the place of the photo while it loads. Transparent pixels count as far as they are seen; when there is nothing to see it is white.
        /// </summary>
        public PhotoColor AverageColor { get; }

        /// <summary>By which to find the same photo again among others, or null when the picture is all of one colour.</summary>
        public PhotoFingerprint? Fingerprint { get; }

        /// <summary>
        /// How many frames the file has: 1 for a picture, more for the animation that <see cref="PhotoRequest.KeepAnimation"/> asks for. There may be fewer than in the original, because
        /// one that repeats the frame before it only makes that last longer.
        /// </summary>
        public int Frames { get; }

        /// <summary>What came in. Of a file with several pages it is the one that was asked for.</summary>
        public PhotoHeader Source { get; }

        /// <summary>The sheet of paper that was straightened, found by itself or given in <see cref="PhotoDocument.Sheet"/>; null when the whole photo was kept.</summary>
        public PhotoSheet? Sheet { get; }

        /// <summary>How far <see cref="PhotoDocument.Upright"/> turned the page so that its text is upright: 0, 90, 180 or 270 degrees clockwise, counted from the photo as people see it.</summary>
        public int Turned { get; internal set; }

        /// <summary>Content type to store and serve the file with.</summary>
        public string ContentType => Output switch
        {
            PhotoOutput.Jpeg => "image/jpeg",
            PhotoOutput.Png => "image/png",
            PhotoOutput.Avif => "image/avif",
            _ => "image/webp",
        };

        /// <summary>What to end the name of the file with: .webp, .jpg, .png or .avif.</summary>
        public string FileExtension => Output switch
        {
            PhotoOutput.Jpeg => ".jpg",
            PhotoOutput.Png => ".png",
            PhotoOutput.Avif => ".avif",
            _ => ".webp",
        };

        /// <summary>Format and size, for the log.</summary>
        public override string ToString() => $"{Output} {Width}×{Height}, {(Frames > 1 ? $"{Frames} frames, " : "")}{Bytes.Length} bytes";
    }

    /// <summary>The file was turned away.</summary>
    public sealed class Rejected : PhotoResult
    {
        internal Rejected(PhotoRejection reason, string message) => (Reason, Message) = (reason, message);

        /// <summary>Why, for the program.</summary>
        public PhotoRejection Reason { get; }

        /// <summary>Why, for the log.</summary>
        public string Message { get; }

        /// <summary>What came in, for example to tell people how large their photo is; null when the file was turned away before that was known.</summary>
        public PhotoHeader? Source { get; private init; }

        internal Rejected From(PhotoHeader source) => Source is null && source.Width > 0 ? new(Reason, Message) { Source = source } : this;

        /// <summary>The reason and the message, for the log.</summary>
        public override string ToString() => $"{Reason}: {Message}";
    }
}
