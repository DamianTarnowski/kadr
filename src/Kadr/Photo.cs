using System.Buffers;

namespace Kadr;

/// <summary>Turns an uploaded file into a photo that is safe to store and show.</summary>
public static class Photo
{
    private const int HeaderBytes = 64; // enough to recognise every format and to size all of them except JPEG

    /// <summary>Checks the file against the limits, then orients, crops, resizes and encodes it.</summary>
    /// <exception cref="ArgumentException">The request or the limits make no sense. A bad file never throws.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static PhotoResult Process(ReadOnlySpan<byte> data, PhotoRequest request, PhotoLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        limits ??= PhotoLimits.Default;
        limits.Validate();
        return Check(data, limits, out var header) ?? CheckFrame(request, limits) ?? Engine.Process(data, header, [request], cancellationToken)[0];
    }

    /// <summary>
    /// Reads the stream, but never more than one byte over <see cref="PhotoLimits.MaxBytes"/>, and processes the photo. Decoding is CPU work done on the
    /// thread that finished reading; the caller decides how many photos run at once.
    /// </summary>
    /// <exception cref="ArgumentException">The request or the limits make no sense. A bad file never throws, but the stream may.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<PhotoResult> ProcessAsync(Stream content, PhotoRequest request, PhotoLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        limits ??= PhotoLimits.Default;
        limits.Validate();
        var known = content.CanSeek ? Math.Max(0, content.Length - content.Position) : 0;
        if (known > limits.MaxBytes) return TooManyBytes(limits);
        using var buffer = new MemoryStream((int)known);
        var chunk = ArrayPool<byte>.Shared.Rent(81_920);
        try
        {
            int read;
            long look = HeaderBytes; // a JPEG may hide its size behind a long EXIF, so look again each time the data has doubled
            // One byte over the limit is enough to know, so no more is asked for.
            while ((read = await content.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limits.MaxBytes + 1L - buffer.Length)), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limits.MaxBytes) return TooManyBytes(limits);
                buffer.Write(chunk, 0, read);
                if (buffer.Length < look) continue;
                look = buffer.Length * 2;
                if (CheckStart(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), limits) is { } no) return no;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return Process(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), request, limits, cancellationToken);
    }

    private static PhotoResult.Rejected? Check(ReadOnlySpan<byte> data, PhotoLimits limits, out PhotoHeader header)
    {
        header = default;
        if (data.IsEmpty) return new(PhotoRejection.Empty, "The file is empty.");
        if (data.Length > limits.MaxBytes) return TooManyBytes(limits);
        if (PhotoHeader.DetectFormat(data) is not { } format) return new(PhotoRejection.UnknownFormat, "Not a JPEG, PNG, WebP, GIF or BMP file.");
        if (!limits.Formats.Contains(format)) return new(PhotoRejection.FormatNotAllowed, $"{format} files are not accepted here.");
        if (!PhotoHeader.TryRead(data, out header)) return new(PhotoRejection.Damaged, $"The {format} header is damaged.");
        return CheckSize(header.Width, header.Height, limits);
    }

    /// <summary>Turns a hopeless file away after its first bytes, so the rest is never read. A header that is not complete yet passes.</summary>
    private static PhotoResult.Rejected? CheckStart(ReadOnlySpan<byte> start, PhotoLimits limits)
    {
        if (PhotoHeader.TryRead(start, out var header) && limits.Formats.Contains(header.Format)) return CheckSize(header.Width, header.Height, limits);
        return Check(start, limits, out _) is { Reason: not PhotoRejection.Damaged } no ? no : null;
    }

    private static PhotoResult.Rejected? CheckSize(int width, int height, PhotoLimits limits) =>
        width > limits.MaxSide || height > limits.MaxSide || (long)width * height > limits.MaxPixels
            ? new(PhotoRejection.TooLarge, $"{width}×{height} is over the limit of {limits.MaxPixels} pixels and {limits.MaxSide} a side.")
            : null;

    /// <summary>Only a frame can make the result larger than the photo, so only there the size asked for matters. It may come from outside, as the photo does.</summary>
    private static PhotoResult.Rejected? CheckFrame(PhotoRequest request, PhotoLimits limits) =>
        request.Fit == PhotoFit.Pad ? CheckSize(request.Width!.Value, request.Height!.Value, limits) : null;

    private static PhotoResult.Rejected TooManyBytes(PhotoLimits limits) => new(PhotoRejection.TooManyBytes, $"The file is over {limits.MaxBytes} bytes.");
}
