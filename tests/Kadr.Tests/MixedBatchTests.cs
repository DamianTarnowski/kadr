using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>A thumbnail and a scan of the same photo in one call.</summary>
public sealed class MixedBatchTests
{
    private static readonly PhotoRequest Scan = new() { Width = 70, Output = PhotoOutput.Png, Document = new() };

    [Fact]
    public void Each_result_is_the_same_as_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var logo = new PhotoOverlay(Samples.File(PhotoFormat.Png));
        PhotoRequest marked = new() { Output = PhotoOutput.Png, Overlay = logo }, small = new() { Width = 12, Height = 12, Output = PhotoOutput.Png }, whole = Scan with { Document = new() { Straighten = false } };
        PhotoRequest kept = new() { Output = PhotoOutput.Auto, KeepEncoded = true }, moving = new() { Width = 20, KeepAnimation = true }, next = new() { Width = 30, PageIndex = 1 };
        var limits = PhotoLimits.Default.Accepting(PhotoFormats.Tiff);
        // No JPEG: the size at which it is decoded depends on the largest result, so its small ones differ by a level here and there.
        byte[][] files = [.. AvifTests.Samples, .. HighRangeTests.Photos(), .. TiffTests.Samples, Samples.File(PhotoFormat.Png), Samples.File(PhotoFormat.Bmp), Samples.Gif(40, 30),
            Samples.WebP(60, 40, 90, 75), Samples.WebP(60, 40, 90, null), MotionTests.Gif(3, 40, 30, 5), MotionTests.WebPOf(4, 40, 30, 4)];
        var (moved, turnedOver) = (0, 0);
        foreach (var file in files)
            // The last ordinary result is once small, so that the photo is kept for the scans, and once has all its pixels.
            foreach (var requests in new PhotoRequest[][] { [Scan, marked, whole, small], [small, marked, Scan], [moving, Scan, next, kept, Scan with { PageIndex = 1 }, small] })
            {
                var together = Photo.ProcessMany(file, requests, limits, ct);
                for (var i = 0; i < requests.Length; i++)
                {
                    var alone = Photo.Process(file, requests[i], limits, ct);
                    if (alone is PhotoResult.Rejected no)
                    {
                        Assert.Equal((PhotoRejection.NoSuchPage, 1), (no.Reason, requests[i].PageIndex)); // all else can be read
                        Assert.Equal(no.Message, Rejected(together[i]).Message);
                        continue;
                    }
                    var (one, got) = (Done(alone), Done(together[i]));
                    Assert.Equal((one.Sheet, one.Source, one.AverageColor, one.Frames), (got.Sheet, got.Source, got.AverageColor, got.Frames));
                    Assert.True(one.Bytes.AsSpan().SequenceEqual(got.Bytes), $"file {Array.IndexOf(files, file)}, {got.Source}: {requests[i]}");
                    if (got.Frames > 1) moved++;
                    if (requests[i].PageIndex == 1) turnedOver++;
                }
            }
        Assert.Equal(2, moved);
        Assert.True(turnedOver >= 2);
    }

    [Fact]
    public void The_photo_is_decoded_once()
    {
        using var rough = Samples.Rough(1500, 1000);
        var file = Samples.Encode(rough, SKEncodedImageFormat.Png);
        // Measure the shared decode of a PNG. A PNG output could rent its compression buffers
        // in one run and have to allocate them in the next, independently of the decoder.
        var small = new PhotoRequest { Width = 100, Output = PhotoOutput.WebP };
        var scan = Scan with { Output = PhotoOutput.Jpeg };
        var first = Taken(() => Done(Photo.Process(file, small)));
        var second = Taken(() => Done(Photo.Process(file, scan)));
        var together = Taken(() =>
        {
            var results = Photo.ProcessMany(file, [small, scan]);
            Done(results[0]);
            Done(results[1]);
        });
        Assert.InRange(together, 0, first + second - 1500 * 1000 * 4 + 200_000);

        static long Taken(Action work)
        {
            work(); // Warm each path before taking its own reading.
            var before = GC.GetAllocatedBytesForCurrentThread();
            work();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Fact]
    public void A_crop_outside_the_photo_does_not_harm_the_scan()
    {
        var results = Photo.ProcessMany(AvifTests.Sample("turned"), [new() { Crop = new(0, 0, 333, 444) }, Scan]);
        Assert.Equal(PhotoRejection.CropOutside, Rejected(results[0]).Reason);
        Done(results[1]);
    }

    [Fact]
    public void A_photo_that_cannot_be_read_has_the_same_reason_everywhere()
    {
        var strange = AvifTests.Sample("plain");
        strange[strange.AsSpan().IndexOf("nclx"u8) + 9] = 10; // a matrix that is not read here
        var broken = Samples.File(PhotoFormat.Png);
        broken = broken[..(broken.Length / 2)];
        foreach (var (file, reason) in new[] { (strange, PhotoRejection.NotSupported), (broken, PhotoRejection.Damaged) })
        {
            var alone = Rejected(Photo.Process(file, new()));
            Assert.Equal(reason, alone.Reason);
            Assert.All(Photo.ProcessMany(file, [Scan, new(), Scan]), result => Assert.Equal((reason, alone.Message), (Rejected(result).Reason, Rejected(result).Message)));
        }
    }

    private static PhotoResult.Done Done(PhotoResult result) => result as PhotoResult.Done ?? throw new Xunit.Sdk.XunitException(result.ToString()!);

    private static PhotoResult.Rejected Rejected(PhotoResult result) => Assert.IsType<PhotoResult.Rejected>(result);
}
