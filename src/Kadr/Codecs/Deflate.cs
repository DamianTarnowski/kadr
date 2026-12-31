using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>
/// Packs the rows of a PNG (zlib, RFC 1950 and 1951). Made for what filters leave of a photo: mostly bytes that repeat nothing, where the search for repeats has
/// to give up early, and where a short repeat from far away often takes more room than its bytes.
/// </summary>
internal sealed class Deflate : IDisposable
{
    private const int Window = 32_768, Longest = 258;
    private const int Block = 65_536, Ahead = Longest + sizeof(ulong); // bytes looked at in one go, and those after them that have to be known
    private const int Symbols = 32_768; // bytes and repeats that share one set of codes
    private const int Codes = 286, Distances = 30;
    private const int Least = 5; // bytes that have to be the same for a repeat to be noticed
    private const int Nests = 13; // as a power of two
    private const int Usual = 2, Deep = 64; // how many places are looked at, in a photo and where nearly everything repeats
    private const int Enough = 16; // a repeat this long does not wait for a better one
    private const int Lonely = 64; // after so many bytes without a repeat it does not pay to look further
    private const int Ends = 32; // bytes at both ends of a long repeat that can be found later on
    private const int Weighed = 64; // bytes of a repeat whose price is added up; the rest counts as cheap

    private static readonly byte[] LengthSymbols = BuildLengthSymbols();

    private const int Room = Window + Block + Ahead;
    // Rented buffers can be larger than requested. The block boundaries must stay the same.
    private readonly byte[] _room = ArrayPool<byte>.Shared.Rent(Room);
    private readonly Vector128<uint>[] _nests = ArrayPool<Vector128<uint>>.Shared.Rent(1 << Nests);
    private readonly ushort[] _before = ArrayPool<ushort>.Shared.Rent(Window);
    private readonly uint[] _sums = ArrayPool<uint>.Shared.Rent(Block + Ahead + Weighed + 1);
    // Bytes and repeats of the next block. Only the prefixes written by Find are read.
    private readonly byte[] _bytes = ArrayPool<byte>.Shared.Rent(Symbols + Block + Longest);
    private readonly uint[] _repeats = ArrayPool<uint>.Shared.Rent((Symbols + Block / 4) * 2);
    private bool _disposed;
    private readonly int[] _counts = new int[Codes + Distances];
    private byte[] _file = [0x78, 0x9C, .. new byte[4094]];
    private int _filled, _start, _size = 2, _count, _depth = Usual;
    private int _alone, _used, _waiting; // bytes and entries of repeats, and bytes since the last repeat
    private uint _base, _checksum = 1;
    private ulong _bits;

    public Deflate()
    {
        _nests.AsSpan(0, 1 << Nests).Clear();
        _before.AsSpan(0, Window).Clear();
        _sums[0] = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ArrayPool<byte>.Shared.Return(_room, clearArray: true);
        ArrayPool<Vector128<uint>>.Shared.Return(_nests, clearArray: true);
        ArrayPool<ushort>.Shared.Return(_before, clearArray: true);
        ArrayPool<uint>.Shared.Return(_sums, clearArray: true);
        ArrayPool<byte>.Shared.Return(_bytes, clearArray: true);
        ArrayPool<uint>.Shared.Return(_repeats, clearArray: true);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (true)
        {
            var part = Math.Min(data.Length, Room - _filled);
            data[..part].CopyTo(_room.AsSpan(_filled));
            _filled += part;
            data = data[part..];
            if (data.IsEmpty) return;
            Pack(false);
        }
    }

