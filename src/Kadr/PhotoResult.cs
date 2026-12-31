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
    /// A picture in a format that Kadr recognises but does not read: HEIC, JPEG XL or TIFF, or a rare kind of AVIF. The message names it. HEIC is what iPhones take by default, so
    /// it is worth telling people to send a JPEG.
    /// </summary>
    NotSupported,

    /// <summary>A known format that <see cref="PhotoLimits.Formats"/> leaves out.</summary>
    FormatNotAllowed,

    /// <summary>Too many pixels, too long a side or, when <see cref="PhotoRequest.KeepAnimation"/> is asked for, too many frames.</summary>
    TooLarge,

    /// <summary>The right signature, but the contents cannot be read in full.</summary>
    Damaged,

    /// <summary>The requested crop reaches outside this photo.</summary>
    CropOutside,

    /// <summary>The result would take more than <see cref="PhotoRequest.MaxOutputBytes"/>.</summary>
    OutputTooLarge,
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
        internal Done(byte[] bytes, PhotoOutput output, int? quality, int width, int height, PhotoHeader source, PhotoPage? page = null, int frames = 1) =>
            (Bytes, Output, Quality, Width, Height, Source, Page, Frames) = (bytes, output, quality, width, height, source, page, frames);

        /// <summary>The encoded file, without metadata.</summary>
        public byte[] Bytes { get; }

        /// <summary>Its format.</summary>
        public PhotoOutput Output { get; }

        /// <summary>The quality it was saved with, lower than the one asked for when <see cref="PhotoRequest.MaxOutputBytes"/> required it; null for a lossless file.</summary>
        public int? Quality { get; }

        /// <summary>Width in pixels.</summary>
        public int Width { get; }

        /// <summary>Height in pixels.</summary>
        public int Height { get; }

        /// <summary>
        /// How many frames the file has: 1 for a picture, more for the animation that <see cref="PhotoRequest.KeepAnimation"/> asks for. There may be fewer than in the original, because
        /// one that repeats the frame before it only makes that last longer.
        /// </summary>
        public int Frames { get; }

        /// <summary>What came in.</summary>
        public PhotoHeader Source { get; }

        /// <summary>The sheet of paper that was straightened, found by itself or given in <see cref="PhotoDocument.Page"/>; null when the whole photo was kept.</summary>
        public PhotoPage? Page { get; }

        /// <summary>Content type to store and serve the file with.</summary>
        public string ContentType => Output switch
        {
            PhotoOutput.Jpeg => "image/jpeg",
            PhotoOutput.Png => "image/png",
            _ => "image/webp",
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

        /// <summary>The reason and the message, for the log.</summary>
        public override string ToString() => $"{Reason}: {Message}";
    }
}
