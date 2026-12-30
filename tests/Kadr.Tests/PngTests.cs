using Kadr.Codecs;
using SkiaSharp;
using Xunit;

namespace Kadr.Tests;

/// <summary>Our PNG against Skia as the judge. Set KADR_PNGSUITE to the unpacked PngSuite folder to run the public test pictures as well.</summary>
public sealed class PngTests
{
    private static readonly string? Suite = Environment.GetEnvironmentVariable("KADR_PNGSUITE");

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
                    Assert.Equal(rgba, BySkia(file));
                }
    }

    [Fact]
    public void Broken_files_give_null_and_never_throw()
    {
        using var bitmap = Samples.Quarters(40, 30, alpha: 120);
        var file = Samples.Encode(bitmap, SKEncodedImageFormat.Png);
        var random = new Random(11);
        for (var round = 0; round < 20_000; round++)
        {
            var broken = (byte[])file.Clone();
            for (var i = random.Next(1, 6); i > 0; i--) broken[random.Next(broken.Length)] = (byte)random.Next(256);
            if (round % 2 == 0) FixChecksums(broken); // otherwise the checksum would stop nearly everything at the door
            _ = Png.Decode(broken.AsSpan(0, random.Next(4) == 0 ? random.Next(broken.Length) : broken.Length), 100_000);
        }
    }

    [Fact]
    public void Colour_description_is_read_from_chunks_and_not_from_the_picture_data()
    {
        var file = Samples.File(PhotoFormat.Png);
        Assert.False(Png.HasColourProfile(file));
        foreach (var name in new[] { "iCCP", "cICP", "gAMA", "cHRM" })
        {
            byte[] chunk = [0, 0, 0, 4, .. System.Text.Encoding.ASCII.GetBytes(name), 1, 2, 3, 4, 0, 0, 0, 0];
            Assert.True(Png.HasColourProfile([.. file.AsSpan(0, 33), .. chunk, .. file.AsSpan(33)]));
            Assert.False(Png.HasColourProfile([.. file, .. chunk])); // after the picture it means nothing
        }
    }

    [Theory]
    [InlineData("untouched", true)]
    [InlineData("wrong checksum", false)]
    [InlineData("extra rows", true)]
    public void The_end_of_the_picture_data_is_judged_as_skia_judges_it(string change, bool accepted)
    {
        const int Width = 30, Height = 20;
        var random = new Random(5);
        var rows = new byte[(Width * 4 + 1) * (Height + (change == "extra rows" ? 3 : 0))];
        random.NextBytes(rows);
        for (var at = 0; at < rows.Length; at += Width * 4 + 1) rows[at] = 0; // no filter
        using var packed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(rows);
        var data = packed.ToArray();
        if (change == "wrong checksum") data[^2] ^= 0x5A;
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
        Assert.Equal((accepted, accepted), (skia == SKCodecResult.Success, Png.Decode(file) is not null));
    }

    [Fact]
    public void Public_test_pictures_match_skia()
    {
        if (Suite is null) Assert.Skip("KADR_PNGSUITE is not set.");
        var problems = new List<string>();
        var good = 0;
        foreach (var path in Directory.GetFiles(Suite, "*.png").Order())
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var file = File.ReadAllBytes(path);
            var ours = Png.Decode(file);
            if (name.StartsWith('x')) { if (ours is not null) problems.Add($"{name}: damaged on purpose, but accepted"); continue; }
            if (ours is null) { problems.Add($"{name}: refused"); continue; }
            var skia = BySkia(file);
            var worst = skia.Length != ours.Rgba.Length ? 999 : Enumerable.Range(0, skia.Length / 4)
                .Where(i => skia[i * 4 + 3] != 0 || ours.Rgba[i * 4 + 3] != 0) // colour under full transparency does not matter
                .SelectMany(i => Enumerable.Range(i * 4, 4)).Select(i => Math.Abs(skia[i] - ours.Rgba[i])).DefaultIfEmpty().Max();
            if (worst > 1) problems.Add($"{name}: differs by {worst}"); else good++; // 16-bit samples may round the other way
        }
        Assert.True(problems.Count == 0, $"{good} good; {string.Join("; ", problems)}");
        Assert.True(good > 150, $"only {good} pictures");
    }

    private static byte[] BySkia(byte[] file)
    {
        using var codec = SKCodec.Create(new MemoryStream(file));
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul); // no colour space: raw values
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, out var pixels));
        return pixels;
    }

    private static void FixChecksums(Span<byte> file)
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
