using System.Buffers;

namespace Kadr;

/// <summary>Turns an uploaded file into a photo that is safe to store and show.</summary>
public static class Photo
{
    private const int HeaderBytes = 64; // enough to recognise every format and to size all of them except JPEG and AVIF

    /// <summary>Checks the file against the limits, then orients, crops, resizes and encodes it.</summary>
    /// <exception cref="ArgumentException">The request or the limits make no sense. A bad file never throws.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static PhotoResult Process(ReadOnlySpan<byte> data, PhotoRequest request, PhotoLimits? limits = null, CancellationToken cancellationToken = default) =>
        Run(data, Checked([request]), Checked(limits), cancellationToken)[0];

    /// <summary>
    /// Makes several results of one photo, for example a thumbnail, a card and a full view. They come in the order of the requests, each of them finished or
    /// rejected on its own. The photo is read only once, which takes less time than one call for each; only a JPEG is read again for a <see cref="PhotoRequest.Document"/>. A small
    /// result may differ from what it would be alone, though not visibly: then it is made from a photo that is already read smaller. The results wait in memory for each other.
    /// </summary>
    /// <inheritdoc cref="Process(ReadOnlySpan{byte}, PhotoRequest, PhotoLimits?, CancellationToken)" path="/exception"/>
    public static IReadOnlyList<PhotoResult> ProcessMany(ReadOnlySpan<byte> data, IEnumerable<PhotoRequest> requests, PhotoLimits? limits = null, CancellationToken cancellationToken = default) =>
        Run(data, Checked(requests), Checked(limits), cancellationToken);

    /// <summary>The same as <see cref="Process(ReadOnlySpan{byte}, PhotoRequest, PhotoLimits?, CancellationToken)"/> for a picture that is in memory and not in a file.</summary>
    /// <exception cref="ArgumentException">The request or the limits make no sense, or there are no pixels.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static PhotoResult Process(PhotoPixels pixels, PhotoRequest request, PhotoLimits? limits = null, CancellationToken cancellationToken = default) =>
        Run(pixels, Checked([request]), Checked(limits), cancellationToken)[0];

    /// <summary>The same as <see cref="ProcessMany(ReadOnlySpan{byte}, IEnumerable{PhotoRequest}, PhotoLimits?, CancellationToken)"/> for a picture that is in memory and not in a file.</summary>
    /// <inheritdoc cref="Process(PhotoPixels, PhotoRequest, PhotoLimits?, CancellationToken)" path="/exception"/>
    public static IReadOnlyList<PhotoResult> ProcessMany(PhotoPixels pixels, IEnumerable<PhotoRequest> requests, PhotoLimits? limits = null, CancellationToken cancellationToken = default) =>
        Run(pixels, Checked(requests), Checked(limits), cancellationToken);

    /// <summary>
    /// Reads the stream, but never more than one byte over <see cref="PhotoLimits.MaxBytes"/>, and processes the photo. Decoding is CPU work done on the
    /// thread that finished reading; the caller decides how many photos run at once.
    /// </summary>
    /// <exception cref="ArgumentException">The request or the limits make no sense. A bad file never throws, but the stream may.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<PhotoResult> ProcessAsync(Stream content, PhotoRequest request, PhotoLimits? limits = null, CancellationToken cancellationToken = default) =>
        (await RunAsync(content, Checked([request]), Checked(limits), cancellationToken).ConfigureAwait(false))[0];

