using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Kadr.Codecs;
using Kadr.Documents;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Photos of documents drawn here, so that it is known where the sheet lies and what is on it.</summary>
public sealed class DocumentTests
{
    private static readonly PhotoPoint[] Straight = [new(0.2, 0.1), new(0.8, 0.1), new(0.8, 0.9), new(0.2, 0.9)];
    private static readonly PhotoPoint[] Slanted = [new(0.24, 0.12), new(0.74, 0.17), new(0.88, 0.86), new(0.09, 0.9)];
    private static readonly PhotoPoint[] Turned = [new(0.38, 0.08), new(0.93, 0.33), new(0.62, 0.93), new(0.07, 0.66)];
    private static readonly PhotoPoint[] Receipt = [new(0.42, 0.05), new(0.6, 0.06), new(0.63, 0.95), new(0.41, 0.94)];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string, ushort> Layouts()
    {
        var data = new TheoryData<string, ushort>();
        foreach (var name in new[] { "straight", "slanted", "turned", "receipt" })
            foreach (var orientation in new ushort[] { 1, 3, 5, 6, 8 }) data.Add(name, orientation);
        return data;
    }

    [Fact]
    public void A_sheet_has_no_more_pixels_than_the_photo()
    {
        for (var width = 1; width <= 24; width++)
            for (var height = 1; height <= 24; height++)
            {
                using var photo = new SKBitmap(new SKImageInfo(width, height));
                var file = Samples.Encode(photo, SKEncodedImageFormat.Png);
                foreach (var tall in new[] { 1.5, 1.3, 1 })
                {
                    var limits = new PhotoLimits { MaxPixels = width * height };
                    var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = PhotoOutput.Png, Document = new() { Sheet = new(new(0, 0), new(1, 0), new(1, tall), new(0, tall)) } }, limits, Token));
                    Assert.True(done.Width * done.Height <= width * height, $"{width}×{height} became {done.Width}×{done.Height}");
                }
            }
    }

    [Fact]
    public void Paper_is_not_transparent_in_any_format()
    {
        // A BMP with one pixel, blue, green, red and opacity, and masks that say so.
        var bmp = new byte[14 + 56 + 4];
        "BM"u8.CopyTo(bmp);
        foreach (var (at, value) in new[] { (2, (uint)bmp.Length), (10, 70u), (14, 56u), (18, 1u), (22, 1u), (26, 1u | 32u << 16), (30, 3u), (54, 0xFF0000u), (58, 0xFF00u), (62, 0xFFu), (66, 0xFF000000u) })
            BitConverter.TryWriteBytes(bmp.AsSpan(at), value);
        Assert.True(Photo.Inspect(bmp)!.MayBeTransparent);
        foreach (var file in new[] { bmp, Samples.Encode(new SKBitmap(new SKImageInfo(1, 1)), SKEncodedImageFormat.Png) })
        {
            Assert.Equal(0, Pixel(new() { Output = PhotoOutput.Png }).Alpha);
            Assert.Equal(new SKColor(255, 255, 255), Pixel(new() { Output = PhotoOutput.Png, Document = new() }));
            Assert.Equal(new SKColor(200, 10, 20), Pixel(new() { Output = PhotoOutput.Png, Document = new() { EvenLight = false, Sharpen = false }, Background = new(200, 10, 20) }));

            SKColor Pixel(PhotoRequest request)
            {
                using var picture = SKBitmap.Decode(Done(file, request).Bytes);
                return picture.GetPixel(0, 0);
            }
        }
    }

    [Theory, MemberData(nameof(Layouts))]
    public void The_sheet_is_found_and_laid_flat(string name, ushort orientation)
    {
        var corners = Named(name);
        using var photo = Draw(900, 1200, corners);
        var file = Samples.WithExif(Samples.Encode(Stored(photo, orientation), SKEncodedImageFormat.Jpeg, 90), orientation);
        var page = Photo.FindSheet(file, cancellationToken: Token);
        Assert.NotNull(page);
        Near(corners, page.Value, 0.004);

        var done = Done(file, new() { Output = PhotoOutput.Png, Document = new() });
        Assert.Equal(page, done.Sheet);
        using var flat = SKBitmap.Decode(done.Bytes);
        // The marks lie where they are on the sheet, whichever way it was seen.
        Assert.True(Red(At(flat, 0.8, 0.86)), $"{At(flat, 0.8, 0.86)}");
        Assert.True(Dark(At(flat, 0.15, 0.1)), $"{At(flat, 0.15, 0.1)}");
        foreach (var (x, y) in new[] { (0.03, 0.03), (0.97, 0.03), (0.97, 0.97), (0.03, 0.97), (0.5, 0.75) }) Assert.True(White(At(flat, x, y)), $"{x}, {y}: {At(flat, x, y)}");
    }

    [Fact]
    public void The_proportions_of_the_sheet_come_back()
    {
        // An A4 sheet in front of a camera whose picture is as wide as it is far away: turned about both axes, then projected.
        const double Focal = 1200 * 0.75;
        var corners = new PhotoPoint[4];
        for (var i = 0; i < 4; i++)
        {
            double x = i is 1 or 2 ? 105 : -105, y = i >= 2 ? 148.5 : -148.5;
            var (cos, sin) = (Math.Sqrt(0.75), 0.5); // 30 degrees back
            var (depth, high) = (420 - y * sin, y * cos);
            corners[i] = new((450 + Focal * (x * 0.98 - high * 0.2) / depth) / 900, (600 + Focal * (high * 0.98 + x * 0.2) / depth) / 1200);
        }
        using var photo = Draw(900, 1200, corners);
        var done = Done(Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92), new() { Document = new() });
        Assert.NotNull(done.Sheet);
        Assert.InRange(done.Height / (double)done.Width, 1.414 * 0.98, 1.414 * 1.02);
    }

    [Theory, InlineData("noise"), InlineData("quarters"), InlineData("slope"), InlineData("one colour")]
    public void A_photo_without_a_sheet_stays_as_it_is(string what)
    {
        using var photo = what switch { "noise" => Samples.Rough(320, 240), "quarters" => Samples.Quarters(320, 240), _ => Plain(320, 240, what == "slope") };
        var file = Samples.Encode(photo, SKEncodedImageFormat.Png);
        Assert.Null(Photo.FindSheet(file, cancellationToken: Token));
        var done = Done(file, new() { Width = 200, Output = PhotoOutput.Png, Document = new() });
        Assert.Null(done.Sheet);
        Assert.Equal(Done(file, new() { Width = 200, Output = PhotoOutput.Png }).Bytes, done.Bytes);
    }

    /// <summary>Part of a receipt lies in a shadow in which paper is almost as dark as the table: the shadow ends in a clear line, and the true end of the sheet can hardly be seen.</summary>
    [Theory]
    [InlineData(70, 68, 0.58), InlineData(70, 68, 0.72), InlineData(70, 68, 0.81)]
    [InlineData(126, 128, 0.58), InlineData(126, 128, 0.72), InlineData(126, 128, 0.81)]
    public void The_end_of_a_shadow_is_not_the_end_of_the_sheet(int table, int shaded, double at)
    {
        foreach (var narrower in new[] { 0, 0.05, 0.1 })
            foreach (var soft in new[] { 0, 0.016 })
            {
                PhotoPoint[] corners = [new(0.19 + narrower, 0.11), new(0.81 - narrower, 0.11), new(0.84, 0.9), new(0.16, 0.9)];
                var view = new Perspective(Corners(corners, 480, 640));
                using var photo = new SKBitmap(new SKImageInfo(480, 640, SKColorType.Rgba8888, SKAlphaType.Opaque));
                for (var y = 0; y < 640; y++)
                    for (var x = 0; x < 480; x++)
                    {
                        var (u, v) = view.Back(x + 0.5, y + 0.5);
                        double level = table;
                        if (u is >= 0 and < 1 && v is >= 0 and < 1)
                        {
                            level = 232 + (shaded - 232) * Math.Clamp((v - at) / Math.Max(soft, 1e-6) + 0.5, 0, 1);
                            var line = (int)(v * 32);
                            if (v is > 0.08 and < 0.93 && u > 0.1 && u < 0.8 + 0.03 * (line % 4) && v * 32 - line < 0.41 && ((int)(u * 77) * 7 + line * 5) % 11 > 4) level *= 0.18;
                        }
                        var grey = (byte)Math.Round(level);
                        photo.Put(x, y, new(grey, grey, grey));
                    }
                // Not to find it is no harm, and neither is a piece of the table. What must not happen is that part of the sheet is gone.
                if (Photo.FindSheet(Samples.Encode(photo, SKEncodedImageFormat.Png), cancellationToken: Token) is not { } page) continue;
                var found = new Perspective(Corners([page.TopLeft, page.TopRight, page.BottomRight, page.BottomLeft], 480, 640));
                foreach (var corner in corners)
                {
                    var (u, v) = found.Back(corner.X * 480, corner.Y * 640);
                    Assert.True(u is > -0.03 and < 1.03 && v is > -0.03 and < 1.03, $"narrower by {narrower}, soft {soft}: {corner} is cut off, {page}");
                }
            }
    }

    /// <summary>A half-learned file finds nothing and says nothing about it.</summary>
    [Fact]
    public void The_numbers_that_know_a_sheet_are_all_there()
    {
        using var stream = typeof(Photo).Assembly.GetManifestResourceStream("Kadr.Page.bin")!;
        var file = new byte[stream.Length];
        stream.ReadExactly(file);
        int first = PageFinder.Features + 12 * (PageFinder.Features + 1), sides = PageJudge.Mixed * PageJudge.Sides, second = PageJudge.Together + 24 * (PageJudge.Together + 1);
        Assert.Equal(4 * (first + sides + second), file.Length);
        var numbers = MemoryMarshal.Cast<byte, float>(file).ToArray();
        Assert.All(numbers, n => Assert.InRange(n, -1000, 1000));
        Assert.True(numbers[..first].Count(n => n != 0) > first * 0.9);
        Assert.True(numbers[first..(first + sides)].Count(n => n != 0) > sides * 0.9);
        Assert.True(numbers[(first + sides)..].Count(n => n != 0) > second * 0.9);
    }

    [Fact]
    public void Two_sheets_side_by_side_stay_as_they_are()
    {
        using var one = Draw(900, 1200, Straight);
        using var both = new SKBitmap(new SKImageInfo(1800, 1200, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(both))
        {
            canvas.DrawBitmap(one, 0, 0, SKSamplingOptions.Default);
            canvas.DrawBitmap(one, 900, 0, SKSamplingOptions.Default);
        }
        var file = Samples.Encode(both, SKEncodedImageFormat.Jpeg, 90);
        Assert.Null(Photo.FindSheet(file, cancellationToken: Token));
        Assert.Equal(Done(file, new() { Width = 600, Output = PhotoOutput.Png }).Bytes, Done(file, new() { Width = 600, Output = PhotoOutput.Png, Document = new() }).Bytes);
    }

    [Fact]
    public void A_page_that_fills_the_photo_only_becomes_white()
    {
        using var photo = Draw(900, 1200, [new(-0.1, -0.1), new(1.1, -0.1), new(1.1, 1.1), new(-0.1, 1.1)], light: x => 0.55 + 0.35 * x);
        var done = Done(Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92), new() { Output = PhotoOutput.Png, Document = new() });
        Assert.Null(done.Sheet);
        Assert.Equal((900, 1200), (done.Width, done.Height));
        using var page = SKBitmap.Decode(done.Bytes);
        foreach (var x in new[] { 0.02, 0.5, 0.98 }) Assert.True(White(At(page, x, 0.72)), $"{x}: {At(page, x, 0.72)}");
    }

    [Fact]
    public void A_sheet_that_reaches_out_of_the_photo_keeps_all_that_is_seen()
    {
        PhotoPoint[] corners = [new(0.2, 0.12), new(0.8, 0.15), new(0.84, 1.2), new(0.13, 1.17)];
        using var photo = Draw(900, 1200, corners);
        var done = Done(Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92), new() { Output = PhotoOutput.Png, Document = new() });
        var page = Assert.NotNull(done.Sheet);
        Assert.InRange(Math.Abs(page.TopLeft.X - 0.2) + Math.Abs(page.TopLeft.Y - 0.12) + Math.Abs(page.TopRight.X - 0.8) + Math.Abs(page.TopRight.Y - 0.15), 0, 0.01);
        Assert.True(Math.Min(page.BottomLeft.Y, page.BottomRight.Y) > 0.99 && Math.Max(page.BottomLeft.Y, page.BottomRight.Y) < 1.15, $"{page}");
        using var flat = SKBitmap.Decode(done.Bytes);
        for (var x = 0; x < flat.Width; x += 7) Assert.True(flat.GetPixel(x, flat.Height - 1).Blue > 235, $"{x}: {flat.GetPixel(x, flat.Height - 1)}");
        // What was found may be given back.
        Assert.Equal(done.Bytes, Done(Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92), new() { Output = PhotoOutput.Png, Document = new() { Sheet = page } }).Bytes);
    }

    [Fact]
    public void Shadows_and_the_colour_of_a_lamp_go_away_and_ink_stays()
    {
        using var photo = Draw(900, 1200, Slanted, light: x => x < 0.45 ? 0.5 : x > 0.6 ? 0.95 : 0.5 + (x - 0.45) * 3, lamp: new(255, 225, 170));
        var file = Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92);
        using var flat = SKBitmap.Decode(Done(file, new() { Output = PhotoOutput.Png, Document = new() }).Bytes);
        for (var x = 0.03; x < 1; x += 0.05) Assert.True(White(At(flat, x, 0.75)), $"{x}: {At(flat, x, 0.75)}");
        Assert.True(Dark(At(flat, 0.15, 0.1)));
        Assert.True(Red(At(flat, 0.8, 0.86)));
        using var asSeen = SKBitmap.Decode(Done(file, new() { Output = PhotoOutput.Png, Document = new() { EvenLight = false } }).Bytes);
        Assert.False(White(At(asSeen, 0.1, 0.75)));
    }

    [Theory]
    [InlineData(0.002)]
    [InlineData(0.012)]
    [InlineData(0.03)]
    public void A_sharp_shadow_leaves_no_line_and_print_on_its_edge_stays_as_dark_as_without_it(double soft)
    {
        using var shaded = Draw(900, 1200, Slanted, light: x => 0.95 - 0.4 * Math.Clamp((x - 0.52) / soft + 0.5, 0, 1));
        using var plain = Draw(900, 1200, Slanted, light: _ => 0.95);
        var request = new PhotoRequest { Output = PhotoOutput.Png, Document = new() { Sheet = new(Slanted[0], Slanted[1], Slanted[2], Slanted[3]) } };
        using var flat = SKBitmap.Decode(Done(Samples.Encode(shaded, SKEncodedImageFormat.Png, 100), request).Bytes);
        using var truth = SKBitmap.Decode(Done(Samples.Encode(plain, SKEncodedImageFormat.Png, 100), request).Bytes);
        var (paper, grey, ink, pale) = (0, 0, 0, 0);
        for (var y = flat.Height / 50; y < flat.Height * 49 / 50; y++)
            for (var x = flat.Width / 4; x < flat.Width * 3 / 4; x++)
            {
                var (seen, wanted) = (flat.GetPixel(x, y).Green, truth.GetPixel(x, y).Green);
                if (wanted >= 250) (paper, grey) = (paper + 1, grey + (seen < 235 ? 1 : 0));
                else if (wanted < 60) (ink, pale) = (ink + 1, pale + (seen > wanted + 60 ? 1 : 0));
            }
        Assert.True(paper > 100_000 && ink > 20_000, $"{paper}, {ink}");
        Assert.True(grey * 200 < paper, $"{grey} of {paper} are grey, {pale} of {ink} pale");
        Assert.True(pale * 200 < ink, $"{pale} of {ink} are pale");
    }

    [Fact]
    public void Corners_set_by_hand_are_used_as_they_are()
    {
        using var photo = Draw(900, 1200, Slanted);
        var file = Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92);
        // The upper half of the sheet.
        PhotoSheet page = new(Slanted[0], Slanted[1], Middle(Slanted[1], Slanted[2]), Middle(Slanted[0], Slanted[3]));
        var done = Done(file, new() { Output = PhotoOutput.Png, Document = new() { Sheet = page } });
        Near([page.TopLeft, page.TopRight, page.BottomRight, page.BottomLeft], done.Sheet!.Value, 1e-9);
        using var flat = SKBitmap.Decode(done.Bytes);
        var mark = new Perspective(Corners(Slanted, 1, 1))[0.15, 0.1];
        var place = new Perspective(Corners([page.TopLeft, page.TopRight, page.BottomRight, page.BottomLeft], 1, 1)).Back(mark.X, mark.Y);
        Assert.InRange(place.Y, 0.12, 0.3);
        Assert.True(Dark(At(flat, place.X, place.Y)));

        static PhotoPoint Middle(PhotoPoint a, PhotoPoint b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
    }

    [Fact]
    public void The_sheet_then_fits_as_a_photo_does()
    {
        using var photo = Draw(900, 1200, Slanted);
        var file = Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92);
        var whole = Done(file, new() { Document = new() });
        foreach (var request in new PhotoRequest[] { new() { Width = 200 }, new() { Width = 200, Height = 200, Fit = PhotoFit.Cover }, new() { Width = 200, Height = 90, Fit = PhotoFit.Smart }, new() { Width = 300, Height = 200, Fit = PhotoFit.Pad, Background = new(1, 2, 3) }, new() { Width = 9000 } })
        {
            var done = Done(file, request with { Document = new() });
            if (request.Fit == PhotoFit.Inside) Assert.Equal((Math.Min(whole.Width, request.Width!.Value)), done.Width);
            else Assert.Equal((request.Width, request.Height), ((int?)done.Width, (int?)done.Height));
        }
        // The stamp in the photo is the stamp on the sheet.
        var stamp = new Perspective(Corners(Slanted, 1, 1))[0.8, 0.86];
        var square = Done(file, new() { Width = 60, Height = 60, Fit = PhotoFit.Cover, Focus = new(stamp.X, stamp.Y), Output = PhotoOutput.Png, Document = new() });
        using var seen = SKBitmap.Decode(square.Bytes);
        Assert.Contains(Enumerable.Range(0, 60), y => Red(seen.GetPixel(48, y)));
    }

    [Fact]
    public void The_format_can_be_chosen_by_what_the_sheet_looks_like()
    {
        using var photo = Draw(900, 1200, Slanted);
        var done = Done(Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92), new() { Width = 400, Output = PhotoOutput.Auto, Document = new() });
        Assert.NotNull(done.Sheet);
        var alone = Done(Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92), new() { Width = 400, Output = done.Output, Document = new() });
        Assert.True(done.Output is PhotoOutput.WebP or PhotoOutput.WebPLossless);
        Assert.Equal(alone.Bytes, done.Bytes);
        Assert.Equal(alone.Sheet, done.Sheet);
    }

    [Fact]
    public void The_sheet_is_looked_for_in_what_the_crop_keeps()
    {
        using var photo = Draw(900, 1200, Receipt);
        var file = Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92);
        Near(Receipt, Done(file, new() { Crop = new(200, 0, 600, 1200), Document = new() }).Sheet!.Value, 0.004);
        var beside = Done(file, new() { Crop = new(0, 0, 250, 1200), Document = new() });
        Assert.Equal((null, 250, 1200), (beside.Sheet, beside.Width, beside.Height));
        Assert.Equal(PhotoRejection.CropOutside, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, new() { Crop = new(0, 0, 901, 10), Document = new() }, cancellationToken: Token)).Reason);
    }

    [Theory, InlineData(SKEncodedImageFormat.Jpeg), InlineData(SKEncodedImageFormat.Png), InlineData(SKEncodedImageFormat.Webp)]
    public void Several_at_once_are_the_same_as_each_alone(SKEncodedImageFormat format)
    {
        using var photo = Draw(600, 800, Slanted);
        var file = Samples.Encode(photo, format, 92);
        PhotoRequest[] requests =
        [
            new() { Width = 300, Document = new() }, new() { Width = 100, Output = PhotoOutput.Jpeg }, new() { Output = PhotoOutput.Jpeg, Document = new() { Sharpen = false } },
            new() { Width = 120, Document = new() { Straighten = false } }, new() { Crop = new(0, 0, 601, 1), Document = new() }, new() { Crop = new(10, 10, 580, 780), Width = 200, Output = PhotoOutput.Png, Document = new() },
        ];
        var together = Photo.ProcessMany(file, requests, cancellationToken: Token);
        for (var i = 0; i < requests.Length; i++)
        {
            var alone = Photo.Process(file, requests[i], cancellationToken: Token);
            if (alone is not PhotoResult.Done done) Assert.Equal(alone.ToString(), together[i].ToString());
            else
            {
                Assert.Equal(done.Sheet, ((PhotoResult.Done)together[i]).Sheet);
                Assert.Equal(done.Bytes, ((PhotoResult.Done)together[i]).Bytes);
            }
        }
    }

    [Fact]
    public void What_is_transparent_is_paper()
    {
        using var photo = Draw(400, 500, Straight);
        using var clear = new SKBitmap(new SKImageInfo(400, 500, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (var y = 0; y < 500; y++) for (var x = 0; x < 400; x++) clear.Put(x, y, photo.GetPixel(x, y).WithAlpha((byte)(y > 350 && y < 380 && x > 120 && x < 200 ? 0 : 255)));
        var done = Done(Samples.Encode(clear, SKEncodedImageFormat.Png), new() { Output = PhotoOutput.Png, Document = new() });
        using var flat = SKBitmap.Decode(done.Bytes);
        Assert.NotNull(done.Sheet);
        for (var y = 0; y < flat.Height; y += 3) for (var x = 0; x < flat.Width; x += 3) Assert.Equal(255, flat.GetPixel(x, y).Alpha);
    }

    [Fact]
    public void Any_size_will_do()
    {
        PhotoSheet all = new(new(0, 0), new(1, 0), new(1, 1), new(0, 1)), beyond = new(new(-0.5, -0.5), new(1.5, -0.4), new(1.5, 1.5), new(-0.4, 1.5)), corner = new(new(1.1, 1.1), new(1.4, 1.1), new(1.4, 1.4), new(1.1, 1.4));
        foreach (var (width, height) in new[] { (1, 1), (1, 5000), (5000, 1), (2, 3), (39, 41), (40, 40), (64, 64), (300, 45), (8, 1000) })
        {
            using var photo = Samples.Rough(width, height);
            var file = Samples.Encode(photo, SKEncodedImageFormat.Png);
            foreach (var document in new PhotoDocument[] { new(), new() { Straighten = false }, new() { Sheet = all }, new() { Sheet = beyond }, new() { Sheet = corner } })
                foreach (var request in new PhotoRequest[] { new() { Document = document }, new() { Width = 7, Document = document }, new() { Width = 9, Height = 5, Fit = PhotoFit.Cover, Output = PhotoOutput.Jpeg, Document = document } })
                {
                    var done = Done(file, request);
                    Assert.InRange((long)done.Width * done.Height, 1, Math.Max(45, (long)width * height * 2));
                }
        }
    }

    [Fact]
    public void Damaged_files_are_turned_away()
    {
        using var photo = Draw(300, 400, Slanted);
        var random = new Random(3);
        foreach (var format in new[] { SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Png, SKEncodedImageFormat.Webp })
        {
            var file = Samples.Encode(photo, format, 85);
            var cut = file[..(file.Length / 2)];
            Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(cut, new() { Document = new() }, cancellationToken: Token)).Reason);
            Assert.Null(Photo.FindSheet(cut, cancellationToken: Token));
            for (var i = 0; i < 40; i++)
            {
                byte[] odd = [.. file];
                for (var k = 0; k < 4; k++) odd[random.Next(20, odd.Length)] = (byte)random.Next(256);
                Photo.Process(odd, new() { Width = 100, Document = new() }, cancellationToken: Token);
                Photo.FindSheet(odd, cancellationToken: Token);
            }
        }
        Assert.Null(Photo.FindSheet([], cancellationToken: Token));
        Assert.Null(Photo.FindSheet("not a photo"u8, cancellationToken: Token));
    }

    [Fact]
    public void Requests_that_make_no_sense_throw()
    {
        var file = Samples.File(PhotoFormat.Jpeg);
        PhotoPoint a = new(0.1, 0.1), b = new(0.9, 0.1), c = new(0.9, 0.9), d = new(0.1, 0.9);
        foreach (var page in new PhotoSheet[] { new(b, a, d, c), new(a, c, b, d), new(a, b, c, a), new(a, b, c, new(double.NaN, 0.5)), new(new(-0.6, 0), b, c, d), new(a, b, c, new(0.1, 1.6)), new(a, b, new(0.5, 0.1), new(0.3, 0.1)), default })
            Assert.Throws<ArgumentException>(() => Photo.Process(file, new() { Document = new() { Sheet = page } }));
        Assert.Throws<ArgumentException>(() => Photo.Process(file, new() { Document = new() { Sheet = new(a, b, c, d), Straighten = false } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Photo.FindSheet(file, new() { MaxSide = 0 }));
    }

    [Fact]
    public void Work_can_be_cancelled()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var file = Samples.File(PhotoFormat.Jpeg);
        Assert.Throws<OperationCanceledException>(() => Photo.FindSheet(file, cancellationToken: stop.Token));
        Assert.Throws<OperationCanceledException>(() => Photo.Process(file, new() { Document = new() }, cancellationToken: stop.Token));
    }

    [Fact]
    public void A_jpeg_of_a_document_keeps_colour_at_full_resolution()
    {
        using var photo = Draw(600, 800, Slanted);
        var file = Done(Samples.Encode(photo, SKEncodedImageFormat.Jpeg, 92), new() { Quality = 60, Output = PhotoOutput.Jpeg, Document = new() }).Bytes;
        var frame = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        Assert.Equal(0x11, file[frame + 11]);
    }

    private static PhotoResult.Done Done(byte[] file, PhotoRequest request) => Assert.IsType<PhotoResult.Done>(Photo.Process(file, request, cancellationToken: Token));

    private static PhotoPoint[] Named(string name) => name switch { "straight" => Straight, "slanted" => Slanted, "turned" => Turned, _ => Receipt };

    private static void Near(PhotoPoint[] expected, PhotoSheet page, double off)
    {
        PhotoPoint[] found = [page.TopLeft, page.TopRight, page.BottomRight, page.BottomLeft];
        for (var i = 0; i < 4; i++) Assert.True(Math.Abs(expected[i].X - found[i].X) <= off && Math.Abs(expected[i].Y - found[i].Y) <= off, $"{expected[i]} and {found[i]}");
    }

    [Theory]
    [InlineData(0.49, 0.51, 0.1, 0.9)] // seen nearly from its edge: a little beyond the right side everything would run to infinity
    [InlineData(0.4, 0.6, 0.1, 0.9)]
    [InlineData(0.1, 0.9, 0.49, 0.51)]
    [InlineData(0.1, 0.9, 0.1, 0.9)]
    public void Every_pixel_comes_from_its_place_however_steep_the_view(double leftTop, double leftBottom, double rightTop, double rightBottom)
    {
        // Colours tell the place in the photo.
        using var photo = Plain(400, 400, true);
        var picture = new Pixels(400, 400, photo.Bytes);
        var quad = new Quad(new(40, leftTop * 400), new(360, rightTop * 400), new(360, rightBottom * 400), new(40, leftBottom * 400));
        var view = new Perspective(quad);
        foreach (var (width, height) in new[] { (1, 1), (7, 40), (16, 16), (17, 9), (100, 30), (640, 200) })
        {
            var flat = Straightener.Straighten(picture, quad, new(0, 0, 1, 1), width, height, Token);
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var (u, v) = view[(x + 0.5) / width, (y + 0.5) / height];
                    var at = (y * width + x) * 4;
                    Assert.True(Math.Abs(flat.Rgba[at] - (u - 0.5) / 2) < 1.6 && Math.Abs(flat.Rgba[at + 1] - (v - 0.5) / 2) < 1.6, $"{width}×{height}, {x}, {y}: {flat.Rgba[at]}, {flat.Rgba[at + 1]} and not {u / 2:0.0}, {v / 2:0.0}");
                }
        }
    }

    [Fact]
    public void Corners_that_are_measured_again_stay_corners_of_a_sheet()
    {
        // The sides are looked for within a few pixels, which here is as much as the sheet is wide.
        var random = new Random(11);
        var moved = 0;
        for (var i = 0; i < 4000; i++)
        {
            var rgba = new byte[40 * 40 * 4];
            for (var at = 0; at < rgba.Length; at += 4)
            {
                var stripe = (byte)((at / 4 % 40 / (1 + i % 5) + at / 160 / (1 + i % 7)) % 2 * 200);
                (rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]) = ((byte)(stripe + random.Next(0, 40)), stripe, (byte)random.Next(256), 255);
            }
            double x = random.Next(2, 26), y = random.Next(2, 26), side = random.Next(4, 12);
            var rough = new Quad(new(x, y), new(x + side, y + random.Next(-2, 3)), new(x + side, y + side), new(x + random.Next(-2, 3), y + side));
            var found = PageEdges.Refine(new(40, 40, rgba), rough, i % 16 == 0 ? 1 : 0, 5.2);
            Assert.True(found.Sound, $"{i}: {found}");
            if (found != rough) moved++;
        }
        Assert.InRange(moved, 1000, 4000);
    }

    [Fact]
    public void Around_a_sheet_that_reaches_out_of_the_photo_lies_the_background_as_it_was_given()
    {
        using var photo = new SKBitmap(new SKImageInfo(400, 300, SKColorType.Rgba8888, SKAlphaType.Opaque));
        photo.Erase(new(150, 140, 110)); // paper in dim yellow light
        var grey = new PhotoColor(128, 90, 60);
        var request = new PhotoRequest { Output = PhotoOutput.Png, Background = grey, Document = new() { Sheet = new(new(-0.25, -0.25), new(1.25, -0.25), new(1.25, 1.25), new(-0.25, 1.25)), Sharpen = false } };
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(Samples.Encode(photo, SKEncodedImageFormat.Png), request, cancellationToken: Token));
        using var seen = SKBitmap.Decode(done.Bytes);
        var middle = Enumerable.Range(0, seen.Width).Select(x => seen.GetPixel(x, seen.Height / 2)).ToArray();
        var around = new SKColor(128, 90, 60);
        var (before, after) = (middle.TakeWhile(c => c == around).Count(), middle.Reverse().TakeWhile(c => c == around).Count());
        Assert.InRange(before, seen.Width / 6 - 2, seen.Width / 6 + 2);
        Assert.InRange(after - before, -1, 1); // as much on one side as on the other
        Assert.True(White(middle[seen.Width / 2]));
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Without_a_sheet_a_strip_without_print_and_a_dark_screen_keep_their_light(bool strip)
    {
        using var photo = new SKBitmap(strip ? new SKImageInfo(50, 1600, SKColorType.Rgba8888, SKAlphaType.Opaque) : new SKImageInfo(1000, 700, SKColorType.Rgba8888, SKAlphaType.Opaque));
        photo.Erase(strip ? new SKColor(200, 190, 170) : SKColors.Black);
        // Dark letters on a light bar over the whole of a black screen.
        for (var y = 0; !strip && y < 90; y++) for (var x = 0; x < 1000; x++) photo.Put(x, y, y % 20 is > 5 and < 12 && x % 14 < 6 ? new(40, 40, 40) : new(200, 190, 170));
        var file = Samples.Encode(photo, SKEncodedImageFormat.Png);
        var request = new PhotoRequest { Output = PhotoOutput.Png };
        var plain = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request, cancellationToken: Token));
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, request with { Document = new() { Sharpen = false } }, cancellationToken: Token));
        Assert.Null(done.Sheet);
        Assert.Equal(plain.Bytes, done.Bytes);
    }

    [Fact]
    public void The_last_digit_of_a_corner_does_not_change_the_shape_of_the_scan()
    {
        // Two sides are parallel, which tells nothing about the lens.
        using var photo = Samples.Quarters(512, 512);
        var file = Samples.Encode(photo, SKEncodedImageFormat.Png);
        var expected = Size(0.1);
        foreach (var top in new[] { Math.BitIncrement(0.1), Math.BitDecrement(0.1), 0.1f, 0.1 + 1e-8, 0.1 - 1e-8 }) Assert.Equal(expected, Size(top));
        foreach (var top in new[] { 0.1001, 0.0999 })
        {
            var (width, height) = Size(top);
            Assert.InRange(width, expected.Width - 1, expected.Width + 1);
            Assert.InRange(height, expected.Height - 1, expected.Height + 1);
        }

        (int Width, int Height) Size(double top)
        {
            var scan = Done(file, new() { Output = PhotoOutput.Png, Document = new() { Sheet = new(new(0.15, top), new(0.85, 0.1), new(1, 0.9), new(0, 0.9)), EvenLight = false, Sharpen = false } });
            return (scan.Width, scan.Height);
        }
    }

    [Theory, InlineData(0.1), InlineData(0.1001), InlineData(0.1004), InlineData(0.1006), InlineData(0.101)]
    public void A_sheet_turned_by_a_quarter_keeps_its_shape(double top)
    {
        Quad quad = new(new(150, top * 1000), new(850, 100), new(1000, 900), new(0, 900));
        var (width, height) = Sheet.Size(quad, 500, 500, 1000);
        for (var i = 0; i < 4; i++)
        {
            quad = new(Turn(quad.D), Turn(quad.A), Turn(quad.B), Turn(quad.C));
            (width, height) = (height, width);
            var (w, h) = Sheet.Size(quad, 500, 500, 1000);
            Assert.InRange(w / h - width / height, -1e-8, 1e-8);
        }

        static Spot Turn(Spot s) => new(1000 - s.Y, s.X);
    }

    [Theory, InlineData(0.6), InlineData(0.01)]
    public void The_lens_is_measured_where_both_pairs_of_sides_run_together(double sine)
    {
        // A sheet of 2 by 3 turned round two axes, seen through a long lens.
        var (w, h) = Sheet.Size(new(Seen(-1, -1.5), Seen(1, -1.5), Seen(1, 1.5), Seen(-1, 1.5)), 500, 500, 1000);
        Assert.InRange(w / h, 2d / 3 - 1e-8, 2d / 3 + 1e-8);

        Spot Seen(double x, double y)
        {
            var cosine = Math.Sqrt(1 - sine * sine);
            var away = 6 - sine * x + cosine * 0.6 * y;
            return new(500 + 1200 * (cosine * x + sine * 0.6 * y) / away, 500 + 1200 * 0.8 * y / away);
        }
    }

    private static SKColor At(SKBitmap picture, double x, double y) => picture.GetPixel((int)(x * picture.Width), (int)(y * picture.Height));

    private static bool White(SKColor c) => Math.Min(c.Red, Math.Min(c.Green, c.Blue)) >= 245;

    private static bool Dark(SKColor c) => Math.Max(c.Red, Math.Max(c.Green, c.Blue)) < 90;

    private static bool Red(SKColor c) => c.Red > 140 && c.Green < 100 && c.Blue < 110;

    private static Quad Corners(PhotoPoint[] p, double width, double height) => new(new(p[0].X * width, p[0].Y * height), new(p[1].X * width, p[1].Y * height), new(p[2].X * width, p[2].Y * height), new(p[3].X * width, p[3].Y * height));

    private static SKBitmap Plain(int width, int height, bool slope)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++) bitmap.Put(x, y, slope ? new((byte)(x / 2), (byte)(y / 2), 90) : new(60, 90, 30));
        return bitmap;
    }

    private static readonly ConcurrentDictionary<(int, PhotoPoint[]), SKBitmap> Drawn = new();

    /// <summary>A sheet with lines of dark words, a heavy one at the top left and a round red stamp at the bottom right, on a table with a little grain.</summary>
    private static SKBitmap Draw(int width, int height, PhotoPoint[] corners, Func<double, double>? light = null, SKColor? lamp = null) =>
        light is null ? Drawn.GetOrAdd((width, corners), _ => Drawing(width, height, corners, null, null)).Copy() : Drawing(width, height, corners, light, lamp);

    private static SKBitmap Drawing(int width, int height, PhotoPoint[] corners, Func<double, double>? light, SKColor? lamp)
    {
        var view = new Perspective(Corners(corners, width, height));
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var random = new Random(8);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                double red = 0, green = 0, blue = 0;
                for (var s = 0; s < 4; s++)
                {
                    var (u, v) = view.Back(x + 0.25 + s % 2 * 0.5, y + 0.25 + s / 2 * 0.5);
                    var (r, g, b) = u is >= 0 and < 1 && v is >= 0 and < 1 ? Page(u, v) : (96 + 12 * Math.Sin(x / 31d), 70, 52);
                    (red, green, blue) = (red + r / 4, green + g / 4, blue + b / 4);
                }
                var shine = light?.Invoke((x + 0.5) / width) ?? 0.9;
                var tint = lamp ?? SKColors.White;
                var grain = random.Next(-2, 3);
                bitmap.Put(x, y, new(Level(red * shine * tint.Red / 255), Level(green * shine * tint.Green / 255), Level(blue * shine * tint.Blue / 255)));

                byte Level(double value) => (byte)Math.Clamp(value + grain + 0.5, 0, 255);
            }
        return bitmap;

        static (double, double, double) Page(double u, double v)
        {
            if ((u - 0.8) * (u - 0.8) + (v - 0.86) * (v - 0.86) < 0.0025) return (200, 30, 40);
            if (u is > 0.1 and < 0.45 && v is > 0.08 and < 0.12) return (25, 25, 30);
            // Words of different lengths.
            var line = (int)(v * 40);
            if (v is > 0.18 and < 0.68 && u is > 0.1 and < 0.9 && v * 40 - line < 0.4 && ((int)(u * 53) * 7 + line * 5) % 11 > 2) return (40, 40, 45);
            return (244, 243, 238);
        }
    }

    /// <summary>The photo as a camera held that way would store it.</summary>
    private static SKBitmap Stored(SKBitmap upright, ushort orientation)
    {
        var (width, height) = orientation >= 5 ? (upright.Height, upright.Width) : (upright.Width, upright.Height);
        var stored = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        for (var y = 0; y < upright.Height; y++)
            for (var x = 0; x < upright.Width; x++)
            {
                var place = Turn.Back(new(x, y, 1, 1), orientation, width, height);
                stored.Put((int)place.Left, (int)place.Top, upright.GetPixel(x, y));
            }
        return stored;
    }
}
