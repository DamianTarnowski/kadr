using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>Windows bitmaps: palettes of 1, 4 and 8 bits (plain and run-length), 16, 24 and 32 bits with any masks, stored either way up.</summary>
internal static class Bmp
{
    /// <summary>Which bits hold opacity, if any. The masks sit in the header or right behind the shortest one, and only pixels of 16 and 32 bits have them.</summary>
    public static uint Alpha(ReadOnlySpan<byte> file) => file.Length >= 70 && BinaryPrimitives.ReadInt32LittleEndian(file[14..]) is >= 40 and var size && BinaryPrimitives.ReadUInt16LittleEndian(file[28..]) is 16 or 32
        && BinaryPrimitives.ReadInt32LittleEndian(file[30..]) is var packing && (packing == 6 || packing == 3 && size >= 56) ? BinaryPrimitives.ReadUInt32LittleEndian(file[66..]) : 0;

    [MethodImpl(Lanes.Hot)]
    public static Pixels? Decode(ReadOnlySpan<byte> file, long maxPixels = 64_000_000, CancellationToken ct = default)
    {
        if (!PhotoHeader.TryRead(file, out var header) || header.Format != PhotoFormat.Bmp || header.Pixels > Math.Min(maxPixels, Array.MaxLength / 4)) return null;
        var (width, height) = (header.Width, header.Height);
        var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file[14..]);
        if (file.Length < 14 + size) return null;
        var old = size == 12;
        int depth = BinaryPrimitives.ReadUInt16LittleEndian(file[(old ? 24 : 28)..]);
        var packing = old ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(file[30..]);
        var upsideDown = old || BinaryPrimitives.ReadInt32LittleEndian(file[22..]) > 0;
        var start = BinaryPrimitives.ReadUInt32LittleEndian(file[10..]);
        if (start > file.Length || depth is not (1 or 4 or 8 or 16 or 24 or 32)) return null;
        var data = file[(int)start..];
        byte[] rgba; // taken only once the file is known to be long enough

        if (depth <= 8)
        {
            var step = old ? 3 : 4;
            var used = old ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(file[46..]);
            var colours = file[(14 + size)..];
            var count = (int)Math.Min(Math.Min(used == 0 ? 1u << depth : used, 1u << depth), (uint)(colours.Length / step));
            var palette = new uint[1 << depth];
            palette.AsSpan().Fill(0xFF000000); // numbers outside the palette are black
            for (var i = 0; i < count; i++) palette[i] = (uint)(colours[i * step + 2] | colours[i * step + 1] << 8 | colours[i * step] << 16) | 0xFF000000;
            if (packing is 1 or 2)
            {
                if (depth != (packing == 1 ? 8 : 4) || !upsideDown) return null;
                rgba = new byte[width * height * 4];
                return Unpack(data, depth, width, height, palette, rgba, ct) ? new(width, height, rgba) : null;
            }
            if (packing != 0) return null;
            var stride = (int)(((long)width * depth + 31) / 32 * 4);
            if (data.Length < (long)stride * (height - 1) + ((long)width * depth + 7) / 8) return null;
            rgba = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                var row = data[(y * stride)..];
                var to = rgba.AsSpan((upsideDown ? height - 1 - y : y) * width * 4, width * 4);
                for (var x = 0; x < width; x++)
                    BinaryPrimitives.WriteUInt32LittleEndian(to[(x * 4)..], palette[row[x * depth >> 3] >> 8 - depth - (x * depth & 7) & (1 << depth) - 1]);
            }
            return new(width, height, rgba);
        }

        uint red, green, blue, alpha = 0;
        if (packing is 3 or 6 && depth != 24)
        {
            if (file.Length < 66) return null;
            (red, green, blue) = (BinaryPrimitives.ReadUInt32LittleEndian(file[54..]), BinaryPrimitives.ReadUInt32LittleEndian(file[58..]), BinaryPrimitives.ReadUInt32LittleEndian(file[62..]));
            alpha = Alpha(file);
        }
        else if (packing != 0) return null;
        else (red, green, blue) = depth == 16 ? (0x7C00u, 0x3E0u, 0x1Fu) : (0xFF0000u, 0xFF00u, 0xFFu);
        var bytes = depth / 8;
        var line = (width * (long)bytes + 3) / 4 * 4;
        if (data.Length < line * (height - 1) + width * (long)bytes) return null;
        rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = data.Slice((int)(y * line), width * bytes);
            var to = rgba.AsSpan((upsideDown ? height - 1 - y : y) * width * 4, width * 4);
            for (int x = 0, from = 0; x < to.Length; x += 4, from += bytes)
            {
                if (bytes == 3)
                {
                    (to[x], to[x + 1], to[x + 2], to[x + 3]) = (row[from + 2], row[from + 1], row[from], 255);
                    continue;
                }
                var value = bytes == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(row[from..]) : BinaryPrimitives.ReadUInt32LittleEndian(row[from..]);
                (to[x], to[x + 1], to[x + 2], to[x + 3]) = (Part(value, red), Part(value, green), Part(value, blue), alpha == 0 ? (byte)255 : Part(value, alpha));
            }
        }
        return new(width, height, rgba);
    }

    [MethodImpl(Lanes.Hot)]
    private static byte Part(uint value, uint mask)
    {
        if (mask == 0) return 0;
        var shift = BitOperations.TrailingZeroCount(mask);
        ulong highest = mask >> shift;
        return (byte)((((value & mask) >> shift) * 255ul + highest / 2) / highest);
    }

    /// <summary>Run-length rows. Pixels that the file skips stay transparent.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Unpack(ReadOnlySpan<byte> data, int depth, int width, int height, uint[] palette, Span<byte> rgba, CancellationToken ct)
    {
        int x = 0, y = 0;
        for (var at = 0; at + 1 < data.Length;)
        {
            int count = data[at], value = data[at + 1];
            at += 2;
            if (count > 0)
            {
                if (y >= height) return false;
                count = Math.Min(count, width - x); // some files pad the last run past the edge
                for (var i = 0; i < count; i++) Put(rgba, depth == 8 ? value : (i & 1) == 0 ? value >> 4 : value & 15);
                continue;
            }
            switch (value)
            {
                case 0:
                    ct.ThrowIfCancellationRequested();
                    (x, y) = (0, Math.Min(y + 1, height));
                    break;
                case 1: return true;
                case 2:
                    if (at + 1 >= data.Length) return false;
                    // Skips only ever go right and down, so past the edge the exact place no longer matters.
                    (x, y, at) = (Math.Min(x + data[at], width), Math.Min(y + data[at + 1], height), at + 2);
                    break;
                default:
                    var length = depth == 8 ? value : (value + 1) / 2;
                    if (data.Length - at < length || y >= height) return false;
                    value = Math.Min(value, width - x);
                    for (var i = 0; i < value; i++) Put(rgba, depth == 8 ? data[at + i] : (i & 1) == 0 ? data[at + (i >> 1)] >> 4 : data[at + (i >> 1)] & 15);
                    at += length + (length & 1);
                    break;
            }
        }
        return y >= height; // no end mark: fine only when every row has arrived

        void Put(Span<byte> rgba, int colour) => BinaryPrimitives.WriteUInt32LittleEndian(rgba[(((height - 1 - y) * width + x++) * 4)..], palette[colour]);
    }
}
