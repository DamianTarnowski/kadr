using System.Buffers.Binary;
using Kadr.Codecs;
using Xunit;

namespace Kadr.Tests;

/// <summary>What a hostile file may cost.</summary>
public sealed class LimitTests
{
    private static readonly PhotoRequest Small = new() { Width = 32 };

    [Theory, InlineData(PhotoFormat.Png), InlineData(PhotoFormat.Jpeg), InlineData(PhotoFormat.WebP)]
    public void A_tiny_file_that_claims_to_be_huge_takes_no_memory(PhotoFormat format)
    {
        var file = Samples.File(format);
        if (format == PhotoFormat.Png)
        {
            BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(16), 8000);
            BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(20), 8000);
            PngTests.FixChecksums(file);
        }
        else if (format == PhotoFormat.WebP)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(26), 8000);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(28), 8000);
        }
        else
        {
            var frame = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 5), 8000);
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 7), 8000);
        }
        Assert.True(PhotoHeader.TryRead(file, out var header) && header.Pixels == 64_000_000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, Small, cancellationToken: TestContext.Current.CancellationToken)).Reason);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
    }

    [Fact]
    public void Code_tables_of_a_lossless_webp_have_their_own_limit()
    {
        // 65,536 sets of codes, each about 2,600 entries long. Together they would take 700 MB.
        var bits = new BitWriter();
        const int Side = 4096;
        bits.Put(0x2F, 8); bits.Put(Side - 1, 14); bits.Put(Side - 1, 14); bits.Put(0, 4);
        bits.Put(0, 1);                                                // no transforms
        bits.Put(1, 1); bits.Put(11, 4);                               // the largest memory of colours
        bits.Put(1, 1); bits.Put(4 - 2, 3);                            // a set for every block of 16×16
        bits.Put(0, 1);
        foreach (var green in new[] { true, false })                   // numbers of the sets, eight plain bits in green and in red
        {
            bits.Codes((16, 1), (18, 1));
            for (var i = 0; i < 43; i++) { bits.Put(0, 1); bits.Put(i < 42 ? 3 : 1, 2); }
            if (green) { bits.Put(1, 1); bits.Put(24 - 11, 7); }
        }
        for (var i = 0; i < 3; i++) bits.Put(1, 4);                    // blue, alpha and distance: always zero
        for (var i = 0; i < 65_536; i++) { bits.Reversed(i & 255); bits.Reversed(i >> 8); }
        for (var set = 0; set < 30_000; set++)
        {
            bits.Codes((16, 1), (11, 2), (12, 2));
            bits.Put(0b01, 2);
            for (var i = 0; i < 295; i++) { bits.Put(0, 1); bits.Put(i < 294 ? 3 : 0, 2); }
            bits.Put(0b11, 2);
            for (var i = 0; i < 93; i++) { bits.Put(0, 1); bits.Put(3, 2); }
            bits.Put(0b11, 2);
            for (var i = 0; i < 4; i++) bits.Put(1, 4);
        }
        var body = bits.Bytes.ToArray();
        byte[] file = [.. "RIFF"u8, .. BitConverter.GetBytes(body.Length + 12), .. "WEBPVP8L"u8, .. BitConverter.GetBytes(body.Length), .. body, 0];
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, Small, cancellationToken: TestContext.Current.CancellationToken)).Reason);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 100_000_000, 260_000_000); // 64 MB of it is the picture
    }

    private sealed class BitWriter
    {
        private static readonly int[] Order = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        private int _bits, _count;

        public List<byte> Bytes { get; } = [];

        public void Put(int value, int count)
        {
            for (var i = 0; i < count; i++)
            {
                _bits |= (value >> i & 1) << _count;
                if (++_count < 8) continue;
                Bytes.Add((byte)_bits);
                (_bits, _count) = (0, 0);
            }
        }

        public void Reversed(int value) { for (var i = 7; i >= 0; i--) Put(value >> i, 1); }

        /// <summary>The code in which lengths of the next code are written.</summary>
        public void Codes(params (int Symbol, int Length)[] used)
        {
            Put(0, 1);
            Put(15, 4);
            foreach (var symbol in Order) Put(used.FirstOrDefault(u => u.Symbol == symbol && u.Length > 0).Length, 3);
            Put(0, 1);
        }
    }

    [Fact]
    public void Limits_themselves_have_limits()
    {
        var file = Samples.File(PhotoFormat.Png);
        foreach (var limits in new PhotoLimits[] { new() { MaxSide = 65_536 }, new() { MaxBytes = int.MaxValue }, new() { MaxPixels = long.MaxValue }, new() { MaxSide = 0 } })
            Assert.ThrowsAny<ArgumentException>(() => Photo.Process(file, Small, limits));
        Assert.Equal(new PhotoLimits(), PhotoLimits.Default);
        Assert.Equal(Enum.GetValues<PhotoFormat>().Except([PhotoFormat.Tiff, PhotoFormat.Pixels]), PhotoLimits.Default.Formats.Order());
    }

    [Fact]
    public async Task A_huge_jpeg_behind_a_long_exif_is_turned_away_early()
    {
        var file = Samples.WithExif(Samples.File(PhotoFormat.Jpeg), 1, new string('x', 12_000));
        var frame = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 5), 60_000);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 7), 60_000);
        using var slow = new Trickle([.. file, .. new byte[5_000_000]]);
        var result = await Photo.ProcessAsync(slow, Small, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PhotoRejection.TooLarge, Assert.IsType<PhotoResult.Rejected>(result).Reason);
        Assert.InRange(slow.Given, 12_000, 40_000);
    }

    [Fact]
    public async Task No_more_than_the_limit_is_taken_from_a_stream()
    {
        using var stream = new Trickle([.. Samples.File(PhotoFormat.Png), .. new byte[200_000]]) { Most = int.MaxValue };
        var result = await Photo.ProcessAsync(stream, Small, new() { MaxBytes = 1024 }, TestContext.Current.CancellationToken);
        Assert.Equal(PhotoRejection.TooManyBytes, Assert.IsType<PhotoResult.Rejected>(result).Reason);
        Assert.InRange(stream.Given, 1, 1025);
        var file = Samples.File(PhotoFormat.Png);
        using var exact = new Trickle(file) { Most = int.MaxValue };
        Assert.IsType<PhotoResult.Done>(await Photo.ProcessAsync(exact, Small, new() { MaxBytes = file.Length }, TestContext.Current.CancellationToken));
    }

    [Theory, InlineData(1, 6), InlineData(2, 1)]
    public void Orientation_counts_only_as_a_single_value(byte count, int expected)
    {
        var tiff = Samples.BigEndianExif(6);
        tiff[17] = count; // with more values the field holds an address, not an orientation
        Assert.Equal(expected, new Exif(Samples.WithExif(PhotoFormat.Jpeg, tiff, 40, 30), PhotoFormat.Jpeg).Orientation);
    }

    [Theory, InlineData(PhotoFormat.Png), InlineData(PhotoFormat.Jpeg), InlineData(PhotoFormat.WebP)]
    public void Work_stops_in_the_middle_of_a_photo(PhotoFormat format)
    {
        var file = Samples.File(format, 64, 64);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => format switch
        {
            PhotoFormat.Png => Png.Decode(file, ct: stop.Token),
            PhotoFormat.WebP => WebP.Decode(file, ct: stop.Token),
            _ => Jpeg.Decode(file, ct: stop.Token),
        });
        Assert.Throws<OperationCanceledException>(() => Png.Encode(new(8, 8, new byte[256]), ct: stop.Token));
    }

    [Fact]
    public void Endless_skips_in_a_bitmap_lead_nowhere()
    {
        var file = new byte[54 + 1024 + 40_000_000];
        "BM"u8.CopyTo(file);
        foreach (var (at, value) in new[] { (10, 54 + 1024), (14, 40), (18, 8), (22, 8), (26, 1 | 8 << 16), (30, 1) }) BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at), value);
        Assert.NotNull(Bmp.Decode([.. file.AsSpan(0, 54 + 1024), 8, 0, 0, 1])); // the header is fine
        for (var at = 54 + 1024; at < file.Length; at += 4) (file[at + 1], file[at + 2]) = (2, 255); // 255 to the right, ten million times
        Assert.Null(Bmp.Decode(file));
        for (var at = 54 + 1024; at < file.Length; at += 4) (file[at + 1], file[at + 2], file[at + 3]) = (2, 255, 255);
        Assert.NotNull(Bmp.Decode(file)); // every row was passed, so the picture is whole and empty
        for (var at = 54 + 1024; at < file.Length; at += 2) (file[at], file[at + 1]) = (255, 0); // five billion pixels in one row
        Assert.Null(Bmp.Decode(file));
    }

    [Theory, InlineData(PhotoFormat.Bmp), InlineData(PhotoFormat.Gif)]
    public void Short_files_of_simple_formats_take_no_memory_either(PhotoFormat format)
    {
        var file = format == PhotoFormat.Gif ? Samples.Gif(40, 30) : Samples.File(format, 40, 30);
        if (format == PhotoFormat.Bmp)
        {
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(18), 8000);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(22), 8000);
        }
        else
        {
            var frame = file.AsSpan().LastIndexOf((ReadOnlySpan<byte>)[0x2C, 0, 0, 0, 0, 40, 0, 30, 0]);
            foreach (var at in new[] { 6, 8, frame + 5, frame + 7 }) BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at), 8000);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Null(CorpusTests.Decode(file));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
    }

    [Fact]
    public void A_gif_frame_larger_than_its_canvas_is_cut()
    {
        var file = Samples.Gif(40, 30);
        var whole = Gif.Decode(file)!;
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(6), 33);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), 20);
        var cut = Gif.Decode(file, 33 * 20)!;
        Assert.Equal((33, 20), (cut.Width, cut.Height));
        Assert.Equal(whole.Rgba.AsSpan((19 * 40 + 5) * 4, 28 * 4), cut.Rgba.AsSpan((19 * 33 + 5) * 4, 28 * 4));
    }

    [Fact]
    public void Strange_colour_profiles_never_throw()
    {
        // Every number is finite, but light times primaries is not.
        var wild = Profile([1, 0, 0], [0, 1, 0], [0, 0, 1], 1, 26, 30, 0);
        var usual = Profile([0.4361, 0.2225, 0.0139], [0.3851, 0.7169, 0.0971], [0.1431, 0.0606, 0.7139], 3, 2.4, 1 / 1.055, 0.055 / 1.055, 1 / 12.92, 0.04045);
        Assert.Null(Colour.OfProfile(usual)); // sRGB itself: nothing to do
        var random = new Random(31);
        for (var round = 0; round < 3000; round++)
        {
            var profile = (byte[])(round % 2 == 0 ? wild : usual).Clone();
            for (var i = round == 0 ? 0 : random.Next(1, 8); i > 0; i--) profile[random.Next(128, profile.Length)] = (byte)random.Next(256);
            var colour = Colour.OfProfile(profile.AsSpan(0, random.Next(20) == 0 ? random.Next(profile.Length) : profile.Length));
            if (round == 0) Assert.NotSame(Colour.Unknown, colour); // it has to get as far as the arithmetic
            if (colour != Colour.Unknown) colour?.Apply(new(2, 1, [255, 255, 0, 255, 9, 200, 130, 0]));
        }

        static byte[] Profile(double[] red, double[] green, double[] blue, int kind, params double[] curve)
        {
            byte[] tone = [.. "para"u8, 0, 0, 0, 0, 0, (byte)kind, 0, 0, .. curve.SelectMany(Fixed)];
            var tags = new (string Name, byte[] Body)[] { ("rXYZ", Point(red)), ("gXYZ", Point(green)), ("bXYZ", Point(blue)), ("rTRC", tone), ("gTRC", tone), ("bTRC", tone) };
            var profile = new List<byte>(new byte[128]);
            void Put(int at, string text) { for (var i = 0; i < text.Length; i++) profile[at + i] = (byte)text[i]; }
            Put(16, "RGB ");
            Put(20, "XYZ ");
            Put(36, "acsp");
            profile.AddRange(Whole(tags.Length));
            var at = 132 + tags.Length * 12;
            foreach (var (name, body) in tags)
            {
                profile.AddRange([.. System.Text.Encoding.ASCII.GetBytes(name), .. Whole(at), .. Whole(body.Length)]);
                at += body.Length;
            }
            foreach (var (_, body) in tags) profile.AddRange(body);
            return [.. profile];
        }

        static byte[] Point(double[] xyz) => [.. "XYZ "u8, 0, 0, 0, 0, .. xyz.SelectMany(Fixed)];
        static byte[] Fixed(double value) => Whole((int)Math.Round(value * 65_536));
        static byte[] Whole(int value) { var bytes = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); return bytes; }
    }

    /// <summary>A network stream: no length, and a little at a time.</summary>
    private sealed class Trickle(byte[] data) : MemoryStream(data)
    {
        public long Given { get; private set; }
        public int Most { get; init; } = 1400;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span[..Math.Min(buffer.Length, Most)]);
            Given += read;
            return ValueTask.FromResult(read);
        }
    }
}
