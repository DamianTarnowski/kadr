using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Cutting off what matters least.</summary>
public sealed class SmartTests
{
    private static readonly PhotoRequest Smart = new() { Fit = PhotoFit.Smart, Output = PhotoOutput.Png };

    /// <summary>A person of flat shapes in a meadow under the sky, with the head at the given place.</summary>
    private static byte[] Meadow(int width, int height, float atX, float atY, float size)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { IsAntialias = true };
        var random = new Random(3);
        for (var y = 0; y < height; y++)
        {
            var far = y / (float)height;
            paint.Color = far < 0.5f ? new((byte)(120 + 160 * far), (byte)(170 + 100 * far), 235) : new((byte)(60 + 50 * far), (byte)(110 + 50 * far), 50);
            canvas.DrawRect(0, y, width, 1, paint);
        }
        for (var i = 0; i < width * height / 60; i++)
        {
            var y = random.Next(height / 2, height);
            paint.Color = new((byte)random.Next(50, 110), (byte)random.Next(110, 170), (byte)random.Next(30, 70));
            canvas.DrawRect(random.Next(width), y, 1, 3, paint);
        }
        paint.Color = new(170, 40, 50);
        canvas.DrawRoundRect(atX - size * 0.9f, atY + size * 0.6f, size * 1.8f, size * 2.6f, size * 0.4f, size * 0.4f, paint);
        paint.Color = new(40, 45, 80);
        canvas.DrawRect(atX - size * 0.7f, atY + size * 3, size * 0.6f, size * 2.4f, paint);
        canvas.DrawRect(atX + size * 0.1f, atY + size * 3, size * 0.6f, size * 2.4f, paint);
        paint.Color = new(70, 45, 30);
        canvas.DrawOval(atX, atY - size * 0.1f, size * 0.62f, size * 0.75f, paint);
        paint.Color = new(226, 178, 150);
        canvas.DrawOval(atX, atY + size * 0.08f, size * 0.5f, size * 0.62f, paint);
        paint.Color = new(40, 30, 30);
        canvas.DrawCircle(atX - size * 0.18f, atY, size * 0.06f, paint);
        canvas.DrawCircle(atX + size * 0.18f, atY, size * 0.06f, paint);
        return Samples.Encode(bitmap, SKEncodedImageFormat.Png);
    }

    [Theory, InlineData(0.12f), InlineData(0.3f), InlineData(0.7f), InlineData(0.88f)]
    public void A_person_at_the_side_stays(float at)
    {
        // Wide photos cut to a square and to a tall strip, and tall ones to a wide strip.
        var wide = Meadow(900, 500, 900 * at, 210, 42);
        foreach (var (width, height) in new[] { (250, 250), (140, 250) })
        {
            var left = Left(wide, width, height, across: true) / 450d;
            Assert.InRange(at, left + 0.03, left + width / 450d - 0.03);
        }
        var tall = Meadow(500, 900, 250, 900 * at * 0.75f + 60, 42);
        var top = Left(tall, 250, 160, across: false) / 450d;
        Assert.InRange((900 * at * 0.75 + 60) / 900, top, top + 160 / 450d);
    }

    [Fact]
    public void A_tiny_result_shows_the_same_place()
    {
        // The red of the shirt is nowhere else in the picture.
        foreach (var at in new[] { 0.15f, 0.8f })
            foreach (var (width, height) in new[] { (16, 16), (24, 40), (48, 48) })
            {
                var small = Pixels(Meadow(900, 500, 900 * at, 210, 42), Smart with { Width = width, Height = height });
                Assert.Equal((width, height), (small.Width, small.Height));
                Assert.Contains(small.Rgba.Chunk(4), pixel => pixel[0] > 140 && pixel[1] < 80);
            }
    }

    /// <summary>Where the result begins in the whole photo of the size that covers it. Its pixels are found there unchanged.</summary>
    private static int Left(byte[] file, int width, int height, bool across)
    {
        var part = Pixels(file, Smart with { Width = width, Height = height });
        Assert.Equal((width, height), (part.Width, part.Height));
        var whole = Pixels(file, Smart with { Fit = PhotoFit.Inside, Width = across ? null : width, Height = across ? height : null });
        for (var at = 0; at <= (across ? whole.Width - width : whole.Height - height); at++)
            if (Enumerable.Range(0, height).All(y => part.Rgba.AsSpan(y * width * 4, width * 4).SequenceEqual(whole.Rgba.AsSpan(((across ? y : y + at) * whole.Width + (across ? at : 0)) * 4, width * 4)))) return at;
        throw new InvalidOperationException("The result is no part of the photo.");
    }

    [Fact]
    public void The_size_is_that_of_cover_for_every_photo()
    {
        var random = new Random(41);
        for (var round = 0; round < 300; round++)
        {
            var orientation = random.Next(1, 9);
            var (width, height) = random.Next(8) == 0 ? (random.Next(1, 12), random.Next(200, 900)) : (random.Next(1, 160), random.Next(1, 160));
            var file = Samples.WithExif(round % 2 == 0 ? PhotoFormat.Jpeg : PhotoFormat.Png, Samples.BigEndianExif((ushort)orientation), width, height);
            if (orientation >= 5) (width, height) = (height, width);
            var (x, y) = (random.Next(width), random.Next(height));
            var request = Smart with { Width = random.Next(1, 130), Height = random.Next(1, 130), Crop = random.Next(3) == 0 ? new(x, y, random.Next(1, width - x + 1), random.Next(1, height - y + 1)) : null };
            var (smart, cover) = (Done(file, request), Done(file, request with { Fit = PhotoFit.Cover }));
            Assert.Equal((cover.Width, cover.Height), (smart.Width, smart.Height));
        }
        // Of a very long photo a shorter copy is looked at.
        foreach (var (width, height) in new[] { (16_000, 30), (30, 16_000) })
        {
            using var bitmap = new SKBitmap(width, height);
            bitmap.Erase(SKColors.Teal);
            var strip = Done(Samples.Encode(bitmap, SKEncodedImageFormat.Png), Smart with { Width = 30, Height = 30 });
            Assert.Equal((30, 30), (strip.Width, strip.Height));
        }
    }

    [Fact]
    public void Nothing_to_cut_off_makes_it_the_same_as_cover()
    {
        var file = Meadow(300, 200, 60, 80, 15);
        foreach (var output in Enum.GetValues<PhotoOutput>())
        {
            var request = Smart with { Width = 150, Height = 100, Output = output };
            Assert.Equal(Done(file, request with { Fit = PhotoFit.Cover }).Bytes, Done(file, request).Bytes);
        }
    }

    [Fact]
    public void Several_sizes_at_once_keep_the_same_as_one_by_one()
    {
        var file = Meadow(900, 500, 150, 210, 42);
        PhotoRequest[] requests = [Smart with { Width = 200, Height = 200 }, Smart with { Width = 90, Height = 160 }, Smart with { Width = 320, Height = 90, Output = PhotoOutput.WebP }, new() { Width = 300 }];
        var results = Photo.ProcessMany(file, requests, cancellationToken: TestContext.Current.CancellationToken);
        for (var i = 0; i < requests.Length; i++) Assert.Equal(Done(file, requests[i]).Bytes, Assert.IsType<PhotoResult.Done>(results[i]).Bytes);
    }

    [Fact]
    public void The_answer_is_the_same_on_every_processor()
    {
        int[] places = [Left(Meadow(900, 500, 110, 210, 42), 140, 250, true), Left(Meadow(900, 500, 640, 180, 30), 250, 250, true), Left(Meadow(500, 900, 250, 640, 50), 250, 160, false), Left(Samples.Encode(Samples.Rough(800, 300), SKEncodedImageFormat.Png), 100, 150, true)];
        Assert.Equal([0, 136, 289, 135], places);
    }

    private static PhotoResult.Done Done(byte[] file, PhotoRequest request) => Assert.IsType<PhotoResult.Done>(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken));

    private static Pixels Pixels(byte[] file, PhotoRequest request) => Png.Decode(Done(file, request).Bytes, 1 << 24, TestContext.Current.CancellationToken)!;
}
