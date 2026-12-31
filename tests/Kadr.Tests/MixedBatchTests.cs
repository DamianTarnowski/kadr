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
        foreach (var file in AvifTests.Samples.Append(Samples.File(PhotoFormat.Png)).Append(Samples.File(PhotoFormat.Bmp)).Append(Samples.Gif(40, 30)).Append(Samples.WebP(60, 40, 90, 75)).Append(Samples.WebP(60, 40, 90, null)))
            // The last ordinary result is once small, so that the photo is kept for the scans, and once has all its pixels.
            foreach (var requests in new PhotoRequest[][] { [Scan, marked, whole, small], [small, marked, Scan] })
            {
                var together = Photo.ProcessMany(file, requests, cancellationToken: ct);
                for (var i = 0; i < requests.Length; i++)
                {
                    var (alone, got) = (Done(Photo.Process(file, requests[i], cancellationToken: ct)), Done(together[i]));
                    Assert.Equal(alone.Page, got.Page);
                    Assert.Equal(alone.Bytes, got.Bytes);
                }
            }
    }

    [Fact]
    public void The_photo_is_decoded_once()
    {
        using var rough = Samples.Rough(1500, 1000);
        var file = Samples.Encode(rough, SKEncodedImageFormat.Png);
        var small = new PhotoRequest { Width = 100 };
        _ = Photo.ProcessMany(file, [small, Scan]);
        var (first, second) = (Taken(() => Photo.Process(file, small)), Taken(() => Photo.Process(file, Scan)));
        Assert.InRange(Taken(() => Photo.ProcessMany(file, [small, Scan])), 0, first + second - 1500 * 1000 * 4 + 200_000);

        static long Taken(Action work)
        {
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
