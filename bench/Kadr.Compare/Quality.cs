using System.Text;
using SkiaSharp;

namespace Kadr.Compare;

using Makers = IEnumerable<(string Name, Func<ILibrary> Create)>;

/// <summary>What the results are worth: a fast program that makes larger or worse files has not done the same work.</summary>
public static class Quality
{
    /// <summary>The results whose speed is measured, against the original shrunk by definition. The original has not been through JPEG.</summary>
    public static string OfResults(string[] names, Makers makers, byte[] upright, int width, int height, string input)
    {
        var text = new StringBuilder();
        var libraries = names.Select(n => (Name: n, Library: makers.Single(m => m.Name == n).Create())).ToArray();
        var photo = File.ReadAllBytes(Path.Combine(input, "photo.jpg"));
        foreach (var side in new[] { 480, 1920 })
        {
            var (w, h) = (width * side / height, side);
            var exact = new[] { false, true }.Select(linear => Judge.Shrink(upright, width, height, w, h, linear)).ToArray();
            text.Append($"{w}x{h} px | Resized as | Resize alone, dB | {string.Join(" | ", Work.All.Where(k => k.Sides is [var only] && only == side).Select(k => $"{k.Format}, KB | SSIM | dB"))} |\n".Insert(0, "| "));
            text.Append($"|{string.Concat(Enumerable.Repeat("---|", 3 + 3 * Work.All.Count(k => k.Sides is [var only] && only == side)))}\n");
            foreach (var (name, library) in libraries)
            {
                var plain = Shown.Of(library.Make(photo, side, Format.Png, 80));
                if ((plain.Width, plain.Height) != (w, h)) { text.Append($"| {name} | {plain.Width}x{plain.Height}, not {w}x{h} |\n"); continue; }
                // Some average the values of the file, others light. Both are right, so each is compared with what it aims at.
                var kind = Judge.Psnr(exact[1], plain.Rgba) > Judge.Psnr(exact[0], plain.Rgba) ? 1 : 0;
                text.Append($"| {name} | {(kind == 1 ? "light" : "values")} | {Judge.Psnr(exact[kind], plain.Rgba):F1} |");
                foreach (var work in Work.All.Where(k => k.Sides is [var only] && only == side))
                    try
                    {
                        var file = work.Run(library, name, photo)[0];
                        var shown = Shown.Of(file);
                        text.Append($" {file.Length / 1024.0:F1} | {Judge.Ssim(exact[kind], shown.Rgba, w, h):F4} | {Judge.Psnr(exact[kind], shown.Rgba):F1} |");
                    }
                    catch (NotSupportedException) { text.Append(" – | – | – |"); }
                text.Append('\n');
            }
            text.Append('\n');
        }
        text.Append("| Screenshot, lossless | KB | Every pixel the same |\n|---|---|---|\n");
        var screenshot = File.ReadAllBytes(Path.Combine(input, "screenshot.png"));
        var original = Shown.Of(screenshot).Rgba;
        foreach (var (name, library) in libraries)
        {
            var file = library.Make(screenshot, 0, Format.WebPLossless, 75);
            text.Append($"| {name} | {file.Length / 1024.0:F1} | {(Shown.Of(file).Rgba.AsSpan().SequenceEqual(original) ? "yes" : "no")} |\n");
        }
        return text.ToString();
    }

