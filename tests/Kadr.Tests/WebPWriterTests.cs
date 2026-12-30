using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>The WebP files we write, read back by our decoder and by Skia as the judge.</summary>
public sealed class WebPWriterTests
{
    private static readonly string? Corpus = Environment.GetEnvironmentVariable("KADR_CORPUS");

    [Fact]
    public void Lossless_files_read_back_exactly_in_both_decoders()
    {
        var random = new Random(7);
        foreach (var colours in new[] { 1, 2, 3, 4, 5, 16, 17, 256, 257, 100_000 })
            foreach (var opaque in new[] { true, false })
                foreach (var (width, height) in new[] { (1, 1), (1, 9), (9, 1), (7, 5), (17, 16), (33, 20), (300, 40) })
                {
                    var set = Enumerable.Range(0, colours).Select(_ => (uint)random.NextInt64(1L << 32) | (opaque ? 0xFF000000 : 0)).ToArray();
                    Same(new(width, height, Fill(width, height, _ => set[random.Next(colours)])), $"{colours} colours, {width}×{height}, opaque: {opaque}");
                }
    }

    [Fact]
    public void Lossless_files_hold_repeats_slopes_and_long_stretches()
    {
        var random = new Random(3);
        var tile = Enumerable.Range(0, 4096).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();
        foreach (var (width, height) in new[] { (640, 90), (5, 3000), (129, 129), (3, 3) })
        {
            Same(new(width, height, Fill(width, height, i => 0xFF336699)), "one colour");
            Same(new(width, height, Fill(width, height, i => tile[i % width % 61 + i / width % 61 * 61])), "tiles");
            Same(new(width, height, Fill(width, height, i => 0xFF000000 | (uint)(i % width * 255 / width) << 16 | (uint)(i / width * 255 / height) << 8 | (uint)(i % width + i / width) % 256)), "slope");
            Same(new(width, height, Fill(width, height, i => i % 97 == 0 ? (uint)random.NextInt64(1L << 32) : 0xFF336699)), "specks");
            Same(new(width, height, Fill(width, height, i => (uint)(1.0 / (1 - random.NextDouble())) << 8)), "very uneven counts");
        }
    }

    [Fact]
    public void Lossless_files_hold_every_photo_of_the_corpus()
    {
        if (Corpus is null) Assert.Skip("KADR_CORPUS is not set.");
        var files = new[] { "kodak", "pngsuite" }.SelectMany(f => Directory.GetFiles(Path.Combine(Corpus, f), "*.png"));
        Parallel.ForEach(files, new() { MaxDegreeOfParallelism = 4 }, path => { if (Png.Decode(File.ReadAllBytes(path)) is { } picture) Same(picture, Path.GetFileName(path)); });
    }

    [Fact]
    public void Sides_beyond_the_format_give_null()
    {
        Assert.Null(WebP.EncodeLossless(new(16_385, 1, new byte[16_385 * 4])));
        Same(new(16_384, 1, Fill(16_384, 1, i => (uint)i * 77)), "the longest side");
    }

    private static byte[] Fill(int width, int height, Func<int, uint> pixel)
    {
        var rgba = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++) BitConverter.TryWriteBytes(rgba.AsSpan(i * 4), pixel(i));
        return rgba;
    }

    private static void Same(Pixels picture, string what)
    {
        var file = WebP.EncodeLossless(picture)!;
        var ours = WebP.Decode(file);
        Assert.True(ours is not null, $"{what}: we refuse our own file");
        Assert.True(ours.Rgba.AsSpan().SequenceEqual(picture.Rgba), $"{what}: we read something else");
        Assert.True(CorpusTests.BySkia(file).Rgba.AsSpan().SequenceEqual(picture.Rgba), $"{what}: Skia reads something else");
    }
}
