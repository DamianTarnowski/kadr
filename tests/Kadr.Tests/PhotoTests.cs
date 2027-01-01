using System.Runtime.InteropServices;
using System.Buffers.Binary;
using System.Text;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

public sealed class PhotoTests
{
    private static readonly PhotoRequest Same = new() { Output = PhotoOutput.Png };
    private static readonly PhotoLimits All = PhotoLimits.Default.Accepting(PhotoFormats.Tiff);

    public static TheoryData<PhotoFormat> AllFormats => [.. Enum.GetValues<PhotoFormat>().Where(format => format != PhotoFormat.Pixels)];

    [Theory, MemberData(nameof(AllFormats))]
    public void Every_known_format_becomes_every_output(PhotoFormat format)
    {
        var file = Samples.File(format);
        Assert.True(PhotoHeader.TryRead(file, out var header));
        Assert.Equal(format, header.Format);
        foreach (var output in Enum.GetValues<PhotoOutput>())
        {
            var done = Done(Photo.Process(file, new() { Output = output }, All));
            Assert.Equal((header.Width, header.Height), (done.Width, done.Height));
            if (output == PhotoOutput.Avif)
            {
                // Skia is built without a reader for it here. What dav1d makes of such files is in AvifWriterTests.
                Assert.True(PhotoHeader.TryRead(done.Bytes, out var written));
                Assert.Equal(new(PhotoFormat.Avif, done.Width, done.Height), written);
                Assert.Equal(("image/avif", ".avif"), (done.ContentType, done.FileExtension));
                continue;
            }
            using var codec = SKCodec.Create(new MemoryStream(done.Bytes));
            Assert.Equal(codec.EncodedFormat.ToString().ToLowerInvariant().Replace("jpeg", "jpg"), done.FileExtension[1..]);
            Assert.Equal((done.ContentType, done.Width, done.Height), ("image/" + codec.EncodedFormat.ToString().ToLowerInvariant(), codec.Info.Width, codec.Info.Height));
        }
    }

    /// <summary>A document has its own way through the file. What it gives must be the same as for a PNG with the same pixels.</summary>
    [Theory, MemberData(nameof(AllFormats))]
    public void Every_known_format_can_be_a_document(PhotoFormat format)
    {
        var file = Samples.File(format);
        var same = Done(Photo.Process(file, Same, All));
        foreach (var document in new PhotoDocument[] { new(), new() { Straighten = false }, new() { Sheet = new(new(0.1, 0.1), new(0.9, 0.1), new(0.9, 0.9), new(0.1, 0.9)) } })
        {
            var done = Done(Photo.Process(file, Same with { Document = document }, All));
            var expected = Done(Photo.Process(same.Bytes, Same with { Document = document }));
            Assert.Equal((expected.Width, expected.Height), (done.Width, done.Height));
            if (format != PhotoFormat.Jpeg) Assert.Equal(expected.Bytes, done.Bytes); // a JPEG is read in parts
        }
        Photo.FindSheet(file, All);
        var broken = file.AsSpan(0, format == PhotoFormat.Gif ? file.Length - 8 : file.Length / 2).ToArray();
        Assert.Equal(PhotoRejection.Damaged, Rejected(Photo.Process(broken, Same with { Document = new() }, All)));
    }

    [Fact]
    public void Tiff_svg_and_text_never_reach_the_decoder()
    {
        Assert.Equal(PhotoRejection.FormatNotAllowed, Rejected(Photo.Process(Samples.Tiff(), Same)));
        foreach (var file in new[] { "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "BM to nie jest obrazek, tylko zwykly tekst"u8.ToArray(), new byte[64] })
            Assert.Equal(PhotoRejection.UnknownFormat, Rejected(Photo.Process(file, Same)));
        Assert.Equal(PhotoRejection.Empty, Rejected(Photo.Process([], Same)));
    }

    [Fact]
    public void The_kind_of_webp_follows_the_picture()
    {
        using var drawing = new SKBitmap(600, 400);
        using (var canvas = new SKCanvas(drawing))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = new(20, 60, 160) };
            for (var i = 0; i < 60; i++) canvas.DrawRect(i * 37 % 560, i * 53 % 380, 7 + i % 40, 3 + i % 9, paint);
        }
        using var photo = Samples.Rough(600, 400);
        var (drawn, taken) = (Samples.Encode(drawing, SKEncodedImageFormat.Png), Samples.Encode(photo, SKEncodedImageFormat.Png));
        var request = new PhotoRequest { Output = PhotoOutput.Auto };
        PhotoResult.Done As(byte[] file, PhotoRequest wanted) => Done(Photo.Process(file, wanted, cancellationToken: TestContext.Current.CancellationToken));

        var exact = As(drawn, request);
        Assert.Equal((PhotoOutput.WebPLossless, null, "image/webp", ".webp"), (exact.Output, exact.Quality, exact.ContentType, exact.FileExtension));
        Assert.Equal(As(drawn, request with { Output = PhotoOutput.WebPLossless }).Bytes, exact.Bytes);
        var lossy = As(taken, request);
        Assert.Equal((PhotoOutput.WebP, 80), (lossy.Output, lossy.Quality));
        Assert.Equal(As(taken, request with { Output = PhotoOutput.WebP }).Bytes, lossy.Bytes);

        // A limit that only one of the two can keep to.
        Assert.Equal(PhotoOutput.WebPLossless, As(drawn, request with { MaxOutputBytes = exact.Bytes.Length }).Output);
        Assert.Equal(PhotoOutput.WebP, As(taken, request with { MaxOutputBytes = lossy.Bytes.Length * 3 / 4 }).Output);
        Assert.Equal(PhotoRejection.OutputTooLarge, Rejected(Photo.Process(drawn, request with { MaxOutputBytes = 100 })));
        using var line = new SKBitmap(300, 1);
        line.Erase(SKColors.Teal);
        Assert.Equal(PhotoOutput.WebPLossless, As(Samples.Encode(line, SKEncodedImageFormat.Png), request).Output);
        foreach (var (width, height) in new[] { (1, 1), (1, 9), (9, 1), (2, 2) })
            Assert.Equal((width, height), As(drawn, request with { Width = width, Height = height, Fit = PhotoFit.Cover }) is var tiny ? (tiny.Width, tiny.Height) : default);
    }

