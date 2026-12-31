using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Our PNG against Skia as the judge.</summary>
public sealed class PngTests
{
    [Fact]
    public void What_we_write_reads_back_exactly_in_both_decoders()
    {
        var random = new Random(7);
        foreach (var colours in new[] { 1, 2, 3, 4, 5, 16, 17, 256, 257, 100_000 })
            foreach (var opaque in new[] { true, false })
                foreach (var (width, height) in new[] { (1, 1), (7, 5), (33, 20), (300, 40) })
                {
                    var set = Enumerable.Range(0, colours).Select(_ => (uint)random.NextInt64(1L << 32) | (opaque ? 0xFF000000 : 0)).ToArray();
                    var rgba = new byte[width * height * 4];
                    for (var i = 0; i < rgba.Length; i += 4) BitConverter.TryWriteBytes(rgba.AsSpan(i), set[random.Next(colours)]);
                    var file = Png.Encode(new(width, height, rgba));
                    Assert.Equal(rgba, Png.Decode(file)!.Rgba);
                    Assert.Equal(rgba, CorpusTests.BySkia(file).Rgba);
                }
    }

    [Fact]
    public void Broken_files_give_null_and_never_throw()
    {
        using var bitmap = Samples.Quarters(40, 30, alpha: 120);
        byte[][] files = [Samples.Encode(bitmap, SKEncodedImageFormat.Png), .. HighRangeTests.Photos().Where(file => PhotoHeader.DetectFormat(file) == PhotoFormat.Png)];
        var random = new Random(11);
        for (var round = 0; round < 20_000; round++)
        {
            var broken = (byte[])files[round / 2 % files.Length].Clone();
            for (var i = random.Next(1, 6); i > 0; i--) broken[random.Next(broken.Length)] = (byte)random.Next(256);
            if (round % 2 == 0) FixChecksums(broken); // otherwise the checksum would stop nearly everything at the door
            var part = broken.AsSpan(0, random.Next(4) == 0 ? random.Next(broken.Length) : broken.Length);
            _ = Png.Decode(part, 100_000, default, Colour.Of(part, PhotoFormat.Png) as HighRange);
        }
    }

    [Theory]
    [InlineData("untouched", true)]
    [InlineData("wrong checksum", false)]
    [InlineData("extra rows", true)]
    [InlineData("extra rows, wrong checksum", false)]
    public void The_end_of_the_picture_data_is_checked(string change, bool accepted)
    {
        const int Width = 30, Height = 20;
        var random = new Random(5);
        var rows = new byte[(Width * 4 + 1) * (Height + (change.StartsWith("extra") ? 3 : 0))];
        random.NextBytes(rows);
        for (var at = 0; at < rows.Length; at += Width * 4 + 1) rows[at] = 0; // no filter
        using var packed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(rows);
        var data = packed.ToArray();
        if (change.EndsWith("wrong checksum")) data[^2] ^= 0x5A;
        byte[] file =
        [
            0x89, .. "PNG\r\n"u8, 0x1A, 0x0A,
            0, 0, 0, 13, .. "IHDR"u8, 0, 0, 0, Width, 0, 0, 0, Height, 8, 6, 0, 0, 0, 0, 0, 0, 0,
            0, 0, (byte)(data.Length >> 8), (byte)data.Length, .. "IDAT"u8, .. data, 0, 0, 0, 0,
            0, 0, 0, 0, .. "IEND"u8, 0, 0, 0, 0,
        ];
        FixChecksums(file);
        using var codec = SKCodec.Create(new MemoryStream(file));
        var skia = codec.GetPixels(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul), out _);
        Assert.Equal(accepted, Png.Decode(file) is not null);
        if (!change.Contains(',')) Assert.Equal(accepted, skia == SKCodecResult.Success); // with both at once Skia never gets to the checksum
    }

    internal static void FixChecksums(Span<byte> file)
    {
        for (var at = 8; at + 12 <= file.Length;)
        {
            var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            if (length > file.Length - at - 12) return;
            var crc = ~0u;
            foreach (var value in file.Slice(at + 4, (int)length + 4))
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ crc >> 1 : crc >> 1;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(file[(at + 8 + (int)length)..], ~crc);
            at += 12 + (int)length;
        }
    }
}
