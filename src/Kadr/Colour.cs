using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Turns the colours of a photo into sRGB. Here is what cameras, phones and editors put into RGB and grey photos: three primaries with a curve each.
/// Profiles with tables, mostly made for printers, are in <see cref="ColourTable"/>.
/// </summary>
internal abstract class Colour
{
    /// <summary>There is a description, but not one we can follow. It changes nothing: slightly wrong colours are better than no photo.</summary>
    public static Colour Unknown { get; } = new Unread();

    private const int MaxProfile = 4 * 1024 * 1024;
    private const int Steps = 16_384;
    private const int Pq = 16, Hlg = 18; // the curves of HDR in ITU-T H.273

    // XYZ under D50, where profiles meet, to linear sRGB.
    protected static readonly double[] ToSrgb = [3.1338561, -1.6168667, -0.4906146, -0.9787684, 1.9161415, 0.0334540, 0.0719453, -0.2289914, 1.4052427];
    private static readonly byte[] Encoded = BuildEncoded();

    /// <summary>Null when the photo already is sRGB or does not say. A page of a TIFF is known by its <paramref name="table"/>.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Colour? Of(ReadOnlySpan<byte> file, PhotoFormat format, int table = 0)
    {
        var inks = false;
        var colour = format switch
        {
            PhotoFormat.Png => OfPng(file),
            PhotoFormat.Jpeg => OfJpeg(file, out inks),
            PhotoFormat.WebP => WebP.Profile(file) is { IsEmpty: false } profile ? OfProfile(profile) : null,
            PhotoFormat.Avif => OfAvif(file),
            PhotoFormat.Tiff => Tiff.Profile(file, table, out inks) is { IsEmpty: false } profile ? OfProfile(profile) : null,
            _ => null,
        };
        return colour is null || colour == Unknown || colour.Ink == inks ? colour : null; // a profile for something else says nothing about this photo
    }

    /// <summary>How far the stored numbers are at most from those that mean the same light in sRGB.</summary>
    public abstract int LevelsFromSrgb { get; }

    /// <summary>Whether it is meant for four inks and not for red, green and blue.</summary>
    public virtual bool Ink => false;

    /// <summary>Turns every pixel into sRGB. Inks are taken as a JPEG stores them, with the black one in place of opacity.</summary>
    public void Apply(Pixels picture, CancellationToken ct = default) => Convert(picture.Rgba, ct);

    /// <summary>The same for some of the pixels.</summary>
    public abstract void Convert(Span<byte> rgba, CancellationToken ct = default);

    private sealed class Unread : Colour
    {
        public override int LevelsFromSrgb => 0;

        public override void Convert(Span<byte> rgba, CancellationToken ct = default) { }
    }

    private sealed class Primary(float[] matrix, float[][] curves) : Colour
    {
        private readonly float[] _matrix = matrix; // photo to sRGB, both linear
        private readonly float[][] _curves = curves; // stored value to light

        public override int LevelsFromSrgb => _curves.Max(curve => curve.Index().Max(p => Math.Abs(Encode(p.Item) - p.Index)));

        [MethodImpl(Lanes.Hot)]
        public override void Convert(Span<byte> rgba, CancellationToken ct = default)
        {
            ReadOnlySpan<float> red = _curves[0], green = _curves[1], blue = _curves[2], m = _matrix;
            for (var i = 0; i + 3 < rgba.Length; i += 4)
            {
                if ((i & 0x3FFFF) == 0) ct.ThrowIfCancellationRequested();
                float r = red[rgba[i]], g = green[rgba[i + 1]], b = blue[rgba[i + 2]];
                rgba[i] = Encode(r * m[0] + g * m[1] + b * m[2]);
                rgba[i + 1] = Encode(r * m[3] + g * m[4] + b * m[5]);
                rgba[i + 2] = Encode(r * m[6] + g * m[7] + b * m[8]);
            }
        }
    }