    [Fact]
    public void Limits_are_checked_on_the_header_alone()
    {
        // Only the header is real: had anything been decoded, the answer would be Damaged.
        var bomb = Samples.File(PhotoFormat.Png)[..33];
        BinaryPrimitives.WriteUInt32BigEndian(bomb.AsSpan(16), 60_000);
        BinaryPrimitives.WriteUInt32BigEndian(bomb.AsSpan(20), 60_000);
        Assert.Equal(PhotoRejection.TooLarge, Rejected(Photo.Process(bomb, Same)));

        var photo = Samples.File(PhotoFormat.Jpeg);
        Assert.Equal(PhotoRejection.TooLarge, Rejected(Photo.Process(photo, Same, new() { MaxPixels = 64 * 48 - 1 })));
        Assert.Equal(PhotoRejection.TooLarge, Rejected(Photo.Process(photo, Same, new() { MaxSide = 63 })));
        Assert.Equal(PhotoRejection.TooManyBytes, Rejected(Photo.Process(photo, Same, new() { MaxBytes = photo.Length - 1 })));
        Assert.Equal(PhotoRejection.FormatNotAllowed, Rejected(Photo.Process(photo, Same, new() { Formats = PhotoFormats.Png })));
        Done(Photo.Process(photo, Same, new() { MaxPixels = 64 * 48, MaxSide = 64, MaxBytes = photo.Length }));
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(7), InlineData(8)]
    public void Exif_orientation_is_applied(int orientation)
    {
        // What each orientation does to the stored quarters, written out by hand from the EXIF specification.
        var (a, b, c, d) = (Samples.TopLeft, Samples.TopRight, Samples.BottomLeft, Samples.BottomRight);
        SKColor[] expected = orientation switch
        {
            1 => [a, b, c, d], 2 => [b, a, d, c], 3 => [d, c, b, a], 4 => [c, d, a, b],
            5 => [a, c, b, d], 6 => [c, a, d, b], 7 => [d, b, c, a], _ => [b, d, a, c],
        };
        var done = Done(Photo.Process(Samples.WithExif(Samples.File(PhotoFormat.Jpeg, 80, 48), (ushort)orientation), Same));
        Assert.Equal(orientation >= 5 ? (48, 80) : (80, 48), (done.Width, done.Height));
        AssertQuarters(done, expected);
    }

    [Theory]
    [InlineData(PhotoFormat.Jpeg), InlineData(PhotoFormat.Png), InlineData(PhotoFormat.WebP)]
    public void Orientation_is_found_in_every_format_that_carries_it(PhotoFormat format)
    {
        for (ushort orientation = 1; orientation <= 8; orientation++)
        {
            var file = Samples.WithExif(format, Samples.BigEndianExif(orientation), 80, 48);
            using var codec = SKCodec.Create(new MemoryStream(file)); // the judge
            if (format != PhotoFormat.Png) Assert.Equal(orientation, (int)codec.EncodedOrigin); // Skia does not look for eXIf in PNG
            Assert.Equal(orientation, new Exif(file, format).Orientation);
            Assert.Equal(orientation >= 5 ? 48 : 80, Done(Photo.Process(file, Same)).Width);
        }
    }

    [Fact]
    public void Any_crop_size_and_orientation_stays_inside_the_photo()
    {
        var random = new Random(3);
        foreach (var format in new[] { PhotoFormat.Jpeg, PhotoFormat.Png })
            for (var round = 0; round < 400; round++)
            {
                var orientation = random.Next(1, 9);
                var (width, height) = (random.Next(1, 120), random.Next(1, 120));
                var file = Samples.WithExif(format, Samples.BigEndianExif((ushort)orientation), width, height);
                if (orientation >= 5) (width, height) = (height, width);
                var (x, y) = (random.Next(width), random.Next(height));
                var crop = new PhotoCrop(x, y, random.Next(1, width - x + 1), random.Next(1, height - y + 1));
                var done = Done(Photo.Process(file, new()
                {
                    Crop = crop, Width = random.Next(1, 130), Height = random.Next(1, 130),
                    Fit = (PhotoFit)random.Next(2), Output = PhotoOutput.Png,
                }));
                Assert.True(done.Width <= crop.Width && done.Height <= crop.Height);
            }
    }

    [Fact]
    public void Orientation_crop_and_resize_work_together()
    {
        // Stored 800×400 and turned right: seen as 400×800 with BottomLeft, TopLeft / BottomRight, TopRight.
        var file = Samples.WithExif(Samples.File(PhotoFormat.Jpeg, 800, 400), 6);
        var done = Done(Photo.Process(file, new() { Output = PhotoOutput.Png, Crop = new(0, 0, 400, 400), Width = 50, Height = 50 }));
        Assert.Equal((50, 50), (done.Width, done.Height));
        AssertQuarters(done, [Samples.BottomLeft, Samples.TopLeft, Samples.BottomLeft, Samples.TopLeft]);
        foreach (var outside in new PhotoCrop[] { new(0, 0, 401, 10), new(-1, 0, 10, 10), new(0, -1, 10, 10), new(int.MinValue, int.MinValue, int.MaxValue, int.MaxValue) })
            foreach (var document in new[] { null, new PhotoDocument() }) Assert.Equal(PhotoRejection.CropOutside, Rejected(Photo.Process(file, new() { Crop = outside, Document = document })));
        Assert.Equal(PhotoRejection.CropOutside, Rejected(Photo.Process(file, new() { Crop = new(int.MaxValue, 0, int.MaxValue, 10) })));
    }

    [Theory]
    [InlineData(100, null, PhotoFit.Inside, 100, 50)]
    [InlineData(null, 100, PhotoFit.Inside, 200, 100)]
    [InlineData(100, 100, PhotoFit.Inside, 100, 50)]
    [InlineData(4000, 4000, PhotoFit.Inside, 400, 200)]
    [InlineData(100, 100, PhotoFit.Cover, 100, 100)]
    [InlineData(1000, 1000, PhotoFit.Cover, 200, 200)]
    [InlineData(1, 1, PhotoFit.Inside, 1, 1)]
    public void Size_follows_the_request_and_never_grows(int? width, int? height, PhotoFit fit, int expectedWidth, int expectedHeight)
    {
        foreach (var format in new[] { PhotoFormat.Jpeg, PhotoFormat.Png })
        {
            var done = Done(Photo.Process(Samples.File(format, 400, 200), new() { Width = width, Height = height, Fit = fit, Output = PhotoOutput.Png }));
            Assert.Equal((expectedWidth, expectedHeight), (done.Width, done.Height));
            if (expectedWidth >= 50) AssertQuarters(done, [Samples.TopLeft, Samples.TopRight, Samples.BottomLeft, Samples.BottomRight]);
        }
    }

