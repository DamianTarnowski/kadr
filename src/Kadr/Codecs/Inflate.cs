using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Kadr.Codecs;

/// <summary>
/// Unpacks the data of a PNG (zlib, RFC 1950 and 1951) piece by piece. A photo is mostly bytes without repeats, so one look into the table gives two of
/// them where their codes are short. That makes it faster than the general library that comes with .NET.
/// </summary>
/// <param name="file">The file with the packed data.</param>
/// <param name="parts">Where in the file they are.</param>
/// <param name="most">The longest piece that will be asked for.</param>
/// <param name="total">How much will be asked for in all.</param>
/// <param name="ct">Stops the work, also in the middle of a piece.</param>
internal ref struct Inflate(ReadOnlySpan<byte> file, List<(int At, int Length)> parts, int most, long total, CancellationToken ct)
{
    private const int Window = 32_768, Ahead = 65_536;
    private const int Together = 65_536;
    private const int Room = 258 + Vector128Size + 8; // the longest repeat, copied in whole vectors, after a few single bytes
    private const int Vector128Size = 16;
    private const int Root = 12, DistanceRoot = 9; // bits looked up at once
    private const int Codes = 288, Distances = 30;
    private const int PairsAfter = 2048; // bytes of a block, after which it pays to join single bytes into pairs

    // What stands in the tables: 6 bits for the length of the code, then 2 for the number of plain bytes, 4 for the number of further bits, 2 flags, and 16 bits
    // for the bytes themselves, the shortest length or distance, or the place of a second table. In a pair the further bits are the length of the first code.
    private const uint Bytes = 3 << 8, Second = 1 << 14, Stop = 1 << 15;
    private const int CountShift = 8, FurtherShift = 10, ValueShift = 16;

    /// <summary>The order in which lengths of the code for code lengths are stored.</summary>
    internal static ReadOnlySpan<byte> LengthOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    private static readonly uint[] CodeEntries = BuildCodeEntries(), DistanceEntries = BuildDistanceEntries();

    // The codes that every program knows. They are built once, as a block with them may take ten bits and hold nothing, and there can be millions of those.
    private static readonly uint[] KnownCodes = BuildKnown(CodeEntries, 1 << Root, Root, [.. Enumerable.Repeat((byte)8, 144), .. Enumerable.Repeat((byte)9, 112), .. Enumerable.Repeat((byte)7, 24), .. Enumerable.Repeat((byte)8, 8)]);
    private static readonly uint[] KnownDistances = BuildKnown(DistanceEntries, 1 << DistanceRoot, DistanceRoot, [.. Enumerable.Repeat((byte)5, 32)]);

    // For a distance below 16: the bytes of a vector filled with rounds of that many bytes, and how many of them are in whole rounds.
    private static readonly byte[] Turns = [.. Enumerable.Range(0, Vector128Size * Vector128Size).Select(i => (byte)(i % 16 % Math.Max(i / 16, 1)))];
    private static readonly byte[] Rounds = [.. Enumerable.Range(0, Vector128Size).Select(distance => (byte)(distance == 0 ? 0 : 16 / distance * distance))];

    private enum State { Start, Header, Stored, Coded, Ended, Short, Broken }

    private readonly ReadOnlySpan<byte> _file = file;
    private readonly byte[] _data = new byte[Together + sizeof(ulong)]; // some of the packed data, joined, with zeros after the last of them
    private readonly byte[] _room = GC.AllocateUninitializedArray<byte>(Window + (int)Math.Min(most + (long)Ahead, total) + Room);
    // Codes are complete, so every second table serves at least two symbols.
    private readonly uint[] _ownCodes = new uint[(1 << Root) + Codes / 2 * (1 << 15 - Root)];
    private readonly uint[] _ownDistances = new uint[(1 << DistanceRoot) + 32 / 2 * (1 << 15 - DistanceRoot)];
    private uint[] _codes = KnownCodes, _distances = KnownDistances; // those of the present block; the known ones are shared and never written to
    // Kept of the last own code for bytes and lengths: its symbols from the shortest code on, where each length begins among them, and the code of each symbol.
    private readonly ushort[] _sorted = new ushort[Codes], _places = new ushort[Codes];
    private readonly int[] _firsts = new int[17];
    private State _state;
    private bool _last, _paired;
    private int _part, _partAt, _end, _at, _count, _stored, _read, _filled, _blockStart;
    private ulong _bits;
    private uint _checksum = 1;

    /// <summary>The next bytes of the unpacked data. False when there are not that many of them.</summary>
    public bool Take(int count, out ReadOnlySpan<byte> bytes)
    {
        if (_filled - _read < count) More();
        var enough = _filled - _read >= count;
        bytes = enough ? _room.AsSpan(_read, count) : default;
        if (enough) _read += count;
        return enough;
    }

    /// <summary>
    /// Whether nothing is wrong with the end of the data, whose checksum covers everything before it. A little extra after the picture is harmless; only so much
    /// of it is looked at. Data cut short after the picture are accepted.
    /// </summary>
    public bool Sound()
    {
        const int Extra = 65_536;
        var seen = 0;
        while (true)
        {
            seen += _filled - _read;
            Spare |= seen > 0;
            _read = _filled;
            // The final byte can fill the allowance exactly, with the end code and checksum still to read.
            if (seen > Extra || _state is State.Short) return true;
            if (_state == State.Broken) return false;
            if (_state == State.Ended)
            {
                Load();
                Spare |= _at + 4 < _end;
                return _at + 4 > _end || BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(_at)) == _checksum;
            }
            More();
        }
    }

    /// <summary>Whether <see cref="Sound"/> has seen anything behind what was asked for, unpacked or not.</summary>
    public bool Spare { get; private set; }

    [MethodImpl(Lanes.Hot)]
    private void More()
    {
        // The last 32 KB stay, because repeats may reach that far back.
        var from = Math.Max(0, Math.Min(_read, _filled - Window));
        _room.AsSpan(from, _filled - from).CopyTo(_room);
        (_read, _filled, _blockStart) = (_read - from, _filled - from, _blockStart - from);
        var start = _filled;
        while (_filled <= _room.Length - Room && _state < State.Ended)
        {
            switch (_state)
            {
                case State.Start: Start(); break;
                case State.Header: Header(); break;
                case State.Stored: Copy(); break;
                default:
                    if (!_paired && _filled - _blockStart >= PairsAfter) Pair();
                    if (_at > _end - 2 * sizeof(ulong)) Load();
                    if (_at <= _end - 2 * sizeof(ulong)) Decode(_paired ? int.MaxValue : _blockStart + PairsAfter);
                    else DecodeLast();
                    break;
            }
        }
        _checksum = Adler(_room.AsSpan(start, _filled - start), _checksum);
    }

    private void Start()
    {
        Load();
        _state = _end < 2 ? State.Short : (_data[0] & 15) != 8 || _data[0] >> 4 > 7 || (_data[1] & 32) != 0 || (_data[0] << 8 | _data[1]) % 31 != 0 ? State.Broken : State.Header;
        _at = 2;
    }

    /// <summary>Brings more of the packed data, unless there are no more. Those that may be read again stay.</summary>
    private void Load()
    {
        if (_part == parts.Count) return;
        var from = Math.Max(0, _at - sizeof(ulong));
        _data.AsSpan(from, _end - from).CopyTo(_data);
        (_at, _end) = (_at - from, _end - from);
        while (_part < parts.Count && _end < Together)
        {
            var (at, length) = parts[_part];
            var count = Math.Min(length - _partAt, Together - _end);
            _file.Slice(at + _partAt, count).CopyTo(_data.AsSpan(_end));
            (_end, _partAt) = (_end + count, _partAt + count);
            if (_partAt == length) (_part, _partAt) = (_part + 1, 0);
        }
        _data.AsSpan(_end, sizeof(ulong)).Clear();
    }

    /// <summary>At least 56 bits are ready afterwards, unless the data end. Past the end come zeros.</summary>
    private void Refill()
    {
        if (_at > _end - sizeof(ulong)) Load();
        if (_at >= _end) return;
        _bits |= BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(_at)) << _count;
        _at += 63 - _count >> 3;
        _count |= 56;
    }

    /// <summary>Whether more was read than there is.</summary>
    private bool Over => _count < Math.Max(0, _at - _end) * 8;

    private int Read(int count)
    {
        if (_count < count) Refill();
        var value = (int)_bits & (1 << count) - 1;
        _bits >>= count;
        _count -= count;
        return value;
    }

    /// <summary>What stands at the beginning of a block, or behind the last one.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Header()
    {
        ct.ThrowIfCancellationRequested(); // a block may hold nothing, and there can be millions of those
        _state = Next();
        if (Over) _state = State.Short;
        // No two of the known codes fit in one look, so there is nothing to join.
        (_paired, _blockStart) = (_codes == KnownCodes, _filled);
    }

    private State Next()
    {
        if (_last)
        {
            Whole();
            return State.Ended;
        }
        _last = Read(1) == 1;
        switch (Read(2))
        {
            case 0:
                if (Over) return State.Short;
                Whole();
                if (_at + 4 > _end) Load();
                if (_at + 4 > _end) return State.Short;
                _stored = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_at));
                if (_stored != (BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_at + 2)) ^ 0xFFFF)) return State.Broken;
                _at += 4;
                return State.Stored;
            case 1:
                (_codes, _distances) = (KnownCodes, KnownDistances);
                return State.Coded;
            case 2:
                (_codes, _distances) = (_ownCodes, _ownDistances);
                return ReadCodes() ? State.Coded : State.Broken;
            default: return State.Broken;
        }
    }

    /// <summary>Goes on at the next whole byte.</summary>
    private void Whole()
    {
        _at -= _count >> 3;
        (_bits, _count) = (0, 0);
    }

    private bool ReadCodes()
    {
        Span<byte> lengths = stackalloc byte[Codes + 32 + 138], small = stackalloc byte[19];
        lengths.Clear();
        small.Clear();
        var (codes, distances, count) = (Read(5) + 257, Read(5) + 1, Read(4) + 4);
        if (codes > 286 || distances > Distances) return false; // the few symbols above stand for nothing, and zlib refuses such a block as well
        for (var i = 0; i < count; i++) small[LengthOrder[i]] = (byte)Read(3);
        Span<uint> table = stackalloc uint[128];
        if (!Build(small, CodeEntries.AsSpan(0, 19), table, 7, stackalloc ushort[19], stackalloc ushort[19], stackalloc int[17], whole: true)) return false;
        for (var at = 0; at < codes + distances;)
        {
            if (_count < 14) Refill();
            var entry = table[(int)_bits & 127];
            Read((int)entry & 63);
            var symbol = (int)(entry >> ValueShift);
            if (symbol < 16) { lengths[at++] = (byte)symbol; continue; }
            if (symbol == 16 && at == 0) return false;
            var repeat = symbol switch { 16 => 3 + Read(2), 17 => 3 + Read(3), _ => 11 + Read(7) };
            if (at + repeat > codes + distances) return Over; // when the data have ended, that is what is wrong
            if (symbol == 16) lengths.Slice(at, repeat).Fill(lengths[at - 1]); // zeros are there already
            at += repeat;
        }
        return lengths[256] != 0 && Build(lengths[..codes], CodeEntries, _ownCodes, Root, _sorted, _places, _firsts) && Build(lengths.Slice(codes, distances), DistanceEntries, _ownDistances, DistanceRoot, stackalloc ushort[32], stackalloc ushort[32], stackalloc int[17]);
    }

    /// <summary>
    /// False for a code that has gaps or overlaps. One symbol alone may take one bit, but not where the code has to be <paramref name="whole"/>. None at all is right
    /// as long as no code is used; among the lengths of codes each bit then stands for a length of zero, as in zlib, and what is missing is found out behind them.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Build(ReadOnlySpan<byte> lengths, ReadOnlySpan<uint> entries, Span<uint> table, int root, Span<ushort> sorted, Span<ushort> places, Span<int> firsts, bool whole = false)
    {
        Span<int> count = stackalloc int[16], next = stackalloc int[16];
        count.Clear();
        foreach (var length in lengths) count[length]++;
        count[0] = 0;
        var (longest, open) = (0, 1);
        next[0] = 0;
        for (var length = 1; length < 16; length++)
        {
            next[length] = next[length - 1] + count[length - 1];
            open = open * 2 - count[length];
            if (open < 0) return false;
            if (count[length] > 0) longest = length;
        }
        if (open > 0)
        {
            firsts.Clear();
            if (longest > 1 || whole && longest > 0) return false;
            var only = lengths.IndexOf((byte)1);
            (table[0], table[1]) = (only >= 0 ? entries[only] | 1 : Stop | Second | 1, Stop | Second | 1);
            for (var size = 2; size < 1 << root; size *= 2) table[..size].CopyTo(table[size..]);
            return true;
        }
        next.CopyTo(firsts);
        firsts[16] = next[15] + count[15];
        for (var symbol = 0; symbol < lengths.Length; symbol++) if (lengths[symbol] != 0) sorted[next[lengths[symbol]]++] = (ushort)symbol;

        // Codes are stored from their highest bit, so they are counted up in reversed order. The table grows with the length of the codes: each time it is
        // twice as long, and the new half starts as a copy of the old one.
        uint code = 0;
        int at = 0, prefix = -1, second = 0, end = 1 << root;
        for (var length = 1; length <= longest; length++)
        {
            if (length <= root) table[..(1 << length - 1)].CopyTo(table[(1 << length - 1)..]);
            for (var left = count[length]; left > 0; left--)
            {
                int symbol = sorted[at++];
                var entry = entries[symbol];
                places[symbol] = (ushort)code;
                if (length <= root) table[(int)code] = entry | (uint)length;
                else
                {
                    if (((int)code & (1 << root) - 1) != prefix)
                    {
                        prefix = (int)code & (1 << root) - 1;
                        (second, end) = (end, end + (1 << longest - root));
                        table[prefix] = (uint)second << ValueShift | Second | (uint)(longest - root) << FurtherShift | (uint)root;
                    }
                    for (var i = (int)code >> root; i < 1 << longest - root; i += 1 << length - root) table[second + i] = entry | (uint)(length - root);
                }
                var step = 1u << length - 1;
                while ((code & step) != 0) step >>= 1;
                code = step == 0 ? 0 : (code & step - 1) + step;
            }
        }
        for (var size = 1 << Math.Min(longest, root); size < 1 << root; size *= 2) table[..size].CopyTo(table[size..]);
        return true;
    }

    /// <summary>Joins two plain bytes where both codes fit in one look.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Pair()
    {
        _paired = true;
        var table = _ownCodes.AsSpan(0, 1 << Root);
        // Codes from the shortest to the longest, each with what stands in the table.
        Span<(int Code, uint Entry)> single = stackalloc (int, uint)[256];
        Span<int> ends = stackalloc int[Root + 1];
        var count = 0;
        for (var length = 1; length < Root; length++)
        {
            foreach (var symbol in _sorted.AsSpan(_firsts[length], _firsts[length + 1] - _firsts[length])) if (symbol < 256) single[count++] = (_places[symbol], CodeEntries[symbol] | (uint)length);
            ends[length] = count;
        }
        for (var i = 0; i < count; i++)
        {
            var (code, first) = single[i];
            var length = (int)first & 63;
            foreach (var (then, next) in single[..ends[Root - length]])
            {
                var step = 1 << length + ((int)next & 63);
                var both = first + (next & 63) + (1 << CountShift) | (uint)length << FurtherShift | next >> ValueShift << ValueShift + 8;
                for (var at = code | then << length; at < table.Length; at += step) table[at] = both;
            }
        }
    }

    private void Copy()
    {
        if (_at == _end) Load();
        var count = Math.Min(_stored, Math.Min(_end - _at, _room.Length - Room / 2 - _filled));
        _data.AsSpan(_at, count).CopyTo(_room.AsSpan(_filled));
        (_at, _filled, _stored) = (_at + count, _filled + count, _stored - count);
        if (_stored == 0) _state = State.Header;
        else if (_at == _end && _part == parts.Count) _state = State.Short;
    }

    /// <summary>Goes on until the block, the data or the room ends, or <paramref name="until"/>.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Decode(int until)
    {
        ReadOnlySpan<byte> from = _data;
        ReadOnlySpan<uint> codes = _codes, distances = _distances;
        var room = _room.AsSpan();
        var (bits, count, at, to) = (_bits, _count, _at, _filled);
        until = Math.Min(until, room.Length - Room + 1);
        var end = _end - 2 * sizeof(ulong); // up to there the bits can be filled up twice
        while (to < until && at <= end)
        {
            bits |= BinaryPrimitives.ReadUInt64LittleEndian(from[at..]) << count;
            at += 63 - count >> 3;
            count |= 56;
            // Three looks take at most 36 bits, which leaves 20 for the longest code of a length with its further bits.
            var entry = codes[(int)bits & (1 << Root) - 1];
            if ((entry & Bytes) != 0)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(room[to..], (ushort)(entry >> ValueShift));
                to += (int)(entry >> CountShift) & 3;
                bits >>= (int)entry;
                count -= (int)entry & 63;
                entry = codes[(int)bits & (1 << Root) - 1];
                if ((entry & Bytes) != 0)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(room[to..], (ushort)(entry >> ValueShift));
                    to += (int)(entry >> CountShift) & 3;
                    bits >>= (int)entry;
                    count -= (int)entry & 63;
                    entry = codes[(int)bits & (1 << Root) - 1];
                    if ((entry & Bytes) != 0)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(room[to..], (ushort)(entry >> ValueShift));
                        to += (int)(entry >> CountShift) & 3;
                        bits >>= (int)entry;
                        count -= (int)entry & 63;
                        continue;
                    }
                }
            }
            if ((entry & (Second | Stop)) == Second)
            {
                bits >>= Root;
                count -= Root;
                entry = codes[(int)(entry >> ValueShift) + ((int)bits & (1 << ((int)(entry >> FurtherShift) & 15)) - 1)];
                if ((entry & Bytes) != 0)
                {
                    room[to++] = (byte)(entry >> ValueShift);
                    bits >>= (int)entry;
                    count -= (int)entry & 63;
                    continue;
                }
            }
            bits >>= (int)entry;
            count -= (int)entry & 63;
            if ((entry & Stop) != 0)
            {
                _state = (entry & Second) != 0 ? State.Broken : State.Header;
                break;
            }
            var further = (int)(entry >> FurtherShift) & 15;
            var repeat = (int)(entry >> ValueShift) + ((int)bits & (1 << further) - 1);
            bits >>= further;
            count -= further;
            bits |= BinaryPrimitives.ReadUInt64LittleEndian(from[at..]) << count;
            at += 63 - count >> 3;
            count |= 56;
            entry = distances[(int)bits & (1 << DistanceRoot) - 1];
            if ((entry & (Second | Stop)) == Second)
            {
                bits >>= DistanceRoot;
                count -= DistanceRoot;
                entry = distances[(int)(entry >> ValueShift) + ((int)bits & (1 << ((int)(entry >> FurtherShift) & 15)) - 1)];
            }
            bits >>= (int)entry;
            count -= (int)entry & 63;
            further = (int)(entry >> FurtherShift) & 15;
            var distance = (int)(entry >> ValueShift) + ((int)bits & (1 << further) - 1);
            bits >>= further;
            count -= further;
            if ((entry & Stop) != 0 || distance > to) { _state = State.Broken; break; }
            Repeat(room, to, distance, repeat);
            to += repeat;
        }
        (_bits, _count, _at, _filled) = (bits, count, at, to);
    }

    /// <summary>The last few codes, one by one, each checked for being there in full.</summary>
    [MethodImpl(Lanes.Hot)]
    private void DecodeLast()
    {
        while (_filled <= _room.Length - Room)
        {
            Refill();
            var past = Math.Max(0, _at - _end) * 8; // bits that are not of the data
            var (bits, count) = (_bits, _count);
            var entry = _codes[(int)bits & (1 << Root) - 1];
            if ((entry & (Second | Stop)) == Second)
            {
                bits >>= Root;
                count -= Root;
                entry = _codes[(int)(entry >> ValueShift) + ((int)bits & (1 << ((int)(entry >> FurtherShift) & 15)) - 1)];
            }
            var first = (int)(entry >> FurtherShift) & 15;
            if ((entry & Bytes) == 2 << CountShift && count - (int)(entry & 63) < past) entry = entry & 0xFF0000 | 1 << CountShift | (uint)first; // only the first is there
            bits >>= (int)entry;
            count -= (int)entry & 63;
            if (count < past) { _state = State.Short; return; }
            if ((entry & Bytes) != 0)
            {
                _room[_filled] = (byte)(entry >> ValueShift);
                _room[_filled + 1] = (byte)(entry >> ValueShift + 8);
                _filled += (int)(entry >> CountShift) & 3;
                (_bits, _count) = (bits, count);
                continue;
            }
            if ((entry & Stop) != 0)
            {
                (_bits, _count) = (bits, count);
                _state = (entry & Second) != 0 ? State.Broken : State.Header;
                return;
            }
            var further = (int)(entry >> FurtherShift) & 15;
            var repeat = (int)(entry >> ValueShift) + ((int)bits & (1 << further) - 1);
            bits >>= further;
            count -= further;
            entry = _distances[(int)bits & (1 << DistanceRoot) - 1];
            if ((entry & (Second | Stop)) == Second)
            {
                bits >>= DistanceRoot;
                count -= DistanceRoot;
                entry = _distances[(int)(entry >> ValueShift) + ((int)bits & (1 << ((int)(entry >> FurtherShift) & 15)) - 1)];
            }
            bits >>= (int)entry;
            count -= (int)entry & 63;
            further = (int)(entry >> FurtherShift) & 15;
            var distance = (int)(entry >> ValueShift) + ((int)bits & (1 << further) - 1);
            bits >>= further;
            count -= further;
            if (count < past) { _state = State.Short; return; }
            if ((entry & Stop) != 0 || distance > _filled) { _state = State.Broken; return; }
            Repeat(_room, _filled, distance, repeat);
            _filled += repeat;
            (_bits, _count) = (bits, count);
        }
    }

    /// <summary>Writes up to 15 bytes more than asked for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Repeat(Span<byte> room, int to, int distance, int count)
    {
        if (distance < Vector128Size)
        {
            // A few bytes over and over: as many whole rounds of them as one vector holds are written at a time.
            var rounds = Rounds[distance];
            var several = Vector128.Shuffle(Vector128.Create(room.Slice(to - distance, Vector128Size)), Vector128.Create(Turns.AsSpan(distance * Vector128Size, Vector128Size)));
            for (; count > 0; count -= rounds, to += rounds) several.CopyTo(room[to..]);
            return;
        }
        for (; count > 0; count -= Vector128Size, to += Vector128Size) Vector128.Create(room.Slice(to - distance, Vector128Size)).CopyTo(room[to..]);
    }

    [MethodImpl(Lanes.Hot)]
    internal static uint Adler(ReadOnlySpan<byte> bytes, uint checksum)
    {
        const int Most = 5552; // as many bytes as fit before the sums would overflow
        const uint Prime = 65_521;
        var (sum, sums) = (checksum & 0xFFFF, checksum >> 16);
        while (bytes.Length > 0)
        {
            var part = bytes[..Math.Min(Most, bytes.Length)];
            bytes = bytes[part.Length..];
            if (Vector128.IsHardwareAccelerated)
            {
                var (high, low) = (Vector128.Create((short)16, 15, 14, 13, 12, 11, 10, 9), Vector128.Create((short)8, 7, 6, 5, 4, 3, 2, 1));
                Vector128<int> total = default, before = default, weighted = default;
                var rounds = part.Length / 16;
                for (; part.Length >= 16; part = part[16..])
                {
                    var now = Vector128.Create(part[..16]);
                    before += total;
                    total += Lanes.SumBytes(now);
                    weighted += Lanes.SumPairs(Vector128.WidenLower(now).AsInt16(), high) + Lanes.SumPairs(Vector128.WidenUpper(now).AsInt16(), low);
                }
                sums += (uint)(rounds * 16) * sum + (uint)Vector128.Sum(before) * 16 + (uint)Vector128.Sum(weighted);
                sum += (uint)Vector128.Sum(total);
            }
            foreach (var value in part)
            {
                sum += value;
                sums += sum;
            }
            (sum, sums) = (sum % Prime, sums % Prime);
        }
        return sums << 16 | sum;
    }

    private static uint[] BuildKnown(uint[] entries, int size, int root, byte[] lengths)
    {
        var table = new uint[size];
        Build(lengths, entries, table, root, new ushort[lengths.Length], new ushort[lengths.Length], new int[17]);
        return table;
    }

    private static uint[] BuildCodeEntries()
    {
        var entries = new uint[Codes];
        for (var i = 0; i < 256; i++) entries[i] = (uint)i << ValueShift | 1 << CountShift;
        entries[256] = Stop;
        for (int i = 257, start = 3; i < 285; i++)
        {
            var further = i < 265 ? 0 : (i - 261) / 4;
            entries[i] = (uint)start << ValueShift | (uint)further << FurtherShift;
            start += 1 << further;
        }
        entries[285] = 258 << ValueShift;
        entries[286] = entries[287] = Stop | Second;
        return entries;
    }

    private static uint[] BuildDistanceEntries()
    {
        var entries = new uint[32];
        for (int i = 0, start = 1; i < Distances; i++)
        {
            var further = i < 4 ? 0 : (i - 2) / 2;
            entries[i] = (uint)start << ValueShift | (uint)further << FurtherShift;
            start += 1 << further;
        }
        entries[30] = entries[31] = Stop | Second;
        return entries;
    }
}
