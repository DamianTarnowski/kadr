using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

/// <summary>
/// Reads one tile of an AV1 picture. This part holds the numbers that are stored with changing probabilities and the way blocks are divided. All follows
/// the AV1 specification; the names of its values are in the comments where ours differ.
/// </summary>
internal ref partial struct Av1Tile
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly Span<ushort> _odds;
    private readonly bool _adapts;
    private int _at, _bits;
    private uint _range;
    private ulong _window;

    private readonly Av1Frame _frame;
    private readonly Av1Header _header;
    private readonly Av1Sequence _sequence;
    private readonly Av1Rows _above, _left;
    private readonly Av1Room _room;
    private readonly int _firstRow, _endRow, _firstColumn, _endColumn, _depth, _subX, _subY, _planes, _rows, _columns;

    // The block that is being read. Rows and columns are counted in 4 pixels, sizes are powers of two of them.
    private int _row, _column, _size, _wide, _high, _segment, _mode, _modeUv, _angle, _angleUv, _filter, _lightU, _lightV, _tx, _colours, _coloursUv;
    private bool _hasUv, _skip, _copy, _lossless, _hasAbove, _hasLeft, _hasAboveUv, _hasLeftUv, _readDeltas;

    private int _quantizer, _lastQuantizer, _dcY, _dcU, _dcV, _acY, _acU, _acV;

    /// <summary>Whether the block above or the one to the left was predicted in a smooth way.</summary>
    private bool _smoothNear, _smoothNearUv;

    /// <summary>From where the block is copied, in pixels from its own place.</summary>
    private int _down, _across;

    /// <summary>How far the brightness of this block was read, in pixels.</summary>
    private int _lightWide, _lightHigh;

    /// <summary>The tile breaks a rule and cannot be read.</summary>
    private bool _broken;

    public Av1Tile(ReadOnlySpan<byte> data, Av1Frame frame, Av1Rows above, Av1Room room, int row, int column)
    {
        _data = data;
        (_frame, _header, _sequence, _above, _room) = (frame, frame.Header, frame.Header.Sequence, above, room);
        (_firstRow, _endRow) = (_header.TileRows[row], _header.TileRows[row + 1]);
        (_firstColumn, _endColumn) = (_header.TileColumns[column], _header.TileColumns[column + 1]);
        (_rows, _columns, _depth, _planes) = (_header.Rows, _header.Columns, _sequence.Depth, _sequence.Planes);
        (_subX, _subY) = (_sequence.SubX, _sequence.SubY);
        _left = room.Left;
        _adapts = _header.Adapts;
        T.Start(_header.Quantizer).CopyTo(room.Odds);
        _odds = room.Odds;
        (_range, _bits) = (1 << 15, -15);
        _quantizer = _header.Quantizer;
        _lastQuantizer = -1;
        Fill();
    }

    /// <summary>Reads all blocks of the tile. False when it is damaged.</summary>
    public bool Read(CancellationToken ct)
    {
        _above.Clear(_firstColumn, _endColumn);
        for (var plane = 0; plane < 3; plane++) _room.LastUnits[plane] = new Av1Unit { A0 = 3, A1 = -7, A2 = 15, B0 = 3, B1 = -7, B2 = 15 };
        _room.LastGuided.AsSpan().Fill((-32, 31));
        _room.EdgeDeltas.AsSpan().Clear();
        var log = _sequence.Big ? 5 : 4;
        for (var row = _firstRow; row < _endRow; row += 1 << log)
        {
            ct.ThrowIfCancellationRequested();
            _left.Clear(0, 32);
            for (var column = _firstColumn; column < _endColumn; column += 1 << log)
            {
                _readDeltas = _header.DeltaQ;
                for (var y = row >> 4; y < Math.Min(row + (1 << log), _rows) + 15 >> 4; y++)
                    for (var x = column >> 4; x < Math.Min(column + (1 << log), _columns) + 15 >> 4; x++) _frame.Cdef[y * (_columns + 15 >> 4) + x] = -1;
                StartDecoded(row, column, log);
                Restoration(row, column, 1 << log);
                Divide(row, column, log);
                if (_broken || Ended) return false;
            }
        }
        return true;
    }

    /// <summary>More was read than there is. A few zeros at the end are left out by the coder.</summary>
    private readonly bool Ended => (_data.Length - _at) * 8L + _bits < -14;

    /// <summary>The next value of a set of probabilities, which then learns from it.</summary>
    [MethodImpl(Lanes.Hot)]
    private int Next(int set, int values)
    {
        var places = values <= 2 ? 2 : values <= 4 ? 4 : values <= 8 ? 8 : 16;
        var odds = _odds.Slice(set, places);
        var (high, value, from, to) = ((uint)(_window >> 48), -1, 0u, _range);
        do
        {
            value++;
            from = to;
            to = value == values - 1 ? 0 : ((_range >> 8) * (uint)(odds[value] >> 6) >> 1) + 4 * (uint)(values - 1 - value);
        } while (high < to);
        Take(from, to);
        if (_adapts) Learn(odds, value, values);
        return value;
    }

    /// <summary>The same for a yes or no.</summary>
    [MethodImpl(Lanes.Hot)]
    private bool Next(int set)
    {
        var odds = _odds.Slice(set, 2);
        int chance = odds[0], used = odds[1];
        var to = ((_range >> 8) * (uint)(chance >> 6) >> 1) + 4;
        var yes = (uint)(_window >> 48) < to;
        if (yes) Take(to, 0);
        else Take(_range, to);
        if (!_adapts) return yes;
        var rate = 4 + (used > 15 ? 1 : 0) + (used > 31 ? 1 : 0);
        odds[0] = (ushort)(yes ? chance + (32768 - chance >> rate) : chance - (chance >> rate));
        if (used < 32) odds[1]++;
        return yes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Learn(Span<ushort> odds, int value, int values)
    {
        var used = odds[^1];
        var rate = 3 + (used > 15 ? 1 : 0) + (used > 31 ? 1 : 0) + (values > 3 ? 2 : 1);
        for (var i = 0; i < values - 1; i++) odds[i] = (ushort)(i < value ? odds[i] + (32768 - odds[i] >> rate) : odds[i] - (odds[i] >> rate));
        if (used < 32) odds[^1]++;
    }

    /// <summary>Goes on with the part of the range from <paramref name="to"/> to <paramref name="from"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Take(uint from, uint to)
    {
        _range = from - to;
        var shift = System.Numerics.BitOperations.LeadingZeroCount(_range) - 16;
        _range <<= shift;
        _window = _window - ((ulong)to << 48) << shift;
        if ((_bits -= shift) < 0) Fill();
    }

    /// <summary>The window holds the difference in its upper 16 bits and below them what comes next, with all bits turned over.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Fill()
    {
        while (_bits <= 40)
        {
            _window |= (ulong)(byte)~(_at < _data.Length ? _data[_at] : 0) << 40 - _bits;
            _bits += 8;
            _at++;
        }
    }

    /// <summary>A bit that is as likely 0 as 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Bit()
    {
        var to = (_range >> 8 << 7) + 4;
        var one = (uint)(_window >> 48) < to;
        if (one) Take(to, 0);
        else Take(_range, to);
        return one ? 1 : 0;
    }

    private int Bits(int count)
    {
        var value = 0;
        for (; count > 0; count--) value = value << 1 | Bit();
        return value;
    }
}
