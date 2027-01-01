using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Animations. Skia shows every frame of the original and of the result, and both have to look the same at the same time.</summary>
public sealed class MotionTests
{
    private static readonly PhotoRequest Exact = new() { KeepAnimation = true, Output = PhotoOutput.WebPLossless };

    [Fact]
    public void Frames_of_a_gif_agree_with_skia()
    {
        // Every way to leave a frame, frames smaller than the canvas, transparency, palettes of their own, interlaced rows, codes as long as they get.
        for (var seed = 0; seed < 60; seed++) Agrees(Gif(seed, seed % 5 == 0 ? 90 : 23, seed % 5 == 0 ? 70 : 17, 9), 0);
    }

    [Fact]
    public void Frames_of_a_webp_agree_with_skia()
    {
        // Lossy with and without transparency and lossless, laid over the canvas or in place of it. Skia blends with fewer bits.
        for (var seed = 0; seed < 60; seed++) Agrees(WebPOf(seed, 40, 30, 8), 3);
    }

    private static void Agrees(byte[] file, int allowed)
    {
        Assert.True(PhotoHeader.TryRead(file, out var header));
        var (skia, animation) = (BySkia(file), new Animation(header));
        Assert.Equal(skia.Frames.Length, Reel.Of(file, header).Frames);
        foreach (var (expected, milliseconds) in skia.Frames)
        {
            Assert.True(animation.Next(file, default));
            Assert.Equal(Step.Shown(milliseconds), animation.Milliseconds);
            Same(expected, animation.Canvas.Rgba, allowed);
        }
        Assert.False(animation.Next(file, default));
    }

    [Theory, InlineData(PhotoFormat.Gif), InlineData(PhotoFormat.WebP)]
    public void A_lossless_result_shows_what_the_original_did_at_every_moment(PhotoFormat format)
    {
        for (var seed = 0; seed < 40; seed++)
        {
            var file = format == PhotoFormat.Gif ? Gif(seed, 31, 22, 8, plays: seed % 4) : WebPOf(seed, 31, 22, 7, plays: seed % 4);
            Assert.True(PhotoHeader.TryRead(file, out var header));
            var done = Done(file, Exact);
            var (before, after, animation) = (BySkia(file), BySkia(done.Bytes), new Animation(header));
            Assert.Equal((before.Repeats, done.Frames), (after.Repeats, after.Frames.Length));
            Assert.Equal((31, 22), (done.Width, done.Height));
            var (shown, left) = (-1, 0);
            foreach (var _ in before.Frames)
            {
                Assert.True(animation.Next(file, default));
                if (left == 0) left = after.Frames[++shown].Milliseconds;
                Same(animation.Canvas.Rgba, after.Frames[shown].Rgba, 0);
                left -= animation.Milliseconds;
                Assert.True(left >= 0);
            }
            Assert.Equal((after.Frames.Length - 1, 0), (shown, left));
        }
    }

    [Fact]
    public void Every_frame_is_made_as_a_photo_of_it_would_be()
    {
        var file = Scene(120, 90, 6);
        Assert.True(PhotoHeader.TryRead(file, out var header));
        var logo = new PhotoOverlay(Samples.WebP(30, 20, 0, null)) { Size = 0.4 };
        foreach (var request in new PhotoRequest[]
        {
            new() { Width = 57 }, new() { Width = 40, Height = 40, Fit = PhotoFit.Cover }, new() { Width = 40, Height = 40, Fit = PhotoFit.Cover, Focus = new(1, 0.2) }, new() { Crop = new(11, 7, 80, 61), Width = 33 }, new() { Crop = new(11, 7, 80, 61) },
            new() { Width = 50, Height = 70, Fit = PhotoFit.Pad }, new() { Width = 50, Height = 70, Fit = PhotoFit.Pad, Background = new(9, 200, 77) }, new() { Width = 64, Overlay = logo }, new() { Overlay = logo },
        })
        {
            var (moving, animation) = (BySkia(Done(file, request with { KeepAnimation = true, Output = PhotoOutput.WebPLossless }).Bytes), new Animation(header));
            Assert.Equal(6, moving.Frames.Length);
            foreach (var (rgba, _) in moving.Frames)
            {
                Assert.True(animation.Next(file, default));
                Same(CorpusTests.BySkia(Done(Png.Encode(animation.Canvas), request with { Output = PhotoOutput.WebPLossless }).Bytes).Rgba, rgba, 0);
            }
        }
    }

