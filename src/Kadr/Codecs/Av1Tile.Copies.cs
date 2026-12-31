using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// Blocks that are copies of a part of the same picture, as in screenshots, and the choices for the last filter.
internal ref partial struct Av1Tile
{
    private const int Copied = 128;

    private void ReadVector()
    {
        Span<int> vectors = stackalloc int[8], weights = stackalloc int[8];
        var count = 0;
        NearVectors(vectors, weights, ref count);
        var guess = 0;
        for (var i = 0; i < Math.Min(count, 2) && guess == 0; i++)
        {
            var (down, across) = (vectors[i] >> 16, (int)(short)vectors[i]);
            var (borderY, borderX) = (16 + _high * 4, 16 + _wide * 4);
            down = Math.Clamp(down, -_row * 4 - borderY, (_rows - _high - _row) * 4 + borderY);
            across = Math.Clamp(across, -_column * 4 - borderX, (_columns - _wide - _column) * 4 + borderX);
            guess = down << 16 | across & 0xFFFF;
        }
        (_down, _across) = (guess >> 16, (short)guess);
        if (guess == 0)
        {
            var size = _sequence.Big ? 128 : 64;
            (_down, _across) = _row - size / 4 < _firstRow ? (0, -size - 256) : (-size, 0);
        }
        var joint = Next(T.VectorJoint, 4);
        if (joint >= 2) _down += Step(0);
        if ((joint & 1) == 1) _across += Step(1);
        if (!Allowed()) _broken = true;
    }

    private int Step(int part)
    {
        var minus = Next(T.VectorSign + part * 2);
        var size = Next(T.VectorClass + part * 16, 11);
        var value = 1 << size;
        if (size == 0) value = Next(T.VectorFirst + part * 2) ? 2 : 1;
        else
        {
            for (var i = 0; i < size; i++)
                if (Next(T.VectorBit + (part * 10 + i) * 2)) value += 1 << i;
            value++;
        }
        return minus ? -value : value;
    }

    /// <summary>Whether all that is copied is in this tile and was read long enough ago.</summary>
    private readonly bool Allowed()
    {
        if (Math.Abs(_down) >= 2048 || Math.Abs(_across) >= 2048) return false;
        var (top, left) = (_row * 4 + _down, _column * 4 + _across);
        var (bottom, right) = (top + _high * 4, left + _wide * 4);
        if (_hasUv && _wide == 1 && _subX == 1) left -= 4;
        if (_hasUv && _high == 1 && _subY == 1) top -= 4;
        if (top < _firstRow * 4 || left < _firstColumn * 4 || bottom > _endRow * 4 || right > _endColumn * 4) return false;
        var log = _sequence.Big ? 7 : 6;
        var (rowHere, columnHere, rowThere, columnThere) = (_row * 4 >> log, _column >> 4, bottom - 1 >> log, right - 1 >> 6);
        var each = (_endColumn - _firstColumn - 1 >> 4) + 1;
        if (rowThere * each + columnThere >= rowHere * each + columnHere - 4) return false;
        return rowThere <= rowHere && columnThere < columnHere - 4 + (_sequence.Big ? 6 : 5) * (rowHere - rowThere);
    }

    /// <summary>The vectors of copied blocks near this one, those that cover more of its edges first.</summary>
    private readonly void NearVectors(Span<int> vectors, Span<int> weights, ref int count)
    {
        ScanRow(-1, vectors, weights, ref count);
        ScanColumn(-1, vectors, weights, ref count);
        if (Math.Max(_wide, _high) <= 16) Look(_row - 1, _column + _wide, 4, vectors, weights, ref count);
        var nearest = count;
        Look(_row - 1, _column - 1, 4, vectors, weights, ref count);
        ScanRow(-3, vectors, weights, ref count);
        ScanColumn(-3, vectors, weights, ref count);
        if (_high > 1) ScanRow(-5, vectors, weights, ref count);
        if (_wide > 1) ScanColumn(-5, vectors, weights, ref count);
        Sort(vectors[..nearest], weights[..nearest]);
        Sort(vectors[nearest..count], weights[nearest..count]);

        static void Sort(Span<int> vectors, Span<int> weights)
        {
            for (var i = 1; i < weights.Length; i++)
                for (var j = i; j > 0 && weights[j - 1] < weights[j]; j--)
                    (vectors[j - 1], vectors[j], weights[j - 1], weights[j]) = (vectors[j], vectors[j - 1], weights[j], weights[j - 1]);
        }
    }

    private readonly bool Inside(int row, int column) => column >= _firstColumn && column < _endColumn && row >= _firstRow && row < _endRow;

    private readonly void ScanRow(int away, Span<int> vectors, Span<int> weights, ref int count)
    {
        var least = _wide >= 16 ? 4 : 1;
        var from = 0;
        if (away < -1) (away, from, least) = (away + (_row & 1), 1 - (_column & 1), Math.Max(least, 2));
        for (var i = 0; i < Math.Min(Math.Min(_wide, _columns - _column), 16);)
        {
            var (row, column) = (_row + away, _column + from + i);
            if (!Inside(row, column)) break;
            var length = Math.Max(least, Math.Min(_wide, 1 << T.BlockWide[_frame.Blocks[row * _columns + column] & 31]));
            Look(row, column, length * 2, vectors, weights, ref count);
            i += length;
        }
    }

    private readonly void ScanColumn(int away, Span<int> vectors, Span<int> weights, ref int count)
    {
        var least = _high >= 16 ? 4 : 1;
        var from = 0;
        if (away < -1) (away, from, least) = (away + (_column & 1), 1 - (_row & 1), Math.Max(least, 2));
        for (var i = 0; i < Math.Min(Math.Min(_high, _rows - _row), 16);)
        {
            var (row, column) = (_row + from + i, _column + away);
            if (!Inside(row, column)) break;
            var length = Math.Max(least, Math.Min(_high, 1 << T.BlockHigh[_frame.Blocks[row * _columns + column] & 31]));
            Look(row, column, length * 2, vectors, weights, ref count);
            i += length;
        }
    }

    private readonly void Look(int row, int column, int weight, Span<int> vectors, Span<int> weights, ref int count)
    {
        if (!Inside(row, column) || _frame.Blocks[row * _columns + column] < Copied) return;
        var vector = _frame.Vectors[row * _columns + column];
        for (var i = 0; i < count; i++)
            if (vectors[i] == vector)
            {
                weights[i] += weight;
                return;
            }
        if (count == vectors.Length) return;
        (vectors[count], weights[count]) = (vector, weight);
        count++;
    }

    /// <summary>Copies the pixels of the block. Colours between two pixels are their average.</summary>
    private readonly void Copy()
    {
        CopyPart(0, _column * 4, _row * 4, _wide * 4, _high * 4, _across, _down);
        if (!_hasUv) return;
        // Small blocks have one colour block together, and each part of it goes with its own vector, when all of them are copies.
        var (small, flat) = (_wide == 1 && _subX == 1, _high == 1 && _subY == 1);
        var (wide, high) = (_wide * 4 >> _subX, _high * 4 >> _subY);
        var (firstRow, firstColumn) = (flat ? _row - 1 : _row, small ? _column - 1 : _column);
        var all = true;
        for (var row = firstRow; row <= _row; row++)
            for (var column = firstColumn; column <= _column; column++) all &= _frame.Blocks[row * _columns + column] >= Copied;
        for (var plane = 1; plane < 3; plane++)
        {
            var (x, y) = ((_column >> _subX) * 4, (_row >> _subY) * 4);
            if (!all)
            {
                CopyPart(plane, x, y, small ? 4 : wide, flat ? 4 : high, _across, _down);
                continue;
            }
            for (var row = firstRow; row <= _row; row++)
                for (var column = firstColumn; column <= _column; column++)
                {
                    var vector = _frame.Vectors[row * _columns + column];
                    CopyPart(plane, x + (column - firstColumn) * wide, y + (row - firstRow) * high, wide, high, (short)vector, vector >> 16);
                }
        }
    }

    [MethodImpl(Lanes.Hot)]
    private readonly void CopyPart(int plane, int x, int y, int wide, int high, int across, int down)
    {
        var (subX, subY) = plane == 0 ? (0, 0) : (_subX, _subY);
        var stride = _frame.Strides[plane];
        var pixels = _frame.Planes[plane].AsSpan();
        var (lastX, lastY) = ((_columns * 4 >> subX) - 1, (_rows * 4 >> subY) - 1);
        var (fromX, fromY, halfX, halfY) = (x + (across >> subX), y + (down >> subY), across & subX, down & subY);
        // Nothing is seen of what is beyond the picture.
        (wide, high) = (Math.Min(wide, lastX + 1 - x), Math.Min(high, lastY + 1 - y));
        for (var i = 0; i < high; i++)
        {
            var top = Math.Clamp(fromY + i, 0, lastY) * stride;
            var bottom = Math.Clamp(fromY + i + halfY, 0, lastY) * stride;
            var to = pixels.Slice((y + i) * stride + x, wide);
            if ((halfX | halfY) == 0 && fromX >= 0 && fromX + wide <= lastX + 1)
            {
                pixels.Slice(top + fromX, wide).CopyTo(to);
                continue;
            }
            for (var j = 0; j < to.Length; j++)
            {
                var (left, right) = (Math.Clamp(fromX + j, 0, lastX), Math.Clamp(fromX + j + halfX, 0, lastX));
                to[j] = (ushort)(pixels[top + left] + pixels[top + right] + pixels[bottom + left] + pixels[bottom + right] + 2 >> 2);
            }
        }
    }

    /// <summary>The transforms of a copied block: each can be divided twice.</summary>
    private void ReadTree()
    {
        var tx = T.LargestTx[_size];
        var (wide, high) = (1 << T.TxWide[tx] - 2, 1 << T.TxHigh[tx] - 2);
        for (var row = 0; row < _high; row += high)
            for (var column = 0; column < _wide; column += wide) ReadTree(_row + row, _column + column, tx, 0);
    }

    private void ReadTree(int row, int column, int tx, int depth)
    {
        if (row >= _rows || column >= _columns) return;
        var (wide, high) = (1 << T.TxWide[tx] - 2, 1 << T.TxHigh[tx] - 2);
        var side = row & 31;
        if (tx != T.Tx4 && depth < 2)
        {
            var above = row > _row ? _above.Tx[column] : !_hasAbove ? 6 : _above.Skipped[column] && _above.Copied[column] ? _above.Size[column] + 2 : _above.Tx[column];
            var left = column > _column ? _left.Tx[side] : !_hasLeft ? 6 : _left.Skipped[side] && _left.Copied[side] ? _left.Size[side] + 2 : _left.Tx[side];
            var largest = Math.Min(4, (int)Math.Max(T.BlockWide[_size], T.BlockHigh[_size]));
            var context = (Math.Max(T.TxWide[tx], T.TxHigh[tx]) - 2 != largest ? 3 : 0) + (4 - largest) * 6 + (above < T.TxWide[tx] ? 1 : 0) + (left < T.TxHigh[tx] ? 1 : 0);
            if (Next(T.TxSplit + context * 2))
            {
                tx = T.SmallerTx[tx];
                var (stepX, stepY) = (1 << T.TxWide[tx] - 2, 1 << T.TxHigh[tx] - 2);
                for (var y = 0; y < high; y += stepY)
                    for (var x = 0; x < wide; x += stepX) ReadTree(row + y, column + x, (byte)tx, depth + 1);
                return;
            }
        }
        _above.Tx.AsSpan(column, wide).Fill(T.TxWide[tx]);
        _left.Tx.AsSpan(side, high).Fill(T.TxHigh[tx]);
        for (var y = 0; y < high; y++) _room.Sizes.AsSpan((side + y) * 32 + (column & 31), wide).Fill((byte)tx);
    }

    private void Tree(int column, int row, int wide, int high)
    {
        if (column >= _columns || row >= _rows) return;
        var tx = _room.Sizes[(row & 31) * 32 + (column & 31)];
        if (wide <= 1 << T.TxWide[tx] - 2 && high <= 1 << T.TxHigh[tx] - 2)
        {
            tx = 0;
            while (1 << T.TxWide[tx] - 2 != wide || 1 << T.TxHigh[tx] - 2 != high) tx++;
            Transform(0, column, row, tx);
            return;
        }
        var (stepX, stepY) = (wide >= high ? wide / 2 : wide, high >= wide ? high / 2 : high);
        for (var y = 0; y < high; y += stepY)
            for (var x = 0; x < wide; x += stepX) Tree(column + x, row + y, stepX, stepY);
    }

    /// <summary>What the last filter does in the units that start in this superblock.</summary>
    private void Restoration(int row, int column, int size)
    {
        if (_header.IntraCopy) return;
        for (var plane = 0; plane < _planes; plane++)
        {
            if (_header.RestorationType[plane] == 0) continue;
            var (stepX, stepY) = plane == 0 ? (4, 4) : (4 >> _subX, 4 >> _subY);
            long unit = _header.RestorationSize[plane], wide = _header.SuperRes ? unit * 8 : unit;
            if (_header.SuperRes) stepX *= _header.Denominator;
            var (top, bottom) = ((row * stepY + unit - 1) / unit, Math.Min(_frame.UnitRows[plane], ((row + size) * stepY + unit - 1) / unit));
            var (left, right) = ((column * stepX + wide - 1) / wide, Math.Min(_frame.UnitColumns[plane], ((long)(column + size) * stepX + wide - 1) / wide));
            for (var y = top; y < bottom; y++)
                for (var x = left; x < right; x++) _frame.Units[plane][y * _frame.UnitColumns[plane] + x] = Unit(plane);
        }
    }

    private Av1Unit Unit(int plane)
    {
        var type = _header.RestorationType[plane] switch
        {
            1 => Next(T.Wiener) ? 1 : 0,
            2 => Next(T.SelfGuide) ? 2 : 0,
            _ => Next(T.Restoration, 3),
        };
        if (type == 1)
        {
            ref var last = ref _room.LastUnits[plane];
            last.Type = 1;
            last.A0 = plane > 0 ? (short)0 : Near(-5, 10, 1, last.A0);
            last.A1 = Near(-23, 8, 2, last.A1);
            last.A2 = Near(-17, 46, 3, last.A2);
            last.B0 = plane > 0 ? (short)0 : Near(-5, 10, 1, last.B0);
            last.B1 = Near(-23, 8, 2, last.B1);
            last.B2 = Near(-17, 46, 3, last.B2);
            return last;
        }
        if (type == 0) return default;
        var set = Bits(4);
        var (first, second) = _room.LastGuided[plane];
        first = T.SelfGuided[set * 4] > 0 ? Near(-96, 31, 4, first) : 0;
        second = T.SelfGuided[set * 4 + 2] > 0 ? Near(-32, 95, 4, second) : Math.Clamp(128 - first, -32, 95);
        _room.LastGuided[plane] = (first, second);
        return new Av1Unit { Type = 2, Set = (byte)set, A0 = (short)first, A1 = (short)second };
    }

    /// <summary>A number from <paramref name="low"/> to <paramref name="high"/> that takes the fewer bits the nearer it is to the last one.</summary>
    private short Near(int low, int high, int bits, int last)
    {
        var (count, from, value, width) = (high - low + 1, 0, -1, bits);
        for (var i = 0; value < 0; i++)
        {
            width = i > 0 ? bits + i - 1 : bits;
            if (count <= from + (3 << width)) value = from + Among(count - from);
            else if (Bit() == 0) value = from + Bits(width);
            else from += 1 << width;
        }
        last -= low;
        return (short)(low + (last * 2 <= count ? Around(last, value) : count - 1 - Around(count - 1 - last, value)));

        static int Around(int middle, int value) => value > 2 * middle ? value : (value & 1) == 1 ? middle - (value + 1 >> 1) : middle + (value >> 1);
    }
}
