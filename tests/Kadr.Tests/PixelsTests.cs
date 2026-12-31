using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Pictures that come as pixels, and what every result tells about itself.</summary>
public sealed class PixelsTests
{
    [Theory, InlineData(0), InlineData(7)]
    public void Pixels_in_any_order_are_the_same_picture(int gap)
    {
        const int Width = 61, Height = 47;
        foreach (var format in Enum.GetValues<PhotoPixelFormat>())
        {
            var (size, clear) = (format switch { PhotoPixelFormat.Gray => 1, PhotoPixelFormat.Rgb or PhotoPixelFormat.Bgr => 3, _ => 4 }, format is PhotoPixelFormat.Rgba or PhotoPixelFormat.Bgra);
            var stride = Width * size + gap;
            var bytes = new byte[stride * Height - gap]; // the last row needs no gap
            using var bitmap = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            for (var y = 0; y < Height; y++)
                for (var x = 0; x < Width; x++)
                {
                    var c = new SKColor((byte)(x * 4), (byte)(y * 5), (byte)(x * y), clear ? (byte)(100 + x) : (byte)255);
                    if (format == PhotoPixelFormat.Gray) c = new(c.Red, c.Red, c.Red);
                    bitmap.SetPixel(x, y, c);
                    ReadOnlySpan<byte> pixel = format switch
                    {
                        PhotoPixelFormat.Rgba => [c.Red, c.Green, c.Blue, c.Alpha],
                        PhotoPixelFormat.Bgra => [c.Blue, c.Green, c.Red, c.Alpha],
                        PhotoPixelFormat.Bgrx => [c.Blue, c.Green, c.Red, 0],
                        PhotoPixelFormat.Rgb => [c.Red, c.Green, c.Blue],
                        PhotoPixelFormat.Bgr => [c.Blue, c.Green, c.Red],
                        _ => [c.Red],
                    };
                    pixel.CopyTo(bytes.AsSpan(y * stride + x * size));
                }
            var before = (byte[])bytes.Clone();
            using var data = bitmap.PeekPixels().Encode(new SKPngEncoderOptions());
            PhotoRequest[] requests = [new() { Width = 30, Output = PhotoOutput.Png }, new() { Output = PhotoOutput.Png }, new() { Output = PhotoOutput.Jpeg }, new() { Width = 40, Document = new() }];
            var expected = Photo.ProcessMany(data!.ToArray(), requests);
            var results = Photo.ProcessMany(new PhotoPixels(bytes, Width, Height, format, gap == 0 ? 0 : stride), requests);
            for (var i = 0; i < requests.Length; i++)
            {
                Assert.Equal(Done(expected[i]).Bytes, Done(results[i]).Bytes);
                Assert.Equal(new(PhotoFormat.Pixels, Width, Height), Done(results[i]).Source);
            }
            Assert.Equal(Done(expected[1]).Bytes, Done(Photo.Process(new PhotoPixels(bytes, Width, Height, format, stride), requests[1])).Bytes);
            Assert.Equal(before, bytes);
        }
    }

