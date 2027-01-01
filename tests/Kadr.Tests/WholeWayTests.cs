using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Through <see cref="Photo.Process"/> from end to end, as an application calls it.</summary>
public sealed class WholeWayTests
{
    [Theory, InlineData("video"), InlineData("packing"), InlineData("dictionary"), InlineData("profile"), InlineData("curve")]
    public async Task A_colour_description_we_cannot_follow_changes_nothing(string what)
    {
        var plain = Samples.File(PhotoFormat.Png);
        var file = With(plain, what switch
        {
            "video" => Chunk("cICP", [1, 1, 1, 0]),
            "packing" => Chunk("iCCP", "name\0\0garbage"u8.ToArray()),
            "dictionary" => Chunk("iCCP", [.. "name\0\0"u8, 0x78, 0x20, 1, 2, 3, 4, 5, 6, 7, 8]),
            "profile" => Chunk("iCCP", [.. "name\0\0"u8, .. Pack(new byte[200])]),
            _ => Chunk("iCCP", [.. "name\0\0"u8, .. Pack(GreyWithOddCurve())]),
        });
        Assert.Same(Colour.Unknown, Colour.Of(file, PhotoFormat.Png));
        foreach (var output in Enum.GetValues<PhotoOutput>())
        {
            var request = new PhotoRequest { Width = 20, Output = output };
            var expected = Done(Photo.Process(plain, request, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(expected, Done(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken)));
            using var stream = new MemoryStream(file);
            Assert.Equal(expected, Done(await Photo.ProcessAsync(stream, request, cancellationToken: TestContext.Current.CancellationToken)));
        }
    }

    [Fact]
    public void A_picture_packed_with_a_dictionary_is_damaged()
    {
        // Allowed in zlib, not in PNG. It is reported in another way than other damage.
        var file = Samples.File(PhotoFormat.Png);
        var data = file.AsSpan().IndexOf("IDAT"u8) + 4;
        (file[data], file[data + 1]) = (0x78, 0x20);
        PngTests.FixChecksums(file);
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, new() { Width = 20 }, cancellationToken: TestContext.Current.CancellationToken)).Reason);
    }

    /// <summary>
    /// The same photo gives the same file on every processor and system. When an encoder or the resizer changes on purpose, the new values belong here, after
    /// a look at the pictures. PNG is not among them: it is packed by the zlib of .NET, which differs between systems.
    /// </summary>
    [Theory]
    [InlineData("whole, WebP", "AA70ED3160261E8E")]
    [InlineData("whole, lossless", "B52EA5F0861EFF6A")]
    [InlineData("whole, JPEG 80", "0D6B4A5F6A3ABAC7")]
    [InlineData("whole, JPEG 95", "89D39E3ED523C175")]
    [InlineData("small, WebP", "4321B1155D466F18")]
    [InlineData("small, lossless", "43982EA6E72BFFAE")]
    [InlineData("small, JPEG 80", "2ACDB3F7756088EB")]
    [InlineData("cut and small, WebP", "254BDFBC1E3FB036")]
    [InlineData("clear, WebP", "EEF0373BEFAF1802")]
    [InlineData("clear and small, lossless", "20D12DB518F10260")]
    [InlineData("small beside the whole JPEG, lossless", "FF250EDCA6B4176B")]
    [InlineData("document, WebP", "B21454510E4E305B")]
    [InlineData("document, JPEG 80", "2201CCDF8D7434D2")]
    public void Files_are_the_same_everywhere(string what, string expected)
    {
        const int Width = 333, Height = 250;
        var rgba = new byte[Width * Height * 4];
        var noise = 1u;
        for (var i = 0; i < Width * Height; i++)
        {
            var (x, y) = (i % Width, i / Width);
            noise = noise * 1_664_525 + 1_013_904_223;
            var rough = x > 200 ? (int)(noise >> 27) : 0;
            var (red, green, blue) = x / 40 % 2 == y / 40 % 2 && y < 125 ? (30, 60, 200) : (x * 200 / Width + rough, y * 220 / Height + rough, (x + y) / 3);
            // A sheet with lines of words on a table, brighter to the right.
            if (what.StartsWith("document")) (red, green, blue) = (70 + rough / 2, 50 + rough / 2, 40);
            if (what.StartsWith("document") && 190 * (y - 25) > 15 * (x - 70) && 190 * (x - 260) < -15 * (y - 40) && 195 * (y - 230) < 15 * (x - 245) && 190 * (x - 50) > -20 * (y - 215))
                (red, green, blue) = y / 6 % 2 == 0 && y is > 50 and < 180 && x is > 90 and < 220 && x * 7 / 40 % 5 > 0 ? (40, 42, 60) : (110 + x / 3 + rough / 8, 108 + x / 3 + rough / 8, 90 + x / 3 + rough / 8);
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)red, (byte)green, (byte)blue, what.StartsWith("clear") ? (byte)Math.Clamp((x - 100) * 3, 0, 255) : (byte)255);
        }
        var request = new PhotoRequest
        {
            Width = what.StartsWith("cut") ? 60 : what.Contains("small") ? 120 : null,
            Crop = what.StartsWith("cut") ? new PhotoCrop(181, 33, 91, 70) : null,
            Quality = what.EndsWith("95") ? 95 : 80,
            Document = what.StartsWith("document") ? new() : null,
            Output = what.EndsWith("lossless") ? PhotoOutput.WebPLossless : what.Contains("JPEG") ? PhotoOutput.Jpeg : PhotoOutput.WebP,
        };
        var picture = new Pixels(Width, Height, rgba);
        if (what.StartsWith("document")) Assert.NotNull(Photo.FindSheet(Png.Encode(picture), cancellationToken: TestContext.Current.CancellationToken));
        var file = what.Contains("beside") // of the rows of a JPEG, halved three times for this one
            ? Done(Photo.ProcessMany(JpegWriter.Encode(picture, 95, fullChroma: true), [new(), request with { Width = 10 }], cancellationToken: TestContext.Current.CancellationToken)[1])
            : Done(Photo.Process(Png.Encode(picture), request, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(file))[..16]);
    }

    /// <summary>All the ways through the AV1 decoder, which has other instructions on every processor.</summary>
    [Theory]
    [InlineData(PhotoOutput.WebPLossless, null, "7E310FA0A6D23E4E")]
    [InlineData(PhotoOutput.WebP, 40, "9051483F3D6B3FDA")]
    public void Pictures_from_avif_are_the_same_everywhere(PhotoOutput output, int? width, string expected)
    {
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in AvifTests.Samples) all.AppendData(Done(Photo.Process(file, new() { Output = output, Width = width }, cancellationToken: TestContext.Current.CancellationToken)));
        Assert.Equal(expected, Convert.ToHexString(all.GetHashAndReset())[..16]);
    }

    [Theory, InlineData(PhotoOutput.WebPLossless, "6DBDB2B533EC353E"), InlineData(PhotoOutput.WebP, "39007AD91021DD68")]
    public void Animations_are_the_same_everywhere(PhotoOutput output, string expected)
    {
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in new[] { MotionTests.Scene(120, 90, 5), MotionTests.Scene(120, 90, 5, blinking: true), MotionTests.Gif(3, 80, 60, 8), MotionTests.WebPOf(3, 80, 60, 8) })
            foreach (int? width in new int?[] { null, 50 }) all.AppendData(Done(Photo.Process(file, new() { KeepAnimation = true, Output = output, Width = width }, cancellationToken: TestContext.Current.CancellationToken)));
        Assert.Equal(expected, Convert.ToHexString(all.GetHashAndReset())[..16]);
    }

    [Theory, InlineData(100, 50), InlineData(50, 100), InlineData(100, 100), InlineData(13, 13)]
    public void A_jpeg_hidden_in_another_is_not_shown(int width, int height)
    {
        // FF 00 is no marker. A reader that skips it as a segment sees one photo, a reader that looks for the next marker sees the other.
        byte[] outer = Samples.File(PhotoFormat.Jpeg, 100, 100), inner = Samples.File(PhotoFormat.Jpeg, width, height);
        var length = inner.Length - 2 + 2;
        byte[] file = [0xFF, 0xD8, 0xFF, 0x00, (byte)(length >> 8), (byte)length, .. inner.AsSpan(2), .. outer.AsSpan(2)];
        Assert.False(PhotoHeader.TryRead(file, out _));
        foreach (var request in new PhotoRequest[] { new(), new() { Width = 8 }, new() { Crop = new(0, 99, 1, 1) } })
            Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken)).Reason);
    }

    /// <summary>
    /// A JPEG with one scan is read while the result is written. When anything but the end follows, all of it is read first. Nobody may see the difference.
    /// </summary>
    [Theory, InlineData(SKJpegEncoderDownsample.Downsample420), InlineData(SKJpegEncoderDownsample.Downsample422), InlineData(SKJpegEncoderDownsample.Downsample444)]
    public void A_jpeg_read_row_by_row_gives_the_same_file_as_one_read_at_once(SKJpegEncoderDownsample sampling)
    {
        var file = Rough(211, 157, sampling);
        var scan = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xDA]);
        byte[] comment = [.. file.AsSpan(..^2), 0xFF, 0xFE, 0, 2, 0xFF, 0xD9], twice = [.. file.AsSpan(..^2), .. file.AsSpan(scan)];
        foreach (var orientation in new ushort[] { 1, 3, 6 })
            foreach (var output in Enum.GetValues<PhotoOutput>())
                foreach (var request in new PhotoRequest[] { new(), new() { Width = 90 }, new() { Width = 20 }, new() { Width = 3 }, new() { Crop = new(33, 41, 77, 60) }, new() { Crop = new(33, 41, 77, 60), Width = 50, Height = 50, Fit = PhotoFit.Cover } })
                {
                    var expected = Make(comment);
                    Assert.Equal(expected, Make(file));
                    Assert.Equal(expected, Make(twice));

                    byte[] Make(byte[] jpeg) => Done(Photo.Process(Samples.WithExif(jpeg, orientation), request with { Output = output }, cancellationToken: TestContext.Current.CancellationToken));
                }
    }

    /// <summary>By the time the damage is found the first rows have been saved already.</summary>
    [Fact]
    public void A_jpeg_damaged_near_its_end_gives_no_photo()
    {
        var file = Rough(400, 300, SKJpegEncoderDownsample.Downsample420);
        var scan = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xDA]);
        List<byte[]> broken = [file[..^40], file[..^(file.Length / 3)], [.. file.AsSpan(..^2), .. file.AsSpan(scan..^500)], [.. file.AsSpan(..^2), 0xFF, 0xDB, 0, 3, 0, 0xFF, 0xD9]];
        foreach (var back in new[] { 60, 700, file.Length / 2 })
        {
            var marker = (byte[])file.Clone(); // nothing after a marker belongs to the scan
            (marker[^back], marker[^(back - 1)]) = (0xFF, 0xD3);
            broken.Add(marker);
        }
        foreach (var output in Enum.GetValues<PhotoOutput>())
            foreach (var request in new PhotoRequest[] { new(), new() { Width = 200 }, new() { Width = 30 }, new() { Crop = new(0, 0, 50, 20) }, new() { Crop = new(0, 0, 50, 20), Width = 20 } })
                foreach (var orientation in new ushort[] { 1, 8 })
                {
                    Done(Photo.Process(Samples.WithExif(file, orientation), request with { Output = output }, cancellationToken: TestContext.Current.CancellationToken));
                    Assert.All(broken, jpeg => Assert.Equal(PhotoRejection.Damaged,
                        Assert.IsType<PhotoResult.Rejected>(Photo.Process(Samples.WithExif(jpeg, orientation), request with { Output = output }, cancellationToken: TestContext.Current.CancellationToken)).Reason));
                }
    }

    /// <summary>What a photo takes depends on its width and on the size of the result, not on how many pixels it has. All of them together are 46 MB here. A JPEG being written keeps
    /// up to 16 MB of symbols until it knows how often each one occurs.</summary>
    [Theory]
    [InlineData(null, PhotoOutput.Jpeg, false, 10)]
    [InlineData(1600, PhotoOutput.Jpeg, false, 4)]
    [InlineData(320, PhotoOutput.Jpeg, false, 2)]
    [InlineData(320, PhotoOutput.WebP, false, 2)]
    [InlineData(320, PhotoOutput.WebP, true, 5)]
    public void A_large_jpeg_takes_little_memory(int? width, PhotoOutput output, bool progressive, int megabytes)
    {
        const int Width = 4000, Height = 2880;
        var file = progressive ? Empty() : JpegWriter.Encode(new(Width, Height, [.. Enumerable.Range(0, Width * Height).SelectMany(i => (byte[])[(byte)(i % Width / 16), (byte)(i / Width / 12), (byte)(i % 91), 255])]), 80)!;
        var request = new PhotoRequest { Width = width, Output = output };
        Done(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = Done(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken));
        Assert.InRange((GC.GetAllocatedBytesForCurrentThread() - before - 2L * result.Length) / 1e6, 0, megabytes);

        // All grey, in two scans. The only code of each table is a single zero, and so are the scans: no change of the average, and nothing else in the block.
        static byte[] Empty()
        {
            var scan = new byte[Width / 8 * Height / 8 / 8];
            byte[] one = [1, .. new byte[15], 0];
            return
            [
                0xFF, 0xD8, 0xFF, 0xDB, 0, 67, 0, .. Enumerable.Repeat((byte)1, 64), 0xFF, 0xC2, 0, 11, 8, Height >> 8, Height & 255, Width >> 8, Width & 255, 1, 1, 0x11, 0,
                0xFF, 0xC4, 0, 20, 0x00, .. one, 0xFF, 0xC4, 0, 20, 0x10, .. one, 0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 0, 0, .. scan, 0xFF, 0xDA, 0, 8, 1, 1, 0, 1, 63, 0, .. scan, 0xFF, 0xD9,
            ];
        }
    }

    /// <summary>
    /// Nor when several results are made at once, wherever in the photo they lie: a piece at the bottom does not make all rows above it wait for the others. All of
    /// the photo is 46 MB here, and a filter keeps rows of its whole width.
    /// </summary>
    [Fact]
    public void Several_results_of_a_large_jpeg_take_little_memory()
    {
        const int Width = 4000, Height = 2880;
        var file = JpegWriter.Encode(new(Width, Height, [.. Enumerable.Range(0, Width * Height).SelectMany(i => (byte[])[(byte)(i % Width / 16), (byte)(i / Width / 12), (byte)(i % 91), 255])]), 80)!;
        PhotoRequest top = new() { Crop = new(0, 0, Width, 40), Output = PhotoOutput.Jpeg }, bottom = top with { Crop = new(0, Height - 40, Width, 40) }, middle = top with { Crop = new(0, 1400, Width, 40) };
        foreach (var (requests, megabytes) in new (PhotoRequest[], int)[]
        {
            ([top, bottom], 8), ([bottom, top], 8), ([bottom with { Width = 300 }, top], 8), ([bottom, middle with { Width = 300 }, top with { Width = 300 }], 11),
            ([bottom with { Width = 300 }, top with { Width = 300 }], 8), ([top with { Crop = new(0, 0, 4, Height), Width = 2, Height = 20 }, bottom], 8),
            ([new() { Width = 96 }, new() { Width = 480 }, new() { Width = 700, Output = PhotoOutput.Jpeg }], 9),
        })
        {
            Photo.ProcessMany(file, requests, cancellationToken: TestContext.Current.CancellationToken);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var results = Photo.ProcessMany(file, requests, cancellationToken: TestContext.Current.CancellationToken);
            var taken = (GC.GetAllocatedBytesForCurrentThread() - before) / 1e6;
            Assert.All(results, result => Done(result));
            Assert.True(taken < megabytes, $"{taken:0.0} MB: {string.Join("; ", requests.AsEnumerable())}");
        }
    }

    /// <summary>A photo that has to be turned goes to its new place row by row. It is never there both ways, which would take 7 MB more here.</summary>
    [Fact]
    public void Several_results_of_a_turned_jpeg_take_no_more_memory_than_of_an_upright_one()
    {
        const int Width = 2400, Height = 1728;
        var file = JpegWriter.Encode(new(Width, Height, [.. Enumerable.Range(0, Width * Height).SelectMany(i => (byte[])[(byte)(i % Width / 16), (byte)(i / Width / 12), (byte)(i % 91), 255])]), 80)!;
        var upright = Taken(1, new() { Width = 1600 }, new() { Width = 700, Output = PhotoOutput.Jpeg }, new() { Width = 96 });
        foreach (ushort orientation in new[] { 2, 3, 4, 5, 6, 7, 8 })
        {
            var taken = Taken(orientation, new() { Height = orientation >= 5 ? 1600 : 1152 }, new() { Height = orientation >= 5 ? 700 : 504, Output = PhotoOutput.Jpeg }, new() { Height = orientation >= 5 ? 96 : 69 });
            Assert.True(taken < upright + 2, $"{taken:0.0} MB turned by {orientation}, {upright:0.0} upright");
        }

        double Taken(ushort orientation, params PhotoRequest[] requests)
        {
            var photo = Samples.WithExif(file, orientation);
            Photo.ProcessMany(photo, requests, cancellationToken: TestContext.Current.CancellationToken);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var results = Photo.ProcessMany(photo, requests, cancellationToken: TestContext.Current.CancellationToken);
            var taken = (GC.GetAllocatedBytesForCurrentThread() - before) / 1e6;
            Assert.All(results, result => Done(result));
            return taken;
        }
    }

    private static byte[] Rough(int width, int height, SKJpegEncoderDownsample sampling)
    {
        using var bitmap = Samples.Rough(width, height);
        using var pixels = bitmap.PeekPixels();
        using var data = pixels.Encode(new SKJpegEncoderOptions(85, sampling, SKJpegEncoderAlphaOption.Ignore));
        return data!.ToArray();
    }

    [Theory, InlineData(PhotoOutput.Png), InlineData(PhotoOutput.WebPLossless), InlineData(PhotoOutput.WebP)]
    public void Colours_that_were_made_transparent_do_not_come_back(PhotoOutput output)
    {
        var secret = new byte[48 * 48 * 4];
        for (var i = 0; i < secret.Length; i += 4)
        {
            var hidden = i / 4 % 48 < 24;
            (secret[i], secret[i + 1], secret[i + 2], secret[i + 3]) = hidden ? ((byte)(i * 7), (byte)(i * 13), (byte)200, (byte)0) : ((byte)90, (byte)90, (byte)90, (byte)255);
        }
        var file = Png.Encode(new(48, 48, secret), ct: TestContext.Current.CancellationToken);
        Assert.Equal(secret, Png.Decode(file)!.Rgba);
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = output }, cancellationToken: TestContext.Current.CancellationToken));
        var back = output == PhotoOutput.Png ? Png.Decode(done.Bytes)! : WebP.Decode(done.Bytes)!;
        for (var i = 0; i < secret.Length; i += 4)
        {
            Assert.Equal(secret[i + 3], back.Rgba[i + 3]);
            if (secret[i + 3] != 0) continue;
            if (output != PhotoOutput.WebP) Assert.Equal([0, 0, 0], back.Rgba.AsSpan(i, 3).ToArray());
            else Assert.All(back.Rgba.AsSpan(i, 3).ToArray(), value => Assert.InRange(value, 80, 100)); // the colour of its visible neighbours
        }
    }

    [Fact]
    public void Nobody_else_can_make_a_third_kind_of_result() =>
        Assert.All(typeof(PhotoResult).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic), c => Assert.True(c.IsPrivate));

    [Theory, InlineData(PhotoFormat.Jpeg), InlineData(PhotoFormat.WebP)]
    public void Garbage_in_place_of_a_profile_changes_nothing(PhotoFormat format)
    {
        var plain = Samples.File(format);
        var garbage = RandomNumberGenerator.GetBytes(300);
        byte[] file;
        if (format == PhotoFormat.Jpeg) file = [0xFF, 0xD8, 0xFF, 0xE2, (byte)(316 >> 8), 316 & 0xFF, .. "ICC_PROFILE\0"u8, 1, 1, .. garbage, .. plain.AsSpan(2)];
        else
        {
            byte[] body = [.. "VP8X"u8, 10, 0, 0, 0, 0x20, 0, 0, 0, 63, 0, 0, 47, 0, 0, .. "ICCP"u8, 300 & 0xFF, 300 >> 8, 0, 0, .. garbage, .. plain.AsSpan(12)];
            file = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, .. body];
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        }
        Assert.Same(Colour.Unknown, Colour.Of(file, format));
        var request = new PhotoRequest { Width = 20 };
        Assert.Equal(Done(Photo.Process(plain, request, cancellationToken: TestContext.Current.CancellationToken)), Done(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken)));
    }

    /// <summary>Damage anywhere, above all in what describes the photo, and every kind of request. KADR_FUZZ is the number of seconds for a long run.</summary>
    [Fact]
    public void Broken_photos_give_a_result_and_never_throw()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("KADR_FUZZ")?.Split(' ')[0], out var wanted) ? wanted : 0;
        var (seed, clock) = (seconds > 0 ? Random.Shared.Next() : 41, System.Diagnostics.Stopwatch.StartNew());
        var random = new Random(seed);
        if (seconds > 0) TestContext.Current.TestOutputHelper?.WriteLine($"seed {seed}"); // known also when the test fails
        using var space = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.TwoDotTwo, SKColorSpaceXyz.DisplayP3);
        using var wide = new SKBitmap(new SKImageInfo(48, 36, SKColorType.Rgba8888, SKAlphaType.Opaque, space));
        wide.Erase(new SKColor(200, 90, 40));
        List<byte[]> files = [Samples.WebP(48, 36, 90, 60), Samples.WebP(48, 36, 90, null), Samples.Gif(40, 30), Samples.File(PhotoFormat.Bmp), Samples.Progressive(),
            Samples.Encode(wide, SKEncodedImageFormat.Png), Samples.Encode(wide, SKEncodedImageFormat.Jpeg), Samples.Encode(wide, SKEncodedImageFormat.Webp),
            Samples.WithExif(Samples.File(PhotoFormat.Jpeg), 6), With(Samples.File(PhotoFormat.Png), Chunk("cICP", [12, 13, 0, 1])), With(Samples.File(PhotoFormat.Png), Chunk("gAMA", [0, 0, 0x80, 0])),
            .. AvifTests.Samples, .. ColourTableTests.Photos(), .. HighRangeTests.Photos(), .. TiffTests.Samples, .. Enumerable.Range(0, 6).SelectMany(i => (byte[][])[MotionTests.Gif(i, 40, 30, 5), MotionTests.WebPOf(i, 40, 30, 4)])];
        var outputs = Enum.GetValues<PhotoOutput>();
        var logo = Samples.WebP(16, 12, 0, null);
        var pages = UprightTests.Small();
        var limits = new PhotoLimits { MaxPixels = 200_000, MaxFrames = 8, MaxAnimationPixels = 60_000 }.Accepting(PhotoFormats.Tiff);
        var (round, done, turned) = (0, 0, 0);
        for (; seconds > 0 ? clock.Elapsed.TotalSeconds < seconds : round < 1_500; round++)
        {
            var page = round % 20 == 0; // of text, and to be turned
            var whole = round % 80 == 0; // one page in four stays as it is, so that some are turned whatever the damage does to the others
            var broken = page ? (byte[])pages[random.Next(pages.Length)].Clone() : random.Next(6) == 0 ? Samples.Patched(files, round, random) : (byte[])files[round % files.Count].Clone();
            for (var i = whole ? 0 : random.Next(1, 6); i > 0; i--) broken[Place(broken)] = random.Next(4) switch { 0 => 0, 1 => 255, _ => (byte)random.Next(256) };
            if (broken.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50]) && random.Next(4) > 0) try { PngTests.FixChecksums(broken); } catch (ArgumentException) { } // lengths may be damaged
            var requests = new PhotoRequest[random.Next(3) == 0 ? random.Next(2, 5) : 1];
            for (var i = 0; i < requests.Length; i++) requests[i] = page ? Still() with { Document = Paper() with { Upright = true } } : Any();
            var file = broken.AsMemory(0, !whole && random.Next(8) == 0 ? random.Next(broken.Length) : broken.Length);
            try
            {
                var results = Photo.ProcessMany(file.Span, requests, limits, TestContext.Current.CancellationToken);
                if (results.Any(result => result is PhotoResult.Done)) done++;
                if (results.Any(result => result is PhotoResult.Done { DocumentTurn: > 0 })) turned++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Assert.Fail($"Seed {seed}, round {round}, {string.Join("; ", requests.AsEnumerable())}: {e}{Environment.NewLine}{Convert.ToBase64String(broken.AsSpan(0, Math.Min(broken.Length, 3000)))}");
            }
        }
        Assert.InRange(done, round / 10, round);
        Assert.True(turned > 0, "No page was turned.");
        if (seconds > 0) TestContext.Current.TestOutputHelper?.WriteLine($"{round} photos, {done} still readable, {turned} turned, seed {seed}");

        // Mostly where the photo is described: at the beginning, and in our TIFF files at the end.
        int Place(byte[] file)
        {
            if (random.Next(3) == 0) return random.Next(file.Length);
            var tables = file.AsSpan().StartsWith("II*\0"u8) || file.AsSpan().StartsWith("MM\0*"u8);
            var place = random.Next(Math.Min(tables ? 260 : 400, file.Length));
            return tables ? file.Length - 1 - place : place;
        }

        PhotoRequest Any() => random.Next(2) == 0 ? Still() : Still() with { KeepAnimation = true, Document = null, Output = random.Next(3) switch { 0 => PhotoOutput.WebP, 1 => PhotoOutput.WebPLossless, _ => PhotoOutput.Auto } };

        // One in four asks for no size and for no other change, as those do who only want the metadata gone.
        PhotoRequest Still() => random.Next(4) == 0 ? new() { KeepEncoded = true, Output = outputs[random.Next(outputs.Length)], MaxOutputBytes = random.Next(4) == 0 ? random.Next(1, 1500) : null } : new()
        {
            PageIndex = random.Next(8) == 0 ? random.Next(4) : 0, Width = random.Next(1, 60), Height = random.Next(1, 60), Output = outputs[random.Next(outputs.Length)], Quality = random.Next(1, 101),
            Fit = (PhotoFit)random.Next(4), Crop = random.Next(3) == 0 ? new(random.Next(9), random.Next(9), random.Next(1, 30), random.Next(1, 30)) : null,
            Focus = random.Next(4) == 0 ? new(random.NextDouble(), random.NextDouble()) : null,
            Background = random.Next(4) == 0 ? new(200, 100, 50) : null, MaxOutputBytes = random.Next(4) == 0 ? random.Next(1, 1500) : null,
            Document = random.Next(4) == 0 ? Paper() : null,
            Overlay = random.Next(4) == 0 ? new(logo) { Size = 1 - random.NextDouble(), Place = new(random.NextDouble(), random.NextDouble()), Margin = random.NextDouble() / 2, Opacity = 1 - random.NextDouble() } : null,
        };
        PhotoDocument Paper() => new() { Sharpen = random.Next(2) == 0, Upright = random.Next(2) == 0, Sheet = random.Next(3) switch { 0 => new(Near(0, 0), Near(1, 0), Near(1, 1), Near(0, 1)), 1 => Steep(), _ => null } };
        PhotoPoint Near(int x, int y) => new(x + random.NextDouble() * 0.4 - 0.2, y + random.NextDouble() * 0.4 - 0.2);
        // A sheet seen nearly from its edge: one side is much shorter than the other.
        PhotoSheet Steep()
        {
            var (middle, half) = (0.3 + random.NextDouble() * 0.4, 0.002 + random.NextDouble() * 0.05);
            return random.Next(2) == 0 ? new(new(0.1, middle - half), new(0.9, 0), new(0.9, 1), new(0.1, middle + half)) : new(new(0, 0.1), new(1, 0.1), new(middle + half, 0.9), new(middle - half, 0.9));
        }
    }

    private static byte[] Done(PhotoResult result) => Assert.IsType<PhotoResult.Done>(result).Bytes;

    private static byte[] With(byte[] png, byte[] chunk)
    {
        byte[] file = [.. png.AsSpan(0, 33), .. chunk, .. png.AsSpan(33)];
        PngTests.FixChecksums(file);
        return file;
    }

    private static byte[] Chunk(string name, byte[] body)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
        return [.. length, .. Encoding.ASCII.GetBytes(name), .. body, 0, 0, 0, 0];
    }

    private static byte[] Pack(byte[] data)
    {
        using var to = new MemoryStream();
        using (var zlib = new ZLibStream(to, CompressionLevel.Fastest)) zlib.Write(data);
        return to.ToArray();
    }

    private static byte[] GreyWithOddCurve() => ColourTableTests.Whole("GRAY", "XYZ ", "kTRC", [.. "para"u8, 0, 0, 0, 0, 0, 9, 0, 0, .. new byte[600]]);
}
