using System.Buffers.Binary;
using System.Diagnostics;
using Kadr.Codecs;
using Xunit;

namespace Kadr.Tests;

public sealed class TiffTests
{
    private static readonly PhotoLimits Limits = PhotoLimits.Default.Accepting(PhotoFormats.Tiff);
    private static readonly PhotoRequest Same = new() { Output = PhotoOutput.Png };

    /// <summary>Waves with noise in every channel, up to the most that the bits can hold.</summary>
    private static Func<int, int, int, int> Rough(int bits) => (x, y, c) =>
        (int)Math.Clamp((0.5 + 0.45 * Math.Sin(x / (9d + c) + c) * Math.Cos(y / (7d + c)) + ((x * 7919 + y * 104_729 + c * 31) % 97 - 48) / 900d) * ((1 << bits) - 1), 0, (1 << bits) - 1);

    /// <summary>Something like a page: blank rows, words of thin strokes, a black bar and a patch of noise.</summary>
    private static int Page(int x, int y, int c) => y % 40 < 12 ? 0 : y % 40 == 39 ? 1 : x % 53 < 30 && y % 40 < 30 ? (x * 5 / 7 + y * (x / 53 % 3 - 1)) % 7 < 2 ? 1 : 0 : x % 211 > 190 ? (x * 7919 + y * 104_729) % 11 % 2 : 0;

