using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>
/// Black and white rows as fax machines send them, from ITU-T T.4 (group 3) and T.6 (group 4). A row is a list of places where the colour changes: first to black,
/// then to white and so on. In two dimensions these places are told by how far they lie from those in the row above.
/// <para>
/// A line of a telephone loses a few bits now and then, and in group 3 a mark before every row tells where to go on. So a row that cannot be read is replaced by the one
/// before it, as fax machines do. Group 4 has no marks, because it is for lines without errors, and there one wrong bit spoils all that follows.
/// </para>
/// </summary>
internal sealed class Fax : TiffPacking
{
    /// <summary>The code of every run up to 63 pixels, then of 64, 128 and so on up to 1728. The highest bit of each number only shows where its code begins.</summary>
    internal static ReadOnlySpan<ushort> White =>
    [
        0b1_00110101, 0b1_000111, 0b1_0111, 0b1_1000, 0b1_1011, 0b1_1100, 0b1_1110, 0b1_1111, 0b1_10011, 0b1_10100, 0b1_00111, 0b1_01000, 0b1_001000, 0b1_000011, 0b1_110100, 0b1_110101,
        0b1_101010, 0b1_101011, 0b1_0100111, 0b1_0001100, 0b1_0001000, 0b1_0010111, 0b1_0000011, 0b1_0000100, 0b1_0101000, 0b1_0101011, 0b1_0010011, 0b1_0100100, 0b1_0011000, 0b1_00000010, 0b1_00000011, 0b1_00011010,
        0b1_00011011, 0b1_00010010, 0b1_00010011, 0b1_00010100, 0b1_00010101, 0b1_00010110, 0b1_00010111, 0b1_00101000, 0b1_00101001, 0b1_00101010, 0b1_00101011, 0b1_00101100, 0b1_00101101, 0b1_00000100, 0b1_00000101, 0b1_00001010,
        0b1_00001011, 0b1_01010010, 0b1_01010011, 0b1_01010100, 0b1_01010101, 0b1_00100100, 0b1_00100101, 0b1_01011000, 0b1_01011001, 0b1_01011010, 0b1_01011011, 0b1_01001010, 0b1_01001011, 0b1_00110010, 0b1_00110011, 0b1_00110100,
        0b1_11011, 0b1_10010, 0b1_010111, 0b1_0110111, 0b1_00110110, 0b1_00110111, 0b1_01100100, 0b1_01100101, 0b1_01101000, 0b1_01100111, 0b1_011001100, 0b1_011001101, 0b1_011010010, 0b1_011010011,
        0b1_011010100, 0b1_011010101, 0b1_011010110, 0b1_011010111, 0b1_011011000, 0b1_011011001, 0b1_011011010, 0b1_011011011, 0b1_010011000, 0b1_010011001, 0b1_010011010, 0b1_011000, 0b1_010011011,
    ];

