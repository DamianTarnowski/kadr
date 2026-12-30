using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Through <see cref="Photo.Process"/> from end to end, as an application calls it.</summary>
public sealed class WholeWayTests
{
    [Theory, InlineData("PQ"), InlineData("HLG"), InlineData("video"), InlineData("packing"), InlineData("dictionary"), InlineData("profile"), InlineData("curve")]
    public async Task A_colour_description_we_cannot_follow_changes_nothing(string what)
    {
        var plain = Samples.File(PhotoFormat.Png);
        var file = With(plain, what switch
        {
            "PQ" => Chunk("cICP", [9, 16, 0, 1]),
            "HLG" => Chunk("cICP", [9, 18, 0, 1]),
            "video" => Chunk("cICP", [1, 1, 1, 0]),
            "packing" => Chunk("iCCP", "name\0\0garbage"u8.ToArray()),
            "dictionary" => Chunk("iCCP", [.. "name\0\0"u8, 0x78, 0x20, 1, 2, 3, 4, 5, 6, 7, 8]),
            "profile" => Chunk("iCCP", [.. "name\0\0"u8, .. Pack(new byte[200])]),
            _ => Chunk("iCCP", [.. "name\0\0"u8, .. Pack(GreyWithOddCurve())]),
        });
        Assert.Same(Colour.Unknown, Colour.Of(file, PhotoFormat.Png));
        foreach (var output in Enum.GetValues<PhotoOutput>())
        {
            var request = new PhotoRequest { Width = 20, Output = output };
            var expected = Done(Photo.Process(plain, request, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(expected, Done(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken)));
            using var stream = new MemoryStream(file);
            Assert.Equal(expected, Done(await Photo.ProcessAsync(stream, request, cancellationToken: TestContext.Current.CancellationToken)));
        }
    }

    [Fact]
    public void A_picture_packed_with_a_dictionary_is_damaged()
    {
        // Allowed in zlib, not in PNG. It is reported in another way than other damage.
        var file = Samples.File(PhotoFormat.Png);
        var data = file.AsSpan().IndexOf("IDAT"u8) + 4;
        (file[data], file[data + 1]) = (0x78, 0x20);
        PngTests.FixChecksums(file);
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, new() { Width = 20 }, cancellationToken: TestContext.Current.CancellationToken)).Reason);
    }

    /// <summary>
    /// The same photo gives the same file on every processor and system. When an encoder or the resizer changes on purpose, the new values belong here, after
    /// a look at the pictures. PNG is not among them: it is packed by the zlib of .NET, which differs between systems.
    /// </summary>
    [Theory]
    [InlineData("whole, WebP", "AA70ED3160261E8E")]
    [InlineData("whole, lossless", "7BEE203BADD5F852")]
    [InlineData("whole, JPEG 80", "8EDF032A46F223AF")]
    [InlineData("whole, JPEG 95", "E30CF14887B3BBE3")]
    [InlineData("small, WebP", "4321B1155D466F18")]
    [InlineData("small, lossless", "970A8F01D6F6EE43")]
    [InlineData("small, JPEG 80", "6127540BE2F02440")]
    [InlineData("cut and small, WebP", "FC4515AE1CF22114")]
    [InlineData("clear, WebP", "B1832964A424CD56")]
    [InlineData("clear and small, lossless", "F72E980D2C31BC63")]
    public void Files_are_the_same_everywhere(string what, string expected)
    {
        const int Width = 333, Height = 250;
        var rgba = new byte[Width * Height * 4];
        var noise = 1u;
        for (var i = 0; i < Width * Height; i++)
        {
            var (x, y) = (i % Width, i / Width);
            noise = noise * 1_664_525 + 1_013_904_223;
            var rough = x > 200 ? (int)(noise >> 27) : 0;
            var (red, green, blue) = x / 40 % 2 == y / 40 % 2 && y < 125 ? (30, 60, 200) : (x * 200 / Width + rough, y * 220 / Height + rough, (x + y) / 3);
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)red, (byte)green, (byte)blue, what.StartsWith("clear") ? (byte)Math.Clamp((x - 100) * 3, 0, 255) : (byte)255);
        }
        var request = new PhotoRequest
        {
            Width = what.StartsWith("cut") ? 60 : what.Contains("small") ? 120 : null,
            Crop = what.StartsWith("cut") ? new PhotoCrop(181, 33, 91, 70) : null,
            Quality = what.EndsWith("95") ? 95 : 80,
            Output = what.EndsWith("lossless") ? PhotoOutput.WebPLossless : what.Contains("JPEG") ? PhotoOutput.Jpeg : PhotoOutput.WebP,
        };
        var file = Done(Photo.Process(Png.Encode(new(Width, Height, rgba)), request, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(file))[..16]);
    }

    [Theory, InlineData(100, 50), InlineData(50, 100), InlineData(100, 100), InlineData(13, 13)]
    public void A_jpeg_hidden_in_another_is_not_shown(int width, int height)
    {
        // FF 00 is no marker. A reader that skips it as a segment sees one photo, a reader that looks for the next marker sees the other.
        byte[] outer = Samples.File(PhotoFormat.Jpeg, 100, 100), inner = Samples.File(PhotoFormat.Jpeg, width, height);
        var length = inner.Length - 2 + 2;
        byte[] file = [0xFF, 0xD8, 0xFF, 0x00, (byte)(length >> 8), (byte)length, .. inner.AsSpan(2), .. outer.AsSpan(2)];
        Assert.False(PhotoHeader.TryRead(file, out _));
        foreach (var request in new PhotoRequest[] { new(), new() { Width = 8 }, new() { Crop = new(0, 99, 1, 1) } })
            Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken)).Reason);
    }

    [Theory, InlineData(PhotoOutput.Png), InlineData(PhotoOutput.WebPLossless), InlineData(PhotoOutput.WebP)]
    public void Colours_that_were_made_transparent_do_not_come_back(PhotoOutput output)
    {
        var secret = new byte[48 * 48 * 4];
        for (var i = 0; i < secret.Length; i += 4)
        {
            var hidden = i / 4 % 48 < 24;
            (secret[i], secret[i + 1], secret[i + 2], secret[i + 3]) = hidden ? ((byte)(i * 7), (byte)(i * 13), (byte)200, (byte)0) : ((byte)90, (byte)90, (byte)90, (byte)255);
        }
        var file = Png.Encode(new(48, 48, secret), ct: TestContext.Current.CancellationToken);
        Assert.Equal(secret, Png.Decode(file)!.Rgba);
        var done = Assert.IsType<PhotoResult.Done>(Photo.Process(file, new() { Output = output }, cancellationToken: TestContext.Current.CancellationToken));
        var back = output == PhotoOutput.Png ? Png.Decode(done.Bytes)! : WebP.Decode(done.Bytes)!;
        for (var i = 0; i < secret.Length; i += 4)
        {
            Assert.Equal(secret[i + 3], back.Rgba[i + 3]);
            if (secret[i + 3] != 0) continue;
            if (output != PhotoOutput.WebP) Assert.Equal([0, 0, 0], back.Rgba.AsSpan(i, 3).ToArray());
            else Assert.All(back.Rgba.AsSpan(i, 3).ToArray(), value => Assert.InRange(value, 80, 100)); // the colour of its visible neighbours
        }
    }

    [Fact]
    public void Nobody_else_can_make_a_third_kind_of_result() =>
        Assert.All(typeof(PhotoResult).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic), c => Assert.True(c.IsPrivate));

    [Theory, InlineData(PhotoFormat.Jpeg), InlineData(PhotoFormat.WebP)]
    public void Garbage_in_place_of_a_profile_changes_nothing(PhotoFormat format)
    {
        var plain = Samples.File(format);
        var garbage = RandomNumberGenerator.GetBytes(300);
        byte[] file;
        if (format == PhotoFormat.Jpeg) file = [0xFF, 0xD8, 0xFF, 0xE2, (byte)(316 >> 8), 316 & 0xFF, .. "ICC_PROFILE\0"u8, 1, 1, .. garbage, .. plain.AsSpan(2)];
        else
        {
            byte[] body = [.. "VP8X"u8, 10, 0, 0, 0, 0x20, 0, 0, 0, 63, 0, 0, 47, 0, 0, .. "ICCP"u8, 300 & 0xFF, 300 >> 8, 0, 0, .. garbage, .. plain.AsSpan(12)];
            file = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, .. body];
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        }
        Assert.Same(Colour.Unknown, Colour.Of(file, format));
        var request = new PhotoRequest { Width = 20 };
        Assert.Equal(Done(Photo.Process(plain, request, cancellationToken: TestContext.Current.CancellationToken)), Done(Photo.Process(file, request, cancellationToken: TestContext.Current.CancellationToken)));
    }

    /// <summary>Damage anywhere, above all in what describes the photo, and every kind of request. KADR_FUZZ is the number of seconds for a long run.</summary>
    [Fact]
    public void Broken_photos_give_a_result_and_never_throw()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("KADR_FUZZ")?.Split(' ')[0], out var wanted) ? wanted : 0;
        var (seed, clock) = (seconds > 0 ? Random.Shared.Next() : 41, System.Diagnostics.Stopwatch.StartNew());
        var random = new Random(seed);
        using var space = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.TwoDotTwo, SKColorSpaceXyz.DisplayP3);
        using var wide = new SKBitmap(new SKImageInfo(48, 36, SKColorType.Rgba8888, SKAlphaType.Opaque, space));
        wide.Erase(new SKColor(200, 90, 40));
        List<byte[]> files = [Samples.WebP(48, 36, 90, 60), Samples.WebP(48, 36, 90, null), Samples.Gif(40, 30), Samples.File(PhotoFormat.Bmp), Samples.Progressive(),
            Samples.Encode(wide, SKEncodedImageFormat.Png), Samples.Encode(wide, SKEncodedImageFormat.Jpeg), Samples.Encode(wide, SKEncodedImageFormat.Webp),
            Samples.WithExif(Samples.File(PhotoFormat.Jpeg), 6), With(Samples.File(PhotoFormat.Png), Chunk("cICP", [12, 13, 0, 1])), With(Samples.File(PhotoFormat.Png), Chunk("gAMA", [0, 0, 0x80, 0])),
            .. ColourTableTests.Photos()];
        var outputs = Enum.GetValues<PhotoOutput>();
        var limits = new PhotoLimits { MaxPixels = 200_000 };
        var (round, done) = (0, 0);
        for (; seconds > 0 ? clock.Elapsed.TotalSeconds < seconds : round < 1_500; round++)
        {
            var broken = (byte[])files[round % files.Count].Clone();
            for (var i = random.Next(1, 6); i > 0; i--) broken[random.Next(random.Next(3) > 0 ? Math.Min(400, broken.Length) : broken.Length)] = random.Next(4) switch { 0 => 0, 1 => 255, _ => (byte)random.Next(256) };
            if (broken.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50]) && random.Next(4) > 0) try { PngTests.FixChecksums(broken); } catch (ArgumentException) { } // lengths may be damaged
            var request = new PhotoRequest
            {
                Width = random.Next(1, 60), Height = random.Next(1, 60), Output = outputs[random.Next(outputs.Length)], Quality = random.Next(1, 101),
                Fit = (PhotoFit)random.Next(3), Crop = random.Next(3) == 0 ? new(random.Next(9), random.Next(9), random.Next(1, 30), random.Next(1, 30)) : null,
                Focus = random.Next(4) == 0 ? new(random.NextDouble(), random.NextDouble()) : null,
                Background = random.Next(4) == 0 ? new(200, 100, 50) : null, MaxOutputBytes = random.Next(4) == 0 ? random.Next(1, 1500) : null,
            };
            try
            {
                if (Photo.Process(broken.AsSpan(0, random.Next(8) == 0 ? random.Next(broken.Length) : broken.Length), request, limits, TestContext.Current.CancellationToken) is PhotoResult.Done) done++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Assert.Fail($"Seed {seed}, round {round}, {request}: {e}{Environment.NewLine}{Convert.ToBase64String(broken.AsSpan(0, Math.Min(broken.Length, 3000)))}");
            }
        }
        Assert.InRange(done, round / 10, round);
        if (seconds > 0) TestContext.Current.TestOutputHelper?.WriteLine($"{round} photos, {done} still readable, seed {seed}");
    }

    private static byte[] Done(PhotoResult result) => Assert.IsType<PhotoResult.Done>(result).Bytes;

    private static byte[] With(byte[] png, byte[] chunk)
    {
        byte[] file = [.. png.AsSpan(0, 33), .. chunk, .. png.AsSpan(33)];
        PngTests.FixChecksums(file);
        return file;
    }

    private static byte[] Chunk(string name, byte[] body)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
        return [.. length, .. Encoding.ASCII.GetBytes(name), .. body, 0, 0, 0, 0];
    }

    private static byte[] Pack(byte[] data)
    {
        using var to = new MemoryStream();
        using (var zlib = new ZLibStream(to, CompressionLevel.Fastest)) zlib.Write(data);
        return to.ToArray();
    }

    private static byte[] GreyWithOddCurve() => ColourTableTests.Whole("GRAY", "XYZ ", "kTRC", [.. "para"u8, 0, 0, 0, 0, 0, 9, 0, 0, .. new byte[600]]);
}
