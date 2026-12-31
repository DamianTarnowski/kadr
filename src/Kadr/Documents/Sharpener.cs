using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr.Documents;

/// <summary>Makes letters crisper: what a pixel has more or less light than its neighbours is made larger. Colours stay as they are.</summary>
internal static class Sharpener
{
    private const int Strength = 13; // sixteenths

    [MethodImpl(Lanes.Hot)]
    public static void Apply(Pixels page, CancellationToken ct)
    {
        var (width, height) = (page.Width, page.Height);
        // Rows of light as they were, with one pixel more at each end. The row above has been changed already when its light is needed.
        var (above, here, below) = (new short[width + 2], new short[width + 2], new short[width + 2]);
        var (sums, change) = (new short[width + 2], new short[width]);
        Read(page, 0, here);
        here.CopyTo(above, 0);
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (y + 1 < height) Read(page, y + 1, below);
            else here.CopyTo(below, 0);
            Change(above, here, below, sums, change);
            Write(page.Rgba.AsSpan(y * width * 4, width * 4), change);
            (above, here, below) = (here, below, above);
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Read(Pixels page, int y, short[] into)
    {
        var row = page.Rgba.AsSpan(y * page.Width * 4, page.Width * 4);
        var light = into.AsSpan(1, page.Width);
        for (var x = 0; x < light.Length; x++) light[x] = (short)(row[x * 4] * 5 + row[x * 4 + 1] * 9 + row[x * 4 + 2] * 2 >> 4);
        (into[0], into[^1]) = (light[0], light[^1]);
    }

    [MethodImpl(Lanes.Hot)]
    private static void Change(short[] above, short[] here, short[] below, short[] sums, short[] change)
    {
        for (var x = 0; x < sums.Length; x++) sums[x] = (short)(above[x] + 2 * here[x] + below[x]);
        for (var x = 0; x < change.Length; x++) change[x] = (short)((16 * here[x + 1] - sums[x] - 2 * sums[x + 1] - sums[x + 2]) * Strength + 128 >> 8);
    }

    [MethodImpl(Lanes.Hot)]
    private static void Write(Span<byte> row, short[] change)
    {
        for (var x = 0; x < change.Length; x++)
        {
            if (change[x] == 0) continue;
            var pixel = Vector128.WidenLower(Vector128.CreateScalar(MemoryMarshal.Read<uint>(row[(x * 4)..])).AsByte()).AsInt16() + Vector128.Create(change[x]);
            MemoryMarshal.Write(row[(x * 4)..], Lanes.Pack(pixel, pixel).AsUInt32().ToScalar() | 0xFF000000);
        }
    }
}
