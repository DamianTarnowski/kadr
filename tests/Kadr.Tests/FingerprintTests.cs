using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary><see cref="PhotoFingerprint"/>: the same photo is known again, another one is not taken for it.</summary>
public sealed class FingerprintTests
{
    [Fact]
    public void The_same_photo_is_known_again_in_another_size_and_format()
    {
        var photos = new[] { Picture(1), Picture(2), Picture(3) };
        var signs = photos.Select(photo => Sign(photo, new())).ToArray();
        for (var i = 0; i < photos.Length; i++)
        {
            foreach (var output in Enum.GetValues<PhotoOutput>())
                foreach (var width in new[] { 640, 201, 60 })
                {
                    var copy = Assert.IsType<PhotoResult.Done>(Photo.Process(photos[i], new() { Width = width, Output = output, Quality = 40 }));
                    Assert.InRange(copy.Fingerprint!.Value.DistanceTo(signs[i]), 0, 4);
                    Assert.InRange(Sign(copy.Bytes, new()).DistanceTo(signs[i]), 0, 4); // when it comes back
                }
            for (var other = 0; other < i; other++) Assert.InRange(signs[i].DistanceTo(signs[other]), 16, 64);
            Assert.InRange(Sign(photos[i], new() { Crop = new(0, 0, 320, 240) }).DistanceTo(signs[i]), 12, 64);
        }
    }

    [Fact]
    public void It_is_the_same_whichever_way_the_photo_goes_through()
    {
        var file = Picture(4);
        using var bitmap = SKBitmap.Decode(file);
        var jpeg = Samples.Encode(bitmap, SKEncodedImageFormat.Jpeg);
        var request = new PhotoRequest { Output = PhotoOutput.Jpeg };
        var alone = Sign(jpeg, request); // row by row
        Assert.Equal(alone, Assert.IsType<PhotoResult.Done>(Photo.ProcessMany(jpeg, [request, new() { Width = 10 }])[0]).Fingerprint);
        Assert.Equal(alone, Sign(jpeg, request with { KeepEncoded = true }));
    }

