using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kadr.Codecs;

/// <summary>GIF89a: the frames as the file describes them, one after another, and the pixels of each. What no frame covers is transparent.</summary>
internal static class Gif
{
    /// <summary>The first frame on its canvas.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Pixels? Decode(ReadOnlySpan<byte> file, long maxPixels = 64_000_000, CancellationToken ct = default)
    {
        if (!PhotoHeader.TryRead(file, out var header) || header.Format != PhotoFormat.Gif || header.Pixels > Math.Min(maxPixels, Array.MaxLength / 4)) return null;
        var (at, plays) = (Start(file), 0);
        if (!Next(file, ref at, ref plays, out var step) || Numbers(file, step, header.Pixels, null, ct) is not { } numbers) return null;
        var canvas = new Pixels(header.Width, header.Height, new byte[header.Pixels * 4]);
        Place(file, step, numbers, canvas);
        return canvas;
    }

    /// <summary>Where the first block lies. It is the end of the file when that is cut short.</summary>
    [MethodImpl(Lanes.Hot)]
    public static int Start(ReadOnlySpan<byte> file)
    {
        var at = 13;
        return file.Length >= 13 && ReadPalette(file, file[10], ref at, out _) ? at : file.Length;
    }

    /// <summary>
    /// Goes on to the next frame. False at the end, which is also where something follows that does not belong in a GIF: browsers show what came before. A frame that is
    /// cut short is there, but cannot be read. How often all of them are played is said between the frames.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static bool Next(ReadOnlySpan<byte> file, ref int at, ref int plays, out Step step)
    {
        step = default;
        var (clear, after, duration) = (-1, Leaves.Everything, 0);
        while (at < file.Length)
        {
            switch (file[at++])
            {
                case 0x21:
                    if (at >= file.Length) return false;
                    var kind = file[at++];
                    if (kind == 0xF9 && file.Length - at >= 6 && file[at] == 4)
                    {
                        var flags = file[at + 1];
                        clear = (flags & 1) != 0 ? file[at + 4] : -1;
                        duration = BinaryPrimitives.ReadUInt16LittleEndian(file[(at + 2)..]) * 10;
                        after = (flags >> 2 & 7) switch { 2 => Leaves.Nothing, 3 or 4 => Leaves.WhatWasBefore, _ => Leaves.Everything }; // some programs write 4 for 3
                    }
                    // The file says how often to begin again, or nothing when it is played once.
                    if (kind == 0xFF && file.Length - at >= 16 && file[at] == 11 && (file.Slice(at + 1, 11).SequenceEqual("NETSCAPE2.0"u8) || file.Slice(at + 1, 11).SequenceEqual("ANIMEXTS1.0"u8)) && file[at + 12] >= 3 && file[at + 13] == 1)
                        plays = BinaryPrimitives.ReadUInt16LittleEndian(file[(at + 14)..]) is > 0 and var again ? Math.Min(again + 1, ushort.MaxValue) : 0;
                    if (!SkipBlocks(file, ref at)) return false;
                    if (kind == 0x01) (clear, after, duration) = (-1, Leaves.Everything, 0); // text, which nobody shows, but what was said before it was meant for it
                    break;
                case 0x2C:
                    if (file.Length - at >= 10)
                    {
                        step = new(BinaryPrimitives.ReadUInt16LittleEndian(file[at..]), BinaryPrimitives.ReadUInt16LittleEndian(file[(at + 2)..]), BinaryPrimitives.ReadUInt16LittleEndian(file[(at + 4)..]),
                            BinaryPrimitives.ReadUInt16LittleEndian(file[(at + 6)..]), Step.Shown(duration), after, true, clear >= 0, at, clear);
                        at += 9;
                        if (ReadPalette(file, file[at - 1], ref at, out _))
                        {
                            at = Math.Min(at + 1, file.Length); // the size of the codes
                            SkipBlocks(file, ref at);
                            return true;
                        }
                    }
                    at = file.Length;
                    return true;
                default: return false; // the end of the file, or not a GIF any more
            }
        }
        return false;
    }

    /// <summary>The number of the colour of every pixel, in the order of the file, perhaps in an array used before. Null when the frame is damaged.</summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[]? Numbers(ReadOnlySpan<byte> file, in Step step, long canvas, byte[]? used, CancellationToken ct)
    {
        var (size, at) = ((long)step.Width * step.Height, step.At + 9);
        // A frame may reach outside the canvas and is then cut, but one many times larger is no picture.
        if (size == 0 || size > Math.Min(canvas * 4, Array.MaxLength / 4)) return null;
        if (!ReadPalette(file, file[at - 1], ref at, out var own) || own.IsEmpty && (file[10] & 0x80) == 0 || at >= file.Length) return null;
        // The longest text a 12-bit code can stand for has just under 4096 pixels. A file too short for its frame takes no memory.
        if (size > (file.Length - at) * 2731L) return null;
        var numbers = used?.Length >= size ? used : new byte[size];
        return Unpack(file, ref at, numbers.AsSpan(0, (int)size), ct) ? numbers : null;
    }

