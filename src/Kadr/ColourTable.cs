using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Colours described by a table, as in the profiles of printers and in some for RGB: a curve for each channel, a grid of measured colours with blending in
/// between, and more curves on the way out. ICC.1:2022, types <c>mft1</c>, <c>mft2</c> and <c>mAB</c>, for three channels or four inks.
/// </summary>
internal sealed class ColourTable : Colour
{
    private const int Fine = 4095; // steps of the curves behind the grid
    private const int One = 1 << 16;

    private readonly Place[][] _places; // for every channel and stored byte
    private readonly int[] _steps; // from one point of the grid to the next, for every channel
    private readonly Vector128<float>[] _grid;
    private readonly float[][] _curves; // behind the grid
    private readonly float[]? _matrix; // three rows of four, between those curves and the last ones
    private readonly float[][]? _last;
    private readonly bool _lab;

    /// <summary>The point of the grid before a value, and how far the value lies towards the next one, in 1/65,536 and with the number of the channel below.</summary>
    private readonly record struct Place(int Before, int Part);

    private ColourTable(Place[][] places, int[] steps, Vector128<float>[] grid, float[][] curves, float[]? matrix, float[][]? last, bool lab) =>
        (_places, _steps, _grid, _curves, _matrix, _last, _lab) = (places, steps, grid, curves, matrix, last, lab);

    public override bool Ink => _places.Length == 4;

    /// <summary>For inks every program shrinks first, so they count as near enough.</summary>
    public override int LevelsFromSrgb
    {
        get
        {
            if (Ink) return 12;
            var ramp = new Pixels(256, 1, [.. Enumerable.Range(0, 1024).Select(i => (byte)(i / 4))]);
            Apply(ramp);
            return Enumerable.Range(0, 256).Max(i => Math.Abs(ramp.Rgba[i * 4 + 1] - i));
        }
    }

    /// <summary>Null when the table is damaged or of a kind that does not fit.</summary>
    public static ColourTable? Read(ReadOnlySpan<byte> tag, int channels, bool lab)
    {
        if (tag.Length < 32 || tag[8] != channels || tag[9] != 3) return null;
        return tag.StartsWith("mAB "u8) ? ReadNew(tag, channels, lab) : tag.StartsWith("mft1"u8) || tag.StartsWith("mft2"u8) ? ReadOld(tag, channels, lab) : null;
    }

    private static ColourTable? ReadOld(ReadOnlySpan<byte> tag, int channels, bool lab)
    {
        var wide = tag[3] == '2';
        var points = tag[10];
        var (first, last, at) = (256, 256, 48);
        if (wide)
        {
            if (tag.Length < 52) return null;
            (first, last, at) = (BinaryPrimitives.ReadUInt16BigEndian(tag[48..]), BinaryPrimitives.ReadUInt16BigEndian(tag[50..]), 52);
        }
        if (points < 2 || first < 2 || last < 2) return null;
        var size = Enumerable.Repeat((int)points, channels).ToArray();
        var count = Points(size);
        var unit = wide ? 2 : 1;
        if (tag.Length < at + ((long)first * channels + count * 3 + last * 3L) * unit) return null;
        var values = Numbers(tag[at..], (int)(first * channels + count * 3 + last * 3), wide);
        var ways = new Func<double, double>[channels];
        for (var c = 0; c < channels; c++) ways[c] = Between(values.AsMemory(c * first, first));
        var curves = new float[3][];
        for (var c = 0; c < 3; c++) curves[c] = Sample(Between(values.AsMemory((int)(first * channels + count * 3 + c * last), last)), Fine);
        return Build(size, ways, values.AsSpan(first * channels, (int)count * 3), curves, null, null, lab, old: wide);
    }

