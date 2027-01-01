using System.Buffers;

namespace Kadr;

/// <summary>Turns an uploaded file into a photo that is safe to store and show.</summary>
public static class Photo
{
    private const int HeaderBytes = 64; // enough to recognise every format and to size all of them except JPEG, AVIF and TIFF
    private const string Readable = "JPEG, PNG, WebP, AVIF, GIF and BMP";

    /// <summary>Checks the file against the limits, then orients, crops, resizes and encodes it.</summary>
    /// <exception cref="ArgumentException">The request or the limits make no sense. A bad file never throws.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static PhotoResult Process(ReadOnlySpan<byte> data, PhotoRequest request, PhotoLimits? limits = null, CancellationToken cancellationToken = default) =>
        Run(data, Checked([request]), Checked(limits), cancellationToken)[0];

    /// <summary>
    /// Makes several results of one photo, for example a thumbnail, a card and a full view. They come in the order of the requests, each of them finished or
    /// rejected on its own. The photo is read only once, which takes less time than one call for each; only for a <see cref="PhotoRequest.Document"/> it is read again when it is a JPEG or when another result is large, and an animation that is kept is read for every result. A small
    /// result may differ from what it would be alone, though not visibly: then it is made from a photo that is already read smaller. The results wait in memory for each other,
    /// and each of them is work, so limit how many there are when that is decided outside of the application. All requests are checked before the first one is carried out.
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
    /// Reads the stream from where it stands, but never more than one byte over <see cref="PhotoLimits.MaxBytes"/>, and processes the photo. The stream stays open.
    /// Decoding is CPU work done on the thread that finished reading; the caller decides how many photos run at once. A stream that has everything at hand is never waited for,
    /// and then all of the work is done before this method returns, so a program with windows calls it in <c>Task.Run</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The request or the limits make no sense. A bad file never throws, but the stream may.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Task<PhotoResult> ProcessAsync(Stream content, PhotoRequest request, PhotoLimits? limits = null, CancellationToken cancellationToken = default)
    {
        // A mistake in the program is thrown at once, and not put into the task.
        ArgumentNullException.ThrowIfNull(content);
        return First(RunAsync(content, Checked([request]), Checked(limits), cancellationToken));

        static async Task<PhotoResult> First(Task<PhotoResult[]> results) => (await results.ConfigureAwait(false))[0];
    }

    /// <summary>The same as <see cref="ProcessMany(ReadOnlySpan{byte}, IEnumerable{PhotoRequest}, PhotoLimits?, CancellationToken)"/> for a stream, which is read as in <see cref="ProcessAsync"/>.</summary>
    /// <inheritdoc cref="ProcessAsync" path="/exception"/>
    public static Task<IReadOnlyList<PhotoResult>> ProcessManyAsync(Stream content, IEnumerable<PhotoRequest> requests, PhotoLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return List(RunAsync(content, Checked(requests), Checked(limits), cancellationToken));

        static async Task<IReadOnlyList<PhotoResult>> List(Task<PhotoResult[]> results) => await results.ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the sheet of paper in a photo of a document, for example to let a person move its corners before <see cref="PhotoDocument.Sheet"/> is set to them. Null when no sheet is
    /// seen clearly, and for a file that <see cref="Process(ReadOnlySpan{byte}, PhotoRequest, PhotoLimits?, CancellationToken)"/> would turn away.
    /// In a TIFF it looks at the page with this <paramref name="pageIndex"/>, as in <see cref="PhotoRequest.PageIndex"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The limits make no sense, or <paramref name="pageIndex"/> is below zero.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static PhotoSheet? FindSheet(ReadOnlySpan<byte> data, PhotoLimits? limits = null, int pageIndex = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        limits = Checked(limits);
        cancellationToken.ThrowIfCancellationRequested();
        Codecs.TiffPages? pages = null;
        return Check(data, pageIndex, limits, ref pages, 0, out var header, out var table) is null ? Documents.Paper.Find(data, header, table, limits, cancellationToken) : null;
    }

