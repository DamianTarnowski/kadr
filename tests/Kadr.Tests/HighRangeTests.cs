using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>HDR photos turned into ordinary ones. No other library in the tests does that, so the judge is <see cref="Exact"/>, which follows the formulas in double precision.</summary>
public sealed class HighRangeTests
{
    private const int Pq = 16, Hlg = 18;
    private static readonly double[] Wide = [0.708, 0.292, 0.170, 0.797, 0.131, 0.046], P3 = [0.680, 0.320, 0.265, 0.690, 0.150, 0.060];

    [Theory]
    [InlineData(9, Pq, 0)]
    [InlineData(9, Pq, 400)]
    [InlineData(9, Pq, 4000)]
    [InlineData(12, Pq, 1000)]
    [InlineData(9, Hlg, 0)]
    [InlineData(12, Hlg, 0)]
    public void Colours_are_those_of_the_formulas(int primaries, int transfer, int peak)
    {
        const int Side = 80;
        var random = new Random(7);
        var samples = new ushort[Side * Side * 3];
        for (var i = 0; i < samples.Length; i++) samples[i] = (ushort)random.Next(65_536);
        // Half of them close to grey, as most of a photo is.
        for (var i = samples.Length / 2 / 3 * 3; i < samples.Length; i += 3)
            for (var c = 1; c < 3; c++) samples[i + c] = (ushort)Math.Clamp(samples[i] + random.Next(-4000, 4000), 0, 65_535);
        var seen = Read(File16(Side, Side, samples, [(byte)primaries, (byte)transfer, 0, 1], peak == 0 ? [] : Level(peak)));
        var (worst, total) = (0d, 0d);
        for (var i = 0; i < Side * Side; i++)
        {
            var exact = Exact([samples[i * 3] / 65_535d, samples[i * 3 + 1] / 65_535d, samples[i * 3 + 2] / 65_535d], primaries == 9 ? Wide : P3, transfer, peak == 0 ? 1000 : peak);
            for (var c = 0; c < 3; c++)
            {
                var off = Math.Abs(exact[c] - seen.Rgba[i * 4 + c]);
                (worst, total) = (Math.Max(worst, off), total + off);
            }
        }
        Assert.True(worst < 1.1, $"at most {worst:0.00}, {total / samples.Length:0.000} on average"); // half a level is rounding
        Assert.True(total / samples.Length < 0.3, $"{total / samples.Length:0.000} on average");
    }

    [Theory, InlineData(Pq), InlineData(Hlg)]
    public void White_is_nearly_white_black_is_black_and_grey_stays_grey(int transfer)
    {
        var ramp = Ramp(transfer);
        Assert.Equal(0, ramp.Rgba[0]);
        Assert.Equal(255, ramp.Rgba[^4]);
        // The white of paper: 203 nits, which is 58% in PQ and 75% in HLG.
        Assert.InRange(ramp.Rgba[(int)(65_535 * (transfer == Pq ? 0.5807 : 0.75)) / 16 * 4], 222, 236);
        for (var i = 0; i < 4096; i++) Assert.True(ramp.Rgba[i * 4] == ramp.Rgba[i * 4 + 1] && ramp.Rgba[i * 4] == ramp.Rgba[i * 4 + 2] && ramp.Rgba[i * 4 + 3] == 255, $"{i}");
    }

    [Theory, InlineData(Pq), InlineData(Hlg)]
    public void A_ramp_has_every_level_and_no_bands(int transfer)
    {
        var ramp = Ramp(transfer);
        for (var i = 1; i < 4096; i++) Assert.InRange(ramp.Rgba[i * 4] - ramp.Rgba[i * 4 - 4], 0, 1);
        // From eight bits, as every other photo is read, many levels are never reached. Those are the bands.
        var coarse = Read(File16(4096, 1, [.. Enumerable.Range(0, 4096).SelectMany(i => Enumerable.Repeat((ushort)(i / 16 * 257), 3))], [9, (byte)transfer, 0, 1]));
        var levels = coarse.Rgba.Where((_, i) => i % 4 == 0).Distinct().Count();
        Assert.True(levels < 210, $"{levels}");
    }