    /// <summary>The encoders alone, on the Kodak photos in their own size: how large are the files that look the same.</summary>
    public static string OfEncoders(string[] names, Makers makers, string[] kodak, bool precise)
    {
        int[] qualities = precise ? [20, 30, 40, 50, 60, 70, 75, 80, 85, 90, 94, 97] : [30, 50, 65, 80, 90, 96];
        double[] targets = [0.95, 0.97, 0.98];
        var photos = kodak.Select(File.ReadAllBytes).ToArray();
        var exact = photos.Select(p => Shown.Of(p)).Select(p => (p.Width, p.Height, Values: Judge.Exact(p.Rgba))).ToArray();
        var text = new StringBuilder();
        foreach (var format in new[] { Format.WebP, Format.Jpeg, Format.Avif })
        {
            text.Append($"| {format}, 24 photos | KB at quality 80 | SSIM at quality 80 | {string.Join(" | ", targets.Select(t => $"KB at SSIM {t}"))} | Quality like Kadr at 80 |\n|{string.Concat(Enumerable.Repeat("---|", 4 + targets.Length))}\n");
            double? likeKadr = null;
            foreach (var name in names)
            {
                var library = makers.Single(m => m.Name == name).Create();
                library.OneThread(); // the photos are already spread over the cores
                var points = new (double Size, double Ssim)[photos.Length, qualities.Length];
                try { library.Make(photos[0], 0, format, 80); }
                catch (NotSupportedException) { text.Append($"| {name} | cannot write it |{string.Concat(Enumerable.Repeat(" |", 2 + targets.Length))}\n"); continue; }
                Parallel.For(0, photos.Length * qualities.Length, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
                {
                    var (p, q) = (i / qualities.Length, i % qualities.Length);
                    var file = library.Make(photos[p], 0, format, qualities[q]);
                    points[p, q] = (Math.Log(file.Length), Judge.Ssim(exact[p].Values, Shown.Of(file).Rgba, exact[p].Width, exact[p].Height));
                });
                Console.Error.WriteLine($"{format} by {name}: done");
                var all = Enumerable.Range(0, photos.Length).ToArray();
                var at80 = Array.IndexOf(qualities, 80);
                var mean = qualities.Select((_, q) => all.Average(p => points[p, q].Ssim)).ToArray();
                if (name == "Kadr") likeKadr = mean[at80];
                text.Append($"| {name} | {all.Sum(p => Math.Exp(points[p, at80].Size)) / 1024:F0} | {mean[at80]:F4} |");
                foreach (var target in targets)
                    text.Append($" {all.Sum(p => Math.Exp(Between([.. qualities.Select((_, q) => points[p, q].Ssim)], [.. qualities.Select((_, q) => points[p, q].Size)], target))) / 1024:F0} |");
                text.Append(likeKadr is { } like ? $" {Between(mean, [.. qualities.Select(q => (double)q)], like):F0} |\n" : " |\n");
            }
            text.Append('\n');
        }
        // SSIM does not see colours, so a file that keeps more of them only looks larger in the table.
        foreach (var quality in new[] { 80, 90, 94 })
            text.Append($"Colours in a JPEG at quality {quality}: {string.Join(", ", names.Select(n => $"{n} {Colours(makers.Single(m => m.Name == n).Create().Make(photos[0], 0, Format.Jpeg, quality))}"))}\n\n");
        return text.ToString();
    }

    // How many samples of luma there are for one of colour, from the header of the frame.
    private static string Colours(byte[] jpeg)
    {
        for (var at = 2; at + 12 < jpeg.Length; at += 2 + (jpeg[at + 2] << 8 | jpeg[at + 3]))
            if (jpeg[at + 1] is >= 0xC0 and <= 0xC2)
                return (jpeg[at + 11], jpeg[at + 14]) switch { (0x22, 0x11) => "4:2:0", (0x21, 0x11) => "4:2:2", (0x11, 0x11) => "4:4:4", var (luma, colour) => $"{luma:X2}/{colour:X2}" };
        return "?";
    }

    // On the line through the two nearest points; beyond the ends, on the line through the last two.
    public static double Between(double[] at, double[] value, double wanted)
    {
        var next = Math.Clamp(Array.FindIndex(at, a => a >= wanted) is >= 0 and var found ? found : at.Length - 1, 1, at.Length - 1);
        return value[next - 1] + (wanted - at[next - 1]) / (at[next] - at[next - 1]) * (value[next] - value[next - 1]);
    }
}
