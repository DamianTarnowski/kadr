using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>
/// A picture as brightness and two colours, which may have half the width or height, in 8, 10 or 12 bits. <paramref name="Matrix"/> and
/// <paramref name="Primaries"/> are the numbers of ITU-T H.273 that say how it was made of red, green and blue.
/// </summary>
internal sealed record Yuv(ushort[][] Planes, int[] Strides, int Width, int Height, int Depth, int SubX, int SubY, bool Mono, int Matrix, int Primaries, bool Full)
{
    private const int Bits = 20;

    /// <summary>
    /// A part of the picture in red, green and blue of 8 bits. Colours that were stored for several pixels go over into each other. HDR colours are turned into
    /// sRGB before their finer steps are given up.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public Pixels? ToRgba(int left, int top, int width, int height, HighRange? bright, ref string? missing, CancellationToken ct)
    {
        Span<int> weights = stackalloc int[12];
        if (!Mono && Matrix == 0 && (SubX | SubY) != 0) return null;
        if (!Weights(weights))
        {
            missing = $"colours stored in the way number {Matrix}";
            return null;
        }
        var rgba = new byte[width * height * 4];
        var line = new byte[Width * 4 + 32];
        var room = Width + 32;
        var (mixed, u, v) = (new ushort[room], new ushort[room], new ushort[room]);
        var (red, green, blue) = bright is null ? ([], [], []) : (new ushort[Width], new ushort[Width], new ushort[Width]);
        if (bright is not null)
        {
            Refine(weights);
            rgba.AsSpan().Fill(255);
        }
        for (var y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            var light = Planes[0].AsSpan((top + y) * Strides[0], Width);
            if (!Mono)
            {
                Spread(1, top + y, mixed, u);
                Spread(2, top + y, mixed, v);
            }
            if (bright is not null)
            {
                // Without colours their numbers are zero, and so are their weights.
                Fine(light, u, v, weights, red, green, blue);
                bright.Convert(red.AsSpan(left, width), green.AsSpan(left, width), blue.AsSpan(left, width), rgba.AsSpan(y * width * 4, width * 4));
                continue;
            }
            if (Mono) Grey(light, weights, line);
            else Mix(light, u, v, weights, line);
            line.AsSpan(left * 4, width * 4).CopyTo(rgba.AsSpan(y * width * 4));
        }
        return new(width, height, rgba);
    }

    /// <summary>Puts this picture into the fourth byte of another. When the other was already multiplied by it, that is undone.</summary>
    [MethodImpl(Lanes.Hot)]
    public void ToAlpha(Pixels to, int left, int top, bool premultiplied, CancellationToken ct)
    {
        Span<int> weights = stackalloc int[12];
        (this with { Mono = true }).Weights(weights);
        for (var y = 0; y < to.Height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            var from = Planes[0].AsSpan((top + y) * Strides[0] + left, to.Width);
            var pixels = to.Rgba.AsSpan(y * to.Width * 4, to.Width * 4);
            for (var x = 0; x < from.Length; x++)
            {
                var pixel = pixels.Slice(x * 4, 4);
                var alpha = Math.Clamp(from[x] * weights[0] + weights[3] >> Bits, 0, 255);
                pixel[3] = (byte)alpha;
                if (!premultiplied || alpha is 0 or 255) continue;
                for (var i = 0; i < 3; i++) pixel[i] = (byte)Math.Min((pixel[i] * 255 + alpha / 2) / alpha, 255);
            }
        }
    }

