using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>
/// Every file of a folder against Skia, pixel by pixel. Set KADR_CORPUS to a folder with PngSuite in <c>pngsuite</c> and the output of
/// <c>eng/make_corpus.py</c> next to it.
/// The files of libwebp-test-data can join the <c>webp</c> folder. Set KADR_REPORT to a file to get the numbers of every group.
/// </summary>
public sealed class CorpusTests
{
    private static readonly string? Corpus = Environment.GetEnvironmentVariable("KADR_CORPUS");

    // The largest difference of one channel that rounding alone can explain.
    [Theory]
    [InlineData("pngsuite", 1), InlineData("kodak", 0), InlineData("bmp", 0), InlineData("gif", 0), InlineData("jpeg", 0), InlineData("webp", 0)]
    public void Decoders_agree_with_skia(string folder, int allowed)
    {
        if (Corpus is null || !Directory.Exists(Path.Combine(Corpus, folder))) Assert.Skip("KADR_CORPUS is not set.");
        var groups = new System.Collections.Concurrent.ConcurrentDictionary<string, (int Files, int Worst, double Mean)>();
        var problems = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.ForEach(Directory.GetFiles(Path.Combine(Corpus, folder)).Where(p => Path.GetExtension(p) is ".png" or ".jpg" or ".bmp" or ".gif" or ".webp"),
            new ParallelOptions { MaxDegreeOfParallelism = 4 }, path =>
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var group = folder == "pngsuite" ? "all" : name.Contains('-') ? name[(name.IndexOf('-') + 1)..] : "plain";
            var file = File.ReadAllBytes(path);
            var ours = Decode(file);
            if (folder == "pngsuite" && name.StartsWith('x')) { if (ours is not null) problems.Add($"{name}: damaged on purpose, but accepted"); return; }
            if (ours is null) { problems.Add($"{name}: refused"); return; }
            var (skia, width, height) = BySkia(file);
            if ((width, height) != (ours.Width, ours.Height)) { problems.Add($"{name}: size"); return; }
            var (worst, sum) = (0, 0L);
            for (var i = 0; i < skia.Length; i++)
            {
                if ((i & 3) != 3 && skia[i | 3] == 0 && ours.Rgba[i | 3] == 0) continue; // colour under full transparency does not matter
                var difference = Math.Abs(skia[i] - ours.Rgba[i]);
                (worst, sum) = (Math.Max(worst, difference), sum + difference);
            }
            var mean = sum / (skia.Length * 0.75);
            groups.AddOrUpdate(group, (1, worst, mean), (_, g) => (g.Files + 1, Math.Max(g.Worst, worst), g.Mean + mean));
            if (worst > allowed) problems.Add($"{name}: differs by {worst}, {mean:F3} on average");
        });
        if (Environment.GetEnvironmentVariable("KADR_REPORT") is { } report)
            lock (typeof(CorpusTests)) File.AppendAllLines(report, groups.OrderBy(g => g.Key).Select(g => $"{folder,-9} {g.Key,-22} files {g.Value.Files,4}  worst {g.Value.Worst,3}  mean {g.Value.Mean / g.Value.Files:F4}"));
        Assert.True(problems.IsEmpty, $"{problems.Count} problems: {string.Join("; ", problems.Order().Take(12))}");
    }

    internal static Pixels? Decode(byte[] file) => PhotoHeader.DetectFormat(file) switch
    {
        PhotoFormat.Jpeg => Jpeg.Decode(file),
        PhotoFormat.Png => Png.Decode(file),
        PhotoFormat.Bmp => Bmp.Decode(file),
        PhotoFormat.Gif => Gif.Decode(file),
        PhotoFormat.WebP => WebP.Decode(file),
        PhotoFormat.Avif => Avif.Decode(file, 64_000_000, out _),
        PhotoFormat.Tiff => Tiff.Decode(file, TiffPages.Of(file).First, false, 64_000_000, out _),
        _ => null,
    };

    internal static (byte[] Rgba, int Width, int Height) BySkia(byte[] file)
    {
        using var codec = SKCodec.Create(new MemoryStream(file));
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul); // no colour space: raw values
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, out var pixels));
        return (pixels, info.Width, info.Height);
    }
}