    [Theory, InlineData(1), InlineData(3), InlineData(6), InlineData(8)]
    public void An_animated_webp_is_turned_upright(int orientation)
    {
        var file = WebPOf(4, 40, 30, 5, exif: Samples.BigEndianExif((ushort)orientation));
        Assert.True(PhotoHeader.TryRead(file, out var header));
        foreach (var fit in new[] { PhotoFit.Inside, PhotoFit.Smart })
        {
            var done = Done(file, Exact with { Width = fit == PhotoFit.Smart ? 24 : null, Height = fit == PhotoFit.Smart ? 24 : null, Fit = fit });
            Assert.Equal(fit == PhotoFit.Smart ? (24, 24) : orientation > 4 ? (30, 40) : (40, 30), (done.Width, done.Height));
            if (fit == PhotoFit.Smart) continue;
            var animation = new Animation(header);
            Assert.True(animation.Next(file, default));
            Same(Turn.Upright(animation.Canvas, orientation).Rgba, BySkia(done.Bytes).Frames[0].Rgba, 0);
        }
    }

    [Theory]
    [InlineData(PhotoFit.Inside, 100, false), InlineData(PhotoFit.Inside, 60, false), InlineData(PhotoFit.Smart, 60, false)]
    [InlineData(PhotoFit.Inside, 100, true), InlineData(PhotoFit.Inside, 60, true)]
    public void A_still_background_does_not_tremble(PhotoFit fit, int side, bool blinking)
    {
        // A square goes along the bottom of a rough picture. Somewhere else a hole may open and close, which makes some of the frames transparent and others not. A lossy file
        // has to write everything between the two again then, because nothing laid over a pixel makes it transparent, so that is promised only for a lossless one.
        var file = Scene(100, 100, 12, blinking);
        foreach (var quality in new[] { 30, 80 })
        {
            var done = Done(file, new() { KeepAnimation = true, Width = side, Height = side, Quality = quality, Fit = fit, Output = blinking ? PhotoOutput.WebPLossless : PhotoOutput.WebP });
            Assert.Equal((12, side), (done.Frames, done.Width));
            var frames = BySkia(done.Bytes).Frames;
            for (var i = 0; i < side * (side * 6 / 10); i++) // the square stays below, and the hole on the left
                if (!blinking || i % side >= side / 4) Assert.All(frames, frame => Assert.True(frame.Rgba.AsSpan(i * 4, 4).SequenceEqual(frames[0].Rgba.AsSpan(i * 4, 4))));
        }
    }

    [Theory, InlineData(PhotoOutput.WebP), InlineData(PhotoOutput.WebPLossless)]
    public void Glass_that_stands_still_does_not_become_thicker(PhotoOutput output)
    {
        // Half of the pixels are half transparent and never change. Between them others do, many at a time, so whole squares are written again.
        const int Side = 64;
        var random = new Random(3);
        var pixels = new uint[Side * Side];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (i % Side + i / Side) % 2 == 0 ? 0x80406080 : 0xFF000000 | (uint)random.Next(1 << 24);
        var file = Join(Side, Side, 0, [.. Enumerable.Range(0, 8).Select(_ =>
        {
            for (var i = 0; i < pixels.Length; i++) if (pixels[i] >= 0xFF000000 && i % Side > 6 && random.Next(2) == 0) pixels[i] = 0xFF000000 | (uint)random.Next(1 << 24);
            return (new Step(0, 0, Side, Side, 100, Leaves.Everything, false, true, 0), WebP.Encode(new(Side, Side, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray()), null, out var clear, default)!);
        })]);
        var done = Done(file, new() { KeepAnimation = true, Output = output });
        Assert.Equal(8, done.Frames);
        foreach (var (rgba, _) in BySkia(done.Bytes).Frames) for (var i = 0; i < pixels.Length; i++) Assert.Equal((byte)(pixels[i] >> 24), rgba[i * 4 + 3]);
    }

    [Theory, InlineData(PhotoOutput.WebP), InlineData(PhotoOutput.WebPLossless)]
    public void A_file_says_that_there_is_nothing_around_its_frames(PhotoOutput output)
    {
        var file = GifOf(40, 40, 0, [.. Enumerable.Range(0, 4).Select(k => (new Step(10, 10, 20, 20, 100, Leaves.Everything, true, false, 0), Enumerable.Repeat((byte)k, 400).ToArray()))]);
        var done = Done(file, new() { KeepAnimation = true, Output = output });
        Assert.Equal((4, true), (done.Frames, Photo.Inspect(done.Bytes)!.MayBeTransparent));
        Assert.All(BySkia(done.Bytes).Frames, frame => Assert.Equal((0, 255), ((int)frame.Rgba[3], (int)frame.Rgba[(20 * 40 + 20) * 4 + 3])));
    }

