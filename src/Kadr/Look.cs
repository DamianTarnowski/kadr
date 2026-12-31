using System.Runtime.CompilerServices;
using Kadr.Codecs;

namespace Kadr;

/// <summary>What a picture looks like at a glance: its average colour and its fingerprint. A few hundred rows are enough for that, and as many pixels in each.</summary>
internal sealed class Look(int width, int height)
{
    private const int Side = 32, Some = 256;

    private static readonly int[] Waves = [.. from wave in Enumerable.Range(0, Side) from at in Enumerable.Range(0, Side) select (int)Math.Round(4096 * Math.Cos((2 * at + 1) * wave * Math.PI / (2 * Side)))];

    private readonly long[] _light = new long[Side * Side];
    private readonly int[] _count = new int[Side * Side];
    private readonly int _every = Math.Max(1, height / Some), _step = Math.Max(1, width / Some);
    private long _red, _green, _blue, _seen;
    private int _y, _first;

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
        if (y % _every != 0) return;
        while (_first < Side - 1 && To(_first, height) <= y) _first++;
        for (var column = 0; column < Side; column++)
        {
            long red = 0, green = 0, blue = 0, seen = 0, light = 0;
            var (count, to) = (0, To(column, width));
            for (var x = From(column, width); x < to; x += _step, count++)
            {
                var pixel = row.Slice(x * 4, 4);
                int alpha = pixel[3];
                (red, green, blue, seen) = (red + pixel[0] * alpha, green + pixel[1] * alpha, blue + pixel[2] * alpha, seen + alpha);
                light += (pixel[0] * 77 + pixel[1] * 150 + pixel[2] * 29) * alpha + 65_280 * (255 - alpha); // on white
            }
            (_red, _green, _blue, _seen) = (_red + red, _green + green, _blue + blue, _seen + seen);
            // In a picture with fewer rows than cells one row belongs to several.
            for (var line = _first; line < Side && From(line, height) <= y; line++) (_light[line * Side + column], _count[line * Side + column]) = (_light[line * Side + column] + light, _count[line * Side + column] + count);
        }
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
        for (var line = 0; line < Side; line++)
            for (var wave = 0; wave < Slow; wave++)
            {
                var sum = 0L;
                for (var x = 0; x < Side; x++) sum += _light[line * Side + x] / Math.Max(1, _count[line * Side + x]) * Waves[wave * Side + x];
                across[line * Slow + wave] = sum >> 12;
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
