using System.Buffers.Binary;
using System.Security.Cryptography;
using Kadr.Codecs;
using Xunit;

namespace Kadr.Tests;

/// <summary>The files are made by <c>eng/make_avif_samples.py</c> from drawn pictures.</summary>
public sealed class AvifTests
{
    public static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Avif", name + ".avif"));

    public static IEnumerable<byte[]> Samples => Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Avif")).Order(StringComparer.Ordinal).Select(File.ReadAllBytes);

    /// <summary>
    /// The hashes are of pixels that were compared with those of dav1d, before the colours are converted, and with those of libavif after it. They are the
    /// same on every processor.
    /// </summary>
    [Theory]
    [InlineData("clear", 80, 66, "EE26E8135DBCC409")]
    [InlineData("cropped", 51, 41, "0E477206B378FD31")]
    [InlineData("exact", 40, 33, "6FA465C20025061C")]
    [InlineData("full-colour", 97, 75, "0D317B8A4896CA7F")]
    [InlineData("grain", 97, 75, "1848932CCA1A08B2")]
    [InlineData("grey", 97, 75, "89834DD51C083693")]
    [InlineData("grid", 150, 100, "CE0E8627D9CBA86D")]
    [InlineData("grid-each", 120, 64, "8DD66C82CDF42933")]
    [InlineData("half-colour", 97, 75, "3EB4B8EA95582901")]
    [InlineData("multiplied", 80, 66, "8F19B52FE7FDE38E")]
    [InlineData("plain", 97, 75, "B5617DAF96718484")]
    [InlineData("profile", 40, 30, "11E25161EDFA0825")]
    [InlineData("rav1e", 130, 90, "E848D7FB611506D5")]
    [InlineData("screen", 200, 120, "531757BFC847F1B5")]
    [InlineData("ten-bits", 97, 75, "36686C8964C796F0")]
    [InlineData("tiles", 300, 140, "1D95562C3816ED3D")]
    [InlineData("turned", 64, 40, "B7009E2B3E28F7FD")]
    [InlineData("twelve-bits", 97, 75, "16CDF4C0E2CC31C0")]
    [InlineData("widened", 256, 128, "603E4ECB7039E26D")]
    public void Pixels_are_those_of_other_decoders(string name, int width, int height, string expected)
    {
        var file = Sample(name);
        var picture = Decode(file);
        Assert.NotNull(picture);
        Assert.Equal((width, height), (picture.Width, picture.Height));
        Assert.True(PhotoHeader.TryRead(file, out var header));
        Assert.Equal(new(PhotoFormat.Avif, width, height), header);
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(picture.Rgba))[..16]);
    }

    [Fact]
    public void A_cropped_picture_is_that_part_of_the_whole()
    {
        var (whole, part) = (Decode(Sample("plain"))!, Decode(Sample("cropped"))!);
        for (var y = 0; y < part.Height; y++) Assert.True(whole.Rgba.AsSpan(((y + 20) * whole.Width + 16) * 4, part.Width * 4).SequenceEqual(part.Rgba.AsSpan(y * part.Width * 4, part.Width * 4)));
    }

    [Fact]
    public void Inspect_knows_the_way_up_transparency_and_when_it_was_taken()
    {
        var turned = Photo.Inspect(Sample("turned"))!;
        Assert.Equal((PhotoFormat.Avif, 40, 64, false, false, new DateTime(2026, 12, 31, 23, 59, 0)), (turned.Format, turned.Width, turned.Height, turned.MayBeTransparent, turned.IsAnimated, turned.Taken));
        Assert.Equal((41, 51), Photo.Inspect(Sample("cropped")) is { } cropped ? (cropped.Width, cropped.Height) : default);
        foreach (var name in new[] { "clear", "multiplied", "grid", "grid-each" }) Assert.True(Photo.Inspect(Sample(name))!.MayBeTransparent);
        var moving = Sample("plain");
        "avis"u8.CopyTo(moving.AsSpan(8));
        Assert.True(Photo.Inspect(moving)!.IsAnimated);
    }

    /// <summary>All eight ways, against turning the pixels of the same picture here.</summary>
    [Fact]
    public void Pictures_are_turned_and_mirrored_as_the_file_says()
    {
        var file = Sample("cropped"); // it has a quarter turn, which is made into each of the others
        var turn = file.AsSpan().IndexOf("irot"u8) + 4;
        file[turn] = 0;
        var plain = Decode(file)!;
        for (var quarters = 0; quarters < 4; quarters++)
        {
            file[turn] = (byte)quarters;
            var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = PhotoOutput.WebPLossless }, cancellationToken: TestContext.Current.CancellationToken));
            var seen = WebP.Decode(done.Bytes.ToArray())!;
            var (w, h) = quarters % 2 == 0 ? (plain.Width, plain.Height) : (plain.Height, plain.Width);
            Assert.Equal((w, h), (seen.Width, seen.Height));
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    // Against the clock, so the right edge of the stored picture comes to the top.
                    var (fromX, fromY) = quarters switch { 0 => (x, y), 1 => (h - 1 - y, x), 2 => (w - 1 - x, h - 1 - y), _ => (y, w - 1 - x) };
                    Assert.True(plain.Rgba.AsSpan((fromY * plain.Width + fromX) * 4, 4).SequenceEqual(seen.Rgba.AsSpan((y * w + x) * 4, 4)), $"{quarters} at {x}, {y}");
                }
        }
        // Mirrored with the same quarter turns: the number that EXIF would have, after turning first.
        "imir"u8.CopyTo(file.AsSpan(turn - 4));
        foreach (var (side, expected) in new[] { (0, 4), (1, 2) })
        {
            file[turn] = (byte)side;
            Assert.Equal(expected, Avif.Orientation(file));
        }
    }

    [Fact]
    public async Task A_file_with_its_list_at_the_end_is_read_from_a_stream()
    {
        var expected = Decode(Sample("tiles"))!;
        var file = MetaLast(Sample("tiles"));
        Assert.Equal(expected.Rgba, Decode(file)!.Rgba);
        using var stream = new MemoryStream(file);
        var done = Assert.IsType<PhotoResult.Done>(await Photo.ProcessAsync(stream, new() { Output = PhotoOutput.WebPLossless }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(expected.Rgba, WebP.Decode(done.Bytes.ToArray())!.Rgba);
    }

    [Fact]
    public void What_cannot_be_read_is_named_and_what_is_wrong_is_damaged()
    {
        Refused("plain", PhotoRejection.NotSupported, "a picture in HEVC", f => "hvc1"u8.CopyTo(f.AsSpan(f.AsSpan().IndexOf("av01"u8))), "pictures in HEVC");
        Refused("cropped", PhotoRejection.NotSupported, "unknown property", f => "wavy"u8.CopyTo(f.AsSpan(f.AsSpan().IndexOf("clap"u8))), "the property 'wavy'");
        Refused("cropped", PhotoRejection.NotSupported, "layers", f => { "a1op"u8.CopyTo(f.AsSpan(f.AsSpan().IndexOf("irot"u8))); }, "a picture in several layers");
        Refused("cropped", PhotoRejection.Damaged, "outside the picture", f => f[f.AsSpan().IndexOf("clap"u8) + 7] = 200, "");
        Refused("plain", PhotoRejection.Damaged, "another size than in the data", f => f[f.AsSpan().IndexOf("ispe"u8) + 11]--, "");
        Refused("plain", PhotoRejection.Damaged, "too large for the limits", f => f[f.AsSpan().IndexOf("ispe"u8) + 11] = 0, "");
        Refused("grid", PhotoRejection.Damaged, "a part that is not there", f => f[f.AsSpan().IndexOf("dimg"u8) + 9] = 99, "");
        Refused("grid", PhotoRejection.Damaged, "too few parts", f => f[f.AsSpan().IndexOf("idat"u8) + 6]++, "");

        static void Refused(string name, PhotoRejection reason, string what, Action<byte[]> change, string message)
        {
            var file = Sample(name);
            change(file);
            var no = Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, new(), cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(reason == no.Reason, $"{what}: {no.Reason}, {no.Message}");
            Assert.Contains(message, no.Message);
        }
    }

    [Fact]
    public void A_file_cut_short_is_damaged()
    {
        foreach (var name in new[] { "plain", "tiles", "grid", "clear" })
        {
            var file = Sample(name);
            for (var length = 32; length < file.Length; length += 23)
                Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file.AsMemory(0, length).ToArray(), new(), cancellationToken: TestContext.Current.CancellationToken)).Reason);
        }
    }

    [Fact]
    public void The_size_is_checked_before_anything_is_read()
    {
        var no = Assert.IsType<PhotoResult.Rejected>(Photo.Process(Sample("tiles"), new(), new() { MaxPixels = 300 * 140 - 1 }, TestContext.Current.CancellationToken));
        Assert.Equal(PhotoRejection.TooLarge, no.Reason);
        // Behind a small part that is to be seen.
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(Sample("cropped"), new(), new() { MaxPixels = 97 * 75 - 1 }, TestContext.Current.CancellationToken)).Reason);
        Assert.IsType<PhotoResult.Done>(Photo.Process(Sample("cropped"), new(), new() { MaxPixels = 97 * 75 }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Colours_follow_the_numbers_or_the_profile_in_the_file()
    {
        Assert.Null(Colour.Of(Sample("plain"), PhotoFormat.Avif));
        var file = Sample("plain");
        var codes = file.AsSpan().IndexOf("nclx"u8) + 4;
        file[codes + 1] = 12; // Display P3
        var wide = Colour.Of(file, PhotoFormat.Avif);
        Assert.NotNull(wide);
        Assert.NotSame(Colour.Unknown, wide);
        file[codes + 3] = 16; // HDR
        Assert.Same(Colour.Unknown, Colour.Of(file, PhotoFormat.Avif));
        file[codes + 5] = 10;
        Assert.Contains("number 10", Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, new(), cancellationToken: TestContext.Current.CancellationToken)).Message);
        Assert.NotSame(Colour.Unknown, Colour.Of(Sample("profile"), PhotoFormat.Avif));
    }

    private static Pixels? Decode(byte[] file) => Avif.Decode(file, 1_000_000, out _);

    /// <summary>The same file with the data before the list, as some programs write it.</summary>
    private static byte[] MetaLast(byte[] file)
    {
        var head = BinaryPrimitives.ReadInt32BigEndian(file);
        var meta = file.AsSpan(head, BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(head))).ToArray();
        var data = file.AsSpan(head + meta.Length);
        // The only item: its place is the four bytes that hold where the data was.
        Span<byte> old = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(old, head + meta.Length + 8);
        var place = meta.AsSpan().IndexOf(old);
        Assert.True(place > 0);
        BinaryPrimitives.WriteInt32BigEndian(meta.AsSpan(place), head + 8);
        return [.. file.AsSpan(0, head), .. data, .. meta];
    }
}