    [MethodImpl(Lanes.Hot)]
    private static bool ReadPalette(ReadOnlySpan<byte> file, byte flags, ref int at, out ReadOnlySpan<byte> palette)
    {
        palette = default;
        if ((flags & 0x80) == 0) return true;
        var length = 3 << (flags & 7) + 1;
        if (file.Length - at < length) return false;
        palette = file.Slice(at, length);
        at += length;
        return true;
    }

    [MethodImpl(Lanes.Hot)]
    private static bool SkipBlocks(ReadOnlySpan<byte> file, ref int at)
    {
        while (at < file.Length)
        {
            int length = file[at++];
            if (length == 0) return true;
            if (length > file.Length - at) break;
            at += length;
        }
        at = file.Length;
        return false;
    }

    /// <summary>Lays the frame over what is on the canvas already.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void Place(ReadOnlySpan<byte> file, in Step step, ReadOnlySpan<byte> numbers, Pixels canvas)
    {
        var (width, height, rgba) = canvas;
        var (left, top, wide, high, flags, at, shared) = (step.Left, step.Top, step.Width, step.Height, file[step.At + 8], step.At + 9, 13);
        ReadPalette(file, flags, ref at, out var palette);
        if (palette.IsEmpty) ReadPalette(file, file[10], ref shared, out palette);
        Span<uint> colours = stackalloc uint[256];
        colours.Clear(); // a number without a colour is transparent as well
        for (var i = 0; i < palette.Length / 3; i++) colours[i] = (uint)(palette[i * 3] | palette[i * 3 + 1] << 8 | palette[i * 3 + 2] << 16) | 0xFF000000;
        if (step.Clear >= 0) colours[step.Clear] = 0;
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        var (from, visible) = (0, Math.Min(wide, width - left));
        foreach (var (first, apart) in (flags & 0x40) != 0 ? [(0, 8), (4, 8), (2, 4), (1, 2)] : (ReadOnlySpan<(int, int)>)[(0, 1)])
            for (var y = first; y < high; y += apart, from += wide)
            {
                if (top + y >= height || visible <= 0) continue;
                var row = pixels.Slice((top + y) * width + left, visible);
                var line = numbers.Slice(from, visible);
                for (var x = 0; x < row.Length; x++) if (colours[line[x]] is > 0 and var colour) row[x] = colour;
            }
    }

    /// <summary>LZW. Fills <paramref name="into"/> completely or fails.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Unpack(ReadOnlySpan<byte> file, ref int at, Span<byte> into, CancellationToken ct)
    {
        int start = file[at++];
        if (start is < 1 or > 8) return false;
        // Every code is an earlier code plus one byte. Its text is copied from where that earlier code was last written.
        Span<int> position = stackalloc int[4096], length = stackalloc int[4096];
        int reset = 1 << start, stop = reset + 1, next = stop + 1, size = start + 1, previous = -1;
        int bits = 0, count = 0, left = 0, done = 0;
        while (done < into.Length)
        {
            while (count < size)
            {
                if (left == 0)
                {
                    if (at >= file.Length || (left = file[at++]) == 0) return false;
                }
                if (at >= file.Length) return false;
                bits |= file[at++] << count;
                count += 8;
                left--;
            }
            var code = bits & (1 << size) - 1;
            bits >>= size;
            count -= size;
            if (code == reset)
            {
                ct.ThrowIfCancellationRequested();
                (next, size, previous) = (stop + 1, start + 1, -1);
                continue;
            }
            if (code == stop) return false;
            int from, amount;
            if (code < reset) (from, amount) = (-1, 1);
            else if (code < next) (from, amount) = (position[code], length[code]);
            else if (code == next && previous >= 0) (from, amount) = (done - LengthOf(previous, reset, length), LengthOf(previous, reset, length) + 1);
            else return false;
            var began = done;
            if (from < 0) into[done++] = (byte)code;
            else
            {
                amount = Math.Min(amount, into.Length - done);
                // Byte by byte, because a text may run into itself.
                for (var i = 0; i < amount; i++) into[done++] = into[from + i];
            }
            if (previous >= 0 && next < 4096)
            {
                var before = LengthOf(previous, reset, length);
                (position[next], length[next]) = (began - before, before + 1);
                if (++next >= 1 << size && size < 12) size++;
            }
            previous = code;
        }
        return true;

        static int LengthOf(int code, int reset, ReadOnlySpan<int> length) => code < reset ? 1 : length[code];
    }
}
