namespace Kadr;

/// <summary>Why a file was turned away.</summary>
public enum PhotoRejection
{
    /// <summary>No bytes.</summary>
    Empty,

    /// <summary>More bytes than <see cref="PhotoLimits.MaxBytes"/>.</summary>
    TooManyBytes,

    /// <summary>Not one of the formats Kadr knows.</summary>
    UnknownFormat,

    /// <summary>A known format that <see cref="PhotoLimits.Formats"/> leaves out.</summary>
    FormatNotAllowed,

    /// <summary>Too many pixels or too long a side.</summary>
    TooLarge,

    /// <summary>The right signature, but the contents cannot be read in full.</summary>
    Damaged,

    /// <summary>The requested crop reaches outside this photo.</summary>
    CropOutside,
}

/// <summary>A finished photo or the reason there is none. A bad file is an ordinary outcome here, not an exception.</summary>
public abstract record PhotoResult
{
    private PhotoResult() { }

    /// <summary>The finished photo.</summary>
    /// <param name="Bytes">The encoded file, without metadata.</param>
    /// <param name="Output">Its format.</param>
    /// <param name="Width">Width in pixels.</param>
    /// <param name="Height">Height in pixels.</param>
    /// <param name="Source">What came in.</param>
    public sealed record Done(byte[] Bytes, PhotoOutput Output, int Width, int Height, PhotoHeader Source) : PhotoResult
    {
        /// <summary>Content type to store and serve the file with.</summary>
        public string ContentType => Output switch
        {
            PhotoOutput.Jpeg => "image/jpeg",
            PhotoOutput.Png => "image/png",
            _ => "image/webp",
        };
    }

    /// <summary>The file was turned away.</summary>
    /// <param name="Reason">Why, for the program.</param>
    /// <param name="Message">Why, for the log.</param>
    public sealed record Rejected(PhotoRejection Reason, string Message) : PhotoResult;
}
