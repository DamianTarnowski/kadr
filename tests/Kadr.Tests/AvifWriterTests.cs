using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>The AVIF files we write. That other programs see the same in them is checked by <c>eng/compare_avif_writer.py</c>, with dav1d.</summary>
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

    [Fact]
    public void So_it_does_with_several_tiles()
    {
        // No tile is wider than 4096 pixels.
        Same(Drawn(Kind.Rough, 4200, 70), 200, "wide");
        Same(Drawn(Kind.Slope, 70, 4200), 200, "high");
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
        var most = done.Bytes.Length / 2;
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

    private static void Same(Pixels picture, int quantizer, string what)
    {
        var file = AvifWriter.Encode(picture, quantizer, out var writer, Ct);
        var read = AvifFile.Read(file);
        Assert.True(read is not null, what);
        var seen = Av1.Decode(read.Bytes(file, read.Main), picture.Width, picture.Height, out var missing, Ct);
        Assert.True(seen is not null, $"{what}: {missing}");
        for (var plane = 0; plane < 3; plane++)
        {
            var sub = plane == 0 ? 0 : 1;
            for (var y = 0; y < picture.Height + sub >> sub; y++)
            {
                var at = y * seen.Strides[plane];
                Assert.True(seen.Planes[plane].AsSpan(at, picture.Width + sub >> sub).SequenceEqual(writer.Frame.Planes[plane].AsSpan(at, picture.Width + sub >> sub)), $"{what}: plane {plane}, row {y}");
            }
        }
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