    [Fact]
    public void Metadata_does_not_survive()
    {
        var file = Samples.WithExif(Samples.File(PhotoFormat.Jpeg), 1);
        Assert.Contains("TAJNY-APARAT", Encoding.Latin1.GetString(file));
        foreach (var output in Enum.GetValues<PhotoOutput>())
        {
            var text = Encoding.Latin1.GetString(Done(Photo.Process(file, new() { Output = output })).Bytes);
            Assert.DoesNotContain("TAJNY-APARAT", text);
            Assert.DoesNotContain("Exif", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ICC", text);
        }
    }

    [Fact]
    public void Transparency_is_kept_or_gets_the_background()
    {
        using var clear = Samples.Quarters(40, 40, alpha: 0);
        var file = Samples.Encode(clear, SKEncodedImageFormat.Png);
        foreach (var output in new[] { PhotoOutput.WebP, PhotoOutput.Png })
            using (var kept = SKBitmap.Decode(Done(Photo.Process(file, new() { Output = output })).Bytes))
                Assert.Equal(0, kept.GetPixel(20, 20).Alpha);
        using var white = SKBitmap.Decode(Done(Photo.Process(file, new() { Output = PhotoOutput.Jpeg })).Bytes);
        AssertNear(SKColors.White, white.GetPixel(20, 20));
        using var blue = SKBitmap.Decode(Done(Photo.Process(file, new() { Output = PhotoOutput.Jpeg, Background = new(0, 0, 200) })).Bytes);
        AssertNear(new(0, 0, 200), blue.GetPixel(20, 20));
        using var filled = SKBitmap.Decode(Done(Photo.Process(file, new() { Output = PhotoOutput.Png, Background = new(0, 0, 200) })).Bytes);
        Assert.Equal(new SKColor(0, 0, 200), filled.GetPixel(20, 20));
    }

    [Theory, MemberData(nameof(AllFormats))]
    public void Files_cut_short_are_damaged(PhotoFormat format)
    {
        var file = Samples.File(format, 200, 150);
        Assert.Equal(PhotoRejection.Damaged, Rejected(Photo.Process(file.AsSpan(0, format == PhotoFormat.Gif ? file.Length - 8 : file.Length / 2), Same, All)));
    }

    [Fact]
    public void A_jpeg_without_its_end_marker_is_still_a_whole_photo()
    {
        foreach (var (width, height) in new[] { (64, 48), (203, 151), (1000, 700) })
        {
            var file = Samples.File(PhotoFormat.Jpeg, width, height);
            Assert.Equal([0xFF, 0xD9], file[^2..]);
            Assert.Equal(Done(Photo.Process(file, Same)).Bytes, Done(Photo.Process(file.AsSpan(0, file.Length - 2), Same)).Bytes);
            Done(Photo.Process([.. file, 0, 0, 0], Same)); // some cameras add something after the end
            foreach (var missing in new[] { 40, file.Length / 20, file.Length / 3 })
                Assert.Equal(PhotoRejection.Damaged, Rejected(Photo.Process(file.AsSpan(0, file.Length - missing), Same)));
        }
    }

    /// <summary>Phones keep an HDR photo as an ordinary JPEG, followed by a second one that says where it is brighter.</summary>
    [Fact]
    public void A_second_jpeg_after_the_first_changes_nothing()
    {
        var file = Samples.File(PhotoFormat.Jpeg, 203, 151);
        Assert.Equal(Done(Photo.Process(file, Same)).Bytes, Done(Photo.Process([.. file, .. Samples.File(PhotoFormat.Jpeg, 640, 480)], Same)).Bytes);
    }

    [Theory, MemberData(nameof(AllFormats))]
    public void Broken_files_give_a_result_and_never_throw(PhotoFormat format)
    {
        var file = Samples.File(format);
        var random = new Random(20261230);
        var limits = All with { MaxPixels = 1_000_000 };
        for (var round = 0; round < 1500; round++)
        {
            var broken = (byte[])file.Clone();
            for (var i = random.Next(1, 9); i > 0; i--)
                broken[random.Next(random.Next(4) == 0 ? broken.Length : Math.Min(64, broken.Length))] = (byte)random.Next(256);
            var length = random.Next(3) == 0 ? random.Next(broken.Length + 1) : broken.Length;
            Assert.NotNull(Photo.Process(broken.AsSpan(0, length), new() { Width = 32 }, limits, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task Stream_is_read_only_up_to_the_limit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var endless = new MemoryStream([.. Samples.File(PhotoFormat.Jpeg), .. new byte[5_000_000]]);
        Assert.Equal(PhotoRejection.TooManyBytes, Rejected(await Photo.ProcessAsync(endless, Same, new() { MaxBytes = 100_000 }, ct)));
        Assert.True(endless.Position < 300_000);
        // A hopeless file is turned away after the first read, long before its end.
        var bomb = new byte[5_000_000];
        Samples.File(PhotoFormat.Png).AsSpan(0, 33).CopyTo(bomb);
        BinaryPrimitives.WriteUInt32BigEndian(bomb.AsSpan(16), 60_000);
        foreach (var (file, reason) in new[] { (new byte[5_000_000], PhotoRejection.UnknownFormat), (bomb, PhotoRejection.TooLarge) })
        {
            using var stream = new MemoryStream(file);
            Assert.Equal(reason, Rejected(await Photo.ProcessAsync(stream, Same, cancellationToken: ct)));
            Assert.True(stream.Position < 200_000); // one read
        }
        // The same answer as for bytes, also when it is wrong in two ways.
        using var both = new MemoryStream(bomb);
        PhotoRequest[] pages = [Same, Same with { PageIndex = 1 }];
        Assert.Equal(Photo.ProcessMany(bomb, pages).Select(Rejected), (await Photo.ProcessManyAsync(both, pages, cancellationToken: ct)).Select(Rejected));
        using var good = new MemoryStream(Samples.File(PhotoFormat.WebP));
        Done(await Photo.ProcessAsync(good, Same, cancellationToken: ct));
    }

    [Fact]
    public void A_senseless_request_throws()
    {
        var file = Samples.File(PhotoFormat.Png);
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Width = 0 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Quality = 101 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Fit = PhotoFit.Cover, Width = 10 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Fit = PhotoFit.Pad, Height = 10 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { MaxOutputBytes = 0 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { MinQuality = 0 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Quality = 50, MinQuality = 51 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Crop = new(0, 0, 0, 5) }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Focus = new(0.5, 1.01) }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Focus = new(double.NaN, 0.5) }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Width = 9, Height = 9, Fit = (PhotoFit)7 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Output = (PhotoOutput)(-1) }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, Same, new() { MaxPixels = 0 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, Same, new() { MaxPixels = long.MaxValue }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, Same, new() { Formats = (PhotoFormats)128 }));
    }

    [Fact]
    public void A_side_too_long_for_webp_is_refused_and_still_fits_png()
    {
        using var strip = new SKBitmap(new SKImageInfo(16_384, 1));
        var file = Samples.Encode(strip, SKEncodedImageFormat.Png);
        Assert.Contains("WebP", Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, new())).Message);
        Assert.Equal(16_384, Done(Photo.Process(file, Same)).Width);
        Assert.Equal(8_000, Done(Photo.Process(file, new() { Width = 8_000 })).Width);
    }

    [Theory, InlineData(16_383), InlineData(16_384), InlineData(16_385)]
    public void Lossless_webp_may_be_one_pixel_longer_than_lossy(int side)
    {
        foreach (var (width, height) in new[] { (side, 1), (1, side) })
        {
            using var strip = new SKBitmap(new SKImageInfo(width, height));
            strip.Erase(new SKColor(10, 200, 90));
            var file = Samples.Encode(strip, SKEncodedImageFormat.Png);
            foreach (var (output, longest) in new[] { (PhotoOutput.WebP, 16_383), (PhotoOutput.WebPLossless, 16_384) })
            {
                var result = Photo.Process(file, new() { Output = output }, new() { MaxSide = 20_000 });
                if (side > longest) Assert.Equal(PhotoRejection.OutputTooLarge, Assert.IsType<PhotoResult.Rejected>(result).Reason);
                else Assert.Equal((width, height), (Done(result).Width, Done(result).Height));
            }
        }
    }

    [Fact]
    public void An_avif_is_no_longer_than_other_programs_open()
    {
        foreach (var (width, height) in new[] { (32_768, 1), (32_769, 1), (1, 32_769) })
        {
            using var strip = new SKBitmap(new SKImageInfo(width, height));
            strip.Erase(new SKColor(10, 200, 90));
            var result = Photo.Process(Samples.Encode(strip, SKEncodedImageFormat.Png), new() { Output = PhotoOutput.Avif }, new() { MaxSide = 65_535 });
            if (Math.Max(width, height) > 32_768) Assert.Equal(PhotoRejection.OutputTooLarge, Assert.IsType<PhotoResult.Rejected>(result).Reason);
            else Assert.Equal((width, height), (Done(result).Width, Done(result).Height));
        }
    }

    [Fact]
    public void Wide_gamut_colours_become_srgb()
    {
        using var p3 = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var bitmap = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Rgba8888, SKAlphaType.Opaque, p3));
        bitmap.GetPixelSpan().Fill(0xFF);
        for (var i = 0; i < 16 * 16; i++) (bitmap.GetPixelSpan()[i * 4], bitmap.GetPixelSpan()[i * 4 + 1], bitmap.GetPixelSpan()[i * 4 + 2]) = (200, 120, 80);
        using var result = SKBitmap.Decode(Done(Photo.Process(Samples.Encode(bitmap, SKEncodedImageFormat.Png), Same)).Bytes);
        // Display P3 (200,120,80) in sRGB, from the published matrices; ignoring the profile would leave 200,120,80.
        AssertClose((213, 115, 70), result.GetPixel(8, 8));
    }

    [Theory, InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(7), InlineData(8)]
    public void Nothing_outside_the_crop_shows_in_the_result(ushort orientation)
    {
        // Four quarters, each of one colour. A crop that ends where the colour does has to stay in that colour at every size.
        var file = Samples.WithExif(PhotoFormat.Png, Samples.BigEndianExif(orientation), 80, 80);
        foreach (var (x, y) in new[] { (0, 0), (40, 0), (0, 40), (40, 40) })
            foreach (var side in new[] { 40, 39, 23, 9, 2, 1 })
                foreach (var fit in Enum.GetValues<PhotoFit>())
                {
                    var small = Codecs.Png.Decode(Done(Photo.Process(file, new() { Crop = new(x, y, 40, 40), Width = side, Height = Math.Max(1, side / 2), Fit = fit, Output = PhotoOutput.Png })).Bytes)!;
                    var seen = small.Rgba.Chunk(4).Where(pixel => fit != PhotoFit.Pad || pixel[3] > 0).ToArray(); // its frame is transparent
                    Assert.All(seen, pixel => Assert.Equal(seen[0], pixel));
                }
    }

    [Theory, InlineData(false), InlineData(true)]
    public void What_Cover_cuts_off_leaves_no_trace(bool tall)
    {
        // White between two coloured bars, as in a photo of a slide or a film. Cover cuts exactly the bars.
        foreach (var colour in new[] { SKColors.Black, SKColors.Red })
        {
            using var bitmap = new SKBitmap(new SKImageInfo(tall ? 64 : 128, tall ? 128 : 64, SKColorType.Rgba8888, SKAlphaType.Opaque));
            for (var y = 0; y < bitmap.Height; y++)
                for (var x = 0; x < bitmap.Width; x++) bitmap.Put(x, y, (tall ? y : x) is >= 32 and < 96 ? SKColors.White : colour);
            var file = Samples.Encode(bitmap, SKEncodedImageFormat.Png);
            foreach (var side in new[] { 64, 63, 32, 17, 5, 1 })
                foreach (var crop in new PhotoCrop?[] { null, tall ? new(0, 8, 64, 112) : new(8, 0, 112, 64) })
                {
                    var small = Codecs.Png.Decode(Done(Photo.Process(file, new() { Width = side, Height = side, Fit = PhotoFit.Cover, Crop = crop, Output = PhotoOutput.Png })).Bytes)!;
                    Assert.True(small.Rgba.All(value => value == 255), $"{colour}, {side} pixels");
                }
        }
    }

    /// <summary>The result is the same as with a crop put there by hand: around the place, but never over an edge.</summary>
    [Theory]
    [InlineData(0.5, 0.5, 100)]
    [InlineData(0.4, 0.9, 70)]
    [InlineData(0, 0, 0)]
    [InlineData(0.05, 1, 0)]
    [InlineData(0.97, 0.2, 200)]
    [InlineData(1, 1, 200)]
    public void Cover_keeps_the_place_in_focus(double x, double y, int left)
    {
        var wide = Samples.WithExif(Samples.File(PhotoFormat.Jpeg, 300, 100), 1);
        var turned = Samples.WithExif(Samples.File(PhotoFormat.Jpeg, 100, 300), 6); // seen as 300×100
        foreach (var file in new[] { wide, turned })
            foreach (var side in new[] { 100, 40, 300 })
            {
                var cover = Same with { Width = side, Height = side, Fit = PhotoFit.Cover };
                Assert.Equal(Done(Photo.Process(file, cover with { Crop = new(left, 0, 100, 100) })).Bytes, Done(Photo.Process(file, cover with { Focus = new(x, y) })).Bytes);
            }
        // The place belongs to the whole photo, and what the crop leaves out does not come back.
        var part = Same with { Width = 50, Height = 100, Fit = PhotoFit.Cover, Crop = new(110, 0, 150, 100) };
        Assert.Equal(Done(Photo.Process(wide, part with { Crop = new(Math.Clamp((int)(x * 300) - 25, 110, 210), 0, 50, 100) })).Bytes, Done(Photo.Process(wide, part with { Focus = new(x, y) })).Bytes);
        Assert.Equal(Done(Photo.Process(wide, Same)).Bytes, Done(Photo.Process(wide, Same with { Focus = new(x, y) })).Bytes);
    }

    [Theory]
    [InlineData(PhotoOutput.WebP, 95, false)]
    [InlineData(PhotoOutput.WebP, 80, true)]
    [InlineData(PhotoOutput.Jpeg, 95, false)]
    [InlineData(PhotoOutput.Jpeg, 80, false)]
    public void A_result_fits_in_the_bytes_allowed_at_the_best_quality_they_give(PhotoOutput output, int quality, bool clear)
    {
        using var rough = Samples.Rough(200, 150);
        using var picture = new SKBitmap(new SKImageInfo(200, 150, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (var x = 0; x < 200; x++) for (var y = 0; y < 150; y++) picture.Put(x, y, rough.GetPixel(x, y).WithAlpha((byte)(clear ? Math.Min(255, x * 2) : 255)));
        var file = Samples.Encode(picture, SKEncodedImageFormat.Png);
        using (var stored = SKBitmap.Decode(file)) Assert.Equal(clear ? 100 : 255, stored.GetPixel(50, 9).Alpha);
        var request = new PhotoRequest { Output = output, Quality = quality };
        var free = Done(Photo.Process(file, request));
        Assert.Equal(quality, free.Quality);
        foreach (var enough in new[] { free.Bytes.Length, int.MaxValue })
            Assert.Equal(free.Bytes, Done(Photo.Process(file, request with { MaxOutputBytes = enough })).Bytes);
        foreach (var goal in new[] { quality - 1, 70, 41, 40 })
        {
            var most = Done(Photo.Process(file, request with { Quality = goal })).Bytes.Length;
            if (most >= free.Bytes.Length) continue;
            var done = Done(Photo.Process(file, request with { MaxOutputBytes = most, MinQuality = 40 }));
            Assert.InRange(done.Bytes.Length, most * 0.9, most);
            Assert.InRange(done.Quality!.Value, Math.Max(40, goal - 3), quality - 1);
            Assert.Equal(Done(Photo.Process(file, request with { Quality = done.Quality.Value })).Bytes, done.Bytes);
        }
        var no = Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, request with { MaxOutputBytes = 50 }));
        Assert.Equal(PhotoRejection.OutputTooLarge, no.Reason);
        Assert.Contains($"quality {quality / 2}", no.Message);
        // Below the lowest quality nothing is tried.
        var low = request with { Quality = 20, MinQuality = 20 };
        var small = Done(Photo.Process(file, low)).Bytes.Length;
        Assert.Equal(20, Done(Photo.Process(file, low with { MaxOutputBytes = small })).Quality);
        Assert.Equal(PhotoRejection.OutputTooLarge, Rejected(Photo.Process(file, low with { MaxOutputBytes = small - 1 })));
    }

    [Theory]
    [InlineData(PhotoFormat.Jpeg)]
    [InlineData(PhotoFormat.Png)]
    [InlineData(PhotoFormat.WebP)]
    [InlineData(PhotoFormat.Gif)]
    [InlineData(PhotoFormat.Bmp)]
    public async Task Many_results_are_what_each_request_gives_alone(PhotoFormat format)
    {
        // Full of ways to disturb one another: the same pixels with and without transparency, turned, cut, in a frame, at the original size.
        var file = Samples.File(format, 220, 150);
        foreach (var photo in format == PhotoFormat.Jpeg ? new[] { file, Samples.WithExif(file, 6), Samples.WithExif(file, 3) } : [file])
        {
            PhotoRequest[] requests =
            [
                new() { Output = PhotoOutput.Jpeg, Background = new(0, 0, 200) }, new() { Output = PhotoOutput.Png }, new(), new() { Output = PhotoOutput.WebPLossless },
                new() { Width = 120, Height = 120, Output = PhotoOutput.Png }, new() { Width = 90, Height = 140, Fit = PhotoFit.Cover, Focus = new(0.9, 0.1) },
                new() { Crop = new(20, 30, 90, 80), Width = 60, Output = PhotoOutput.Jpeg }, new() { Crop = new(1, 1, 100, 100), Output = PhotoOutput.Png }, new() { Crop = new(200, 100, 100, 100) },
                new() { Width = 200, Height = 200, Fit = PhotoFit.Pad, Output = PhotoOutput.Png }, new() { MaxOutputBytes = 10 }, new() { Output = PhotoOutput.Png },
            ];
            var many = Photo.ProcessMany(photo, requests);
            Assert.Equal(requests.Length, many.Count);
            Assert.Equal(PhotoRejection.CropOutside, Rejected(many[8]));
            Assert.Equal(PhotoRejection.OutputTooLarge, Rejected(many[10]));
            foreach (var (result, request) in many.Zip(requests)) Same(Photo.Process(photo, request), result);
            using var stream = new MemoryStream(photo);
            foreach (var (one, other) in many.Zip(await Photo.ProcessManyAsync(stream, requests, cancellationToken: TestContext.Current.CancellationToken))) Same(one, other);
            Array.Reverse(requests);
            foreach (var (one, other) in many.Reverse().Zip(Photo.ProcessMany(photo, requests))) Same(one, other);
        }
        Assert.Empty(Photo.ProcessMany(file, []));

        static void Same(PhotoResult one, PhotoResult other)
        {
            Assert.Equal(one.ToString(), other.ToString());
            if (one is PhotoResult.Done { Bytes: var bytes }) Assert.Equal(bytes, Done(other).Bytes);
        }
    }

    [Fact]
    public void A_small_result_beside_a_large_one_looks_as_it_does_alone()
    {
        using var rough = Samples.Rough(1200, 900);
        foreach (var file in new[] { Samples.Encode(rough, SKEncodedImageFormat.Jpeg), Samples.WithExif(Samples.Encode(rough, SKEncodedImageFormat.Jpeg), 8) })
        {
            PhotoRequest[] requests = [Same with { Width = 50, Height = 50 }, Same, Same with { Width = 300, Height = 200, Fit = PhotoFit.Cover }, Same with { Width = 1, Height = 1 }];
            var many = Photo.ProcessMany(file, requests);
            Assert.Equal(Done(Photo.Process(file, Same)).Bytes, Done(many[1]).Bytes);
            foreach (var i in new[] { 0, 2, 3 })
            {
                var (alone, beside) = (Codecs.Png.Decode(Done(Photo.Process(file, requests[i])).Bytes)!, Codecs.Png.Decode(Done(many[i]).Bytes)!);
                Assert.Equal((alone.Width, alone.Height), (beside.Width, beside.Height));
                Assert.InRange(alone.Rgba.Zip(beside.Rgba, (a, b) => (a - b) * (a - b)).Average(), 0, 4);
            }
        }
    }

    [Fact]
    public void A_file_that_is_refused_is_refused_for_every_request()
    {
        PhotoRequest[] requests = [Same with { Width = 20 }, new() { Output = PhotoOutput.Jpeg }];
        var (jpeg, png) = (Samples.File(PhotoFormat.Jpeg, 200, 150), Samples.File(PhotoFormat.Png, 200, 150));
        foreach (var (file, reason) in new[] { ([], PhotoRejection.Empty), (Samples.Tiff(), PhotoRejection.FormatNotAllowed), (jpeg[..(jpeg.Length / 2)], PhotoRejection.Damaged), (png[..(png.Length / 2)], PhotoRejection.Damaged) })
            Assert.All(Photo.ProcessMany(file, requests), result => Assert.Equal(reason, Rejected(result)));
        Assert.ThrowsAny<ArgumentException>(() => Photo.ProcessMany(jpeg, [Same, new() { Width = 0 }]));
        Assert.ThrowsAny<ArgumentException>(() => Photo.ProcessMany(jpeg, [Same, null!]));
        Assert.ThrowsAny<ArgumentException>(() => Photo.ProcessMany(jpeg, null!));
    }

    /// <summary>Sizes of files that do not exist: the best quality is found with any of them, and a quality at which the format cannot hold the picture is only one more that is too high.</summary>
    [Fact]
    public void The_quality_that_fits_is_found_for_any_sizes()
    {
        var random = new Random(3);
        for (var round = 0; round < 3_000; round++)
        {
            var sizes = new int[101];
            for (var i = 1; i <= 100; i++) sizes[i] = sizes[i - 1] + random.Next(1, round % 3 == 0 ? 2 : 400) * (random.Next(40) == 0 ? 50 : 1);
            var (highest, lowest) = (random.Next(1, 101), 0);
            lowest = random.Next(1, highest + 1);
            var holds = round % 4 == 0 ? random.Next(1, 101) : 100; // above that there is no file
            var most = random.Next(1, sizes[100] + 100);
            var tries = 0;
            var (file, quality) = Engine.Fitting(q => { tries++; return q > holds ? null : new byte[sizes[q]]; }, Codecs.JpegWriter.Percent, new() { Quality = highest, MinQuality = lowest, MaxOutputBytes = most });
            var best = Enumerable.Range(lowest, highest - lowest + 1).Where(q => q <= holds && sizes[q] <= most).DefaultIfEmpty(0).Max();
            Assert.InRange(tries, 1, 13);
            if (best == 0) Assert.True(quality == lowest && (file is null || file.Length > most), $"round {round}");
            else Assert.True(file!.Length == sizes[quality] && file.Length <= most && (quality == best || file.Length >= most * 0.98), $"round {round}: {quality} instead of {best}");
        }
    }

    /// <summary>Drawn pictures of which each takes less at a quality above the lowest.</summary>
    [Theory, InlineData(PhotoOutput.Jpeg, 35, 19), InlineData(PhotoOutput.WebP, 55, 29), InlineData(PhotoOutput.Avif, 70, 58)]
    public void A_higher_quality_is_taken_when_only_that_fits(PhotoOutput output, int asked, int enough)
    {
        var rgba = new byte[64 * 64 * 4];
        for (var i = 0; i < 64 * 64; i++)
            (output == PhotoOutput.Jpeg ? (ReadOnlySpan<byte>)[122, 33, 160, (byte)Math.Clamp(127 + (i % 64 - 32) * 15, 0, 255)] : [128, 37, 90, 100]).CopyTo(rgba.AsSpan(i * 4));
        var picture = new PhotoPixels(rgba, 64, 64, PhotoPixelFormat.Rgba);
        var request = new PhotoRequest { Output = output, Quality = asked, MinQuality = asked / 2 };
        var most = Done(Photo.Process(picture, request with { Quality = enough })).Bytes.Length;
        Assert.True(Done(Photo.Process(picture, request with { Quality = asked / 2 })).Bytes.Length > most);
        Assert.InRange(Done(Photo.Process(picture, request with { MaxOutputBytes = most })).Bytes.Length, 1, most);
    }

    /// <summary>Real files are now and then a few bytes smaller at the next quality, so the lowest one is not always the smallest.</summary>
    [Fact]
    public void A_quality_just_above_the_lowest_may_be_the_one_that_fits()
    {
        var random = new Random(4);
        for (var round = 0; round < 3_000; round++)
        {
            var sizes = new int[101];
            for (var i = 1; i <= 100; i++) sizes[i] = 500 + i * random.Next(25, 35);
            var lowest = random.Next(1, 90);
            var (highest, small) = (random.Next(lowest + 4, 101), lowest + random.Next(1, 4));
            for (var i = lowest; i <= 100; i++) sizes[i] += sizes[lowest]; // every one takes more than the lowest,
            var most = sizes[small] = sizes[lowest] - random.Next(1, 33); // but for this one
            var tries = 0;
            byte[]? Save(int quality)
            {
                tries++;
                return new byte[sizes[quality]];
            }
            var (file, quality) = Engine.Fitting(Save, Codecs.JpegWriter.Percent, new() { Quality = highest, MinQuality = lowest, MaxOutputBytes = most });
            Assert.True(quality == small && file!.Length == most, $"round {round}: {quality} instead of {small}");
            Assert.InRange(tries, 1, 13);
            // Without one that fits it is still the lowest that is refused.
            (file, quality) = Engine.Fitting(Save, Codecs.JpegWriter.Percent, new() { Quality = highest, MinQuality = lowest, MaxOutputBytes = most - 1 });
            Assert.True(quality == lowest && file!.Length > most, $"round {round}: {quality} is refused instead of {lowest}");
        }
    }

    /// <summary>In a file that is not tiny a higher quality never takes less, and every try may take seconds.</summary>
    [Fact]
    public void A_large_file_that_does_not_fit_is_not_tried_over_and_over()
    {
        var random = new Random(5);
        for (var round = 0; round < 1_000; round++)
        {
            var sizes = new int[101];
            sizes[0] = random.Next(9_000, 30_000);
            for (var i = 1; i <= 100; i++) sizes[i] = (int)(sizes[i - 1] * (1 + random.Next(10, 40) / 1000d));
            var (tries, lowest) = (0, random.Next(1, 50));
            var (file, quality) = Engine.Fitting(q => { tries++; return new byte[sizes[q]]; }, Codecs.JpegWriter.Percent, new() { Quality = 2 * lowest, MinQuality = lowest, MaxOutputBytes = sizes[lowest] - random.Next(1, 33) });
            Assert.Equal((lowest, sizes[lowest]), (quality, file!.Length));
            Assert.InRange(tries, 1, 9);
        }
    }

    [Theory, InlineData(PhotoOutput.Png), InlineData(PhotoOutput.WebPLossless)]
    public void A_lossless_result_fits_or_not(PhotoOutput output)
    {
        var file = Samples.File(PhotoFormat.Png);
        var free = Done(Photo.Process(file, new() { Output = output }));
        Assert.Null(free.Quality);
        Assert.Equal(free.Bytes, Done(Photo.Process(file, new() { Output = output, MaxOutputBytes = free.Bytes.Length })).Bytes);
        Assert.Equal(PhotoRejection.OutputTooLarge, Rejected(Photo.Process(file, new() { Output = output, MaxOutputBytes = free.Bytes.Length - 1 })));
    }

    [Theory]
    [InlineData(120, 60, 50, 50, 0, 12, 50, 25)] // wide: above and below
    [InlineData(60, 120, 50, 51, 12, 0, 26, 51)] // tall: at the sides, and a pixel that cannot be halved goes to the right
    [InlineData(20, 10, 50, 40, 15, 15, 20, 10)] // small: all around, not enlarged
    public void Pad_puts_the_whole_photo_in_the_middle_of_a_frame(int width, int height, int frameWidth, int frameHeight, int left, int top, int across, int down)
    {
        using var red = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        red.Erase(new SKColor(200, 0, 0));
        var file = Samples.Encode(red, SKEncodedImageFormat.Png);
        var request = Same with { Width = frameWidth, Height = frameHeight, Fit = PhotoFit.Pad };
        foreach (var (output, background, around) in new (PhotoOutput, PhotoColor?, SKColor)[]
        {
            (PhotoOutput.Png, null, SKColor.Empty), (PhotoOutput.Png, new(0, 0, 200), new(0, 0, 200)), (PhotoOutput.WebP, null, SKColor.Empty),
            (PhotoOutput.WebPLossless, PhotoColor.White, SKColors.White), (PhotoOutput.Jpeg, null, SKColors.White), (PhotoOutput.Jpeg, new(0, 0, 200), new(0, 0, 200)),
        })
        {
            var done = Done(Photo.Process(file, request with { Output = output, Background = background, Quality = 95 }));
            Assert.Equal((frameWidth, frameHeight), (done.Width, done.Height));
            using var seen = SKBitmap.Decode(done.Bytes);
            Assert.Equal((frameWidth, frameHeight), (seen.Width, seen.Height));
            var exact = output is PhotoOutput.Png or PhotoOutput.WebPLossless;
            for (var y = 0; y < frameHeight; y++)
                for (var x = 0; x < frameWidth; x++)
                {
                    var inside = x >= left && x < left + across && y >= top && y < top + down;
                    if (exact) Assert.Equal(inside ? new SKColor(200, 0, 0) : around, seen.GetPixel(x, y));
                    else if (output == PhotoOutput.WebP) Assert.Equal(inside ? 255 : 0, seen.GetPixel(x, y).Alpha);
                }
            if (output == PhotoOutput.Jpeg) AssertNear(around, seen.GetPixel(0, 0));
        }
        // The frame has to keep to the limits as the photo does.
        var limits = new PhotoLimits { MaxPixels = frameWidth * frameHeight, MaxSide = 200 };
        if (width * height <= limits.MaxPixels) Done(Photo.Process(file, request, limits));
        foreach (var wide in new[] { request with { Width = frameWidth + 1 }, request with { Width = 201, Height = 1 }, request with { Width = int.MaxValue, Height = int.MaxValue } })
            Assert.Equal(width * height <= limits.MaxPixels ? PhotoRejection.OutputTooLarge : PhotoRejection.TooLarge, Rejected(Photo.Process(file, wide, limits)));
        // In its own shape the photo fills the frame, and then this is an ordinary resize.
        var own = Same with { Width = width / 2, Height = height / 2 };
        Assert.Equal(Done(Photo.Process(file, own)).Bytes, Done(Photo.Process(file, own with { Fit = PhotoFit.Pad })).Bytes);
    }

    [Fact]
    public void A_crop_of_a_jpeg_shrunk_while_decoding_keeps_its_place()
    {
        // A white square with a black border around it, and the crop is the square. The decoder rounds odd sizes up, which must not move the crop.
        foreach (var side in new[] { 97, 131, 201, 330 })
            foreach (var border in new[] { 8, 14, 17, 24 })
            {
                using var bitmap = new SKBitmap(new SKImageInfo(side, side, SKColorType.Rgba8888, SKAlphaType.Opaque));
                bitmap.Erase(SKColors.Black);
                var inside = side - 2 * border;
                using (var canvas = new SKCanvas(bitmap)) canvas.DrawRect(border, border, inside, inside, new SKPaint { Color = SKColors.White, IsAntialias = false });
                var file = Samples.Encode(bitmap, SKEncodedImageFormat.Jpeg, 100);
                foreach (var target in new[] { 1, 2, 3, 4, 7, 12, 20, 40 })
                {
                    var small = Codecs.Png.Decode(Done(Photo.Process(file, new() { Crop = new(border, border, inside, inside), Width = target, Output = PhotoOutput.Png })).Bytes)!;
                    // A block of 8×8 that holds both colours may still ripple a little when only half or a quarter of it is decoded.
                    Assert.True(small.Rgba.Min() >= 245, $"{side} pixels, border {border}, shrunk to {target}: {small.Rgba.Min()}");
                }
            }
    }

    [Theory, InlineData(1), InlineData(8), InlineData(16), InlineData(32), InlineData(33)]
    public void A_linear_jpeg_is_converted_before_it_is_shrunk(int width)
    {
        // Black and white lines again, but in a format whose decoder can shrink too. Mixed as light they would give 188.
        using var linear = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Srgb);
        using var bitmap = new SKBitmap(new SKImageInfo(128, 96, SKColorType.Rgba8888, SKAlphaType.Opaque, linear));
        for (var i = 0; i < 128 * 96; i++) MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan())[i] = (i & 1) == 0 ? 0xFFFFFFFF : 0xFF000000;
        var small = Codecs.Png.Decode(Done(Photo.Process(Samples.Encode(bitmap, SKEncodedImageFormat.Jpeg, 100), new() { Width = width, Output = PhotoOutput.Png })).Bytes)!;
        Assert.InRange(small.Rgba[(small.Height / 2 * small.Width + small.Width / 2) * 4], 126, 130);
    }

    [Fact]
    public void Shrinking_mixes_colours_as_srgb_whatever_the_file_says()
    {
        // Black and white lines. With gamma 1 stored, mixing before the conversion would give 188 instead of 128.
        var lines = new byte[64 * 64 * 4];
        for (var i = 0; i < 64 * 64; i++) lines.AsSpan(i * 4, 4).Fill((i & 1) == 0 ? (byte)255 : (byte)0);
        for (var i = 3; i < lines.Length; i += 4) lines[i] = 255;
        var file = Codecs.Png.Encode(new(64, 64, lines));
        byte[] linear = [.. file.AsSpan(0, 33), 0, 0, 0, 4, .. "gAMA"u8, 0, 1, 0x86, 0xA0, 0, 0, 0, 0, .. file.AsSpan(33)];
        PngTests.FixChecksums(linear);
        var request = new PhotoRequest { Width = 32, Output = PhotoOutput.Png };
        Assert.Equal(Codecs.Png.Decode(Done(Photo.Process(file, request)).Bytes)!.Rgba, Codecs.Png.Decode(Done(Photo.Process(linear, request)).Bytes)!.Rgba);
    }

    [Fact]
    public void Animation_gives_its_first_frame()
    {
        var one = Samples.Gif();
        // The same 1×1 frame twice, the second one in the other colour of the palette.
        byte[] second = one[19..^1];
        Assert.Equal(0x44, second[20]);
        second[20] = 0x4C;
        byte[] animated = [.. one[..^1], .. second, 0x3B];
        var done = Done(Photo.Process(animated, Same));
        Assert.Equal(Done(Photo.Process(one, Same)).Bytes, done.Bytes);
    }

    private static PhotoResult.Done Done(PhotoResult result) => Assert.IsType<PhotoResult.Done>(result);

    private static PhotoRejection Rejected(PhotoResult result) => Assert.IsType<PhotoResult.Rejected>(result).Reason;

    private static void AssertQuarters(PhotoResult.Done photo, SKColor[] expected)
    {
        using var bitmap = SKBitmap.Decode(photo.Bytes);
        var (left, right, top, bottom) = (photo.Width / 4, photo.Width * 3 / 4, photo.Height / 4, photo.Height * 3 / 4);
        AssertNear(expected[0], bitmap.GetPixel(left, top));
        AssertNear(expected[1], bitmap.GetPixel(right, top));
        AssertNear(expected[2], bitmap.GetPixel(left, bottom));
        AssertNear(expected[3], bitmap.GetPixel(right, bottom));
    }

    private static void AssertClose((int Red, int Green, int Blue) expected, SKColor actual) =>
        Assert.True(Math.Abs(expected.Red - actual.Red) <= 2 && Math.Abs(expected.Green - actual.Green) <= 2 && Math.Abs(expected.Blue - actual.Blue) <= 2,
            $"expected {expected}, got {actual}");

    private static void AssertNear(SKColor expected, SKColor actual) =>
        Assert.True(Math.Abs(expected.Red - actual.Red) <= 12 && Math.Abs(expected.Green - actual.Green) <= 12 && Math.Abs(expected.Blue - actual.Blue) <= 12,
            $"expected {expected}, got {actual}");
}
