using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

public sealed class JpegWriterTests
{
    [Theory, InlineData(false, 1), InlineData(true, 1), InlineData(false, 100_000), InlineData(true, 100_000)]
    public void Rows_after_the_first_code_table_do_not_keep_allocating_symbol_pages(bool fullChroma, int limit)
    {
        const int W = 1024, H = 768;
        var rgba = new byte[W * H * 4];
        new Random(11051).NextBytes(rgba);
        for (var i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        byte[] Encode() => JpegWriter.Encode(new(W, H, rgba), 100, fullChroma,
            ct: TestContext.Current.CancellationToken, mostWaiting: limit)!;
        var expected = Encode();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Encode();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(expected, actual);
        Assert.InRange(allocated, 0, fullChroma ? 9_000_000L : 5_500_000L);
        Assert.Equal(CorpusTests.BySkia(actual).Rgba, Jpeg.Decode(actual)!.Rgba);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Every_size_and_quality_reads_back_in_both_decoders(bool fullChroma)
    {
        var random = new Random(3);
        for (var round = 0; round < 400; round++)
        {
            var (width, height) = (random.Next(1, 40), random.Next(1, 40));
            var quality = random.Next(1, 101);
            var rgba = new byte[width * height * 4];
            var noisy = round % 3 == 0;
            for (var i = 0; i < rgba.Length; i++) rgba[i] = (byte)(noisy ? random.Next(256) : 128 + 90 * Math.Sin(i / 4 / width / 9d + i % 4) * Math.Cos(i / 4 % width / 7d));
            var file = JpegWriter.Encode(new(width, height, rgba), quality, fullChroma)!;
            Assert.True(PhotoHeader.TryRead(file, out var header));
            Assert.Equal((width, height), (header.Width, header.Height));
            var ours = Jpeg.Decode(file)!;
            // Up to four pixels across, the IJG code repeats chroma samples where it blends them in every other photo. We always blend.
            if (width > 4 || fullChroma) Assert.Equal(CorpusTests.BySkia(file).Rgba, ours.Rgba);
            if (noisy || quality < 90) continue;
            var error = Enumerable.Range(0, rgba.Length).Where(i => i % 4 != 3).Average(i => Math.Abs(rgba[i] - ours.Rgba[i]));
            Assert.True(error < 6, $"{width}×{height}, quality {quality}: off by {error:F1} on average");
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Codes_fitted_to_the_beginning_carry_the_rest(bool fullChroma)
    {
        // A calm top fixes the codes; the noise below needs symbols that had not come up by then.
        var random = new Random(7);
        var rgba = new byte[200 * 300 * 4];
        for (var i = 0; i < rgba.Length; i++) rgba[i] = i < rgba.Length / 3 ? (byte)120 : (byte)random.Next(256);
        foreach (var quality in new[] { 30, 100 })
        {
            var (whole, early) = (JpegWriter.Encode(new(200, 300, rgba), quality, fullChroma)!, JpegWriter.Encode(new(200, 300, rgba), quality, fullChroma, mostWaiting: 1)!);
            Assert.True(early.Length > whole.Length); // it did take the other way
            Assert.Equal(Jpeg.Decode(whole)!.Rgba, Jpeg.Decode(early)!.Rgba);
            Assert.Equal(CorpusTests.BySkia(early).Rgba, Jpeg.Decode(early)!.Rgba);
        }
    }

    /// <summary>Coefficients are chosen by what they cost. The files are smaller than those of libjpeg-turbo at the same setting, and as close to the picture.</summary>
    [Theory, InlineData(25), InlineData(50), InlineData(75), InlineData(85), InlineData(92)]
    public void Files_are_smaller_than_those_of_skia_and_as_good(int quality)
    {
        List<Pixels> pictures = [Drawn()];
        if (Environment.GetEnvironmentVariable("KADR_CORPUS") is { } corpus && Directory.Exists(Path.Combine(corpus, "kodak")))
            pictures.AddRange(Directory.GetFiles(Path.Combine(corpus, "kodak"), "*.png").Order().Take(6).Select(path => Png.Decode(File.ReadAllBytes(path))!));
        foreach (var fullChroma in new[] { false, true })
            foreach (var picture in pictures)
            {
                using var image = SKImage.FromPixelCopy(new SKImageInfo(picture.Width, picture.Height, SKColorType.Rgba8888, SKAlphaType.Opaque), picture.Rgba);
                using var pixels = image.PeekPixels();
                using var data = pixels.Encode(new SKJpegEncoderOptions(quality, fullChroma ? SKJpegEncoderDownsample.Downsample444 : SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore));
                byte[] ours = JpegWriter.Encode(picture, quality, fullChroma)!, skias = data!.ToArray();
                Assert.InRange(ours.Length / (double)skias.Length, 0.8, 0.98);
                Assert.InRange(Closeness(ours) - Closeness(skias), -0.3, 1);

                double Closeness(byte[] file)
                {
                    var back = Jpeg.Decode(file)!.Rgba;
                    double sum = 0;
                    for (var i = 0; i < back.Length; i++) sum += (back[i] - picture.Rgba[i]) * (back[i] - picture.Rgba[i]);
                    return -10 * Math.Log10(sum / back.Length);
                }
            }

        // A sky, waves of several sizes, fine grain and hard edges.
        static Pixels Drawn()
        {
            const int Width = 320, Height = 240;
            var random = new Random(11);
            var rgba = new byte[Width * Height * 4];
            for (var i = 0; i < Width * Height; i++)
            {
                var (x, y) = (i % Width, i / Width);
                var light = y < 80 ? 170 + x / 8 + y / 4 : x < 160 ? 120 + 50 * Math.Sin(x * y / 900d) + 20 * Math.Sin(x / 2.5) : (x / 9 + y / 7) % 3 * 60 + 50;
                light += (random.NextDouble() + random.NextDouble() - 1) * (y < 80 ? 3 : 12);
                (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = (Byte(light), Byte(light * 0.9 + x / 10), Byte(light * 0.7 + y / 5), 255);
            }
            return new(Width, Height, rgba);

            static byte Byte(double value) => (byte)Math.Clamp(value, 0, 255);
        }
    }

    [Fact]
    public void Quality_100_rounds_and_one_colour_stays_one()
    {
        var random = new Random(9);
        foreach (var (width, height) in new[] { (1, 1), (8, 8), (17, 33), (130, 70) })
        {
            var noise = new byte[width * height * 4];
            random.NextBytes(noise);
            for (var i = 3; i < noise.Length; i += 4) noise[i] = 255;
            foreach (var quality in new[] { 1, 2, 30, 99, 100 })
                foreach (var fullChroma in new[] { false, true })
                {
                    var file = JpegWriter.Encode(new(width, height, noise), quality, fullChroma)!;
                    var back = Jpeg.Decode(file)!.Rgba;
                    if (width > 4) Assert.Equal(CorpusTests.BySkia(file).Rgba, back);
                    if (quality == 100 && fullChroma) Assert.InRange(noise.Zip(back, (a, b) => Math.Abs(a - b)).Max(), 0, 5);

                    byte[] colour = [(byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 255];
                    var flat = Jpeg.Decode(JpegWriter.Encode(new(width, height, [.. Enumerable.Range(0, width * height).SelectMany(_ => colour)]), quality, fullChroma)!)!.Rgba;
                    for (var i = 4; i < flat.Length; i++) Assert.Equal(flat[i - 4], flat[i]);
                    if (quality > 98) Assert.InRange(colour.Zip(flat, (a, b) => Math.Abs(a - b)).Max(), 0, 2);
                }
        }
    }

    [Fact]
    public void Extreme_pictures_survive()
    {
        // Chessboards of black and white push every coefficient to its limit; one flat colour leaves a single symbol in a table.
        foreach (var pattern in new Func<int, int, int>[] { (x, y) => (x + y & 1) * 255, (x, y) => (x & 1) * 255, (x, y) => (x / 8 + y / 8 & 1) * 255, (_, _) => 0, (_, _) => 255 })
            foreach (var quality in new[] { 1, 50, 100 })
            {
                var rgba = new byte[64 * 48 * 4];
                for (var i = 0; i < rgba.Length; i++) rgba[i] = i % 4 == 3 ? (byte)255 : (byte)pattern(i / 4 % 64, i / 256);
                var file = JpegWriter.Encode(new(64, 48, rgba), quality)!;
                var back = Jpeg.Decode(file)!;
                Assert.Equal(CorpusTests.BySkia(file).Rgba, back.Rgba);
                if (quality == 100) Assert.InRange(rgba.Zip(back.Rgba, (a, b) => Math.Abs(a - b)).Max(), 0, 4);
            }
        Assert.Null(JpegWriter.Encode(new(65_536, 1, new byte[65_536 * 4]), 80));
    }
}
