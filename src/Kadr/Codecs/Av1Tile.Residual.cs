using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// The numbers of a block, which are added to the prediction, and the order in which its parts are read and predicted.
internal ref partial struct Av1Tile
{
    /// <summary>The size of the transform for the colours: the largest that fits, but not above 32.</summary>
    private readonly int UvTx()
    {
        if (_lossless) return T.Tx4;
        var (wide, high) = (Math.Clamp(T.BlockWide[_size] + 2 - _subX, 2, 5), Math.Clamp(T.BlockHigh[_size] + 2 - _subY, 2, 5));
        for (var tx = 0; ; tx++)
            if (T.TxWide[tx] == wide && T.TxHigh[tx] == high) return tx;
    }

    /// <summary>Predicts the block and adds the numbers. In blocks above 64 pixels each part of 64×64 has the brightness and then the colours.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Residual()
    {
        var uvTx = _hasUv ? UvTx() : 0;
        for (var down = 0; down < _high; down += 16)
            for (var across = 0; across < _wide; across += 16)
                for (var plane = 0; plane < (_hasUv ? 3 : 1); plane++)
                {
                    var (subX, subY, tx) = plane == 0 ? (0, 0, _tx) : (_subX, _subY, uvTx);
                    var (wide, high) = (Math.Max(1, Math.Min(16, _wide) >> subX), Math.Max(1, Math.Min(16, _high) >> subY));
                    var (left, top) = ((_column >> subX) + (across >> subX), (_row >> subY) + (down >> subY));
                    if (plane == 0 && _copy && !_lossless) Tree(left, top, wide, high);
                    else
                        for (var y = 0; y < high; y += 1 << T.TxHigh[tx] - 2)
                            for (var x = 0; x < wide; x += 1 << T.TxWide[tx] - 2) Transform(plane, left + x, top + y, tx);
                }
    }

    /// <summary>One transform. The place is counted in 4 pixels of the plane.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Transform(int plane, int column, int row, int tx)
    {
        var (subX, subY) = plane == 0 ? (0, 0) : (_subX, _subY);
        var (columns, rows) = (_columns >> subX, _rows >> subY);
        if (column >= columns || row >= rows || _broken) return;
        if (!_copy) Predict(plane, column, row, tx);
        var (wide, high) = (1 << T.TxWide[tx] - 2, 1 << T.TxHigh[tx] - 2);
        if (!_skip)
        {
            var end = Numbers(plane, column, row, tx, out var kind);
            if (end > 0)
            {
                var stride = _frame.Strides[plane];
                Av1Transform.Add(_room, _frame.Planes[plane].AsSpan((row * stride + column) * 4), stride, tx, kind, _lossless, end, _depth);
            }
        }
        var sizes = plane == 0 ? _frame.Tx : plane == 1 ? _frame.TxUv : [];
        if (sizes.Length > 0)
            for (var y = row; y < Math.Min(row + high, rows); y++) sizes.AsSpan(y * columns + column, Math.Min(wide, columns - column)).Fill((byte)tx);
        var mask = (1UL << wide) - 1 << (column & (_sequence.Big ? 31 : 15) >> subX) + 1;
        var first = plane * 34 + (row & (_sequence.Big ? 31 : 15) >> subY) + 1;
        foreach (ref var decoded in _room.Decoded.AsSpan(first, high)) decoded |= mask;
    }

    /// <summary>Marks what was read before this superblock: the row above it and the column to the left, as far as the tile goes.</summary>
    private readonly void StartDecoded(int row, int column, int log)
    {
        for (var plane = 0; plane < _planes; plane++)
        {
            var (subX, subY) = plane == 0 ? (0, 0) : (_subX, _subY);
            var size = 1 << log;
            var decoded = _room.Decoded.AsSpan(plane * 34, 34);
            var (wide, high) = (Math.Min((size >> subX) + 1, _endColumn - column >> subX), Math.Min(size >> subY, _endRow - row >> subY));
            decoded.Clear();
            decoded[0] = (2UL << wide) - 1;
            decoded.Slice(1, high).Fill(1);
        }
    }

    private readonly void ForgetLevels()
    {
        for (var plane = 0; plane < (_hasUv ? 3 : 1); plane++)
        {
            var (subX, subY) = plane == 0 ? (0, 0) : (_subX, _subY);
            _above.Levels[plane].AsSpan(_column >> subX, Math.Max(1, _wide >> subX)).Clear();
            _left.Levels[plane].AsSpan((_row & 31) >> subY, Math.Max(1, _high >> subY)).Clear();
        }
    }

    /// <summary>
    /// Reads the numbers of a transform into <see cref="Av1Room.Numbers"/>, already multiplied by the quantizer. Returns how many there are in the order of
    /// the scan, up to the last that is not 0.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private int Numbers(int plane, int column, int row, int tx, out int kind)
    {
        kind = 0;
        var (subX, subY, colour) = plane == 0 ? (0, 0, 0) : (_subX, _subY, 1);
        int logWide = T.TxWide[tx], logHigh = T.TxHigh[tx];
        var (wide4, high4) = (1 << logWide - 2, 1 << logHigh - 2);
        var above = _above.Levels[plane].AsSpan(column, wide4);
        var left = _left.Levels[plane].AsSpan(row & 31 >> subY, high4);
        var group = Math.Min(logWide, logHigh) + Math.Max(logWide, logHigh) - 3 >> 1;

        var none = Next(T.NoneLeft + (group * 13 + NoneContext(plane, tx, above, left)) * 2);
        if (plane == 0) kind = none ? 0 : ReadKind(tx);
        else if (!none) kind = ColourKind(tx, column << subX, row << subY);
        if (_copy && plane == 0) RememberKind(column, row, wide4, high4, kind);
        if (none)
        {
            above.Clear();
            left.Clear();
            return 0;
        }

        // Where the last number is.
        (logWide, logHigh) = (Math.Min(logWide, 5), Math.Min(logHigh, 5));
        var scan = T.Scan(tx, kind);
        var flat = scan.Direction == 0 ? 0 : 1;
        var last = (logWide + logHigh) switch
        {
            4 => Next(T.End16 + (colour * 2 + flat) * 8, 5),
            5 => Next(T.End32 + (colour * 2 + flat) * 8, 6),
            6 => Next(T.End64 + (colour * 2 + flat) * 8, 7),
            7 => Next(T.End128 + (colour * 2 + flat) * 8, 8),
            8 => Next(T.End256 + (colour * 2 + flat) * 16, 9),
            9 => Next(T.End512 + colour * 16, 10),
            _ => Next(T.End1024 + colour * 16, 11),
        };
        var end = last + 1;
        if (last >= 2)
        {
            end = (1 << last - 1) + 1;
            if (Next(T.EndExtra + ((group * 2 + colour) * 9 + last - 2) * 2)) end += 1 << last - 2;
            for (var bit = last - 3; bit >= 0; bit--) end += Bit() << bit;
        }

        // The numbers from the last to the first, up to 15. How large the neighbours to the right and below are tells how large each one will be.
        var (wide, high) = (1 << logWide, 1 << logHigh);
        var stride = wide + 4;
        var small = _room.Small.AsSpan(0, stride * (high + 4));
        small.Clear();
        ReadOnlySpan<ushort> order = scan.Order;
        ReadOnlySpan<byte> contexts = scan.Context;
        var (far1, far2, far3) = scan.Direction switch { 0 => (stride + 1, 2, 2 * stride), 1 => (2, 3, 4), _ => (2 * stride, 3 * stride, 4 * stride) };
        var baseSet = T.Base + (group * 2 + colour) * 42 * 4;
        var moreSet = T.More + (Math.Min(group, 3) * 2 + colour) * 21 * 4;
        {
            var place = order[end - 1];
            var at = place + (place >> logWide) * 4;
            var context = end == 1 ? 0 : end - 1 <= wide * high >> 3 ? 1 : end - 1 <= wide * high >> 2 ? 2 : 3;
            var value = Next(T.BaseEnd + ((group * 2 + colour) * 4 + context) * 4, 3) + 1;
            if (value > 2) value = More(moreSet + (contexts[place] >> 6) * 7 * 4, value, small, at, stride, far1);
            small[at] = (byte)value;
        }
        for (var i = end - 2; i >= 0; i--)
        {
            int place = order[i];
            var at = place + (place >> logWide) * 4;
            var near = small[at..];
            var sum = Math.Min((int)near[1], 3) + Math.Min((int)near[stride], 3) + Math.Min((int)near[far1], 3) + Math.Min((int)near[far2], 3) + Math.Min((int)near[far3], 3);
            int hint = contexts[place];
            var context = place == 0 && flat == 0 ? 0 : (hint & 63) + Math.Min(sum + 1 >> 1, 4);
            var value = Next(baseSet + context * 4, 4);
            if (value > 2) value = More(moreSet + (hint >> 6) * 7 * 4, value, small, at, stride, far1);
            near[0] = (byte)value;
        }

        // Then the signs, and what is above 14.
        var numbers = _room.Numbers.AsSpan(0, wide * high);
        var (dc, ac) = plane == 0 ? (_dcY, _acY) : plane == 1 ? (_dcU, _acU) : (_dcV, _acV);
        var level = _header.Matrices && kind < T.Identity && !_lossless ? _header.MatrixLevels[plane] : 15;
        ReadOnlySpan<byte> matrix = level < 15 ? T.Matrix(level, plane > 0, tx) : default;
        var shift = logWide + logHigh <= 8 ? 0 : T.TxWide[tx] + T.TxHigh[tx] <= 10 ? 1 : 2;
        var most = 1 << 7 + _depth;
        var (total, sign) = (0, 0);
        for (var i = 0; i < end; i++)
        {
            int place = order[i];
            int value = small[place + (place >> logWide) * 4];
            if (value == 0) continue;
            int minus;
            if (i == 0)
            {
                minus = Next(T.DcSign + (colour * 3 + SignContext(above, left)) * 2) ? 1 : 0;
                sign = 2 - minus;
            }
            else minus = Bit();
            if (value > 14)
            {
                var length = 1;
                while (Bit() == 0)
                    if (++length > 20)
                    {
                        _broken = true;
                        return 0;
                    }
                value = 14 + (1 << length - 1 | Bits(length - 1)) & 0xFFFFF;
            }
            total += value;
            var quantizer = (uint)(i == 0 ? dc : ac);
            if (matrix.Length > 0) quantizer = quantizer * matrix[place] + 16 >> 5;
            var number = (int)((uint)value * quantizer & 0xFFFFFF) >> shift;
            numbers[place] = minus == 1 ? -Math.Min(number, most) : Math.Min(number, most - 1);
        }
        var trace = (byte)(Math.Min(total, 63) | sign << 6);
        above.Fill(trace);
        left.Fill(trace);
        // Beyond the edge of the picture there is nothing.
        var (columns, rows) = (_columns >> subX, _rows >> subY);
        if (column + wide4 > columns) above[(columns - column)..].Clear();
        if (row + high4 > rows) left[(rows - row)..].Clear();
        return end;
    }

    /// <summary>The rest of a number above 2: up to four times 3 more.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int More(int set, int value, Span<byte> small, int at, int stride, int far)
    {
        // The third neighbour is the slanted one, or the second in the direction in which the numbers gather.
        set += Math.Min(small[at + 1] + small[at + stride] + small[at + far] + 1 >> 1, 6) * 4;
        for (var i = 0; i < 4; i++)
        {
            var more = Next(set, 4);
            value += more;
            if (more < 3) break;
        }
        return value;
    }

    /// <summary>How likely it is that all numbers are 0, by those of the neighbours.</summary>
    [MethodImpl(Lanes.Hot)]
    private readonly int NoneContext(int plane, int tx, Span<byte> above, Span<byte> left)
    {
        if (plane > 0)
        {
            int up = 0, side = 0;
            foreach (var level in above) up |= level;
            foreach (var level in left) side |= level;
            var (wide, high) = (Math.Max(2, T.BlockWide[_size] + 2 - _subX), Math.Max(2, T.BlockHigh[_size] + 2 - _subY));
            return 7 + (up != 0 ? 1 : 0) + (side != 0 ? 1 : 0) + (wide + high > T.TxWide[tx] + T.TxHigh[tx] ? 3 : 0);
        }
        if (T.BlockWide[_size] + 2 == T.TxWide[tx] && T.BlockHigh[_size] + 2 == T.TxHigh[tx]) return 0;
        int top = 0, first = 0;
        foreach (var level in above) top = Math.Max(top, level & 63);
        foreach (var level in left) first = Math.Max(first, level & 63);
        var (most, least) = (Math.Max(top, first), Math.Min(top, first));
        return most == 0 ? 1 : least == 0 ? most > 3 ? 3 : 2 : most <= 3 ? 4 : least <= 3 ? 5 : 6;
    }

    [MethodImpl(Lanes.Hot)]
    private static int SignContext(Span<byte> above, Span<byte> left)
    {
        // 1 is below zero, 2 is above.
        var sum = 0;
        foreach (var level in above) sum += (level >> 7) - (level >> 6 & 1);
        foreach (var level in left) sum += (level >> 7) - (level >> 6 & 1);
        return sum < 0 ? 1 : sum > 0 ? 2 : 0;
    }

    /// <summary>The kind of transform for the brightness.</summary>
    private int ReadKind(int tx)
    {
        var (small, large) = (Math.Min(T.TxWide[tx], T.TxHigh[tx]) - 2, Math.Max(T.TxWide[tx], T.TxHigh[tx]) - 2);
        if (large > T.Tx32 || !_copy && large == T.Tx32 || _header.SegmentQuantizer(_segment, _header.Quantizer) == 0) return 0;
        if (_copy)
        {
            if (_header.ReducedTx || large == T.Tx32) return Next(T.CopyTx2Set + small * 2) ? 0 : T.Identity;
            return small == 2 ? T.CopyTx12[Next(T.CopyTx12Set, 12)] : T.CopyTx16[Next(T.CopyTx16Set + small * 16, 16)];
        }
        var way = _filter switch { < 0 => _mode, 0 or 4 => 0, 1 => Vertical, 2 => Horizontal, _ => 6 };
        if (_header.ReducedTx || small == 2) return T.IntraTx5[Next(T.IntraTx5Set + (small * 13 + way) * 8, 5)];
        return T.IntraTx7[Next(T.IntraTx7Set + (small * 13 + way) * 8, 7)];
    }

    /// <summary>The kind of transform for the colours, which is not stored: it follows from the prediction, or is that of the brightness in copied blocks.</summary>
    private readonly int ColourKind(int tx, int column, int row)
    {
        var (small, large) = (Math.Min(T.TxWide[tx], T.TxHigh[tx]) - 2, Math.Max(T.TxWide[tx], T.TxHigh[tx]) - 2);
        if (_lossless || large > T.Tx32) return 0;
        if (!_copy) return large == T.Tx32 ? 0 : T.ModeTx[_modeUv];
        var kind = _room.Kinds[(Math.Max(row, _row) & 31) * 32 + (Math.Max(column, _column) & 31)];
        if (_header.ReducedTx || large == T.Tx32) return kind == T.Identity ? kind : 0;
        return small == 2 && kind >= 12 ? 0 : kind;
    }

    private readonly void RememberKind(int column, int row, int wide, int high, int kind)
    {
        for (var y = 0; y < high; y++) _room.Kinds.AsSpan(((row & 31) + y) * 32 + (column & 31), wide).Fill((byte)kind);
    }
}