    [Theory]
    [InlineData("ten-bits", Pq, "3BF5F3757083377F")]
    [InlineData("twelve-bits", Pq, "7B2BE9D12C785488")]
    [InlineData("ten-bits", Hlg, "8E267C2102344642")]
    public void Avif_is_converted_before_its_fine_steps_are_given_up(string name, int transfer, string expected)
    {
        var file = Avif(name, transfer);
        var colour = Assert.IsType<HighRange>(Colour.Of(file, PhotoFormat.Avif));
        var seen = Read(file);
        var coarse = Codecs.Avif.Decode(file, 1_000_000, out _)!;
        var flat = (byte[])coarse.Rgba.Clone();
        colour.Apply(coarse);
        // The same picture, only finer: in eight bits a colour is up to half a step off, and a step of PQ makes up to three levels, or more in one of the channels of a strong colour.
        var off = seen.Rgba.Zip(coarse.Rgba, (a, b) => Math.Abs(a - b)).ToArray();
        Assert.InRange(off.Average(), 0.05, 1);
        Assert.True(seen.Rgba.Zip(flat, (a, b) => Math.Abs(a - b)).Average() > 5);
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(seen.Rgba))[..16]); // the same on every processor
    }

    [Fact]
    public void Grey_in_an_avif_with_colours_stays_grey()
    {
        // Brightness from one end to the other and colours in the middle, in every depth, range and sampling.
        foreach (var depth in new[] { 8, 10, 12 })
            foreach (var full in new[] { false, true })
                foreach (var matrix in new[] { 0, 1, 8, 9, -1 }) // the last without any colours
                {
                    var width = 1 << depth;
                    var light = Enumerable.Range(0, width).Select(i => (ushort)i).ToArray();
                    var middle = matrix == 0 ? light : [.. Enumerable.Repeat((ushort)(width / 2), width)];
                    string? missing = null;
                    var picture = new Yuv([light, middle, middle], [width, width, width], width, 1, depth, 0, 0, matrix < 0, matrix, 9, full).ToRgba(0, 0, width, 1, Bright(Pq, 0), ref missing, default)!;
                    for (var i = 0; i < width; i++)
                    {
                        Assert.True(picture.Rgba[i * 4] == picture.Rgba[i * 4 + 1] && picture.Rgba[i * 4] == picture.Rgba[i * 4 + 2], $"{depth} bits, matrix {matrix}, {i}");
                        if (i > 0) Assert.InRange(picture.Rgba[i * 4] - picture.Rgba[i * 4 - 4], 0, depth == 8 ? 4 : 1);
                    }
                    Assert.Equal((0, 255), (picture.Rgba[0], picture.Rgba[^4]));
                }
    }

    [Fact]
    public void The_peak_of_the_photo_decides_how_much_is_pressed_together()
    {
        ushort[] white = [.. Enumerable.Repeat((ushort)(0.5807 * 65_535), 3)];
        byte Seen(params byte[][] chunks) => Read(File16(1, 1, white, [9, Pq, 0, 1], chunks)).Rgba[0];
        byte none = Seen(), high = Seen(Level(4000)), highest = Seen(Level(10_000));
        Assert.True(Seen(Level(203)) >= 254 && Seen(Level(400)) > none && none > high && high == highest);
        Assert.Equal(none, Seen(Level(1000)));
        Assert.Equal(high, Seen(Screen(4000)));
        Assert.Equal(none, Seen(Level(1000), Screen(4000))); // what is in the photo counts for more than what the screen could have shown
        // Of no use, so nothing is known.
        foreach (var body in new byte[][] { [], new byte[8], [1, 2, 3], new byte[9] }) Assert.Equal(none, Seen(Chunk("cLLI", body)));
        Assert.Equal(none, Seen(Chunk("mDCV", new byte[24])));
        Assert.Equal(255, Seen(Chunk("cLLI", [0, 0, 0, 1, 0, 0, 0, 0])));

        // The same in AVIF, where the numbers are whole nits.
        double Mean(params (string, byte[])[] known) => Read(AvifTests.Described("ten-bits", 97, 75, [("colr", [.. "nclx"u8, 0, 9, 0, Pq, 0, 9, 0]), .. known])).Rgba.Average(x => (double)x);
        var plain = Mean();
        Assert.True(Mean(("clli", [1, 0x90, 0, 0])) > plain && Mean(("clli", [15, 160, 0, 0])) < plain);
        Assert.Equal(plain, Mean(("clli", [0, 0, 0, 0]), ("mdcv", new byte[24])));
        Assert.Equal(plain, Mean(("clli", [1]), ("mdcv", new byte[23])));
        Assert.Equal(Mean(("clli", [15, 160, 0, 0])), Mean(("mdcv", [.. new byte[16], 2, 98, 90, 0, 0, 0, 0, 0])));
    }

    /// <summary>Halving a pattern of black and white has to give what lies between them in the result, not in the photo.</summary>
    [Fact]
    public void Colours_are_converted_before_the_photo_is_made_smaller()
    {
        var samples = new ushort[64 * 64 * 3];
        for (var i = 0; i < 64 * 64; i++) if ((i % 64 + i / 64) % 2 == 0) samples.AsSpan(i * 3, 3).Fill((ushort)(0.5807 * 65_535));
        var file = File16(64, 64, samples, [9, Pq, 0, 1]);
        var white = Read(file).Rgba[0];
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Width = 16, Output = PhotoOutput.Png }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.InRange(Png.Decode(done.Bytes)!.Rgba[(8 * 16 + 8) * 4], white / 2 - 2, white / 2 + 2);
    }

    /// <summary>Of any depth, with transparency, interlaced, and with the numbers in a profile.</summary>
    [Fact]
    public void Every_way_to_say_it_gives_the_same_colours()
    {
        byte[] codes = [9, Pq, 0, 1];
        var expected = Read(File16(1, 1, [120 * 257, 90 * 257, 60 * 257], codes)).Rgba;
        Assert.Equal(expected, Read(FileOf(1, 1, 8, 2, [0, 120, 90, 60], codes)).Rgba);
        Assert.Equal([.. expected.AsSpan(0, 3), 77], Read(FileOf(1, 1, 16, 6, [0, 120, 120, 90, 90, 60, 60, 77, 77], codes)).Rgba);
        var grey = Read(File16(1, 1, [120 * 257, 120 * 257, 120 * 257], codes)).Rgba;
        Assert.Equal(grey, Read(FileOf(1, 1, 16, 0, [0, 120, 120], codes)).Rgba);
        Assert.Equal([.. grey.AsSpan(0, 3), 77], Read(FileOf(1, 1, 16, 4, [0, 120, 120, 77, 77], codes)).Rgba);
        // Two by two, interlaced: the first pixel, then the one beside it, then the row below.
        byte[] pixel = [120, 120, 90, 90, 60, 60], black = new byte[6];
        var woven = Read(FileOf(2, 2, 16, 2, [0, .. pixel, 0, .. black, 0, .. black, .. pixel], codes, interlaced: true)).Rgba;
        Assert.Equal([.. expected, 0, 0, 0, 255, 0, 0, 0, 255, .. expected], woven);

        var profile = ColourTableTests.Whole("RGB ", "XYZ ", "cicp", [.. "cicp"u8, 0, 0, 0, 0, .. codes]);
        var bright = Assert.IsType<HighRange>(Colour.OfProfile(profile));
        byte[] one = [120, 90, 60, 255];
        bright.Convert(one);
        Assert.Equal(expected, one);
        using var bitmap = Samples.Quarters(64, 48);
        var jpeg = Samples.Encode(bitmap, SKEncodedImageFormat.Jpeg);
        byte[] marked = [.. jpeg.AsSpan(0, 2), 0xFF, 0xE2, 0, (byte)(profile.Length + 16), .. "ICC_PROFILE\0"u8, 1, 1, .. profile, .. jpeg.AsSpan(2)];
        var plain = Jpeg.Decode(jpeg)!;
        bright.Apply(plain);
        Assert.Equal(plain.Rgba, Read(marked).Rgba);
    }

    [Fact]
    public void A_damaged_description_does_not_harm_the_photo()
    {
        ushort[] samples = [.. Enumerable.Range(0, 48).Select(i => (ushort)(i * 1300))];
        var plain = Read(File16(4, 4, samples, null)).Rgba;
        foreach (var codes in new byte[][] { [9, Pq, 1, 1], [9, Pq, 0, 0], [99, Pq, 0, 1], [9, 17, 0, 1], [9, Pq, 0], [9, Pq, 0, 1, 1], [] })
            Assert.Equal(plain, Read(File16(4, 4, samples, codes)).Rgba);
        Assert.NotEqual(plain, Read(File16(4, 4, samples, [2, Pq, 0, 1])).Rgba);
        foreach (var name in new[] { "cLLI", "mDCV" })
            foreach (var length in new[] { 0, 7, 8, 24, 300 }) Read(File16(4, 4, samples, [9, Pq, 0, 1], Chunk(name, [.. Enumerable.Repeat((byte)255, length)])));
    }

    /// <summary>Its colours can be told apart from what they were only after the transparency is known.</summary>
    [Fact]
    public void Colours_multiplied_by_transparency_are_divided_first()
    {
        var file = AvifTests.Sample("multiplied");
        var seen = file.AsSpan().IndexOf("nclx"u8) + 4;
        var expected = Codecs.Avif.Decode(file, 1_000_000, out _)!;
        (file[seen + 1], file[seen + 3]) = (9, Pq);
        Bright(Pq, 0).Apply(expected);
        Assert.Equal(expected.Rgba, Codecs.Avif.Decode(file, 1_000_000, out _, default, (HighRange)Colour.Of(file, PhotoFormat.Avif)!)!.Rgba);
    }

    /// <summary>For the tests of broken files.</summary>
    public static IEnumerable<byte[]> Photos()
    {
        var random = new Random(3);
        var samples = new ushort[40 * 30 * 3];
        for (var i = 0; i < samples.Length; i++) samples[i] = (ushort)random.Next(65_536);
        yield return File16(40, 30, samples, [9, Pq, 0, 1], Level(1500), Screen(4000));
        yield return File16(40, 30, samples, [12, Hlg, 0, 1]);
        yield return Avif("ten-bits", Hlg);
        yield return AvifTests.Described("twelve-bits", 97, 75, [("colr", [.. "nclx"u8, 0, 9, 0, Pq, 0, 9, 0]), ("clli", [4, 0, 0, 200]), ("mdcv", [.. new byte[16], 2, 98, 90, 0, 0, 0, 0, 0])]);
    }

    private static HighRange Bright(int transfer, int peak) => (HighRange)Colour.Of(File16(1, 1, [0, 0, 0], [9, (byte)transfer, 0, 1], Level(peak)), PhotoFormat.Png)!;

    private static Pixels Ramp(int transfer) => Read(File16(4096, 1, [.. Enumerable.Range(0, 4096).SelectMany(i => Enumerable.Repeat((ushort)(i * 65_535 / 4095), 3))], [9, (byte)transfer, 0, 1]));

    private static Pixels Read(byte[] file) =>
        Png.Decode(Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = PhotoOutput.Png }, cancellationToken: TestContext.Current.CancellationToken)).Bytes)!;

    /// <summary>A sample that says it is HDR. The colours in it are then others than were drawn, which does not matter here.</summary>
    private static byte[] Avif(string name, int transfer)
    {
        var file = AvifTests.Sample(name);
        var codes = file.AsSpan().IndexOf("nclx"u8) + 4;
        (file[codes + 1], file[codes + 3], file[codes + 5]) = (9, (byte)transfer, 9);
        return file;
    }

    private static byte[] Level(double nits) => Chunk("cLLI", [.. Number((uint)(nits * 10_000)), 0, 0, 0, 0]);

    private static byte[] Screen(double nits) => Chunk("mDCV", [.. new byte[16], .. Number((uint)(nits * 10_000)), 0, 0, 0, 50]);

    private static byte[] File16(int width, int height, ushort[] samples, byte[]? codes, params byte[][] chunks)
    {
        var rows = new byte[(width * 6 + 1) * height];
        for (var y = 0; y < height; y++)
            for (var i = 0; i < width * 3; i++) BinaryPrimitives.WriteUInt16BigEndian(rows.AsSpan(y * (width * 6 + 1) + 1 + i * 2), samples[y * width * 3 + i]);
        return FileOf(width, height, 16, 2, rows, codes, false, chunks);
    }

    private static byte[] FileOf(int width, int height, byte depth, byte kind, byte[] rows, byte[]? codes, bool interlaced = false, params byte[][] chunks)
    {
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(rows);
        byte[] file = [0x89, .. "PNG\r\n"u8, 0x1A, 0x0A, .. Chunk("IHDR", [.. Number((uint)width), .. Number((uint)height), depth, kind, 0, 0, (byte)(interlaced ? 1 : 0)]),
            .. codes is null ? [] : Chunk("cICP", codes), .. chunks.SelectMany(chunk => chunk), .. Chunk("IDAT", packed.ToArray()), .. Chunk("IEND", [])];
        PngTests.FixChecksums(file);
        return file;
    }

    private static byte[] Chunk(string name, byte[] body) => [.. Number((uint)body.Length), .. Encoding.ASCII.GetBytes(name), .. body, 0, 0, 0, 0];

    private static byte[] Number(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    /// <summary>BT.2100, BT.2390 and the matrices of the primaries, written down again without the tables and the rounding of the library. Levels from 0 to 255.</summary>
    private static double[] Exact(double[] values, double[] primaries, int transfer, double peak)
    {
        var toWide = ToXyz(primaries);
        var fromSrgb = ToXyz([0.64, 0.33, 0.30, 0.60, 0.15, 0.06]);
        var light = Array.ConvertAll(values, e => transfer == Pq ? PqToNits(e) : HlgToScene(e));
        if (transfer == Hlg)
        {
            var shown = 1000 * Math.Pow(Times(toWide, light)[1], 0.2);
            light = Array.ConvertAll(light, x => x * shown);
        }
        var xyz = Times(toWide, light);
        var (rgb, bright) = (Solve(fromSrgb, xyz), xyz[1]);
        if (bright <= 0) return [0, 0, 0];
        // Towards grey. The colour that is the farthest from sRGB comes to its edge.
        var farthest = Enumerable.Range(1, 6).Max(mix => Outside(Times(toWide, [mix & 1, mix >> 1 & 1, mix >> 2])));
        var outside = Outside(xyz);
        if (outside > 0.9)
        {
            double x = (outside - 0.9) / 0.1, end = (farthest - 0.9) / 0.1, kept = (0.9 + 0.1 * x / (1 + x * (1 - 1 / end))) / outside;
            rgb = Array.ConvertAll(rgb, v => bright + (v - bright) * kept);
        }
        var most = rgb.Max();
        var scale = Math.Min(peak, most) is var clipped && Bent(clipped) is var bent ? bent / most / 203 : 0;
        return Array.ConvertAll(rgb, v => Math.Clamp(v * scale, 0, 1) is var x ? 255 * (x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055) : 0);

        double Outside(double[] colour) => 1 - Solve(fromSrgb, colour).Min() / colour[1];

        double Bent(double nits)
        {
            double top = NitsToPq(peak), e = NitsToPq(nits) / top, max = NitsToPq(203) / top, knee = 1.5 * max - 0.5;
            if (e < knee) return nits;
            var t = (e - knee) / (1 - knee);
            return PqToNits(top * ((2 * t * t * t - 3 * t * t + 1) * knee + (t * t * t - 2 * t * t + t) * (1 - knee) + (-2 * t * t * t + 3 * t * t) * max));
        }

        static double PqToNits(double e)
        {
            var p = Math.Pow(e, 1 / 78.84375);
            return 10_000 * Math.Pow(Math.Max(p - 0.8359375, 0) / (18.8515625 - 18.6875 * p), 1 / 0.1593017578125);
        }

        static double NitsToPq(double nits)
        {
            var y = Math.Pow(nits / 10_000, 0.1593017578125);
            return Math.Pow((0.8359375 + 18.8515625 * y) / (1 + 18.6875 * y), 78.84375);
        }

        static double HlgToScene(double e) => e <= 0.5 ? e * e / 3 : (Math.Exp((e - 0.55991073) / 0.17883277) + 0.28466892) / 12;

        static double[] ToXyz(double[] points)
        {
            double[] raw = [.. Enumerable.Range(0, 3).Select(c => points[c * 2] / points[c * 2 + 1]), 1, 1, 1, .. Enumerable.Range(0, 3).Select(c => (1 - points[c * 2] - points[c * 2 + 1]) / points[c * 2 + 1])];
            var strength = Solve(raw, [0.3127 / 0.3290, 1, (1 - 0.3127 - 0.3290) / 0.3290]);
            return [.. raw.Select((x, i) => x * strength[i % 3])];
        }

        static double[] Times(double[] m, double[] v) => [.. Enumerable.Range(0, 3).Select(r => m[r * 3] * v[0] + m[r * 3 + 1] * v[1] + m[r * 3 + 2] * v[2])];

        static double[] Solve(double[] m, double[] v)
        {
            return [.. Enumerable.Range(0, 3).Select(c => Size([.. m.Select((x, i) => i % 3 == c ? v[i / 3] : x)]) / Size(m))];

            static double Size(double[] m) => m[0] * (m[4] * m[8] - m[5] * m[7]) - m[1] * (m[3] * m[8] - m[5] * m[6]) + m[2] * (m[3] * m[7] - m[4] * m[6]);
        }
    }
}
