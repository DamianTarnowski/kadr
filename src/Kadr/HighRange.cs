using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Turns HDR colours, whose numbers follow PQ or HLG (ITU-R BT.2100), into sRGB. The white of paper is 203 nits there (BT.2408) and becomes nearly white here;
/// what is brighter is pressed into the little that is left above it, along the curve of BT.2390. Red, green and blue get darker together, so a colour keeps its
/// hue. A colour that sRGB does not have moves towards grey of the same brightness until it does.
/// </summary>
internal sealed class HighRange : Colour
{
    /// <summary>The largest number that a colour is given as. That is 16 steps for each one of a byte, which is as fine as the 12 bits of the best photos.</summary>
    public const int Most = 255 * 16;

    private const double White = 203; // nits
    private const double UsualPeak = 1000; // for which nearly everything is made, and at which HLG is defined
    private const double HighestPeak = 4000; // room for more would make all of the photo darker for the sake of a few sparks
    private const int Steps = 512; // of the curves for 1 of the root of light

    // From here on a colour is moved: how much less than its brightness the least of red, green and blue is. At 1 it is on the edge of sRGB.
    private const float Edge = 0.9f;

    private readonly float[] _light; // the numbers as light, where 1 is the white of paper, or for HLG the brightest there is
    private readonly float[] _tone; // by the root of light: how much of it is left
    private readonly float[]? _glow; // by the root of brightness: what a screen adds to HLG, whose numbers say what the camera saw
    private readonly float[] _matrix; // from the primaries of the photo to linear red, green, blue and brightness in sRGB
    private readonly float _bend, _knee;

    /// <summary>The transfer is 16 for PQ and 18 for HLG, as in ITU-T H.273. The peak is that of the photo in nits, or zero when nobody knows.</summary>
    [MethodImpl(Lanes.Hot)]
    public HighRange(double[] primaries, int transfer, double peak)
    {
        var hlg = transfer == 18;
        peak = Math.Clamp(peak > 0 ? peak : UsualPeak, White, hlg ? UsualPeak : HighestPeak) / White;
        _light = new float[Most + 1];
        for (var i = 0; i <= Most; i++) _light[i] = Short(hlg ? FromHlg(i / (double)Most) : FromPq(i / (double)Most) / White);

        // Rows that add up to exactly one, and numbers of so few bits that no sum of products is rounded: so grey stays grey to the last bit.
        var m = new double[12];
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
                m[row * 3 + column] = Math.Round((ToSrgb[row * 3] * primaries[column] + ToSrgb[row * 3 + 1] * primaries[3 + column] + ToSrgb[row * 3 + 2] * primaries[6 + column]) * 4096) / 4096;
            m[row * 4] = 1 - (m[row * 3] + m[row * 3 + 1] + m[row * 3 + 2] - m[row * 4]);
        }
        for (var column = 0; column < 3; column++) m[9 + column] = Math.Round((0.2126 * m[column] + 0.7152 * m[3 + column] + 0.0722 * m[6 + column]) * 4096) / 4096;
        m[10] = 1 - m[9] - m[11];
        _matrix = Array.ConvertAll(m, x => (float)x);

        var farthest = 1d;
        for (var mix = 1; mix < 7; mix++)
        {
            var colour = new double[4];
            for (var row = 0; row < 4; row++) colour[row] = m[row * 3] * (mix & 1) + m[row * 3 + 1] * (mix >> 1 & 1) + m[row * 3 + 2] * (mix >> 2);
            farthest = Math.Max(farthest, 1 - colour.Min() / colour[3]);
        }
        _bend = (float)(1 - (1 - Edge) / (farthest - Edge)); // so that the colour which is the farthest outside comes to the edge

