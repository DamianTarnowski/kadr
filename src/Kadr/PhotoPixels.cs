using System.Runtime.CompilerServices;

namespace Kadr;

/// <summary>What the bytes of a pixel mean, in the order in which they lie in memory, one byte for each.</summary>
public enum PhotoPixelFormat
{
    /// <summary>Red, green, blue, opacity.</summary>
    Rgba = 0,

    /// <summary>Blue, green, red, opacity, as most Windows programs and PDF libraries have it.</summary>
    Bgra = 1,

    /// <summary>Blue, green, red and a byte that means nothing.</summary>
    Bgrx = 2,

    /// <summary>Red, green, blue.</summary>
    Rgb = 3,

    /// <summary>Blue, green, red.</summary>
    Bgr = 4,

    /// <summary>One byte from black to white.</summary>
    Gray = 5,
}

/// <summary>
/// A picture that the program already has in memory, for example a page that a PDF library has drawn, in sRGB, from the upper left corner. Colours are not multiplied by opacity.
/// The pixels are read when the picture is processed and never changed, so leave them as they are until then.
/// </summary>
public readonly ref struct PhotoPixels
{
    private readonly ReadOnlySpan<byte> _bytes;
    private readonly PhotoPixelFormat _format;
    private readonly int _stride;

    /// <param name="bytes">The pixels, row by row.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="format">What the bytes mean.</param>
    /// <param name="stride">Bytes from the beginning of a row to that of the next; 0 when nothing lies between the rows.</param>
    /// <exception cref="ArgumentException">There are fewer bytes than such a picture takes.</exception>
    public PhotoPixels(ReadOnlySpan<byte> bytes, int width, int height, PhotoPixelFormat format, int stride = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!Enum.IsDefined(format)) throw new ArgumentOutOfRangeException(nameof(format), format, "There is no such pixel format.");
        var row = (long)width * Size(format);
        if (stride != 0 && stride < row) throw new ArgumentOutOfRangeException(nameof(stride), stride, $"A row of {width} pixels takes {row} bytes.");
        // The first of these also keeps the product in the second from overflowing.
        if (bytes.Length < row || bytes.Length < (height - 1L) * (stride == 0 ? row : stride) + row) throw new ArgumentException($"{bytes.Length} bytes are too few for {width}×{height} pixels.", nameof(bytes));
        _bytes = bytes;
        (Width, Height, _format, _stride) = (width, height, format, stride == 0 ? (int)row : stride);
    }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    private static int Size(PhotoPixelFormat format) => format switch { PhotoPixelFormat.Gray => 1, PhotoPixelFormat.Rgb or PhotoPixelFormat.Bgr => 3, _ => 4 };

    /// <summary>The same in the order used here.</summary>
    [MethodImpl(Codecs.Lanes.Hot)]
    internal byte[] ToRgba(CancellationToken ct)
    {
        var rgba = GC.AllocateUninitializedArray<byte>(Width * Height * 4);
        for (var y = 0; y < Height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            var from = _bytes.Slice((int)((long)y * _stride), Width * Size(_format));
            var row = rgba.AsSpan(y * Width * 4, Width * 4);
            switch (_format)
            {
                case PhotoPixelFormat.Rgba: from.CopyTo(row); break;
                case PhotoPixelFormat.Bgra: for (var i = 0; i + 3 < row.Length; i += 4) (row[i], row[i + 1], row[i + 2], row[i + 3]) = (from[i + 2], from[i + 1], from[i], from[i + 3]); break;
                case PhotoPixelFormat.Bgrx: for (var i = 0; i + 3 < row.Length; i += 4) (row[i], row[i + 1], row[i + 2], row[i + 3]) = (from[i + 2], from[i + 1], from[i], 255); break;
                case PhotoPixelFormat.Rgb: for (int i = 0, at = 0; i + 3 < row.Length; i += 4, at += 3) (row[i], row[i + 1], row[i + 2], row[i + 3]) = (from[at], from[at + 1], from[at + 2], 255); break;
                case PhotoPixelFormat.Bgr: for (int i = 0, at = 0; i + 3 < row.Length; i += 4, at += 3) (row[i], row[i + 1], row[i + 2], row[i + 3]) = (from[at + 2], from[at + 1], from[at], 255); break;
                default: for (var x = 0; x < from.Length; x++) (row[x * 4], row[x * 4 + 1], row[x * 4 + 2], row[x * 4 + 3]) = (from[x], from[x], from[x], 255); break;
            }
        }
        return rgba;
    }
}
