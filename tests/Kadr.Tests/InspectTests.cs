using System.Buffers.Binary;
using System.Text;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>What <see cref="Photo.Inspect"/> tells about a file.</summary>
public sealed class InspectTests
{
    [Theory]
    [InlineData(PhotoFormat.Jpeg, true)]
    [InlineData(PhotoFormat.Jpeg, false)]
    [InlineData(PhotoFormat.Png, true)]
    [InlineData(PhotoFormat.Png, false)]
    [InlineData(PhotoFormat.WebP, true)]
    [InlineData(PhotoFormat.WebP, false)]
    public void Tells_when_and_where_the_photo_was_taken(PhotoFormat format, bool little)
    {
        var info = Photo.Inspect(Samples.WithExif(format, Exif(little, 6, "2026:12:24 18:05:09", "+01:00", "N", [52, 1, 13, 1, 4704, 100], "W", [21, 1, 30, 1, 0, 0]), 64, 48))!;
        Assert.Equal((format, 48, 64, false), (info.Format, info.Width, info.Height, info.IsAnimated));
        Assert.Equal((new DateTime(2026, 12, 24, 18, 5, 9), TimeSpan.FromHours(1)), (info.Taken, info.TakenOffset));
        Assert.Equal(52 + 13 / 60d + 47.04 / 3600, info.Location!.Value.Latitude, 9);
        Assert.Equal(-21.5, info.Location.Value.Longitude, 9);
        // What goes into a log says nothing about people.
        Assert.Equal($"{format} {info.Width}×{info.Height}", info.ToString());
    }

    [Fact]
    public void Odd_metadata_counts_as_none()
    {
        (string? Taken, string? Offset, string North, uint[] Latitude, string East, uint[] Longitude, bool HasTaken, bool HasOffset, bool HasPlace)[] all =
        [
            ("2026:12:24 18:05:09", "-03:30", "S", [90, 1, 0, 1, 0, 1], "E", [180, 1, 0, 1, 0, 1], true, true, true),
            ("2026:12:24 18:05:09\0abc", "+01:00\0\u0001", "N\0\u0001", [52, 1, 0, 1, 0, 1], "E\0\u0002", [21, 1, 0, 1, 0, 1], true, true, true), // bytes left behind the end
            ("0000:00:00 00:00:00", "+01:00", "N", [90, 1, 0, 1, 1, 1], "E", [0, 1, 0, 1, 0, 1], false, false, false),
            ("2026-12-24 18:05:09", null, "N", [0, 1, 0, 1, 0, 1], "E", [0, 1, 0, 1, 0, 1], false, false, false),
            ("2026:12:24 18:05:09", "+99:00", "N", [52, 0, 0, 1, 0, 1], "E", [21, 1, 0, 1, 0, 1], true, false, false),
            (null, "+01:00", "X", [52, 1, 0, 1, 0, 1], "E", [21, 1, 0, 1, 0, 1], false, false, false),
            ("                   ", "Z", "N", [52, 1, 0, 1, 7, 0], "E", [21, 1, 0, 1, 0, 1], false, false, false),
            ("2026:02:30 18:05:09", null, "N", [52, 1, 0, 1, 0, 1], "", [21, 1, 0, 1, 0, 1], false, false, false),
        ];
        foreach (var one in all)
        {
            var info = Photo.Inspect(Samples.WithExif(PhotoFormat.Jpeg, Exif(true, 1, one.Taken, one.Offset, one.North, one.Latitude, one.East, one.Longitude), 64, 48))!;
            Assert.Equal((one.HasTaken, one.HasOffset, one.HasPlace), (info.Taken is not null, info.TakenOffset is not null, info.Location is not null));
        }
        var plain = Photo.Inspect(Samples.File(PhotoFormat.Jpeg))!;
        Assert.Equal((64, 48, null, null, null), (plain.Width, plain.Height, plain.Taken, plain.TakenOffset, plain.Location));
    }