    /// <summary>
    /// What the file says about its photo, or null when it is not a picture that Kadr reads. The picture itself is not decoded, so this takes little time and does not
    /// promise that it can be, nor that <see cref="PhotoLimits"/> would let it in.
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
        if (!Array.TrueForAll(requests, request => request.PageIndex == requests[0].PageIndex)) return Pages(data, requests, limits, ct);
        Codecs.TiffPages? pages = null;
        var read = 0L;
        return requests.Length == 0 ? [] : Page(data, requests[0].PageIndex, requests, limits, ref pages, ref read, ct);
    }

    private static PhotoResult[] Pages(ReadOnlySpan<byte> data, PhotoRequest[] requests, PhotoLimits limits, CancellationToken ct)
    {
        Codecs.TiffPages? pages = null;
        var read = 0L;
        var results = new PhotoResult[requests.Length];
        // Every page is a picture of its own, with a size and limits of its own. Only how much is read in all counts for them together.
        foreach (var page in requests.Index().GroupBy(one => one.Item.PageIndex))
        {
            ct.ThrowIfCancellationRequested();
            var made = Page(data, page.Key, [.. page.Select(one => one.Item)], limits, ref pages, ref read, ct);
            foreach (var (one, result) in page.Zip(made)) results[one.Index] = result;
        }
        return results;
    }

    private static PhotoResult[] Page(ReadOnlySpan<byte> data, int page, PhotoRequest[] requests, PhotoLimits limits, ref Codecs.TiffPages? pages, ref long read, CancellationToken ct)
    {
        if (Check(data, page, limits, ref pages, read, out var header, out var table) is { } no)
            return From(header.Seen(data, table), All(no, requests));
        var made = Engine.Process(data, header, table, requests, limits, ct, out var attemptedTiff);
        // Keep the reservation only if a decoder actually started on the page.
        if (attemptedTiff) read += header.Pixels;
        return From(header.Seen(data, table), made);
    }

    private static PhotoResult[] Run(PhotoPixels pixels, PhotoRequest[] requests, PhotoLimits limits, CancellationToken ct)
    {
        if (pixels.Width == 0) throw new ArgumentException("There are no pixels.", nameof(pixels));
        ct.ThrowIfCancellationRequested();
        var header = new PhotoHeader(PhotoFormat.Pixels, pixels.Width, pixels.Height);
        if (CheckSize(pixels.Width, pixels.Height, limits) is { } no) return From(header, All(no, requests));
        var results = Array.ConvertAll(requests, request => (PhotoResult)NoPage(request.PageIndex, 1));
        var some = Array.FindAll(requests, request => request.PageIndex == 0);
        if (some.Length > 0)
        {
            var made = Engine.Process(default, header, 0, some, limits, ct, ready: new(pixels.Width, pixels.Height, pixels.ToRgba(ct)));
            for (int i = 0, next = 0; i < results.Length; i++) if (requests[i].PageIndex == 0) results[i] = made[next++];
        }
        return From(header, results);
    }

    private static PhotoResult[] From(PhotoHeader header, PhotoResult[] results)
    {
        for (var i = 0; i < results.Length; i++)
        {
            if (results[i] is PhotoResult.Done done) done.Source = header;
            else results[i] = ((PhotoResult.Rejected)results[i]).From(header);
        }
        return results;
    }

    private static async Task<PhotoResult[]> RunAsync(Stream content, PhotoRequest[] requests, PhotoLimits limits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (requests.Length == 0) return [];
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
                ct.ThrowIfCancellationRequested(); // the stream may not look at it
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

    private static PhotoResult.Rejected NoPage(int page, int pages) => new(PhotoRejection.NoSuchPage, $"There is no page with the index {page}. There {(pages == 1 ? "is one" : $"are {pages}")}, counted from 0.");

    /// <summary>Why the file is turned away, or null. For all pages of a TIFF it is called with the same <paramref name="pages"/>, which are looked for the first time, and with the
    /// pixels of those <paramref name="read"/> so far. The table is that of the page.</summary>
    private static PhotoResult.Rejected? Check(ReadOnlySpan<byte> data, int page, PhotoLimits limits, ref Codecs.TiffPages? pages, long read, out PhotoHeader header, out int table)
    {
        (header, table) = (default, 0);
        if (data.IsEmpty) return new(PhotoRejection.Empty, "The file is empty.");
        if (data.Length > limits.MaxBytes) return TooManyBytes(limits);
        if (PhotoHeader.DetectFormat(data) is not { } format)
            return PhotoHeader.Other(data) is { } other ? new(PhotoRejection.NotSupported, $"{other} files cannot be read. {Readable} can.") : new(PhotoRejection.UnknownFormat, "Not a JPEG, PNG, WebP, AVIF, GIF or BMP file.");
        if (!limits.Accepts(format))
            return new(PhotoRejection.FormatNotAllowed, format == PhotoFormat.Tiff
                ? $"TIFF files are not accepted here. {Readable} are the usual ones; an application that wants TIFF as well passes PhotoLimits.Default.Accepting(PhotoFormats.Tiff)."
                : $"{format} files are not accepted here.");
        // One damaged page does not stand in the way of the others.
        if (!PhotoHeader.Stored(data, out header, ref pages) && !(page > 0 && pages is { Tables.Count: > 0 }))
        {
            var missing = pages?.Missing;
            if (format == PhotoFormat.Avif) Codecs.Avif.Size(data, out _, out missing);
            return NotSupported(format, missing) ?? new(PhotoRejection.Damaged, $"The {format} header is damaged.");
        }
        if (pages is not null)
        {
            if (page > 0) header = default; // that was the first page
            if (page >= pages.Tables.Count) return NoPage(page, pages.Tables.Count);
            table = pages.Tables[page];
            if (Codecs.Tiff.Size(data, table) is not var (width, height)) return new(PhotoRejection.Damaged, $"The page with the index {page} is damaged.");
            header = new(format, width, height);
            if (CheckSize(data, header, table, limits) is { } large) return large;
            if (header.Pixels > limits.MaxTotalPagePixels)
                return new(PhotoRejection.TooLarge, $"The page with the index {page} has {header.Pixels} pixels, over the limit of {limits.MaxTotalPagePixels} for all pages together.");
            if (read + header.Pixels > limits.MaxTotalPagePixels)
                return new(PhotoRejection.TooManyPages, $"With the page with the index {page}, one call would read {read + header.Pixels} pixels, over the limit of {limits.MaxTotalPagePixels} for all pages together. Ask for it in another call.");
            return null;
        }
        if ((CheckSize(data, header, 0, limits) ?? Rare(data, format)) is { } no) return no;
        if (page > 0)
        {
            header = default; // that is the only page there is
            return NoPage(page, 1);
        }
        if (format != PhotoFormat.Avif) return null;
        Codecs.Avif.Size(data, out var stored, out _);
        return CheckSize(stored.Width, stored.Height, limits) is { } inside ? new(inside.Reason, $"It holds more than it shows. {inside.Message}") : null;
    }

    /// <summary>Turns a hopeless file away after its first bytes, so the rest is never read. A header that is not complete yet passes.</summary>
    private static PhotoResult.Rejected? CheckStart(ReadOnlySpan<byte> start, PhotoLimits limits)
    {
        // Where a TIFF describes its pages, and which of them is wanted, does not follow from its start.
        if (PhotoHeader.DetectFormat(start) == PhotoFormat.Tiff && limits.Accepts(PhotoFormat.Tiff)) return null;
        if (PhotoHeader.Stored(start, out var header) && limits.Accepts(header.Format))
        {
            if (header.Width != header.Height && Exif.MayStillTurn(start, header.Format))
                return CheckSize(header.Width, header.Height, limits) is { } no ? new(no.Reason, $"As it is stored, {no.Message}") : Rare(start, header.Format);
            return CheckSize(start, header, 0, limits) ?? Rare(start, header.Format)?.From(header.Seen(start, 0));
        }
        Codecs.TiffPages? pages = null;
        return Check(start, 0, limits, ref pages, 0, out _, out _) is { Reason: not PhotoRejection.Damaged } other ? other : null;
    }

    /// <summary>Whether a JPEG is of a kind that nobody takes photos in.</summary>
    private static PhotoResult.Rejected? Rare(ReadOnlySpan<byte> data, PhotoFormat format)
    {
        string? missing = null;
        if (format == PhotoFormat.Jpeg) PhotoHeader.Jpeg(data, out missing);
        return NotSupported(format, missing);
    }

    /// <summary>For a JPEG, AVIF or TIFF that holds what cannot be read here. That is not the fault of the file.</summary>
    internal static PhotoResult.Rejected? NotSupported(PhotoFormat format, string? missing) => missing is null ? null : new(PhotoRejection.NotSupported, $"The {format.ToString().ToUpperInvariant()} file has {missing}, which cannot be read.");

    /// <summary>Whether the photo is too large, told with the size that people see.</summary>
    private static PhotoResult.Rejected? CheckSize(ReadOnlySpan<byte> data, PhotoHeader header, int table, PhotoLimits limits)
    {
        if (CheckSize(header.Width, header.Height, limits) is null) return null;
        var seen = header.Seen(data, table);
        return CheckSize(seen.Width, seen.Height, limits)!.From(seen);
    }

    /// <summary>Whether a picture of this size may be made at all.</summary>
    internal static PhotoResult.Rejected? CheckSize(int width, int height, PhotoLimits limits) =>
        width > limits.MaxSide || height > limits.MaxSide || (long)width * height > limits.MaxPixels
            ? new(PhotoRejection.TooLarge, $"{width}×{height} is over the limit of {limits.MaxPixels} pixels and {limits.MaxSide} a side.")
            : null;

    private static PhotoResult.Rejected TooManyBytes(PhotoLimits limits) => new(PhotoRejection.TooManyBytes, $"The file is over {limits.MaxBytes} bytes.");
}
