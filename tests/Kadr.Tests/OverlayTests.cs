using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

public sealed class OverlayTests
{
    private static readonly SKColor Ink = new(20, 60, 200);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, 0, 0.1, 40, 40)]
    [InlineData(1, 1, 0.1, 460, 310)]
    [InlineData(0.5, 0.5, 0.1, 250, 175)]
    [InlineData(1, 0, 0, 500, 0)]
    [InlineData(0.5, 1, 0.5, 250, 175)] // nothing is left between such margins but the middle
    public void It_lies_where_it_was_put(double x, double y, double margin, int left, int top)
    {
        // A logo of 400×200 on a photo of 600×400: a quarter of the shorter side is 100×50.
        var overlay = new PhotoOverlay(Logo(400, 200, Ink)) { Place = new(x, y), Margin = margin };
        var (done, picture) = Made(Photo(600, 400), new() { Overlay = overlay, Output = PhotoOutput.Png });
        Assert.Equal((600, 400), (done.Width, done.Height));
        for (var row = 0; row < 400; row++)
            for (var column = 0; column < 600; column++)
            {
                var inside = column >= left && column < left + 100 && row >= top && row < top + 50;
                Assert.Equal(inside ? Ink : SKColors.White, picture.GetPixel(column, row));
            }
        picture.Dispose();
    }

    [Theory, InlineData(1), InlineData(0.6), InlineData(0.05)]
    public void It_mixes_with_the_photo_as_skia_does(double opacity)
    {
        // Soft edges on a photo that is itself half transparent in places. The size stays, so that only the mixing is compared.
        var photo = Samples.WebP(120, 90, 0, null);
        var logo = Samples.WebP(40, 30, 10, null);
        var request = new PhotoRequest { Output = PhotoOutput.Png, Overlay = new(logo) { Size = 1, Place = new(0.5, 0.5), Margin = 0, Opacity = opacity } };
        using var expected = new SKBitmap(new SKImageInfo(120, 90, SKColorType.RgbaF32, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(expected))
        using (var below = Exact(photo, 120, 90))
        using (var above = Exact(logo, 40, 30))
        using (var paint = new SKPaint { ColorF = new(1, 1, 1, (float)opacity) })
        {
            canvas.Clear();
            canvas.DrawBitmap(below, 0, 0, SKSamplingOptions.Default);
            canvas.DrawBitmap(above, 40, 30, SKSamplingOptions.Default, paint);
        }
        var (_, picture) = Made(photo, request);
        for (var y = 0; y < 90; y++)
            for (var x = 0; x < 120; x++)
            {
                var (own, theirs) = (picture.GetPixel(x, y), expected.GetPixel(x, y));
                Assert.InRange(own.Alpha - theirs.Alpha, -1, 1);
                if (own.Alpha < 40) continue; // what is nearly transparent has hardly any colour left to compare
                foreach (var (a, b) in new[] { (own.Red, theirs.Red), (own.Green, theirs.Green), (own.Blue, theirs.Blue) }) Assert.InRange(a - b, -2, 2);
            }
        picture.Dispose();
    }

    [Theory, InlineData(PhotoOutput.Jpeg), InlineData(PhotoOutput.WebP)]
    public void Row_by_row_and_all_at_once_give_the_same_file(PhotoOutput output)
    {
        // A limit that everything fits in changes the way through the library and nothing else.
        using var rough = Samples.Rough(500, 700);
        var file = Samples.Encode(rough, SKEncodedImageFormat.Jpeg, 90);
        var overlay = new PhotoOverlay(Samples.WebP(90, 60, 0, null)) { Opacity = 0.7, Place = new(0.2, 0.9) };
        foreach (var orientation in new ushort[] { 1, 3, 6 })
        {
            var turned = Samples.WithExif(file, orientation);
            var request = new PhotoRequest { Width = 300, Output = output, Overlay = overlay };
            var rows = Done(turned, request).Bytes;
            Assert.Equal(Done(turned, request with { MaxOutputBytes = 10_000_000 }).Bytes, rows);
            Assert.NotEqual(Done(turned, request with { Overlay = null }).Bytes, rows);
            var several = Kadr.Photo.ProcessMany(turned, [request, request with { Width = 100 }], cancellationToken: Token);
            Assert.Equal(300, Assert.IsType<PhotoResult.Done>(several[0]).Width);
        }
    }

    [Fact]
    public void Its_size_goes_with_the_shorter_side_and_it_is_never_enlarged()
    {
        var overlay = new PhotoOverlay(Logo(200, 50, Ink)) { Size = 0.5, Place = new(0, 0), Margin = 0 };
        Assert.Equal((100, 25), Seen(new() { Width = 300, Height = 200, Fit = PhotoFit.Cover, Overlay = overlay }));
        Assert.Equal((100, 25), Seen(new() { Width = 200, Height = 300, Fit = PhotoFit.Cover, Overlay = overlay }));
        Assert.Equal((200, 50), Seen(new() { Overlay = overlay }));
        Assert.Equal((5, 1), Seen(new() { Width = 15, Height = 10, Fit = PhotoFit.Cover, Overlay = overlay }));

        static (int, int) Seen(PhotoRequest request)
        {
            var (_, picture) = Made(Photo(1500, 1000), request with { Output = PhotoOutput.Png });
            using var _2 = picture;
            return (Enumerable.Range(0, picture.Width).Count(x => picture.GetPixel(x, 0) != SKColors.White), Enumerable.Range(0, picture.Height).Count(y => picture.GetPixel(0, y) != SKColors.White));
        }
    }

    [Theory, InlineData(PhotoFit.Pad), InlineData(PhotoFit.Smart), InlineData(PhotoFit.Cover)]
    public void It_lies_on_the_finished_result(PhotoFit fit)
    {
        var overlay = new PhotoOverlay(Logo(200, 200, Ink)) { Margin = 0 };
        var (done, picture) = Made(Photo(900, 300), new() { Width = 200, Height = 200, Fit = fit, Overlay = overlay, Output = PhotoOutput.Png });
        using var _ = picture;
        Assert.Equal((200, 200), (done.Width, done.Height));
        Assert.Equal((Ink, Ink), (picture.GetPixel(150, 150), picture.GetPixel(199, 199)));
        Assert.NotEqual(Ink, picture.GetPixel(149, 199));
    }

    [Fact]
    public void It_is_turned_upright_and_its_transparent_parts_do_not_show()
    {
        using var quarters = Samples.Quarters(80, 40);
        var overlay = new PhotoOverlay(Samples.WithExif(Samples.Encode(quarters, SKEncodedImageFormat.Jpeg), 6)) { Size = 1, Margin = 0, Place = new(0, 0) };
        var (_, picture) = Made(Photo(300, 300), new() { Overlay = overlay, Output = PhotoOutput.Png });
        using var one = picture;
        Assert.NotEqual(SKColors.White, picture.GetPixel(39, 79));
        Assert.Equal(SKColors.White, picture.GetPixel(41, 10));

        var nothing = new PhotoOverlay(Logo(40, 40, SKColors.Red.WithAlpha(0)));
        Assert.Equal(Done(Photo(300, 300), new()).Bytes, Done(Photo(300, 300), new() { Overlay = nothing }).Bytes);
    }

    [Fact]
    public void Overlays_that_make_no_sense_throw()
    {
        var file = Photo(20, 20);
        Assert.Throws<ArgumentException>(() => new PhotoOverlay([1, 2, 3]));
        Assert.Throws<ArgumentException>(() => new PhotoOverlay(file.AsSpan(0, file.Length / 2)));
        foreach (var overlay in new PhotoOverlay[]
        {
            new(file) { Size = 0 }, new(file) { Size = 1.1 }, new(file) { Size = double.NaN }, new(file) { Margin = -0.1 }, new(file) { Margin = 0.6 }, new(file) { Margin = double.NaN },
            new(file) { Opacity = 0 }, new(file) { Opacity = 1.5 }, new(file) { Opacity = double.NaN }, new(file) { Place = new(1.1, 0) }, new(file) { Place = new(0, double.NaN) },
        })
            Assert.Throws<ArgumentOutOfRangeException>(() => Kadr.Photo.Process(file, new() { Overlay = overlay }, cancellationToken: Token));
    }

    private static PhotoResult.Done Done(byte[] file, PhotoRequest request) => Assert.IsType<PhotoResult.Done>(Kadr.Photo.Process(file, request, cancellationToken: Token));

    private static (PhotoResult.Done, SKBitmap) Made(byte[] file, PhotoRequest request)
    {
        var done = Done(file, request);
        return (done, Exact(done.Bytes, done.Width, done.Height));
    }

    private static SKBitmap Exact(byte[] file, int width, int height) => SKBitmap.Decode(file, new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));

    private static byte[] Photo(int width, int height) => Logo(width, height, SKColors.White);

    private static byte[] Logo(int width, int height, SKColor colour)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(colour);
        return Samples.Encode(bitmap, SKEncodedImageFormat.Png);
    }
}
