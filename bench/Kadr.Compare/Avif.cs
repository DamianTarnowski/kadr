using System.Text;
using ImageMagick;
using ImageMagick.Formats;
using NetVips;

namespace Kadr.Compare;

/// <summary>
/// How long an AVIF takes depends most of all on how hard the encoder tries. NetVips and Magick.NET both have libaom, by default at effort 4 (which is speed 5) and at speed 6, and can be told
/// to hurry. So: all their faster settings, each at the quality that gives the same SSIM.
/// </summary>
public static class Avif
{
    public static string Table(string[] kodak, string[] libraries)
    {
        const double target = 0.95;
        double[] qualities = [30, 45, 62, 80, 92];
        NetVips.NetVips.Concurrency = 1;
        Cache.Max = 0;
        var kadr = new WithKadr();
        // Every third photo is enough here, one after another, because the time is measured as well.
        var photos = kodak.Where((_, i) => i % 3 == 0).Select(Pictures.Plain).Select(f => (File: f, Pixels: Shown.Of(f))).ToArray();
        var exact = photos.Select(p => Judge.Exact(p.Pixels.Rgba)).ToArray();
        var encoders = new List<(string Name, Func<int, int, byte[]> Encode)> { ("Kadr", (photo, quality) => kadr.Make(photos[photo].File, 0, Format.Avif, quality)) };
        foreach (var effort in new[] { 4, 3, 2, 1, 0 })
            encoders.Add(($"NetVips, effort {effort}{(effort == 4 ? " (default)" : "")}", (photo, quality) =>
            {
                using var image = NetVips.Image.NewFromBuffer(photos[photo].File, access: Enums.Access.Sequential);
                return image.HeifsaveBuffer(q: quality, compression: Enums.ForeignHeifCompression.Av1, effort: effort, keep: Enums.ForeignKeep.None);
            }));
        foreach (var speed in new[] { 6, 7, 8, 9 })
            encoders.Add(($"Magick.NET, speed {speed}{(speed == 6 ? " (default)" : "")}", (photo, quality) =>
            {
                using var image = new MagickImage(photos[photo].File) { Quality = (uint)quality };
                image.Settings.SetDefines(new HeicWriteDefines { Speed = speed });
                return image.ToByteArray(MagickFormat.Avif);
            }));
        encoders.RemoveAll(row => !libraries.Contains(row.Name.Split(',')[0]));
        if (encoders.Count == 0) throw new InvalidOperationException("No selected library supports the AVIF effort table.");
        var text = new StringBuilder($"| AVIF, {photos.Length} photos | Estimated KiB at SSIM {target} | Estimated CPU time for one photo of 0.4 Mpx, ms |\n|---|---|---|\n");
        foreach (var (name, encode) in encoders)
        {
            // As in Speed: only Kadr is compiled while it runs.
            for (var i = 0; i < (name == "Kadr" ? 40 : 2); i++) encode(i % photos.Length, 62);
            double size = 0, time = 0;
            for (var photo = 0; photo < photos.Length; photo++)
            {
                var (sizes, times, ssim) = (new double[qualities.Length], new double[qualities.Length], new double[qualities.Length]);
                for (var q = 0; q < qualities.Length; q++)
                {
                    byte[] file = [];
                    times[q] = double.MaxValue;
                    for (var run = 0; run < 2; run++)
                    {
                        var before = Environment.CpuUsage.TotalTime;
                        file = encode(photo, (int)qualities[q]);
                        times[q] = Math.Min(times[q], (Environment.CpuUsage.TotalTime - before).TotalMilliseconds);
                    }
                    (sizes[q], ssim[q]) = (Math.Log(file.Length), Judge.Ssim(exact[photo], Shown.Of(file).Rgba, photos[photo].Pixels.Width, photos[photo].Pixels.Height));
                }
                if (Quality.Between(ssim, sizes, target) is not { } bytes || Quality.Between(ssim, times, target) is not { } spent) throw new InvalidDataException($"{name} does not come near {target} with these qualities.");
                size += Math.Exp(bytes) / 1024;
                time += spent / photos.Length;
            }
            Console.Error.WriteLine($"{name}: done");
            text.Append($"| {name} | {size:F0} | {time:F0} |\n");
        }
        return text.ToString();
    }
}