    /// <summary>The way back from the cube root in Lab.</summary>
    protected static double LabToLight(double t) => t > 6 / 29d ? t * t * t : (t - 4 / 29d) * (108 / 841d);

    protected static byte Encode(float light) => Encoded[(int)(Math.Clamp(light, 0, 1) * Steps + 0.5f)];

    /// <summary>Red, green and blue at once. The fourth byte of the result is zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static uint Encode(Vector128<float> light)
    {
        var steps = Vector128.ConvertToInt32Native(Vector128.MinNative(Vector128.MaxNative(light, Vector128<float>.Zero), Vector128<float>.One) * Steps + Vector128.Create(0.5f));
        ReadOnlySpan<byte> encoded = Encoded;
        return encoded[steps[0]] | (uint)encoded[steps[1]] << 8 | (uint)encoded[steps[2]] << 16;
    }

    /// <summary>Four pixels at once, from all their reds, greens and blues. The fourth byte of each is zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static (uint First, uint Second, uint Third, uint Fourth) Encode(Vector128<float> red, Vector128<float> green, Vector128<float> blue)
    {
        ReadOnlySpan<byte> encoded = Encoded;
        // Two numbers at a time, which takes fewer instructions than one.
        var (r, g, b) = (Step(red).AsUInt64(), Step(green).AsUInt64(), Step(blue).AsUInt64());
        ulong r0 = r[0], g0 = g[0], b0 = b[0], r1 = r[1], g1 = g[1], b1 = b[1];
        return (encoded[(int)r0] | (uint)encoded[(int)g0] << 8 | (uint)encoded[(int)b0] << 16, encoded[(int)(r0 >> 32)] | (uint)encoded[(int)(g0 >> 32)] << 8 | (uint)encoded[(int)(b0 >> 32)] << 16,
            encoded[(int)r1] | (uint)encoded[(int)g1] << 8 | (uint)encoded[(int)b1] << 16, encoded[(int)(r1 >> 32)] | (uint)encoded[(int)(g1 >> 32)] << 8 | (uint)encoded[(int)(b1 >> 32)] << 16);

        static Vector128<int> Step(Vector128<float> light) =>
            Vector128.ConvertToInt32Native(Vector128.MinNative(Vector128.MaxNative(light, Vector128<float>.Zero), Vector128<float>.One) * Steps + Vector128.Create(0.5f));
    }

    [MethodImpl(Lanes.Hot)]
    private static byte[] BuildEncoded()
    {
        var table = new byte[Steps + 1];
        for (var i = 0; i <= Steps; i++)
        {
            var light = (double)i / Steps;
            table[i] = (byte)Math.Round(255 * (light <= 0.0031308 ? 12.92 * light : 1.055 * Math.Pow(light, 1 / 2.4) - 0.055));
        }
        return table;
    }

    /// <summary>The value of a curve at every step from 0 to 1; without a number, for each byte.</summary>
    protected static float[] Sample(Func<double, double> curve, int steps = 255) => [.. Enumerable.Range(0, steps + 1).Select(i => (float)curve(i / (double)steps))];

    /// <summary>A curve given by its values at equal distances.</summary>
    protected static Func<double, double> Between(ReadOnlyMemory<float> values) => x =>
    {
        var at = Math.Clamp(x, 0, 1) * (values.Length - 1);
        var low = Math.Min((int)at, values.Length - 2);
        double from = values.Span[low], to = values.Span[low + 1];
        return from + (to - from) * (at - low);
    };