    /// <inheritdoc cref="White"/>
    internal static ReadOnlySpan<ushort> Black =>
    [
        0b1_0000110111, 0b1_010, 0b1_11, 0b1_10, 0b1_011, 0b1_0011, 0b1_0010, 0b1_00011, 0b1_000101, 0b1_000100, 0b1_0000100, 0b1_0000101, 0b1_0000111, 0b1_00000100, 0b1_00000111, 0b1_000011000,
        0b1_0000010111, 0b1_0000011000, 0b1_0000001000, 0b1_00001100111, 0b1_00001101000, 0b1_00001101100, 0b1_00000110111, 0b1_00000101000, 0b1_00000010111, 0b1_00000011000, 0b1_000011001010, 0b1_000011001011, 0b1_000011001100, 0b1_000011001101, 0b1_000001101000, 0b1_000001101001,
        0b1_000001101010, 0b1_000001101011, 0b1_000011010010, 0b1_000011010011, 0b1_000011010100, 0b1_000011010101, 0b1_000011010110, 0b1_000011010111, 0b1_000001101100, 0b1_000001101101, 0b1_000011011010, 0b1_000011011011, 0b1_000001010100, 0b1_000001010101, 0b1_000001010110, 0b1_000001010111,
        0b1_000001100100, 0b1_000001100101, 0b1_000001010010, 0b1_000001010011, 0b1_000000100100, 0b1_000000110111, 0b1_000000111000, 0b1_000000100111, 0b1_000000101000, 0b1_000001011000, 0b1_000001011001, 0b1_000000101011, 0b1_000000101100, 0b1_000001011010, 0b1_000001100110, 0b1_000001100111,
        0b1_0000001111, 0b1_000011001000, 0b1_000011001001, 0b1_000001011011, 0b1_000000110011, 0b1_000000110100, 0b1_000000110101, 0b1_0000001101100, 0b1_0000001101101, 0b1_0000001001010, 0b1_0000001001011, 0b1_0000001001100, 0b1_0000001001101, 0b1_0000001110010,
        0b1_0000001110011, 0b1_0000001110100, 0b1_0000001110101, 0b1_0000001110110, 0b1_0000001110111, 0b1_0000001010010, 0b1_0000001010011, 0b1_0000001010100, 0b1_0000001010101, 0b1_0000001011010, 0b1_0000001011011, 0b1_0000001100100, 0b1_0000001100101,
    ];

    /// <summary>Runs of 1792, 1856 and so on up to 2560, the same for both colours.</summary>
    internal static ReadOnlySpan<ushort> Long =>
    [
        0b1_00000001000, 0b1_00000001100, 0b1_00000001101, 0b1_000000010010, 0b1_000000010011, 0b1_000000010100, 0b1_000000010101, 0b1_000000010110, 0b1_000000010111, 0b1_000000011100, 0b1_000000011101, 0b1_000000011110, 0b1_000000011111,
    ];

    private const int Longest = 13; // bits of a code
    private const int Pass = 4, Runs = 5, Other = 6;
    private const int Zeros = 11; // or more, and a one: that is a mark

    // What may be lost before a page counts as damaged: one row in twenty, and no more than five together, less than a millimetre at 196 rows to the inch. No specification
    // says how much is too much. Fax servers with HylaFAX take a page for a bad one from the same numbers on.
    private const int OneIn = 20, Together = 5;

    // By the next 13 bits: the run and, in the lowest four bits, the length of its code. Zero where no code fits.
    private static readonly ushort[][] Codes = [Build(White), Build(Black)];

    private readonly int _width, _kind;
    private readonly bool _flat, _bare;
    private int[] _above, _now; // where the colour changes, then the width of the row four times
    private long _at; // in bits
    private readonly long _most; // rows that may be lost
    private long _lost;
    private int _together;
    private bool _marked, _astray; // whether there was a mark, and whether the row above is not the one that was sent

    /// <summary>
    /// For so many rows in all pieces. The kind is the number of the packing in TIFF. The options say in bit 0 whether rows of group 3 may look at the one above, and in
    /// bit 1 whether there may be pixels without any code.
    /// </summary>
    public Fax(int width, long rows, int kind, int options) =>
        (_width, _most, _kind, _flat, _bare, _above, _now) = (width, rows / OneIn, kind, (options & 1) == 0, (options & 2) != 0, new int[width + 5], new int[width + 5]);

    /// <summary>Whether the data asked for pixels without any code, which hardly any program ever wrote.</summary>
    public bool Uncompressed { get; private set; }

    public override bool Start(ReadOnlySpan<byte> data)
    {
        (_at, _marked, _astray) = (0, false, false);
        _now.AsSpan(0, 4).Fill(_width); // above the first row all is white
        return true;
    }

