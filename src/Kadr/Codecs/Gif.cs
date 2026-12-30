using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>The first frame of a GIF, placed on its canvas. What the frame leaves uncovered is transparent.</summary>
internal static class Gif
{
    [MethodImpl(Lanes.Hot)]
    public static Pixels? Decode(ReadOnlySpan<byte> file, long maxPixels = 64_000_000, CancellationToken ct = default)
    {
        if (!PhotoHeader.TryRead(file, out var header) || header.Format != PhotoFormat.Gif || header.Pixels > Math.Min(maxPixels, Array.MaxLength / 4) || file.Length < 13) return null;
        var (width, height) = (header.Width, header.Height);
        var at = 13;
        if (!ReadPalette(file, file[10], ref at, out var shared)) return null;
        var clear = -1;
        while (at < file.Length)
        {
            switch (file[at++])
            {
                case 0x21:
                    if (at >= file.Length) return null;
                    if (file[at++] == 0xF9 && file.Length - at >= 6 && file[at] == 4) clear = (file[at + 1] & 1) != 0 ? file[at + 4] : -1;
                    if (!SkipBlocks(file, ref at)) return null;
                    break;
                case 0x2C:
                    if (file.Length - at < 10) return null;
                    var frame = file.Slice(at, 9);
                    at += 9;
                    if (!ReadPalette(file, frame[8], ref at, out var own) || (own.IsEmpty && shared.IsEmpty) || at >= file.Length) return null;
                    var (left, top) = (BinaryPrimitives.ReadUInt16LittleEndian(frame), BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]));
                    var (wide, high) = (BinaryPrimitives.ReadUInt16LittleEndian(frame[4..]), BinaryPrimitives.ReadUInt16LittleEndian(frame[6..]));
                    // A frame may reach outside the canvas and is then cut, but one many times larger is no picture.
                    if (wide == 0 || high == 0 || (long)wide * high > Math.Min(header.Pixels * 4, Array.MaxLength / 4)) return null;
                    // The longest text a 12-bit code can stand for has just under 4096 pixels. A file too short for its frame takes no memory.
                    if ((long)wide * high > (file.Length - at) * 2731L) return null;
                    var numbers = new byte[wide * high];
                    if (!Unpack(file, ref at, numbers, ct)) return null;
                    var rgba = new byte[width * height * 4];
                    Place(numbers, wide, high, left, top, (frame[8] & 0x40) != 0, own.IsEmpty ? shared : own, clear, rgba, width, height);
                    return new(width, height, rgba);
                default: return null; // the end of the file, or not a GIF any more
            }
        }
        return null;
    }

    /// <summary>Whether there is more than one frame, and whether the first may leave something transparent.</summary>
    [MethodImpl(Lanes.Hot)]
    public static (bool Animated, bool Clear) Kind(ReadOnlySpan<byte> file)
    {
        var (frames, clear, at) = (0, false, 13);
        if (file.Length < 13 || !ReadPalette(file, file[10], ref at, out _)) return default;
        while (at < file.Length - 1)
        {
            switch (file[at++])
            {
                case 0x21:
                    if (file[at++] == 0xF9 && file.Length - at >= 6 && file[at] == 4 && frames == 0) clear = (file[at + 1] & 1) != 0;
                    break;
                case 0x2C:
                    if (++frames > 1) return (true, clear);
                    if (file.Length - at < 10) return (false, clear);
                    // What the frame does not cover stays transparent.
                    clear |= !file.Slice(at, 4).SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 0]) || !file.Slice(at + 4, 4).SequenceEqual(file.Slice(6, 4));
                    at += 9;
                    if (!ReadPalette(file, file[at - 1], ref at, out _)) return (false, clear);
                    at++; // the size of the codes
                    break;
                default: return (false, clear);
            }
            if (!SkipBlocks(file, ref at)) break;
        }
        return (false, clear);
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
            at += length;
        }
        return false;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Place(ReadOnlySpan<byte> numbers, int wide, int high, int left, int top, bool interlaced, ReadOnlySpan<byte> palette, int clear, Span<byte> rgba, int width, int height)
    {
        Span<uint> colours = stackalloc uint[256];
        colours.Fill(0);
        for (var i = 0; i < palette.Length / 3; i++) colours[i] = (uint)(palette[i * 3] | palette[i * 3 + 1] << 8 | palette[i * 3 + 2] << 16) | 0xFF000000;
        if (clear >= 0) colours[clear] = 0;
        var from = 0;
        foreach (var (first, step) in interlaced ? [(0, 8), (4, 8), (2, 4), (1, 2)] : (ReadOnlySpan<(int, int)>)[(0, 1)])
            for (var y = first; y < high; y += step, from += wide)
            {
                if (top + y >= height) continue;
                var visible = Math.Min(wide, width - left);
                for (var x = 0; x < visible; x++) BinaryPrimitives.WriteUInt32LittleEndian(rgba[(((top + y) * width + left + x) * 4)..], colours[numbers[from + x]]);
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
