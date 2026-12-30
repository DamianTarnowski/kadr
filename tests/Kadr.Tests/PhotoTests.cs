using System.Buffers.Binary;
using System.Text;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

public sealed class PhotoTests
{
    private static readonly PhotoRequest Same = new() { Output = PhotoOutput.Png };

    public static TheoryData<PhotoFormat> AllFormats => [.. Enum.GetValues<PhotoFormat>()];

    [Theory, MemberData(nameof(AllFormats))]
    public void Every_known_format_becomes_every_output(PhotoFormat format)
    {
        var file = Samples.File(format);
        Assert.True(PhotoHeader.TryRead(file, out var header));
        Assert.Equal(format, header.Format);
        foreach (var output in Enum.GetValues<PhotoOutput>())
        {
            var done = Done(Photo.Process(file, new() { Output = output }));
            Assert.Equal((header.Width, header.Height), (done.Width, done.Height));
            using var codec = SKCodec.Create(new MemoryStream(done.Bytes));
            Assert.Equal((done.ContentType, done.Width, done.Height), ("image/" + codec.EncodedFormat.ToString().ToLowerInvariant(), codec.Info.Width, codec.Info.Height));
        }
    }

    [Fact]
    public void Tiff_svg_and_text_never_reach_the_decoder()
    {
        foreach (var file in new[] { Samples.Tiff(), "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "BM to nie jest obrazek, tylko zwykly tekst"u8.ToArray(), new byte[64] })
            Assert.Equal(PhotoRejection.UnknownFormat, Rejected(Photo.Process(file, Same)));
        Assert.Equal(PhotoRejection.Empty, Rejected(Photo.Process([], Same)));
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
        Assert.Equal(PhotoRejection.FormatNotAllowed, Rejected(Photo.Process(photo, Same, new() { Formats = new HashSet<PhotoFormat> { PhotoFormat.Png } })));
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

    [Fact]
    public void Orientation_crop_and_resize_work_together()
    {
        // Stored 800×400 and turned right: seen as 400×800 with BottomLeft, TopLeft / BottomRight, TopRight.
        var file = Samples.WithExif(Samples.File(PhotoFormat.Jpeg, 800, 400), 6);
        var done = Done(Photo.Process(file, new() { Output = PhotoOutput.Png, Crop = new(0, 0, 400, 400), Width = 50, Height = 50 }));
        Assert.Equal((50, 50), (done.Width, done.Height));
        AssertQuarters(done, [Samples.BottomLeft, Samples.TopLeft, Samples.BottomLeft, Samples.TopLeft]);
        Assert.Equal(PhotoRejection.CropOutside, Rejected(Photo.Process(file, new() { Crop = new(0, 0, 401, 10) })));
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
    }

    [Theory, MemberData(nameof(AllFormats))]
    public void Files_cut_short_are_damaged(PhotoFormat format)
    {
        var file = Samples.File(format, 200, 150);
        Assert.Equal(PhotoRejection.Damaged, Rejected(Photo.Process(file.AsSpan(0, format == PhotoFormat.Gif ? file.Length - 8 : file.Length / 2), Same)));
    }

    [Theory, MemberData(nameof(AllFormats))]
    public void Broken_files_give_a_result_and_never_throw(PhotoFormat format)
    {
        var file = Samples.File(format);
        var random = new Random(20261230);
        var limits = new PhotoLimits { MaxPixels = 1_000_000 };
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
        using var endless = new MemoryStream(new byte[5_000_000]);
        Assert.Equal(PhotoRejection.TooManyBytes, Rejected(await Photo.ProcessAsync(endless, Same, new() { MaxBytes = 100_000 }, ct)));
        Assert.True(endless.Position < 300_000);
        using var good = new MemoryStream(Samples.File(PhotoFormat.WebP));
        Done(await Photo.ProcessAsync(good, Same, ct: ct));
    }

    [Fact]
    public void A_senseless_request_throws()
    {
        var file = Samples.File(PhotoFormat.Png);
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Width = 0 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Quality = 101 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Fit = PhotoFit.Cover, Width = 10 }));
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, new() { Crop = new(0, 0, 0, 5) }));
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

    private static void AssertNear(SKColor expected, SKColor actual) =>
        Assert.True(Math.Abs(expected.Red - actual.Red) <= 12 && Math.Abs(expected.Green - actual.Green) <= 12 && Math.Abs(expected.Blue - actual.Blue) <= 12,
            $"expected {expected}, got {actual}");
}