    /// <summary>The same as <see cref="ProcessMany(ReadOnlySpan{byte}, IEnumerable{PhotoRequest}, PhotoLimits?, CancellationToken)"/> for a stream, which is read as in <see cref="ProcessAsync"/>.</summary>
    /// <inheritdoc cref="ProcessAsync" path="/exception"/>
    public static async Task<IReadOnlyList<PhotoResult>> ProcessManyAsync(Stream content, IEnumerable<PhotoRequest> requests, PhotoLimits? limits = null, CancellationToken cancellationToken = default) =>
        await RunAsync(content, Checked(requests), Checked(limits), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Finds the sheet of paper in a photo of a document, for example to let a person move its corners before <see cref="PhotoDocument.Page"/> is set to them. Null when no sheet is
    /// seen clearly, and for a file that <see cref="Process(ReadOnlySpan{byte}, PhotoRequest, PhotoLimits?, CancellationToken)"/> would turn away.
    /// </summary>
    /// <exception cref="ArgumentException">The limits make no sense.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static PhotoPage? FindPage(ReadOnlySpan<byte> data, PhotoLimits? limits = null, CancellationToken cancellationToken = default)
    {
        limits = Checked(limits);
        cancellationToken.ThrowIfCancellationRequested();
        return Check(data, limits, out var header) is null ? Documents.Paper.Find(data, header, limits, cancellationToken) : null;
    }

    /// <summary>
    /// What the file says about its photo, or null when it is not a picture that Kadr reads. The picture itself is not decoded, so this takes no time and does not
    /// promise that it can be.
    /// </summary>
    public static PhotoInfo? Inspect(ReadOnlySpan<byte> data) => PhotoInfo.Of(data);

    private static PhotoRequest[] Checked(IEnumerable<PhotoRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        PhotoRequest[] all = [.. requests]; // what is checked is what is used, even when the caller's list changes in the meantime
        foreach (var request in all)
        {
            ArgumentNullException.ThrowIfNull(request);
            request.Validate();
        }
        return all;
    }

    private static PhotoLimits Checked(PhotoLimits? limits)
    {
        limits ??= PhotoLimits.Default;
        limits.Validate();
        return limits;
    }

    private static PhotoResult[] Run(ReadOnlySpan<byte> data, PhotoRequest[] requests, PhotoLimits limits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var results = Check(data, limits, out var header) is { } no ? All(no, requests) : Engine.Process(data, header, requests, limits, ct);
        return From(header, results);
    }

    private static PhotoResult[] Run(PhotoPixels pixels, PhotoRequest[] requests, PhotoLimits limits, CancellationToken ct)
    {
        if (pixels.Width == 0) throw new ArgumentException("There are no pixels.", nameof(pixels));
        ct.ThrowIfCancellationRequested();
        var header = new PhotoHeader(PhotoFormat.Pixels, pixels.Width, pixels.Height);
        return From(header, CheckSize(pixels.Width, pixels.Height, limits) is { } no ? All(no, requests) : Engine.Process(pixels.ToRgba(), header, requests, limits, ct));
    }

    private static PhotoResult[] From(PhotoHeader header, PhotoResult[] results)
    {
        for (var i = 0; i < results.Length; i++) if (results[i] is PhotoResult.Rejected no) results[i] = no.From(header);
        return results;
    }

    private static async Task<PhotoResult[]> RunAsync(Stream content, PhotoRequest[] requests, PhotoLimits limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var known = content.CanSeek ? Math.Max(0, content.Length - content.Position) : 0;
        if (known > limits.MaxBytes) return All(TooManyBytes(limits), requests);
        using var buffer = new MemoryStream((int)known);
        var chunk = ArrayPool<byte>.Shared.Rent(81_920);
        try
        {
            int read;
            long look = HeaderBytes; // a JPEG may hide its size behind a long EXIF, and an AVIF has it at the end of a list, so look again each time the data has doubled
            // One byte over the limit is enough to know, so no more is asked for.
            while ((read = await content.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limits.MaxBytes + 1L - buffer.Length)), ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limits.MaxBytes) return All(TooManyBytes(limits), requests);
                buffer.Write(chunk, 0, read);
                if (buffer.Length < look) continue;
                look = buffer.Length * 2;
                if (CheckStart(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), limits) is { } no) return All(no, requests);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return Run(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), requests, limits, ct);
    }

    private static PhotoResult[] All(PhotoResult.Rejected no, PhotoRequest[] requests)
    {
        var results = new PhotoResult[requests.Length];
        Array.Fill(results, no);
        return results;
    }

    private static PhotoResult.Rejected? Check(ReadOnlySpan<byte> data, PhotoLimits limits, out PhotoHeader header)
    {
        header = default;
        if (data.IsEmpty) return new(PhotoRejection.Empty, "The file is empty.");
        if (data.Length > limits.MaxBytes) return TooManyBytes(limits);
        if (PhotoHeader.DetectFormat(data) is not { } format)
            return PhotoHeader.Other(data) is { } other ? new(PhotoRejection.NotSupported, $"{other} files cannot be read. JPEG, PNG, WebP, AVIF, GIF and BMP can.") : new(PhotoRejection.UnknownFormat, "Not a JPEG, PNG, WebP, AVIF, GIF or BMP file.");
        if (!limits.Formats.Contains(format)) return new(PhotoRejection.FormatNotAllowed, $"{format} files are not accepted here.");
        if (!PhotoHeader.TryRead(data, out header))
        {
            string? missing = null;
            if (format == PhotoFormat.Avif) Codecs.Avif.Size(data, out _, out missing);
            return NotSupported(missing) ?? new(PhotoRejection.Damaged, $"The {format} header is damaged.");
        }
        if (CheckSize(header.Width, header.Height, limits) is { } no) return no;
        if (format != PhotoFormat.Avif) return null;
        Codecs.Avif.Size(data, out var stored, out _);
        return CheckSize(stored.Width, stored.Height, limits);
    }

    /// <summary>Turns a hopeless file away after its first bytes, so the rest is never read. A header that is not complete yet passes.</summary>
    private static PhotoResult.Rejected? CheckStart(ReadOnlySpan<byte> start, PhotoLimits limits)
    {
        if (PhotoHeader.TryRead(start, out var header) && limits.Formats.Contains(header.Format)) return CheckSize(header.Width, header.Height, limits)?.From(header);
        return Check(start, limits, out _) is { Reason: not PhotoRejection.Damaged } no ? no : null;
    }

    /// <summary>For an AVIF that holds what cannot be read here. That is not the fault of the file.</summary>
    internal static PhotoResult.Rejected? NotSupported(string? missing) => missing is null ? null : new(PhotoRejection.NotSupported, $"The AVIF file has {missing}, which cannot be read.");

    /// <summary>Whether a picture of this size may be made at all.</summary>
    internal static PhotoResult.Rejected? CheckSize(int width, int height, PhotoLimits limits) =>
        width > limits.MaxSide || height > limits.MaxSide || (long)width * height > limits.MaxPixels
            ? new(PhotoRejection.TooLarge, $"{width}×{height} is over the limit of {limits.MaxPixels} pixels and {limits.MaxSide} a side.")
            : null;

    private static PhotoResult.Rejected TooManyBytes(PhotoLimits limits) => new(PhotoRejection.TooManyBytes, $"The file is over {limits.MaxBytes} bytes.");
}
