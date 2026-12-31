using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>
/// The grain of film, which the encoder took out of a picture and describes in a few numbers. It has to be put back in exactly, since every decoder shows
/// the same grain.
/// </summary>
internal sealed class Av1Grain
{
    private const int Wide = 82, High = 73;

    private int _seed, _scaleShift, _reach, _sumShift, _grainShift;
    private bool _fromLight, _overlap, _limited;

    /// <summary>For each plane how strong the grain is at some levels of brightness.</summary>
    private readonly (int At, int Strength)[][] _points = [[], [], []];
    private readonly int[][] _weights = [new int[25], new int[25], new int[25]];
    private readonly (int Own, int Light, int Offset)[] _mixes = new (int, int, int)[3];

    public bool Broken { get; private set; }

    public static Av1Grain Read(ref Av1Bits bits, Av1Sequence s)
    {
        var g = new Av1Grain { _seed = bits.Read(16) };
        g._points[0] = Points(ref bits, 14);
        g._fromLight = !s.Mono && bits.Flag();
        if (!s.Mono && !g._fromLight && !((s.SubX & s.SubY) == 1 && g._points[0].Length == 0))
        {
            g._points[1] = Points(ref bits, 10);
            g._points[2] = Points(ref bits, 10);
            if ((s.SubX & s.SubY) == 1 && g._points[1].Length == 0 != (g._points[2].Length == 0)) g.Broken = true;
        }
        g._scaleShift = bits.Read(2) + 8;
        g._reach = bits.Read(2);
        var count = 2 * g._reach * (g._reach + 1);
        if (g._points[0].Length > 0) Weights(ref bits, g._weights[0], count++);
        for (var plane = 1; plane < 3; plane++)
            if (g._fromLight || g._points[plane].Length > 0) Weights(ref bits, g._weights[plane], count);
        g._sumShift = bits.Read(2) + 6;
        g._grainShift = bits.Read(2);
        for (var plane = 1; plane < 3; plane++)
            if (g._points[plane].Length > 0) g._mixes[plane] = (bits.Read(8) - 128, bits.Read(8) - 128, bits.Read(9) - 256);
        g._overlap = bits.Flag();
        g._limited = bits.Flag();
        return g;

        (int, int)[] Points(ref Av1Bits bits, int most)
        {
            var points = new (int At, int Strength)[bits.Read(4)];
            for (var i = 0; i < points.Length; i++)
            {
                points[i] = (bits.Read(8), bits.Read(8));
                if (i > 0 && points[i].At <= points[i - 1].At) g.Broken = true;
            }
            if (points.Length > most) g.Broken = true;
            return points;
        }

        static void Weights(ref Av1Bits bits, int[] weights, int count)
        {
            for (var i = 0; i < count; i++) weights[i] = bits.Read(8) - 128;
        }
    }

    private bool Has(int plane) => _points[plane].Length > 0 || plane > 0 && _fromLight;

    /// <summary>Adds the grain to the finished picture.</summary>
    public void Add(Av1Frame frame, CancellationToken ct)
    {
        var (header, s) = (frame.Header, frame.Header.Sequence);
        var (wide, high, shift) = (header.Width, header.Height, s.Depth - 8);
        var patterns = Patterns(s);
        var levels = new int[3][];
        for (var plane = 0; plane < s.Planes; plane++) levels[plane] = Levels(_points[_fromLight ? 0 : plane], shift);

        // The grain comes in stripes of 32 lines, each made of blocks of 32 pixels from random places of the pattern. Two more lines and columns of each
        // overlap with the next.
        var (now, before) = (new short[3][], new short[3][]);
        for (var plane = 0; plane < s.Planes; plane++) (now[plane], before[plane]) = (new short[(wide + 40) * 34], new short[(wide + 40) * 34]);
        for (var stripe = 0; stripe * 32 < high; stripe++)
        {
            ct.ThrowIfCancellationRequested();
            (now, before) = (before, now);
            Stripe(patterns, now, stripe, wide, s);
            for (var plane = s.Planes - 1; plane >= 0; plane--)
            {
                if (!Has(plane)) continue;
                var (subX, subY) = plane == 0 ? (0, 0) : (s.SubX, s.SubY);
                var (count, stride) = (wide + subX >> subX, frame.Strides[plane]);
                for (var line = 0; line < 32 >> subY; line++)
                {
                    var y = (stripe * 32 >> subY) + line;
                    if (y >= high + subY >> subY) break;
                    var grain = now[plane].AsSpan(line * (wide + 40), count);
                    if (_overlap && stripe > 0 && line < 2 >> subY) Blend(before[plane].AsSpan((line + (32 >> subY)) * (wide + 40), count), grain, line, subY, shift);
                    Line(frame, plane, levels[plane], grain, frame.Planes[plane].AsSpan(y * stride, count), frame.Planes[0].AsSpan((y << subY) * frame.Strides[0], wide));
                }
            }
        }
    }

    private static int Random(ref int state, int bits)
    {
        var next = (state ^ state >> 1 ^ state >> 3 ^ state >> 12) & 1;
        state = state >> 1 | next << 15;
        return state >> 16 - bits & (1 << bits) - 1;
    }

    private static int Limit(int grain, int shift) => Math.Clamp(grain, -128 << shift, (128 << shift) - 1);