    [MethodImpl(Lanes.Hot)]
    public override bool Next(ReadOnlySpan<byte> data, Span<byte> row)
    {
        (_above, _now) = (_now, _above);
        var (flat, known) = (_kind != TiffPage.Fax4, true);
        if (_kind == TiffPage.FaxRows) _at = _at + 7 & ~7L;
        var from = _at;
        if (_kind == TiffPage.Fax3)
        {
            var marked = SkipMark(data);
            from = _at;
            if (!_flat)
            {
                // What lies between a row and a mark is most often the rest of that row, which a wrong bit has made too short, and not another one.
                if (!marked && _marked && FindMark(data, _at)) (marked, _astray, from) = (SkipMark(data), true, _at);
                // The bit after the mark tells how the row is written. Without the mark nobody knows.
                flat = marked && Peek(data) >> Longest - 1 == 1;
                known = flat || marked && !_astray;
                if (marked) _at++; // or that is the first zero of another mark, and the row is empty: then the search begins with it
            }
            _marked |= marked;
        }
        var count = !known ? -1 : flat ? ReadAlone(data) : ReadByAbove(data);
        if (count >= 0 && _at <= data.Length * 8L)
        {
            _now.AsSpan(count, 4).Fill(_width);
            (_together, _astray) = (0, false);
        }
        else
        {
            // Only the marks of group 3 tell where another row begins.
            if (_kind != TiffPage.Fax3 || Uncompressed || ++_lost > _most || ++_together > Together || !FindMark(data, from) && !_marked) return false;
            (_above, _now, _astray) = (_now, _above, true);
        }
        row.Clear();
        for (var i = 0; _now[i] < _width; i += 2) Blacken(row, _now[i], _now[i + 1]);
        return true;
    }

    /// <summary>Goes to the next mark, or to the end. No code and no two codes one after another have as many zeros as a mark, so reading never passes over one.</summary>
    private bool FindMark(ReadOnlySpan<byte> data, long from)
    {
        var zeros = 0;
        for (var i = from >> 3; i < data.Length; i++)
        {
            int eight = data[(int)i];
            if (i == from >> 3) eight |= 0xFF00 >> (int)(from & 7) & 255;
            var first = BitOperations.LeadingZeroCount((uint)eight) - 24;
            if (eight != 0 && zeros + first >= Zeros)
            {
                _at = i * 8 + first - Zeros;
                return true;
            }
            zeros = eight == 0 ? Math.Min(zeros, Zeros) + 8 : BitOperations.TrailingZeroCount(eight);
        }
        _at = data.Length * 8L;
        return false;
    }

    [MethodImpl(Lanes.Hot)]
    private int ReadAlone(ReadOnlySpan<byte> data)
    {
        var (count, at) = (0, 0);
        for (var colour = 0; at < _width; colour ^= 1)
        {
            var run = Run(data, colour, _width - at);
            if (run < 0) return -1;
            count = Change(count, at += run);
        }
        return count;
    }

    [MethodImpl(Lanes.Hot)]
    private int ReadByAbove(ReadOnlySpan<byte> data)
    {
        // Before the first pixel lies a white one that is not in the picture. Every turn takes at least one bit, and behind the end of the data there is no code.
        var (count, at, next) = (0, -1, 0);
        var above = _above;
        while (at < _width)
        {
            // The first change above to the right of here, from the colour at hand to the other. Those to black have even numbers.
            while (above[next] <= at && above[next] < _width) next += 2;
            var bits = Peek(data);
            var (mode, length) = bits >> 12 == 1 ? (0, 1) : (bits >> 10) switch
            {
                3 => (1, 3),
                2 => (-1, 3),
                1 => (Runs, 3),
                _ => (bits >> 6) switch
                {
                    >= 8 => (Pass, 4),
                    6 or 7 => (2, 6),
                    4 or 5 => (-2, 6),
                    3 => (3, 7),
                    2 => (-3, 7),
                    1 => (Other, 7),
                    _ => (Other, 0),
                },
            };
            _at += length;
            switch (mode)
            {
                case Pass:
                    at = above[next + 1];
                    break;
                case Runs:
                    at = Math.Max(at, 0);
                    for (var i = 0; i < 2; i++)
                    {
                        // Whether the run is black follows from how many changes there have been.
                        var run = Run(data, count & 1, _width - at);
                        if (run < 0) return -1;
                        count = Change(count, at += run);
                        if (at == _width && i == 0) return Run(data, count + 1 & 1, 0) < 0 ? -1 : count;
                    }
                    break;
                case Other:
                    Uncompressed = _bare && length > 0 && (bits >> 3 & 7) == 7; // the other seven numbers here have no meaning yet
                    return -1;
                default:
                    var place = above[next] + mode;
                    if (place < Math.Max(at, 0) || place > _width) return -1;
                    count = Change(count, at = place);
                    // Changes above are at least one pixel apart and this one lies at most three to the left, so none but the one before can be to the right of here.
                    next = next > 0 ? next - 1 : 1;
                    break;
            }
        }
        return count;
    }

