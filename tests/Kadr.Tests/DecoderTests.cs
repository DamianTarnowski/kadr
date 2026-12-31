using System.Buffers.Binary;
using System.Text;
using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

public sealed class DecoderTests
{
    private static readonly SKColorSpacePrimaries AdobeRgb = new(0.64f, 0.33f, 0.21f, 0.71f, 0.15f, 0.06f, 0.3127f, 0.3290f);

    [Theory]
    [InlineData("P3", SKEncodedImageFormat.Png), InlineData("P3", SKEncodedImageFormat.Jpeg)]
    [InlineData("Adobe", SKEncodedImageFormat.Png), InlineData("Adobe", SKEncodedImageFormat.Jpeg)]
    [InlineData("Rec2020", SKEncodedImageFormat.Png), InlineData("Linear", SKEncodedImageFormat.Png)]
    public void Colour_profiles_agree_with_skia(string name, SKEncodedImageFormat format)
    {
        using var space = name switch
        {
            "P3" => SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3),
            "Adobe" => SKColorSpace.CreateRgb(SKColorSpaceTransferFn.TwoDotTwo, AdobeRgb.ToColorSpaceXyz()),
            "Rec2020" => SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Rec2020, SKColorSpaceXyz.Rec2020),
            _ => SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Srgb),
        };
        using var bitmap = new SKBitmap(new SKImageInfo(128, 96, SKColorType.Rgba8888, SKAlphaType.Opaque, space));
        var pixels = bitmap.GetPixelSpan();
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var (x, y) = (i / 4 % 128, i / 512);
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)(x * 2), (byte)(y * 255 / 95), (byte)((x / 8 * 37 + y / 8 * 11) % 256), 255);
        }
        var file = Samples.Encode(bitmap, format, 100);
        var colour = Colour.Of(file, format == SKEncodedImageFormat.Png ? PhotoFormat.Png : PhotoFormat.Jpeg);
        Assert.NotNull(colour);
        Assert.NotSame(Colour.Unknown, colour);
        var ours = CorpusTests.Decode(file)!;
        colour.Apply(ours);
        using var srgb = SKColorSpace.CreateSrgb();
        using var codec = SKCodec.Create(new MemoryStream(file));
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(new SKImageInfo(128, 96, SKColorType.Rgba8888, SKAlphaType.Unpremul, srgb), out var skia));
        var worst = skia.Zip(ours.Rgba, (a, b) => Math.Abs(a - b)).Max();
        Assert.True(worst <= 2, $"differs by {worst}");
    }

    [Fact]
    public void Colour_description_of_png_is_read_from_chunks_in_the_right_order()
    {
        var file = Samples.File(PhotoFormat.Png);
        Assert.Null(Colour.Of(file, PhotoFormat.Png));
        var p3 = Chunk("cICP", [12, 13, 0, 1]);
        var gamma = Chunk("gAMA", [0, 0, 0x27, 0x10]); // 0.1, far from sRGB
        Assert.NotNull(Colour.Of(With(p3), PhotoFormat.Png));
        Assert.NotNull(Colour.Of(With(gamma), PhotoFormat.Png));
        Assert.Null(Colour.Of(With(Chunk("sRGB", [0]), gamma), PhotoFormat.Png)); // sRGB beats bare gamma
        Assert.Null(Colour.Of(With(Chunk("gAMA", [0, 0, 0xB1, 0x8F])), PhotoFormat.Png)); // 1/2.2, the old way to say sRGB
        Assert.IsType<HighRange>(Colour.Of(With(Chunk("cICP", [9, 16, 0, 1])), PhotoFormat.Png));
        Assert.Same(Colour.Unknown, Colour.Of(With(Chunk("iCCP", "name\0\0garbage"u8.ToArray())), PhotoFormat.Png));
        Assert.Null(Colour.Of([.. file, .. p3], PhotoFormat.Png)); // after the picture it means nothing

        byte[] With(params byte[][] chunks) => [.. file.AsSpan(0, 33), .. chunks.SelectMany(c => c), .. file.AsSpan(33)];

        static byte[] Chunk(string name, byte[] body)
        {
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
            return [.. length, .. Encoding.ASCII.GetBytes(name), .. body, 0, 0, 0, 0];
        }
    }

    [Theory, InlineData(1), InlineData(2), InlineData(4)]
    public void Jpeg_decoded_at_a_fraction_is_the_same_picture_smaller(int size)
    {
        // A smooth picture: at a fraction of the size it has to stay close to the average of the full one.
        using var bitmap = new SKBitmap(new SKImageInfo(203, 151, SKColorType.Rgba8888, SKAlphaType.Opaque));
        for (var y = 0; y < 151; y++)
            for (var x = 0; x < 203; x++)
                bitmap.Put(x, y, new((byte)(128 + 100 * Math.Sin(x / 40d)), (byte)(128 + 100 * Math.Cos(y / 35d)), (byte)(x + y >> 1)));
        foreach (var subsampling in Enum.GetValues<SKJpegEncoderDownsample>())
        {
            using var pixels = bitmap.PeekPixels();
            using var data = pixels.Encode(new SKJpegEncoderOptions(95, subsampling, SKJpegEncoderAlphaOption.Ignore));
            var small = Jpeg.Decode(data!.AsSpan(), size / 8d)!;
            Assert.Equal(((203 * size + 7) / 8, (151 * size + 7) / 8), (small.Width, small.Height));
            var step = 8 / size;
            for (var y = 0; y < 151 / step; y++)
                for (var x = 0; x < 203 / step; x++)
                {
                    var centre = bitmap.GetPixel(x * step + step / 2, y * step + step / 2);
                    var at = (y * small.Width + x) * 4;
                    Assert.InRange(small.Rgba[at] - centre.Red, -9, 9);
                    Assert.InRange(small.Rgba[at + 1] - centre.Green, -9, 9);
                }
        }
    }

    [Fact]
    public void Part_of_a_jpeg_is_what_the_whole_has_there()
    {
        var random = new Random(3);
        List<byte[]> files = [Samples.Progressive()];
        using var bitmap = Samples.Rough(203, 151);
        using var pixels = bitmap.PeekPixels();
        foreach (var subsampling in Enum.GetValues<SKJpegEncoderDownsample>())
        {
            using var data = pixels.Encode(new SKJpegEncoderOptions(85, subsampling, SKJpegEncoderAlphaOption.Ignore));
            files.Add(data!.ToArray());
        }
        foreach (byte sampling in new[] { 0x41, 0x14 }) // four in a row and four in a column, as in the test below
        {
            var rare = (byte[])files[1].Clone();
            rare[rare.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]) + 11] = sampling;
            (rare[rare.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]) + 6], rare[rare.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]) + 8]) = (70, 100);
            files.Add(rare);
        }
        if (Environment.GetEnvironmentVariable("KADR_CORPUS") is { } corpus && Directory.Exists(Path.Combine(corpus, "jpeg")))
            files.AddRange(Directory.GetFiles(Path.Combine(corpus, "jpeg"), "*.jpg").Order().Where((_, i) => i % 7 == 0).Select(File.ReadAllBytes));
        foreach (var file in files)
            foreach (var size in new[] { 1, 2, 4, 8 })
            {
                var whole = Jpeg.Decode(file, size / 8d)!;
                for (var i = 0; i < 12; i++)
                {
                    var (width, height) = (whole.Width * 8d / size, whole.Height * 8d / size);
                    var part = new Area(random.NextDouble() * width, random.NextDouble() * height, 0, 0);
                    part = part with { Width = random.NextDouble() * (width - part.Left), Height = random.NextDouble() * (height - part.Top) };
                    var piece = Jpeg.Decode(file, size / 8d, 64_000_000, TestContext.Current.CancellationToken, false, part, out var frame)!;
                    var (left, top, fullWidth, fullHeight) = frame!.Value;
                    Assert.Equal((whole.Width, whole.Height), (fullWidth, fullHeight));
                    Assert.True(left <= part.Left * size / 8 && top <= part.Top * size / 8);
                    Assert.True(left + piece.Width >= Math.Min(whole.Width, (part.Left + part.Width) * size / 8) && top + piece.Height >= Math.Min(whole.Height, (part.Top + part.Height) * size / 8));
                    for (var y = 0; y < piece.Height; y++)
                        Assert.True(piece.Rgba.AsSpan(y * piece.Width * 4, piece.Width * 4).SequenceEqual(whole.Rgba.AsSpan(((top + y) * whole.Width + left) * 4, piece.Width * 4)));
                }
            }
    }

    [Theory, InlineData(0x41, 137, 89), InlineData(0x41, 131, 90), InlineData(0x14, 150, 72), InlineData(0x14, 145, 65)]
    public void Rare_chroma_samplings_agree_with_skia(byte sampling, int width, int height)
    {
        // Four luma blocks to one of each colour, as in 4:2:0, but in one row or one column. The scrambled picture is as good as any.
        var file = Samples.Encode(Samples.Rough(160, 96), SKEncodedImageFormat.Jpeg, 80);
        var frame = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        Assert.Equal(0x22, file[frame + 11]);
        file[frame + 11] = sampling;
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 5), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 7), (ushort)width);
        Assert.Equal(CorpusTests.BySkia(file).Rgba, Jpeg.Decode(file)!.Rgba);
    }

    /// <summary>What a camera saved with half the colours from left to right, and a program then turned without decoding it, has half of them from top to bottom.</summary>
    [Theory, InlineData(160, 96), InlineData(153, 93), InlineData(154, 81)]
    public void Half_the_colours_from_top_to_bottom_agree_with_skia(int width, int height)
    {
        using var pixels = Samples.Rough(160, 96).PeekPixels();
        using var data = pixels.Encode(new SKJpegEncoderOptions(80, SKJpegEncoderDownsample.Downsample422, SKJpegEncoderAlphaOption.Ignore));
        var file = data!.ToArray();
        var frame = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        Assert.Equal(0x21, file[frame + 11]);
        file[frame + 11] = 0x12;
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 5), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 7), (ushort)width);
        Assert.Equal(CorpusTests.BySkia(file).Rgba, Jpeg.Decode(file)!.Rgba);
    }

    [Theory, InlineData(0x11, 1), InlineData(0x22, 2)]
    public void A_scan_for_every_component_agrees_with_skia(byte sampling, int times)
    {
        // The scan of a grey photo is just what a colour one has for a single component when they do not take turns.
        const int Width = 150, Height = 110;
        byte[][] parts = [Grey(Width, Height, 7), Grey((Width + times - 1) / times, (Height + times - 1) / times, 23), Grey((Width + times - 1) / times, (Height + times - 1) / times, 40)];
        var frame = parts[0].AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        List<byte> file = [.. parts[0].AsSpan(..frame), 0xFF, 0xC0, 0, 17, 8, 0, Height, 0, Width, 3, 1, sampling, 0, 2, 0x11, 0, 3, 0x11, 0];
        for (var i = 0; i < 3; i++)
        {
            var codes = parts[i].AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC4]);
            var scan = parts[i].AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xDA]);
            parts[i][scan + 5] = (byte)(i + 1);
            file.AddRange(parts[i].AsSpan(codes..^2));
        }
        byte[] whole = [.. file, 0xFF, 0xD9];
        Assert.Equal(CorpusTests.BySkia(whole).Rgba, Jpeg.Decode(whole)!.Rgba);
        Assert.Null(Jpeg.Decode([.. file.SkipLast(100), 0xFF, 0xD9]));

        static byte[] Grey(int width, int height, int wave)
        {
            using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque));
            var pixels = bitmap.GetPixelSpan();
            for (var y = 0; y < height; y++) for (var x = 0; x < width; x++) pixels[y * bitmap.RowBytes + x] = (byte)(128 + 90 * Math.Sin(x / (double)wave) * Math.Cos(y / 11d) + (x * 7 + y * 13) % 9);
            return Samples.Encode(bitmap, SKEncodedImageFormat.Jpeg, 85);
        }
    }

    /// <summary>Runs of one colour, pixels one by one and ends of rows, in any order.</summary>
    [Theory, InlineData(8), InlineData(4)]
    public void Packed_bitmaps_agree_with_skia(int depth)
    {
        var random = new Random(9);
        for (var n = 0; n < 40; n++)
        {
            var (width, height) = (random.Next(1, 60), random.Next(1, 20));
            List<byte> rows = [];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width;)
                {
                    var count = random.Next(1, Math.Min(width - x, 20) + 1);
                    if (count < 3 || random.Next(2) == 0) rows.AddRange([(byte)count, (byte)random.Next(256)]);
                    else
                    {
                        rows.AddRange([0, (byte)count]);
                        var bytes = new byte[(depth == 8 ? count : (count + 1) / 2) + 1 & ~1]; // always two at a time
                        random.NextBytes(bytes);
                        rows.AddRange(bytes);
                    }
                    x += count;
                }
                rows.AddRange([0, (byte)(y == height - 1 ? 1 : 0)]);
            }
            var file = new byte[54 + (4 << depth) + rows.Count];
            "BM"u8.CopyTo(file);
            foreach (var (at, value) in new[] { (2, file.Length), (10, file.Length - rows.Count), (14, 40), (18, width), (22, height), (26, 1 | depth << 16), (30, depth == 8 ? 1 : 2), (34, rows.Count), (46, 1 << depth) })
                BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at), value);
            for (var i = 0; i < 1 << depth; i++) (file[54 + i * 4], file[55 + i * 4], file[56 + i * 4]) = ((byte)(i * 37), (byte)(i * 91), (byte)(i * 151));
            rows.CopyTo(file, file.Length - rows.Count);
            Assert.Equal(CorpusTests.BySkia(file).Rgba, Bmp.Decode(file)!.Rgba);
        }
    }

    [Theory, InlineData(0xF800, 0x7E0, 0x1F), InlineData(0x7C00, 0x3E0, 0x1F)]
    public void Every_16_bit_colour_of_bmp_agrees_with_skia(int red, int green, int blue)
    {
        var file = new byte[66 + 256 * 256 * 2];
        "BM"u8.CopyTo(file);
        foreach (var (at, value) in new[] { (2, file.Length), (10, 66), (14, 40), (18, 256), (22, 256), (26, 1 | 16 << 16), (30, 3), (54, red), (58, green), (62, blue) })
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at), value);
        for (var i = 0; i < 256 * 256; i++) BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(66 + i * 2), (ushort)i);
        Assert.Equal(CorpusTests.BySkia(file).Rgba, Bmp.Decode(file)!.Rgba);
    }

    [Fact]
    public void An_average_of_a_jpeg_block_has_no_zeros_before_it()
    {
        var file = Samples.Encode(Samples.Rough(64, 64), SKEncodedImageFormat.Jpeg, 80);
        var codes = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC4]) + 4;
        Assert.Equal(0, file[codes]); // the table of the averages
        for (var i = codes + 17; i < codes + 17 + file.AsSpan(codes + 1, 16).ToArray().Sum(count => count); i++) if (file[i] > 0) file[i] |= 0x10;
        Assert.Null(Jpeg.Decode(file));
    }

    [Fact]
    public void Progressive_scans_have_to_fit_together()
    {
        var file = Samples.Progressive();
        Assert.Equal(CorpusTests.BySkia(file).Rgba, Jpeg.Decode(file)!.Rgba);
        var scans = new List<(int Start, int End, int Codes)>(); // the last one ends where the file does
        var codes = 0;
        for (var at = 2; at < file.Length - 2;)
        {
            var next = at + 2 + BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(at + 2));
            if (file[at + 1] == 0xC4) codes = at;
            if (file[at + 1] == 0xDA)
            {
                while (file[next] != 0xFF || file[next + 1] == 0) next++;
                scans.Add((at, next, codes));
            }
            at = next;
        }
        Assert.Equal(10, scans.Count);
        foreach (var (start, end, table) in scans)
        {
            var settings = start + 5 + file[start + 4] * 2;
            // Without the last correction of some frequencies the picture is whole, only less exact. Any other scan is missed by a later one.
            Assert.Equal((file[settings + 2] & 15) == 0, Jpeg.Decode([.. file.AsSpan(0, start), .. file.AsSpan(end)]) is not null);
            Assert.Null(Jpeg.Decode([.. file.AsSpan(0, end), .. file.AsSpan(start)])); // one came twice
            if (file[settings + 2] >> 4 == 0) continue;
            var changed = (byte[])file.Clone();
            changed[settings + 2] += 0x10; // skips a bit
            Assert.Null(Jpeg.Decode(changed));
            if (file[settings] == 0) continue;
            changed = (byte[])file.Clone();
            for (var i = table + 21; i < start; i++) if ((changed[i] & 15) == 1) changed[i]++; // a new coefficient worth two bits
            Assert.Null(Jpeg.Decode(changed));
        }
    }

    /// <summary>A smaller picture leaps over most of a file, and has to notice the same mistakes on the way.</summary>
    [Fact]
    public void Broken_jpeg_is_refused_at_every_size_or_at_none()
    {
        var random = new Random(7);
        var picture = new Pixels(48, 40, new byte[48 * 40 * 4]);
        random.NextBytes(picture.Rgba);
        byte[][] files = [JpegWriter.Encode(picture, 60)!, JpegWriter.Encode(picture, 92, fullChroma: true)!, Samples.File(PhotoFormat.Jpeg, 90, 70)];
        var refused = 0;
        for (var round = 0; round < 3000; round++)
        {
            var file = (byte[])files[round % 3].Clone();
            var pixels = file.AsSpan().IndexOf([(byte)0xFF, (byte)0xDA]) + 14;
            if (round > 2) file[random.Next(pixels, file.Length - 2)] = (byte)random.Next(255);
            var whole = Jpeg.Decode(file) is null;
            if (whole) refused++;
            foreach (var scale in (double[])[0.5, 0.25, 0.125]) Assert.Equal(whole, Jpeg.Decode(file, scale) is null);
        }
        Assert.InRange(refused, 300, 2990);
    }

    [Fact]
    public void Parts_of_a_profile_in_jpeg_have_to_be_numbered_well()
    {
        using var space = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var bitmap = new SKBitmap(new SKImageInfo(8, 8, SKColorType.Rgba8888, SKAlphaType.Opaque, space));
        var file = Samples.Encode(bitmap, SKEncodedImageFormat.Jpeg);
        var name = file.AsSpan().IndexOf("ICC_PROFILE\0"u8);
        var profile = file.AsSpan(name + 14, BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(name - 2)) - 16).ToArray();
        Assert.True(Follows((1, 1, profile)));
        Assert.True(Follows((2, 2, profile[200..]), (1, 2, profile[..200])));
        Assert.False(Follows((0, 2, profile[..200]), (2, 2, profile[200..])));
        Assert.False(Follows((1, 2, profile[..200]), (2, 3, profile[200..])));
        Assert.False(Follows((1, 2, profile[..200]), (1, 2, profile[..200]), (2, 2, profile[200..])));
        Assert.False(Follows((1, 2, profile[..200])));

        static bool Follows(params (int Number, int Count, byte[] Body)[] parts)
        {
            byte[] file = [0xFF, 0xD8, .. parts.SelectMany(p => (byte[])[0xFF, 0xE2, (byte)(p.Body.Length + 16 >> 8), (byte)(p.Body.Length + 16), .. "ICC_PROFILE\0"u8, (byte)p.Number, (byte)p.Count, .. p.Body])];
            var colour = Colour.Of(file, PhotoFormat.Jpeg);
            Assert.NotNull(colour);
            return colour != Colour.Unknown;
        }
    }

    [Theory, InlineData(1, 1), InlineData(5, 3), InlineData(64, 64), InlineData(700, 300)]
    public void Gif_agrees_with_skia(int width, int height)
    {
        var file = Samples.Gif(width, height);
        Assert.Equal(CorpusTests.BySkia(file).Rgba, Gif.Decode(file)!.Rgba);
    }

    [Theory, InlineData(PhotoFormat.Jpeg), InlineData(PhotoFormat.WebP), InlineData(PhotoFormat.Gif), InlineData(PhotoFormat.Bmp), InlineData(PhotoFormat.Avif), InlineData(PhotoFormat.Tiff)]
    public void Broken_files_give_null_and_never_throw(PhotoFormat format)
    {
        // KADR_FUZZ is the number of seconds for a long run, each time with other damage. A format may follow: "60 WebP".
        var wanted = Environment.GetEnvironmentVariable("KADR_FUZZ")?.Split(' ') ?? [];
        if (wanted.Length > 1 && wanted[1] != format.ToString()) Assert.Skip("Another format was asked for.");
        var seconds = wanted.Length > 0 ? int.Parse(wanted[0]) : 0;
        var seed = seconds > 0 ? Random.Shared.Next() : 23;
        var random = new Random(seed);
        if (seconds > 0) TestContext.Current.TestOutputHelper?.WriteLine($"seed {seed}"); // known also when the test fails
        List<byte[]> files = format switch
        {
            PhotoFormat.Gif => [Samples.Gif(200, 150)],
            PhotoFormat.WebP => [Samples.WebP(60, 40, 255, 80), Samples.WebP(60, 40, 90, 30), Samples.WebP(60, 40, 90, null)],
            PhotoFormat.Avif => [.. AvifTests.Samples, .. HighRangeTests.Photos().Where(file => PhotoHeader.DetectFormat(file) == PhotoFormat.Avif)],
            PhotoFormat.Tiff => TiffTests.Samples,
            _ => [Samples.File(format, 40, 30)],
        };
        if (Environment.GetEnvironmentVariable("KADR_CORPUS") is { } corpus && Path.Combine(corpus, format.ToString().ToLowerInvariant()) is var folder && Directory.Exists(folder))
            files = [.. Directory.GetFiles(folder).Select(File.ReadAllBytes).OrderBy(f => f.Length).Take(format == PhotoFormat.WebP ? 90 : 24)];
        // One in five of the others moves.
        if (format is PhotoFormat.Gif or PhotoFormat.WebP)
            for (var i = files.Count / 5 + 3; i > 0; i--) files.Add(format == PhotoFormat.Gif ? MotionTests.Gif(i, 40, 30, 5) : MotionTests.WebPOf(i, 40, 30, 4));
        var until = DateTime.UtcNow.AddSeconds(Math.Max(seconds, 4));
        var (round, read) = (0, 0);
        for (; (seconds > 0 || round < 12_000) && DateTime.UtcNow < until; round++)
        {
            var broken = format == PhotoFormat.Avif && round % 3 == 0 ? AvifTests.Mixed(random) : random.Next(5) == 0 ? Samples.Patched(files, round, random) : (byte[])files[round % files.Count].Clone();
            for (var i = random.Next(format == PhotoFormat.Avif && round % 3 == 0 ? 0 : 1, 7); i > 0; i--) broken[Place()] = (byte)random.Next(256);
            var part = broken.AsSpan(0, random.Next(4) == 0 ? random.Next(broken.Length) : broken.Length);
            var picture = format switch
            {
                PhotoFormat.Jpeg when round % 3 == 0 => Jpeg.Decode(part, 1 / (double)(1 << random.Next(4)), 400_000, default, false, new(random.Next(-5, 700), random.Next(-5, 700), random.Next(1, 700), random.Next(1, 700)), out _),
                PhotoFormat.Jpeg => Jpeg.Decode(part, 1 / (double)(1 << random.Next(4)), 400_000),
                PhotoFormat.Gif or PhotoFormat.WebP when round % files.Count >= files.Count * 4 / 5 && round % 4 > 0 => Moving(part),
                PhotoFormat.WebP => WebP.Decode(part, 400_000),
                PhotoFormat.Gif => Gif.Decode(part, 400_000),
                PhotoFormat.Avif => Avif.Decode(part, 400_000, out _, default, Colour.Of(part, format) as HighRange),
                PhotoFormat.Tiff => Tiff.Decode(part, TiffPages.Of(part).Tables.ElementAtOrDefault(random.Next(random.Next(4) + 1)), random.Next(4) == 0, 400_000, out _),
                _ => Bmp.Decode(part, 400_000),
            };
            if (picture is not null) read++;
            Colour.Of(part, format, format == PhotoFormat.Tiff ? TiffPages.Of(part).First : 0)?.Apply(new(1, 1, new byte[4]));
            if (format is PhotoFormat.Avif or PhotoFormat.Tiff) Photo.Inspect(part);

            // Half of the damage goes where the file describes itself: at its beginning, and in our TIFF files at the end.
            int Place()
            {
                if (random.Next(2) == 0) return random.Next(broken.Length);
                var place = random.Next(Math.Min(format == PhotoFormat.Tiff ? 260 : 800, broken.Length));
                return format == PhotoFormat.Tiff ? broken.Length - 1 - place : place;
            }
        }
        if (seconds > 0) TestContext.Current.TestOutputHelper?.WriteLine($"{format}: {round} files, {read} still readable, seed {seed}");

        // All frames up to the first damaged one.
        static Pixels? Moving(ReadOnlySpan<byte> file)
        {
            if (!PhotoHeader.TryRead(file, out var header) || header.Pixels > 100_000 || Reel.Of(file, header) is not { Frames: > 0 and var frames } || frames != Photo.Inspect(file)!.Frames) return null;
            var animation = new Animation(header);
            for (var i = 0; i < Math.Min(frames, 8); i++) if (!animation.Next(file, default)) return null;
            return animation.Canvas;
        }
    }
}