    private static ColourTable? ReadNew(ReadOnlySpan<byte> tag, int channels, bool lab)
    {
        var offsets = new int[5]; // last curves, matrix, middle curves, grid, first curves
        for (var i = 0; i < 5; i++)
        {
            var offset = BinaryPrimitives.ReadUInt32BigEndian(tag[(12 + i * 4)..]);
            if (offset > tag.Length) return null;
            offsets[i] = (int)offset;
        }
        if (offsets[0] == 0 || Curves(tag, offsets[0], 3) is not { } last) return null;
        float[]? matrix = null;
        if (offsets[1] != 0)
        {
            if (tag.Length - offsets[1] < 48) return null;
            matrix = new float[12];
            for (var i = 0; i < 9; i++) matrix[i / 3 * 4 + i % 3] = (float)Fixed(tag[(offsets[1] + i * 4)..]);
            for (var i = 0; i < 3; i++) matrix[i * 4 + 3] = (float)Fixed(tag[(offsets[1] + 36 + i * 4)..]);
        }
        var middle = offsets[2] == 0 ? null : Curves(tag, offsets[2], 3);
        if (offsets[2] != 0 && middle is null) return null;
        var through = middle?.Select(curve => Sample(curve, Fine)).ToArray();
        var end = last.Select(curve => Sample(curve, Fine)).ToArray();
        if (offsets[3] == 0)
        {
            // Without a grid the curves work on the channels themselves. A grid of two points that changes nothing does the same.
            if (channels != 3) return null;
            var ways = middle ?? [x => x, x => x, x => x];
            var corners = new float[24];
            for (var i = 0; i < 8; i++) (corners[i * 3], corners[i * 3 + 1], corners[i * 3 + 2]) = (i >> 2, i >> 1 & 1, i & 1);
            return Build([2, 2, 2], ways, corners, null, matrix, end, lab, old: false);
        }
        var body = tag[offsets[3]..];
        if (body.Length < 20 || body[16] is not (1 or 2) || offsets[4] == 0 || Curves(tag, offsets[4], channels) is not { } first) return null;
        var size = new int[channels];
        for (var c = 0; c < channels; c++) if ((size[c] = body[c]) < 2) return null;
        var count = Points(size);
        if (body.Length - 20 < count * 3 * body[16]) return null;
        return Build(size, first, Numbers(body[20..], (int)count * 3, body[16] == 2), through, matrix, end, lab, old: false);
    }

    private static ColourTable? Build(int[] size, Func<double, double>[] ways, ReadOnlySpan<float> values, float[][]? curves, float[]? matrix, float[][]? last, bool lab, bool old)
    {
        var channels = size.Length;
        var steps = new int[channels];
        for (int c = channels - 1, step = 1; c >= 0; step *= size[c--]) steps[c] = step;
        var places = new Place[channels][];
        for (var c = 0; c < channels; c++)
        {
            places[c] = new Place[256];
            for (var i = 0; i < 256; i++)
            {
                // Files with inks store them upside down: 255 means none.
                var value = ways[c]((channels == 4 ? 255 - i : i) / 255d);
                if (!double.IsFinite(value)) return null;
                var at = Math.Clamp(value, 0, 1) * (size[c] - 1);
                var before = Math.Min((int)at, size[c] - 2);
                places[c][i] = new(before * steps[c], (int)Math.Round((at - before) * One) << 2 | c);
            }
        }
        var grid = new Vector128<float>[values.Length / 3];
        for (var i = 0; i < grid.Length; i++) grid[i] = Vector128.Create(values[i * 3], values[i * 3 + 1], values[i * 3 + 2], 0);
        // Where there are no curves behind the grid, the last ones take their place.
        if (curves is null && matrix is null) (curves, last) = (last, null);
        curves ??= Enumerable.Repeat(Sample(x => x, Fine), 3).ToArray();
        foreach (var curve in curves.Concat(last ?? []).Append(matrix ?? [])) if (Array.Exists(curve, x => !float.IsFinite(x))) return null;

        // The curves at the very end also do what can be done to each number alone: towards the roots that Lab is made of, or to the scale of XYZ.
        // In 16-bit tables of the older kind 0xFF00 stands for L = 100, not 0xFFFF.
        var (light, tint) = old ? (100 * 65_535 / 65_280f, 65_535 / 256f) : (100, 255);
        float[][] end = [.. (last ?? curves).Select((curve, i) => Array.ConvertAll(curve, x => !lab ? x * (65_535 / 32_768f) : i == 0 ? (x * light + 16) / 116 : (x * tint - 128) / (i == 1 ? 500 : -200)))];
        return last is null ? new(places, steps, grid, end, matrix, null, lab) : new(places, steps, grid, curves, matrix, end, lab);
    }