    private static double SrgbLight(double value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

    /// <summary>The primaries are XYZ of red, green and blue in columns, under D50.</summary>
    [MethodImpl(Lanes.Hot)]
    private static Colour? Build(double[] primaries, params float[][] curves)
    {
        var matrix = new float[9];
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                for (var k = 0; k < 3; k++)
                    matrix[row * 3 + column] += (float)(ToSrgb[row * 3 + k] * primaries[k * 3 + column]);
        if (Array.Exists(matrix, x => !float.IsFinite(x)) || Array.Exists(curves, t => Array.Exists(t, x => !float.IsFinite(x)))) return Unknown;
        return UnlessSrgb(new Primary(matrix, curves));
    }

    [MethodImpl(Lanes.Hot)]
    private static Colour? UnlessSrgb(Colour colour)
    {
        // Most profiles are sRGB under another name. When nothing moves by more than one step, leave the photo alone.
        var probe = new byte[17 * 17 * 17 * 4];
        for (var i = 0; i < 17 * 17 * 17; i++) (probe[i * 4], probe[i * 4 + 1], probe[i * 4 + 2]) = (Level(i % 17), Level(i / 17 % 17), Level(i / 289));
        var before = (byte[])probe.Clone();
        colour.Apply(new(17 * 17 * 17, 1, probe));
        for (var i = 0; i < probe.Length; i++) if (Math.Abs(probe[i] - before[i]) > 1) return colour;
        return null;

        static byte Level(int step) => (byte)Math.Min(step * 16, 255);
    }

    private static Colour? Same(double[] primaries, float[] curve) => Build(primaries, curve, curve, curve);

    [MethodImpl(Lanes.Hot)]
    private static Colour? OfJpeg(ReadOnlySpan<byte> file, out bool inks)
    {
        inks = false;
        var parts = new SortedDictionary<int, byte[]>();
        var (total, count) = (0, 0);
        for (var at = 2; at + 4 <= file.Length && file[at] == 0xFF;)
        {
            var marker = file[at + 1];
            if (marker == 0xFF) { at++; continue; }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) { at += 2; continue; }
            if (marker is 0xD8 or 0xD9 or 0xDA) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(file[(at + 2)..]);
            if (length < 2 || at + 2 + length > file.Length) break;
            var body = file.Slice(at + 4, length - 2);
            if (marker is 0xC0 or 0xC1 or 0xC2 && body.Length > 5) inks = body[5] == 4;
            if (marker == 0xE2 && body.Length > 14 && body.StartsWith("ICC_PROFILE\0"u8))
            {
                // Parts are numbered from one, and each says how many there are.
                total += body.Length - 14;
                if (body[12] == 0 || body[12] > body[13] || (count != 0 && count != body[13]) || total > MaxProfile || !parts.TryAdd(body[12], body[14..].ToArray())) return Unknown;
                count = body[13];
            }
            at += 2 + length;
        }
        if (parts.Count == 0) return null;
        return parts.Count == count ? OfProfile([.. parts.Values.SelectMany(p => p)]) : Unknown;
    }

    /// <summary>A profile says more than numbers. The curves for video are those of a camera; what is meant to be shown is a picture like any other.</summary>
    private static Colour? OfAvif(ReadOnlySpan<byte> file)
    {
        Avif.Colours(file, out var codes, out var profile, out var peak);
        if (codes.Transfer is Pq or Hlg) return OfHighRange(codes.Primaries, codes.Transfer, peak); // which a profile beside it can only approach
        if (!profile.IsEmpty) return OfProfile(profile);
        return codes.Transfer is 1 or 2 or 6 or 13 or 14 or 15 ? codes.Primaries == 2 ? null : OfCodes(codes.Primaries) : Unknown;
    }

    /// <summary>The primaries by their number in ITU-T H.273, with the curve of sRGB.</summary>
    private static Colour? OfCodes(int primaries) => Points(primaries) is { } points ? Same(Primaries(0.3127, 0.3290, points), Sample(SrgbLight)) : Unknown;

    /// <summary>HDR. When nobody says which primaries, they are those it was made for. The peak is in nits, or zero.</summary>
    private static Colour OfHighRange(int primaries, int transfer, double peak) =>
        Points(primaries == 2 ? 9 : primaries) is { } points ? new HighRange(Primaries(0.3127, 0.3290, points), transfer, peak) : Unknown;

