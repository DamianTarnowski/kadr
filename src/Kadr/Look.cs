using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr;

/// <summary>What a picture looks like at a glance: its average colour and its fingerprint. Every pixel counts: with only some of them a pattern of lines could pass for one of its colours.</summary>
internal sealed class Look(int width, int height)
{
    private const int Side = 32;

    private static readonly int[] Waves = BuildWaves();

    private readonly long[] _light = new long[Side * Side];
    private long _red, _green, _blue, _seen;
    private int _y, _first;

    private static int[] BuildWaves()
    {
        var waves = new int[Side * Side];
        for (var i = 0; i < waves.Length; i++) waves[i] = (int)Math.Round(4096 * Math.Cos((2 * (i % Side) + 1) * (i / Side) * Math.PI / (2 * Side)));
        return waves;
    }

    public static Look At(Pixels picture)
    {
        var look = new Look(picture.Width, picture.Height);
        for (var y = 0; y < picture.Height; y++) look.Add(picture.Rgba.AsSpan(y * picture.Width * 4, picture.Width * 4));
        return look;
    }

    /// <summary>Transparent pixels count as far as they are seen. White when there is nothing to see.</summary>
    public PhotoColor Colour => _seen == 0 ? PhotoColor.White : new((byte)((_red + _seen / 2) / _seen), (byte)((_green + _seen / 2) / _seen), (byte)((_blue + _seen / 2) / _seen));

    private static int From(int cell, int length) => (int)((long)cell * length / Side);

    private static int To(int cell, int length) => Math.Max(From(cell, length) + 1, From(cell + 1, length));

    /// <summary>The next row.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Add(ReadOnlySpan<byte> row)
    {
        var y = _y++;
        while (_first < Side - 1 && To(_first, height) <= y) _first++;
        for (var column = 0; column < Side; column++)
        {
            var (from, to) = (From(column, width), To(column, width));
            var (red, green, blue, seen) = Sum(row[(from * 4)..(to * 4)]);
            if (width >= Side) (_red, _green, _blue, _seen) = (_red + red, _green + green, _blue + blue, _seen + seen);
            var light = red * 77 + green * 150 + blue * 29 + 65_280 * (255L * (to - from) - seen); // on white
            _light[_first * Side + column] += light;
            // Only a picture shorter than the grid can share a row between cells.
            if (height < Side)
                for (var line = _first + 1; line < Side && From(line, height) <= y; line++) _light[line * Side + column] += light;
        }
        if (width >= Side) return;
        // Here the same pixel belongs to several cells.
        var all = Sum(row[..(width * 4)]);
        (_red, _green, _blue, _seen) = (_red + all.Red, _green + all.Green, _blue + all.Blue, _seen + all.Seen);
    }

    /// <summary>The colours times opacity, and opacity itself. For a few thousand pixels at most, or the numbers would not fit.</summary>
    [MethodImpl(Lanes.Hot)]
    private static (long Red, long Green, long Blue, long Seen) Sum(ReadOnlySpan<byte> pixels)
    {
        var (red, green, blue, seen, i) = (0L, 0L, 0L, 0L, 0);
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixels.Length >= 16)
        {
            var (one, reds, greens, blues, alphas) = (Vector128.Create(255u), Vector128<uint>.Zero, Vector128<uint>.Zero, Vector128<uint>.Zero, Vector128<uint>.Zero);
            for (; i + 16 <= pixels.Length; i += 16)
            {
                var four = Vector128.Create(pixels.Slice(i, 16)).AsUInt32();
                var alpha = four >>> 24;
                (reds, greens, blues, alphas) = (reds + (four & one) * alpha, greens + (four >>> 8 & one) * alpha, blues + (four >>> 16 & one) * alpha, alphas + alpha);
            }
            (red, green, blue, seen) = (Vector128.Sum(reds), Vector128.Sum(greens), Vector128.Sum(blues), Vector128.Sum(alphas));
        }
        for (; i + 3 < pixels.Length; i += 4)
        {
            int alpha = pixels[i + 3];
            (red, green, blue, seen) = (red + pixels[i] * alpha, green + pixels[i + 1] * alpha, blue + pixels[i + 2] * alpha, seen + alpha);
        }
        return (red, green, blue, seen);
    }

    /// <summary>
    /// The 64 slowest waves of light across the picture and down it, one bit for each: whether it is stronger than half of them. Null when the picture is all the same,
    /// so that there is nothing to know it by.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public PhotoFingerprint? Fingerprint()
    {
        const int Slow = 11;
        Span<long> across = stackalloc long[Side * Slow];
        Span<long> row = stackalloc long[Side];
        for (var line = 0; line < Side; line++)
        {
            // Each cell is the Cartesian product of its column and row intervals.
            // Divide once per cell, before applying the eleven waves to the row.
            int rows = To(line, height) - From(line, height);
            for (var x = 0; x < Side; x++)
                row[x] = _light[line * Side + x] / (rows * (To(x, width) - From(x, width)));
            for (var wave = 0; wave < Slow; wave++)
            {
                var sum = 0L;
                for (var x = 0; x < Side; x++) sum += row[x] * Waves[wave * Side + x];
                across[line * Slow + wave] = sum >> 12;
            }
        }
        Span<long> waves = stackalloc long[64], sorted = stackalloc long[64];
        var (next, strongest) = (0, 0L);
        // From the slowest on, without the average, which only says how light the picture is.
        for (var both = 1; next < 64; both++)
            for (var down = 0; down <= both && next < 64; down++)
            {
                var sum = 0L;
                for (var line = 0; line < Side; line++) sum += across[line * Slow + both - down] * Waves[down * Side + line];
                waves[next++] = sum >> 12;
                strongest = Math.Max(strongest, Math.Abs(sum >> 12));
            }
        if (strongest < 65_280L * Side * Side / 2) return null; // waves of one level of 255
        waves.CopyTo(sorted);
        sorted.Sort();
        var bits = 0UL;
        for (var i = 0; i < 64; i++) if (waves[i] > sorted[31]) bits |= 1UL << i;
        return new(bits);
    }
}