    public override void Apply(Pixels picture, CancellationToken ct = default)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        ReadOnlySpan<Place> first = _places[0], second = _places[1], third = _places[2], fourth = Ink ? _places[3] : default;
        var (seen, answer) = (0u, 0u);
        for (var i = 0; i < pixels.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            var pixel = pixels[i];
            var colour = Ink ? pixel : pixel & 0x00FFFFFF;
            if (colour != seen || i == 0) // neighbours are often the same
            {
                var (a, b, c) = (first[(byte)colour], second[(byte)(colour >> 8)], third[(byte)(colour >> 16)]);
                seen = colour;
                answer = Finish(Ink ? Between(a, b, c, fourth[(byte)(colour >> 24)]) : Between(a, b, c, default));
            }
            pixels[i] = Ink ? answer | 0xFF000000 : answer | pixel & 0xFF000000;
        }
    }

    /// <summary>
    /// Between the points of the grid. From the point before the value the way leads along one channel after another, the one with the longest way first,
    /// and only the points it passes count. That is closer to the measured colours than blending all corners, above all in greys.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<float> Between(Place a, Place b, Place c, Place d)
    {
        ReadOnlySpan<Vector128<float>> grid = _grid;
        ReadOnlySpan<int> steps = _steps;
        var (one, two, three, four) = (a.Part, b.Part, c.Part, d.Part);
        Sort(ref one, ref two);
        Sort(ref three, ref four);
        Sort(ref one, ref three);
        Sort(ref two, ref four);
        Sort(ref two, ref three);

        var rest = Vector128.Create(one, two, three, four) >> 2;
        var parts = Vector128.ConvertToSingle(Vector128.Create(One, one >> 2, two >> 2, three >> 2) - rest);
        var at = a.Before + b.Before + c.Before + d.Before;
        var sum = grid[at] * Vector128.Shuffle(parts, Vector128.Create(0));
        sum += grid[at += steps[one & 3]] * Vector128.Shuffle(parts, Vector128.Create(1));
        sum += grid[at += steps[two & 3]] * Vector128.Shuffle(parts, Vector128.Create(2));
        sum += grid[at += steps[three & 3]] * Vector128.Shuffle(parts, Vector128.Create(3));
        if (Ink) sum += grid[at + steps[four & 3]] * (four >> 2);
        return sum * (1f / One);

        // The larger one first. The order is different for every pixel, so a branch would mostly be guessed wrong.
        static void Sort(ref int a, ref int b)
        {
            var less = a - b & a - b >> 31;
            (a, b) = (a - less, b + less);
        }
    }

    /// <summary>From what the grid says to sRGB.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Finish(Vector128<float> value)
    {
        var (x, y, z) = Through(_curves, value);
        if (_matrix is { } m)
            (x, y, z) = (x * m[0] + y * m[1] + z * m[2] + m[3], x * m[4] + y * m[5] + z * m[6] + m[7], x * m[8] + y * m[9] + z * m[10] + m[11]);
        if (_last is { } last) (x, y, z) = Through(last, Vector128.Create(x, y, z, 0));
        Vector128<float> light;
        if (_lab)
        {
            var root = Vector128.Create(x + y, x, x + z, 0);
            light = Vector128.ConditionalSelect(Vector128.GreaterThan(root, Vector128.Create(6 / 29f)), root * root * root, (root - Vector128.Create(4 / 29f)) * (108 / 841f))
                * Vector128.Create(0.9642f, 1, 0.8249f, 0);
        }
        else light = Vector128.Create(x, y, z, 0);
        var mixed = FromX * light[0] + FromY * light[1] + FromZ * light[2];
        return Encode(mixed);

        static (float, float, float) Through(float[][] curves, Vector128<float> at)
        {
            var step = Vector128.ConvertToInt32Native(Vector128.MinNative(Vector128.MaxNative(at, Vector128<float>.Zero), Vector128<float>.One) * Fine + Vector128.Create(0.5f));
            return (curves[0][step[0]], curves[1][step[1]], curves[2][step[2]]);
        }
    }

    // What a unit of X, of Y and of Z gives in red, green and blue.
    private static readonly Vector128<float> FromX = Column(0), FromY = Column(1), FromZ = Column(2);

    private static Vector128<float> Column(int i) => Vector128.Create((float)ToSrgb[i], (float)ToSrgb[3 + i], (float)ToSrgb[6 + i], 0);

    private static long Points(int[] size) => size.Aggregate(1L, (all, side) => all * side);

    private static float[] Numbers(ReadOnlySpan<byte> from, int count, bool wide)
    {
        var values = new float[count];
        for (var i = 0; i < count; i++) values[i] = wide ? BinaryPrimitives.ReadUInt16BigEndian(from[(i * 2)..]) / 65_535f : from[i] / 255f;
        return values;
    }

    /// <summary>Several curves in a row, each beginning at a multiple of four bytes.</summary>
    private static Func<double, double>[]? Curves(ReadOnlySpan<byte> tag, int at, int count)
    {
        var curves = new Func<double, double>[count];
        for (var i = 0; i < count; i++)
        {
            if (at > tag.Length || Curve(tag[at..], out var length) is not { } curve) return null;
            curves[i] = curve;
            at += (length + 3) & ~3;
        }
        return curves;
    }
}
