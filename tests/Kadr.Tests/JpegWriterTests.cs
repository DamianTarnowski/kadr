using Kadr.Codecs;
using Xunit;

namespace Kadr.Tests;

public sealed class JpegWriterTests
{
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
