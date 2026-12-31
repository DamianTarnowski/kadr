using SkiaSharp;

namespace Kadr.Compare;

/// <summary>Pixels in RGBA, as a browser would show them: turned by EXIF and in sRGB.</summary>
public sealed record Shown(int Width, int Height, byte[] Rgba, SKEncodedOrigin Origin, bool HasProfile)
{
    /// <summary>Read by Skia, and AVIF by libvips, so never by Kadr.</summary>
    public static Shown Of(byte[] file)
    {
        if (file.AsSpan(4).StartsWith("ftypavif"u8))
        {
            using var image = NetVips.Image.NewFromBuffer(file);
            using var srgb = image.Colourspace(NetVips.Enums.Interpretation.Srgb);
            using var whole = srgb.HasAlpha() ? srgb.Copy() : srgb.Bandjoin(255);
            return new(whole.Width, whole.Height, whole.WriteToMemory<byte>(), SKEncodedOrigin.TopLeft, false);
        }
        using var data = SKData.CreateCopy(file);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Skia cannot read the result");
        using var space = SKColorSpace.CreateSrgb();
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul, space);
        var pixels = new byte[info.BytesSize];
        if (codec.GetPixels(info, pixels) is var result and not SKCodecResult.Success) throw new InvalidDataException(result.ToString());
        var profile = file.AsSpan().IndexOf("ICC_PROFILE"u8) >= 0 || file.AsSpan().IndexOf("ICCP"u8) >= 0;
        // Only the turn of the test photo matters here.
        return codec.EncodedOrigin == SKEncodedOrigin.RightTop
            ? new(info.Height, info.Width, Turn(pixels, info.Width, info.Height), codec.EncodedOrigin, profile)
            : new(info.Width, info.Height, pixels, codec.EncodedOrigin, profile);
    }

    private static byte[] Turn(byte[] from, int width, int height)
    {
        var to = new byte[from.Length];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                from.AsSpan((y * width + x) * 4, 4).CopyTo(to.AsSpan((x * height + height - 1 - y) * 4));
        return to;
    }
}

/// <summary>How near a result is to the exact one.</summary>
public static class Judge
{
    /// <summary>The picture shrunk by definition, in double: every pixel is an average weighted by the Lanczos filter with three lobes, of values as they are in the file or of light.</summary>
    public static double[] Shrink(byte[] rgba, int width, int height, int newWidth, int newHeight, bool linear)
    {
        var values = new double[256];
        for (var i = 0; i < 256; i++) values[i] = linear ? ToLight(i / 255.0) : i / 255.0;
        var across = new double[newWidth * height * 3];
        var (weights, first) = Weights(width, newWidth);
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < newWidth; x++)
                for (var k = 0; k < weights[x].Length; k++)
                {
                    var from = (y * width + Math.Clamp(first[x] + k, 0, width - 1)) * 4;
                    for (var c = 0; c < 3; c++) across[(y * newWidth + x) * 3 + c] += weights[x][k] * values[rgba[from + c]];
                }
        });
        var result = new double[newWidth * newHeight * 3];
        (weights, first) = Weights(height, newHeight);
        Parallel.For(0, newHeight, y =>
        {
            for (var k = 0; k < weights[y].Length; k++)
            {
                var from = Math.Clamp(first[y] + k, 0, height - 1) * newWidth * 3;
                for (var i = 0; i < newWidth * 3; i++) result[y * newWidth * 3 + i] += weights[y][k] * across[from + i];
            }
            for (var i = y * newWidth * 3; i < (y + 1) * newWidth * 3; i++)
            {
                var value = Math.Clamp(result[i], 0, 1);
                result[i] = 255 * (linear ? FromLight(value) : value);
            }
        });
        return result;

        static double ToLight(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        static double FromLight(double v) => v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;
    }

    private static (double[][] Weights, int[] First) Weights(int from, int to)
    {
        var (weights, first, scale) = (new double[to][], new int[to], (double)from / to);
        for (var i = 0; i < to; i++)
        {
            var centre = (i + 0.5) * scale - 0.5;
            first[i] = (int)Math.Ceiling(centre - 3 * scale);
            weights[i] = [.. Enumerable.Range(first[i], (int)Math.Floor(centre + 3 * scale) - first[i] + 1).Select(at => Lanczos((at - centre) / scale))];
            var sum = weights[i].Sum();
            for (var k = 0; k < weights[i].Length; k++) weights[i][k] /= sum;
        }
        return (weights, first);

        static double Lanczos(double x) => x == 0 ? 1 : Math.Abs(x) >= 3 ? 0 : 3 * Math.Sin(Math.PI * x) * Math.Sin(Math.PI * x / 3) / (Math.PI * Math.PI * x * x);
    }

    public static double[] Exact(byte[] rgba) => [.. Enumerable.Range(0, rgba.Length / 4 * 3).Select(i => (double)rgba[i / 3 * 4 + i % 3])];

    /// <summary>Over red, green and blue.</summary>
    public static double Psnr(double[] exact, byte[] rgba)
    {
        double sum = 0;
        for (var i = 0; i < exact.Length; i++) { var off = exact[i] - rgba[i / 3 * 4 + i % 3]; sum += off * off; }
        return 10 * Math.Log10(255 * 255 / (sum / exact.Length));
    }

    /// <summary>Of luma, in a Gaussian window of 11×11 with a sigma of 1.5, as its authors defined it (Wang et al., 2004).</summary>
    public static double Ssim(double[] exact, byte[] rgba, int width, int height)
    {
        var (a, b) = (new double[width * height], new double[width * height]);
        for (var i = 0; i < a.Length; i++)
        {
            a[i] = 0.299 * exact[i * 3] + 0.587 * exact[i * 3 + 1] + 0.114 * exact[i * 3 + 2];
            b[i] = 0.299 * rgba[i * 4] + 0.587 * rgba[i * 4 + 1] + 0.114 * rgba[i * 4 + 2];
        }
        var (meanA, meanB, aa, bb, ab) = (Blur(a), Blur(b), Blur(Times(a, a)), Blur(Times(b, b)), Blur(Times(a, b)));
        double sum = 0;
        for (var i = 0; i < meanA.Length; i++)
        {
            var (x, y) = (meanA[i], meanB[i]);
            sum += (2 * x * y + 6.5025) * (2 * (ab[i] - x * y) + 58.5225) / ((x * x + y * y + 6.5025) * (aa[i] - x * x + bb[i] - y * y + 58.5225));
        }
        return sum / meanA.Length;

        static void Add(Span<double> to, ReadOnlySpan<double> from, double weight)
        {
            for (var i = 0; i < to.Length; i++) to[i] += weight * from[i];
        }

        static double[] Times(double[] a, double[] b)
        {
            var result = new double[a.Length];
            for (var i = 0; i < a.Length; i++) result[i] = a[i] * b[i];
            return result;
        }

        double[] Blur(double[] from)
        {
            var window = new double[11];
            for (var i = 0; i < 11; i++) window[i] = Math.Exp(-(i - 5) * (i - 5) / 4.5);
            var total = window.Sum();
            var (w, h) = (width - 10, height - 10);
            var (across, result) = (new double[w * height], new double[w * h]);
            for (var y = 0; y < height; y++) for (var k = 0; k < 11; k++) Add(across.AsSpan(y * w, w), from.AsSpan(y * width + k, w), window[k] / total);
            for (var y = 0; y < h; y++) for (var k = 0; k < 11; k++) Add(result.AsSpan(y * w, w), across.AsSpan((y + k) * w, w), window[k] / total);
            return result;
        }
    }
}
