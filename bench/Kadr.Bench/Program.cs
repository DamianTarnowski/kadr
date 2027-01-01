// Kadr against ImageSharp and Skia on the same files. Usage: Kadr.Bench CORPUS [--quality | --lossless | --lossy | --only TEXT | --file PHOTO] [--cpu]. Every figure is the best of several runs on one thread.
// With --cpu it is the processor time of the whole process, for a machine that has other work too. Windows counts that in steps of 16 ms.
using System.Diagnostics;
using Kadr;
using Kadr.Codecs;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SkiaSharp;

Configuration.Default.MaxDegreeOfParallelism = 1;
var cpu = args.Contains("--cpu");
var corpus = args[0];
var only = args.Length > 2 && args[1] == "--only" ? args[2] : "";
if (args.Contains("--quality")) { Quality(); return; }
if (args.Contains("--lossless")) { Lossless(); return; }
if (args.Contains("--lossy")) { Lossy(); return; }
if (args.Length > 2 && args[1] == "--file")
{
    var photo = File.ReadAllBytes(args[2]);
    Console.WriteLine($"{"",-42}{"Kadr",10}{"ImageSharp",12}{"Skia",10}");
    Row("Colour profile, read", () => Colour.Of(photo, PhotoHeader.DetectFormat(photo)!.Value), null, null);
    foreach (var side in new[] { 480, 1920 }) Row($"Thumbnail to JPEG {side}", () => Photo.Process(photo, new() { Width = side, Height = side, Quality = 80, Output = PhotoOutput.Jpeg }), () => Thumbnail(photo, side, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = 80 }), null);
    Row("Whole, in sRGB, to PNG", () => Photo.Process(photo, new() { Output = PhotoOutput.Png }), null, null);
    Row("Decode to sRGB", null, null, () => SkiaInSrgb(photo));
    return;
}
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
var lossy = big.Encode(SKEncodedImageFormat.Webp, 80).ToArray();
var lossless = Directory.GetFiles(Path.Combine(corpus, "kodak"), "*.png").Order().Take(4).Select(p =>
{
    using var bitmap = SKBitmap.Decode(p);
    using var pixels = bitmap.PeekPixels();
    return pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 60))!.ToArray();
}).ToArray();
Row("WebP 12 Mpx, decode", () => WebP.Decode(lossy), () => Load(lossy), () => Skia(lossy));
Row("WebP lossless, 4 photos, decode", () => Each(lossless, f => WebP.Decode(f)), () => Each(lossless, Load), () => Each(lossless, Skia));
var raw = Png.Decode(kodak[0])!;
using var same = Image.LoadPixelData<Rgba32>(raw.Rgba, raw.Width, raw.Height);
using var sameSkia = SKBitmap.Decode(kodak[0]);
int ours = 0, theirs = 0, skias = 0;
Row("PNG 0.4 Mpx, encode", () => ours = Png.Encode(raw).Length, () => { using var to = new MemoryStream(); same.Save(to, new PngEncoder()); theirs = (int)to.Length; }, () => skias = sameSkia.Encode(SKEncodedImageFormat.Png, 100).ToArray().Length);
if (ours > 0) Console.WriteLine($"{"  its size, KB",-42}{ours / 1024,10}{theirs / 1024,12}{skias / 1024,10}");
Row("JPEG 0.4 Mpx, encode", () => JpegWriter.Encode(raw, 80), () => { using var to = new MemoryStream(); same.Save(to, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = 80 }); }, () => sameSkia.Encode(SKEncodedImageFormat.Jpeg, 80).ToArray());
Row("Thumbnail: JPEG 12 Mpx to JPEG 1920", () => Photo.Process(baseline, new() { Width = 1920, Quality = 80, Output = PhotoOutput.Jpeg }), () => Thumbnail(baseline, 1920, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = 80 }), null);
Row("Thumbnail: JPEG 12 Mpx to WebP 480", () => Photo.Process(baseline, new() { Width = 480, Height = 480, Quality = 78 }), () => Thumbnail(baseline, 480, new WebpEncoder { Quality = 78 }), null);
Row("Thumbnail: JPEG 12 Mpx to WebP 1920", () => Photo.Process(baseline, new() { Width = 1920, Quality = 78 }), () => Thumbnail(baseline, 1920, new WebpEncoder { Quality = 78 }), null);

