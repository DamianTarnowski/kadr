using System.Buffers.Binary;
using System.Security.Cryptography;
using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>The AVIF files we write, read back by our decoder and, where ffmpeg is installed, by dav1d.</summary>
public sealed class AvifWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Kind { Rough, Slope, Noise, Lines, Even }

    /// <summary>A decoder has to come to exactly the pixels the writer had in mind, or every block after the first difference would drift away.</summary>
    [Fact]
    public void The_decoder_sees_exactly_what_the_writer_meant()
    {
        foreach (var (width, height) in new[] { (1, 1), (1, 70), (70, 1), (2, 3), (8, 8), (9, 7), (16, 65), (63, 64), (64, 64), (65, 63), (97, 75), (130, 129), (200, 40) })
            foreach (var kind in Enum.GetValues<Kind>())
                foreach (var quantizer in new[] { 1, 20, 90, 160, 255 }) Same(Drawn(kind, width, height), quantizer, $"{kind}, {width}×{height}, {quantizer}");
    }

    [Theory, InlineData(17, 17), InlineData(24, 32), InlineData(32, 24), InlineData(33, 33), InlineData(81, 87)]
    public void Partial_blocks_use_only_available_samples(int width, int height)
    {
        Same(Drawn(Kind.Rough, width, height), 90, $"partial {width}x{height}");
    }

    /// <summary>Our decoder could share a mistake with the writer, dav1d does not.</summary>
    [Fact]
    public void Dav1d_sees_the_same_at_any_size()
    {
        if (Ffmpeg("-version") is not { } version || !version.Contains("libdav1d", StringComparison.Ordinal)) Assert.Skip("ffmpeg with dav1d is not installed.");
        var random = new Random(17);
        var cases = Enumerable.Range(0, 80).Select(_ => (Kind: (Kind)random.Next(5), Width: random.Next(1, 101), Height: random.Next(1, 101), Quantizer: random.Next(1, 256)))
            .Append((Kind.Rough, 4200, 490, 200)).Append((Kind.Even, 3200, 3000, 200)).ToArray(); // these two with several tiles, and the first large enough to be worked out faster
        var folder = Directory.CreateTempSubdirectory("kadr-avif-").FullName;
        try
        {
            Parallel.For(0, cases.Length, new() { MaxDegreeOfParallelism = 6 }, i =>
            {
                var (kind, width, height, quantizer) = cases[i];
                var what = $"{kind}, {width}×{height}, {quantizer}";
                var (file, planes) = Same(Drawn(kind, width, height), quantizer, what);
                var path = Path.Combine(folder, i + ".avif");
                File.WriteAllBytes(path, file);
                Assert.Equal("", Ffmpeg($"-v error -c:v libdav1d -i \"{path}\" -f rawvideo -pix_fmt yuvj420p \"{path}.yuv\""));
                Assert.True(planes.AsSpan().SequenceEqual(File.ReadAllBytes(path + ".yuv")), what);
            });
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>What ffmpeg says, or null when it is not there.</summary>
    private static string? Ffmpeg(string arguments) => Run("ffmpeg", "-nostdin " + arguments);

    private static string? Run(string program, string arguments)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var errors = process.StandardError.ReadToEndAsync(Ct);
            var text = process.StandardOutput.ReadToEnd() + errors.GetAwaiter().GetResult();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"{program} ended with {process.ExitCode}: {text}");
            return text;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [Fact]
    public void So_it_does_with_several_tiles()
    {
        // No tile is wider than 4096 pixels, or has more than 4096 × 2304.
        Same(Drawn(Kind.Rough, 4200, 490), 200, "wide");
        Same(Drawn(Kind.Even, 3200, 3000), 200, "large");
    }

    [Fact]
    public void Colours_stay_what_they_were()
    {
        foreach (var colour in new SKColor[] { SKColors.Black, SKColors.White, SKColors.Red, SKColors.Lime, SKColors.Blue, new(17, 99, 200), new(128, 128, 128) })
        {
            var rgba = new byte[40 * 30 * 4];
            for (var i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (colour.Red, colour.Green, colour.Blue, 255);
            var back = Back(AvifWriter.Encode(new(40, 30, rgba), 90, Ct)!);
            Assert.InRange(back.Rgba.Zip(rgba, (a, b) => Math.Abs(a - b)).Max(), 0, 3);
        }
    }

    [Fact]
    public void Higher_quality_is_closer_and_larger()
    {
        var picture = Drawn(Kind.Rough, 160, 120);
        var (length, error) = (0, double.MaxValue);
        foreach (var quality in new[] { 10, 35, 60, 80, 95 })
        {
            var file = AvifWriter.Encode(picture, quality, Ct)!;
            var now = Back(file).Rgba.Zip(picture.Rgba, (a, b) => (double)(a - b) * (a - b)).Average();
            Assert.True(file.Length > length && now < error, $"{quality}: {file.Length} after {length}, {now} after {error}");
            (length, error) = (file.Length, now);
        }
    }

    [Fact]
    public void A_photo_becomes_an_avif_of_the_wanted_length()
    {
        var file = Samples.Encode(Samples.Rough(300, 200), SKEncodedImageFormat.Png);
        var request = new PhotoRequest { Output = PhotoOutput.Avif, Width = 150, Height = 100 };
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request, cancellationToken: Ct));
        Assert.Equal((PhotoOutput.Avif, "image/avif"), (done.Output, done.ContentType));
        Assert.True(PhotoHeader.TryRead(done.Bytes, out var header));
        Assert.Equal(new(PhotoFormat.Avif, 150, 100), header);
        var most = done.Bytes.Length * 3 / 4;
        var less = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request with { MaxOutputBytes = most }, cancellationToken: Ct));
        Assert.InRange(less.Bytes.Length, 1, most);
        Assert.True(less.Quality < done.Quality);
    }

    private enum Mask { Slope, Circle, HardCircle, Shadow, Noise, Even }

    /// <summary>Random pixels with colours everywhere, also where nothing of them is seen.</summary>
    private static Pixels Masked(Mask mask, int width, int height, bool hide = false)
    {
        var picture = Drawn(Kind.Rough, width, height);
        var random = new Random(9);
        for (var i = 0; i < width * height; i++)
        {
            var (x, y, radius) = (i % width - width / 2d, i / width - height / 2d, Math.Min(width, height) * 0.4);
            var far = Math.Sqrt(x * x + y * y);
            var alpha = mask switch
            {
                Mask.Slope => i % width * 255d / width,
                Mask.Circle => (radius - far) * 255 + 127,
                Mask.HardCircle => far < radius ? 255 : 0,
                Mask.Shadow => far < radius * 0.8 ? 255 : (1 - (far - radius * 0.8) / (radius * 0.4)) * 160,
                Mask.Noise => random.Next(256),
                _ => 100,
            };
            picture.Rgba[i * 4 + 3] = (byte)Math.Clamp(alpha, 0, 255);
            if (hide && picture.Rgba[i * 4 + 3] == 0) picture.Rgba.AsSpan(i * 4, 3).Clear();
        }
        return picture;
    }

    [Fact]
    public void Transparency_stays_and_what_it_hides_does_not()
    {
        foreach (var (width, height) in new[] { (1, 1), (3, 70), (64, 64), (97, 75) })
            foreach (var mask in Enum.GetValues<Mask>())
            {
                var (picture, what) = (Masked(mask, width, height), $"{mask}, {width}×{height}");
                var file = AvifWriter.Encode(picture, 75, Ct)!;
                Assert.Equal(file, AvifWriter.Encode(Masked(mask, width, height, hide: true), 75, Ct));
                var back = Back(file);
                var most = Enumerable.Range(0, width * height).Max(i => Math.Abs(back.Rgba[i * 4 + 3] - picture.Rgba[i * 4 + 3]));
                Assert.True(most <= 5, $"{what}: off by {most}");
            }
    }

    /// <summary>The whole file, with the way its transparency belongs to it, as libavif reads it.</summary>
    [Fact]
    public void Libavif_finds_the_transparency_in_the_file()
    {
        if (Run("avifdec", "--version") is null) Assert.Skip("avifdec is not installed.");
        var folder = Directory.CreateTempSubdirectory("kadr-alpha-").FullName;
        try
        {
            foreach (var mask in Enum.GetValues<Mask>())
            {
                var file = AvifWriter.Encode(Masked(mask, 97, 75), 75, Ct)!;
                var path = Path.Combine(folder, mask + ".avif");
                File.WriteAllBytes(path, file);
                Assert.NotNull(Run("avifdec", $"-j 1 -d 8 \"{path}\" \"{path}.png\""));
                var (seen, back) = (Png.Decode(File.ReadAllBytes(path + ".png"))!, Back(file));
                Assert.Equal((97, 75), (seen.Width, seen.Height));
                for (var i = 3; i < back.Rgba.Length; i += 4) Assert.Equal(back.Rgba[i], seen.Rgba[i]);
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>The decoder of macOS is the one that Safari uses, and every Mac has a program for it.</summary>
    [Fact]
    public void Apple_sees_the_same_colours_and_transparency()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("Only on a Mac.");
        var folder = Directory.CreateTempSubdirectory("kadr-apple-").FullName;
        try
        {
            foreach (var mask in Enum.GetValues<Mask>()) Compare(Masked(mask, 97, 75), mask.ToString(), false);
            foreach (var (width, height) in ((int, int)[])[(1, 1), (17, 9), (64, 64), (480, 321)])
            {
                using var quarters = Samples.Quarters(width, height);
                Compare(new(width, height, quarters.GetPixelSpan().ToArray()), $"{width}x{height}", true);
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }

        void Compare(Pixels picture, string name, bool flat)
        {
            var file = AvifWriter.Encode(picture, 75, Ct)!;
            var path = Path.Combine(folder, name + ".avif");
            File.WriteAllBytes(path, file);
            Assert.NotNull(Run("sips", $"-s format png \"{path}\" --out \"{path}.png\""));
            var (seen, back) = (Png.Decode(File.ReadAllBytes(path + ".png"))!, Back(file));
            Assert.Equal((picture.Width, picture.Height), (seen.Width, seen.Height));
            for (var i = 3; i < back.Rgba.Length; i += 4) Assert.True(Math.Abs(back.Rgba[i] - seen.Rgba[i]) <= 1, $"{name}: {seen.Rgba[i]} instead of {back.Rgba[i]}");
            if (!flat) return; // colours are at half resolution, and every program fills in the rest in its own way
            foreach (var (x, y) in ((int, int)[])[(0, 0), (picture.Width - 1, 0), (0, picture.Height - 1), (picture.Width - 1, picture.Height - 1)])
                for (var c = 0; c < 3; c++)
                    Assert.InRange(seen.Rgba[(y * picture.Width + x) * 4 + c] - back.Rgba[(y * picture.Width + x) * 4 + c], -3, 3);
        }
    }

    /// <summary>Four pixels share one colour in the file. One that can hardly be seen has almost no say in it.</summary>
    [Theory, InlineData(PhotoOutput.Avif), InlineData(PhotoOutput.WebP)]
    public void A_pixel_hardly_seen_does_not_tint_its_neighbour(PhotoOutput output)
    {
        var picture = new Pixels(32, 32, new byte[32 * 32 * 4]);
        for (var i = 0; i < 32 * 32; i++) (i % 2 == 0 ? (ReadOnlySpan<byte>)[255, 0, 0, 255] : [0, 0, 255, 1]).CopyTo(picture.Rgba.AsSpan(i * 4));
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(Png.Encode(picture), new() { Output = output, Quality = 90 }, cancellationToken: Ct));
        var back = Png.Decode(Assert.IsType<PhotoResult.Done>(Photo.Process(done.Bytes, new() { Output = PhotoOutput.Png }, cancellationToken: Ct)).Bytes)!;
        for (var i = 0; i < 32 * 32; i += 2) Assert.True(back.Rgba[i * 4] > 215 && back.Rgba[i * 4 + 2] < 40, $"{i}: {back.Rgba[i * 4]}, {back.Rgba[i * 4 + 1]}, {back.Rgba[i * 4 + 2]}");
    }

    /// <summary>The Baseline Profile of AVIF ends at level 5.1.</summary>
    [Theory, InlineData(8192, 8, true), InlineData(8193, 8, false), InlineData(8, 4352, true), InlineData(8, 4353, false)]
    public void A_picture_too_large_for_the_baseline_profile_does_not_claim_it(int width, int height, bool baseline)
    {
        var file = AvifWriter.Encode(Drawn(Kind.Even, width, height), 50, Ct)!;
        Assert.Equal(baseline, file.AsSpan(0, file[3]).IndexOf("MA1B"u8) >= 0);
        Assert.Equal((width, height), (Back(file).Width, Back(file).Height));
        Assert.True(Av1Writer.Level(4096, 2176) <= 13 && Av1Writer.Level(4096, 2177) > 13); // the same by the number of pixels
    }

    /// <summary>The transparency alone, because ffmpeg finds the second picture of a file only in newer versions.</summary>
    [Fact]
    public void Dav1d_sees_the_same_transparency()
    {
        if (Ffmpeg("-version") is not { } version || !version.Contains("libdav1d", StringComparison.Ordinal)) Assert.Skip("ffmpeg with dav1d is not installed.");
        var random = new Random(23);
        var path = Path.GetTempFileName();
        try
        {
            for (var i = 0; i < 24; i++)
            {
                var (mask, width, height) = ((Mask)(i % 6), random.Next(1, 131), random.Next(1, 131));
                var file = AvifWriter.Encode(Masked(mask, width, height), random.Next(1, 101), Ct)!;
                var seen = Back(file);
                var parts = AvifFile.Read(file)!;
                File.WriteAllBytes(path, [0x12, 0, .. parts.Bytes(file, parts.Alpha(file, parts.Main)!.Value)]); // ffmpeg wants a sign that a new time begins
                Assert.Equal("", Ffmpeg($"-v error -y -c:v libdav1d -f obu -i \"{path}\" -frames:v 1 -f rawvideo -pix_fmt gray \"{path}.gray\""));
                Assert.True(File.ReadAllBytes(path + ".gray").AsSpan().SequenceEqual([.. Enumerable.Range(0, width * height).Select(at => seen.Rgba[at * 4 + 3])]), $"{mask}, {width}×{height}");
            }
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".gray");
        }
    }

    [Fact]
    public void A_transparent_picture_stays_so_unless_there_is_a_background()
    {
        var picture = Masked(Mask.Circle, 90, 60);
        var file = Png.Encode(picture);
        var request = new PhotoRequest { Output = PhotoOutput.Avif };
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request, cancellationToken: Ct));
        Assert.True(Photo.Inspect(done.Bytes)!.MayBeTransparent);
        var back = Assert.IsType<PhotoResult.Done>(Photo.Process(done.Bytes, new() { Output = PhotoOutput.Png }, cancellationToken: Ct));
        Assert.Equal(0, Png.Decode(back.Bytes)!.Rgba[3]);
        // The second try takes the transparency from the first.
        var less = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request with { MaxOutputBytes = done.Bytes.Length * 4 / 5 }, cancellationToken: Ct));
        Assert.Equal(AvifWriter.Encode(Masked(Mask.Circle, 90, 60, hide: true), less.Quality!.Value, Ct), less.Bytes);
        var flat = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request with { Background = new(10, 200, 30) }, cancellationToken: Ct));
        Assert.False(Photo.Inspect(flat.Bytes)!.MayBeTransparent);
        Assert.InRange(Back(flat.Bytes).Rgba[1], 195, 205);
        Assert.Throws<ArgumentException>(() => Photo.Process(file, request with { KeepAnimation = true }, cancellationToken: Ct));
    }

    [Fact]
    public void Writing_ends_when_it_is_cancelled()
    {
        using var ended = new CancellationTokenSource();
        ended.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => AvifWriter.Encode(Drawn(Kind.Rough, 64, 64), 80, ended.Token));
        // Also in the middle: this one takes a second or more.
        using var soon = new CancellationTokenSource();
        var large = Drawn(Kind.Rough, 1400, 1400);
        // A thread of its own: the timer of CancelAfter waits for the thread pool, which the other tests keep busy.
        var stop = new Thread(() => { Thread.Sleep(50); soon.Cancel(); });
        stop.Start();
        Assert.ThrowsAny<OperationCanceledException>(() => AvifWriter.Encode(large, 80, soon.Token));
        stop.Join();
    }

    /// <summary>Checks the pixels, and returns the file with all planes one after another.</summary>
    private static (byte[] File, byte[] Planes) Same(Pixels picture, int quantizer, string what)
    {
        byte[]? alpha = null;
        var file = AvifWriter.Encode(picture, quantizer, ref alpha, out var writer, Ct);
        var read = AvifFile.Read(file);
        Assert.True(read is not null, what);
        var seen = Av1.Decode(read.Bytes(file, read.Main), picture.Width, picture.Height, out var missing, Ct);
        Assert.True(seen is not null, $"{what}: {missing}");
        var planes = new List<byte>();
        for (var plane = 0; plane < 3; plane++)
        {
            var sub = plane == 0 ? 0 : 1;
            for (var y = 0; y < picture.Height + sub >> sub; y++)
            {
                var line = seen.Planes[plane].AsSpan(y * seen.Strides[plane], picture.Width + sub >> sub);
                Assert.True(line.SequenceEqual(writer.Frame.Planes[plane].AsSpan(y * seen.Strides[plane], line.Length)), $"{what}: plane {plane}, row {y}");
                foreach (var pixel in line) planes.Add((byte)pixel);
            }
        }
        return (file, [.. planes]);
    }

    /// <summary>The file does not depend on the processor or on the system. What is in it was compared with dav1d by the tests above.</summary>
    [Fact]
    public void The_same_picture_makes_the_same_file_everywhere()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var kind in Enum.GetValues<Kind>())
            foreach (var quality in new[] { 25, 60, 90 }) hash.AppendData(AvifWriter.Encode(Drawn(kind, 210, 150), quality, Ct)!);
        hash.AppendData(AvifWriter.Encode(Drawn(Kind.Rough, 2100, 1000), 75, Ct)!); // large enough to be worked out faster
        Assert.Equal("D54C6B0DF92DE594", Convert.ToHexString(hash.GetHashAndReset())[..16]);
    }

    /// <summary>Noise at the best quality says a dozen values for every pixel. They must not all wait in memory.</summary>
    [Fact]
    public void Noise_takes_no_more_memory_than_other_pictures()
    {
        long Taken(Kind kind)
        {
            var picture = Drawn(kind, 800, 600);
            var before = GC.GetAllocatedBytesForCurrentThread();
            Assert.NotNull(AvifWriter.Encode(picture, 100, Ct));
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Taken(Kind.Even); // what is made once
        var (even, noise) = (Taken(Kind.Even), Taken(Kind.Noise));
        Assert.InRange(noise, even, even + 800 * 600 * 9);
    }

    /// <summary>How long a large picture takes must not depend on what somebody has put into it. Work is counted, because a clock would fail on a busy computer.</summary>
    [Theory, InlineData("black and white", "32AB44C8E1E9BBBE"), InlineData("squares", "85CEB36478765A35"), InlineData("colours", "CDBEE87BA332915C")]
    public void Noise_is_no_more_work_than_a_large_picture_may_be(string noise, string hash)
    {
        const int Width = 1600, Height = 1300;
        var (random, rgba) = (new Random(3), new byte[Width * Height * 4]);
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var (at, value) = ((y * Width + x) * 4, random.Next(1 << 24));
                if (noise == "black and white") value = (value & 1) * 0xFFFFFF;
                // Every four pixels alike, so that it looks drawn and has all colours.
                else if (noise == "squares" && (x | y) % 2 == 1) value = BinaryPrimitives.ReadInt32LittleEndian(rgba.AsSpan(((y & ~1) * Width + (x & ~1)) * 4));
                BinaryPrimitives.WriteInt32LittleEndian(rgba.AsSpan(at), value | 255 << 24);
            }
        byte[]? alpha = null;
        var file = AvifWriter.Encode(new(Width, Height, rgba), AvifWriter.Quantizer(80), ref alpha, out var writer, Ct);
        Assert.InRange(writer.Work, Width * Height, writer.MostWork);

        // As transparency, where the steps are finest.
        var plane = new ushort[(Width + 63 & ~63) * (Height + 63 & ~63)];
        for (var i = 0; i < plane.Length; i++) plane[i] = (ushort)(noise == "black and white" ? random.Next(2) * 255 : random.Next(256));
        var data = Av1Writer.Encode([plane], Width, Height, 10, Av1Writer.ClearPerPixel, out writer, Ct);
        Assert.InRange(writer.Work, Width * Height, writer.MostWork);

        // What is left out must not depend on the processor either.
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData([.. file, .. data]))[..16]);
    }

    private static Pixels Back(byte[] file) => Avif.Decode(file, 1_000_000, out _, Ct)!;

    private static Pixels Drawn(Kind kind, int width, int height)
    {
        if (kind == Kind.Rough)
        {
            using var bitmap = Samples.Rough(width, height);
            return new(width, height, bitmap.GetPixelSpan().ToArray());
        }
        var (random, rgba) = (new Random(5), new byte[width * height * 4]);
        for (var i = 0; i < width * height; i++)
        {
            var (x, y) = (i % width, i / width);
            var (r, g, b) = kind switch
            {
                Kind.Slope => (x * 255 / width, y * 255 / height, (x + y) * 2 & 255),
                Kind.Noise => (random.Next(2) * 255, random.Next(256), random.Next(256)),
                Kind.Lines => ((x + y / 2 & 7) == 0 ? 0 : 255, (x & 15) == 0 ? 0 : 255, (y & 7) == 3 ? 0 : 255),
                _ => (200, 90, 40),
            };
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)r, (byte)g, (byte)b, 255);
        }
        return new(width, height, rgba);
    }
}
