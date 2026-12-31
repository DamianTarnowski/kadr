using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary><see cref="PhotoRequest.KeepEncoded"/>: the compressed picture stays, everything else goes.</summary>
public sealed class KeepTests
{
    private const string Secret = "TAJNY-APARAT";

    public static TheoryData<string> Kinds => ["jpeg", "progressive", "grey", "restarts", "png", "palette", "lossy", "lossy glass", "lossless", "lossless glass"];

    [Theory, MemberData(nameof(Kinds))]
    public void The_picture_stays_and_everything_else_goes(string kind)
    {
        var (clean, output) = Clean(kind);
        var file = Burdened(clean, output);
        Assert.Contains(Secret, Encoding.Latin1.GetString(file));

        var kept = Done(Photo.Process(file, new() { Output = output, Quality = 1, KeepEncoded = true }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal((output, null), (kept.Output, kept.Quality));
        Assert.DoesNotContain(Secret, Encoding.Latin1.GetString(kept.Bytes));
        Assert.InRange(kept.Bytes.Length, clean.Length / 2, clean.Length + 40);
        Assert.Equal(Pixels(clean), Pixels(kept.Bytes));
        Assert.Equal(PhotoInfo(clean) with { Format = default }, PhotoInfo(kept.Bytes) with { Format = default });

        // Once more changes nothing, and neither does company.
        Assert.Equal(kept.Bytes, Done(Photo.Process(kept.Bytes, new() { Output = output, KeepEncoded = true })).Bytes);
        var several = Photo.ProcessMany(file, [new() { Width = 20 }, new() { Output = output, KeepEncoded = true, Width = 5000 }, new() { Width = 20, Document = new() }]);
        Assert.Equal(kept.Bytes, Done(several[1]).Bytes);
        Assert.Equal(kept.AverageColor, Done(several[1]).AverageColor);
        if (output is PhotoOutput.WebP or PhotoOutput.WebPLossless)
        {
            var auto = Done(Photo.Process(file, new() { Output = PhotoOutput.Auto, KeepEncoded = true }));
            Assert.Equal((output, kept.Bytes.Length), (auto.Output, auto.Bytes.Length));
        }
    }

    [Fact]
    public void A_picture_that_has_to_change_is_saved_anew()
    {
        var jpeg = Samples.File(PhotoFormat.Jpeg);
        using var space = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var wide = new SKBitmap(new SKImageInfo(48, 36, SKColorType.Rgba8888, SKAlphaType.Opaque, space));
        wide.Erase(new SKColor(200, 90, 40));
        using var rough = Samples.Rough(120, 90);
        var large = Samples.Encode(rough, SKEncodedImageFormat.Jpeg);
        var logo = new PhotoOverlay(Samples.File(PhotoFormat.Png));
        var same = new PhotoRequest { Output = PhotoOutput.Jpeg };
        (byte[] File, PhotoRequest Request)[] all =
        [
            (Samples.WithExif(jpeg, 6), same), (Samples.WithExif(jpeg, 2), same), (Samples.Encode(wide, SKEncodedImageFormat.Jpeg), same), (jpeg, same with { Width = 63 }),
            (jpeg, same with { Output = PhotoOutput.WebP }), (jpeg, same with { Output = PhotoOutput.Auto }), (jpeg, same with { Overlay = logo }), (jpeg, same with { Document = new() }),
            (jpeg, same with { Crop = new(0, 0, 64, 47) }), (jpeg, same with { Width = 80, Height = 80, Fit = PhotoFit.Pad }), (large, same with { MaxOutputBytes = large.Length / 2, Quality = 90 }),
            (Samples.File(PhotoFormat.WebP), same with { Output = PhotoOutput.WebPLossless }), (Samples.Gif(40, 30), same), (AvifTests.Sample("plain"), same),
            (Samples.WebP(60, 40, 90, 75), same with { Output = PhotoOutput.WebP, Background = PhotoColor.White }), (jpeg.AsSpan(0, jpeg.Length - 2).ToArray(), same), // without its end
        ];
        foreach (var (file, request) in all)
        {
            var (usual, asked) = (Photo.Process(file, request), Photo.Process(file, request with { KeepEncoded = true }));
            Assert.Equal(Done(usual).Bytes, Done(asked).Bytes);
            Assert.Equal(Done(usual).Quality, Done(asked).Quality);
        }
    }

    [Fact]
    public void Colours_under_full_transparency_do_not_get_out()
    {
        using var bitmap = Samples.Quarters(40, 30);
        for (var x = 0; x < 9; x++) bitmap.SetPixel(x, 3, new(12, 200, 34, 0));
        using var png = bitmap.PeekPixels().Encode(new SKPngEncoderOptions())!;
        var picture = Codecs.Png.Decode(png.ToArray())!;
        foreach (var (file, output) in new[] { (png.ToArray(), PhotoOutput.Png), (Codecs.WebP.EncodeLossless(picture)!, PhotoOutput.WebPLossless) })
        {
            Assert.Equal(new byte[] { 12, 200, 34, 0 }, Hidden(file));
            var done = Done(Photo.Process(file, new() { Output = output, KeepEncoded = true }));
            Assert.Equal(new byte[4], Hidden(done.Bytes));
            Assert.Equal(done.Bytes, Done(Photo.Process(file, new() { Output = output })).Bytes);
            Assert.Equal(done.Bytes, Done(Photo.Process(done.Bytes, new() { Output = output, KeepEncoded = true })).Bytes); // now there is nothing left to hide
        }

        static byte[] Hidden(byte[] file) => (file[0] == 'R' ? Codecs.WebP.Decode(file) : Codecs.Png.Decode(file))!.Rgba.AsSpan((3 * 40 + 2) * 4, 4).ToArray();
    }

    [Theory, MemberData(nameof(Kinds))]
    public void A_damaged_picture_is_not_handed_out(string kind)
    {
        var (clean, output) = Clean(kind);
        var request = new PhotoRequest { Output = output, KeepEncoded = true };
        foreach (var part in new[] { 0.5, 0.9 })
        {
            var cut = clean.AsSpan(0, (int)(clean.Length * part)).ToArray();
            Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(cut, request)).Reason);
            if (output == PhotoOutput.Jpeg) Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process([.. cut, 0xFF, 0xD9], request)).Reason);
        }
    }

    [Fact]
    public void An_animation_gives_its_first_frame()
    {
        var frame = Samples.WebP(20, 10, 255, null).AsSpan(12);
        byte[] file = [.. "RIFF\0\0\0\0WEBPVP8X"u8, 10, 0, 0, 0, 0x02, 0, 0, 0, 19, 0, 0, 9, 0, 0, .. Frame(frame), .. Frame(frame)];
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        Assert.True(Photo.Inspect(file)!.IsAnimated);
        var done = Done(Photo.Process(file, new() { Output = PhotoOutput.WebPLossless, KeepEncoded = true }));
        Assert.False(Photo.Inspect(done.Bytes)!.IsAnimated);
        Assert.Equal((20, 10), (done.Width, done.Height));

        static byte[] Frame(ReadOnlySpan<byte> picture)
        {
            var head = new byte[8];
            "ANMF"u8.CopyTo(head);
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), picture.Length + 16);
            return [.. head, 0, 0, 0, 0, 0, 0, 19, 0, 0, 9, 0, 0, 100, 0, 0, 0, .. picture];
        }
    }

    [Theory, InlineData(PhotoOutput.Jpeg), InlineData(PhotoOutput.Png), InlineData(PhotoOutput.WebP), InlineData(PhotoOutput.WebPLossless)]
    public void Changing_one_result_does_not_change_another(PhotoOutput output)
    {
        var request = new PhotoRequest { Output = output, KeepEncoded = true };
        var file = Done(Photo.Process(Stripes(), request)).Bytes;
        var results = Photo.ProcessMany(file, [request, request, request]);
        Array.Clear(Done(results[0]).Bytes);
        Assert.Equal(file, Done(results[1]).Bytes);
        Array.Clear(Done(results[1]).Bytes);
        Assert.Equal(file, Done(results[2]).Bytes);
    }

    [Fact]
    public void A_crop_by_less_than_a_pixel_is_a_change()
    {
        var request = new PhotoRequest { Output = PhotoOutput.Png, Width = 96, Height = 97, Fit = PhotoFit.Cover, Focus = new(1, 0.5) };
        var (anew, kept) = (Done(Photo.Process(Stripes(), request)), Done(Photo.Process(Stripes(), request with { KeepEncoded = true })));
        Assert.Equal((32, 32), (kept.Width, kept.Height));
        Assert.Equal(anew.Bytes, kept.Bytes);
        Assert.Equal(Stripes(), Done(Photo.Process(Stripes(), request with { Height = 96, KeepEncoded = true })).Bytes);
    }

    // The last pixel has non-zero colour samples that round to black at eight bits.
    [Theory]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABEAAAAABq7kcWAAAAAnRSTlMAIqPzjNwAAAALSURBVHicY2BQAgAAJQAjtKZFjAAAAABJRU5ErkJggg==")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABEAYAAACksqPJAAAAGUlEQVR4nGPQ+tGxQ4Dh/38GZgZ2Bk4GBgA2AQSE1QTpuwAAAABJRU5ErkJggg==")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABEAYAAABPhRjKAAAAEUlEQVR4nGNg4GYQY1BkYAAAAScAQwuINs4AAAAASUVORK5CYII=")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABEAQAAADljNBBAAAADUlEQVR4nGNg8GVgAAAA7ABOZ9O+NAAAAABJRU5ErkJggg==")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABEAIAAADA54+dAAAABnRSTlMADAAiADi4ncCAAAAAD0lEQVR4nGNg4GFQYrAAAADhAGcBa5AtAAAAAElFTkSuQmCC")]
    public void A_hidden_colour_too_dark_for_8_bits_does_not_get_out(string png)
    {
        var request = new PhotoRequest { Output = PhotoOutput.Png };
        Assert.Equal(Done(Photo.Process(Convert.FromBase64String(png), request)).Bytes, Done(Photo.Process(Convert.FromBase64String(png), request with { KeepEncoded = true })).Bytes);
    }

    // A nonzero 16-bit alpha must survive even when its 8-bit approximation is zero.
    [Theory]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABEAQAAAAOu2tCAAAAEUlEQVR4nGNg/MLA2M7+/z8AC/ADgyAF7mcAAAAASUVORK5CYII=")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABEAYAAACksqPJAAAAGUlEQVR4nGNg/ML84v9/hoZ2dgYeBq7//wE9iAcBbYjcTwAAAABJRU5ErkJggg==")]
    public void Faint_opacity_is_not_full_transparency(string png)
    {
        var input = Convert.FromBase64String(png);
        var saved = Done(Photo.Process(input, new() { Output = PhotoOutput.Png, KeepEncoded = true }));
        Assert.Equal(input, saved.Bytes);
    }

    // The transparent pixel is already black. Re-encoding would discard the
    // low bits of the neighbouring opaque pixel for no reason.
    [Theory]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABEAYAAACksqPJAAAAFElEQVR4nGPQ+tGxQ4Dh/38GKAAANa4EcfstR7MAAAAASUVORK5CYII=")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABEAAAAACB2fwVAAAAAnRSTlMAAHaTzTgAAAANSURBVHicY2BvZWAAAAGwAI2tiBBgAAAAAElFTkSuQmCC")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABEAQAAAAOu2tCAAAAEElEQVR4nGMQ+P7/PwMQAAASPwMG2iyQ+QAAAABJRU5ErkJggg==")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABEAIAAAAr0DSeAAAABnRSTlMAAAAAAABupgeRAAAAEUlEQVR4nGNgAAOW8E6Zvy8ABzIC5qA5STwAAAAASUVORK5CYII=")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABEAYAAACksqPJAAAAFElEQVR4nGNggAKW8E6Zvy/+/wcAD/0E5A/vNfIAAAAASUVORK5CYII=")]
    public void Transparent_black_preserves_the_full_depth_of_its_neighbour(string png)
    {
        var input = Convert.FromBase64String(png);
        var request = new PhotoRequest { Output = PhotoOutput.Png, KeepEncoded = true };
        Assert.Equal(input, Done(Photo.Process(input, request)).Bytes);
        var results = Photo.ProcessMany(input, [request, request]);
        Assert.Equal(input, Done(results[0]).Bytes);
        Assert.Equal(input, Done(results[1]).Bytes);
        Assert.NotSame(Done(results[0]).Bytes, Done(results[1]).Bytes);
    }

    [Theory]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABEAYAAABPhRjKAAAAEUlEQVR4nGNg4GYQY1D8/x8ABCQCQfVNYtQAAAAASUVORK5CYII=")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABEAIAAADA54+dAAAAD0lEQVR4nGPg/8l/xDUBAAiwAoEVoHnLAAAAAElFTkSuQmCC")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABEAAAAABq7kcWAAAAC0lEQVR4nGMIfQ8AAZwBRWql4tYAAAAASUVORK5CYII=")]
    public void Colours_of_16_bits_are_kept_where_nothing_is_transparent(string png) =>
        Assert.Equal(Convert.FromBase64String(png), Done(Photo.Process(Convert.FromBase64String(png), new() { Output = PhotoOutput.Png, KeepEncoded = true })).Bytes);

    [Fact]
    public void Nothing_hides_in_the_parts_of_a_png_that_stay()
    {
        var colours = new byte[32 * 32 * 4];
        new Random(3).NextBytes(colours);
        for (var i = 3; i < colours.Length; i += 4) colours[i] = 255;
        var (few, many) = (Stripes(), Codecs.Png.Encode(new(32, 32, colours))); // with a palette and without one
        byte[] secret = [.. Encoding.ASCII.GetBytes(Secret), .. "!!!"u8]; // three bytes for every colour
        byte[] With(byte[] file, ReadOnlySpan<byte> type, int at)
        {
            byte[] result = [.. file.AsSpan(0, at), 0, 0, 0, (byte)secret.Length, .. type, .. secret, 0, 0, 0, 0, .. file.AsSpan(at)];
            PngTests.FixChecksums(result);
            return result;
        }
        foreach (var file in new[] { few, many })
            foreach (var burdened in new[] { With(file, "PLTE"u8, 33), With(file, "tRNS"u8, 33), With(file, "tRNS"u8, file.Length - 12), With(file, "IEND"u8, file.Length - 12) })
                if (Photo.Process(burdened, new() { Output = PhotoOutput.Png, KeepEncoded = true }) is PhotoResult.Done done) Assert.DoesNotContain(Secret, Encoding.Latin1.GetString(done.Bytes));
        // A palette that is only advice goes, and the picture stays as it is.
        Assert.Equal(many, Done(Photo.Process(With(many, "PLTE"u8, 33), new() { Output = PhotoOutput.Png, KeepEncoded = true })).Bytes);
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Nothing_hides_behind_the_compressed_picture(string kind)
    {
        var (clean, output) = Clean(kind);
        var request = new PhotoRequest { Output = output, KeepEncoded = true };
        clean = Done(Photo.Process(clean, request)).Bytes;
        Assert.Equal(clean, Done(Photo.Process(clean, request)).Bytes);
        var all = output switch { PhotoOutput.Jpeg => InScans(clean), PhotoOutput.Png => InPacked(clean), _ => InChunks(clean) };
        Assert.InRange(all.Count, 2, 100);
        foreach (var file in all)
        {
            Assert.Contains(Secret, Encoding.Latin1.GetString(file));
            Assert.Equal(Pixels(clean), Pixels(file)); // it does no harm to the picture
            var anew = Done(Photo.Process(file, request with { KeepEncoded = false })).Bytes;
            Assert.DoesNotContain(Secret, Encoding.Latin1.GetString(anew));
            Assert.Equal(anew, Done(Photo.Process(file, request)).Bytes);
            foreach (var result in Photo.ProcessMany(file, [request, request])) Assert.Equal(anew, Done(result).Bytes);
        }
    }

    /// <summary>Something before every marker that ends a scan or a part of one, and behind one marker too many.</summary>
    private static List<byte[]> InScans(byte[] jpeg)
    {
        var (result, secret, inside) = (new List<byte[]>(), Encoding.ASCII.GetBytes(Secret), false);
        for (var at = 2; Codecs.Jpeg.NextMarker(jpeg, ref at, out var marker);)
        {
            var again = marker is >= 0xD0 and <= 0xD7;
            if (inside) result.Add([.. jpeg.AsSpan(0, at - 2), .. secret, .. jpeg.AsSpan(at - 2)]);
            if (inside && !again) result.Add([.. jpeg.AsSpan(0, at - 2), 0xFF, 0xD0, .. secret, .. jpeg.AsSpan(at - 2)]);
            if (marker == 0xD9) break;
            if (!again) (inside, at) = (marker == 0xDA, at + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at)));
        }
        return result;
    }

    /// <summary>Something behind the checksum of the packed data, in the same chunk and in one more, and at the end of what they unpack to.</summary>
    private static List<byte[]> InPacked(byte[] png)
    {
        var (first, packed, secret) = (0, new MemoryStream(), Encoding.ASCII.GetBytes(Secret));
        for (var at = 8; at < png.Length; at += 12 + BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at)))
        {
            if (!png.AsSpan(at + 4).StartsWith("IDAT"u8)) continue;
            if (first == 0) first = at;
            packed.Write(png.AsSpan(at + 8, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at))));
        }
        packed.Position = 0;
        using var rows = new MemoryStream();
        new ZLibStream(packed, CompressionMode.Decompress).CopyTo(rows);
        rows.Write(secret);
        using var longer = new MemoryStream();
        using (var writer = new ZLibStream(longer, CompressionLevel.NoCompression, leaveOpen: true)) writer.Write(rows.ToArray());
        return [With([.. packed.ToArray(), .. secret]), With(packed.ToArray(), secret), With(longer.ToArray())];

        byte[] With(params byte[][] bodies)
        {
            byte[] file = [.. png.AsSpan(0, first)];
            foreach (var body in bodies)
            {
                var length = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
                file = [.. file, .. length, .. "IDAT"u8, .. body, 0, 0, 0, 0];
            }
            file = [.. file, .. png.AsSpan(png.Length - 12)];
            PngTests.FixChecksums(file);
            return file;
        }
    }

    /// <summary>Something at the end of the colours, of the opacity, and of the first of the two parts that lossy colours have.</summary>
    private static List<byte[]> InChunks(byte[] webp)
    {
        var (result, secret) = (new List<byte[]>(), Encoding.ASCII.GetBytes(Secret));
        for (int at = 12, length; at < webp.Length; at += 8 + length + (length & 1))
        {
            length = BinaryPrimitives.ReadInt32LittleEndian(webp.AsSpan(at + 4));
            if (webp.AsSpan(at).StartsWith("VP8X"u8)) continue;
            Add(at, length, length);
            Add(at, length, length, extra: 4); // the same, but the length of the chunk is odd or even the other way
            if (!webp.AsSpan(at).StartsWith("VP8 "u8)) continue;
            var tag = webp[at + 8] | webp[at + 9] << 8 | webp[at + 10] << 16;
            Add(at, length, 10 + (tag >> 5));
            var (file, more) = (result[^1], tag + (secret.Length << 5));
            (file[at + 8], file[at + 9], file[at + 10]) = ((byte)more, (byte)(more >> 8), (byte)(more >> 16));
        }
        return result;

        void Add(int at, int length, int place, int extra = 1)
        {
            byte[] body = [.. webp.AsSpan(at + 8, place), .. secret, .. new byte[extra - 1], .. webp.AsSpan(at + 8 + place, length - place)];
            byte[] file = [.. webp.AsSpan(0, at + 8), .. body, .. new byte[body.Length & 1], .. webp.AsSpan(at + 8 + length + (length & 1))];
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at + 4), body.Length);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
            result.Add(file);
        }
    }

    private static byte[] Stripes() => Codecs.Png.Encode(new(32, 32, [.. Enumerable.Range(0, 32 * 32).SelectMany(i => new[] { (byte)(i % 2 * 255), (byte)(i % 2 * 255), (byte)(i % 2 * 255), (byte)255 })]));

    private static (byte[] File, PhotoOutput Output) Clean(string kind)
    {
        using var rough = Samples.Rough(120, 90);
        using var drawing = Samples.Quarters(64, 48);
        return kind switch
        {
            "jpeg" => (Samples.Encode(rough, SKEncodedImageFormat.Jpeg), PhotoOutput.Jpeg),
            "progressive" => (Samples.Progressive(), PhotoOutput.Jpeg),
            "grey" => (Grey(rough), PhotoOutput.Jpeg),
            "restarts" => (Restarts(), PhotoOutput.Jpeg),
            "png" => (Samples.Encode(rough, SKEncodedImageFormat.Png), PhotoOutput.Png),
            "palette" => (Done(Photo.Process(Samples.Encode(drawing, SKEncodedImageFormat.Png), new() { Output = PhotoOutput.Png })).Bytes, PhotoOutput.Png),
            "lossy" => (Samples.Encode(rough, SKEncodedImageFormat.Webp, 80), PhotoOutput.WebP),
            "lossy glass" => (Samples.WebP(60, 40, 90, 75), PhotoOutput.WebP),
            "lossless" => (Samples.WebP(60, 40, 255, null), PhotoOutput.WebPLossless),
            _ => (Samples.WebP(60, 40, 90, null), PhotoOutput.WebPLossless),
        };
    }

    private static byte[] Grey(SKBitmap picture)
    {
        using var grey = new SKBitmap(new SKImageInfo(picture.Width, picture.Height, SKColorType.Gray8, SKAlphaType.Opaque));
        for (var y = 0; y < picture.Height; y++) for (var x = 0; x < picture.Width; x++) grey.SetPixel(x, y, picture.GetPixel(x, y));
        return Samples.Encode(grey, SKEncodedImageFormat.Jpeg);
    }

    /// <summary>A grey JPEG of flat blocks with a restart marker after each.</summary>
    private static byte[] Restarts()
    {
        // One table of each kind with a single code word of one bit: a difference of zero, and a block that ends at once.
        byte[] file = [0xFF, 0xD8, 0xFF, 0xDB, 0, 67, 0, .. Enumerable.Repeat((byte)1, 64), 0xFF, 0xC0, 0, 11, 8, 0, 16, 0, 32, 1, 1, 0x11, 0,
            0xFF, 0xC4, 0, 20, 0x00, 1, .. new byte[15], 0, 0xFF, 0xC4, 0, 20, 0x10, 1, .. new byte[15], 0, 0xFF, 0xDD, 0, 4, 0, 1, 0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 63, 0];
        for (var i = 0; i < 8; i++) file = i < 7 ? [.. file, 0x3F, 0xFF, (byte)(0xD0 + i)] : [.. file, 0x3F];
        return [.. file, 0xFF, 0xD9];
    }

    /// <summary>The same with metadata in every place that the format has for it, and with something behind the end.</summary>
    private static byte[] Burdened(byte[] file, PhotoOutput output)
    {
        var secret = Encoding.ASCII.GetBytes(Secret + "!!"); // an even length
        if (output == PhotoOutput.Jpeg)
        {
            byte[] Segment(byte marker, ReadOnlySpan<byte> body) => [0xFF, marker, 0, (byte)(body.Length + 2), .. body];
            byte[] before = [.. Segment(0xE1, [.. "Exif\0\0"u8, .. Samples.BigEndianExif(1), .. secret]), .. Segment(0xE2, [.. "MPF\0"u8, .. secret]), .. Segment(0xED, secret), .. Segment(0xFE, secret)];
            var scan = file.AsSpan().LastIndexOf((ReadOnlySpan<byte>)[0xFF, 0xDA]);
            return [.. file.AsSpan(0, 2), .. before, .. file.AsSpan(2, scan - 2), .. Segment(0xFE, secret), .. file.AsSpan(scan), .. file, .. secret];
        }
        if (output == PhotoOutput.Png)
        {
            byte[] Chunk(ReadOnlySpan<byte> type) => [0, 0, 0, (byte)secret.Length, .. type, .. secret, 0, 0, 0, 0];
            byte[] burdened = [.. file.AsSpan(0, 33), .. Chunk("tEXt"u8), .. Chunk("eXIf"u8), .. Chunk("prVt"u8), .. file.AsSpan(33, file.Length - 45), .. Chunk("tIME"u8), .. file.AsSpan(file.Length - 12)];
            PngTests.FixChecksums(burdened);
            return [.. burdened, .. secret];
        }
        var extended = file.AsSpan(12).StartsWith("VP8X"u8);
        var info = Photo.Inspect(file)!;
        byte[] head = [.. "VP8X"u8, 10, 0, 0, 0, (byte)(0x0C | (info.MayBeTransparent ? 0x10 : 0)), 0, 0, 0, (byte)(info.Width - 1), 0, 0, (byte)(info.Height - 1), 0, 0];
        byte[] Named(ReadOnlySpan<byte> type) => [.. type, (byte)secret.Length, 0, 0, 0, .. secret];
        byte[] webp = [.. file.AsSpan(0, 12), .. head, .. file.AsSpan(extended ? 30 : 12), .. Named("EXIF"u8), .. Named("XMP "u8), .. Named("abcd"u8)];
        BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(4), webp.Length - 8);
        return [.. webp, .. secret];
    }

    private static PhotoInfo PhotoInfo(byte[] file) => Photo.Inspect(file)!;

    private static byte[] Pixels(byte[] file)
    {
        using var codec = SKCodec.Create(new MemoryStream(file));
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, out var pixels));
        return pixels;
    }

    private static PhotoResult.Done Done(PhotoResult result) => result as PhotoResult.Done ?? throw new Xunit.Sdk.XunitException(result.ToString()!);
}