    private static double[]? Points(int primaries) => primaries switch
    {
        1 => [0.64, 0.33, 0.30, 0.60, 0.15, 0.06],
        5 => [0.64, 0.33, 0.29, 0.60, 0.15, 0.06],
        6 or 7 => [0.630, 0.340, 0.310, 0.595, 0.155, 0.070],
        9 => [0.708, 0.292, 0.170, 0.797, 0.131, 0.046],
        12 => [0.680, 0.320, 0.265, 0.690, 0.150, 0.060],
        _ => null,
    };

    /// <summary>The newest description wins: cICP, then a profile, then sRGB, then bare gamma and primaries.</summary>
    [MethodImpl(Lanes.Hot)]
    private static Colour? OfPng(ReadOnlySpan<byte> file)
    {
        ReadOnlySpan<byte> codes = default, profile = default, gamma = default, primaries = default, brightest = default, screen = default;
        var plain = false;
        for (var at = 8; file.Length - at >= 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            var type = file.Slice(at + 4, 4);
            if (length > file.Length - at - 12 || type.SequenceEqual("IDAT"u8)) break;
            var body = file.Slice(at + 8, (int)length);
            if (type.SequenceEqual("cICP"u8)) codes = body;
            else if (type.SequenceEqual("iCCP"u8)) profile = body;
            else if (type.SequenceEqual("gAMA"u8)) gamma = body;
            else if (type.SequenceEqual("cHRM"u8)) primaries = body;
            else if (type.SequenceEqual("cLLI"u8)) brightest = body;
            else if (type.SequenceEqual("mDCV"u8)) screen = body;
            else plain |= type.SequenceEqual("sRGB"u8);
            at += 12 + (int)length;
        }
        if (codes.Length == 4)
        {
            if (codes[1] is not (13 or Pq or Hlg) || codes[2] != 0 || codes[3] != 1) return Unknown; // video curves and video range
            // Both in steps of a ten thousandth: the brightest pixel, and what the screen could show on which the photo was made.
            var peak = brightest.Length == 8 ? BinaryPrimitives.ReadUInt32BigEndian(brightest) / 10_000d : 0;
            if (peak == 0 && screen.Length == 24) peak = BinaryPrimitives.ReadUInt32BigEndian(screen[16..]) / 10_000d;
            if (codes[1] != 13) return OfHighRange(codes[0], codes[1], peak);
            return OfCodes(codes[0]);
        }
        if (!profile.IsEmpty)
        {
            var name = profile.IndexOf((byte)0);
            if (name < 0 || profile.Length < name + 3 || profile[name + 1] != 0) return Unknown; // zlib is the only packing there is
            using var unpacked = new MemoryStream();
            try
            {
                using var data = new ZLibStream(new MemoryStream(profile[(name + 2)..].ToArray()), CompressionMode.Decompress);
                var chunk = new byte[16_384];
                for (int read; (read = data.Read(chunk)) > 0;)
                {
                    if (unpacked.Length + read > MaxProfile) return Unknown;
                    unpacked.Write(chunk, 0, read);
                }
            }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                return Unknown;
            }
            return OfProfile(unpacked.ToArray());
        }
        if (plain || gamma.Length != 4) return null; // primaries alone say too little
        var power = BinaryPrimitives.ReadUInt32BigEndian(gamma) / 100_000d;
        if (power is < 0.1 or > 10) return null;
        double[] own = [0.64, 0.33, 0.30, 0.60, 0.15, 0.06], white = [0.3127, 0.3290];
        if (primaries.Length == 32)
        {
            var values = new double[8];
            for (var i = 0; i < 8; i++) values[i] = BinaryPrimitives.ReadUInt32BigEndian(primaries[(i * 4)..]) / 100_000d;
            (white, own) = (values[..2], values[2..]);
        }
        // Programs that write 1/2.2 mean sRGB; taking them at their word would crush the shadows.
        Func<double, double> curve = Math.Abs(power - 1 / 2.2) < 0.0005 ? SrgbLight : x => Math.Pow(x, 1 / power);
        return Same(Primaries(white[0], white[1], own), Sample(curve));
    }

    /// <summary>Chromaticities to XYZ columns, adapted from their own white to D50 (Bradford).</summary>
    [MethodImpl(Lanes.Hot)]
    private static double[] Primaries(double whiteX, double whiteY, double[] points)
    {
        double[] raw = new double[9], white = [whiteX / whiteY, 1, (1 - whiteX - whiteY) / whiteY];
        for (var c = 0; c < 3; c++) (raw[c], raw[3 + c], raw[6 + c]) = (points[c * 2] / points[c * 2 + 1], 1, (1 - points[c * 2] - points[c * 2 + 1]) / points[c * 2 + 1]);
        var strength = Times(Inverse(raw), white);
        for (var i = 0; i < 9; i++) raw[i] *= strength[i % 3];
        double[] bradford = [0.8951, 0.2664, -0.1614, -0.7502, 1.7135, 0.0367, 0.0389, -0.0685, 1.0296];
        var (from, to) = (Times(bradford, white), Times(bradford, [0.96422, 1, 0.82521]));
        var scaled = (double[])bradford.Clone();
        for (var i = 0; i < 9; i++) scaled[i] *= to[i / 3] / from[i / 3];
        return Product(Product(Inverse(bradford), scaled), raw);
    }

    private static double[] Times(double[] m, double[] v) => [m[0] * v[0] + m[1] * v[1] + m[2] * v[2], m[3] * v[0] + m[4] * v[1] + m[5] * v[2], m[6] * v[0] + m[7] * v[1] + m[8] * v[2]];

    private static double[] Product(double[] a, double[] b) => [.. Enumerable.Range(0, 9).Select(i => a[i / 3 * 3] * b[i % 3] + a[i / 3 * 3 + 1] * b[3 + i % 3] + a[i / 3 * 3 + 2] * b[6 + i % 3])];

    private static double[] Inverse(double[] m)
    {
        double a = m[4] * m[8] - m[5] * m[7], b = m[5] * m[6] - m[3] * m[8], c = m[3] * m[7] - m[4] * m[6], d = m[0] * a + m[1] * b + m[2] * c;
        return [a / d, (m[2] * m[7] - m[1] * m[8]) / d, (m[1] * m[5] - m[2] * m[4]) / d, b / d, (m[0] * m[8] - m[2] * m[6]) / d, (m[2] * m[3] - m[0] * m[5]) / d, c / d, (m[1] * m[6] - m[0] * m[7]) / d, (m[0] * m[4] - m[1] * m[3]) / d];
    }

    [MethodImpl(Lanes.Hot)]
    internal static Colour? OfProfile(ReadOnlySpan<byte> profile)
    {
        if (profile.Length < 132 || !profile.Slice(36, 4).SequenceEqual("acsp"u8)) return Unknown;
        var channels = profile.Slice(16, 4);
        var (grey, inks, lab) = (channels.SequenceEqual("GRAY"u8), channels.SequenceEqual("CMYK"u8), profile.Slice(20, 4).SequenceEqual("Lab "u8));
        if (!grey && !inks && !channels.SequenceEqual("RGB "u8) || !lab && !profile.Slice(20, 4).SequenceEqual("XYZ "u8)) return Unknown;
        // The numbers of ITU-T H.273, which profiles for HDR carry. Their tables describe a picture that was made darker for an ordinary screen by somebody else.
        if (channels.SequenceEqual("RGB "u8) && Tag(profile, "cicp"u8) is { Length: >= 12 } codes && codes[9] is Pq or Hlg && codes[10] == 0 && codes[11] == 1) return OfHighRange(codes[8], codes[9], 0);
        if (!grey)
        {
            // Tables are more exact than primaries. The first is made for photos, the second keeps colours as measured.
            if ((ColourTable.Read(Tag(profile, "A2B0"u8), inks ? 4 : 3, lab) ?? ColourTable.Read(Tag(profile, "A2B1"u8), inks ? 4 : 3, lab)) is { } table) return inks ? table : UnlessSrgb(table);
            if (inks) return Unknown;
        }
        if (grey)
        {
            if (Curve(Tag(profile, "kTRC"u8), out _) is not { } tone) return Unknown;
            // Equal amounts of the sRGB primaries stay grey. In Lab the curve says how light it looks, not how much light there is.
            return Same(Primaries(0.3127, 0.3290, [0.64, 0.33, 0.30, 0.60, 0.15, 0.06]), Sample(lab ? x => LabToLight((tone(x) * 100 + 16) / 116) : tone));
        }
        if (lab) return Unknown;
        var primaries = new double[9];
        var curves = new float[3][];
        for (var c = 0; c < 3; c++)
        {
            var point = Tag(profile, c switch { 0 => "rXYZ"u8, 1 => "gXYZ"u8, _ => "bXYZ"u8 });
            if (point.Length < 20 || !point.StartsWith("XYZ "u8) || Curve(Tag(profile, c switch { 0 => "rTRC"u8, 1 => "gTRC"u8, _ => "bTRC"u8 }), out _) is not { } curve) return Unknown;
            for (var i = 0; i < 3; i++) primaries[i * 3 + c] = Fixed(point[(8 + i * 4)..]);
            curves[c] = Sample(curve);
        }
        return Build(primaries, curves);
    }

    protected static double Fixed(ReadOnlySpan<byte> from) => BinaryPrimitives.ReadInt32BigEndian(from) / 65_536d;

    [MethodImpl(Lanes.Hot)]
    private static ReadOnlySpan<byte> Tag(ReadOnlySpan<byte> profile, ReadOnlySpan<byte> name)
    {
        var count = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(profile[128..]), 200);
        for (var i = 0; i < count && 132 + (i + 1) * 12 <= profile.Length; i++)
        {
            var entry = profile.Slice(132 + i * 12, 12);
            if (!entry.StartsWith(name)) continue;
            var (offset, size) = (BinaryPrimitives.ReadUInt32BigEndian(entry[4..]), BinaryPrimitives.ReadUInt32BigEndian(entry[8..]));
            return offset <= profile.Length && size <= profile.Length - offset ? profile.Slice((int)offset, (int)size) : default;
        }
        return default;
    }

    /// <summary>A curve, and how many bytes its description takes.</summary>
    [MethodImpl(Lanes.Hot)]
    protected static Func<double, double>? Curve(ReadOnlySpan<byte> tag, out int length)
    {
        length = 12;
        if (tag.Length < 12) return null;
        if (tag.StartsWith("curv"u8))
        {
            var count = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
            if (count == 0) return x => x;
            if (count > (tag.Length - 12) / 2) return null;
            length += (int)count * 2;
            if (count == 1)
            {
                var gamma = BinaryPrimitives.ReadUInt16BigEndian(tag[12..]) / 256d;
                return x => Math.Pow(x, gamma);
            }
            var values = new float[count];
            for (var i = 0; i < values.Length; i++) values[i] = BinaryPrimitives.ReadUInt16BigEndian(tag[(12 + i * 2)..]) / 65_535f;
            return Between(values);
        }
        if (!tag.StartsWith("para"u8)) return null;
        var kind = BinaryPrimitives.ReadUInt16BigEndian(tag[8..]);
        var used = kind switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => 0 };
        length += used * 4;
        if (used == 0 || tag.Length < length) return null;
        var p = new double[7];
        for (var i = 0; i < used; i++) p[i] = Fixed(tag[(12 + i * 4)..]);
        var (g, a, b, c, d, e, f) = (p[0], p[1], p[2], p[3], p[4], p[5], p[6]);
        return kind switch
        {
            0 => x => Math.Pow(x, g),
            1 => x => x >= -b / a ? Power(x) : 0,
            2 => x => x >= -b / a ? Power(x) + c : c,
            3 => x => x >= d ? Power(x) : c * x,
            _ => x => x >= d ? Power(x) + e : c * x + f,
        };

        // Where the curve starts, rounding can push the sum just below zero.
        double Power(double x) => Math.Pow(Math.Max(a * x + b, 0), g);
    }
}
