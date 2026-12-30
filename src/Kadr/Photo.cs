using System.Buffers;

namespace Kadr;

/// <summary>Turns an uploaded file into a photo that is safe to store and show.</summary>
public static class Photo
{
    /// <summary>Checks the file against the limits, then orients, crops, resizes and encodes it.</summary>
    /// <exception cref="ArgumentException">The request itself makes no sense. A bad file never throws.</exception>
    public static PhotoResult Process(ReadOnlySpan<byte> data, PhotoRequest request, PhotoLimits? limits = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();
        return Check(data, limits ?? PhotoLimits.Default, out var header) ?? SkiaEngine.Process(data, header, request, ct);
    }

    /// <summary>
    /// Reads at most <see cref="PhotoLimits.MaxBytes"/> from the stream and processes them. Decoding is CPU work done on the calling
    /// thread; the caller decides how many photos run at once.
    /// </summary>
    public static async Task<PhotoResult> ProcessAsync(Stream content, PhotoRequest request, PhotoLimits? limits = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        limits ??= PhotoLimits.Default;
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(81_920);
        try
        {
            int read;
            while ((read = await content.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limits.MaxBytes) return TooManyBytes(limits);
                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return Process(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), request, limits, ct);
    }

    private static PhotoResult.Rejected? Check(ReadOnlySpan<byte> data, PhotoLimits limits, out PhotoHeader header)
    {
        header = default;
        if (data.IsEmpty) return new(PhotoRejection.Empty, "The file is empty.");
        if (data.Length > limits.MaxBytes) return TooManyBytes(limits);
        if (PhotoHeader.DetectFormat(data) is not { } format) return new(PhotoRejection.UnknownFormat, "Not a JPEG, PNG, WebP, GIF or BMP file.");
        if (!limits.Formats.Contains(format)) return new(PhotoRejection.FormatNotAllowed, $"{format} files are not accepted here.");
        if (!PhotoHeader.TryRead(data, out header)) return new(PhotoRejection.Damaged, $"The {format} header is damaged.");
        return header.Width > limits.MaxSide || header.Height > limits.MaxSide || header.Pixels > limits.MaxPixels
            ? new(PhotoRejection.TooLarge, $"{header.Width}×{header.Height} is over the limit of {limits.MaxPixels} pixels and {limits.MaxSide} a side.")
            : null;
    }

    private static PhotoResult.Rejected TooManyBytes(PhotoLimits limits) => new(PhotoRejection.TooManyBytes, $"The file is over {limits.MaxBytes} bytes.");
}