    /// <summary>
    /// For red, green and blue each: how much of the brightness, of 16 times each colour and of 1 there is in it. False for a way of storing colours that is
    /// not among those used for pictures.
    /// </summary>
    private bool Weights(Span<int> weights)
    {
        var (most, unit) = ((1 << Depth) - 1, 1 << Depth - 8);
        // In the narrow range black is 16 and white 235, and colours go from 16 to 240, in 8 bits.
        var (scale, black) = Full ? (255d / most, 0) : (255d / (219 * unit), 16 * unit);
        var scaleColour = Full ? 255d / most : 255d / (224 * unit);
        var middle = 1 << Depth - 1;
        weights.Clear();
        if (Mono)
        {
            Set(weights, 0, 1, 0, 0);
            return true;
        }
        if (Matrix == 0)
        {
            for (var i = 0; i < 3; i++)
            {
                weights[i * 4 + (i + 2) % 3] = (int)Math.Round(scale / (i == 1 ? 1 : 16) * (1 << Bits));
                weights[i * 4 + 3] = (int)Math.Round((0.5 - black * scale) * (1 << Bits));
            }
            return true;
        }
        if (Matrix == 8)
        {
            // Green against the other two, then orange against blue.
            Set(weights, 0, 1, -1, 1);
            Set(weights, 1, 1, 1, 0);
            Set(weights, 2, 1, -1, -1);
            return true;
        }
        // How much of the brightness is red and how much blue.
        var (red, blue) = (Matrix == 12 ? Primaries switch { 1 => 1, 5 or 6 => 6, 9 => 9, 11 or 12 => 12, _ => -1 } : Matrix) switch
        {
            1 => (0.2126, 0.0722),
            2 or 5 or 6 => (0.299, 0.114),
            4 => (0.30, 0.11),
            7 => (0.212, 0.087),
            9 => (0.2627, 0.0593),
            12 => (0.22897, 0.07929),
            _ => (0d, 0d),
        };
        if (red == 0) return false;
        var green = 1 - red - blue;
        Set(weights, 0, 1, 0, 2 * (1 - red));
        Set(weights, 1, 1, -2 * (1 - blue) * blue / green, -2 * (1 - red) * red / green);
        Set(weights, 2, 1, 2 * (1 - blue), 0);
        return true;

        void Set(Span<int> weights, int channel, double light, double u, double v)
        {
            weights[channel * 4] = (int)Math.Round(light * scale * (1 << Bits));
            weights[channel * 4 + 1] = (int)Math.Round(u * scaleColour / 16 * (1 << Bits));
            weights[channel * 4 + 2] = (int)Math.Round(v * scaleColour / 16 * (1 << Bits));
            weights[channel * 4 + 3] = (int)Math.Round((0.5 - light * black * scale - (u + v) * middle * scaleColour) * (1 << Bits));
        }
    }

    /// <summary>
    /// The same weights for numbers up to <see cref="HighRange.Most"/>, which are 16 times as large. What is added follows from the weights as they are after
    /// rounding, so that a picture without colour gives three equal numbers.
    /// </summary>
    private void Refine(Span<int> weights)
    {
        var (black, middle) = (Full ? 0 : 16 << Depth - 8, 16 << Depth - 1);
        if (!Mono && Matrix == 0) weights[4] = weights[2] * 16;
        if (Mono) for (var i = 4; i < 12; i++) weights[i] = weights[i - 4];
        for (var i = 0; i < 12; i += 4)
        {
            var colours = weights[i + 1] + weights[i + 2];
            weights[i + 3] = (1 << Bits - 5) - weights[i] * black - (!Mono && Matrix == 0 ? colours * 16 * black : colours * middle);
        }
    }

    /// <summary>
    /// One row of a colour for every pixel of the picture, 16 times as large. Each pixel takes three quarters from the nearest stored one and one quarter from
    /// the next, in both directions, as with JPEG.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private void Spread(int plane, int y, Span<ushort> mixed, Span<ushort> to)
    {
        var (wide, high, stride) = (Width + SubX >> SubX, Height + SubY >> SubY, Strides[plane]);
        var near = Planes[plane].AsSpan((y >> SubY) * stride, wide);
        var far = SubY == 0 ? near : Planes[plane].AsSpan(Math.Clamp((y >> 1) + ((y & 1) == 1 ? 1 : -1), 0, high - 1) * stride, wide);
        // One more at both ends, equal to the last.
        var middle = mixed.Slice(1, wide);
        var x = 0;
        for (; x <= wide - 8; x += 8) (Vector128.Create<ushort>(near[x..]) * 3 + Vector128.Create<ushort>(far[x..])).CopyTo(middle[x..]);
        for (; x < wide; x++) middle[x] = (ushort)(near[x] * 3 + far[x]);
        if (SubX == 0)
        {
            for (x = 0; x <= wide - 8; x += 8) (Vector128.Create<ushort>(middle[x..]) << 2).CopyTo(to[x..]);
            for (; x < wide; x++) to[x] = (ushort)(middle[x] * 4);
            return;
        }
        mixed[0] = middle[0];
        mixed[wide + 1] = middle[^1];
        for (x = 0; x <= wide - 8; x += 8)
        {
            var most = Vector128.Create<ushort>(mixed[(x + 1)..]) * 3;
            var (before, after) = ((most + Vector128.Create<ushort>(mixed[x..])).AsInt16(), (most + Vector128.Create<ushort>(mixed[(x + 2)..])).AsInt16());
            Lanes.Low(before, after).AsUInt16().CopyTo(to[(x * 2)..]);
            Lanes.High(before, after).AsUInt16().CopyTo(to[(x * 2 + 8)..]);
        }
        for (; x < wide; x++) (to[x * 2], to[x * 2 + 1]) = ((ushort)(mixed[x + 1] * 3 + mixed[x]), (ushort)(mixed[x + 1] * 3 + mixed[x + 2]));
    }

    [MethodImpl(Lanes.Hot)]
    private static void Grey(ReadOnlySpan<ushort> light, ReadOnlySpan<int> weights, Span<byte> to)
    {
        for (var x = 0; x < light.Length; x++)
        {
            var value = (uint)Math.Clamp(light[x] * weights[0] + weights[3] >> Bits, 0, 255);
            MemoryMarshal.Write(to[(x * 4)..], value * 0x010101 | 0xFF000000);
        }
    }