    [Fact]
    public void A_canvas_that_opens_later_is_noticed()
    {
        var numbers = new byte[60 * 60];
        // What was there before the second frame is nothing, and it comes back.
        var file = GifOf(60, 60, 0, [(Whole(Leaves.Nothing), numbers), (Whole(Leaves.WhatWasBefore), numbers), (new(0, 0, 5, 5, 100, Leaves.Everything, true, false, 0), new byte[25])]);
        Assert.True(PhotoHeader.TryRead(file, out var header) && !Reel.Of(file, header).Closed);
        Assert.True(Reel.Of(GifOf(60, 60, 0, [(Whole(Leaves.Nothing), numbers), (Whole(Leaves.Nothing), numbers), (Whole(Leaves.Everything), numbers)]), header).Closed);
    }

    [Fact]
    public void A_hole_that_nothing_announces_does_not_move_the_rest()
    {
        var random = new Random(8);
        var numbers = Enumerable.Range(0, 60 * 60).Select(_ => (byte)random.Next(4)).ToArray();
        // The second frame uses a colour that its palette does not have, which leaves a hole. Nothing in the file announces it.
        var holed = numbers.ToArray();
        for (var i = 0; i < 5; i++) holed[i] = 7;
        List<byte> bytes = [.. GifOf(60, 60, 0, [(Whole(Leaves.Nothing), numbers), (Whole(Leaves.Nothing) with { At = 2 }, holed), (Whole(Leaves.Everything), numbers)])];
        var frame = CollectionsMarshal.AsSpan(bytes).IndexOf((ReadOnlySpan<byte>)[0x2C, 0, 0, 0, 0, 60, 0, 60, 0, 0x82]);
        bytes[frame + 9]--;
        bytes.RemoveRange(frame + 10 + 12, 12);
        for (var i = 0; i < 12; i++) bytes[frame + 10 + i] = bytes[13 + i]; // the same colours as in the others
        var frames = BySkia(Done([.. bytes], Exact with { Width = 37 }).Bytes).Frames;
        Assert.Equal(3, frames.Length);
        Assert.InRange(frames[1].Rgba[3], 0, 200);
        Assert.All(frames, one => Same(frames[0].Rgba[(37 * 8 * 4)..], one.Rgba[(37 * 8 * 4)..], 0));
    }

    private static Step Whole(Leaves after) => new(0, 0, 60, 60, 100, after, true, false, 0);

    [Fact]
    public void The_number_of_frames_is_that_of_the_file_that_comes_out()
    {
        // Lines on paper that becomes darker by two levels at a time. At a low quality that is not worth a frame, in a lossless file it is.
        const int Side = 96;
        var file = Join(Side, Side, 0, [.. Enumerable.Range(0, 3).Select(k => (new Step(0, 0, Side, Side, 100, Leaves.Everything, false, false, 0),
            WebP.Encode(new(Side, Side, [.. Enumerable.Range(0, Side * Side).SelectMany(i => (i % Side % 6 == 0 ? new byte[] { 0, 0, 0, 255 } : [(byte)(240 - k * 2), 240, 240, 255]))]), null, out _, default)!))]);
        foreach (var request in new PhotoRequest[] { new() { Output = PhotoOutput.Auto }, new() { Quality = 95 }, new() { Quality = 60 }, Exact })
        {
            var done = Done(file, request with { KeepAnimation = true });
            Assert.Equal(done.Frames, Photo.Inspect(done.Bytes)!.Frames);
        }
        Assert.Equal(3, Done(file, new() { KeepAnimation = true, Output = PhotoOutput.Auto }).Frames);
        var most = Done(file, new() { KeepAnimation = true, Quality = 98 });
        Assert.Equal(3, most.Frames);
        for (var bytes = most.Bytes.Length - 1; bytes > most.Bytes.Length / 4; bytes = bytes * 9 / 10)
            if (Photo.Process(file, new() { KeepAnimation = true, Quality = 98, MinQuality = 5, MaxOutputBytes = bytes }) is PhotoResult.Done less) Assert.Equal(less.Frames, Photo.Inspect(less.Bytes)!.Frames);

        // A frame too wide for a lossy file, after one that was not.
        var writer = new WebPMotion(16_384, 2, 80);
        var picture = new Pixels(16_384, 2, new byte[16_384 * 2 * 4]);
        picture.Rgba.AsSpan(0, 40).Fill(255);
        writer.Add(picture, 100, default);
        Assert.True(writer.Still);
        picture.Rgba.AsSpan().Fill(200);
        writer.Add(picture, 100, default);
        Assert.Equal((true, 1, false, null), (writer.Failed, writer.Frames, writer.Still, writer.File(0)));
    }