// The same quality setting in all three encoders: how big are the files, how far from the original, how long did it take.
void Quality()
{
    var photos = Directory.GetFiles(Path.Combine(corpus, "kodak"), "*.png").Order().Select(p => Png.Decode(File.ReadAllBytes(p))!).ToArray();
    Console.WriteLine($"{"JPEG, 24 photos",-18}{"KB",8}{"dB",8}{"ms",8}");
    foreach (var quality in new[] { 60, 75, 85, 92 })
        foreach (var (name, encode) in new (string, Func<Pixels, byte[]>)[]
        {
            ("Kadr 4:2:0", p => JpegWriter.Encode(p, quality)!),
            ("ImageSharp 4:2:0", p => { using var image = Image.LoadPixelData<Rgba32>(p.Rgba, p.Width, p.Height); using var to = new MemoryStream(); image.Save(to, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = quality, ColorType = SixLabors.ImageSharp.Formats.Jpeg.JpegEncodingColor.YCbCrRatio420 }); return to.ToArray(); }),
            ("Skia 4:2:0", p => { using var image = SKImage.FromPixelCopy(new SKImageInfo(p.Width, p.Height, SKColorType.Rgba8888, SKAlphaType.Opaque), p.Rgba); return image.Encode(SKEncodedImageFormat.Jpeg, quality).ToArray(); }),
            ("Kadr 4:4:4", p => JpegWriter.Encode(p, quality, fullChroma: true)!),
        })
        {
            long bytes = 0;
            double noise = 0, time = 0;
            for (var i = 0; i < Warm; i++) encode(photos[i % photos.Length]);
            foreach (var photo in photos)
            {
                byte[] file = [];
                time += Enumerable.Range(0, 4).Min(_ => { var from = Now(); file = encode(photo); return Now() - from; });
                var back = Kadr.Codecs.Jpeg.Decode(file)!.Rgba;
                double sum = 0;
                for (var i = 0; i < back.Length; i++) sum += (back[i] - photo.Rgba[i]) * (back[i] - photo.Rgba[i]);
                noise += 10 * Math.Log10(255 * 255 / (sum / (back.Length * 0.75)));
                bytes += file.Length;
            }
            Console.WriteLine($"{quality} {name,-18}{bytes / 1024,5}{noise / photos.Length,8:F2}{time,8:F0}");
        }
}