    /// <summary>A row in fine steps.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Fine(ReadOnlySpan<ushort> light, ReadOnlySpan<ushort> u, ReadOnlySpan<ushort> v, ReadOnlySpan<int> weights, Span<ushort> red, Span<ushort> green, Span<ushort> blue)
    {
        var x = 0;
        var most = Vector128.Create((short)HighRange.Most);
        for (; x <= light.Length - 8; x += 8)
        {
            var (y0, y1) = Vector128.Widen(Vector128.Create<ushort>(light[x..]).AsInt16());
            var (u0, u1) = Vector128.Widen(Vector128.Create<ushort>(u[x..]));
            var (v0, v1) = Vector128.Widen(Vector128.Create<ushort>(v[x..]));
            var r = Channel(weights, y0, y1, u0.AsInt32(), u1.AsInt32(), v0.AsInt32(), v1.AsInt32(), Bits - 4);
            var g = Channel(weights[4..], y0, y1, u0.AsInt32(), u1.AsInt32(), v0.AsInt32(), v1.AsInt32(), Bits - 4);
            var b = Channel(weights[8..], y0, y1, u0.AsInt32(), u1.AsInt32(), v0.AsInt32(), v1.AsInt32(), Bits - 4);
            Vector128.Min(Vector128.Max(r, default), most).AsUInt16().CopyTo(red[x..]);
            Vector128.Min(Vector128.Max(g, default), most).AsUInt16().CopyTo(green[x..]);
            Vector128.Min(Vector128.Max(b, default), most).AsUInt16().CopyTo(blue[x..]);
        }
        for (; x < light.Length; x++) (red[x], green[x], blue[x]) = (One(light, u, v, weights, x), One(light, u, v, weights[4..], x), One(light, u, v, weights[8..], x));

        static ushort One(ReadOnlySpan<ushort> light, ReadOnlySpan<ushort> u, ReadOnlySpan<ushort> v, ReadOnlySpan<int> weights, int x) =>
            (ushort)Math.Clamp(light[x] * weights[0] + u[x] * weights[1] + v[x] * weights[2] + weights[3] >> Bits - 4, 0, HighRange.Most);
    }

    [MethodImpl(Lanes.Hot)]
    private static void Mix(ReadOnlySpan<ushort> light, ReadOnlySpan<ushort> u, ReadOnlySpan<ushort> v, ReadOnlySpan<int> weights, Span<byte> to)
    {
        var x = 0;
        var clear = Vector128.Create((short)255);
        for (; x <= light.Length - 8; x += 8)
        {
            var (y0, y1) = Vector128.Widen(Vector128.Create<ushort>(light[x..]).AsInt16());
            var (u0, u1) = Vector128.Widen(Vector128.Create<ushort>(u[x..]));
            var (v0, v1) = Vector128.Widen(Vector128.Create<ushort>(v[x..]));
            var red = Channel(weights, y0, y1, u0.AsInt32(), u1.AsInt32(), v0.AsInt32(), v1.AsInt32());
            var green = Channel(weights[4..], y0, y1, u0.AsInt32(), u1.AsInt32(), v0.AsInt32(), v1.AsInt32());
            var blue = Channel(weights[8..], y0, y1, u0.AsInt32(), u1.AsInt32(), v0.AsInt32(), v1.AsInt32());
            var (odd, even) = (Lanes.Pack(red, blue), Lanes.Pack(green, clear));
            var (first, second) = (Lanes.Low(odd, even).AsInt16(), Lanes.High(odd, even).AsInt16());
            Lanes.Low(first, second).AsByte().CopyTo(to[(x * 4)..]);
            Lanes.High(first, second).AsByte().CopyTo(to[(x * 4 + 16)..]);
        }
        for (; x < light.Length; x++)
        {
            for (var i = 0; i < 3; i++)
                to[x * 4 + i] = (byte)Math.Clamp(light[x] * weights[i * 4] + u[x] * weights[i * 4 + 1] + v[x] * weights[i * 4 + 2] + weights[i * 4 + 3] >> Bits, 0, 255);
            to[x * 4 + 3] = 255;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Channel(ReadOnlySpan<int> weights, Vector128<int> y0, Vector128<int> y1, Vector128<int> u0, Vector128<int> u1, Vector128<int> v0, Vector128<int> v1, [ConstantExpected] int bits = Bits)
    {
        var (light, u, v, one) = (Vector128.Create(weights[0]), Vector128.Create(weights[1]), Vector128.Create(weights[2]), Vector128.Create(weights[3]));
        return Lanes.Pack(y0 * light + u0 * u + v0 * v + one >> bits, y1 * light + u1 * u + v1 * v + one >> bits);
    }
}