    [Fact]
    public void Wrong_pixels_are_a_mistake_of_the_program_and_too_many_a_result()
    {
        var bytes = new byte[300];
        Assert.ThrowsAny<ArgumentException>(() => { _ = new PhotoPixels(bytes, 10, 8, PhotoPixelFormat.Bgra); });
        Assert.ThrowsAny<ArgumentException>(() => { _ = new PhotoPixels(bytes, 0, 8, PhotoPixelFormat.Bgra); });
        Assert.ThrowsAny<ArgumentException>(() => { _ = new PhotoPixels(bytes, int.MaxValue, int.MaxValue, PhotoPixelFormat.Bgra); });
        Assert.ThrowsAny<ArgumentException>(() => { _ = new PhotoPixels(bytes, 10, 4, PhotoPixelFormat.Bgra, 39); });
        Assert.ThrowsAny<ArgumentException>(() => { _ = new PhotoPixels(bytes, 10, 4, (PhotoPixelFormat)99); });
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(default(PhotoPixels), new()));
        var no = Rejected(Photo.Process(new PhotoPixels(bytes, 10, 7, PhotoPixelFormat.Bgra), new(), new() { MaxPixels = 69 }));
        Assert.Equal((PhotoRejection.TooLarge, new PhotoHeader(PhotoFormat.Pixels, 10, 7)), (no.Reason, no.Source));
        // Pixels have one page, as most files do.
        var both = Photo.ProcessMany(new PhotoPixels(bytes, 10, 7, PhotoPixelFormat.Bgra), [new(), new() { PageIndex = 1 }]);
        Assert.Equal(PhotoRejection.NoSuchPage, Rejected(both[1]).Reason);
        Assert.Equal(10, Done(both[0]).Width);
    }

    [Fact]
    public async Task A_refusal_tells_how_large_the_photo_was()
    {
        var file = Samples.File(PhotoFormat.Jpeg);
        var size = new PhotoHeader(PhotoFormat.Jpeg, 64, 48);
        Assert.Equal(size, Rejected(Photo.Process(file, new(), new() { MaxSide = 50 })).Source);
        Assert.Equal(size, Rejected(await Photo.ProcessAsync(new MemoryStream(file), new(), new() { MaxSide = 50 }, TestContext.Current.CancellationToken)).Source);
        Assert.Equal(size, Rejected(Photo.Process(file.AsSpan(0, file.Length / 2), new())).Source);
        Assert.All(Photo.ProcessMany(file, [new() { Crop = new(0, 0, 65, 48) }, new() { Crop = new(0, 0, 65, 48), Document = new() }, new() { MaxOutputBytes = 1 }]), no => Assert.Equal(size, Rejected(no).Source));
        Assert.Null(Rejected(Photo.Process("text"u8, new())).Source);
        Assert.Null(Rejected(Photo.Process([], new())).Source);
    }

    [Fact]
    public void The_average_colour_is_that_of_the_result()
    {
        using var quarters = Samples.Quarters(600, 400);
        var file = Samples.Encode(quarters, SKEncodedImageFormat.Png);
        var all = new[] { Samples.TopLeft, Samples.TopRight, Samples.BottomLeft, Samples.BottomRight };
        var expected = new PhotoColor((byte)Math.Round(all.Average(c => c.Red)), (byte)Math.Round(all.Average(c => c.Green)), (byte)Math.Round(all.Average(c => c.Blue)));
        foreach (var output in Enum.GetValues<PhotoOutput>())
            foreach (var width in new[] { 600, 40 }) Near(expected, Done(Photo.Process(file, new() { Width = width, Output = output })).AverageColor);
        var corner = Done(Photo.Process(file, new() { Crop = new(0, 0, 200, 100) })).AverageColor;
        Assert.Equal((Samples.TopLeft.Red, Samples.TopLeft.Green, Samples.TopLeft.Blue), (corner.Red, corner.Green, corner.Blue));
        Assert.Equal($"#{Samples.TopLeft.Red:x2}{Samples.TopLeft.Green:x2}{Samples.TopLeft.Blue:x2}", corner.ToString());

        // A JPEG goes through row by row when it is alone, and in memory with others.
        using var rough = Samples.Rough(900, 700);
        var jpeg = Samples.Encode(rough, SKEncodedImageFormat.Jpeg);
        foreach (var output in new[] { PhotoOutput.Jpeg, PhotoOutput.WebP })
        {
            var request = new PhotoRequest { Output = output };
            Assert.Equal(Done(Photo.ProcessMany(jpeg, [request, new() { Width = 10 }])[0]).AverageColor, Done(Photo.Process(jpeg, request)).AverageColor);
        }

        // What cannot be seen does not count.
        using var half = new SKBitmap(new SKImageInfo(20, 20, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        half.Erase(SKColors.Transparent);
        Assert.Equal(PhotoColor.White, Done(Photo.Process(Samples.Encode(half, SKEncodedImageFormat.Png), new())).AverageColor);
        for (var x = 0; x < 5; x++) half.SetPixel(x, 9, new(10, 20, 30));
        Assert.Equal(new(10, 20, 30), Done(Photo.Process(Samples.Encode(half, SKEncodedImageFormat.Png), new() { Output = PhotoOutput.Png })).AverageColor);

        static void Near(PhotoColor a, PhotoColor b) => Assert.True(Math.Abs(a.Red - b.Red) <= 1 && Math.Abs(a.Green - b.Green) <= 1 && Math.Abs(a.Blue - b.Blue) <= 1, $"{a} and {b}");
    }

    [Fact]
    public void An_ordinary_result_and_a_document_do_not_disturb_each_other()
    {
        var bytes = new byte[160 * 120 * 4];
        new Random(239).NextBytes(bytes);
        byte[] before = [.. bytes];
        var pixels = new PhotoPixels(bytes, 160, 120, PhotoPixelFormat.Rgba);
        PhotoRequest whole = new() { Output = PhotoOutput.Png, Background = new(0, 0, 255) }, scan = new() { Output = PhotoOutput.Png, Document = new() { Straighten = false, EvenLight = false, Sharpen = false } };
        foreach (var requests in new[] { new[] { whole, scan }, [scan, whole], [whole, scan, whole with { Width = 40 }] })
        {
            var results = Photo.ProcessMany(pixels, requests, cancellationToken: TestContext.Current.CancellationToken);
            for (var i = 0; i < requests.Length; i++) Assert.Equal(Done(Photo.Process(pixels, requests[i], cancellationToken: TestContext.Current.CancellationToken)).Bytes, Done(results[i]).Bytes);
        }
        Assert.Equal(before, bytes);
    }

    [Fact]
    public void There_is_one_page()
    {
        var pixels = new PhotoPixels(new byte[8 * 8 * 4], 8, 8, PhotoPixelFormat.Rgba);
        var results = Photo.ProcessMany(pixels, [new() { PageIndex = 1, Document = new() }, new() { Width = 4 }, new() { PageIndex = 7 }]);
        Assert.Equal((PhotoRejection.NoSuchPage, 4, PhotoRejection.NoSuchPage), (Rejected(results[0]).Reason, Done(results[1]).Width, Rejected(results[2]).Reason));
    }

    [Fact]
    public void The_pixels_are_copied_once_and_only_when_they_are_needed()
    {
        var pixels = new PhotoPixels(new byte[1024 * 1024 * 4], 1024, 1024, PhotoPixelFormat.Rgba);
        var request = new PhotoRequest { Width = 32 };
        Photo.Process(pixels, request);
        Photo.ProcessMany(pixels, []);

        // Keep the test runner and assertions outside the allocation measurements.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var empty = Photo.ProcessMany(pixels, []);
        var emptyBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        var thumbnail = Photo.Process(pixels, request);
        var thumbnailBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Empty(empty);
        Assert.InRange(emptyBytes, 0, 10_000);
        Assert.Equal(32, Done(thumbnail).Width);
        Assert.InRange(thumbnailBytes, 0, 1024 * 1024 * 6);
    }

    [Fact]
    public void Missing_pages_do_not_allocate_a_picture_or_change_the_result_order()
    {
        var pixels = new PhotoPixels(new byte[1024 * 1024], 1024, 1024, PhotoPixelFormat.Gray);
        var missing = new PhotoRequest { PageIndex = 5 };
        Photo.Process(pixels, missing);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var rejected = Photo.Process(pixels, missing);
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(PhotoRejection.NoSuchPage, Assert.IsType<PhotoResult.Rejected>(rejected).Reason);
        Assert.InRange(used, 0, 100_000);
        var items = Photo.ProcessMany(pixels, [missing, new() { Width = 12 }, missing]);
        Assert.Equal(PhotoRejection.NoSuchPage, Assert.IsType<PhotoResult.Rejected>(items[0]).Reason);
        Assert.Equal(12, Done(items[1]).Width);
        Assert.Equal(PhotoFormat.Pixels, Assert.IsType<PhotoResult.Rejected>(items[2]).Source?.Format);
    }

    private static PhotoResult.Done Done(PhotoResult result) => result as PhotoResult.Done ?? throw new Xunit.Sdk.XunitException(result.ToString()!);

    private static PhotoResult.Rejected Rejected(PhotoResult result) => Assert.IsType<PhotoResult.Rejected>(result);
}