    [Fact]
    public void Tells_what_moves_and_what_may_be_transparent()
    {
        using var solid = Samples.Quarters(20, 10);
        using var glass = Samples.Quarters(20, 10, alpha: 90);
        var gif = Samples.Gif(20, 10);
        var image = gif.AsSpan().LastIndexOf((ReadOnlySpan<byte>)[0x2C, 0, 0, 0, 0, 20, 0, 10, 0]);
        byte[] clear = [0x21, 0xF9, 4, 1, 0, 0, 7, 0];
        var png = Samples.File(PhotoFormat.Png, 20, 10);
        var webp = Samples.File(PhotoFormat.WebP, 20, 10);
        byte[] moving = [.. "RIFF\0\0\0\0WEBPVP8X"u8, 10, 0, 0, 0, 0x02, 0, 0, 0, 19, 0, 0, 9, 0, 0, .. "ANMF"u8, 2, 0, 0, 0, 1, 2, .. "ANMF"u8, 2, 0, 0, 0, 1, 2];
        BinaryPrimitives.WriteInt32LittleEndian(moving.AsSpan(4), moving.Length - 8);
        var still = moving[..^10];
        BinaryPrimitives.WriteInt32LittleEndian(still.AsSpan(4), still.Length - 8);
        var smaller = gif.ToArray();
        smaller[image + 5]--; // the frame leaves a column of the canvas empty
        foreach (var (name, file, moves, mayBeClear) in new (string, byte[], bool, bool)[]
        {
            ("GIF", gif, false, false), ("GIF, two frames", [.. gif[..^1], .. gif[image..]], true, false), ("GIF, clear", [.. gif[..image], .. clear, .. gif[image..]], false, true),
            ("GIF, second frame clear", [.. gif[..^1], .. clear, .. gif[image..]], true, false), ("GIF, small frame", smaller, false, true),
            ("PNG", Photo("PNG", solid, SKEncodedImageFormat.Png), false, false), ("PNG, clear", Photo("PNG", glass, SKEncodedImageFormat.Png), false, true),
            ("APNG", [.. png[..33], 0, 0, 0, 8, .. "acTL"u8, 0, 0, 0, 2, 0, 0, 0, 0, 1, 2, 3, 4, .. png[33..]], true, png[25] is 4 or 6),
            ("APNG, one frame", [.. png[..33], 0, 0, 0, 8, .. "acTL"u8, 0, 0, 0, 1, 0, 0, 0, 0, 1, 2, 3, 4, .. png[33..]], false, png[25] is 4 or 6),
            ("PNG, a clear colour", [.. png[..25], 2, .. png[26..33], 0, 0, 0, 6, .. "tRNS"u8, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, .. png[33..]], false, true),
            ("WebP", webp, false, false), ("WebP, clear", Samples.WebP(20, 10, 90, 80), false, true), ("WebP, lossless, clear", Samples.WebP(20, 10, 90, null), false, true),
            ("WebP, lossless", Samples.WebP(20, 10, 255, null), false, false), ("WebP, two frames", moving, true, false), ("WebP, one frame", still, false, false),
            ("JPEG", Samples.File(PhotoFormat.Jpeg, 20, 10), false, false), ("BMP", Samples.File(PhotoFormat.Bmp, 20, 10), false, false),
        })
        {
            var info = Kadr.Photo.Inspect(file);
            Assert.True(info is { Width: 20, Height: 10 } && info.IsAnimated == moves && info.MayBeTransparent == mayBeClear, $"{name}: {info}");
        }

        static byte[] Photo(string _, SKBitmap bitmap, SKEncodedImageFormat format)
        {
            // Skia leaves opacity out only when the bitmap has none.
            using var copy = bitmap.Bytes.Where((_, i) => i % 4 == 3).All(a => a == 255) ? bitmap.Copy(SKColorType.Rgb888x) : bitmap.Copy();
            return Samples.Encode(copy, format);
        }
    }

    [Fact]
    public void Formats_that_are_known_but_not_read_are_named()
    {
        foreach (var (start, name) in new (byte[], string)[]
        {
            ([0, 0, 0, 24, .. "ftypheic"u8, 0, 0, 0, 0, .. "mif1heic"u8], "HEIC"), ([0, 0, 0, 28, .. "ftypmif1"u8, 0, 0, 0, 0, .. "mif1miafheix"u8], "HEIC"), ([0, 0, 0, 24, .. "ftypmif1"u8, 0, 0, 0, 0, .. "mif1miaf"u8], "HEIF"),
            ([0, 0, 0, 12, .. "JXL \r\n"u8, 0x87, 0x0A], "JPEG XL"), ([0xFF, 0x0A, 1, 2], "JPEG XL"), ([.. "II+\0"u8, 8, 0, 0, 0], "BigTIFF"),
        })
        {
            byte[] file = [.. start, .. new byte[100]];
            Assert.Null(Photo.Inspect(file));
            var no = Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, new(), cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(PhotoRejection.NotSupported, no.Reason);
            Assert.StartsWith(name + " ", no.Message);
        }
        foreach (var file in new[] { [], "GIF89a"u8.ToArray(), [0, 0, 0, 24, .. "ftypisom"u8, 0, 0, 0, 0, .. "mp42"u8, .. new byte[50]], [0, 0, 0, 20, .. "ftypisom"u8, 0, 0, 0, 0, .. "isom"u8, 0, 0, 0, 8, .. "freeheic"u8, .. new byte[50]], new byte[100] }) Assert.Null(Photo.Inspect(file));
    }