    [Theory, InlineData(1, 1), InlineData(3, 200), InlineData(200, 3), InlineData(31, 33), InlineData(257, 511)]
    public void Any_size_will_do(int width, int height)
    {
        using var rough = Samples.Rough(width, height);
        var file = Samples.Encode(rough, SKEncodedImageFormat.Png);
        var first = Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = PhotoOutput.Png })).Fingerprint;
        Assert.Equal(width == 1 && height == 1, first is null);
        Assert.Equal(first, Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = PhotoOutput.WebPLossless })).Fingerprint);
    }

    [Fact]
    public void A_picture_of_one_colour_has_none()
    {
        using var flat = new SKBitmap(300, 200);
        flat.Erase(new SKColor(30, 90, 160));
        Assert.Null(Assert.IsType<PhotoResult.Done>(Photo.Process(Samples.Encode(flat, SKEncodedImageFormat.Png), new())).Fingerprint);
    }

    [Fact]
    public void It_can_be_written_down()
    {
        var sign = new PhotoFingerprint(0x00FF_1234_5678_9ABC);
        Assert.Equal("00ff123456789abc", sign.ToString());
        Assert.True(PhotoFingerprint.TryParse(sign.ToString(), out var read) && read == sign);
        Assert.Equal(64, sign.DistanceTo(new(~sign.Bits)));
        foreach (var wrong in new[] { null, "", "12", " 0ff123456789abc", "00ff123456789abcd", "00ff123456789abg", "00ff123456789ab\0" }) Assert.False(PhotoFingerprint.TryParse(wrong, out read) || read != default);
    }

    /// <summary>What stands in a database must still fit after the next version, on every processor.</summary>
    [Fact]
    public void It_does_not_change()
    {
        const int Width = 300, Height = 200;
        var pixels = new byte[Width * Height * 3];
        for (var y = 0; y < Height; y++) for (var x = 0; x < Width; x++) (pixels[(y * Width + x) * 3], pixels[(y * Width + x) * 3 + 1], pixels[(y * Width + x) * 3 + 2]) = ((byte)(x * y / 97), (byte)(x + y), (byte)((x ^ y) * 3));
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(new PhotoPixels(pixels, Width, Height, PhotoPixelFormat.Rgb), new() { Output = PhotoOutput.Png }));
        Assert.Equal("f97fa67b900b9c00", done.Fingerprint.ToString());
    }

    [Theory, InlineData(1, 2001), InlineData(7, 768), InlineData(20, 9), InlineData(64, 1024), InlineData(1030, 40), InlineData(16_383, 3), InlineData(65_535, 3)]
    public void The_average_colour_is_that_of_all_pixels(int width, int height)
    {
        // Rows of black and white in turns: with only every other one of them the result would be one of the two.
        foreach (var rough in new[] { false, true })
        {
            var pixels = new byte[width * height * 4];
            if (rough) new Random(3126).NextBytes(pixels);
            else for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i % 4 == 3 || i / 4 / width % 2 == 0 ? 255 : 0);
            var sums = new long[4];
            for (var i = 0; i < pixels.Length; i++) sums[i % 4] += i % 4 == 3 ? pixels[i] : pixels[i] * pixels[i | 3];
            byte Channel(long sum, long seen) => (byte)((sum + seen / 2) / seen);
            Assert.Equal(new(Channel(sums[0], sums[3]), Channel(sums[1], sums[3]), Channel(sums[2], sums[3])), Look.At(new(width, height, pixels)).Colour);
        }
    }

    [Theory, InlineData(1, 1), InlineData(1, 33), InlineData(33, 1), InlineData(31, 31), InlineData(32, 32),
        InlineData(33, 33), InlineData(97, 17), InlineData(13, 69), InlineData(257, 513)]
    public void The_fingerprint_uses_cell_averages_even_when_the_sizes_are_uneven(int width, int height)
    {
        // Make a picture that has a constant colour within each cell. The 32 by 32
        // reference image needs just one representative pixel from every cell.
        var pixels = new byte[width * height * 4];
        var grid = new byte[32 * 32 * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = 4 * (y * width + x);
                int u = Cell(x, width), v = Cell(y, height);
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) =
                    ((byte)(u * 11), (byte)(v * 19), (byte)(u * 7 + v * 3), (byte)(255 - (u ^ v) * 4));
            }
        for (int y = 0; y < 32; y++)
            for (int x = 0; x < 32; x++)
            {
                int source = y * height / 32 * width + x * width / 32;
                pixels.AsSpan(source * 4, 4).CopyTo(grid.AsSpan((y * 32 + x) * 4));
            }
        var expected = Look.At(new(32, 32, grid)).Fingerprint();
        if (width * height > 1) Assert.NotNull(expected);
        Assert.Equal(expected, Look.At(new(width, height, pixels)).Fingerprint());

        static int Cell(int position, int length) => ((position + 1) * 32 - 1) / length;
    }

    private static PhotoFingerprint Sign(byte[] file, PhotoRequest request) => Assert.IsType<PhotoResult.Done>(Photo.Process(file, request)).Fingerprint!.Value;

    /// <summary>Blurred spots, as light and dark lie in a photo.</summary>
    private static byte[] Picture(int seed)
    {
        var random = new Random(seed);
        using var bitmap = new SKBitmap(640, 480);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
            for (var i = 0; i < 25; i++)
            {
                using var paint = new SKPaint { Color = new((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 1 + random.Next(20)) };
                canvas.DrawOval(random.Next(640), random.Next(480), 20 + random.Next(150), 20 + random.Next(120), paint);
            }
        }
        return Samples.Encode(bitmap, SKEncodedImageFormat.Png);
    }
}
