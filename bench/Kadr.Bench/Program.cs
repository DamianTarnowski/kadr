// Kadr against ImageSharp and Skia on the same files. Usage: Kadr.Bench CORPUS. Every figure is the best of several runs on one thread.
using System.Diagnostics;
using Kadr;
using Kadr.Codecs;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SkiaSharp;

Configuration.Default.MaxDegreeOfParallelism = 1;
var corpus = args[0];
var kodak = Directory.GetFiles(Path.Combine(corpus, "kodak"), "*.png").Order().Take(8).Select(File.ReadAllBytes).ToArray();

// Twelve megapixels, the size of a phone photo, stitched from the test photos.
using var big = new SKBitmap(new SKImageInfo(4032, 3024, SKColorType.Rgba8888, SKAlphaType.Opaque));
using (var canvas = new SKCanvas(big))
    for (var i = 0; i < 48; i++)
    {
        using var part = SKBitmap.Decode(kodak[i * 5 % 8]);
        using var image = SKImage.FromBitmap(part);
        canvas.DrawImage(image, i % 6 * 700, i / 6 * 400, new SKSamplingOptions(SKFilterMode.Linear), null);
    }
var baseline = Jpeg(big, 88);
var bigPng = big.Encode(SKEncodedImageFormat.Png, 100).ToArray();
var progressive = Directory.GetFiles(Path.Combine(corpus, "jpeg"), "*-420-progressive.jpg").Order().Take(8).Select(File.ReadAllBytes).ToArray();

Console.WriteLine($"{"",-42}{"Kadr",10}{"ImageSharp",12}{"Skia",10}");
Row("JPEG 12 Mpx, decode", () => Kadr.Codecs.Jpeg.Decode(baseline), () => Load(baseline), () => Skia(baseline));
Row("JPEG progressive, 8 photos, decode", () => Each(progressive, f => Kadr.Codecs.Jpeg.Decode(f)), () => Each(progressive, Load), () => Each(progressive, Skia));
Row("PNG 12 Mpx, decode", () => Png.Decode(bigPng), () => Load(bigPng), () => Skia(bigPng));
Row("PNG, 8 photos, decode", () => Each(kodak, f => Png.Decode(f)), () => Each(kodak, Load), () => Each(kodak, Skia));
var raw = Png.Decode(kodak[0])!;
using var same = Image.LoadPixelData<Rgba32>(raw.Rgba, raw.Width, raw.Height);
using var sameSkia = SKBitmap.Decode(kodak[0]);
int ours = 0, theirs = 0, skias = 0;
Row("PNG 0.4 Mpx, encode", () => ours = Png.Encode(raw).Length, () => { using var to = new MemoryStream(); same.Save(to, new PngEncoder()); theirs = (int)to.Length; }, () => skias = sameSkia.Encode(SKEncodedImageFormat.Png, 100).ToArray().Length);
Console.WriteLine($"{"  its size, KB",-42}{ours / 1024,10}{theirs / 1024,12}{skias / 1024,10}");
Row("Thumbnail: JPEG 12 Mpx to WebP 480", () => Photo.Process(baseline, new() { Width = 480, Height = 480, Quality = 78 }), () => Thumbnail(baseline, 480), null);
Row("Thumbnail: JPEG 12 Mpx to WebP 1920", () => Photo.Process(baseline, new() { Width = 1920, Quality = 78 }), () => Thumbnail(baseline, 1920), null);

static byte[] Jpeg(SKBitmap bitmap, int quality) => bitmap.Encode(SKEncodedImageFormat.Jpeg, quality).ToArray();
static void Each(byte[][] files, Action<byte[]> run) { foreach (var file in files) run(file); }
static void Load(byte[] file) { using var image = Image.Load<Rgba32>(file); }
static void Skia(byte[] file)
{
    using var codec = SKCodec.Create(new MemoryStream(file));
    codec.GetPixels(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul), out _);
}
static void Thumbnail(byte[] file, int side)
{
    using var image = Image.Load<Rgba32>(file);
    image.Mutate(x => x.AutoOrient().Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new(side, side) }));
    using var to = new MemoryStream();
    image.Save(to, new WebpEncoder { Quality = 78 });
}
static void Row(string name, Action kadr, Action imageSharp, Action? skia) =>
    Console.WriteLine($"{name + ", ms",-42}{Best(kadr),10:F0}{Best(imageSharp),12:F0}{(skia is null ? "" : Best(skia).ToString("F0")),10}");
static double Best(Action run)
{
    var best = double.MaxValue;
    var started = Stopwatch.GetTimestamp();
    for (var i = 0; i < 40 && (i < 4 || Stopwatch.GetElapsedTime(started).TotalSeconds < 1.5); i++)
    {
        var from = Stopwatch.GetTimestamp();
        run();
        best = Math.Min(best, Stopwatch.GetElapsedTime(from).TotalMilliseconds);
    }
    return best;
}
