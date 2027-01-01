using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>The WebP files we write, read back by our decoder and by Skia as the judge.</summary>
public sealed class WebPWriterTests
{
    [Fact]
    public void Too_many_small_blocks_for_the_format_become_whole_ones()
    {
        // The real limit is half a megabyte, which takes some forty megapixels to reach.
        using var bitmap = Samples.Rough(160, 120);
        var picture = new Pixels(160, 120, bitmap.GetPixelSpan().ToArray());
        var usual = Vp8Writer.Encode(picture, 92, TestContext.Current.CancellationToken)!;
        int Modes(byte[] body) => (body[0] | body[1] << 8 | body[2] << 16) >> 5;
        var most = Modes(usual) - 1;
        var whole = Vp8Writer.Encode(picture, 92, TestContext.Current.CancellationToken, most)!;
        // One byte more than needed is enough. Far below, the first attempt ends early, and nothing else changes.
        Assert.Equal(usual, Vp8Writer.Encode(picture, 92, TestContext.Current.CancellationToken, Modes(usual) + 1));
        foreach (var less in new[] { Modes(usual), Modes(whole) + (Modes(usual) - Modes(whole)) / 2, Modes(whole) + 1 })
            Assert.Equal(whole, Vp8Writer.Encode(picture, 92, TestContext.Current.CancellationToken, less));
        Assert.InRange(Modes(whole), 1, most);
        Assert.Null(Vp8Writer.Encode(picture, 92, TestContext.Current.CancellationToken, 10));
        byte[] file = [.. "RIFF"u8, .. Length(whole.Length + (whole.Length & 1) + 12), .. "WEBPVP8 "u8, .. Length(whole.Length), .. whole, .. new byte[whole.Length & 1]];
        var back = WebP.Decode(file)!;
        Assert.Equal(CorpusTests.BySkia(file).Rgba, back.Rgba);
        Assert.InRange(back.Rgba.Zip(picture.Rgba, (a, b) => Math.Abs(a - b)).Average(), 0, 8);

        static byte[] Length(int value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16), 0];
    }

    [Fact]
    public void All_small_guesses_at_once_are_those_of_the_decoder()
    {
        var random = new Random(11);
        var plane = new byte[5 * 32];
        Span<System.Runtime.Intrinsics.Vector128<byte>> all = stackalloc System.Runtime.Intrinsics.Vector128<byte>[10];
        for (var round = 0; round < 500; round++)
        {
            if (round % 5 == 0) for (var i = 0; i < plane.Length; i++) plane[i] = (byte)(random.Next(2) * 255); else random.NextBytes(plane);
            const int At = 32 + 8;
            Vp8Writer.PredictAll(plane, At, 32, all);
            for (var mode = 0; mode < 10; mode++)
            {
                Vp8.PredictSmall(plane, At, 32, mode);
                for (var i = 0; i < 16; i++) Assert.Equal(plane[At + i / 4 * 32 + i % 4], all[mode][i]);
            }
        }
    }

    private static readonly string? Corpus = Environment.GetEnvironmentVariable("KADR_CORPUS");

    [Fact]
    public void Lossless_files_read_back_exactly_in_both_decoders()
    {
        var random = new Random(7);
        foreach (var colours in new[] { 1, 2, 3, 4, 5, 16, 17, 256, 257, 100_000 })
            foreach (var opaque in new[] { true, false })
                foreach (var (width, height) in new[] { (1, 1), (1, 9), (9, 1), (7, 5), (17, 16), (33, 20), (300, 40) })
                {
                    var set = Enumerable.Range(0, colours).Select(_ => (uint)random.NextInt64(1L << 32) | (opaque ? 0xFF000000 : 0)).ToArray();
                    Same(new(width, height, Fill(width, height, _ => set[random.Next(colours)])), $"{colours} colours, {width}×{height}, opaque: {opaque}");
                }
    }

    [Fact]
    public void Lossless_files_hold_repeats_slopes_and_long_stretches()
    {
        var random = new Random(3);
        var tile = Enumerable.Range(0, 4096).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();
        foreach (var (width, height) in new[] { (640, 90), (5, 3000), (129, 129), (3, 3) })
        {
            Same(new(width, height, Fill(width, height, i => 0xFF336699)), "one colour");
            Same(new(width, height, Fill(width, height, i => tile[i % width % 61 + i / width % 61 * 61])), "tiles");
            Same(new(width, height, Fill(width, height, i => 0xFF000000 | (uint)(i % width * 255 / width) << 16 | (uint)(i / width * 255 / height) << 8 | (uint)(i % width + i / width) % 256)), "slope");
            Same(new(width, height, Fill(width, height, i => i % 97 == 0 ? (uint)random.NextInt64(1L << 32) : 0xFF336699)), "specks");
            Same(new(width, height, Fill(width, height, i => (uint)(1.0 / (1 - random.NextDouble())) << 8)), "very uneven counts");
        }
    }

    [Fact]
    public void Lossless_files_hold_long_repeats_that_break_off_anywhere()
    {
        // Such as screens are made of. The writer passes over the inside of long repeats, so they begin and end at every distance from each other here.
        var random = new Random(13);
        var tile = Enumerable.Range(0, 5000).Select(_ => 0xFF000000 | (uint)random.Next(1 << 24)).ToArray();
        var few = tile[..200];
        foreach (var (width, height) in new[] { (640, 330), (1021, 70), (90, 90) })
            foreach (var rare in new[] { 30, 70, 900, 9000 })
            {
                var (shift, colour) = (0, 0);
                Same(new(width, height, Fill(width, height, _ => random.Next(rare) == 0 ? tile[colour = random.Next(200)] : tile[colour])), $"runs, {rare}");
                Same(new(width, height, Fill(width, height, i => few[(i + (random.Next(rare) == 0 ? ++shift : shift)) % 200])), $"200 colours, {rare}");
                Same(new(width, height, Fill(width, height, i => random.Next(rare) == 0 ? (uint)random.Next() : tile[i % 5000])), $"far repeats, {rare}");
                Same(new(width, height, Fill(width, height, i => random.Next(rare) == 0 ? tile[1] : tile[i % width / 50])), $"columns, {rare}");
            }
    }

    [Fact]
    public void Transparency_is_as_small_as_the_same_picture_in_grey()
    {
        // Slopes with a little noise, and rows of the same letters over and over: the first wants prediction, the second copies.
        const int Width = 700, Height = 500;
        var random = new Random(23);
        var letters = Enumerable.Range(0, 40 * 20).Select(_ => random.Next(256)).ToArray();
        foreach (var (name, level) in new (string, Func<int, int>)[]
        {
            ("slopes", i => i % Width / 4 + i / Width / 9 + random.Next(6)), ("steep", i => (i % Width * 3 + i / Width * 5 & 511) is var v && v > 255 ? 511 - v : (i % Width * 3 + i / Width * 5) & 255),
            ("letters", i => i / Width % 25 < 20 ? letters[i / Width % 25 * 40 + i % Width % 40] : 0), ("noise", _ => random.Next(256)),
        })
        {
            var levels = Enumerable.Range(0, Width * Height).Select(level).ToArray();
            var grey = Vp8LWriter.Encode([.. levels.Select(v => 0xFF000000 | (uint)v * 0x10101)], Width, Height, colour: true, default).Length;
            var clear = Vp8LWriter.Encode([.. levels.Select(v => 0xFF000000 | (uint)v << 8)], Width, Height, colour: false, default).Length;
            Assert.True(clear < grey * 1.02 + 50, $"{name}: {clear} bytes, {grey} in grey");
        }
    }

    [Fact]
    public void Lossless_files_of_what_nearly_repeats_are_small()
    {
        // Many colours, but the same ones again and again. Prediction alone would leave all of it.
        const int Width = 700, Height = 500;
        var random = new Random(17);
        var tile = Enumerable.Range(0, 1000).Select(_ => 0xFF000000 | (uint)random.Next(1 << 24)).ToArray();
        var file = WebP.EncodeLossless(new(Width, Height, Fill(Width, Height, i => i % 1009 == 0 ? tile[random.Next(1000)] : tile[i % 1000])))!;
        Assert.InRange(file.Length, 0, 20_000);
    }

    [Theory, InlineData(0xFFFFFFFF), InlineData(0xFF202428), InlineData(0u)]
    public void A_page_with_a_photo_takes_little_more_than_both_apart(uint paper)
    {
        // Letters repeat, and prediction spoils that. The photo wants prediction. A single way for the whole page takes a quarter more than both.
        const int Width = 900, Height = 600, Left = 611, Top = 77, Wide = 230, High = 170;
        var letters = Page(Width, Height, paper, new Random(29));
        var photo = Photo(Wide, High, new Random(31));
        var page = letters.ToArray();
        for (var i = 0; i < photo.Length; i++) page[(Top + i / Wide) * Width + Left + i % Wide] = photo[i];
        var apart = Same(new(Width, Height, Fill(Width, Height, i => letters[i])), "letters") + Same(new(Wide, High, Fill(Wide, High, i => photo[i])), "photo");
        var together = Same(new(Width, Height, Fill(Width, Height, i => page[i])), "page");
        Assert.True(together < apart * 1.08, $"{together} bytes together, {apart} apart");
    }

    [Fact]
    public void Nothing_is_larger_because_blocks_go_their_own_way()
    {
        // Both look a little like a page with photos: a chart of inks in even fields, and a photo after strong compression, parts of which are even.
        const int Side = 7 * 7 * 8;
        var larger = new List<string>();
        Compare("chart", Side, Side, [.. Enumerable.Range(0, Side * Side).Select(i =>
        {
            var (x, y) = (i % Side / 8, i / Side / 8);
            var (cyan, magenta, yellow, light) = (x % 7 / 6.0, x / 7 / 6.0, y % 7 / 6.0, 1 - y / 7 / 6.0);
            return 0xFF000000 | Ink(1 - cyan * 0.95, light) << 16 | Ink(1 - magenta * 0.9 - cyan * 0.05, light) << 8 | Ink(1 - yellow * 0.85 - magenta * 0.1, light);
        })]);
        for (var seed = 0; seed < 6; seed++)
            foreach (var quality in new[] { 5, 30, 60 })
            {
                var (width, height) = (420 + 30 * seed, 400);
                var photo = Photo(width, height, new Random(seed));
                var soft = WebP.Decode(WebP.EncodeLossy(new(width, height, Fill(width, height, i => photo[i])), quality)!)!.Rgba;
                Compare($"photo {seed}, quality {quality}", width, height, [.. Enumerable.Range(0, width * height).Select(i => 0xFF000000 | (uint)soft[i * 4] << 16 | (uint)soft[i * 4 + 1] << 8 | soft[i * 4 + 2])]);
            }
        // The same photo again is a copy of the first, which has to stay as it is for that: a sheet of them, two with letters below, and a small one on every line.
        foreach (var (photoWidth, photoHeight, across, down, gap) in new[] { (300, 200, 2, 1, 40), (150, 190, 3, 2, 13), (250, 250, 2, 1, 0), (40, 40, 1, 9, 21), (400, 150, 1, 2, 9) })
        {
            var photo = Photo(photoWidth, photoHeight, new Random(photoWidth));
            var (width, height) = (Math.Max(across * (photoWidth + gap) + gap, 420), down * (photoHeight + gap) + gap + 60);
            var page = Page(width, height, 0xFFFFFFFF, new Random(photoHeight));
            for (var y = 0; y < height - 60; y++)
                for (var x = 0; x < across * (photoWidth + gap) + gap; x++)
                {
                    var (left, top) = (x % (photoWidth + gap) - gap, y % (photoHeight + gap) - gap);
                    page[y * width + x] = left >= 0 && top >= 0 ? photo[top * photoWidth + left] : 0xFFFFFFFF;
                }
            Compare($"{across}×{down} the same {photoWidth}×{photoHeight}", width, height, page);
        }
        // Long and narrow, where a part that lies beyond the edge would count as empty paper: some rows of a photo, then marks on a ground that changes.
        foreach (var (width, height) in new[] { (32, 4097), (64, 2049), (96, 1367) })
        {
            var photo = Photo(width, height, new Random(width));
            Compare($"narrow {width}×{height}", width, height, [.. Enumerable.Range(0, width * height).Select(i =>
            {
                var (x, y) = (i % width, i / width);
                var mark = (x % 13 < 3 || x % 17 == 0) && y % 18 is > 4 and < 15 ? 0x141414 : 0xF9F9F9;
                return y % 64 < 7 ? photo[i] : 0xFF000000 | (uint)(mark ^ x / 11 * 223343 + y / 14 * 33) & 0xFFFFFF;
            })]);
        }
        Assert.True(larger.Count == 0, string.Join("; ", larger));

        static uint Ink(double rest, double light) => (uint)Math.Round(255 * Math.Pow(Math.Max(rest, 0), 0.8) * light);

        void Compare(string what, int width, int height, uint[] pixels)
        {
            var whole = Vp8LWriter.Encode([.. pixels], width, height, colour: true, default, byBlocks: false).Length;
            var ours = Vp8LWriter.Encode(pixels, width, height, colour: true, default).Length;
            if (ours > whole * 1.005) larger.Add($"{what}: {ours} bytes instead of {whole}");
        }
    }

    [Fact]
    public void Lossless_files_hold_photos_and_letters_side_by_side_in_every_size()
    {
        var random = new Random(37);
        for (var round = 0; round < 150; round++)
        {
            var (width, height) = (random.Next(1, round % 3 == 0 ? 40 : 330), random.Next(1, round % 3 == 0 ? 40 : 230));
            var page = Page(width, height, round % 4 == 0 ? 0 : 0xFFF4F4F0, random);
            for (var photos = random.Next(4); photos > 0; photos--)
            {
                var (wide, high) = (random.Next(1, width + 1), random.Next(1, height + 1));
                var (left, top, photo) = (random.Next(width - wide + 1), random.Next(height - high + 1), Photo(wide, high, random));
                var veil = random.Next(3) == 0 ? (uint)random.Next(256) << 24 | 0xFFFFFF : uint.MaxValue;
                for (var i = 0; i < photo.Length; i++) page[(top + i / wide) * width + left + i % wide] = photo[i] & veil;
            }
            Same(new(width, height, Fill(width, height, i => page[i])), $"page {round}");
        }
    }

    // Lines of letters with soft edges, the same 26 again and again.
    private static uint[] Page(int width, int height, uint paper, Random random)
    {
        const int Wide = 9, High = 18;
        var letters = Enumerable.Range(0, 26 * Wide * High).Select(_ => random.Next(3) > 0 ? paper : 0xFF000000 | (uint)random.Next(16) * 0x111111).ToArray();
        var page = new uint[width * height];
        Array.Fill(page, paper);
        for (var top = 5; top + High <= height; top += High + 7)
            for (var left = 6; left + Wide <= width - 6; left += Wide)
            {
                if (random.Next(6) == 0) continue;
                var letter = random.Next(26) * Wide * High;
                for (var i = 0; i < Wide * High; i++) page[(top + i / Wide) * width + left + i % Wide] = letters[letter + i];
            }
        return page;
    }

    // Soft waves of light with a little noise.
    private static uint[] Photo(int width, int height, Random random)
    {
        var (a, b, c) = (0.02 + random.NextDouble() / 20, 0.02 + random.NextDouble() / 20, random.NextDouble() * 6);
        return [.. Enumerable.Range(0, width * height).Select(i =>
        {
            var light = 128 + 80 * Math.Sin(i % width * a + c) * Math.Cos(i / width * b);
            return 0xFF000000 | (uint)(light + random.Next(8)) << 16 | (uint)(light * 0.9 + random.Next(8)) << 8 | (uint)(light * 0.7 + 20 + random.Next(8));
        })];
    }

    [Fact]
    public void Lossless_files_hold_repeats_from_as_far_as_the_format_reaches_and_farther()
    {
        const int Width = 1024, Height = 2100;
        var random = new Random(11);
        foreach (var colours in new[] { 200, 100_000 })
            foreach (var rows in new[] { 1000, 1030 }) // a copy reaches back a little less than 1024 rows
            {
                var set = Enumerable.Range(0, colours).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();
                var tile = Enumerable.Range(0, Width * rows).Select(_ => set[random.Next(colours)]).ToArray();
                Same(new(Width, Height, Fill(Width, Height, i => tile[i % tile.Length])), $"{colours} colours, again after {rows} rows");
            }
    }

    [Fact]
    public void A_lossless_photo_takes_little_memory()
    {
        const int Width = 1600, Height = 1200;
        var random = new Random(5);
        var photo = new Pixels(Width, Height, Fill(Width, Height, i => 0xFF000000 | (uint)(i % Width / 9 + random.Next(9)) << 16 | (uint)(i / Width / 6 + random.Next(9)) << 8 | (uint)(100 + random.Next(9))));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var file = WebP.EncodeLossless(photo)!;
        var taken = GC.GetAllocatedBytesForCurrentThread() - before - 5L * file.Length; // the file itself grows by doubling and is copied twice
        Assert.InRange(taken / (Width * Height), 4, 16); // four bytes a pixel are the working copy
    }

    [Fact]
    public void Lossless_files_hold_every_photo_of_the_corpus()
    {
        if (Corpus is null) Assert.Skip("KADR_CORPUS is not set.");
        var files = new[] { "kodak", "pngsuite" }.SelectMany(f => Directory.GetFiles(Path.Combine(Corpus, f), "*.png"));
        Parallel.ForEach(files, new() { MaxDegreeOfParallelism = 4 }, path => { if (Png.Decode(File.ReadAllBytes(path)) is { } picture) Same(picture, Path.GetFileName(path)); });
    }

    [Fact]
    public void Sides_beyond_the_format_give_null()
    {
        Assert.Null(WebP.EncodeLossless(new(16_385, 1, new byte[16_385 * 4])));
        Same(new(16_384, 1, Fill(16_384, 1, i => (uint)i * 77)), "the longest side");
    }

    [Fact]
    public void Lossy_files_look_the_same_in_both_decoders()
    {
        var random = new Random(5);
        foreach (var quality in new[] { 1, 40, 80, 100 })
            foreach (var (width, height) in new[] { (1, 1), (2, 3), (15, 17), (16, 16), (33, 20), (130, 70), (700, 33) })
            {
                Agree(new(width, height, Fill(width, height, i => 0xFF000000 | (uint)random.NextInt64(1L << 24))), quality, "noise");
                Agree(new(width, height, Fill(width, height, i => (i % width / 9 + i / width / 7) % 2 == 0 ? 0xFFFFFFFF : 0xFF000000)), quality, "black and white squares");
                Agree(new(width, height, Fill(width, height, i => 0xFF000000 | (uint)(i % width * 255 / width) << 16 | (uint)(i / width * 255 / height) << 8 | 90)), quality, "slope");
                Agree(new(width, height, Fill(width, height, i => 0xFF2040FF)), quality, "one colour");
            }
    }

    /// <summary>As libwebp writes them. ImageSharp 3.1 refuses a file with transparency or frames in which a lossy picture has an odd length.</summary>
    [Fact]
    public void Lossy_pictures_have_an_even_length()
    {
        var (random, odd, even) = (new Random(8), 0, 0);
        for (var side = 17; side < 57; side++)
        {
            var picture = new Pixels(side, 30, Fill(side, 30, i => (uint)random.Next(40) << 24 | 0xC0000000 | (uint)(i % side * 255 / side) << 8 | 90));
            if ((Vp8Writer.Encode(picture, 80, TestContext.Current.CancellationToken)!.Length & 1) == 0) even++; else odd++;
            Check(WebP.EncodeLossy(picture, 80, TestContext.Current.CancellationToken)!, 1);
            var moving = Kadr.Photo.Process(MotionTests.Gif(side, side, 30, 4), new() { KeepAnimation = true, Background = null }, cancellationToken: TestContext.Current.CancellationToken);
            Check(Assert.IsType<PhotoResult.Done>(moving).Bytes, 0);
        }
        Assert.True(odd > 5 && even > 5, $"{odd} odd, {even} even");

        // One that somebody else wrote with an odd length, kept as it is compressed.
        var body = Vp8Writer.Encode(new(40, 30, Fill(40, 30, i => 0xFF000000 | (uint)i * 77)), 80, TestContext.Current.CancellationToken)!;
        if ((body.Length & 1) == 0) body = [.. body, 0];
        byte[] theirs = [.. "RIFF"u8, .. BitConverter.GetBytes(body.Length + 13), .. "WEBPVP8 "u8, .. BitConverter.GetBytes(body.Length), .. body, 0];
        var kept = Assert.IsType<PhotoResult.Done>(Kadr.Photo.Process(theirs, new() { KeepEncoded = true }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal([.. body, 0], kept.Bytes[20..]);
        Check(kept.Bytes, 1);
        Assert.Equal(CorpusTests.BySkia(theirs).Rgba, CorpusTests.BySkia(kept.Bytes).Rgba);

        static void Check(byte[] file, int least)
        {
            Assert.Equal(file.Length - 8, BitConverter.ToInt32(file, 4));
            Assert.True(Walk(file.AsSpan(12)) >= least);
        }

        static int Walk(ReadOnlySpan<byte> rest)
        {
            var found = 0;
            while (rest.Length > 0)
            {
                var length = BitConverter.ToInt32(rest[4..]);
                if (rest.StartsWith("ANMF"u8)) found += Walk(rest.Slice(24, length - 16));
                if (rest.StartsWith("VP8 "u8))
                {
                    Assert.Equal(0, length & 1);
                    found++;
                }
                rest = rest[(8 + length + (length & 1))..];
            }
            return found;
        }
    }

    [Fact]
    public void Lossy_photos_are_as_small_as_those_of_libwebp()
    {
        if (Corpus is null) Assert.Skip("KADR_CORPUS is not set.");
        var larger = new System.Collections.Concurrent.ConcurrentBag<double>();
        var largerByLook = new System.Collections.Concurrent.ConcurrentBag<double>();
        Parallel.ForEach(Directory.GetFiles(Path.Combine(Corpus, "kodak"), "*.png").Order().Take(8), new() { MaxDegreeOfParallelism = 4 }, path =>
        {
            var photo = Png.Decode(File.ReadAllBytes(path))!;
            using var bitmap = SKBitmap.Decode(path);
            var theirs = Enumerable.Range(4, 17).Select(q => Samples.Encode(bitmap, SKEncodedImageFormat.Webp, q * 5)).Select(f => (Size: Math.Log(f.Length), Back: WebP.Decode(f)!)).Select(t => (t.Size, Noise: Noise(photo, t.Back), Look: Look(photo, t.Back))).ToArray();
            foreach (var quality in new[] { 50, 75, 90 })
            {
                var file = Agree(photo, quality, Path.GetFileName(path));
                var back = WebP.Decode(file)!;
                larger.Add(Math.Log(file.Length) - Size(t => t.Noise, Noise(photo, back)));
                largerByLook.Add(Math.Log(file.Length) - Size(t => t.Look, Look(photo, back)));

                // Their size at the same distance from the original, between the two nearest qualities.
                double Size(Func<(double Size, double Noise, double Look), double> by, double ours)
                {
                    var next = Array.FindIndex(theirs, t => by(t) >= ours);
                    Assert.True(next > 0, $"{path}, quality {quality}: nothing of theirs to compare with");
                    var (a, b) = (theirs[next - 1], theirs[next]);
                    return a.Size + (ours - by(a)) / (by(b) - by(a)) * (b.Size - a.Size);
                }
            }
        });
        Assert.Equal(8 * 3, larger.Count);
        Assert.InRange(Math.Exp(larger.Average()), 0.5, 1.0);
        Assert.InRange(Math.Exp(larger.Max()), 0.5, 1.1);
        Assert.InRange(Math.Exp(largerByLook.Average()), 0.5, 0.98);
        Assert.InRange(Math.Exp(largerByLook.Max()), 0.5, 1.05);
    }

    [Fact]
    public void Lossy_files_keep_transparency_exactly_and_colours_where_they_show()
    {
        var random = new Random(9);
        foreach (var (width, height) in new[] { (1, 1), (17, 5), (64, 48), (200, 131) })
            foreach (var alpha in new Func<int, uint>[] { _ => 0, i => (uint)(i % width * 255 / width), i => (uint)random.Next(256), i => i % width < width / 2 ? 0u : 255 })
            {
                var picture = new Pixels(width, height, Fill(width, height, i => alpha(i) << 24 | 0x4070C0));
                var before = (byte[])picture.Rgba.Clone();
                var back = WebP.Decode(Agree(picture, 90, $"{width}×{height}"))!;
                Assert.Equal(before, picture.Rgba); // what comes in is not touched
                for (var i = 0; i < before.Length; i += 4)
                {
                    Assert.Equal(before[i + 3], back.Rgba[i + 3]);
                    if (before[i + 3] > 0) for (var c = 0; c < 3; c++) Assert.InRange(back.Rgba[i + c], before[i + c] - 6, before[i + c] + 6);
                }
            }
    }

    [Theory, InlineData(0), InlineData(1), InlineData(20)]
    public void What_can_hardly_be_seen_does_not_tint_what_can(int alpha)
    {
        // White with a margin that is almost transparent, once red and once blue. The edge lies in the middle of a square of 2×2 pixels that share one colour.
        const int Width = 128, Height = 80;
        var (red, blue) = (Look(0x0000FF), Look(0xFF0000));
        for (var i = 0; i < red.Length; i += 4)
            if (red[i + 3] == 255) for (var c = 0; c < 3; c++) Assert.InRange(Math.Abs(red[i + c] - blue[i + c]), 0, 3 + alpha / 2);

        byte[] Look(uint margin) => WebP.Decode(WebP.EncodeLossy(new(Width, Height, Fill(Width, Height, i => i % Width is >= 31 and < 97 ? 0xFFFFFFFF : (uint)alpha << 24 | margin)), 90)!)!.Rgba;
    }

    /// <summary>The steps are chosen by what is in the picture. A wide transparent frame around a photo is no part of that.</summary>
    [Theory, InlineData(75), InlineData(92)]
    public void A_transparent_frame_does_not_make_the_photo_in_it_worse(int quality)
    {
        const int Width = 288, Height = 192;
        var random = new Random(715);
        var photo = Fill(Width, Height, _ => 0xFF000000 | (uint)(48 + random.Next(160)) * 0x010101);
        // In the outermost blocks the guesses differ, as they have other neighbours.
        Assert.InRange(Error(128) / Error(0), 0.9, 1.1);

        double Error(int frame)
        {
            var width = Width + 2 * frame;
            var framed = new byte[width * (Height + 2 * frame) * 4];
            for (var y = 0; y < Height; y++) photo.AsSpan(y * Width * 4, Width * 4).CopyTo(framed.AsSpan(((y + frame) * width + frame) * 4));
            var back = WebP.Decode(WebP.EncodeLossy(new(width, Height + 2 * frame, framed), quality, TestContext.Current.CancellationToken)!)!.Rgba;
            double sum = 0;
            for (var y = 16; y < Height - 16; y++)
                for (var x = 16 * 4; x < (Width - 16) * 4; x++) sum += Math.Pow(back[((y + frame) * width + frame) * 4 + x] - photo[y * Width * 4 + x], 2);
            return sum;
        }
    }

    [Fact]
    public void A_lossy_picture_of_which_nothing_is_seen_is_written_too()
    {
        var file = WebP.EncodeLossy(new(33, 17, Fill(33, 17, i => (uint)i * 7919 & 0xFFFFFF)), 75, TestContext.Current.CancellationToken)!;
        Assert.InRange(file.Length, 1, 200);
        var back = WebP.Decode(file)!;
        Assert.Equal((33, 17), (back.Width, back.Height));
        Assert.All(back.Rgba.Where((_, i) => i % 4 == 3), alpha => Assert.Equal(0, alpha));
    }

    [Fact]
    public void Lossy_sides_beyond_the_format_give_null()
    {
        Assert.Null(WebP.EncodeLossy(new(16_384, 1, new byte[16_384 * 4]), 80));
        Agree(new(16_383, 1, Fill(16_383, 1, i => 0xFF000000 | (uint)i * 77)), 80, "the longest side");
    }

    private static double Noise(Pixels a, Pixels b)
    {
        double sum = 0;
        for (var i = 0; i < a.Rgba.Length; i++) sum += (a.Rgba[i] - b.Rgba[i]) * (a.Rgba[i] - b.Rgba[i]);
        return -10 * Math.Log10(sum);
    }

    // SSIM of the green channel over squares of 8×8, on a scale that grows as evenly as decibels.
    private static double Look(Pixels a, Pixels b)
    {
        double all = 0, squares = 0;
        for (var top = 0; top <= a.Height - 8; top += 4)
            for (var left = 0; left <= a.Width - 8; left += 4, squares++)
            {
                double x = 0, y = 0, xx = 0, yy = 0, xy = 0;
                for (var i = 0; i < 64; i++)
                {
                    var at = ((top + i / 8) * a.Width + left + i % 8) * 4 + 1;
                    var (p, q) = (a.Rgba[at], b.Rgba[at]);
                    (x, y, xx, yy, xy) = (x + p / 64.0, y + q / 64.0, xx + p * p / 64.0, yy + q * q / 64.0, xy + p * q / 64.0);
                }
                all += (2 * x * y + 6.5025) * (2 * (xy - x * y) + 58.5225) / ((x * x + y * y + 6.5025) * (xx - x * x + yy - y * y + 58.5225));
            }
        return -10 * Math.Log10(1 - all / squares);
    }

    private static byte[] Agree(Pixels picture, int quality, string what)
    {
        what += $", {picture.Width}×{picture.Height}, quality {quality}";
        var file = WebP.EncodeLossy(picture, quality)!;
        var ours = WebP.Decode(file);
        Assert.True(ours is not null, $"{what}: we refuse our own file");
        var skia = CorpusTests.BySkia(file).Rgba;
        for (var i = 0; i < skia.Length; i++) if (skia[i] != ours.Rgba[i] && skia[i | 3] != 0) Assert.Fail($"{what}: Skia reads something else at {i}");
        return file;
    }

    private static byte[] Fill(int width, int height, Func<int, uint> pixel)
    {
        var rgba = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++) BitConverter.TryWriteBytes(rgba.AsSpan(i * 4), pixel(i));
        return rgba;
    }

    private static int Same(Pixels picture, string what)
    {
        var file = WebP.EncodeLossless(picture)!;
        var ours = WebP.Decode(file);
        Assert.True(ours is not null, $"{what}: we refuse our own file");
        Assert.True(ours.Rgba.AsSpan().SequenceEqual(picture.Rgba), $"{what}: we read something else");
        Assert.True(CorpusTests.BySkia(file).Rgba.AsSpan().SequenceEqual(picture.Rgba), $"{what}: Skia reads something else");
        return file.Length;
    }
}