    [Fact]
    public void Damaged_files_do_not_throw()
    {
        var random = new Random(5);
        var exif = Exif(true, 6, "2026:12:24 18:05:09", "+01:00", "N", [52, 1, 13, 1, 4704, 100], "W", [21, 1, 30, 1, 0, 0]);
        foreach (var file in new[] { PhotoFormat.Jpeg, PhotoFormat.Png, PhotoFormat.WebP }.Select(format => Samples.WithExif(format, exif, 64, 48)).Append(Samples.Gif(64, 48)).Append(Samples.File(PhotoFormat.Bmp)).Append(Samples.Tiff()).Concat(TiffTests.Samples.TakeLast(2)))
        {
            for (var length = 0; length < Math.Min(file.Length, 700); length++) Photo.Inspect(file.AsSpan(0, length));
            for (var i = 0; i < 20_000; i++)
            {
                var broken = file.ToArray();
                for (var k = random.Next(1, 5); k > 0; k--) broken[random.Next(Math.Min(broken.Length, 600))] = random.Next(3) switch { 0 => 0, 1 => 255, _ => (byte)random.Next(256) };
                Photo.Inspect(broken);
            }
        }
    }

    /// <summary>Three tables, as cameras write them: the main one with the orientation, one about the picture and one about the place.</summary>
    private static byte[] Exif(bool little, int orientation, string? taken, string? offset, string north, uint[] latitude, string east, uint[] longitude)
    {
        List<byte> tail = [];
        const int Second = 8 + 2 + 3 * 12 + 4, Third = Second + 2 + 2 * 12 + 4, End = Third + 2 + 4 * 12 + 4;
        byte[] tables =
        [
            .. Table((0x0112, 3, 1, little ? [(byte)orientation, 0, 0, 0] : [0, (byte)orientation, 0, 0]), (0x8769, 4, 1, Long(Second)), (0x8825, 13, 1, Long(Third))),
            .. Table((0x9003, 2, Count(taken), Text(taken)), (0x9011, 2, Count(offset), Text(offset))),
            .. Table((1, 2, Count(north), Text(north)), (2, 5, 3, Numbers(latitude)), (3, 2, Count(east), Text(east)), (4, 5, 3, Numbers(longitude))),
        ];
        return [.. little ? "II*\0"u8 : "MM\0*"u8, .. Long(8), .. tables, .. tail];

        byte[] Table(params (int Tag, int Type, uint Count, byte[] Value)[] entries) =>
            [.. Short(entries.Length), .. entries.SelectMany(e => (byte[])[.. Short(e.Tag), .. Short(e.Type), .. Long(e.Count), .. e.Value]), 0, 0, 0, 0];

        uint Count(string? text) => (uint)(text?.Length ?? 0) + 1;

        byte[] Text(string? text)
        {
            byte[] bytes = [.. Encoding.ASCII.GetBytes(text ?? ""), 0];
            return bytes.Length <= 4 ? [.. bytes, .. new byte[4 - bytes.Length]] : Far(bytes);
        }

        byte[] Numbers(uint[] numbers) => Far([.. numbers.SelectMany(Long)]);

        byte[] Far(byte[] bytes)
        {
            var at = (uint)(End + tail.Count);
            tail.AddRange(bytes);
            return Long(at);
        }

        byte[] Long(uint value) => little ? BitConverter.GetBytes(value) : [.. BitConverter.GetBytes(value).Reverse()];

        byte[] Short(int value) => little ? [(byte)value, (byte)(value >> 8)] : [(byte)(value >> 8), (byte)value];
    }
}
