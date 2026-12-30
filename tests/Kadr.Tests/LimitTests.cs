using System.Buffers.Binary;
using Kadr.Codecs;
using Xunit;

namespace Kadr.Tests;

/// <summary>What a hostile file may cost.</summary>
public sealed class LimitTests
{
    private static readonly PhotoRequest Small = new() { Width = 32 };

    [Theory, InlineData(PhotoFormat.Png), InlineData(PhotoFormat.Jpeg)]
    public void A_tiny_file_that_claims_to_be_huge_takes_no_memory(PhotoFormat format)
    {
        var file = Samples.File(format);
        if (format == PhotoFormat.Png)
        {
            BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(16), 8000);
            BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(20), 8000);
            PngTests.FixChecksums(file);
        }
        else
        {
            var frame = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 5), 8000);
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 7), 8000);
        }
        Assert.True(PhotoHeader.TryRead(file, out var header) && header.Pixels == 64_000_000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(PhotoRejection.Damaged, Assert.IsType<PhotoResult.Rejected>(Photo.Process(file, Small, ct: TestContext.Current.CancellationToken)).Reason);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
    }

    [Fact]
    public async Task A_huge_jpeg_behind_a_long_exif_is_turned_away_early()
    {
        var file = Samples.WithExif(Samples.File(PhotoFormat.Jpeg), 1, new string('x', 12_000));
        var frame = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 5), 60_000);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 7), 60_000);
        using var slow = new Trickle([.. file, .. new byte[5_000_000]]);
        var result = await Photo.ProcessAsync(slow, Small, ct: TestContext.Current.CancellationToken);
        Assert.Equal(PhotoRejection.TooLarge, Assert.IsType<PhotoResult.Rejected>(result).Reason);
        Assert.InRange(slow.Given, 12_000, 40_000);
    }

    [Theory, InlineData(1, 6), InlineData(2, 1)]
    public void Orientation_counts_only_as_a_single_value(byte count, int expected)
    {
        var tiff = Samples.BigEndianExif(6);
        tiff[17] = count; // with more values the field holds an address, not an orientation
        Assert.Equal(expected, Exif.Orientation(Samples.WithExif(PhotoFormat.Jpeg, tiff, 40, 30), PhotoFormat.Jpeg));
    }

    [Theory, InlineData(PhotoFormat.Png), InlineData(PhotoFormat.Jpeg)]
    public void Work_stops_in_the_middle_of_a_photo(PhotoFormat format)
    {
        var file = Samples.File(format, 64, 64);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => format == PhotoFormat.Png ? Png.Decode(file, ct: stop.Token) : Jpeg.Decode(file, ct: stop.Token));
        Assert.Throws<OperationCanceledException>(() => Png.Encode(new(8, 8, new byte[256]), ct: stop.Token));
    }

    /// <summary>A network stream: no length, and a little at a time.</summary>
    private sealed class Trickle(byte[] data) : MemoryStream(data)
    {
        public long Given { get; private set; }
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span[..Math.Min(buffer.Length, 1400)]);
            Given += read;
            return ValueTask.FromResult(read);
        }
    }
}
