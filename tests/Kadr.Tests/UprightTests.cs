using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Kadr.Codecs;
using Kadr.Documents;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Pages with text drawn here, turned by quarters.</summary>
public sealed class UprightTests
{
    private const string Text = """
        PARAGON FISKALNY 000123
        Sklep przy ulicy Kwiatowej 7
        2026-12-31 14:05 kasa 2

        Chleb razowy krojony   7,49
        Mleko pasteryzowane    4,35
        Jabłka lekkie 1,2 kg   5,80
        Herbata zielona       12,99
        Papier do drukarki    24,50

        SUMA PLN              55,13
        Karta kredytowa       55,13
        Dziękujemy i zapraszamy
        ponownie do sklepu
        """;

    private static readonly ConcurrentDictionary<string, SKBitmap> Pages = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, 1), InlineData(1, 1), InlineData(2, 1), InlineData(3, 1)]
    [InlineData(1, 6), InlineData(2, 3), InlineData(3, 8), InlineData(1, 5)] // the camera has its own idea of which way up
    public void A_page_turned_by_quarters_comes_out_upright(int turned, ushort orientation)
    {
        var document = new PhotoDocument { Upright = true, Straighten = false, EvenLight = false, Sharpen = false };
        var request = new PhotoRequest { Output = PhotoOutput.Png, Document = document };
        var file = File(Stored(Turned(Page(Text), turned), orientation), orientation);
        var done = Done(file, request);
        Assert.Equal((4 - turned) % 4 * 90, done.DocumentTurn);
        // Nothing but the way up has changed.
        Assert.Equal(Pixels(Done(file, request with { Document = document with { Upright = false } })), Pixels(done.Bytes, turned));
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2), InlineData(3)]
    public void A_sheet_on_a_table_comes_out_upright(int turned)
    {
        var file = File(Turned(OnTable(), turned));
        var done = Done(file, new() { Width = 700, Output = PhotoOutput.Png, Document = new() { Upright = true } });
        Assert.NotNull(done.Sheet);
        Assert.Equal((4 - turned) % 4 * 90, done.DocumentTurn);
        Assert.Equal(700, done.Width);
        // The corners are still told as they lie in the photo.
        Assert.Equal(Photo.FindSheet(file, cancellationToken: Token), done.Sheet);
        var upright = Done(File(OnTable()), new() { Width = 700, Output = PhotoOutput.Png, Document = new() { Upright = true } });
        Assert.InRange(done.Height, upright.Height - 3, upright.Height + 3);
        using var one = SKBitmap.Decode(done.Bytes);
        using var other = SKBitmap.Decode(upright.Bytes);
        double off = 0;
        var rows = Math.Min(done.Height, upright.Height);
        for (var y = 0; y < rows; y++) for (var x = 0; x < 700; x++) off += Math.Abs(one.GetPixel(x, y).Green - other.GetPixel(x, y).Green);
        Assert.InRange(off / rows / 700, 0, 6);
    }

    [Fact]
    public void Sizes_and_places_are_those_of_the_upright_page()
    {
        var (upright, aside) = (File(Page(Text)), File(Turned(Page(Text), 1)));
        var document = new PhotoDocument { Upright = true, Straighten = false };
        var logo = new PhotoOverlay(Samples.Encode(Samples.Quarters(60, 30), SKEncodedImageFormat.Png)) { Place = new(1, 0), Size = 0.2 };
        foreach (var request in new PhotoRequest[]
        {
            new() { Width = 300 }, new() { Height = 300 }, new() { Width = 700, Height = 700 }, new() { Width = 200, Height = 100, Fit = PhotoFit.Cover }, new() { Width = 300, Height = 200, Fit = PhotoFit.Pad, Background = PhotoColor.White },
            new() { Overlay = logo }, new() { Width = 400, Overlay = logo }, new() { Width = 200, Height = 200, Fit = PhotoFit.Smart },
        })
        {
            var (one, other) = (Done(upright, request with { Output = PhotoOutput.Png, Document = document }), Done(aside, request with { Output = PhotoOutput.Png, Document = document }));
            Assert.Equal((0, 270), (one.DocumentTurn, other.DocumentTurn));
            Assert.Equal((one.Width, one.Height), (other.Width, other.Height));
            Same(one, other, request.ToString());
        }
        // The place to keep is told in the photo, where the first line stands on its side.
        var top = new PhotoRequest { Width = 300, Height = 60, Fit = PhotoFit.Cover, Output = PhotoOutput.Png, Document = document };
        Same(Done(upright, top with { Focus = new(0.3, 0.1) }), Done(aside, top with { Focus = new(0.9, 0.3) }), "focus");

        static void Same(PhotoResult.Done one, PhotoResult.Done other, string what)
        {
            var (a, b) = (Pixels(one), Pixels(other));
            var off = 0L;
            for (var i = 0; i < a.Length; i++) off += Math.Abs(a[i] - b[i]);
            Assert.True(off < a.Length, $"{what}: {off / (double)a.Length}"); // resized the other way round first, so a step or so here and there
        }
    }

    [Theory, InlineData("blank"), InlineData("drawing"), InlineData("table"), InlineData("noise"), InlineData("bars")]
    public void Without_text_nothing_is_turned(string what)
    {
        for (var turned = 0; turned < 4; turned++)
        {
            var file = File(Turned(Plain(what), turned));
            var request = new PhotoRequest { Output = PhotoOutput.Png, Document = new() { Upright = true } };
            var done = Done(file, request);
            Assert.Equal(0, done.DocumentTurn);
            Assert.Equal(Done(file, request with { Document = new() { Upright = false } }).Bytes, done.Bytes);
        }
    }

    [Fact]
    public void It_is_not_done_unless_asked_for()
    {
        var file = File(Turned(Page(Text), 2));
        var done = Done(file, new() { Output = PhotoOutput.Png, Document = new() });
        Assert.Equal(0, done.DocumentTurn);
        Assert.Equal(0, Done(file, new() { Output = PhotoOutput.Png }).DocumentTurn);
    }

    [Fact]
    public void Several_at_once_are_the_same_as_each_alone()
    {
        var file = File(Turned(OnTable(), 3));
        PhotoRequest[] requests =
        [
            new() { Width = 100, Document = new() { Upright = true } }, new() { Width = 300, Document = new() { Upright = true, Straighten = false } }, new() { Width = 200, Height = 200, Fit = PhotoFit.Cover, Document = new() { Upright = true } },
            new() { Document = new() { Upright = true } }, new() { Width = 100, Document = new() { Upright = false } },
        ];
        var together = Photo.ProcessMany(file, requests, cancellationToken: Token);
        for (var i = 0; i < requests.Length; i++)
        {
            var (alone, one) = (Done(file, requests[i]), Assert.IsType<PhotoResult.Done>(together[i]));
            Assert.Equal((alone.DocumentTurn, alone.Width, alone.Height), (one.DocumentTurn, one.Width, one.Height));
            Assert.Equal(alone.Bytes, one.Bytes);
        }
        Assert.Equal([90, 90, 90, 0], new[] { 0, 2, 3, 4 }.Select(i => ((PhotoResult.Done)together[i]).DocumentTurn));
    }

    [Fact]
    public void A_small_picture_lies_as_the_large_one_does()
    {
        // At these blur levels the decision is sensitive to the size used to analyse the page.
        using var page = Turned(Page(Text), 1);
        var smooth = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        foreach (var size in new[] { 0.133, 0.128, 0.124, 0.122 })
        {
            using var small = page.Resize(new SKImageInfo((int)(page.Width * size), (int)(page.Height * size), page.ColorType, page.AlphaType), smooth);
            using var large = small.Resize(new SKImageInfo(1980, 1400, page.ColorType, page.AlphaType), smooth);
            var requests = new[] { 1400, 1100, 900, 300 }.Select(width => new PhotoRequest { Width = width, Quality = 30, Output = PhotoOutput.Jpeg, Document = new() { Upright = true, Straighten = false } }).ToArray();
            var file = File(large);
            var results = Photo.ProcessMany(file, requests, cancellationToken: Token);
            var reversed = Photo.ProcessMany(file, requests.AsEnumerable().Reverse(), cancellationToken: Token);
            var turns = Assert.Single(results.Select(r => Assert.IsType<PhotoResult.Done>(r).DocumentTurn).Distinct());
            for (var i = 0; i < requests.Length; i++)
            {
                var other = Assert.IsType<PhotoResult.Done>(reversed[^(i + 1)]);
                Assert.Equal(turns, other.DocumentTurn);
                Assert.Equal(Assert.IsType<PhotoResult.Done>(results[i]).Bytes, other.Bytes);
            }
            Assert.Equal(turns, Done(file, requests[0]).DocumentTurn);
            Assert.Equal(turns, Done(file, requests[^1]).DocumentTurn);
        }
    }

    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true), InlineData(true, true)]
    public void An_oversized_frame_is_refused_before_reading_the_sheet(bool straighten, bool upright)
    {
        using var sample = Samples.Rough(160, 120);
        var file = File(sample);
        var incomplete = file.AsSpan(0, file.Length / 2);
        var request = new PhotoRequest { Fit = PhotoFit.Pad, Width = 301, Height = 220, Document = new() { Straighten = straighten, Upright = upright } };
        var results = Photo.ProcessMany(incomplete, [request, request with { Width = 300 }], new() { MaxSide = 300 }, Token);
        Assert.Equal(PhotoRejection.OutputTooLarge, Assert.IsType<PhotoResult.Rejected>(results[0]).Reason);
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(results[1]).Reason);
        var tooWide = Photo.Process(incomplete, request with { Width = 16_384, Output = PhotoOutput.WebP }, cancellationToken: Token);
        Assert.Equal(PhotoRejection.OutputTooLarge, Assert.IsType<PhotoResult.Rejected>(tooWide).Reason);
    }

    [Fact]
    public void The_first_background_does_not_decide_the_direction_of_the_text()
    {
        using var page = Turned(Page(Text), 1);
        var bytes = page.Bytes;
        for (var i = 0; i < bytes.Length; i += 4)
            if (bytes[i] > 100) bytes[i + 3] = 0;
        var pixels = new PhotoPixels(bytes, page.Width, page.Height, PhotoPixelFormat.Rgba);
        var white = new PhotoRequest { Width = 300, Background = PhotoColor.White, Document = new() { Upright = true, Straighten = false } };
        var ink = white with { Background = new(40, 40, 48) };
        var first = Photo.ProcessMany(pixels, [ink, white], cancellationToken: Token);
        var second = Photo.ProcessMany(pixels, [white, ink], cancellationToken: Token);
        for (var i = 0; i < 2; i++)
        {
            var a = Assert.IsType<PhotoResult.Done>(first[i]);
            var b = Assert.IsType<PhotoResult.Done>(second[1 - i]);
            Assert.Equal(270, a.DocumentTurn);
            Assert.Equal(a.DocumentTurn, b.DocumentTurn);
            Assert.Equal(a.Bytes, b.Bytes);
        }
    }

    [Fact]
    public void The_answer_is_the_same_on_every_processor()
    {
        // Run with DOTNET_EnableHWIntrinsic=0 and on other processors, this must not change to the last bit. New weights change it.
        var seen = Upright.See(new(900, 1100, Page(Text).Bytes), Token);
        Assert.InRange(seen.Across.Length, 15, 64);
        Assert.Equal("FBE815B62D610B46", Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(seen.Across.AsSpan())))[..16]);
    }

    [Fact]
    public void The_weights_are_whole()
    {
        using var stream = typeof(Photo).Assembly.GetManifestResourceStream("Kadr.Upright.bin")!;
        var file = new byte[stream.Length];
        stream.ReadExactly(file);
        Assert.InRange(file.Length, 1000, 30_000);
        Assert.InRange(file[0], 2, 8);
        var (at, from, height) = (1 + file[0] * 2, 1, 24);
        for (var layer = 0; layer < file[0]; layer++)
        {
            var (to, step) = (file[1 + layer * 2], file[2 + layer * 2]);
            Assert.True(to > 0 && step is 1 or 2, $"layer {layer}: {to}, {step}");
            for (var plane = 0; plane < to; plane++)
            {
                Strengths(from * 9, $"layer {layer}, plane {plane}");
                Assert.True(float.IsFinite(Number()));
            }
            (from, height) = (to, height / step);
        }
        Strengths(from * height, "the sum");
        Assert.Equal(file.Length, at);
        // Text one way up speaks for it, the other way up against it, and none says nothing.
        var page = Page(Text);
        Assert.Equal(0, Upright.Turns(new(page.Width, page.Height, page.Bytes), Token));
        Assert.Equal(2, Upright.Turns(new(page.Width, page.Height, Turned(page, 2).Bytes), Token));
        Assert.Null(Upright.Turns(new(page.Width, page.Height, Plain("drawing").Bytes), Token));

        float Number() => BitConverter.ToSingle(file, (at += 4) - 4);

        void Strengths(int count, string where)
        {
            Assert.True(Number() is > 0 and < 100, where);
            Assert.True(file.AsSpan(at, count).ContainsAnyExcept((byte)0), where);
            at += count;
        }
    }

    [Fact]
    public void Any_size_will_do()
    {
        foreach (var (width, height) in new[] { (1, 1), (1, 3000), (3000, 1), (32, 33), (33, 33), (34, 70), (2000, 40) })
        {
            using var rough = Samples.Rough(width, height);
            Assert.Null(Upright.Turns(new(width, height, rough.Bytes), Token));
        }
    }

    [Theory, InlineData(5, 2, 0), InlineData(2, 5, 0), InlineData(2, 5, 3)]
    public void A_strip_full_of_dashes_does_not_hold_it_up(int wide, int high, int shift)
    {
        // Every dash could be a letter, and each has thousands of others beside it.
        var (width, height) = (33, 30_303);
        var rgba = new byte[width * height * 4];
        rgba.AsSpan().Fill(255);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (x % (wide + 1) < wide && (y + x / (wide + 1) % 2 * shift) % (high + 1) < high) rgba.AsSpan((y * width + x) * 4, 3).Clear();
        var strip = new Pixels(width, height, rgba);
        foreach (var page in new[] { strip, Turn.Upright(strip, 6) })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Null(Upright.Turns(page, Token));
            Assert.InRange(watch.Elapsed.TotalSeconds, 0, 5); // a third of a second on a laptop
        }
    }

    private static PhotoResult.Done Done(byte[] file, PhotoRequest request) => Assert.IsType<PhotoResult.Done>(Photo.Process(file, request, cancellationToken: Token));

    private static byte[] File(SKBitmap picture, ushort orientation = 1) => orientation == 1 ? Samples.Encode(picture, SKEncodedImageFormat.Png) : Samples.WithExif(Samples.Encode(picture, SKEncodedImageFormat.Jpeg, 95), orientation);

    private static byte[] Pixels(PhotoResult.Done done) => Pixels(done.Bytes, 0);

    /// <summary>The pixels of a file, turned clockwise.</summary>
    private static byte[] Pixels(byte[] file, int turns)
    {
        using var picture = SKBitmap.Decode(file, new SKImageInfo(0, 0, SKColorType.Rgba8888, SKAlphaType.Unpremul) is var info && SKBitmap.DecodeBounds(file) is var size ? info.WithSize(size.Width, size.Height) : default);
        return Turned(picture, turns).Bytes;
    }

    private static SKBitmap Turned(SKBitmap picture, int turns) => turns == 0 ? picture : Bitmap(Turn.Upright(new Pixels(picture.Width, picture.Height, picture.Bytes), turns switch { 1 => 6, 2 => 3, _ => 8 }));

    private static SKBitmap Stored(SKBitmap picture, ushort orientation) =>
        orientation == 1 ? picture : Bitmap(Turn.Upright(new Pixels(picture.Width, picture.Height, picture.Bytes), orientation switch { 6 => 8, 8 => 6, _ => orientation }));

    private static SKBitmap Bitmap(Pixels pixels)
    {
        var picture = new SKBitmap(new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Marshal.Copy(pixels.Rgba, 0, picture.GetPixels(), pixels.Rgba.Length);
        return picture;
    }

    /// <summary>The page in the middle of a dark table.</summary>
    private static SKBitmap OnTable() => Pages.GetOrAdd("table", _ =>
    {
        var page = Page(Text);
        var photo = new SKBitmap(new SKImageInfo(1200, 1400, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        photo.Erase(new(70, 55, 45));
        for (var y = 0; y < page.Height; y++) for (var x = 0; x < page.Width; x++) photo.Put(x + 140, y + 160, page.GetPixel(x, y));
        return photo;
    });

    private static SKBitmap Page(string text) => Pages.GetOrAdd(text, _ =>
    {
        var page = Paper();
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var line = 0; line < lines.Length; line++)
            for (var i = 0; i < lines[line].Length; i++)
            {
                if (!Letters.TryGetValue(lines[line][i], out var columns)) continue;
                for (var column = 0; column < 5; column++)
                    for (var row = 0; row < 8; row++)
                        if ((columns >> (4 - column) * 8 >> row & 1) != 0) Fill(page, 60 + i * 27 + column * 4, 70 + line * 66 + row * 5, 4, 5);
            }
        return page;
    });

    [Fact]
    public void A_small_page_will_do() =>
        Assert.Equal([0, 0, 270, 180, 90], Small().Select(file => Done(file, new() { Width = 50, Document = new() { Upright = true } }).DocumentTurn));

    /// <summary>A page that is just large enough to be read, lying each of the four ways, in four formats.</summary>
    internal static byte[][] Small()
    {
        var page = Page(Text);
        using var small = page.Resize(new SKImageInfo(page.Width * 2 / 5, page.Height * 2 / 5, page.ColorType, page.AlphaType), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return [Samples.Encode(small, SKEncodedImageFormat.Png), File(Stored(small, 6), 6), Samples.Encode(Turned(small, 1), SKEncodedImageFormat.Jpeg), Samples.Encode(Turned(small, 2), SKEncodedImageFormat.Webp), Samples.Encode(Turned(small, 3), SKEncodedImageFormat.Png)];
    }

    private static SKBitmap Paper()
    {
        var page = new SKBitmap(new SKImageInfo(900, 1100, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        page.Erase(new(238, 236, 230));
        return page;
    }

    private static void Fill(SKBitmap page, int left, int top, int width, int height)
    {
        for (var y = top; y < Math.Min(top + height, page.Height); y++) for (var x = left; x < Math.Min(left + width, page.Width); x++) page.Put(x, y, new(40, 40, 48));
    }

    private static SKBitmap Plain(string what)
    {
        var page = Paper();
        var random = new Random(4);
        switch (what)
        {
            case "drawing":
                for (var i = 0; i < 40; i++)
                {
                    var (x, y, radius) = (random.Next(80, 800), random.Next(80, 1000), random.Next(5, 70));
                    for (var angle = 0; angle < 720; angle++) Fill(page, (int)(x + radius * Math.Cos(angle / 114.6)), (int)(y + radius * Math.Sin(angle / 114.6)), 3, 3);
                }
                break;
            case "table":
                for (var y = 100; y <= 1000; y += 45) Fill(page, 100, y, 700, 3);
                for (var x = 100; x <= 800; x += 140) Fill(page, x, 100, 3, 903);
                break;
            case "noise":
                for (var i = 0; i < 6000; i++) Fill(page, random.Next(900), random.Next(1100), random.Next(1, 9), random.Next(1, 9));
                break;
            case "bars":
                for (int x = 100, thick; x < 800; x += thick + random.Next(3, 12)) Fill(page, x, 400, thick = random.Next(3, 12), 200);
                break;
        }
        return page;
    }

    /// <summary>Letters of 5×8 dots, a byte for each column with the upper dot lowest.</summary>
    private static readonly Dictionary<char, long> Letters = new()
    {
        ['0'] = 0x3E5149453E, ['1'] = 0x00427F4000, ['2'] = 0x4261514946, ['3'] = 0x2141454B31, ['4'] = 0x1814127F10, ['5'] = 0x2745454539, ['6'] = 0x3C4A494930, ['7'] = 0x0171090503, ['8'] = 0x3649494936, ['9'] = 0x064949291E,
        ['A'] = 0x7E1111117E, ['B'] = 0x7F49494936, ['C'] = 0x3E41414122, ['D'] = 0x7F4141221C, ['F'] = 0x7F09090901, ['G'] = 0x3E4149497A, ['H'] = 0x7F0808087F, ['I'] = 0x00417F4100, ['J'] = 0x2040413F01, ['K'] = 0x7F08142241, ['L'] = 0x7F40404040,
        ['M'] = 0x7F020C027F, ['N'] = 0x7F0408107F, ['O'] = 0x3E4141413E, ['P'] = 0x7F09090906, ['R'] = 0x7F09192946, ['S'] = 0x4649494931, ['U'] = 0x3F4040403F, ['Y'] = 0x0708700807, ['a'] = 0x2054545478, ['b'] = 0x7F48444438, ['c'] = 0x3844444420,
        ['d'] = 0x384444487F, ['e'] = 0x3854545418, ['g'] = 0x18A4A4A47C, ['h'] = 0x7F08040478, ['i'] = 0x00447D4000, ['j'] = 0x4080847D00, ['k'] = 0x7F10284400, ['l'] = 0x00417F4000, ['m'] = 0x7C04180478, ['n'] = 0x7C08040478, ['o'] = 0x3844444438,
        ['p'] = 0xFC24242418, ['r'] = 0x7C08040408, ['s'] = 0x4854545420, ['t'] = 0x043F444020, ['u'] = 0x3C4040207C, ['w'] = 0x3C4030403C, ['y'] = 0x1CA0A0A07C, ['z'] = 0x4464544C44, ['ł'] = 0x00517F4400, ['ę'] = 0x38545454D8, [','] = 0x0080603000,
        ['-'] = 0x0808080808, [':'] = 0x0036360000,
    };
}