    /// <summary>All of the packed data. Nothing can be written after that.</summary>
    public ReadOnlySpan<byte> Finish()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (_filled - _start > Block) Pack(false);
        Pack(true);
        _size += _count + 7 >> 3;
        Reserve(4);
        BinaryPrimitives.WriteUInt32BigEndian(_file.AsSpan(_size), _checksum);
        return _file.AsSpan(0, _size + 4);
    }

    /// <summary>Makes sure that so many bytes fit, and that a whole number can be written after them.</summary>
    private void Reserve(int bytes)
    {
        if (_file.Length - _size < bytes + sizeof(ulong)) Array.Resize(ref _file, (int)Math.Min(Math.Max(_size + bytes + (long)sizeof(ulong), _file.Length * 2L), Array.MaxLength));
    }

    [MethodImpl(Lanes.Hot)]
    private void Pack(bool last)
    {
        var symbols = _alone + _used / 2;
        var end = Find(last ? _filled : Math.Min(_filled - Ahead, _start + Block));
        // Where nearly everything repeats, there are few places to look from, and time to look further.
        symbols = _alone + _used / 2 - symbols;
        _depth = symbols < (end - _start) / 8 ? Deep : Usual;
        _checksum = Inflate.Adler(_room.AsSpan(_start, end - _start), _checksum);
        if (last || _alone + _used / 2 >= Symbols) Emit(last);
        _start = end;
        var from = _start - Window;
        if (last || from <= 0) return;
        _room.AsSpan(from, _filled - from).CopyTo(_room);
        (_start, _filled, _base) = (Window, _filled - from, _base + (uint)from);
    }

    /// <summary>About how much room each byte takes when written alone, in sixteenths of a bit.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Price(ReadOnlySpan<byte> bytes, Span<uint> prices)
    {
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        const int Step = 5; // a part of them will do, taken so that all channels have their turn
        for (var i = 0; i < bytes.Length; i += Step) counts[bytes[i]]++;
        for (var i = 0; i < 256; i++) prices[i] = (uint)Math.Clamp(Sixteenths(bytes.Length / Step + 1) - Sixteenths(counts[i] + 1), 32, 224);

        // The logarithm to base 2, from whole numbers only, so that files are the same on every machine.
        static int Sixteenths(int value)
        {
            var log = BitOperations.Log2((uint)value);
            return log * 16 + (int)(((ulong)value << 32 - log) - (1ul << 32) >> 28);
        }
    }

    /// <summary>
    /// Goes through the bytes up to <paramref name="until"/> and decides what is written alone and what as a repeat. A repeat has to wait: when a better one begins
    /// at the next byte, it is given up. Returns where the last repeat ends.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private int Find(int until)
    {
        ReadOnlySpan<byte> room = _room;
        var nests = _nests.AsSpan();
        var before = _before.AsSpan();
        var repeats = _repeats.AsSpan();
        var sums = _sums.AsSpan();
        Span<uint> prices = stackalloc uint[256];
        Price(room[_start..until], prices);
        var (shift, drop, first, filled, most, nice, head) = (64 - Nests, 64 - Least * 8, _base, _filled, _depth, _depth == Deep ? Longest : 32, 5 * 16);
        var (used, literals, start) = (_used, _start, _start);
        var (heldLength, heldDistance, heldGain) = (0, 0, 0); // the repeat that waits
        var summed = start; // up to there the prices are added up
        var last = filled - sizeof(ulong);
        var at = start;
        for (; at < until; at++)
        {
            var (length, distance, gain) = (0, 0, 0);
            if (at <= last)
            {
                var many = BinaryPrimitives.ReadUInt64LittleEndian(room[at..]);
                var key = (many << drop) * 0x9E3779B97F4A7C15;
                var back = Note(ref nests[(int)(key >> shift)], (uint)(key >> shift - 32), before, first + (uint)at);
                if (back - 1 < Window && heldLength < Enough)
                {
                    var best = heldGain;
                    // Only differences between sums count, so after a gap they can begin anew.
                    if (summed < at) sums[(summed = at) - start] = 0;
                    for (; summed < at + 8; summed++) sums[summed - start + 1] = sums[summed - start] + prices[room[summed]];
                    var eight = (int)(sums[at + 8 - start] - sums[at - start]) - head;
                    for (var left = at - literals > Lonely ? Math.Min(most, Usual) : most; back - 1 < Window && back <= at && left > 0; left--)
                    {
                        var other = at - (int)back;
                        var different = BinaryPrimitives.ReadUInt64LittleEndian(room[other..]) ^ many;
                        // A length takes some five bits, and more when it is large. A distance takes a code and the bits that make it exact.
                        var far = BitOperations.Log2(back) * 16;
                        if (eight - far <= best) left--; // fewer than eight bytes are not worth it
                        else if (different != 0 && (uint)different == 0)
                        {
                            var same = BitOperations.TrailingZeroCount(different) >> 3;
                            var worth = (int)(sums[at + same - start] - sums[at - start]) - head - far;
                            if (worth > best) (length, distance, best) = (same, (int)back, worth);
                        }
                        if (different == 0)
                        {
                            var same = 8 + Same(room, other + 8, at + 8, Math.Min(Longest, filled - at) - 8);
                            var weighed = at + Math.Min(same, Weighed);
                            for (; summed < weighed; summed++) sums[summed - start + 1] = sums[summed - start] + prices[room[summed]];
                            var worth = (int)(sums[weighed - start] - sums[at - start]) + (at + same - weighed) * 32 - head - far - (same > 10 ? 32 : 0);
                            if (worth > best) (length, distance, best) = (same, (int)back, worth);
                            if (same >= nice) break;
                        }
                        uint next = before[(int)(first + (uint)other) & Window - 1];
                        if (next == 0) break;
                        back += next;
                    }
                    gain = best;
                }
            }
            if (heldLength > 0 && length == 0)
            {
                repeats[used++] = Alone(literals, at - 1);
                repeats[used++] = (uint)(heldLength << 16 | heldDistance);
                literals = at - 1 + heldLength;
                // What is passed over can be repeated later on. Of a long stretch the beginning and the end will do.
                for (at++; at < literals && at <= last; at++)
                {
                    if (heldLength > 2 * Ends && at == literals - heldLength + Ends) at = literals - Ends;
                    var key = (BinaryPrimitives.ReadUInt64LittleEndian(room[at..]) << drop) * 0x9E3779B97F4A7C15;
                    Note(ref nests[(int)(key >> shift)], (uint)(key >> shift - 32), before, first + (uint)at);
                }
                at = literals - 1;
                heldLength = heldGain = 0;
                continue;
            }
            (heldLength, heldDistance, heldGain) = (length, distance, gain);
        }
        if (heldLength > 0)
        {
            // Found at the last byte, so there is nothing to wait for.
            repeats[used++] = Alone(literals, at - 1);
            repeats[used++] = (uint)(heldLength << 16 | heldDistance);
            literals = at = at - 1 + heldLength;
        }
        _waiting = (int)Alone(literals, at);
        _used = used;
        return at;
    }

    /// <summary>Puts these bytes with those that are written one by one, and gives their number since the last repeat.</summary>
    private uint Alone(int from, int to)
    {
        _room.AsSpan(from, to - from).CopyTo(_bytes.AsSpan(_alone));
        _alone += to - from;
        var count = _waiting + to - from;
        _waiting = 0;
        return (uint)count;
    }

    /// <summary>
    /// Keeps a place among those where the same bytes were seen, and tells how far back the last of them is, or 0. Up to four kinds of bytes share a nest, each with
    /// a tag in the upper half and its last place in the lower one, so that one look tells that there was nothing alike. That is so for most bytes of a photo.
    /// Earlier places are found through <paramref name="before"/>. What comes back may be wrong, so the bytes are always compared.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Note(ref Vector128<uint> nest, uint tag, Span<ushort> before, uint place)
    {
        var (known, entry) = (nest, Vector128.Create(tag & 0xFFFF0000 | 0x10000 | place & 0xFFFF)); // a tag of zero is an empty place
        var alike = Vector128.Equals(known >>> 16, entry >>> 16);
        var back = 0u;
        if (alike == Vector128<uint>.Zero) nest = Vector128.ConditionalSelect(Vector128.Create(uint.MaxValue, 0, 0, 0), entry, Vector128.Shuffle(known, Vector128.Create(0u, 0, 1, 2)));
        else
        {
            nest = Vector128.ConditionalSelect(alike, entry, known);
            back = place - Vector128.Sum(known & alike) & 0xFFFF;
        }
        before[(int)place & Window - 1] = (ushort)back;
        return back;
    }

    /// <summary>How many bytes are the same in both places, up to <paramref name="most"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Same(ReadOnlySpan<byte> room, int a, int b, int most)
    {
        var same = 0;
        for (; same + 8 <= most; same += 8)
        {
            var different = BinaryPrimitives.ReadUInt64LittleEndian(room[(a + same)..]) ^ BinaryPrimitives.ReadUInt64LittleEndian(room[(b + same)..]);
            if (different != 0) return same + (BitOperations.TrailingZeroCount(different) >> 3);
        }
        while (same < most && room[a + same] == room[b + same]) same++;
        return same;
    }

    /// <summary>Writes a block: its codes, fitted to what is in it, and then everything that was found since the last one.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Emit(bool last)
    {
        ReadOnlySpan<byte> bytes = _bytes.AsSpan(0, _alone);
        _repeats[_used++] = (uint)_waiting;
        ReadOnlySpan<uint> repeats = _repeats.AsSpan(0, _used);
        var counts = _counts.AsSpan();
        counts.Clear();
        Count(bytes, counts);
        for (var i = 1; i < repeats.Length; i += 2)
        {
            counts[257 + LengthSymbols[repeats[i] >> 16]]++;
            counts[Codes + DistanceSymbol((int)repeats[i] & 0xFFFF)]++;
        }
        counts[256] = 1; // the end
        if (bytes.IsEmpty) counts[0] = 1;
        // Two distances at least, as some programs do not read a code of one.
        for (var i = 0; counts[Codes..].Count(0) > Distances - 2; i++) if (counts[Codes + i] == 0) counts[Codes + i] = 1;
        var (lengths, distances) = (Vp8LWriter.Fit(counts[..Codes], 15), Vp8LWriter.Fit(counts[Codes..], 15));
        long size = 0;
        for (var i = 0; i < Codes; i++) size += (long)counts[i] * (lengths[i] + (i > 256 ? LengthBits(i - 257) : 0));
        for (var i = 0; i < Distances; i++) size += (long)counts[Codes + i] * (distances[i] + DistanceBits(i));
        Reserve((int)(size >> 3) + 1024); // the codes themselves take less than 600
        Put(last ? 1u : 0, 1);
        Put(2, 2);
        PutCodes(lengths, distances);

        ReadOnlySpan<uint> codes = Coded(lengths), far = Coded(distances);
        var file = _file.AsSpan();
        var (window, count, to) = (_bits, _count, _size);
        for (var i = 0; ; i += 2)
        {
            var run = bytes[..(int)repeats[i]];
            bytes = bytes[run.Length..];
            // Up to 7 bits wait, so three codes always fit.
            for (; run.Length >= 3; run = run[3..])
            {
                uint a = codes[run[0]], b = codes[run[1]], c = codes[run[2]];
                window |= (ulong)(ushort)a << count;
                count += (int)(a >> 16);
                window |= (ulong)(ushort)b << count;
                count += (int)(b >> 16);
                window |= (ulong)(ushort)c << count;
                count += (int)(c >> 16);
                BinaryPrimitives.WriteUInt64LittleEndian(file[to..], window);
                to += count >> 3;
                window >>= count & ~7;
                count &= 7;
            }
            foreach (var value in run)
            {
                window |= (ulong)(ushort)codes[value] << count;
                count += (int)(codes[value] >> 16);
            }
            BinaryPrimitives.WriteUInt64LittleEndian(file[to..], window);
            to += count >> 3;
            window >>= count & ~7;
            count &= 7;
            if (i + 1 >= repeats.Length) break;

            var (length, distance) = ((int)(repeats[i + 1] >> 16), (int)(repeats[i + 1] & 0xFFFF));
            int symbol = LengthSymbols[length], further = LengthBits(symbol);
            var code = codes[257 + symbol];
            window |= (ulong)(ushort)code << count;
            count += (int)(code >> 16);
            window |= (ulong)((uint)(length - 3) & (1u << further) - 1) << count;
            count += further;
            (symbol, further) = (DistanceSymbol(distance), DistanceBits(DistanceSymbol(distance)));
            code = far[symbol];
            window |= (ulong)(ushort)code << count;
            count += (int)(code >> 16);
            window |= (ulong)((uint)(distance - 1) & (1u << further) - 1) << count;
            count += further;
            BinaryPrimitives.WriteUInt64LittleEndian(file[to..], window);
            to += count >> 3;
            window >>= count & ~7;
            count &= 7;
        }
        (_bits, _count, _size) = (window, count, to);
        Put(codes[256] & 0xFFFF, (int)(codes[256] >> 16));
        (_alone, _used, _waiting) = (0, 0, 0);
    }

    /// <summary>How often each byte occurs. Four counts are kept in turns, as the same number raised twice in a row has to be waited for.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Count(ReadOnlySpan<byte> bytes, Span<int> counts)
    {
        Span<int> parts = stackalloc int[4 * 256];
        parts.Clear();
        for (; bytes.Length >= 4; bytes = bytes[4..])
        {
            var four = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            parts[(int)(four & 255)]++;
            parts[256 + (int)(four >> 8 & 255)]++;
            parts[512 + (int)(four >> 16 & 255)]++;
            parts[768 + (int)(four >> 24)]++;
        }
        foreach (var value in bytes) parts[value]++;
        for (var i = 0; i < 256; i++) counts[i] = parts[i] + parts[256 + i] + parts[512 + i] + parts[768 + i];
    }

    private void Put(uint value, int bits)
    {
        _bits |= (ulong)value << _count;
        _count += bits;
        BinaryPrimitives.WriteUInt64LittleEndian(_file.AsSpan(_size), _bits);
        _size += _count >> 3;
        _bits >>= _count & ~7;
        _count &= 7;
    }

    /// <summary>The lengths of both codes, with repeats: 16 stands for the last one again, 17 and 18 for zeros.</summary>
    [MethodImpl(Lanes.Hot)]
    private void PutCodes(byte[] lengths, byte[] distances)
    {
        var (lengthCount, distanceCount) = (lengths.AsSpan().LastIndexOfAnyExcept((byte)0) + 1, distances.AsSpan().LastIndexOfAnyExcept((byte)0) + 1);
        byte[] both = [.. lengths.AsSpan(0, lengthCount), .. distances.AsSpan(0, distanceCount)];
        var runs = new List<(int Symbol, uint Extra, int Bits)>();
        for (var i = 0; i < both.Length;)
        {
            var length = both[i];
            var run = 1;
            while (i + run < both.Length && both[i + run] == length) run++;
            i += run;
            if (length == 0)
            {
                for (; run >= 11; run -= Math.Min(run, 138)) runs.Add((18, (uint)Math.Min(run, 138) - 11, 7));
                if (run >= 3) { runs.Add((17, (uint)run - 3, 3)); run = 0; }
            }
            else
            {
                runs.Add((length, 0, 0));
                for (run--; run >= 3; run -= Math.Min(run, 6)) runs.Add((16, (uint)Math.Min(run, 6) - 3, 2));
            }
            for (; run > 0; run--) runs.Add((length, 0, 0));
        }
        var kinds = new int[19];
        foreach (var run in runs) kinds[run.Symbol]++;
        var small = Vp8LWriter.Fit(kinds, 7);
        var most = 19;
        while (most > 4 && small[Inflate.LengthOrder[most - 1]] == 0) most--;
        Put((uint)lengthCount - 257, 5);
        Put((uint)distanceCount - 1, 5);
        Put((uint)most - 4, 4);
        for (var i = 0; i < most; i++) Put(small[Inflate.LengthOrder[i]], 3);
        var codes = Coded(small);
        foreach (var (symbol, extra, bits) in runs)
        {
            Put(codes[symbol] & 0xFFFF, (int)(codes[symbol] >> 16));
            Put(extra, bits);
        }
    }

    /// <summary>Codes in the order the format prescribes, with their bits reversed, because the file is read from the lowest bit. The length is in the upper half.</summary>
    [MethodImpl(Lanes.Hot)]
    private static uint[] Coded(byte[] lengths)
    {
        Span<uint> next = stackalloc uint[17];
        next.Clear();
        foreach (var length in lengths) if (length > 0) next[length + 1]++;
        for (var length = 1; length < 16; length++) next[length + 1] = next[length] + next[length + 1] << 1; // the first code of each length
        var codes = new uint[lengths.Length];
        for (var i = 0; i < lengths.Length; i++)
        {
            int length = lengths[i];
            if (length == 0) continue;
            var (code, reversed) = (next[length]++, 0u);
            for (var bit = 0; bit < length; bit++) reversed |= (code >> bit & 1) << length - 1 - bit;
            codes[i] = reversed | (uint)length << 16;
        }
        return codes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DistanceSymbol(int distance)
    {
        if (distance < 3) return distance - 1;
        var log = BitOperations.Log2((uint)distance - 1);
        return log * 2 + (distance - 1 >> log - 1 & 1);
    }

    private static int LengthBits(int symbol) => symbol is < 8 or 28 ? 0 : (symbol >> 2) - 1;

    private static int DistanceBits(int symbol) => symbol < 4 ? 0 : (symbol >> 1) - 1;

    private static byte[] BuildLengthSymbols()
    {
        var symbols = new byte[Longest + 1];
        for (int symbol = 0, length = 3; symbol < 28; symbol++) for (var i = 1 << LengthBits(symbol); i > 0; i--) symbols[length++] = (byte)symbol;
        symbols[Longest] = 28; // has one of its own
        return symbols;
    }
}