    private static TiffSample Sample(string kind) => kind switch
    {
        "grey" => new(61, 47, Rough(8)) { Samples = 1, Meaning = TiffPage.Black },
        "grey, zero is white" => new(61, 47, Rough(8)) { Samples = 1, Meaning = TiffPage.White, Rows = 5 },
        "1 bit" => new(61, 47, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.Black, Rows = 9 },
        "1 bit, tiles" => new(61, 47, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Tile = (32, 16), LowFirst = true },
        "2 bits" => new(61, 47, Rough(2)) { Bits = 2, Samples = 1, Meaning = TiffPage.White },
        "4 bits" => new(61, 47, Rough(4)) { Bits = 4, Samples = 1, Meaning = TiffPage.Black, Packing = TiffPage.PackBits, Rows = 10 },
        "16 bits" => new(61, 47, Rough(16)) { Bits = 16, Samples = 1, Meaning = TiffPage.Black, Packing = TiffPage.Deflate, Differences = true },
        "palette" => new(61, 47, Rough(8)) { Samples = 1, Meaning = TiffPage.Palette, Palette = Colours(256), Packing = TiffPage.Lzw, Rows = 7 },
        "palette of 16" => new(61, 47, Rough(4)) { Bits = 4, Samples = 1, Meaning = TiffPage.Palette, Palette = Colours(16) },
        "RGB" => new(61, 47, Rough(8)),
        "RGB, LZW" => new(200, 90, Rough(8)) { Packing = TiffPage.Lzw, Rows = 40 },
        "RGB, LZW, differences" => new(61, 47, Rough(8)) { Packing = TiffPage.Lzw, Rows = 8, Differences = true },
        "RGB, Deflate, tiles" => new(61, 47, Rough(8)) { Packing = TiffPage.Deflate, Tile = (32, 16), Differences = true },
        "RGB, PackBits, planes" => new(61, 47, (x, y, c) => Rough(8)(x / 5, y, c)) { Packing = TiffPage.PackBits, Apart = true, Rows = 16 },
        "RGB, 16 bits" => new(61, 47, Rough(16)) { Bits = 16, Packing = TiffPage.OldDeflate, Rows = 16, Differences = true },
        "RGB, 16 bits, planes" => new(61, 47, Rough(16)) { Bits = 16, Packing = TiffPage.Lzw, Tile = (48, 32), Differences = true, Apart = true },
        "RGB, 4 bits" => new(61, 47, Rough(4)) { Bits = 4 },
        "RGB, 1 bit, planes" => new(61, 47, Rough(1)) { Bits = 1, Apart = true, LowFirst = true, Packing = TiffPage.Deflate },
        "RGBA" => new(61, 47, Rough(8)) { Samples = 4, Others = [2], Packing = TiffPage.Lzw, Differences = true },
        "RGBA, multiplied" => new(61, 47, Multiplied) { Samples = 4, Others = [1], Packing = TiffPage.Deflate },
        "RGBA, 16 bits, planes" => new(61, 47, Rough(16)) { Bits = 16, Samples = 4, Others = [2], Apart = true, Tile = (32, 32), Packing = TiffPage.Deflate },
        "RGB and something" => new(61, 47, Rough(8)) { Samples = 5, Others = [0, 2] },
        "RGB and one more" => new(61, 47, Rough(8)) { Samples = 4 },
        "grey and opacity" => new(61, 47, Rough(8)) { Samples = 2, Meaning = TiffPage.Black, Others = [2], Rows = 3 },
        "grey and opacity, planes" => new(61, 47, Rough(4)) { Bits = 4, Samples = 2, Meaning = TiffPage.White, Others = [2], Apart = true },
        "inks" => new(61, 47, Rough(8)) { Samples = 4, Meaning = TiffPage.Inks, Packing = TiffPage.Lzw },
        "inks, 16 bits, planes" => new(61, 47, Rough(16)) { Bits = 16, Samples = 4, Meaning = TiffPage.Inks, Apart = true, Rows = 20 },
        "fax, rows" => new(341, 87, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = TiffPage.FaxRows, Rows = 20 },
        "fax, 3" => new(341, 87, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = TiffPage.Fax3 },
        "fax, 3, whole bytes" => new(341, 87, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = TiffPage.Fax3, FaxOptions = 4, LowFirst = true },
        "fax, 3, two dimensions" => new(341, 87, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = TiffPage.Fax3, FaxOptions = 1, Rows = 30 },
        "fax, 4" => new(341, 87, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = TiffPage.Fax4 },
        "fax, 4, tiles" => new(341, 87, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.Black, Packing = TiffPage.Fax4, Tile = (128, 64), LowFirst = true },
        "JPEG" => new(61, 47, Rough(8)) { Meaning = TiffPage.Luma, Packing = TiffPage.Jpeg, Rows = 16 },
        "JPEG, grey, tiles" => new(61, 47, Rough(8)) { Samples = 1, Meaning = TiffPage.Black, Packing = TiffPage.Jpeg, Tile = (32, 32) },
        "JPEG, planes" => new(61, 47, Rough(8)) { Packing = TiffPage.Jpeg, Apart = true, Rows = 24 },
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static readonly string[] Exact =
    [
        "grey", "grey, zero is white", "1 bit", "1 bit, tiles", "2 bits", "4 bits", "16 bits", "palette", "palette of 16", "RGB", "RGB, LZW", "RGB, LZW, differences", "RGB, Deflate, tiles", "RGB, PackBits, planes",
        "RGB, 16 bits", "RGB, 16 bits, planes", "RGB, 4 bits", "RGB, 1 bit, planes", "RGBA", "RGBA, multiplied", "RGBA, 16 bits, planes", "RGB and something", "RGB and one more", "grey and opacity", "grey and opacity, planes",
        "inks", "inks, 16 bits, planes", "fax, rows", "fax, 3", "fax, 3, whole bytes", "fax, 3, two dimensions", "fax, 4", "fax, 4, tiles",
    ];

    public static TheoryData<string> Kinds => [.. Exact];

    /// <summary>For the tests with damaged files, which also mix pieces of them.</summary>
    public static readonly List<byte[]> Samples =
    [
        .. Exact.Concat(["JPEG", "JPEG, grey, tiles", "JPEG, planes"]).Select((kind, i) => TiffSample.Write(i % 2 == 1, Sample(kind))),
        TiffSample.Write(Sample("fax, 4") with { Resolution = (204, 1, 98, 1) }, Sample("RGB, LZW, differences") with { Orientation = 6 }, Sample("JPEG")),
        TiffSample.Write(Sample("inks") with { Profile = ColourTableTests.Profile("mft1", "CMYK", "Lab ") }),
    ];

    private static int Multiplied(int x, int y, int c)
    {
        var alpha = Math.Min(255, x * 5);
        return c == 3 ? alpha : Rough(8)(x, y, c) * alpha / 255;
    }

    private static ushort[] Colours(int count) => [.. Enumerable.Range(0, count * 3).Select(i => (ushort)(i * 48_271 % 65_536))];

    private static Pixels? Decode(byte[] file, int page = 0) => Decode(file, 64_000_000, out _, page);

    private static Pixels? Decode(byte[] file, long most, out string? missing, int page = 0) => Tiff.Decode(file, TiffPages.Of(file).Tables[page], false, most, out missing, TestContext.Current.CancellationToken);

    private static PhotoResult.Done Done(PhotoResult result) => Assert.IsType<PhotoResult.Done>(result);

    private static PhotoResult.Rejected Refused(byte[] file, PhotoLimits? limits = null, int page = 0) =>
        Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, Same with { PageIndex = page }, limits ?? Limits, TestContext.Current.CancellationToken));

    private static PhotoResult.Rejected Refused(byte[] file, PhotoRequest request) => Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, request, Limits, TestContext.Current.CancellationToken));

    [Theory, MemberData(nameof(Kinds))]
    public void Every_kind_gives_the_picture_it_was_made_of(string kind)
    {
        var sample = Sample(kind);
        foreach (var big in new[] { false, true })
        {
            var file = TiffSample.Write(big, sample);
            var picture = Decode(file);
            Assert.NotNull(picture);
            Assert.Equal((sample.Width, sample.Height), (picture.Width, picture.Height));
            Assert.Equal(sample.Expected(), picture.Rgba);
            Assert.True(PhotoHeader.TryRead(file, out var header));
            Assert.Equal(new(PhotoFormat.Tiff, sample.Width, sample.Height), header);
            var info = Photo.Inspect(file)!;
            Assert.Equal((1, false, sample.Others.Any(o => o > 0) && sample.Meaning != TiffPage.Inks), (info.Pages, info.IsAnimated, info.MayBeTransparent));
        }
    }

    /// <summary>Every length of a run has a code of its own, or several, and rows of every width end somewhere in a byte.</summary>
    [Theory, InlineData(TiffPage.FaxRows, 0), InlineData(TiffPage.Fax3, 0), InlineData(TiffPage.Fax3, 4), InlineData(TiffPage.Fax3, 1), InlineData(TiffPage.Fax3, 5), InlineData(TiffPage.Fax4, 0)]
    public void Faxes_of_any_width_and_pattern_are_read(int packing, int options)
    {
        var random = new Random(7);
        foreach (var width in new[] { 1, 2, 7, 8, 9, 31, 64, 65, 1000, 1728, 2561, 5200, 8000 })
            foreach (var kind in Enumerable.Range(0, 5))
            {
                var height = width > 100 ? 24 : 70;
                var rows = new int[height][];
                for (var y = 0; y < height; y++)
                {
                    rows[y] = new int[width];
                    if (kind == 1) Array.Fill(rows[y], 1);
                    // Runs of any length; a row like the one above, with its changes moved a little; and noise.
                    if (kind is 2 or 3) for (int x = 0, colour = random.Next(2); x < width; colour ^= 1) for (var end = x + 1 + random.Next(random.Next(4) == 0 ? width : 90); x < end && x < width; x++) rows[y][x] = colour;
                    if (kind == 3 && y % 5 > 0) for (var x = 0; x < width; x++) rows[y][x] = rows[y - 1][Math.Clamp(x + (x / 40 + y) % 9 - 4, 0, width - 1)];
                    if (kind == 4) for (var x = 0; x < width; x++) rows[y][x] = random.Next(2);
                }
                var sample = new TiffSample(width, height, (x, y, _) => rows[y][x]) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = packing, FaxOptions = options, Rows = kind == 2 ? 11 : 0 };
                Assert.True(Decode(TiffSample.Write(sample))?.Rgba.AsSpan().SequenceEqual(sample.Expected()), $"{width} wide, kind {kind}");
            }
    }

    /// <summary>As fax machines do it. Rows that are told by the one above are lost with it, up to the next that stands alone, which is every fourth here.</summary>
    [Theory, InlineData(0), InlineData(4), InlineData(1), InlineData(5)]
    public void A_damaged_row_of_a_fax_is_replaced_by_the_one_before(int options)
    {
        const int Height = 200;
        var fax = new TiffSample(341, Height, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = TiffPage.Fax3, FaxOptions = options };
        var flat = (options & 1) == 0;
        Check(fax, 13);
        Check(fax, 0);
        Check(fax, Height - 1);
        Check(fax, 16, 17, 58, 143);
        Check(fax with { Rows = 50 }, 13, 50, 99); // above the first row of a strip all is white
        Check(fax, 16, 17, 18, 19); // four together, and not more
        Check(fax, flat ? [20, 21, 22, 23, 24] : [19, 20]); // five
        Assert.Null(Decode(TiffSample.Write(fax with { Lost = [20, 21, 22, 23, 24, 25] })));
        Check(fax with { Instead = (0, 0) }, 17); // nothing between two marks
        // By this code pixels without any would follow, which only a file that says so may have.
        if (!flat) Check(fax with { Instead = (0b1111, 10) }, 17);
        if (!flat) Assert.Equal(PhotoRejection.NotSupported, Refused(TiffSample.Write(fax with { Instead = (0b1111, 10), Lost = [17], FaxOptions = options | 2 })).Reason);
        // One in twenty.
        int[] some = [.. Enumerable.Range(1, 11).Select(i => i * 16 + 3)];
        Check(fax, some[..10]);
        Assert.Null(Decode(TiffSample.Write(fax with { Lost = some })));
        Assert.Null(Decode(TiffSample.Write(fax with { Height = 19, Lost = [3] })));

        // A row that ends too late. What follows is found by its mark.
        if (!flat) Same(fax with { Longer = [30] }, [31]);
        // A few rows less than promised are the same as lost ones, a page cut in half is not.
        var data = fax.Pack(false)[0];
        Same(fax with { Height = Height + 4, Pieces = [data] }, [200, 201, 202, 203]);
        Assert.Null(Decode(TiffSample.Write(fax with { Height = Height + 10, Pieces = [data] })));
        Assert.Null(Decode(TiffSample.Write(fax with { Pieces = [data[..(data.Length / 2)]] })));

        void Check(TiffSample sample, params int[] lost) => Same(sample with { Lost = lost }, lost);

        void Same(TiffSample sample, int[] lost)
        {
            var strip = sample.Rows > 0 ? sample.Rows : sample.Height;
            var from = new int[sample.Height]; // which row is seen in the place of each, and none is below zero
            for (var y = 0; y < from.Length; y++)
            {
                var spoiled = lost.Contains(y) || !flat && y % strip % 4 != 0 && from[y - 1] != y - 1;
                from[y] = !spoiled ? y : y % strip == 0 ? -1 : from[y - 1];
            }
            var expected = (sample with { Value = (x, y, c) => from[y] < 0 ? 0 : Page(x, from[y], c) }).Expected();
            Assert.Equal(expected, Decode(TiffSample.Write(sample))?.Rgba);
            Assert.Equal(expected, Png.Decode(Done(Photo.Process(TiffSample.Write(true, sample with { LowFirst = sample.Pieces is null }), new() { Output = PhotoOutput.Png }, Limits, TestContext.Current.CancellationToken)).Bytes)!.Rgba);
        }
    }

    /// <summary>Whatever bit is wrong, nearly every page can still be read, and what is wrong in it stays in its place.</summary>
    [Theory, InlineData(0), InlineData(1)]
    public void One_wrong_bit_does_not_spoil_a_fax(int options)
    {
        var fax = new TiffSample(341, 100, Page) { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = TiffPage.Fax3, FaxOptions = options };
        var (data, clean) = (fax.Pack(false)[0], fax.Expected());
        HashSet<string>[] near = [.. Enumerable.Range(0, 100).Select(y => Enumerable.Range(Math.Max(y - 5, 0), Math.Min(y + 2, 100) - Math.Max(y - 5, 0)).Select(at => Row(clean, at)).ToHashSet())];
        var (read, foreign, all) = (0, 0, 0);
        for (var bit = 0; bit < data.Length * 8 - 80; bit += 3, all++)
        {
            var wrong = (byte[])data.Clone();
            wrong[bit / 8] ^= (byte)(128 >> bit % 8);
            if (Decode(TiffSample.Write(fax with { Pieces = [wrong] })) is not { } picture) continue;
            read++;
            for (var y = 0; y < 100; y++) if (!near[y].Contains(Row(picture.Rgba, y))) foreign++;
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{read} of {all} read, {foreign / (double)read:0.00} rows a page that were never sent");
        Assert.InRange(read, all * 0.99, all);
        Assert.InRange(foreign, 0, read);

        static string Row(byte[] rgba, int y) => Convert.ToHexString(rgba, y * 341 * 4, 341 * 4);
    }

    /// <summary>A page would come out half as high as it was, and what is made of it has no resolution that could tell.</summary>
    [Fact]
    public void A_fax_with_half_the_rows_is_not_flat()
    {
        foreach (var kind in new[] { "fax, rows", "fax, 3", "fax, 3, two dimensions", "fax, 4", "fax, 4, tiles" })
            foreach (var resolution in new[] { (204L, 1L, 98L, 1L), (200, 1, 100, 1), (80_000, 1000, 3850, 100) })
            {
                var sample = Sample(kind) with { Resolution = resolution };
                var (width, height) = (sample.Width, sample.Height * 2);
                var rows = sample.Expected().Chunk(width * 4).SelectMany(row => new[] { row, row }).ToArray();
                byte[] expected = [.. rows.SelectMany(row => row)];
                var file = TiffSample.Write(sample);
                var done = Done(Photo.Process(file, Same, Limits, TestContext.Current.CancellationToken));
                Assert.Equal((width, height, new PhotoHeader(PhotoFormat.Tiff, width, height)), (done.Width, done.Height, done.Source));
                Assert.Equal(expected, Png.Decode(done.Bytes)!.Rgba);

                // Whatever counts pixels counts these.
                var info = Photo.Inspect(file)!;
                Assert.Equal((width, height), (info.Width, info.Height));
                var part = Done(Photo.Process(file, Same with { Crop = new(0, height - 5, width, 5) }, Limits, TestContext.Current.CancellationToken));
                Assert.Equal(rows[^5..].SelectMany(row => row), Png.Decode(part.Bytes)!.Rgba);
                Assert.Equal(PhotoRejection.CropOutside, Refused(file, Same with { Crop = new(0, height - 5, width, 6) }).Reason);
                Assert.Equal(PhotoRejection.TooLarge, Refused(file, Limits with { MaxPixels = width * height - 1 }).Reason);
                Done(Photo.Process(file, Same, Limits with { MaxPixels = width * height }, TestContext.Current.CancellationToken));
                var turned = Done(Photo.Process(TiffSample.Write(true, Sample("RGB"), sample with { Orientation = 6 }), Same with { PageIndex = 1 }, Limits, TestContext.Current.CancellationToken));
                Assert.Equal(Turn.Upright(new(width, height, expected), 6).Rgba, Png.Decode(turned.Bytes)!.Rgba);
            }
        // Everything else is as it is stored.
        foreach (var resolution in new[] { (204L, 1L, 196L, 1L), (204, 1, 391, 1), (98, 1, 204, 1), (300, 1, 100, 1), (204, 0, 98, 0), (0, 1, 0, 1), (204, 1, 0, 1), (0, 1, 98, 1) })
            Assert.Equal(Sample("fax, 4").Expected(), Decode(TiffSample.Write(Sample("fax, 4") with { Resolution = resolution }))!.Rgba);
        foreach (var kind in new[] { "1 bit", "RGB, LZW" })
            Assert.Equal(Sample(kind).Expected(), Decode(TiffSample.Write(Sample(kind) with { Resolution = (204, 1, 98, 1) }))!.Rgba);
    }

    /// <summary>Without marks nobody knows where the next row begins.</summary>
    [Fact]
    public void A_damaged_fax_without_marks_is_refused()
    {
        foreach (var packing in new[] { TiffPage.Fax4, TiffPage.FaxRows })
            Assert.Equal(PhotoRejection.Damaged, Refused(TiffSample.Write(Sample("fax, 3") with { Packing = packing, Lost = [40] })).Reason);
        // Forty rows of eight white pixels, five bits each. Some programs leave the marks out.
        var rows = string.Concat(Enumerable.Repeat("10011", 40));
        Assert.NotNull(Decode(Of(rows)));
        Assert.Null(Decode(Of(rows[..100] + "000000001" + rows[105..])));

        static byte[] Of(string bits) => TiffSample.Write(new TiffSample(8, 40, (_, _, _) => 0)
            { Bits = 1, Samples = 1, Meaning = TiffPage.White, Packing = TiffPage.Fax3, Pieces = [[.. bits.Chunk(8).Select(some => Convert.ToByte(new string(some).PadRight(8, '0'), 2))]] });
    }

    [Fact]
    public void No_fax_code_begins_another()
    {
        foreach (var own in new[] { Fax.White.ToArray(), Fax.Black.ToArray() })
        {
            string[] codes = [.. own.Concat(Fax.Long.ToArray()).Select(code => Convert.ToString(code, 2)[1..]), "00000000000"];
            Assert.Equal(64 + 27 + 13 + 1, codes.Length);
            foreach (var one in codes) Assert.Single(codes, other => other.StartsWith(one));
        }
    }

    /// <summary>The strips are what an ordinary JPEG of that part of the picture gives, whether the tables are in each of them or apart.</summary>
    [Theory, InlineData("JPEG"), InlineData("JPEG, grey, tiles"), InlineData("JPEG, planes")]
    public void Jpeg_strips_are_the_same_as_alone(string kind)
    {
        var sample = Sample(kind);
        var (wide, high) = sample.Tile.Width > 0 ? sample.Tile : (sample.Width, sample.Rows);
        var expected = new byte[sample.Width * sample.Height * 4];
        var pieces = new List<byte[]>();
        for (var plane = 0; plane < (sample.Apart ? 3 : 1); plane++)
            for (var top = 0; top < sample.Height; top += high)
                for (var left = 0; left < sample.Width; left += wide)
                {
                    pieces.Add(sample.Photo(left, top, wide, sample.Tile.Width > 0 ? high : Math.Min(high, sample.Height - top), plane));
                    var alone = Jpeg.Decode(pieces[^1])!;
                    for (var y = 0; y < alone.Height && top + y < sample.Height; y++)
                        for (var x = 0; x < alone.Width && left + x < sample.Width; x++)
                            for (var c = 0; c < 4; c++)
                                if (!sample.Apart || c == plane || c == 3) expected[((top + y) * sample.Width + left + x) * 4 + c] = alone.Rgba[(y * alone.Width + x) * 4 + c];
                }
        Assert.Equal(expected, Decode(TiffSample.Write(sample))!.Rgba);
        Assert.Equal(expected, Decode(TiffSample.Write(sample with { Pieces = [.. pieces] }))!.Rgba);
    }

    [Fact]
    public void The_page_and_not_the_jpeg_says_what_its_colours_are()
    {
        var sample = Sample("JPEG");
        var asStored = Decode(TiffSample.Write(sample with { Meaning = TiffPage.Rgb }))!;
        var piece = sample.Photo(0, 0, sample.Width, 16, 0);
        // The marker of Adobe says the same to a JPEG alone: no conversion.
        var alone = Jpeg.Decode([.. piece.AsSpan(0, 2), 0xFF, 0xEE, 0, 14, .. "Adobe"u8, 0, 100, 0, 0, 0, 0, 0, .. piece.AsSpan(2)])!;
        Assert.Equal(alone.Rgba, asStored.Rgba[..alone.Rgba.Length]);
        Assert.NotEqual(alone.Rgba, Decode(TiffSample.Write(sample))!.Rgba[..alone.Rgba.Length]);
    }

    [Fact]
    public void Colours_are_converted_and_the_page_is_turned()
    {
        var sample = Sample("RGB") with { Profile = ColourTableTests.Profile("mft1", "RGB ", "Lab ") };
        var expected = Decode(TiffSample.Write(sample))!;
        var colour = Colour.OfProfile(sample.Profile)!;
        Assert.NotSame(Colour.Unknown, colour);
        colour.Apply(expected);
        for (var orientation = 1; orientation <= 8; orientation++)
        {
            var file = TiffSample.Write(orientation % 2 == 0, sample with { Orientation = orientation });
            var done = Png.Decode(Done(Photo.Process(file, Same, Limits, TestContext.Current.CancellationToken)).Bytes)!;
            Assert.Equal(Turn.Upright(expected, orientation).Rgba, done.Rgba);
            var info = Photo.Inspect(file)!;
            Assert.Equal((done.Width, done.Height), (info.Width, info.Height));
        }

        var inks = Sample("inks") with { Profile = ColourTableTests.Profile("mft1", "CMYK", "Lab ") };
        var raw = Sample("inks");
        // As a JPEG stores them: 255 for none, black in place of opacity.
        var print = new Pixels(raw.Width, raw.Height, [.. Enumerable.Range(0, raw.Width * raw.Height * 4).Select(i => (byte)(255 - raw.Value(i / 4 % raw.Width, i / 4 / raw.Width, i % 4)))]);
        Colour.OfProfile(inks.Profile)!.Apply(print);
        foreach (var request in new[] { Same, Same with { Document = new() { Straighten = false, EvenLight = false, Sharpen = false } } })
            Assert.Equal(print.Rgba, Png.Decode(Done(Photo.Process(TiffSample.Write(inks), request, Limits, TestContext.Current.CancellationToken)).Bytes)!.Rgba);
        // A profile for other colours than those of the page says nothing about it.
        Assert.Equal(raw.Expected(), Png.Decode(Done(Photo.Process(TiffSample.Write(raw with { Profile = sample.Profile }), Same, Limits, TestContext.Current.CancellationToken)).Bytes)!.Rgba);
    }

    [Fact]
    public void A_damaged_first_page_leaves_the_others_alone()
    {
        var second = Sample("RGB, LZW, differences");
        var file = TiffSample.Write(Sample("grey"), second);
        var at = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4)) + 2; // the table of the first page, with twelve bytes for each of its tags
        while (BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(at)) != 256) at += 12;
        file.AsSpan(at + 2, 10).Clear(); // its width
        var results = Photo.ProcessMany(file, [Same, Same with { PageIndex = 1 }, Same with { PageIndex = 2 }], Limits, TestContext.Current.CancellationToken);
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(results[0]).Reason);
        Assert.Equal(second.Expected(), Png.Decode(Done(results[1]).Bytes)!.Rgba);
        Assert.Equal(PhotoRejection.NoSuchPage, Assert.IsType<PhotoResult.Rejected>(results[2]).Reason);
    }

    [Fact]
    public void Every_page_can_be_taken()
    {
        TiffSample first = Sample("fax, 4"), second = Sample("RGB, LZW, differences") with { Orientation = 6 }, third = Sample("RGBA");
        var small = Sample("grey") with { Tags = [(254, 1)] };
        var older = Sample("grey") with { Tags = [(255, 2)] };
        var file = TiffSample.Write(small, first, older, second, third, small with { Tags = [(254, 4)] });
        var info = Photo.Inspect(file)!;
        Assert.Equal((3, first.Width, first.Height, false), (info.Pages, info.Width, info.Height, info.MayBeTransparent));
        Assert.Equal(1, Photo.Inspect(Kadr.Tests.Samples.File(PhotoFormat.Jpeg))!.Pages);
        Assert.Equal(1, Photo.Inspect(TiffSample.Write(small))!.Pages); // it is all there is

        PhotoRequest[] requests = [Same with { PageIndex = 2 }, Same, Same with { PageIndex = 1, Width = 20 }, Same with { PageIndex = 3 }, Same with { PageIndex = 1 }, Same with { PageIndex = 1, Crop = new(0, 0, 61, 1) }];
        var results = Photo.ProcessMany(file, requests, Limits, TestContext.Current.CancellationToken);
        Assert.Equal(third.Expected(), Png.Decode(Done(results[0]).Bytes)!.Rgba.Chunk(4).SelectMany((pixel, i) => pixel[3] == 0 ? third.Expected().AsSpan(i * 4, 4).ToArray() : pixel));
        Assert.Equal(first.Expected(), Png.Decode(Done(results[1]).Bytes)!.Rgba);
        Assert.Equal((20, 26), (Done(results[2]).Width, Done(results[2]).Height));
        var no = Assert.IsType<PhotoResult.Rejected>(results[3]);
        Assert.Equal(PhotoRejection.NoSuchPage, no.Reason);
        Assert.Contains("There are 3,", no.Message);
        Assert.Equal(Turn.Upright(new(second.Width, second.Height, second.Expected()), 6).Rgba, Png.Decode(Done(results[4]).Bytes)!.Rgba);
        Assert.Equal(new(PhotoFormat.Tiff, second.Height, second.Width), Done(results[4]).Source); // as people see it, and this page is stored on its side
        Assert.Equal(PhotoRejection.CropOutside, Assert.IsType<PhotoResult.Rejected>(results[5]).Reason); // it is 47 wide, and the first page is wider
        for (var i = 0; i < requests.Length; i++)
            if (results[i] is PhotoResult.Done done) Assert.Equal(done.Bytes, Done(Photo.Process(file, requests[i], Limits, TestContext.Current.CancellationToken)).Bytes);

        Assert.Equal(PhotoRejection.NoSuchPage, Refused(file, page: int.MaxValue).Reason);
        foreach (var format in new[] { PhotoFormat.Jpeg, PhotoFormat.Png, PhotoFormat.Gif }) Assert.Equal(PhotoRejection.NoSuchPage, Refused(Kadr.Tests.Samples.File(format), page: 1).Reason);
        Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, Same with { PageIndex = -1 }, Limits));
        Assert.ThrowsAny<ArgumentException>(() => Photo.FindSheet(file, Limits, -1));
    }

    /// <summary>Each table leads to the next one, so to go through all of them again for every page would take longer than the pages themselves.</summary>
    [Fact]
    public void The_pages_are_looked_for_once()
    {
        const int Pages = 5000, Asked = 200;
        var file = TiffSample.Write([.. Enumerable.Repeat(new TiffSample(1, 1, (_, _, _) => 0), Pages)]);
        Photo.Process(file, Same, Limits, TestContext.Current.CancellationToken);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var results = Photo.ProcessMany(file, Enumerable.Range(0, Asked).Select(i => Same with { PageIndex = i * (Pages / Asked) }), Limits, TestContext.Current.CancellationToken);
        var taken = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.All(results, result => Done(result));
        Assert.InRange(taken, 0, Asked * (long)(Pages * sizeof(int))); // a list of the pages for each of those asked for would be more
    }

    [Fact]
    public async Task Limits_are_those_of_the_page_that_is_read()
    {
        var file = TiffSample.Write(Sample("fax, 4"), Sample("RGB"));
        var limits = Limits with { MaxSide = 100 };
        Assert.Equal(PhotoRejection.TooLarge, Refused(file, limits).Reason);
        foreach (var way in new[] { false, true })
        {
            using var stream = new MemoryStream([.. file, .. new byte[400_000]]);
            var result = way ? await Photo.ProcessAsync(stream, Same with { PageIndex = 1 }, limits, TestContext.Current.CancellationToken) : Photo.Process(file, Same with { PageIndex = 1 }, limits, TestContext.Current.CancellationToken);
            Assert.Equal((61, 47), (Done(result).Width, Done(result).Height));
        }
        Assert.Equal(PhotoRejection.TooLarge, Refused(TiffSample.Write(Sample("RGB"), Sample("fax, 4")), limits, 1).Reason);
    }

    /// <summary>Blank faxes of 64 megapixels take a kilobyte each. All of them together would keep a server busy for minutes.</summary>
    [Fact]
    public void All_pages_of_one_call_have_a_limit_together()
    {
        const int Side = 8000;
        var blank = new TiffSample(Side, Side, (_, _, _) => 0) { Bits = 1, Samples = 1, Meaning = 0, Packing = TiffPage.Fax4, Pieces = [[.. Enumerable.Repeat((byte)255, Side / 8)]] };
        var file = TiffSample.Write([.. Enumerable.Repeat(blank, 20)]);
        Assert.InRange(file.Length, 0, 30_000);
        var results = Photo.ProcessMany(file, Enumerable.Range(0, 20).Select(i => Same with { PageIndex = i, Crop = new(0, 0, 10, 10) }), Limits, TestContext.Current.CancellationToken);
        Assert.Equal([.. Enumerable.Repeat(true, 15), .. Enumerable.Repeat(false, 5)], results.Select(result => result is PhotoResult.Done));
        Assert.All(results.Skip(15), result => Assert.Equal(PhotoRejection.TooManyPages, Assert.IsType<PhotoResult.Rejected>(result).Reason));

        // Fifty scans of A4 at 300 dpi are nothing unusual.
        Assert.True(50L * 2480 * 3508 < PhotoLimits.Default.MaxTotalPagePixels);

        TiffSample large = Sample("RGB"), small = large with { Width = 10, Height = 10 };
        file = TiffSample.Write(large, small, large);
        var size = large.Width * large.Height;
        // A page counts once for all its results. One that does not fit leaves room for a smaller one.
        PhotoRequest[] requests = [Same with { PageIndex = 2 }, Same, Same with { PageIndex = 2, Width = 9 }, Same with { PageIndex = 1 }];
        Assert.Equal([true, false, true, true], Read(size + 100));
        Assert.Equal([true, false, true, false], Read(size + 99));
        Assert.Equal([false, false, false, true], Read(size - 1));
        Assert.Equal([true, true, true, true], Read(size * 2 + 100));
        Assert.Equal(PhotoRejection.TooLarge, Refused(file, Limits with { MaxTotalPagePixels = 1 }).Reason); // another call would not help
        Assert.Equal(new(PhotoFormat.Tiff, large.Width, large.Height), Refused(file, Limits with { MaxTotalPagePixels = 1 }).Source);
        Done(Photo.Process(Kadr.Tests.Samples.File(PhotoFormat.Png), Same, Limits with { MaxTotalPagePixels = 1 }, TestContext.Current.CancellationToken)); // it has no pages
        Assert.Throws<ArgumentOutOfRangeException>(() => Read(0));

        bool[] Read(long most) => [.. Photo.ProcessMany(file, requests, Limits with { MaxTotalPagePixels = most }, TestContext.Current.CancellationToken).Select(result => result is PhotoResult.Done)];
    }

    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true), InlineData(true, true)]
    public async Task A_page_refused_before_decoding_does_not_spend_pixels(bool document, bool pad)
    {
        var page = Sample("RGB");
        var file = TiffSample.Write(page, page);
        var limits = Limits with { MaxTotalPagePixels = page.Width * page.Height, MaxPixels = 10_000 };
        var first = Same with { Document = document ? new() : null };
        var bad = pad ? first with { Fit = PhotoFit.Pad, Width = 150, Height = 150 }
                      : first with { Crop = new(page.Width, 0, 1, 1) };
        var second = Same with { PageIndex = 1 };
        var ct = TestContext.Current.CancellationToken;
        var expected = Done(Photo.Process(file, second, limits, ct));
        using var stream = new MemoryStream(file);
        Check(Photo.ProcessMany(file, [bad, bad, second], limits, ct));
        Check(await Photo.ProcessManyAsync(stream, [bad, bad, second], limits, ct));

        // One valid request on page zero must charge it, even when another fails.
        var mixed = Photo.ProcessMany(file, [bad, first, second], limits, ct);
        Done(mixed[1]);
        Assert.Equal(PhotoRejection.TooManyPages, Assert.IsType<PhotoResult.Rejected>(mixed[2]).Reason);

        void Check(IReadOnlyList<PhotoResult> results)
        {
            Assert.Equal(pad ? PhotoRejection.OutputTooLarge : PhotoRejection.CropOutside, Assert.IsType<PhotoResult.Rejected>(results[0]).Reason);
            Assert.Equal(expected.Bytes, Done(results[2]).Bytes);
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public void A_page_refused_after_decoding_still_spends_its_pixels(bool document)
    {
        var page = Sample("RGB");
        var file = TiffSample.Write(page, page);
        var limits = Limits with { MaxTotalPagePixels = page.Width * page.Height };
        var first = Same with { MaxOutputBytes = 1, Document = document ? new() : null };
        var outside = Same with { Crop = new(page.Width, 0, 1, 1) };
        var results = Photo.ProcessMany(file, [outside, first, Same with { PageIndex = 1 }], limits, TestContext.Current.CancellationToken);
        Assert.Equal(PhotoRejection.CropOutside, Assert.IsType<PhotoResult.Rejected>(results[0]).Reason);
        Assert.Equal(PhotoRejection.OutputTooLarge, Assert.IsType<PhotoResult.Rejected>(results[1]).Reason);
        Assert.Equal(PhotoRejection.TooManyPages, Assert.IsType<PhotoResult.Rejected>(results[2]).Reason);
    }

    /// <summary>The same sheet as a photo, on the second page.</summary>
    [Fact]
    public void A_sheet_of_paper_is_found_on_its_page()
    {
        const int Width = 400, Height = 300;
        TiffSample table = new(Width, Height, (x, y, c) =>
            190 * (y - 25) > 15 * (x - 70) && 190 * (x - 310) < -15 * (y - 40) && 240 * (y - 270) < 15 * (x - 300) && 240 * (x - 60) > -20 * (y - 255)
                ? y / 6 % 2 == 0 && y is > 60 and < 220 && x is > 100 and < 260 && x * 7 / 40 % 5 > 0 ? 45 : 215 : 60 + c * 10 + (x * 7919 + y * 104_729) % 13);
        var file = TiffSample.Write(Sample("grey"), table);
        var expected = Photo.FindSheet(Png.Encode(new(Width, Height, table.Expected())), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(expected);
        Assert.Equal(expected, Photo.FindSheet(file, Limits, 1, TestContext.Current.CancellationToken));
        Assert.Null(Photo.FindSheet(file, Limits, 0, TestContext.Current.CancellationToken));
        Assert.Null(Photo.FindSheet(file, Limits, 2, TestContext.Current.CancellationToken));
        Assert.Null(Photo.FindSheet(file, null, 1, TestContext.Current.CancellationToken));
        var many = Photo.ProcessMany(file, [Same with { PageIndex = 1, Document = new() }, Same, Same with { PageIndex = 1 }], Limits, TestContext.Current.CancellationToken);
        Assert.Equal(expected, Done(many[0]).Sheet);
        Assert.Equal(Sample("grey").Expected(), Png.Decode(Done(many[1]).Bytes)!.Rgba);
        Assert.Equal(table.Expected(), Png.Decode(Done(many[2]).Bytes)!.Rgba);
    }

    [Fact]
    public async Task Tiff_is_read_only_when_an_application_asks_for_it()
    {
        var file = TiffSample.Write(Sample("RGB"));
        var no = Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, Same, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(PhotoRejection.FormatNotAllowed, no.Reason);
        Assert.StartsWith("TIFF ", no.Message);
        Assert.Contains("PhotoLimits.Default.Accepting(PhotoFormats.Tiff)", no.Message);
        using var stream = new MemoryStream([.. file, .. new byte[5_000_000]]);
        Assert.Equal(PhotoRejection.FormatNotAllowed, Assert.IsType<PhotoResult.Rejected>(await Photo.ProcessAsync(stream, Same, cancellationToken: TestContext.Current.CancellationToken)).Reason);
        Assert.InRange(stream.Position, 1, 200_000);

        Assert.False(PhotoLimits.Default.Formats.HasFlag(PhotoFormats.Tiff));
        var some = new PhotoLimits { MaxSide = 100, Formats = PhotoFormats.Png }.Accepting(PhotoFormats.Tiff | PhotoFormats.Png);
        Assert.Equal(100, some.MaxSide);
        Assert.Equal(PhotoFormats.Png | PhotoFormats.Tiff, some.Formats);
        Done(Photo.Process(file, Same, some, TestContext.Current.CancellationToken));
        Assert.Equal(PhotoRejection.FormatNotAllowed, Refused(Kadr.Tests.Samples.File(PhotoFormat.Jpeg), some).Reason);
    }

    [Fact]
    public void What_cannot_be_read_is_named()
    {
        var (rgb, fax) = (Sample("RGB"), Sample("fax, 4"));
        foreach (var (file, name) in new (byte[], string)[]
        {
            ([.. "II+\0"u8, 8, 0, 0, 0, .. new byte[40]], "BigTIFF"), ([.. "MM\0+"u8, 0, 8, 0, 0, .. new byte[40]], "BigTIFF"),
            (With((259, 6)), "JPEG in the old way"), (With((259, 34_712)), "JPEG 2000"), (With((259, 50_000)), "Zstandard"), (With((259, 50_001)), "WebP"), (With((259, 777)), "777"),
            (With((262, 8)), "Lab"), (With((262, 6)), "YCbCr"), (With((262, 32_803)), "raw photo"), (With((262, 4)), "mask"), (With((339, 3)), "whole numbers"), (With((277, 40)), "40 channels"), (Formats(1, 1, 3), "whole numbers"),
            (TiffSample.Write(rgb with { Bits = 16, Value = Rough(16), Tags = [(339, 2)] }), "whole numbers"), (TiffSample.Write(rgb with { Bits = 32, Pieces = [new byte[61 * 47 * 12]] }), "32 bits"),
            (TiffSample.Write(rgb with { Bits = 12, Pieces = [new byte[61 * 47 * 5]] }), "12 bits"), (With((50_706, 1)), "raw photo"), (With((254, 1), (330, 8)), "raw photo"),
            (TiffSample.Write(rgb with { Packing = TiffPage.Lzw, Tags = [(317, 3)] }), "predictor"), (TiffSample.Write(Sample("4 bits") with { Packing = TiffPage.Deflate, Tags = [(317, 2)] }), "predictor"),
            (TiffSample.Write(rgb with { Packing = TiffPage.Lzw, Pieces = [[0, 1, 2, 3, .. new byte[500]]] }), "old order"), (TiffSample.Write(Sample("inks") with { Tags = [(332, 2)] }), "inks"),
            (TiffSample.Write(fax with { Pieces = [[0b0000001_1, 0b11_000000, 0, 0, .. new byte[40]]], Tags = [(293, 2)] }), "fax with pixels"), (TiffSample.Write(Sample("JPEG, planes") with { Meaning = TiffPage.Luma }), "separate planes"),
        })
        {
            var no = Refused(file);
            Assert.True(no.Reason == PhotoRejection.NotSupported && no.Message.Contains(name), $"{name}: {no}");
        }
        Assert.Null(Decode(TiffSample.Write(new TiffSample(1, 100_001, (_, _, _) => 0) { Samples = 1, Meaning = TiffPage.Black, Rows = 1 }), 64_000_000, out var missing));
        Assert.Contains("100001 pieces", missing);

        byte[] With(params (int, long)[] tags) => TiffSample.Write(rgb with { Tags = tags });

        // Every sample has a format of its own. Three of them do not fit into the table, so they are put behind the file.
        byte[] Formats(params short[] formats)
        {
            byte[] some = [.. With((339, 1)), 0, 0, 0, 0, 0, 0];
            var read = new TiffFile(some);
            var at = read.Find(TiffPages.Of(some).First, 339).At - 8;
            BinaryPrimitives.WriteInt16LittleEndian(some.AsSpan(at + 2), 3);
            BinaryPrimitives.WriteInt32LittleEndian(some.AsSpan(at + 4), 3);
            BinaryPrimitives.WriteInt32LittleEndian(some.AsSpan(at + 8), some.Length - 6);
            for (var i = 0; i < 3; i++) BinaryPrimitives.WriteInt16LittleEndian(some.AsSpan(some.Length - 6 + i * 2), formats[i]);
            return some;
        }
    }

    [Fact]
    public void What_is_missing_has_a_meaning()
    {
        // Rows in one strip, one bit, not packed: all of that need not be said. A fax without a word about it is black on white.
        var fax = Sample("fax, 4") with { Tags = [(262, -1), (277, -1), (279, -1), (258, -1)] };
        Assert.Equal(fax.Expected(), Decode(TiffSample.Write(fax))!.Rgba);
        var plain = Sample("1 bit") with { Tags = [(259, -1), (262, -1), (279, -1)] };
        Assert.Equal(plain.Expected(), Decode(TiffSample.Write(plain))!.Rgba);
        // Palettes of some programs hold bytes in place of 16 bits.
        var palette = Sample("palette of 16");
        Assert.Equal(palette.Expected(), Decode(TiffSample.Write(palette with { Palette = [.. palette.Palette.Select(p => (ushort)(p >> 8))] }))!.Rgba);
        // The first programs with tiles listed them under the tags of strips.
        var tiles = TiffSample.Write(Sample("RGB, Deflate, tiles"));
        var read = new TiffFile(tiles);
        var table = TiffPages.Of(tiles).First;
        Assert.Equal(0, read.Find(table, 273).Count);
        for (var at = table + 2; at < tiles.Length - 12; at += 12)
            if (BinaryPrimitives.ReadUInt16LittleEndian(tiles.AsSpan(at)) is (324 or 325) and var old) BinaryPrimitives.WriteUInt16LittleEndian(tiles.AsSpan(at), (ushort)(old == 324 ? 273 : 279));
        Assert.Equal(Sample("RGB, Deflate, tiles").Expected(), Decode(tiles)!.Rgba);
        foreach (var tag in new[] { 256, 257, 273 }) Assert.Equal(PhotoRejection.Damaged, Refused(TiffSample.Write(Sample("RGB") with { Tags = [(tag, -1)] })).Reason);
        Assert.Equal(PhotoRejection.Damaged, Refused(TiffSample.Write(Sample("RGB, LZW, differences") with { Tags = [(279, -1)] })).Reason);
        Assert.Equal(PhotoRejection.Damaged, Refused(TiffSample.Write(Sample("palette") with { Palette = [1, 2, 3, 4] })).Reason);
    }

    [Fact]
    public void Pages_that_lead_in_a_circle_are_damaged()
    {
        var file = TiffSample.Write(Sample("RGB"), Sample("grey"), Sample("1 bit"));
        var tables = TiffPages.Of(file).Tables;
        Assert.Equal(3, tables.Count);
        var end = file.Length - 4;
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(end)));
        foreach (var next in new[] { tables[0], tables[1], tables[2], tables[2] + 12, file.Length, file.Length - 3, 4, -2 })
        {
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(end), next);
            Assert.Null(Photo.Inspect(file));
            for (var page = 0; page < 3; page++) Assert.Equal(PhotoRejection.Damaged, Refused(file, page: page).Reason);
        }
        // As many tables as fit into 30 MB, one after another: each with a single entry that says nothing.
        var many = new byte[30 * 1024 * 1024];
        "II*\0\b\0\0\0"u8.CopyTo(many);
        for (var at = 8; at + 36 <= many.Length; at += 18)
        {
            many[at] = 1;
            BinaryPrimitives.WriteInt32LittleEndian(many.AsSpan(at + 14), at + 18);
        }
        var clock = Stopwatch.StartNew();
        Assert.Equal(PhotoRejection.NotSupported, Refused(many).Reason);
        // And one large table that lies on itself, moved by an entry each time.
        many.AsSpan(8).Clear();
        for (var at = 8; at < 9000; at += 2) (many[at], many[at + 1]) = (0xFF, 0xFF);
        Assert.Equal(PhotoRejection.Damaged, Refused(many).Reason);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 2000);
    }

    /// <summary>Little data for much work: none of it may take long, and nothing is taken for a picture that the file cannot hold.</summary>
    [Fact]
    public void Files_that_promise_too_much_are_turned_away()
    {
        const int Side = 8000;
        var rgb = new TiffSample(Side, Side, (_, _, _) => 0);
        byte[] zeros = new byte[3000];
        List<(string, byte[])> files =
        [
            ("too short", TiffSample.Write(rgb with { Pieces = [new byte[Side * Side * 3 / 2]] })),
            ("one row for all", Shared(rgb with { Rows = 1 }, new byte[Side * 3], Side)),
            ("too short, LZW", TiffSample.Write(rgb with { Packing = TiffPage.Lzw, Pieces = [new byte[60_000]] })),
            ("too short, Deflate", TiffSample.Write(rgb with { Packing = TiffPage.Deflate, Pieces = [new byte[180_000]] })),
            ("too short, PackBits", TiffSample.Write(rgb with { Packing = TiffPage.PackBits, Pieces = [new byte[2_900_000]] })),
            ("too short, fax", TiffSample.Write(rgb with { Bits = 1, Samples = 1, Meaning = 0, Packing = TiffPage.Fax4, Pieces = [new byte[990]] })),
            ("too short, fax by row", TiffSample.Write(rgb with { Bits = 1, Samples = 1, Meaning = 0, Packing = TiffPage.Fax3, Pieces = [new byte[37_000]] })),
            ("no data", Shared(rgb with { Rows = 1, Packing = TiffPage.Lzw }, [], Side)),
            ("tiles of one pixel", Shared(rgb with { Tile = (1, 1) }, [1, 2, 3], 1000)),
            ("tiles of no size", Shared(rgb with { Tile = (16, 0) }, [1, 2, 3], 1000)),
            ("a tile larger than any picture", TiffSample.Write(rgb with { Tile = (1 << 20, 1 << 20), Pieces = [zeros] })),
            ("rows of no height", TiffSample.Write(rgb with { Pieces = [zeros], Tags = [(278, 0)] })),
            ("few strips", Shared(rgb with { Rows = 1 }, new byte[Side * 3], 100)),
        ];
        foreach (var (name, file) in files)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var clock = Stopwatch.StartNew();
            Assert.True(Decode(file) is null, name);
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1_000_000 && clock.ElapsedMilliseconds < 500, $"{name}: {GC.GetAllocatedBytesForCurrentThread() - before} bytes, {clock.ElapsedMilliseconds} ms");
        }
        // Blank pages are small, and good.
        var blank = new TiffSample(Side, Side, (_, _, _) => 0) { Bits = 1, Samples = 1, Meaning = 0, Packing = TiffPage.Fax4, Pieces = [[.. Enumerable.Repeat((byte)255, Side / 8)]] };
        Assert.True(Decode(TiffSample.Write(blank))!.Rgba.AsSpan().IndexOfAnyExcept((byte)255) < 0);
    }

    /// <summary>Only a corner of a tile may lie in the page, but all of it has to be unpacked.</summary>
    [Fact]
    public void Tiles_far_larger_than_the_page_are_turned_away()
    {
        TiffSample narrow = new(1, 16_384, (_, _, _) => 0) { Bits = 16, Samples = 8, Packing = TiffPage.Lzw, Tile = (65_536, 4096) }, dot = new(1, 1, (_, _, _) => 0) { Meaning = TiffPage.Luma, Packing = TiffPage.Jpeg, Tile = (65_520, 65_520) };
        // As Skia writes it, but progressive, and with a size it does not have.
        var photo = Kadr.Tests.Samples.Progressive();
        var frame = photo.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC2]);
        (photo[frame + 5], photo[frame + 6], photo[frame + 7], photo[frame + 8]) = (0xFF, 0xF0, 0xFF, 0xF0);
        foreach (var file in new[] { TiffSample.Write(narrow with { Pieces = [.. Enumerable.Repeat(new byte[2_000_000], 4)] }), TiffSample.Write(dot with { Pieces = [[.. photo, .. new byte[9_000_000]]] }) })
        {
            var (before, clock) = (GC.GetAllocatedBytesForCurrentThread(), Stopwatch.StartNew());
            Assert.Null(Decode(file, 64_000_000, out var missing));
            Assert.Equal("tiles far larger than the page", missing);
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1_000_000 && clock.ElapsedMilliseconds < 500);
        }
        // What the caller allows holds for the JPEG in a tile as well, but the usual tiles are read whatever it is.
        foreach (var (side, most, read) in new[] { (256, 1, true), (512, 1, true), (1024, 1, false), (1024, 2_000_000, true) })
            foreach (var packing in new[] { TiffPage.Jpeg, TiffPage.Lzw })
            {
                var small = new TiffSample(1, 1, (_, _, _) => 128) { Samples = 1, Meaning = TiffPage.Black, Packing = packing, Tile = (side, side) };
                Assert.Equal(read || packing != TiffPage.Jpeg, Decode(TiffSample.Write(small), most, out _) is not null);
            }
        // The largest tiles that are no larger than the page.
        var half = new TiffSample(2100, 2100, (x, y, _) => x * y >> 8 & 255) { Samples = 1, Meaning = TiffPage.Black, Packing = TiffPage.Deflate, Tile = (2096, 2096) };
        Assert.Equal(half.Expected(), Decode(TiffSample.Write(half))!.Rgba);
    }

    /// <summary>Data that say nothing again and again, up to the largest file, and the smallest tiles there may be.</summary>
    [Fact]
    public void Empty_words_do_not_take_long()
    {
        const int Side = 2000;
        var rgb = new TiffSample(Side, Side, (_, _, _) => 0);
        var fax = rgb with { Bits = 1, Samples = 1, Meaning = 0 };
        var much = 28 * 1024 * 1024;
        byte[] stored = [0x78, 1, .. Repeated([0, 0, 0, 255, 255])];
        // White of no length, black of no length: 18 bits, so the pattern comes back after nine bytes.
        var nothing = Repeated([.. string.Concat(Enumerable.Repeat("001101010000110111", 4)).Chunk(8).Select(bits => Convert.ToByte(new string(bits), 2))]);
        foreach (var (name, sample, piece) in new[]
        {
            ("PackBits", rgb with { Packing = TiffPage.PackBits }, Repeated([128])), ("LZW", rgb with { Packing = TiffPage.Lzw }, Repeated([0x80, 0x40, 0x20, 0x10, 0x08, 0x04, 0x02, 0x01, 0x00])), ("Deflate", rgb with { Packing = TiffPage.Deflate }, stored),
            ("fax", fax with { Packing = TiffPage.FaxRows }, nothing), ("fax, zeros", fax with { Packing = TiffPage.Fax3 }, new byte[much]),
            ("fax, no marks", fax with { Packing = TiffPage.Fax3 }, nothing), ("fax, marks", fax with { Packing = TiffPage.Fax3 }, Repeated([.. nothing.AsSpan(0, much / 100), 0, 0, 1])),
        })
            foreach (var count in new[] { 1, 40 })
            {
                var file = Shared(sample with { Rows = Side / count }, piece, count);
                var clock = Stopwatch.StartNew();
                Assert.Null(Decode(file));
                Assert.True(clock.Elapsed.TotalSeconds < 5, $"{name}, {count}: {clock.Elapsed}");
                TestContext.Current.TestOutputHelper?.WriteLine($"{name}, {count}: {clock.ElapsedMilliseconds} ms");
            }
        // The most pieces there may be, all of them good.
        foreach (var packing in new[] { TiffPage.Deflate, TiffPage.Lzw, TiffPage.Jpeg })
        {
            var tiles = new TiffSample(16 * 390, 16 * 250, (_, _, _) => 0) { Samples = 1, Meaning = 1, Packing = packing, Tile = (16, 16) };
            var piece = packing == TiffPage.Jpeg ? tiles.Photo(0, 0, 16, 16, 0) : (tiles with { Width = 16, Height = 16 }).Pack(false)[0];
            var file = TiffSample.Write(tiles with { Pieces = [.. Enumerable.Repeat(piece, 390 * 250)] });
            var clock = Stopwatch.StartNew();
            Assert.NotNull(Decode(file));
            TestContext.Current.TestOutputHelper?.WriteLine($"97,500 tiles, packing {packing}, {file.Length / 1_000_000} MB: {clock.ElapsedMilliseconds} ms");
            Assert.InRange(clock.Elapsed.TotalSeconds, 0, 20);
        }

        // The reset of LZW, 256 in nine bits, comes back after nine bytes as well.
        byte[] Repeated(byte[] pattern)
        {
            var piece = new byte[much / pattern.Length * pattern.Length];
            for (var i = 0; i < piece.Length; i++) piece[i] = pattern[i % pattern.Length];
            return piece;
        }
    }

    /// <summary>One piece of data that every strip or tile points to.</summary>
    private static byte[] Shared(TiffSample sample, byte[] piece, int count)
    {
        var file = TiffSample.Write(sample with { Pieces = [piece, .. Enumerable.Repeat(Array.Empty<byte>(), count - 1)] });
        var table = new TiffFile(file);
        var page = TiffPages.Of(file).First;
        var (places, lengths) = (table.Find(page, sample.Tile.Width > 0 ? 324 : 273), table.Find(page, sample.Tile.Width > 0 ? 325 : 279));
        for (var i = 0; i < count && count > 1; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(places.At + i * 4), 8);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(lengths.At + i * 4), piece.Length);
        }
        return file;
    }
}
