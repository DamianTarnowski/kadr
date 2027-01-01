using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using Kadr.Codecs;
using Xunit;

namespace Kadr.Tests;

/// <summary>Our zlib, inside PNG files, against the one that comes with .NET.</summary>
public sealed class ZlibTests
{
    private static IEnumerable<byte[]> Data()
    {
        var random = new Random(3);
        foreach (var length in new[] { 1, 2, 3, 7, 300, 5_000, 65_535, 65_536, 65_537, 98_304, 98_570, 98_571, 262_144, 400_000 })
        {
            yield return new byte[length];
            var noise = new byte[length];
            random.NextBytes(noise);
            yield return noise;
            yield return [.. noise.Select(value => (byte)(value * value >> 13))]; // like what filters leave of a photo
            yield return [.. noise.Select(value => value > 5 ? (byte)0 : value)];
            // Repeats from every distance: short ones, and those at the far end of what the format can reach.
            var repeats = new byte[length];
            for (var at = 0; at < length;)
            {
                var distance = random.Next(4) switch { 0 => random.Next(1, 40), 1 => random.Next(32_700, 32_800), _ => random.Next(1, 33_000) };
                var count = Math.Min(random.Next(1, 600), length - at);
                for (var i = 0; i < count; i++, at++) repeats[at] = at < distance || i < 2 ? (byte)random.Next(8) : repeats[at - distance];
            }
            yield return repeats;
        }
    }

    private static byte[] Zlib(byte[] data, int level, ZLibCompressionStrategy strategy = ZLibCompressionStrategy.Default)
    {
        using var file = new MemoryStream();
        using (var packed = new ZLibStream(file, new ZLibCompressionOptions { CompressionLevel = level, CompressionStrategy = strategy }, leaveOpen: true)) packed.Write(data);
        return file.ToArray();
    }

    private static byte[] Ours(byte[] data, int piece)
    {
        using var packed = new Deflate();
        for (var at = 0; at < data.Length; at += piece) packed.Write(data.AsSpan(at, Math.Min(piece, data.Length - at)));
        return packed.Finish().ToArray();
    }

    /// <summary>The data in pieces, for as long as there are any, and whether their end is in order.</summary>
    private static (List<byte[]> Pieces, bool Sound) Unpack(byte[] packed, int piece, int total)
    {
        var data = new Inflate(packed, Parts(packed, piece), piece, total, TestContext.Current.CancellationToken);
        var pieces = new List<byte[]>();
        for (var left = total; left > 0; left -= piece)
        {
            if (!data.Take(Math.Min(piece, left), out var bytes)) return (pieces, false);
            pieces.Add(bytes.ToArray());
        }
        return (pieces, data.Sound());
    }

    /// <summary>The packed data are not in one piece in a PNG. Some of the pieces may be empty.</summary>
    private static List<(int, int)> Parts(byte[] packed, int seed)
    {
        var random = new Random(seed);
        var parts = new List<(int, int)>();
        for (int at = 0, most = random.Next(3) switch { 0 => 4, 1 => 3000, _ => 1 << 20 }; at < packed.Length;)
        {
            var length = Math.Min(random.Next(most), packed.Length - at);
            parts.Add((at, length));
            at += length;
        }
        return parts;
    }