        // No colour is brighter than its row says, and the last step is there to be blended with.
        var brightest = 0d;
        for (var row = 0; row < 3; row++) brightest = Math.Max(brightest, Math.Max(m[row * 3], 0) + Math.Max(m[row * 3 + 1], 0) + Math.Max(m[row * 3 + 2], 0));
        brightest *= hlg ? UsualPeak / White : _light[Most];
        _tone = new float[(int)(Math.Sqrt(brightest) * Steps) + 3];
        for (var i = 0; i < _tone.Length; i++) _tone[i] = (float)Kept((double)i * i / Steps / Steps, peak);
        _knee = Array.FindIndex(_tone, kept => kept < 1) - 1 is var last && last > 0 ? (float)last * last / Steps / Steps : 0;
        if (!hlg) return;
        _glow = new float[Steps * 8 + 3];
        for (var i = 0; i < _glow.Length; i++) _glow[i] = (float)(UsualPeak / White * Math.Pow(i / (Steps * 8d), 2 * 0.2)); // the brightness to the power of 1.2, of which 1 is in the light itself
    }

    public override int LevelsFromSrgb => 255;

    private static double FromPq(double value)
    {
        var root = Math.Pow(value, 32 / 2523d);
        return 10_000 * Math.Pow(Math.Max(root - 3424 / 4096d, 0) / (2413 / 128d - 2392 / 128d * root), 16_384 / 2610d);
    }

    private static double ToPq(double nits)
    {
        var root = Math.Pow(nits / 10_000, 2610 / 16_384d);
        return Math.Pow((3424 / 4096d + 2413 / 128d * root) / (1 + 2392 / 128d * root), 2523 / 32d);
    }

    private static double FromHlg(double value)
    {
        const double A = 0.17883277, B = 1 - 4 * A;
        return value <= 0.5 ? value * value / 3 : (Math.Exp((value - (0.5 - A * Math.Log(4 * A))) / A) + B) / 12;
    }

    /// <summary>
    /// How much of this light is left. The curve of BT.2390 bends in the scale of PQ, which is even for the eye: up to a point nothing changes, and from there it
    /// goes over smoothly into the peak, which becomes 1.
    /// </summary>
    private static double Kept(double light, double peak)
    {
        if (light == 0 || peak <= 1) return light <= 1 ? 1 : 1 / light;
        if (light >= peak) return 1 / light;
        double whole = ToPq(peak * White), most = ToPq(White) / whole, start = 1.5 * most - 0.5, value = ToPq(light * White) / whole;
        if (value <= start) return 1;
        var t = (value - start) / (1 - start);
        var bent = (2 * t * t * t - 3 * t * t + 1) * start + (t * t * t - 2 * t * t + t) * (1 - start) + (3 * t * t - 2 * t * t * t) * most;
        return FromPq(bent * whole) / White / light;
    }

    /// <summary>The nearest number with eleven bits.</summary>
    private static float Short(double value)
    {
        if (value < 1e-9) return 0;
        var unit = Math.ScaleB(1, Math.ILogB(value) - 10);
        return (float)(Math.Round(value / unit) * unit);
    }

    [MethodImpl(Lanes.Hot)]
    public override void Convert(Span<byte> rgba, CancellationToken ct = default)
    {
        const int Some = 1024;
        Span<ushort> colours = stackalloc ushort[Some * 3];
        for (; rgba.Length >= 4; rgba = rgba[Math.Min(Some * 4, rgba.Length)..])
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(Some, rgba.Length / 4);
            Span<ushort> red = colours[..count], green = colours.Slice(Some, count), blue = colours.Slice(Some * 2, count);
            for (var i = 0; i < count; i++) (red[i], green[i], blue[i]) = ((ushort)(rgba[i * 4] * 16), (ushort)(rgba[i * 4 + 1] * 16), (ushort)(rgba[i * 4 + 2] * 16));
            Convert(red, green, blue, rgba[..(count * 4)]);
        }
    }

    /// <summary>
    /// A row whose colours are numbers up to <see cref="Most"/>, into every so manieth pixel. The fourth byte of each stays as it is. Four pixels go together, one
    /// in each lane.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public void Convert(ReadOnlySpan<ushort> red, ReadOnlySpan<ushort> green, ReadOnlySpan<ushort> blue, Span<byte> rgba, int step = 1)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba);
        ReadOnlySpan<float> light = _light, m = _matrix;
        var (rr, rg, rb) = (Vector128.Create(m[0]), Vector128.Create(m[1]), Vector128.Create(m[2]));
        var (gr, gg, gb) = (Vector128.Create(m[3]), Vector128.Create(m[4]), Vector128.Create(m[5]));
        var (br, bg, bb) = (Vector128.Create(m[6]), Vector128.Create(m[7]), Vector128.Create(m[8]));
        var (yr, yg, yb) = (Vector128.Create(m[9]), Vector128.Create(m[10]), Vector128.Create(m[11]));
        var count = red.Length;
        for (var i = 0; i < count; i += 4)
        {
            // At the end of a row the last pixel fills the lanes that are left.
            var (i1, i2, i3) = i + 4 <= count ? (i + 1, i + 2, i + 3) : (Math.Min(i + 1, count - 1), Math.Min(i + 2, count - 1), count - 1);
            var fromRed = Vector128.Create(light[red[i]], light[red[i1]], light[red[i2]], light[red[i3]]);
            var fromGreen = Vector128.Create(light[green[i]], light[green[i1]], light[green[i2]], light[green[i3]]);
            var fromBlue = Vector128.Create(light[blue[i]], light[blue[i1]], light[blue[i2]], light[blue[i3]]);
            var r = fromRed * rr + fromGreen * rg + fromBlue * rb;
            var g = fromRed * gr + fromGreen * gg + fromBlue * gb;
            var b = fromRed * br + fromGreen * bg + fromBlue * bb;
            var bright = fromRed * yr + fromGreen * yg + fromBlue * yb;
            var low = Vector128.MinNative(r, Vector128.MinNative(g, b));
            var moved = Vector128.LessThan(low, bright * (1 - Edge)); // never when all is black
            if (moved != Vector128<float>.Zero)
            {
                // How far outside, in units of what is left before the edge.
                var share = low / bright;
                var outside = (Vector128.Create(1 - Edge) - share) * (1 / (1 - Edge));
                var kept = (Vector128.Create(Edge) + outside * (1 - Edge) / (Vector128<float>.One + outside * _bend)) / (Vector128<float>.One - share);
                kept = Vector128.ConditionalSelect(moved, kept, Vector128<float>.One);
                (r, g, b) = (bright + (r - bright) * kept, bright + (g - bright) * kept, bright + (b - bright) * kept);
            }
            var most = Vector128.MaxNative(r, Vector128.MaxNative(g, b));
            if (_glow is { } glow)
            {
                var added = At(glow, bright, Steps * 8);
                (r, g, b, most) = (r * added, g * added, b * added, most * added);
            }
            if (Vector128.GreaterThanAny(most, Vector128.Create(_knee)))
            {
                var tone = At(_tone, most, Steps);
                (r, g, b) = (r * tone, g * tone, b * tone);
            }
            var (first, second, third, fourth) = Encode(r, g, b);
            if (step == 1 && i + 4 <= count)
            {
                var four = pixels.Slice(i, 4);
                (Vector128.Create<uint>(four) & Vector128.Create(0xFF000000) | Vector128.Create(first, second, third, fourth)).CopyTo(four);
                continue;
            }
            Put(pixels, i * step, first);
            if (i + 1 < count) Put(pixels, (i + 1) * step, second);
            if (i + 2 < count) Put(pixels, (i + 2) * step, third);
            if (i + 3 < count) Put(pixels, (i + 3) * step, fourth);
        }

        static void Put(Span<uint> pixels, int at, uint colour) => pixels[at] = pixels[at] & 0xFF000000 | colour;
    }

    /// <summary>The value of a curve that is kept by the root.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> At(ReadOnlySpan<float> curve, Vector128<float> light, float steps)
    {
        var at = Vector128.Sqrt(light) * steps;
        var step = Vector128.Min(Vector128.ConvertToInt32Native(at), Vector128.Create(curve.Length - 2));
        int a = step[0], b = step[1], c = step[2], d = step[3];
        var from = Vector128.Create(curve[a], curve[b], curve[c], curve[d]);
        return from + (Vector128.Create(curve[a + 1], curve[b + 1], curve[c + 1], curve[d + 1]) - from) * (at - Vector128.ConvertToSingle(step));
    }
}