    [Fact]
    public void The_pixels_of_a_very_large_animation_are_counted()
    {
        // Forty thousand frames, each said to be as large as the format can say.
        byte[] frame = [.. "ANMF"u8, 16, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. Enumerable.Repeat((byte)255, 6), 100, 0, 0, 0];
        var file = WebP.Animation(1, 1, 0, false, Enumerable.Repeat(frame, 40_000).SelectMany(b => b).ToArray());
        file.AsSpan(24, 6).Fill(255);
        Assert.True(PhotoHeader.TryRead(file, out var header));
        Assert.Equal((40_000, true), (Reel.Of(file, header).Frames, Reel.Of(file, header).Pixels > 1L << 61));
    }

    [Fact]
    public void Wherever_a_gif_is_cut_reading_it_ends_at_its_end()
    {
        var gif = Gif(2, 40, 30, 4, plays: 3);
        for (var length = 13; length < gif.Length; length++)
        {
            var (at, plays) = (Kadr.Codecs.Gif.Start(gif.AsSpan(0, length)), 1);
            while (Kadr.Codecs.Gif.Next(gif.AsSpan(0, length), ref at, ref plays, out _)) Assert.InRange(at, 0, length);
            Assert.InRange(at, 0, length);
        }
    }

    [Fact]
    public void What_is_said_about_a_text_in_a_gif_does_not_count_for_the_next_picture()
    {
        var gif = Samples.Gif(20, 10);
        var image = gif.AsSpan().LastIndexOf((ReadOnlySpan<byte>)[0x2C, 0, 0, 0, 0, 20, 0, 10, 0]);
        byte[] about = [0x21, 0xF9, 4, 2 << 2 | 1, 50, 0, 0, 0], text = [0x21, 0x01, 12, 0, 0, 0, 0, 9, 0, 9, 0, 8, 8, 1, 0, 2, 65, 66, 0];
        Assert.Equal((0, Leaves.Nothing, 500), First([.. gif[..image], .. about, .. gif[image..]]));
        Assert.Equal((-1, Leaves.Everything, 100), First([.. gif[..image], .. about, .. text, .. gif[image..]]));

        static (int, Leaves, int) First(byte[] file)
        {
            var (at, plays) = (Kadr.Codecs.Gif.Start(file), 1);
            Assert.True(Kadr.Codecs.Gif.Next(file, ref at, ref plays, out var step));
            return (step.Clear, step.After, step.Milliseconds);
        }
    }

    [Fact]
    public void Errors_of_a_lossy_animation_do_not_add_up()
    {
        // Everything becomes lighter, a little at a time.
        const int Side = 64, Frames = 40;
        using var rough = Samples.Rough(Side, Side);
        var pictures = Enumerable.Range(0, Frames).Select(k => new Pixels(Side, Side, [.. rough.GetPixelSpan().ToArray().Select((v, i) => i % 4 == 3 ? (byte)255 : (byte)(v / 2 + k * 3))])).ToArray();
        var file = Join(Side, Side, 0, [.. pictures.Select(p => (new Step(0, 0, Side, Side, 50, Leaves.Everything, false, false, 0), WebP.Encode(p, null, out _, default)!))]);
        var moving = BySkia(Done(file, new() { KeepAnimation = true }).Bytes);
        Assert.Equal(2000, moving.Frames.Sum(f => f.Milliseconds));
        var errors = new List<double>();
        for (int i = 0, k = 0; i < moving.Frames.Length; k += moving.Frames[i++].Milliseconds / 50)
            errors.Add(moving.Frames[i].Rgba.Zip(pictures[k].Rgba, (a, b) => (double)(a - b) * (a - b)).Average());
        Assert.True(errors[^1] < errors[0] * 1.3 + 5 && errors.Max() < errors[0] * 1.6 + 10, string.Join(" ", errors.Select(e => $"{e:F1}")));
    }

    [Fact]
    public void Times_and_repeats_are_kept()
    {
        byte[] red = [0, 0, 0, 0], blue = [1, 1, 1, 1];
        // A GIF says how often to begin again, a WebP how often it is played. Skia tells the former.
        foreach (var (loops, repeats) in new (int?, int)[] { (null, 0), (0, -1), (1, 1), (7, 7), (65_535, 65_534) })
        {
            var file = GifOf(2, 2, loops, [.. new[] { (red, 0), (blue, 1), (blue, 7), (red, 2), (red, 300), (blue, 5) }.Select(f => (new Step(0, 0, 2, 2, f.Item2 * 10, Leaves.Everything, true, false, 0), f.Item1))]);
            var done = Done(file, Exact);
            var moving = BySkia(done.Bytes);
            Assert.Equal((repeats, 4), (moving.Repeats, done.Frames));
            Assert.Equal([100, 170, 3020, 50], moving.Frames.Select(f => f.Milliseconds));
            var info = Photo.Inspect(file)!;
            Assert.Equal((true, 6, TimeSpan.FromMilliseconds(3340)), (info.IsAnimated, info.Frames, info.Duration));
            info = Photo.Inspect(done.Bytes)!;
            Assert.Equal((true, 4, TimeSpan.FromMilliseconds(3340)), (info.IsAnimated, info.Frames, info.Duration));
        }
    }

