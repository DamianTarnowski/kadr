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
    [InlineData("copies", 640, 192, "C095416224860355")]
    [InlineData("copies-full-colour", 630, 150, "2DCC455FC9522D6F")]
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
        Assert.True(PhotoHeader.Stored(file, out var header));
        Assert.Equal(new(PhotoFormat.Avif, width, height), header);
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = PhotoOutput.Png }));
        Assert.True(PhotoHeader.TryRead(file, out var seen) && seen == new PhotoHeader(PhotoFormat.Avif, done.Width, done.Height)); // some lie on their side
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(picture.Rgba))[..16]);
    }

    [Fact]
    public void Transparency_keeps_to_the_limits_in_every_part()
    {
        // A picture of 64×64, and as its transparency a grid of the same size, of which the only part is twice as wide.
        byte[] Item(int id, string type) => Box("infe", [2, 0, 0, 0, .. Short(id), 0, 0, .. type.Select(c => (byte)c), 0]);
        byte[] Size(int width) => Box("ispe", [0, 0, 0, 0, .. Long(width), .. Long(64)]);
        byte[] meta = Box("meta", [0, 0, 0, 0, .. Box("pitm", [0, 0, 0, 0, 0, 1]), .. Box("iloc", [1, 0, 0, 0, 0x44, 0, .. Short(3), .. Place(1, 0, 24, 8), .. Place(2, 1, 0, 8), .. Place(3, 0, 24, 8)]),
            .. Box("iinf", [0, 0, 0, 0, .. Short(3), .. Item(1, "av01"), .. Item(2, "grid"), .. Item(3, "av01")]),
            .. Box("iref", [0, 0, 0, 0, .. Box("auxl", [.. Short(2), .. Short(1), .. Short(1)]), .. Box("dimg", [.. Short(2), .. Short(1), .. Short(3)])]),
            .. Box("iprp", [.. Box("ipco", [.. Size(64), .. Size(128), .. Box("auxC", [0, 0, 0, 0, .. "urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0"u8])]),
                .. Box("ipma", [0, 0, 0, 0, .. Long(3), .. Short(1), 1, 1, .. Short(2), 2, 1, 3, .. Short(3), 1, 2])]),
            .. Box("idat", [0, 0, 0, 0, .. Short(64), .. Short(64)])]);
        byte[] file = [.. Box("ftyp", [.. "avif"u8, 0, 0, 0, 0, .. "avifmif1"u8]), .. meta];
        Assert.Equal(new PhotoHeader(PhotoFormat.Avif, 64, 64), Photo.Inspect(file) is { MayBeTransparent: true } && PhotoHeader.TryRead(file, out var header) ? header : default);
        var no = Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, new(), new() { MaxSide = 64 }, TestContext.Current.CancellationToken));
        Assert.Equal(PhotoRejection.TooLarge, no.Reason);
        Assert.Contains("128×64", no.Message);
    }

    [Fact]
    public void A_picture_that_holds_more_than_it_shows_is_refused_for_all_of_it()
    {
        var no = Assert.IsType<PhotoResult.Rejected>(Photo.Process(Sample("cropped"), new(), new() { MaxSide = 60 }, TestContext.Current.CancellationToken));
        Assert.Equal((PhotoRejection.TooLarge, new PhotoHeader(PhotoFormat.Avif, 41, 51)), (no.Reason, no.Source!.Value));
        Assert.StartsWith("It holds more than it shows. 97×75 is over", no.Message);
    }

    /// <summary>So that these two go on testing what they are for: an encoder makes copies only when it is given time.</summary>
    [Theory]
    [InlineData("copies", 640, 192)]
    [InlineData("copies-full-colour", 630, 150)]
    public void Most_of_a_screen_is_copied(string name, int width, int height)
    {
        var frame = Av1.Decode(Data(name), width, height, out _, TestContext.Current.CancellationToken)!;
        Assert.InRange(frame.Blocks.Count(block => (block & 128) != 0) / (double)frame.Blocks.Length, 0.7, 1);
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
        foreach (var small in new PhotoLimits[] { new() { MaxPixels = 97 * 75 - 1 }, new() { MaxSide = 96 } })
            Assert.Equal(PhotoRejection.TooLarge, Assert.IsType<PhotoResult.Rejected>(Photo.Process(Sample("cropped"), new(), small, TestContext.Current.CancellationToken)).Reason);
        Assert.IsType<PhotoResult.Done>(Photo.Process(Sample("cropped"), new(), new() { MaxPixels = 97 * 75, MaxSide = 97 }, TestContext.Current.CancellationToken));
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
        Assert.IsType<HighRange>(Colour.Of(file, PhotoFormat.Avif));
        file[codes + 5] = 10;
        foreach (var request in new PhotoRequest[] { new(), new() { Document = new() }, new() { Document = new() { Straighten = false } } })
        {
            var no = Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(PhotoRejection.NotSupported, no.Reason);
            Assert.Contains("number 10", no.Message);
        }
        Assert.NotSame(Colour.Unknown, Colour.Of(Sample("profile"), PhotoFormat.Avif));
    }

    [Fact]
    public void Two_descriptions_that_differ_are_damage()
    {
        byte[] plain = Data("plain"), full = Data("full-colour");
        var first = full.AsSpan(full.AsSpan().IndexOf((byte)0x0A)); // the sequence header, with its length after it
        first = first[..(first[1] + 2)];
        Assert.NotNull(Decode(Made(plain, 97, 75)));
        Assert.NotNull(Decode(Made([.. Sequence(plain), .. plain], 97, 75)));
        foreach (var data in new byte[][] { [.. first, .. plain], [.. Sequence(plain), .. full] }) Assert.Null(Decode(Made(data, 97, 75)));

        static ReadOnlySpan<byte> Sequence(byte[] data) => data.AsSpan(data.AsSpan().IndexOf((byte)0x0A)) is var found ? found[..(found[1] + 2)] : default;
    }

    [Fact]
    public void A_grid_that_hides_most_of_its_parts_is_not_read()
    {
        // One row of the picture, for which 50 whole pictures would be read.
        var file = Made(Data("tiles"), 300, 140, (50, 1, 300 * 49 + 1, 1));
        Assert.NotNull(Avif.Decode(file, 50 * 300 * 140, out _));
        Assert.Null(Avif.Decode(file, 1_000_000, out _));
        var whole = Decode(Made(Data("tiles"), 300, 140, (3, 2, 900, 280)))!;
        var one = Decode(Sample("tiles"))!;
        // Where two parts meet, their colours go over into each other.
        for (var y = 0; y < 280; y++)
            for (var x = 1; x < 900 && y % 140 is not (0 or 139); x += 300) Assert.True(whole.Rgba.AsSpan((y * 900 + x) * 4, 298 * 4).SequenceEqual(one.Rgba.AsSpan((y % 140 * 300 + 1) * 4, 298 * 4)));
    }

    [Fact]
    public void Each_part_of_a_grid_has_its_own_transparency()
    {
        var file = Sample("grid-each");
        var plain = Decode(file)!;
        Assert.Contains(plain.Rgba.Where((_, i) => i % 4 == 3), alpha => alpha is > 0 and < 255);
        // Said to be multiplied already: what is half clear gets brighter, and nothing gets darker.
        var bright = Decode(Multiplied(file))!;
        Assert.True(bright.Rgba.Zip(plain.Rgba).All(pair => pair.First >= pair.Second) && !bright.Rgba.SequenceEqual(plain.Rgba));
        // A part without any, when the first has it.
        var missing = Sample("grid-each");
        missing[missing.AsSpan().LastIndexOf("auxl"u8) + 9] = 99;
        Assert.Null(Decode(missing));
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

    /// <summary>The grid of the parts 2 and 3 with the transparency 4 and 5, with the note that their colours are multiplied by it already.</summary>
    private static byte[] Multiplied(byte[] file)
    {
        byte[] notes = [0, 0, 0, 14, .. "prem"u8, 0, 2, 0, 1, 0, 4, 0, 0, 0, 14, .. "prem"u8, 0, 3, 0, 1, 0, 5];
        var links = file.AsSpan().IndexOf("iref"u8) - 4;
        foreach (var box in new[] { links, file.AsSpan().IndexOf("meta"u8) - 4 }) file[box + 3] += (byte)notes.Length; // the meta box has 524 bytes, so nothing is carried
        var places = file.AsSpan().IndexOf("iloc"u8) + 4;
        for (var i = 0; i < 5; i++)
        {
            var place = file.AsSpan(places + 8 + i * 16, 16);
            if (place[3] == 0) BinaryPrimitives.WriteInt32BigEndian(place[8..], BinaryPrimitives.ReadInt32BigEndian(place[8..]) + notes.Length);
        }
        return [.. file.AsSpan(0, links + 12), .. notes, .. file.AsSpan(links + 12)];
    }

    /// <summary>A file made of parts of the samples that do not belong together, one picture or a grid.</summary>
    public static byte[] Mixed(Random random)
    {
        var (name, width, height) = Whole[random.Next(Whole.Length)];
        var data = new List<byte>();
        for (var i = random.Next(1, 7); i > 0; i--)
        {
            // Most of them from the picture whose size the file has, or nothing would ever be read.
            var units = Units.Value[random.Next(3) == 0 ? Whole[random.Next(Whole.Length)].Name : name];
            if (random.Next(3) == 0) foreach (var unit in units) data.AddRange(unit);
            else data.AddRange(units[random.Next(units.Length)]);
        }
        byte[] all = [.. data];
        for (var i = random.Next(3); i > 0; i--) all[random.Next(Math.Min(all.Length, 40))] = (byte)random.Next(256);
        var (across, down) = (random.Next(1, 4), random.Next(1, 4));
        return Made(all, width, height, random.Next(3) > 0 ? null : (across, down, width * across - random.Next(width), height * down - random.Next(height)));
    }

    private static readonly (string Name, int Width, int Height)[] Whole =
        [("copies", 640, 192), ("copies-full-colour", 630, 150), ("full-colour", 97, 75), ("grain", 97, 75), ("grey", 97, 75), ("half-colour", 97, 75), ("plain", 97, 75), ("rav1e", 130, 90), ("screen", 200, 120), ("ten-bits", 97, 75), ("tiles", 300, 140), ("twelve-bits", 97, 75), ("widened", 256, 128)];

    /// <summary>The units that the data of each sample consist of: headers, tiles and the marks between them.</summary>
    private static readonly Lazy<Dictionary<string, byte[][]>> Units = new(() => Whole.ToDictionary(sample => sample.Name, sample =>
    {
        var data = Data(sample.Name);
        var units = new List<byte[]>();
        for (var at = 0; at < data.Length;)
        {
            Assert.Equal(2, data[at] & 2); // it has a length
            var (from, length, next) = (at, 0, at + ((data[at] & 4) != 0 ? 2 : 1));
            for (var shift = 0; ; shift += 7)
            {
                length |= (data[next] & 127) << shift;
                if (data[next++] < 128) break;
            }
            units.Add(data[from..(at = next + length)]);
        }
        return units.ToArray();
    }));

    /// <summary>The AV1 data of a sample with one picture.</summary>
    private static byte[] Data(string name)
    {
        var file = Sample(name);
        return file[(file.AsSpan().LastIndexOf("mdat"u8) + 4)..];
    }

    /// <summary>A sample with other things said about it.</summary>
    public static byte[] Described(string name, int width, int height, (string Type, byte[] Body)[] properties) => Made(Data(name), width, height, properties: properties);

    /// <summary>A file with this picture, or with a grid in which it is every part.</summary>
    private static byte[] Made(byte[] data, int width, int height, (int Across, int Down, int Width, int Height)? grid = null, params (string Type, byte[] Body)[] properties)
    {
        byte[] head = Box("ftyp", [.. "avif"u8, 0, 0, 0, 0, .. "avifmif1"u8]);
        var before = 0;
        while (true)
        {
            byte[] places = [1, 0, 0, 0, 0x44, 0, .. Short(grid is null ? 1 : 2), .. Place(1, 0, before, data.Length), .. grid is null ? [] : Place(2, 1, 0, 8)];
            byte[] names = [0, 0, 0, 0, .. Short(grid is null ? 1 : 2), .. Box("infe", [2, 0, 0, 0, 0, 1, 0, 0, .. "av01"u8, 0]), .. grid is null ? [] : Box("infe", [2, 0, 0, 0, 0, 2, 0, 0, .. "grid"u8, 0])];
            byte[] links = grid is var (across, down, _, _) ? Box("iref", [0, 0, 0, 0, .. Box("dimg", [0, 2, .. Short(across * down), .. Enumerable.Repeat<byte[]>([0, 1], across * down).SelectMany(id => id)])]) : [];
            byte[] whole = grid is var (a, d, w, h) ? Box("idat", [0, 0, (byte)(d - 1), (byte)(a - 1), .. Short(w), .. Short(h)]) : [];
            byte[] known = [.. Box("ipco", [.. Box("ispe", [0, 0, 0, 0, .. Long(width), .. Long(height)]), .. properties.SelectMany(p => Box(p.Type, p.Body))]),
                .. Box("ipma", [0, 0, 0, 0, .. Long(1), 0, 1, (byte)(properties.Length + 1), .. Enumerable.Range(1, properties.Length + 1).Select(i => (byte)i)])];
            byte[] meta = Box("meta", [0, 0, 0, 0, .. Box("pitm", [0, 0, 0, 0, 0, (byte)(grid is null ? 1 : 2)]), .. Box("iloc", places), .. Box("iinf", names), .. links, .. Box("iprp", known), .. whole]);
            if (before == head.Length + meta.Length + 8) return [.. head, .. meta, .. Box("mdat", data)];
            before = head.Length + meta.Length + 8;
        }

    }

    private static byte[] Place(int id, int construction, int at, int length) => [.. Short(id), .. Short(construction), 0, 0, 0, 1, .. Long(at), .. Long(length)];
    private static byte[] Short(int value) => [(byte)(value >> 8), (byte)value];
    private static byte[] Long(int value) => [.. Short(value >> 16), .. Short(value)];
    private static byte[] Box(string type, byte[] inside) => [.. Long(inside.Length + 8), .. type.Select(c => (byte)c), .. inside];
}