// Lossy WebP at the same quality setting. As the encoders do not mean the same by it, the last column tells how much larger a file is than one of libwebp with the same error.
void Lossy()
{
    var photos = Directory.GetFiles(Path.Combine(corpus, "kodak"), "*.png").Order().Select(p => Png.Decode(File.ReadAllBytes(p))!).ToArray();
    var curves = new (double Size, double Noise)[photos.Length][];
    Parallel.For(0, photos.Length, i => curves[i] = [.. Enumerable.Range(2, 19).Select(q => BySkia(photos[i], q * 5)).Select(f => (Math.Log(f.Length), Noise(photos[i], f)))]);
    Console.WriteLine($"{"WebP, 24 photos",-18}{"KB",8}{"dB",8}{"ms",8}{"at the same dB",18}");
    foreach (var quality in new[] { 50, 75, 85, 92 })
        foreach (var (name, encode) in new (string, Func<Pixels, byte[]>)[]
        {
            ("Kadr", p => WebP.EncodeLossy(p, quality)!),
            ("ImageSharp", p => { using var image = Image.LoadPixelData<Rgba32>(p.Rgba, p.Width, p.Height); using var to = new MemoryStream(); image.Save(to, new WebpEncoder { FileFormat = WebpFileFormatType.Lossy, Quality = quality }); return to.ToArray(); }),
            ("Skia (libwebp)", p => BySkia(p, quality)),
        })
        {
            if (args.Contains("--ours") && name != "Kadr") continue;
            var (files, time) = All(photos, encode);
            double noise = 0, larger = 0;
            for (var i = 0; i < files.Length; i++)
            {
                var own = Noise(photos[i], files[i]);
                var next = Array.FindIndex(curves[i], c => c.Noise >= own);
                next = next < 0 ? curves[i].Length - 1 : Math.Max(next, 1);
                var (a, b) = (curves[i][next - 1], curves[i][next]);
                noise += own / files.Length;
                larger += (Math.Log(files[i].Length) - a.Size - (own - a.Noise) / (b.Noise - a.Noise) * (b.Size - a.Size)) / files.Length;
            }
            Console.WriteLine($"{quality} {name,-15}{files.Sum(f => (long)f.Length) / 1024,8}{noise,8:F2}{time,8:F0}{(Math.Exp(larger) - 1) * 100,16:+0.0;-0.0} %");
        }

    static double Noise(Pixels photo, byte[] file)
    {
        var back = WebP.Decode(file)!.Rgba;
        double sum = 0;
        for (var i = 0; i < back.Length; i++) sum += (back[i] - photo.Rgba[i]) * (back[i] - photo.Rgba[i]);
        return 10 * Math.Log10(255 * 255 / (sum / (back.Length * 0.75)));
    }

    static byte[] BySkia(Pixels p, int quality)
    {
        using var image = SKImage.FromPixelCopy(new SKImageInfo(p.Width, p.Height, SKColorType.Rgba8888, SKAlphaType.Opaque), p.Rgba);
        return image.Encode(SKEncodedImageFormat.Webp, quality).ToArray();
    }
}

// Lossless files of all encoders: size and time, for photos and for a drawn screen with text.
void Lossless()
{
    var photos = Directory.GetFiles(Path.Combine(corpus, "kodak"), "*.png").Order().Select(p => Png.Decode(File.ReadAllBytes(p))!).ToArray();
    foreach (var (what, pictures) in new[] { ("24 photos", photos), ("a screen", [File.Exists(Path.Combine(corpus, "screen.png")) ? Png.Decode(File.ReadAllBytes(Path.Combine(corpus, "screen.png")))! : Screen()]) })
    {
        Console.WriteLine($"{what,-22}{"KB",8}{"ms",8}");
        foreach (var (name, encode) in new (string, Func<Pixels, byte[]>)[]
        {
            ("Kadr WebP", p => WebP.EncodeLossless(p)!),
            ("libwebp, effort 0", p => BySkia(p, 0)),
            ("libwebp, effort 60", p => BySkia(p, 60)),
            ("libwebp, effort 100", p => BySkia(p, 100)),
            ("ImageSharp WebP", p => { using var image = Image.LoadPixelData<Rgba32>(p.Rgba, p.Width, p.Height); using var to = new MemoryStream(); image.Save(to, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless }); return to.ToArray(); }),
            ("Kadr PNG", p => Png.Encode(p)),
        })
        {
            if (args.Contains("--ours") && !name.StartsWith("Kadr WebP")) continue;
            var (files, time) = All(pictures, encode);
            var exact = files.Zip(pictures).All(f => (name.EndsWith("PNG") ? Png.Decode(f.First) : WebP.Decode(f.First))!.Rgba.AsSpan().SequenceEqual(f.Second.Rgba));
            Console.WriteLine($"{name,-22}{files.Sum(f => (long)f.Length) / 1024.0,8:F1}{time,8:F0}{(exact ? "" : "  not lossless!")}");
        }
    }

    static byte[] BySkia(Pixels p, int effort)
    {
        using var image = SKImage.FromPixelCopy(new SKImageInfo(p.Width, p.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul), p.Rgba);
        using var pixels = image.PeekPixels();
        return pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, effort))!.ToArray();
    }

    static Pixels Screen()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(1280, 800, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(246, 247, 249));
        using var paint = new SKPaint { IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 15);
        paint.Shader = SKShader.CreateLinearGradient(new(0, 0), new(1280, 0), [new(30, 60, 120), new(60, 140, 200)], SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, 1280, 56, paint);
        paint.Shader = null;
        for (var i = 0; i < 12; i++)
        {
            paint.Color = SKColors.White;
            canvas.DrawRoundRect(24 + i % 3 * 416, 80 + i / 3 * 178, 392, 160, 10, 10, paint);
            for (var line = 0; line < 6; line++)
            {
                paint.Color = line == 0 ? new(20, 24, 32) : new(90, 96, 110);
                canvas.DrawText($"Row {i * 7 + line}: amount {i * 137 % 991 + line * 13},{line}5 for item {(char)('A' + i)}{line}", 40 + i % 3 * 416, 108 + i / 3 * 178 + line * 22, SKTextAlign.Left, font, paint);
            }
        }
        return new(1280, 800, bitmap.GetPixelSpan().ToArray());
    }
}