    [Theory, InlineData(PhotoOutput.WebP), InlineData(PhotoOutput.WebPLossless), InlineData(PhotoOutput.Auto)]
    public void What_does_not_move_gives_an_ordinary_photo(PhotoOutput output)
    {
        using var glass = Samples.Quarters(20, 10, 0);
        var clear = Samples.Encode(glass, SKEncodedImageFormat.Png);
        var gif = Samples.Gif(20, 10);
        byte[][] files = [gif, clear, Samples.WebP(20, 10, 90, 80), Samples.File(PhotoFormat.Jpeg, 20, 10), Samples.File(PhotoFormat.Avif), GifOf(3, 3, 0, [Plain(3, 5), Plain(3, 5)])];
        foreach (var file in files)
        {
            var (moving, still) = (Done(file, new() { KeepAnimation = true, Output = output }), Done(file, new() { Output = output }));
            Assert.Equal((1, still.Output), (moving.Frames, moving.Output));
            Assert.Equal(still.Bytes, moving.Bytes);
        }
        Assert.Equal((1, null), (Photo.Inspect(gif)!.Frames, Photo.Inspect(gif)!.Duration));
        // Nor is anything seen of frames without a visible pixel, except that they take time.
        var empty = GifOf(3, 3, 0, [(new(0, 0, 3, 3, 500, Leaves.Everything, true, true, 0, 1), [1, 1, 1, 1, 1, 1, 1, 1, 1]), Plain(3, 50)]);
        Assert.Equal([500, 500], BySkia(Done(empty, new() { KeepAnimation = true, Output = output }).Bytes).Frames.Select(f => f.Milliseconds));

        static (Step, byte[]) Plain(int side, int hundredths) => (new(0, 0, side, side, hundredths * 10, Leaves.Everything, true, false, 0), new byte[side * side]);
    }

    [Fact]
    public void Without_asking_the_first_frame_is_used()
    {
        var file = Scene(100, 80, 5);
        Assert.True(PhotoHeader.TryRead(file, out var header));
        var animation = new Animation(header);
        animation.Next(file, default);
        foreach (var output in Enum.GetValues<PhotoOutput>())
        {
            var done = Done(file, new() { Width = 50, Output = output });
            Assert.Equal((1, Done(Png.Encode(animation.Canvas), new() { Width = 50, Output = output }).Bytes.Length), (done.Frames, done.Bytes.Length));
        }
    }

    [Fact]
    public void It_looks_like_its_first_frame()
    {
        var file = Gif(5, 40, 30, 6);
        foreach (var output in new[] { PhotoOutput.WebP, PhotoOutput.WebPLossless, PhotoOutput.Auto })
        {
            var (moving, still) = (Done(file, Exact with { Output = output }), Done(file, new() { Output = output }));
            Assert.True(moving.Frames > 1);
            Assert.NotNull(moving.Fingerprint);
            Assert.Equal((still.AverageColor, still.Fingerprint), (moving.AverageColor, moving.Fingerprint));
        }
    }

