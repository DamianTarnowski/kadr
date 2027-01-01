namespace Kadr;

/// <summary>Why a file was turned away: the first reason that was found. Where there are several, it may be another one for a stream, which is looked at while it is read.</summary>
public enum PhotoRejection
{
    /// <summary>No bytes, also from a stream that stands at its end.</summary>
    Empty = 0,

    /// <summary>More bytes than <see cref="PhotoLimits.MaxBytes"/>.</summary>
    TooManyBytes = 1,

    /// <summary>Not a picture, or none that Kadr knows.</summary>
    UnknownFormat = 2,

    /// <summary>
    /// A picture in a format that Kadr recognises but does not read: HEIC, JPEG XL or BigTIFF, or a rare kind of AVIF, TIFF or JPEG. The message names it. HEIC is what iPhones take by default, so
    /// it is worth telling people to send a JPEG.
    /// </summary>
    NotSupported = 3,

    /// <summary>A format that Kadr reads but <see cref="PhotoLimits.Formats"/> leaves out, by default TIFF.</summary>
    FormatNotAllowed = 4,

    /// <summary>
    /// The photo has more pixels or a longer side than <see cref="PhotoLimits"/> let in or, when <see cref="PhotoRequest.KeepAnimation"/> is asked for, more frames or more pixels in
    /// all of them.
    /// </summary>
    TooLarge = 5,

    /// <summary>The right signature, but the contents cannot be read in full.</summary>
    Damaged = 6,

    /// <summary>The requested crop reaches outside this photo.</summary>
    CropOutside = 7,

    /// <summary>
    /// The photo is fine, but what was asked for is too large: more bytes than <see cref="PhotoRequest.MaxOutputBytes"/>, more than the format of the result can hold,
    /// as 16,384 pixels to a side are for a lossy WebP, or a <see cref="PhotoFit.Pad"/> larger than <see cref="PhotoLimits"/> let a photo be.
    /// </summary>
    OutputTooLarge = 8,

    /// <summary>The file has no page with the number in <see cref="PhotoRequest.PageIndex"/>.</summary>
    NoSuchPage = 9,

    /// <summary>Those pages of a TIFF that the call read before this one leave no room for it in <see cref="PhotoLimits.MaxTotalPagePixels"/>. Ask for it in another call.</summary>
    TooManyPages = 10,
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

        /// <summary>The encoded file, without metadata. The array is the caller's own: no other result has it, and the library does not use it again.</summary>
        public byte[] Bytes { get; }

        /// <summary>Its format. For <see cref="PhotoOutput.Auto"/> it is the one that was chosen.</summary>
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

        /// <summary>
        /// By which to find the same photo again among others, or null when there is hardly anything in the picture, as when it is all of one colour. It is that of the result,
        /// so compare only photos that were cropped and framed in the same way, best not at all. Their size does not matter.
        /// </summary>
        public PhotoFingerprint? Fingerprint { get; }

        /// <summary>
        /// How many frames the file has: 1 for a picture, more for the animation that <see cref="PhotoRequest.KeepAnimation"/> asks for. There may be fewer than in the original, because
        /// one that repeats the frame before it only makes that last longer.
        /// </summary>
        public int Frames { get; }

        /// <summary>Format and size of what came in, the size as people see it, like that of <see cref="PhotoInfo"/>. Of a file with several pages it is the one that was asked for.</summary>
        public PhotoHeader Source { get; internal set; }

        /// <summary>The sheet of paper that was straightened, found by itself or given in <see cref="PhotoDocument.Sheet"/>; null when the whole photo was kept.</summary>
        public PhotoSheet? Sheet { get; }

        /// <summary>How far <see cref="PhotoDocument.Upright"/> turned the page so that its text is upright: 0, 90, 180 or 270 degrees clockwise, counted from the photo as people see it.</summary>
        public int DocumentTurn { get; internal set; }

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

        /// <summary>
        /// What came in, for example to tell people how large their photo is, with the size as they see it. Null when the file was turned away before that was known, as by the first
        /// bytes of a stream that do not tell yet which way up it is, and for a page that is not there.
        /// </summary>
        public PhotoHeader? Source { get; private init; }

        internal Rejected From(PhotoHeader source) => Source is null && source.Width > 0 ? new(Reason, Message) { Source = source } : this;

        /// <summary>The reason and the message, for the log.</summary>
        public override string ToString() => $"{Reason}: {Message}";
    }
}
