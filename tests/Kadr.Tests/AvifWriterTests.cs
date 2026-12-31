using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>The AVIF files we write, read back by our decoder and, where ffmpeg is installed, by dav1d.</summary>
public sealed class AvifWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Kind { Rough, Slope, Noise, Lines, Even }

    /// <summary>A decoder has to come to exactly the pixels the writer had in mind, or every block after the first difference would drift away.</summary>
    [Fact]
    public void The_decoder_sees_exactly_what_the_writer_meant()
    {
        foreach (var (width, height) in new[] { (1, 1), (1, 70), (70, 1), (2, 3), (8, 8), (9, 7), (16, 65), (63, 64), (64, 64), (65, 63), (97, 75), (130, 129), (200, 40) })
            foreach (var kind in Enum.GetValues<Kind>())
                foreach (var quantizer in new[] { 1, 20, 90, 160, 255 }) Same(Drawn(kind, width, height), quantizer, $"{kind}, {width}×{height}, {quantizer}");
    }

    [Theory, InlineData(17, 17), InlineData(24, 32), InlineData(32, 24), InlineData(33, 33), InlineData(81, 87)]
    public void Partial_blocks_use_only_available_samples(int width, int height)
    {
        Same(Drawn(Kind.Rough, width, height), 90, $"partial {width}x{height}");
    }

    /// <summary>Our decoder could share a mistake with the writer, dav1d does not.</summary>
    [Fact]
    public void Dav1d_sees_the_same_at_any_size()
    {
        if (Ffmpeg("-version") is not { } version || !version.Contains("libdav1d", StringComparison.Ordinal)) Assert.Skip("ffmpeg with dav1d is not installed.");
        var random = new Random(17);
        var cases = Enumerable.Range(0, 80).Select(_ => (Kind: (Kind)random.Next(5), Width: random.Next(1, 101), Height: random.Next(1, 101), Quantizer: random.Next(1, 256)))
            .Append((Kind.Rough, 4200, 70, 200)).Append((Kind.Even, 3200, 3000, 200)).ToArray(); // these two with several tiles
        var folder = Directory.CreateTempSubdirectory("kadr-avif-").FullName;
        try
        {
            Parallel.For(0, cases.Length, new() { MaxDegreeOfParallelism = 6 }, i =>
            {
                var (kind, width, height, quantizer) = cases[i];
                var what = $"{kind}, {width}×{height}, {quantizer}";
                var (file, planes) = Same(Drawn(kind, width, height), quantizer, what);
                var path = Path.Combine(folder, i + ".avif");
                File.WriteAllBytes(path, file);
                Assert.Equal("", Ffmpeg($"-v error -c:v libdav1d -i \"{path}\" -f rawvideo -pix_fmt yuvj420p \"{path}.yuv\""));
                Assert.True(planes.AsSpan().SequenceEqual(File.ReadAllBytes(path + ".yuv")), what);
            });
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>What ffmpeg says, or null when it is not there.</summary>
    private static string? Ffmpeg(string arguments)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ffmpeg", arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var errors = process.StandardError.ReadToEndAsync(Ct);
            return process.StandardOutput.ReadToEnd() + errors.GetAwaiter().GetResult();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [Fact]
    public void So_it_does_with_several_tiles()
    {
        // No tile is wider than 4096 pixels, or has more than 4096 × 2304.
        Same(Drawn(Kind.Rough, 4200, 70), 200, "wide");
        Same(Drawn(Kind.Even, 3200, 3000), 200, "large");
    }

    [Fact]
    public void Colours_stay_what_they_were()
    {
        foreach (var colour in new SKColor[] { SKColors.Black, SKColors.White, SKColors.Red, SKColors.Lime, SKColors.Blue, new(17, 99, 200), new(128, 128, 128) })
        {
            var rgba = new byte[40 * 30 * 4];
            for (var i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (colour.Red, colour.Green, colour.Blue, 255);
            var back = Back(AvifWriter.Encode(new(40, 30, rgba), 90, Ct)!);
            Assert.InRange(back.Rgba.Zip(rgba, (a, b) => Math.Abs(a - b)).Max(), 0, 3);
        }
    }

    [Fact]
    public void Higher_quality_is_closer_and_larger()
    {
        var picture = Drawn(Kind.Rough, 160, 120);
        var (length, error) = (0, double.MaxValue);
        foreach (var quality in new[] { 10, 35, 60, 80, 95 })
        {
            var file = AvifWriter.Encode(picture, quality, Ct)!;
            var now = Back(file).Rgba.Zip(picture.Rgba, (a, b) => (double)(a - b) * (a - b)).Average();
            Assert.True(file.Length > length && now < error, $"{quality}: {file.Length} after {length}, {now} after {error}");
            (length, error) = (file.Length, now);
        }
    }

    [Fact]
    public void A_photo_becomes_an_avif_of_the_wanted_length()
    {
        var file = Samples.Encode(Samples.Rough(300, 200), SKEncodedImageFormat.Png);
        var request = new PhotoRequest { Output = PhotoOutput.Avif, Width = 150, Height = 100 };
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request, cancellationToken: Ct));
        Assert.Equal((PhotoOutput.Avif, "image/avif"), (done.Output, done.ContentType));
        Assert.True(PhotoHeader.TryRead(done.Bytes, out var header));
        Assert.Equal(new(PhotoFormat.Avif, 150, 100), header);
        var most = done.Bytes.Length * 3 / 4;
        var less = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request with { MaxOutputBytes = most }, cancellationToken: Ct));
        Assert.InRange(less.Bytes.Length, 1, most);
        Assert.True(less.Quality < done.Quality);
    }

    [Fact]
    public void Writing_ends_when_it_is_cancelled()
    {
        using var ended = new CancellationTokenSource();
        ended.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => AvifWriter.Encode(Drawn(Kind.Rough, 64, 64), 80, ended.Token));
    }

    /// <summary>Checks the pixels, and returns the file with all planes one after another.</summary>
    private static (byte[] File, byte[] Planes) Same(Pixels picture, int quantizer, string what)
    {
        var file = AvifWriter.Encode(picture, quantizer, out var writer, Ct);
        var read = AvifFile.Read(file);
        Assert.True(read is not null, what);
        var seen = Av1.Decode(read.Bytes(file, read.Main), picture.Width, picture.Height, out var missing, Ct);
        Assert.True(seen is not null, $"{what}: {missing}");
        var planes = new List<byte>();
        for (var plane = 0; plane < 3; plane++)
        {
            var sub = plane == 0 ? 0 : 1;
            for (var y = 0; y < picture.Height + sub >> sub; y++)
            {
                var line = seen.Planes[plane].AsSpan(y * seen.Strides[plane], picture.Width + sub >> sub);
                Assert.True(line.SequenceEqual(writer.Frame.Planes[plane].AsSpan(y * seen.Strides[plane], line.Length)), $"{what}: plane {plane}, row {y}");
                foreach (var pixel in line) planes.Add((byte)pixel);
            }
        }
        return (file, [.. planes]);
    }

    private static Pixels Back(byte[] file) => Avif.Decode(file, 1_000_000, out _, Ct)!;

    private static Pixels Drawn(Kind kind, int width, int height)
    {
        if (kind == Kind.Rough)
        {
            using var bitmap = Samples.Rough(width, height);
            return new(width, height, bitmap.GetPixelSpan().ToArray());
        }
        var (random, rgba) = (new Random(5), new byte[width * height * 4]);
        for (var i = 0; i < width * height; i++)
        {
            var (x, y) = (i % width, i / width);
            var (r, g, b) = kind switch
            {
                Kind.Slope => (x * 255 / width, y * 255 / height, (x + y) * 2 & 255),
                Kind.Noise => (random.Next(2) * 255, random.Next(256), random.Next(256)),
                Kind.Lines => ((x + y / 2 & 7) == 0 ? 0 : 255, (x & 15) == 0 ? 0 : 255, (y & 7) == 3 ? 0 : 255),
                _ => (200, 90, 40),
            };
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)r, (byte)g, (byte)b, 255);
        }
        return new(width, height, rgba);
    }
}
