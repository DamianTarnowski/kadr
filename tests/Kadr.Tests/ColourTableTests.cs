using System.Buffers.Binary;
using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>
/// Profiles with tables. Those made here describe colours known from a formula, so there is an exact answer. Skia is asked as well, but only where it
/// follows the specification: it reads 16-bit Lab of the older kind and tables that lead to XYZ in another way than Little CMS and this library do.
/// </summary>
public sealed class ColourTableTests
{
    private static readonly string? Corpus = Environment.GetEnvironmentVariable("KADR_CORPUS");

    [Theory]
    [InlineData("mft1", "CMYK", "Lab ", true), InlineData("mft2", "CMYK", "Lab ", false), InlineData("mAB1", "CMYK", "Lab ", true), InlineData("mAB2", "CMYK", "Lab ", true)]
    [InlineData("mft2", "CMYK", "XYZ ", false), InlineData("mAB2", "CMYK", "XYZ ", false)]
    [InlineData("mft1", "RGB ", "Lab ", true), InlineData("mft2", "RGB ", "Lab ", false), InlineData("mAB2", "RGB ", "Lab ", true), InlineData("mAB2", "RGB ", "XYZ ", false)]
    [InlineData("mAB0", "RGB ", "XYZ ", false)]
    public void Tables_give_the_colours_they_describe(string kind, string channels, string target, bool askSkia)
    {
        var profile = Profile(kind, channels, target);
        foreach (var file in channels == "CMYK" ? [Inks(profile, ycck: false), Inks(profile, ycck: true)] : (byte[][])[Rgb(profile)])
        {
            var (stored, ours) = Both(file);
            var exact = (byte[])stored.Clone();
            for (var i = 0; i < exact.Length; i += 4) Exact(kind, stored.AsSpan(i, channels.Trim().Length)).CopyTo(exact, i);
            AssertClose(exact, ours, kind == "mft1" ? 6 : 3, 0.6, "the formula"); // that kind keeps Lab in whole steps
            if (askSkia) AssertClose(BySkia(file), ours, 3, 0.3, "Skia");
            // The whole way gives the same, and a small photo has the same middle.
            Assert.Equal(ours, Png.Decode(Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = PhotoOutput.Png })).Bytes)!.Rgba);
            var small = Png.Decode(Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Width = 40, Output = PhotoOutput.Png })).Bytes)!.Rgba;
            for (var c = 0; c < 3; c++) Assert.Equal(Mean(ours, c), Mean(small, c), 2.0);
        }
    }

    /// <summary>
    /// The pairs are made by <c>eng/make_corpus.py</c> from the profiles in the <c>icc</c> folder: a JPEG, and what Little CMS makes of it. It blends the first
    /// ink apart from the others, which shows in a few nearly black mixtures that no printer would use.
    /// </summary>
    [Fact]
    public void Profiles_of_printers_agree_with_little_cms()
    {
        if (Corpus is null || !Directory.Exists(Path.Combine(Corpus, "icc"))) Assert.Skip("KADR_CORPUS has no icc folder.");
        var files = Directory.GetFiles(Path.Combine(Corpus, "icc"), "*.jpg");
        Assert.NotEmpty(files);
        foreach (var path in files) AssertClose(Png.Decode(File.ReadAllBytes(Path.ChangeExtension(path, ".png")))!.Rgba, Both(File.ReadAllBytes(path)).Ours, 6, 0.2, Path.GetFileName(path), stray: 0.005);
    }

    [Theory, InlineData(1, 188), InlineData(2.2, 128), InlineData(1.8, 146)]
    public void A_profile_may_say_a_single_power(double power, byte middle)
    {
        var whole = (int)Math.Round(power * 256);
        var colour = Colour.OfProfile(Whole("GRAY", "XYZ ", "kTRC", [.. "curv"u8, 0, 0, 0, 0, 0, 0, 0, 1, (byte)(whole >> 8), (byte)whole, 0, 0]));
        var picture = new Pixels(3, 1, [0, 0, 0, 255, 128, 128, 128, 255, 255, 255, 255, 255]);
        colour?.Apply(picture);
        Assert.InRange(picture.Rgba[4], middle - 1, middle + 1);
        Assert.Equal((0, 255), (picture.Rgba[0], picture.Rgba[8]));
    }

    [Fact]
    public void Grey_in_lab_is_a_scale_of_lightness()
    {
        var colour = Colour.OfProfile(Whole("GRAY", "Lab ", "kTRC", [.. "curv"u8, 0, 0, 0, 0, 0, 0, 0, 0]));
        var picture = new Pixels(3, 1, [0, 0, 0, 255, 128, 128, 128, 255, 255, 255, 255, 255]);
        Assert.IsAssignableFrom<Colour>(colour).Apply(picture);
        Assert.Equal([0, 0, 0, 255, 119, 119, 119, 255, 255, 255, 255, 255], picture.Rgba); // L* of 50.2 is 119 in sRGB
    }

    [Fact]
    public void A_curve_of_an_unknown_kind_is_not_read()
    {
        Assert.Same(Colour.Unknown, Colour.OfProfile(Whole("GRAY", "XYZ ", "kTRC", [.. "para"u8, 0, 0, 0, 0, 0, 9, 0, 0, .. new byte[600]])));
    }

    [Fact]
    public void A_profile_for_other_channels_is_ignored()
    {
        // As if there was none, in both directions.
        var (inks, rgb) = (Inks(null, ycck: false), Rgb(null));
        Assert.Null(Colour.Of(Inks(Profile("mft1", "RGB ", "Lab "), ycck: false), PhotoFormat.Jpeg));
        Assert.Null(Colour.Of(Rgb(Profile("mft1", "CMYK", "Lab ")), PhotoFormat.Jpeg));
        var request = new PhotoRequest { Output = PhotoOutput.Png };
        Assert.Equal(Done(inks), Done(Inks(Profile("mft1", "RGB ", "Lab "), ycck: false)));
        Assert.Equal(Done(rgb), Done(Rgb(Profile("mft1", "CMYK", "Lab "))));

        byte[] Done(byte[] file) => Assert.IsType<PhotoResult.Done>(Photo.Process(file, request)).Bytes;
    }

    [Fact]
    public void Broken_tables_never_throw()
    {
        // As for the decoders, KADR_FUZZ is the number of seconds for a long run.
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("KADR_FUZZ")?.Split(' ')[0], out var wanted) ? wanted : 0;
        var (seed, clock) = (seconds > 0 ? Random.Shared.Next() : 77, System.Diagnostics.Stopwatch.StartNew());
        var random = new Random(seed);
        if (seconds > 0) TestContext.Current.TestOutputHelper?.WriteLine($"seed {seed}"); // known also when the test fails
        var whole = new[] { "mft1", "mft2", "mAB0", "mAB1", "mAB2" }.SelectMany(kind => (byte[][])(kind == "mAB0" ? [Profile(kind, "RGB ", "XYZ ")] : [Profile(kind, "RGB ", "Lab "), Profile(kind, "CMYK", "Lab ")])).ToArray();
        var (understood, round) = (0, 0);
        for (; round < 4_000 || clock.Elapsed.TotalSeconds < seconds; round++)
        {
            var profile = (byte[])whole[round % whole.Length].Clone();
            // Most of the damage goes where the description is, not into the numbers of the grid.
            for (var i = random.Next(1, 5); i > 0; i--) profile[random.Next(128, random.Next(3) > 0 ? 260 : profile.Length)] = random.Next(3) switch { 0 => 0, 1 => 255, _ => (byte)random.Next(256) };
            try
            {
                var colour = Colour.OfProfile(profile.AsSpan(0, random.Next(10) == 0 ? random.Next(profile.Length) : profile.Length));
                if (colour is null) continue;
                if (colour != Colour.Unknown) understood++;
                colour.Apply(new(3, 1, [0, 0, 0, 0, 255, 255, 255, 255, 9, 200, 130, 77]));
                Assert.InRange(colour.LevelsFromSrgb, 0, 255);
            }
            catch (Exception e)
            {
                Assert.Fail($"Seed {seed}, round {round}: {e}");
            }
        }
        Assert.InRange(understood, round / 8, round);
        if (seconds > 0) Console.WriteLine($"{round} damaged profiles, {understood} understood");
    }

    private static double Mean(byte[] rgba, int channel) => rgba.Where((_, i) => i % 4 == channel).Average(x => (double)x);

    private static (byte[] Stored, byte[] Ours) Both(byte[] file)
    {
        var colour = Assert.IsType<ColourTable>(Colour.Of(file, PhotoFormat.Jpeg));
        var picture = Jpeg.Decode(file, inks: colour.Ink)!;
        var stored = (byte[])picture.Rgba.Clone();
        colour.Apply(picture);
        return (stored, picture.Rgba);
    }

    private static byte[] BySkia(byte[] file)
    {
        using var srgb = SKColorSpace.CreateSrgb();
        using var codec = SKCodec.Create(new MemoryStream(file));
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul, srgb), out var pixels));
        return pixels;
    }

    private static void AssertClose(byte[] expected, byte[] ours, int worst, double mean, string judge, double stray = 0)
    {
        Assert.Equal(expected.Length, ours.Length);
        var (most, sum, over) = (0, 0L, 0);
        for (var i = 0; i < ours.Length; i++)
        {
            if ((i & 3) == 3) continue;
            var difference = Math.Abs(expected[i] - ours[i]);
            (most, sum, over) = (Math.Max(most, difference), sum + difference, over + (difference > worst ? 1 : 0));
        }
        var average = sum / (ours.Length * 0.75);
        if (Environment.GetEnvironmentVariable("KADR_REPORT") is { } report) lock (typeof(CorpusTests)) File.AppendAllText(report, $"profile   {judge,-22} worst {most,3}  mean {average:F4}\n");
        Assert.True(over <= stray * ours.Length && average <= mean, $"{judge}: {over} differ by more than {worst}, at most by {most}, {average:F3} on average");
        Assert.InRange(ours.Where((_, i) => i % 4 == 1).Distinct().Count(), 60, 256); // a test on one colour would say nothing
    }

    // ---- The formula ----

    private static double Three(double x) => x < 0.5 ? x * 2 * 0x9000 / 65_535 : 0x9000 / 65_535d + (x - 0.5) * 2 * (1 - 0x9000 / 65_535d);

    private static double Unthree(double y) => y < 0x9000 / 65_535d ? y / 2 / (0x9000 / 65_535d) : 0.5 + (y - 0x9000 / 65_535d) / 2 / (1 - 0x9000 / 65_535d);

    /// <summary>The curve in front of the grid.</summary>
    private static double Front(string kind, int channel, double x) => kind switch
    {
        "mft1" or "mft2" => Math.Pow(x, 1 + channel * 0.1),
        "mAB0" => x,
        _ => channel == 1 ? Three(x) : Math.Pow(x, 1.1),
    };

    /// <summary>What the mixture looks like: light through imperfect inks, or from lamps that never go out.</summary>
    private static double[] Light(double[] channel) =>
        [.. Enumerable.Range(0, 3).Select(c => channel.Length == 4 ? (1 - 0.9 * channel[c]) * (1 - 0.15 * channel[(c + 1) % 3]) * (1 - 0.92 * channel[3]) : 0.02 + 0.98 * channel[c] * channel[c])];

    private static byte[] Exact(string kind, ReadOnlySpan<byte> stored)
    {
        var channel = new double[stored.Length];
        for (var c = 0; c < channel.Length; c++) channel[c] = Front(kind, c, (channel.Length == 4 ? 255 - stored[c] : stored[c]) / 255d);
        return [.. Light(channel).Select(x => (byte)Math.Round(255 * (x <= 0.0031308 ? x * 12.92 : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055)))];
    }

    // ---- Files ----

    /// <summary>One photo for every kind of profile.</summary>
    internal static IEnumerable<byte[]> Photos() =>
        [Rgb(Profile("mft1", "RGB ", "Lab ")), Rgb(Profile("mAB0", "RGB ", "XYZ ")), Inks(Profile("mft2", "CMYK", "Lab "), ycck: false), Inks(Profile("mAB1", "CMYK", "Lab "), ycck: true)];

    /// <summary>A JPEG of 4:4:4 noise and slopes with a profile.</summary>
    private static byte[] Rgb(byte[]? profile)
    {
        using var bitmap = Samples.Rough(128, 96);
        using var pixels = bitmap.PeekPixels();
        using var data = pixels.Encode(new SKJpegEncoderOptions(95, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore));
        var file = data!.ToArray();
        return profile is null ? file : [0xFF, 0xD8, .. Parts(profile), .. file.AsSpan(2)];
    }

    /// <summary>A JPEG with four inks: every square of 8×8 has another mixture, seven steps of each ink.</summary>
    private static byte[] Inks(byte[]? profile, bool ycck)
    {
        const int Steps = 7, Side = Steps * Steps;
        byte[] ones = [.. Enumerable.Repeat((byte)1, 64)], frame = [8, 0, Side * 8 >> 8, Side * 8 & 0xFF, 0, 0, 4, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0, 4, 0x11, 0];
        (frame[1], frame[2], frame[3], frame[4], frame[5]) = (Side * 8 >> 8, Side * 8 & 0xFF, Side * 8 >> 8, Side * 8 & 0xFF, 4);
        frame = [.. frame.AsSpan(0, 6), .. frame.AsSpan(7)];
        // Twelve sizes of the first coefficient with four bits each, and nothing but "end of block" for the others.
        byte[] first = [0x00, 0, 0, 0, 12, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. Enumerable.Range(0, 12).Select(i => (byte)i)], others = [0x10, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var (scan, bits, count) = (new List<byte>(), 0u, 0);
        var before = new int[4];
        for (var i = 0; i < Side * Side; i++)
        {
            int[] mixture = [i % Steps, i / Steps % Steps, i / Side % Steps, i / Side / Steps];
            for (var c = 0; c < 4; c++)
            {
                var value = (mixture[c] * 255 / (Steps - 1) - 128) * 8;
                var difference = value - before[c];
                before[c] = value;
                var size = difference == 0 ? 0 : (int)Math.Log2(Math.Abs(difference)) + 1;
                Put(size, 4);
                Put(difference < 0 ? difference + (1 << size) - 1 : difference, size);
                Put(0, 1);
            }
        }
        Put(0x7F, 7);
        return [0xFF, 0xD8, .. Segment(0xEE, [.. "Adobe"u8, 0, 100, 0, 0, 0, 0, (byte)(ycck ? 2 : 0)]), .. profile is null ? [] : Parts(profile), .. Segment(0xDB, [0, .. ones]), .. Segment(0xC0, frame),
            .. Segment(0xC4, first), .. Segment(0xC4, others), .. Segment(0xDA, [4, 1, 0, 2, 0, 3, 0, 4, 0, 0, 63, 0]), .. scan, 0xFF, 0xD9];

        void Put(int value, int length)
        {
            for (var i = length - 1; i >= 0; i--)
            {
                bits = bits << 1 | (uint)(value >> i & 1);
                if (++count % 8 != 0) continue;
                scan.Add((byte)bits);
                if ((byte)bits == 0xFF) scan.Add(0);
            }
        }
    }

    private static byte[] Segment(byte marker, byte[] body) => [0xFF, marker, (byte)(body.Length + 2 >> 8), (byte)(body.Length + 2), .. body];

    private static byte[] Parts(byte[] profile) =>
        [.. profile.Chunk(65_000).SelectMany((part, i) => Segment(0xE2, [.. "ICC_PROFILE\0"u8, (byte)(i + 1), (byte)((profile.Length + 64_999) / 65_000), .. part]))];

    // ---- Profiles ----

    internal static byte[] Whole(string channels, string target, string name, byte[] tag)
    {
        var profile = new byte[156];
        foreach (var (at, text) in new[] { (12, channels == "CMYK" ? "prtr" : "scnr"), (16, channels), (20, target), (36, "acsp"), (132, name) }) System.Text.Encoding.ASCII.GetBytes(text).CopyTo(profile, at);
        foreach (var (at, value) in new[] { (0, 156 + tag.Length), (68, 0xF6D6), (72, 0x10000), (76, 0xD32D), (128, 1), (136, 156), (140, tag.Length) }) Whole(value).CopyTo(profile, at);
        profile[8] = (byte)(tag.AsSpan().StartsWith("mAB"u8) ? 4 : 2);
        return [.. profile, .. tag];
    }

    internal static byte[] Profile(string kind, string channels, string target)
    {
        var count = channels == "CMYK" ? 4 : 3;
        var lab = target == "Lab ";
        return Whole(channels, target, "A2B0", kind switch { "mft1" => Old(false), "mft2" => Old(true), _ => New(kind[3] - '0') });

        byte[] Old(bool wide)
        {
            var points = count == 4 ? 11 : 17;
            var entries = wide ? 300 : 256;
            byte[] head = [.. "mft"u8, (byte)(wide ? '2' : '1'), 0, 0, 0, 0, (byte)count, 3, (byte)points, 0, .. new[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }.SelectMany(x => Whole(x << 16))];
            if (wide) head = [.. head, (byte)(entries >> 8), (byte)entries, (byte)(entries >> 8), (byte)entries];
            IEnumerable<double> ramp = Enumerable.Range(0, entries).Select(i => i / (entries - 1d));
            return [.. head, .. Enumerable.Range(0, count).SelectMany(c => ramp.Select(x => Front(kind, c, x))).SelectMany(x => Number(x, wide)),
                .. Grid([.. Enumerable.Repeat(points, count)], p => [Math.Pow(p[0], 1 / 0.95), p[1], p[2]]).SelectMany(x => Number(x, wide)),
                .. Enumerable.Range(0, 3).SelectMany(c => ramp.Select(x => c == 0 ? Math.Pow(x, 0.95) : x)).SelectMany(x => Number(x, wide))];
        }

        // With bytes, with 16-bit numbers, or without a grid.
        byte[] New(int size)
        {
            byte[] straight = [.. "curv"u8, 0, 0, 0, 0, 0, 0, 0, 0], three = [.. "curv"u8, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0x90, 0, 0xFF, 0xFF, 0, 0];
            byte[] bent = Power(1.1), square = Power(2);
            var at = 32;
            if (size == 0)
            {
                // The lamps themselves: squares, then the primaries.
                double[] lamps = [.. Primaries.Select(x => x * 0.98 / 2), .. Enumerable.Range(0, 3).Select(row => Primaries.Skip(row * 3).Take(3).Sum() * 0.02 / 2)];
                return Put([.. straight, .. straight, .. straight], Matrix(lamps), [.. square, .. square, .. square], [], []);
            }
            double[] shift = lab ? [0.03, 0, -0.01] : [-0.01, -0.01, -0.01];
            int[] sides = [.. Enumerable.Range(0, count).Select(c => (count == 4 ? 12 : 19) - c)];
            byte[] grid = [.. sides.Select(side => (byte)side), .. new byte[16 - count], (byte)size, 0, 0, 0, .. Grid(sides, Before).SelectMany(x => Number(x, size == 2))];
            return Put([.. bent, .. straight, .. straight], Matrix([0.96, 0.02, 0.02, 0.02, 0.96, 0.02, 0.02, 0.02, 0.96, .. shift]), [.. straight, .. three, .. straight],
                [.. grid, .. new byte[-grid.Length & 3]], [.. Enumerable.Range(0, count).SelectMany(c => c == 1 ? three : bent)]);

            // What has to stand in the grid for the curves and the matrix behind it to give this point. The matrix is 0.94 times one, plus 0.02 everywhere.
            double[] Before(double[] point)
            {
                double[] y = [Math.Pow(point[0], 1 / 1.1) - shift[0], point[1] - shift[1], point[2] - shift[2]];
                var x = y.Select(v => (v - 0.02 * y.Sum()) / 0.94).ToArray();
                return [x[0], Unthree(x[1]), x[2]];
            }

            byte[] Put(params byte[][] parts) => [.. "mAB "u8, 0, 0, 0, 0, (byte)count, 3, 0, 0, .. parts.SelectMany(part => Whole(Next(part))), .. parts.SelectMany(part => part)];
            int Next(byte[] part) { var here = at; at += part.Length; return part.Length == 0 ? 0 : here; }
            static byte[] Matrix(double[] values) => [.. values.SelectMany(x => Whole((int)Math.Round(x * 65_536)))];
            static byte[] Power(double gamma) => [.. "para"u8, 0, 0, 0, 0, 0, 0, 0, 0, .. Whole((int)Math.Round(gamma * 65_536))];
        }

        IEnumerable<double> Grid(int[] sides, Func<double[], double[]> before)
        {
            for (var i = 0; i < sides.Aggregate((a, b) => a * b); i++)
            {
                var channel = new double[count];
                for (int c = count - 1, rest = i; c >= 0; rest /= sides[c--]) channel[c] = rest % sides[c] / (sides[c] - 1d);
                var light = Light(channel);
                var xyz = Enumerable.Range(0, 3).Select(row => Primaries[row * 3] * light[0] + Primaries[row * 3 + 1] * light[1] + Primaries[row * 3 + 2] * light[2]).ToArray();
                double[] point = [.. xyz.Select(x => x * 32_768 / 65_535)];
                if (lab)
                {
                    var (fx, fy, fz) = (Root(xyz[0] / 0.9642), Root(xyz[1]), Root(xyz[2] / 0.8249));
                    var (l, a, b) = (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
                    point = kind == "mft2" ? [l / 100 * 65_280 / 65_535, (a + 128) * 256 / 65_535, (b + 128) * 256 / 65_535] : [l / 100, (a + 128) / 255, (b + 128) / 255];
                }
                foreach (var value in before(point)) yield return value;
            }

            static double Root(double t) => t > 0.008856 ? Math.Cbrt(t) : t * 841 / 108 + 4 / 29d;
        }
    }

    // Of sRGB under D50, in rows.
    private static readonly double[] Primaries = [0.4361, 0.3851, 0.1431, 0.2225, 0.7169, 0.0606, 0.0139, 0.0971, 0.7139];

    private static byte[] Number(double value, bool wide)
    {
        var whole = (int)Math.Round(Math.Clamp(value, 0, 1) * (wide ? 65_535 : 255));
        return wide ? [(byte)(whole >> 8), (byte)whole] : [(byte)whole];
    }

    private static byte[] Whole(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }
}