    /// <summary>Notes that the colour changes here. Two changes at one place are none, so the list never grows longer than the row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Change(int count, int at)
    {
        if (count > 0 && _now[count - 1] == at) return count - 1;
        if (at < _width) _now[count++] = at;
        return count;
    }

    /// <summary>The length of a run, or less than zero when there is no code for one or it is longer than the room left.</summary>
    [MethodImpl(Lanes.Hot)]
    private int Run(ReadOnlySpan<byte> data, int colour, int most)
    {
        var codes = Codes[colour];
        for (var all = 0; ;)
        {
            int code = codes[Peek(data)];
            if (code == 0) return -1;
            _at += code & 15;
            all += code >> 4;
            if (all > most) return -1;
            if (code >> 4 < 64) return all;
        }
    }

    /// <summary>Passes over the mark between two rows: at least eleven zeros and a one. No code begins with as many.</summary>
    private bool SkipMark(ReadOnlySpan<byte> data)
    {
        if (Peek(data) >> Longest - Zeros != 0) return false;
        for (_at += Zeros; _at < data.Length * 8L; _at++)
        {
            if ((_at & 7) == 0 && data[(int)(_at >> 3)] == 0) _at += 7;
            else if ((data[(int)(_at >> 3)] << (int)(_at & 7) & 128) != 0)
            {
                _at++;
                return true;
            }
        }
        return false;
    }

    /// <summary>The next 13 bits, with zeros behind the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Peek(ReadOnlySpan<byte> data)
    {
        var from = (int)(_at >> 3);
        var four = from <= data.Length - 4 ? BinaryPrimitives.ReadUInt32BigEndian(data[from..]) : Last(data, from);
        return (int)(four << (int)(_at & 7) >> 32 - Longest);

        static uint Last(ReadOnlySpan<byte> data, int from)
        {
            var four = 0u;
            for (var i = 0; i < 4; i++) four = four << 8 | (from + i < data.Length ? data[from + i] : 0u);
            return four;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Blacken(Span<byte> row, int from, int to)
    {
        var (first, last) = (from >> 3, to >> 3);
        var (left, right) = ((byte)(255 >> (from & 7)), (byte)~(255 >> (to & 7)));
        if (first == last)
        {
            row[first] |= (byte)(left & right);
            return;
        }
        row[first] |= left;
        row[(first + 1)..last].Fill(255);
        if (right != 0) row[last] |= right;
    }

    private static ushort[] Build(ReadOnlySpan<ushort> own)
    {
        var codes = new ushort[1 << Longest];
        for (var i = 0; i < own.Length; i++) Add(own[i], i < 64 ? i : (i - 63) * 64);
        for (var i = 0; i < Long.Length; i++) Add(Long[i], 1792 + i * 64);
        return codes;

        void Add(int code, int run)
        {
            var length = int.Log2(code);
            codes.AsSpan((code ^ 1 << length) << Longest - length, 1 << Longest - length).Fill((ushort)(run << 4 | length));
        }
    }
}