    [Fact]
    public void Still_and_moving_results_are_made_together()
    {
        var file = Scene(100, 80, 5);
        PhotoRequest[] requests = [new() { Width = 50 }, new() { Width = 60, KeepAnimation = true }, new() { Output = PhotoOutput.Jpeg }, new() { Width = 30, KeepAnimation = true, Output = PhotoOutput.Auto }, new() { KeepAnimation = true, Crop = new(90, 0, 11, 5) }, new() { Document = new() }];
        var results = Photo.ProcessMany(file, requests);
        for (var i = 0; i < requests.Length; i++)
        {
            var alone = Photo.Process(file, requests[i]);
            if (alone is PhotoResult.Done done) Assert.Equal(done.Bytes, Assert.IsType<PhotoResult.Done>(results[i]).Bytes);
            Assert.Equal(alone.ToString(), results[i].ToString());
        }
        Assert.Equal([1, 5, 1, 5, 0, 1], results.Select(r => r is PhotoResult.Done done ? done.Frames : 0));
        Assert.Contains("5 frames", results[1].ToString());

        // The damage is behind the first frame.
        results = Photo.ProcessMany(file.AsSpan(0, file.Length - 300), requests[..2]);
        Assert.IsType<PhotoResult.Done>(results[0]);
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(results[1]).Reason);
    }

    [Fact]
    public void One_quality_makes_the_whole_file_fit()
    {
        var file = Scene(100, 80, 6);
        var request = new PhotoRequest { KeepAnimation = true, Quality = 90 };
        var free = Done(file, request);
        Assert.Equal((90, PhotoOutput.WebP), (free.Quality, free.Output));
        var most = free.Bytes.Length * 3 / 4;
        var fitted = Done(file, request with { MaxOutputBytes = most });
        Assert.InRange(fitted.Bytes.Length, most * 8 / 10, most);
        Assert.InRange(fitted.Quality!.Value, 45, 89);
        Assert.Equal(6, fitted.Frames);
        Assert.Equal(Done(file, request with { Quality = fitted.Quality.Value }).Bytes, fitted.Bytes);
        foreach (var output in new[] { PhotoOutput.WebP, PhotoOutput.WebPLossless, PhotoOutput.Auto })
            Assert.Equal(PhotoRejection.OutputTooLarge, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, request with { Output = output, MaxOutputBytes = 500 })).Reason);
    }

    [Fact]
    public void Auto_takes_the_kind_that_suits_the_animation()
    {
        var request = new PhotoRequest { KeepAnimation = true, Output = PhotoOutput.Auto };
        Assert.Equal(PhotoOutput.WebP, Done(Scene(100, 80, 4), request).Output);
        // A bar that grows over a white picture with black lines.
        var drawn = GifOf(120, 80, 0, [.. Enumerable.Range(1, 5).Select(k => (new Step(0, 0, 120, 80, 100, Leaves.Everything, true, false, 0), Enumerable.Range(0, 120 * 80).Select(i => (byte)(i % 120 < k * 20 && i / 120 is > 30 and < 50 ? 1 : i % 120 % 24 == 0 ? 2 : 3)).ToArray()))]);
        var done = Done(drawn, request);
        Assert.Equal((PhotoOutput.WebPLossless, null, 5), (done.Output, done.Quality, done.Frames));
        Assert.Equal(done.Bytes, Done(drawn, Exact).Bytes);
    }

    [Fact]
    public void Too_much_work_is_refused_before_it_begins()
    {
        // One pixel changes in every frame of 4000×4000, so 60 kB ask for thousands of millions of pixels.
        var frames = Enumerable.Range(0, 2000).Select(i => (new Step(i % 4000, 0, 1, 1, 100, Leaves.Everything, true, false, 0), new byte[] { (byte)(i % 4) })).ToArray();
        var file = GifOf(4000, 4000, 0, frames);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var request = new PhotoRequest { Width = 100, KeepAnimation = true };
        Assert.Equal(PhotoRejection.TooLarge, Reason(file, request, new()));
        Assert.Equal(PhotoRejection.TooLarge, Reason(file, request, new() { MaxAnimationPixels = long.MaxValue }));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 200_000);
        Assert.Equal(2000, Photo.Inspect(file)!.Frames);

        var small = GifOf(10, 10, 0, frames[..10].Select(f => (f.Item1 with { Left = f.Item1.Left % 10 }, f.Item2)).ToArray());
        Assert.Null(Reason(small, request, new() { MaxFrames = 10, MaxAnimationPixels = 1000 }));
        Assert.Equal(PhotoRejection.TooLarge, Reason(small, request, new() { MaxFrames = 9 }));
        Assert.Equal(PhotoRejection.TooLarge, Reason(small, request, new() { MaxAnimationPixels = 999 }));
        Assert.Equal(PhotoRejection.OutputTooLarge, Reason(small, request with { Width = 20, Height = 10, Fit = PhotoFit.Pad }, new() { MaxAnimationPixels = 1999 }));
        Assert.Null(Reason(small, new(), new() { MaxFrames = 1, MaxAnimationPixels = 1 })); // the first frame may be used
        Assert.Throws<ArgumentOutOfRangeException>(() => Reason(small, request, new() { MaxFrames = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reason(small, request, new() { MaxAnimationPixels = 0 }));

        static PhotoRejection? Reason(byte[] file, PhotoRequest request, PhotoLimits limits) => (Photo.Process(file, request, limits) as PhotoResult.Rejected)?.Reason;
    }

    [Fact]
    public void Requests_that_make_no_sense_throw()
    {
        foreach (var request in new PhotoRequest[] { new() { Output = PhotoOutput.Jpeg }, new() { Output = PhotoOutput.Png }, new() { Document = new() } })
            Assert.Throws<ArgumentException>(() => Photo.Process(Samples.File(PhotoFormat.Png), request with { KeepAnimation = true }));
    }

    [Fact]
    public void Work_can_be_cancelled_between_frames()
    {
        var file = GifOf(700, 700, 0, [.. Enumerable.Range(0, 5000).Select(i => (new Step(0, 0, 700, 1, 100, Leaves.Everything, true, false, 0), Enumerable.Repeat((byte)(i % 4), 700).ToArray()))]);
        using var stop = new CancellationTokenSource();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Its own thread: the timer of the source would wait for the threads that run the other tests.
        var asked = 0L;
        new Thread(() => { Thread.Sleep(100); Volatile.Write(ref asked, clock.ElapsedMilliseconds); stop.Cancel(); }).Start();
        Assert.Throws<OperationCanceledException>(() => Photo.Process(file, new() { KeepAnimation = true, Width = 650, Output = PhotoOutput.WebPLossless }, new() { MaxFrames = 5000, MaxAnimationPixels = 3_000_000_000 }, stop.Token));
        Assert.InRange(clock.ElapsedMilliseconds - Volatile.Read(ref asked), 0, 1500);
    }

    // ---- Samples ----

    /// <summary>A rough picture with a square that goes along its bottom, and perhaps a hole in the upper left corner of every other frame.</summary>
    internal static byte[] Scene(int width, int height, int frames, bool blinking = false)
    {
        using var rough = Samples.Rough(width, height);
        var pixels = MemoryMarshal.Cast<byte, uint>(rough.GetPixelSpan()).ToArray();
        return Join(width, height, 0, [.. Enumerable.Range(0, frames).Select(k =>
        {
            var moved = pixels.ToArray();
            for (var y = height * 7 / 10; y < height * 9 / 10; y++) moved.AsSpan(y * width + k * (width - 20) / frames, 20).Fill(0xFF000000 | (uint)(k * 1234567));
            if (blinking && k % 2 == 1) for (var y = 2; y < 9; y++) moved.AsSpan(y * width + 3, 8).Clear();
            return (new Step(0, 0, width, height, 80, Leaves.Everything, false, false, 0), WebP.Encode(new(width, height, MemoryMarshal.AsBytes(moved.AsSpan()).ToArray()), null, out _, default)!);
        })]);
    }

    internal static byte[] Gif(int seed, int width, int height, int frames, int plays = 0)
    {
        var random = new Random(seed);
        return GifOf(width, height, plays == 0 ? null : plays - 1, [.. Enumerable.Range(0, frames).Select(i =>
        {
            var whole = i == 0 && random.Next(2) == 0;
            var (wide, high) = (whole ? width : random.Next(1, width + 1), whole ? height : random.Next(1, height + 1));
            var clear = random.Next(3) > 0 ? random.Next(8) : -1;
            var step = new Step(random.Next(width - wide + 1), random.Next(height - high + 1), wide, high, random.Next(30) * 10, (Leaves)random.Next(3), true, clear >= 0, random.Next(4), clear);
            var (plain, colour) = (random.Next(2) == 0, random.Next(8));
            return (step, Enumerable.Range(0, wide * high).Select(p => (byte)(plain && random.Next(9) > 0 ? colour : random.Next(8))).ToArray());
        })]);
    }

    /// <summary>A GIF of 8 colours. The lowest bit of <see cref="Step.At"/> asks for interlaced rows, the next one for a palette of its own.</summary>
    internal static byte[] GifOf(int width, int height, int? loops, (Step Step, byte[] Numbers)[] frames)
    {
        List<byte> file = [.. "GIF89a"u8, (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0x82, 0, 0, .. Palette(0)];
        if (loops is { } again) file.AddRange([0x21, 0xFF, 11, .. "NETSCAPE2.0"u8, 3, 1, (byte)again, (byte)(again >> 8), 0]);
        foreach (var (step, numbers) in frames)
        {
            var hundredths = step.Milliseconds / 10;
            file.AddRange([0x21, 0xF9, 4, (byte)((int)step.After switch { 0 => 1 << 2, 1 => 2 << 2, _ => 3 << 2 } | (step.Clear >= 0 ? 1 : 0)), (byte)hundredths, (byte)(hundredths >> 8), (byte)Math.Max(step.Clear, 0), 0]);
            var flags = ((step.At & 1) != 0 ? 0x40 : 0) | ((step.At & 2) != 0 ? 0x82 : 0);
            file.AddRange([0x2C, (byte)step.Left, (byte)(step.Left >> 8), (byte)step.Top, (byte)(step.Top >> 8), (byte)step.Width, (byte)(step.Width >> 8), (byte)step.Height, (byte)(step.Height >> 8), (byte)flags]);
            if ((flags & 0x80) != 0) file.AddRange(Palette(91));
            var rows = Enumerable.Range(0, step.Height);
            if ((flags & 0x40) != 0) rows = [.. rows.Where(y => y % 8 == 0), .. rows.Where(y => y % 8 == 4), .. rows.Where(y => y % 4 == 2), .. rows.Where(y => y % 2 == 1)];
            file.Add(3);
            foreach (var part in Samples.Pack([.. rows.SelectMany(y => numbers.Skip(y * step.Width).Take(step.Width))], 3).Chunk(255)) file.AddRange([(byte)part.Length, .. part]);
            file.Add(0);
        }
        return [.. file, 0x3B];

        static byte[] Palette(int shift) => [.. Enumerable.Range(0, 24).Select(i => (byte)(i * 53 + i / 3 * 31 + shift))];
    }

    internal static byte[] WebPOf(int seed, int width, int height, int frames, int plays = 0, byte[]? exif = null)
    {
        var random = new Random(seed);
        return Join(width, height, plays, [.. Enumerable.Range(0, frames).Select(i =>
        {
            var (left, top) = (random.Next(width / 2) & ~1, random.Next(height / 2) & ~1);
            var (wide, high) = (random.Next(1, width - left + 1), random.Next(1, height - top + 1));
            if (random.Next(4) == 0) (left, top, wide, high) = (0, 0, width, height);
            var (kind, shift, tint) = (random.Next(3), random.Next(256), random.Next(256));
            var rgba = new byte[wide * high * 4];
            for (var p = 0; p < wide * high; p++)
                (rgba[p * 4], rgba[p * 4 + 1], rgba[p * 4 + 2], rgba[p * 4 + 3]) = ((byte)(p % wide * 5 + shift), (byte)(p / wide * 7), (byte)tint, kind == 0 ? (byte)255 : kind == 1 ? (byte)(p % 7 < 3 ? 0 : 255) : (byte)(p * 3));
            for (var p = 0; p < rgba.Length; p += 4) if (rgba[p + 3] == 0) rgba.AsSpan(p, 4).Clear();
            return (new Step(left, top, wide, high, random.Next(300), (Leaves)random.Next(2), random.Next(2) == 0, false, 0), WebP.Encode(new(wide, high, rgba), random.Next(2) == 0 ? null : 80, out _, default)!);
        })], exif);
    }

    private static byte[] Join(int width, int height, int plays, (Step Step, byte[] Body)[] frames, byte[]? exif = null)
    {
        List<byte> all = [];
        foreach (var (step, body) in frames)
            all.AddRange([.. "ANMF"u8, .. BitConverter.GetBytes(body.Length + 16), .. Three(step.Left / 2), .. Three(step.Top / 2), .. Three(step.Width - 1), .. Three(step.Height - 1), .. Three(step.Milliseconds), (byte)((step.Over ? 0 : 2) | (step.After == Leaves.Nothing ? 1 : 0)), .. body]);
        if (exif is not null) all.AddRange([.. "EXIF"u8, .. BitConverter.GetBytes(exif.Length), .. exif]);
        return WebP.Animation(width, height, plays, true, CollectionsMarshal.AsSpan(all));

        static byte[] Three(int value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16)];
    }

    private static PhotoResult.Done Done(byte[] file, PhotoRequest request)
    {
        var result = Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken);
        return result as PhotoResult.Done ?? throw new InvalidOperationException(result.ToString());
    }

    /// <summary>Every frame as Skia puts it together, with its time, and how often the animation begins again: never less than zero is for ever.</summary>
    private static (int Repeats, (byte[] Rgba, int Milliseconds)[] Frames) BySkia(byte[] file)
    {
        using var codec = SKCodec.Create(new MemoryStream(file));
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var frames = codec.FrameInfo;
        return (codec.RepetitionCount, [.. frames.Select((frame, i) =>
        {
            var rgba = new byte[info.BytesSize];
            var pin = GCHandle.Alloc(rgba, GCHandleType.Pinned);
            try { Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, pin.AddrOfPinnedObject(), new SKCodecOptions(i))); }
            finally { pin.Free(); }
            return (rgba, frame.Duration);
        })]);
    }

    /// <summary>Colour under full transparency does not matter.</summary>
    private static void Same(byte[] expected, byte[] actual, int allowed)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i | 3] == 0 && actual[i | 3] == 0) continue;
            // Opacity is kept in eight bits, so colours that are hardly seen are known only roughly.
            var most = allowed == 0 || expected[i | 3] == 0 ? allowed : allowed * 255 / Math.Max((int)expected[i | 3], 1);
            if (Math.Abs(expected[i] - actual[i]) > most) Assert.Fail($"Pixel {i / 4}: {string.Join(',', expected[(i & ~3)..((i | 3) + 1)])} became {string.Join(',', actual[(i & ~3)..((i | 3) + 1)])}");
        }
    }
}