    /// <summary>For each plane a pattern of random numbers, where each depends on those before it.</summary>
    [MethodImpl(Lanes.Hot)]
    private int[][] Patterns(Av1Sequence s)
    {
        var numbers = Av1Tables.GrainNumbers();
        var patterns = new int[3][];
        var down = 12 - s.Depth + _grainShift;
        for (var plane = 0; plane < s.Planes; plane++)
        {
            var (subX, subY) = plane == 0 ? (0, 0) : (s.SubX, s.SubY);
            var (wide, high) = (subX == 1 ? 44 : Wide, subY == 1 ? 38 : High);
            var pattern = patterns[plane] = new int[Wide * High];
            if (!Has(plane)) continue;
            var state = _seed ^ (plane == 0 ? 0 : plane == 1 ? 0xB524 : 0x49D8);
            for (var y = 0; y < high; y++)
                for (var x = 0; x < wide; x++) pattern[y * Wide + x] = numbers[Random(ref state, 11)] + (1 << down >> 1) >> down;
            var weights = _weights[plane];
            for (var y = 3; y < high; y++)
                for (var x = 3; x < wide - 3; x++)
                {
                    var (sum, at) = (0, 0);
                    for (var dy = -_reach; dy <= 0; dy++)
                        for (var dx = -_reach; dx <= (dy == 0 ? -1 : _reach); dx++) sum += pattern[(y + dy) * Wide + x + dx] * weights[at++];
                    if (plane > 0 && _points[0].Length > 0)
                    {
                        var light = 0;
                        for (var i = 0; i <= subY; i++)
                            for (var j = 0; j <= subX; j++) light += patterns[0][((y - 3 << subY) + 3 + i) * Wide + (x - 3 << subX) + 3 + j];
                        sum += (light + (1 << subX + subY >> 1) >> subX + subY) * weights[at];
                    }
                    pattern[y * Wide + x] = Limit(pattern[y * Wide + x] + (sum + (1 << _sumShift - 1) >> _sumShift), s.Depth - 8);
                }
        }
        return patterns;
    }

    /// <summary>How strong the grain is for every level of brightness.</summary>
    private static int[] Levels((int At, int Strength)[] points, int shift)
    {
        var all = new int[257];
        if (points.Length > 0)
        {
            all.AsSpan(0, points[0].At).Fill(points[0].Strength);
            for (var i = 0; i < points.Length - 1; i++)
            {
                var (from, to) = (points[i], points[i + 1]);
                var length = to.At - from.At;
                var step = (to.Strength - from.Strength) * ((65536 + (length >> 1)) / length);
                for (var x = 0; x < length; x++) all[from.At + x] = from.Strength + (x * step + 32768 >> 16);
            }
            all.AsSpan(points[^1].At).Fill(points[^1].Strength);
        }
        if (shift == 0) return all;
        var levels = new int[256 << shift];
        for (var i = 0; i < levels.Length; i++)
        {
            var (x, rest) = (i >> shift, i & (1 << shift) - 1);
            levels[i] = all[x] + ((all[x + 1] - all[x]) * rest + (1 << shift - 1) >> shift);
        }
        return levels;
    }

    [MethodImpl(Lanes.Hot)]
    private void Stripe(int[][] patterns, short[][] to, int stripe, int wide, Av1Sequence s)
    {
        var state = _seed ^ ((stripe * 37 + 178 & 255) << 8) ^ (stripe * 173 + 105 & 255);
        for (var x = 0; x < wide; x += 32)
        {
            var place = Random(ref state, 8);
            for (var plane = 0; plane < s.Planes; plane++)
            {
                if (!Has(plane)) continue;
                var (subX, subY) = plane == 0 ? (0, 0) : (s.SubX, s.SubY);
                var from = (subY == 1 ? 6 + (place & 15) : 9 + (place & 15) * 2) * Wide + (subX == 1 ? 6 + (place >> 4) : 9 + (place >> 4) * 2);
                for (var line = 0; line < 34 >> subY; line++)
                {
                    var grain = patterns[plane].AsSpan(from + line * Wide, 34 >> subX);
                    var target = to[plane].AsSpan(line * (wide + 40) + (x >> subX), grain.Length);
                    for (var i = 0; i < grain.Length; i++)
                        target[i] = (short)(_overlap && x > 0 && i < 2 >> subX ? Mix(target[i], grain[i], i, subX, s.Depth - 8) : grain[i]);
                }
            }
        }
    }

    private static int Mix(int before, int grain, int at, int sub, int shift) =>
        Limit((sub == 1 ? before * 23 + grain * 22 : at == 0 ? before * 27 + grain * 17 : before * 17 + grain * 27) + 16 >> 5, shift);

    [MethodImpl(Lanes.Hot)]
    private static void Blend(ReadOnlySpan<short> before, Span<short> grain, int line, int subY, int shift)
    {
        for (var x = 0; x < grain.Length; x++) grain[x] = (short)Mix(before[x], grain[x], line, subY, shift);
    }

    [MethodImpl(Lanes.Hot)]
    private void Line(Av1Frame frame, int plane, int[] levels, ReadOnlySpan<short> grain, Span<ushort> pixels, ReadOnlySpan<ushort> light)
    {
        var s = frame.Header.Sequence;
        var (shift, most, half) = (s.Depth - 8, (1 << s.Depth) - 1, 1 << _scaleShift - 1);
        var (low, high) = _limited ? (16 << shift, (plane == 0 || s.Matrix == 0 ? 235 : 240) << shift) : (0, most);
        var mix = _mixes[plane];
        for (var x = 0; x < pixels.Length; x++)
        {
            int pixel = pixels[x], level = pixel;
            if (plane > 0)
            {
                level = s.SubX == 1 ? light[2 * x] + light[Math.Min(2 * x + 1, light.Length - 1)] + 1 >> 1 : light[x];
                if (!_fromLight) level = Math.Clamp((level * mix.Light + pixel * mix.Own >> 6) + (mix.Offset << shift), 0, most);
            }
            pixels[x] = (ushort)Math.Clamp(pixel + (levels[level] * grain[x] + half >> _scaleShift), low, high);
        }
    }
}