    /// <summary>The same by the one of .NET.</summary>
    private static (List<byte[]> Pieces, bool Sound) Judge(byte[] packed, int piece, int total)
    {
        var pieces = new List<byte[]>();
        try
        {
            using var data = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
            for (var left = total; left > 0; left -= piece)
            {
                var bytes = new byte[Math.Min(piece, left)];
                if (data.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) < bytes.Length) return (pieces, false);
                pieces.Add(bytes);
            }
            data.ReadAtLeast(new byte[65_536], 65_536, throwOnEndOfStream: false); // ours looks that far behind the end
            return (pieces, true);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return (pieces, false);
        }
    }

    [Fact]
    public void An_abandoned_writer_cannot_change_the_next_stream()
    {
        var data = new byte[160_000];
        new Random(11).NextBytes(data);
        var expected = Ours(data, 4096);
        var partial = new Deflate();
        partial.Write(data.AsSpan(0, 130_000));
        partial.Dispose();
        partial.Dispose();
        using var next = new Deflate();
        next.Write(data);
        Assert.Throws<ObjectDisposedException>(() => partial.Write(data));
        Assert.Throws<ObjectDisposedException>(() => { partial.Finish(); });
        Assert.Equal(expected, next.Finish().ToArray());
    }

    [Fact]
    public void What_others_pack_is_unpacked()
    {
        foreach (var data in Data())
            foreach (var (level, strategy) in new[] { (0, ZLibCompressionStrategy.Default), (1, ZLibCompressionStrategy.Default), (6, ZLibCompressionStrategy.Default), (9, ZLibCompressionStrategy.Default), (6, ZLibCompressionStrategy.HuffmanOnly), (6, ZLibCompressionStrategy.RunLengthEncoding), (6, ZLibCompressionStrategy.Fixed) })
                foreach (var piece in new[] { 1000, 40_000 })
                {
                    var (pieces, sound) = Unpack(Zlib(data, level, strategy), piece, data.Length);
                    Assert.True(sound);
                    Assert.True(data.AsSpan().SequenceEqual(pieces.SelectMany(bytes => bytes).ToArray()));
                }
    }

    [Fact]
    public void What_we_pack_is_unpacked_by_others_and_by_us()
    {
        foreach (var data in Data())
            foreach (var piece in new[] { 2305, int.MaxValue / 2 })
            {
                var packed = Ours(data, piece);
                var (pieces, sound) = Judge(packed, data.Length, data.Length);
                Assert.True(sound);
                Assert.Equal(data, pieces.Single());
                Assert.True(Unpack(packed, data.Length, data.Length) is ([var own], true) && data.AsSpan().SequenceEqual(own));
                Assert.InRange(packed.Length, 1, data.Length + data.Length / 1000 + 100);
                // The checksum covers all of it.
                packed[^1] ^= 1;
                Assert.False(Unpack(packed, data.Length, data.Length).Sound);
            }
    }

    /// <summary>Whatever repeats, a few bytes stand for each 258, wherever it begins.</summary>
    [Theory, InlineData(0), InlineData(1), InlineData(255)]
    public void What_repeats_takes_next_to_nothing(byte value)
    {
        foreach (var before in new[] { 0, 3, 10, 5000 })
        {
            var data = new byte[1_000_000];
            data.AsSpan().Fill(value);
            new Random(before).NextBytes(data.AsSpan(0, before));
            Assert.InRange(Ours(data, 3000).Length, 0, 4000 + before);
        }
    }

    /// <summary>Blocks of one byte, after which we look far, and in turns with them blocks full of places that begin alike and then differ.</summary>
    [Fact]
    public void Places_that_only_begin_alike_do_not_hold_it_up()
    {
        const int Block = 65_536;
        var random = new Random(5);
        var (photo, unkind) = (new byte[64 * Block], new byte[64 * Block]);
        for (var i = 0; i < photo.Length; i++) photo[i] = (byte)(random.Next(8) * random.Next(4));
        var starts = new byte[64 * 7];
        for (var i = 0; i < starts.Length; i++) starts[i] = (byte)random.Next(1, 3);
        for (var i = 0; i < unkind.Length; i++)
            unkind[i] = i / Block % 2 == 0 ? (byte)1 : i % 8 < 7 ? starts[i / 8 % 64 * 7 + i % 8] : (byte)(3 + (i / 8 * 41 + i / 512) % 250);
        var (fair, worst) = (double.MaxValue, double.MaxValue);
        for (var i = 0; i < 4; i++) (fair, worst) = (Math.Min(fair, Time(() => Ours(photo, 3000))), Math.Min(worst, Time(() => Ours(unkind, 3000))));
        TestContext.Current.TestOutputHelper?.WriteLine($"{worst:F1} ms, and {fair:F1} ms for a photo of the same size");
        Assert.True(worst < fair * 5, $"{worst:F1} ms, and {fair:F1} ms for a photo of the same size");
    }

    [Theory, InlineData(65_535), InlineData(65_536), InlineData(65_537)]
    public void The_checksum_is_checked_through_the_last_allowed_byte(int extra)
    {
        const int Requested = 1;
        var data = new byte[Requested + extra];
        foreach (var packed in new[] { Zlib(data, 0), Zlib(data, 6), Ours(data, 1024) })
        {
            Assert.True(Unpack(packed, 3476, Requested).Sound);
            packed[^1] ^= 1;
            Assert.Equal(extra > 65_536, Unpack(packed, 3476, Requested).Sound);
        }
    }

    /// <summary>
    /// After the picture comes a block without a code for its lengths. Each of the 258 then takes one bit and is zero, and only behind them, in the 36th byte, it is
    /// certain that the block is wrong. Until there the data are merely cut short.
    /// </summary>
    [Theory, InlineData(1, true), InlineData(35, true), InlineData(36, false), InlineData(200, false)]
    public void A_block_without_codes_is_wrong_only_when_all_its_lengths_are_there(int length, bool sound)
    {
        var block = new byte[length];
        block[0] = 2 << 1;
        byte[] file = [0x78, 0x9C, 0, 5, 0, 0xFA, 0xFF, 1, 2, 3, 4, 5, .. block];
        var (theirs, ours) = (Judge(file, 5, 5), Unpack(file, 5, 5));
        Assert.Equal((sound, sound), (theirs.Sound, ours.Sound));
        Assert.Equal([1, 2, 3, 4, 5], ours.Pieces[0]);
    }

    [Fact]
    public void Damaged_data_are_refused_in_the_same_place()
    {
        var wanted = Environment.GetEnvironmentVariable("KADR_FUZZ")?.Split(' ') ?? [];
        if (wanted.Length > 1 && wanted[1] != "Png") Assert.Skip("Another format was asked for.");
        var seconds = wanted.Length > 0 ? int.Parse(wanted[0]) : 0;
        var seed = seconds > 0 ? Random.Shared.Next() : 29;
        var random = new Random(seed);
        var sources = Data().Where(data => data.Length is > 200 and < 100_000).ToArray();
        var files = sources.SelectMany(data => new[] { (data.Length, Zlib(data, 1)), (data.Length, Zlib(data, 6)), (data.Length, Zlib(data, 6, ZLibCompressionStrategy.Fixed)), (data.Length, Ours(data, 999)) }).ToArray();
        var watch = Stopwatch.StartNew();
        var (round, whole) = (0, 0);
        for (; seconds > 0 ? watch.Elapsed.TotalSeconds < seconds : round < 4000; round++)
        {
            var (length, file) = files[random.Next(files.Length)];
            var broken = (byte[])file.Clone();
            for (var i = random.Next(3); i > 0; i--) broken[random.Next(random.Next(2) == 0 ? broken.Length : Math.Min(broken.Length, 150))] = (byte)random.Next(256);
            if (random.Next(3) == 0) broken = broken[..random.Next(broken.Length)];
            var piece = random.Next(1, 5000);
            var total = random.Next(4) == 0 ? random.Next(1, length) : length;
            var (theirs, ours) = (Judge(broken, piece, total), Unpack(broken, piece, total));
            Assert.True(theirs.Sound == ours.Sound, $"seed {seed}, round {round}: {theirs.Sound} and {ours.Sound}, {theirs.Pieces.Count} and {ours.Pieces.Count} pieces of {piece}, {total} bytes in all, {broken.Length} packed");
            // Theirs throws away what comes right before the damage, ours still hands it out.
            Assert.InRange(ours.Pieces.Count, theirs.Pieces.Count, theirs.Pieces.Count + (theirs.Sound ? 0 : 1));
            for (var i = 0; i < theirs.Pieces.Count; i++) Assert.True(theirs.Pieces[i].AsSpan().SequenceEqual(ours.Pieces[i]), $"seed {seed}, round {round}, piece {i}");
            if (ours.Sound) whole++;
        }
        Assert.InRange(whole, round / 10, round);
    }

    /// <summary>Blocks that hold nothing: stored ones of 5 bytes, those with the known codes of 10 bits, and those with their own codes of 90 bits.</summary>
    private static byte[] Empty(int kind, int length)
    {
        var bits = new List<int>();
        void Put(int value, int count) { for (var i = 0; i < count; i++) bits.Add(value >> i & 1); }
        // Eight in a row end on a whole byte whatever their length is.
        for (var block = 0; block < 8; block++)
        {
            Put(kind << 1, 3);
            if (kind == 0) { Put(0, 5); Put(0, 16); Put(0xFFFF, 16); }
            if (kind == 1) Put(0, 7);
            if (kind != 2) continue;
            // One code for the end and one for a distance, both of one bit. Before them come 138 and 118 zeros.
            Put(0, 5); Put(0, 5); Put(14, 4);
            for (var i = 0; i < 18; i++) Put(i is 2 or 17 ? 1 : 0, 3); // 18 and 1
            Put(1, 1); Put(127, 7); Put(1, 1); Put(107, 7); Put(0, 2);
            Put(0, 1);
        }
        var some = new byte[bits.Count / 8];
        for (var i = 0; i < bits.Count; i++) some[i >> 3] |= (byte)(bits[i] << (i & 7));
        var file = new byte[2 + length / some.Length * some.Length];
        (file[0], file[1]) = (0x78, 0x9C);
        for (var at = 2; at < file.Length; at += some.Length) some.CopyTo(file, at);
        return file;
    }

    /// <summary>The one of .NET takes some 16 times as long for blocks with their own codes compared with a photo, and ours is close to it.</summary>
    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public void Millions_of_empty_blocks_take_no_longer_than_they_should(int kind)
    {
        var random = new Random(8);
        var photo = new byte[4_000_000];
        for (var i = 0; i < photo.Length; i++) photo[i] = (byte)(random.Next(256) * random.Next(256) >> 11);
        var usual = Zlib(photo, 6);
        var blocks = Empty(kind, usual.Length);
        var (fair, worst) = (double.MaxValue, double.MaxValue);
        for (var i = 0; i < 5; i++)
        {
            fair = Math.Min(fair, Time(() => Assert.True(Unpack(usual, 10_000, photo.Length).Sound)));
            worst = Math.Min(worst, Time(() => Assert.False(Unpack(blocks, 10, 10).Sound)));
        }
        Assert.True(worst < fair * 50, $"{worst:F1} ms, and {fair:F1} ms for a photo of the same size");
    }

    private static double Time(Action action)
    {
        var start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public void Millions_of_empty_blocks_can_be_stopped(int kind)
    {
        var blocks = Empty(kind, 5_000_000);
        // Asked at every block, so the first one is enough to see it.
        Assert.Throws<OperationCanceledException>(() => { new Inflate(blocks, [(0, blocks.Length)], 10, 10, new CancellationToken(canceled: true)).Take(10, out _); });
        Assert.False(new Inflate(blocks, [(0, blocks.Length)], 10, 10, default).Take(10, out _));
    }

    /// <summary>A photo and a flat picture with too many colours for a palette are packed by different code.</summary>
    [Theory, InlineData(1), InlineData(40)]
    public void What_we_write_comes_back(int run)
    {
        var random = new Random(run);
        foreach (var (width, height) in new[] { (1, 1), (7, 300), (500, 9), (640, 480) })
            foreach (var alpha in new[] { 255, 0 })
            {
                var rgba = new byte[width * height * 4];
                for (var at = 0; at < rgba.Length;)
                {
                    var colour = random.Next() | alpha << 24;
                    for (var i = 0; i < run && at < rgba.Length; i++, at += 4) BinaryPrimitives.WriteInt32LittleEndian(rgba.AsSpan(at), colour);
                }
                var file = Png.Encode(new(width, height, rgba), TestContext.Current.CancellationToken);
                Assert.Equal(rgba, Png.Decode(file)!.Rgba);
                using var theirs = SkiaSharp.SKBitmap.Decode(file, new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul));
                Assert.Equal(rgba, theirs.Bytes);
            }
    }

    [Theory, InlineData(0, 8), InlineData(2, 8), InlineData(4, 8), InlineData(6, 8), InlineData(0, 16), InlineData(2, 16), InlineData(4, 16), InlineData(6, 16)]
    public void Every_filter_is_undone_as_the_specification_says(int colour, int depth)
    {
        var random = new Random(colour * 100 + depth);
        var size = colour switch { 0 => 1, 2 => 3, 4 => 2, _ => 4 } * depth / 8;
        foreach (var width in new[] { 1, 2, 3, 4, 5, 8, 9, 33, 70 })
        {
            const int Height = 40;
            var (stride, rows) = (width * size, new byte[(width * size + 1) * Height]);
            random.NextBytes(rows);
            // Small steps as well, so that not only the ends of the scale are seen.
            for (var i = 0; i < rows.Length; i++) if (random.Next(3) > 0) rows[i] = (byte)random.Next(-3, 4);
            var above = new byte[stride];
            var expected = new byte[width * Height * 4];
            for (var y = 0; y < Height; y++)
            {
                rows[y * (stride + 1)] = (byte)(y % 5);
                var row = rows.AsSpan(y * (stride + 1) + 1, stride).ToArray();
                for (var x = 0; x < stride; x++)
                {
                    int left = x < size ? 0 : row[x - size], up = above[x], corner = x < size ? 0 : above[x - size];
                    var (byLeft, byUp, byCorner) = (Math.Abs(up - corner), Math.Abs(left - corner), Math.Abs(left + up - 2 * corner));
                    row[x] += (byte)((y % 5) switch { 0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2, _ => byLeft <= byUp && byLeft <= byCorner ? left : byUp <= byCorner ? up : corner });
                }
                for (var x = 0; x < width; x++)
                {
                    var channels = size * 8 / depth;
                    int Sample(int channel) => depth == 8 ? row[x * size + channel] : (BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(x * size + channel * 2)) * 255 + 32_895) >> 16;
                    for (var channel = 0; channel < 4; channel++)
                        expected[(y * width + x) * 4 + channel] = (byte)(channel == 3 ? colour >= 4 ? Sample(channels - 1) : 255 : Sample(channels < 3 ? 0 : channel));
                }
                above = row;
            }
            var data = Ours(rows, rows.Length);
            byte[] file =
            [
                0x89, .. "PNG\r\n"u8, 0x1A, 0x0A,
                0, 0, 0, 13, .. "IHDR"u8, 0, 0, 0, (byte)width, 0, 0, 0, Height, (byte)depth, (byte)colour, 0, 0, 0, 0, 0, 0, 0,
                0, 0, (byte)(data.Length >> 8), (byte)data.Length, .. "IDAT"u8, .. data, 0, 0, 0, 0,
                0, 0, 0, 0, .. "IEND"u8, 0, 0, 0, 0,
            ];
            PngTests.FixChecksums(file);
            Assert.Equal(expected, Png.Decode(file)!.Rgba);
        }
    }
}