static byte[] Jpeg(SKBitmap bitmap, int quality) => bitmap.Encode(SKEncodedImageFormat.Jpeg, quality).ToArray();
static void Each(byte[][] files, Action<byte[]> run) { foreach (var file in files) run(file); }
static void Load(byte[] file) { using var image = Image.Load<Rgba32>(file); }
static void Skia(byte[] file)
{
    using var codec = SKCodec.Create(new MemoryStream(file));
    codec.GetPixels(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul), out _);
}
static void SkiaInSrgb(byte[] file)
{
    using var srgb = SKColorSpace.CreateSrgb();
    using var codec = SKCodec.Create(new MemoryStream(file));
    codec.GetPixels(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul, srgb), out _);
}
static void Thumbnail(byte[] file, int side, SixLabors.ImageSharp.Formats.IImageEncoder encoder)
{
    // With the size it needs the library reads a JPEG small, which is a good deal faster.
    using var image = Image.Load<Rgba32>(new DecoderOptions { TargetSize = new(side, side), Sampler = KnownResamplers.Bicubic }, file);
    image.Mutate(x => x.AutoOrient().Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new(side, side) }));
    using var to = new MemoryStream();
    image.Save(to, encoder);
}
void Row(string name, Action? kadr, Action? imageSharp, Action? skia)
{
    if (name.Contains(only)) Console.WriteLine($"{name + ", ms",-42}{Time(kadr),10}{Time(imageSharp),12}{Time(skia),10}");
    string Time(Action? run) => run is null ? "" : Best(run).ToString("F0");
}
double Best(Action run)
{
    var best = double.MaxValue;
    for (var i = 0; i < Warm; i++)
    {
        var from = Now();
        run();
        best = Math.Min(best, Now() - from);
    }
    return best;
}
// The files, and the sum of the shortest times of three.
(byte[][] Files, double Time) All(Pixels[] pictures, Func<Pixels, byte[]> encode)
{
    var (files, times) = (new byte[pictures.Length][], new double[pictures.Length]);
    times.AsSpan().Fill(double.MaxValue);
    for (var i = 0; i < Warm; i++) encode(pictures[i % pictures.Length]);
    for (var round = 0; round < 3; round++)
        for (var i = 0; i < files.Length; i++)
        {
            var from = Now();
            files[i] = encode(pictures[i]);
            times[i] = Math.Min(times[i], Now() - from);
        }
    return (files, times.Sum());
}
double Now() => cpu ? Environment.CpuUsage.TotalTime.TotalMilliseconds : Stopwatch.GetElapsedTime(0).TotalMilliseconds;

// .NET compiles a method for good after thirty calls, and some are called once for a photo. With fewer runs the libraries in C# look slower than they are.
partial class Program { private const int Warm = 60; }
