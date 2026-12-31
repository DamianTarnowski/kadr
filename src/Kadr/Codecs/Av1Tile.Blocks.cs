using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// How the picture is divided into blocks, and what is stored for each of them before its numbers.
internal ref partial struct Av1Tile
{
    private const int Vertical = 1, Horizontal = 2, Steep = 8, Smooth = 9, SmoothHorizontal = 11, Paeth = 12, FromLight = 13;

    private void Divide(int row, int column, int log)
    {
        if (row >= _rows || column >= _columns || _broken) return;
        if (log == 0)
        {
            Block(row, column, 0);
            return;
        }
        var half = 1 << log - 1;
        var (down, across) = (row + half < _rows, column + half < _columns);
        var context = (_left.Size[row & 31] < log ? 2 : 0) + (_above.Size[column] < log ? 1 : 0);
        var (set, values) = log switch
        {
            1 => (T.Partition8 + context * 4, 4),
            5 => (T.Partition16 + 3 * 64 + context * 8, 8),
            _ => (T.Partition16 + (log - 2) * 64 + context * 16, 10),
        };
        var way = 3;
        if (down && across) way = Next(set, values);
        else if (across) way = Either(set, log, 0b10_1101_1100) ? 3 : 1;
        else if (down) way = Either(set, log, 0b01_0111_1010) ? 3 : 2;
        if (_broken) return;
        int size = T.Parts[way * 5 + log - 1], quarter = half >> 1, square = T.Parts[3 * 5 + log - 1];
        // With colours of half the width only, there is no colour block for a part that is taller than wide.
        if (size == 255 || _subX > _subY && T.BlockHigh[size] > T.BlockWide[size])
        {
            _broken = true;
            return;
        }
        switch (way)
        {
            case 0:
                Block(row, column, size);
                break;
            case 1:
                Block(row, column, size);
                if (down) Block(row + half, column, size);
                break;
            case 2:
                Block(row, column, size);
                if (across) Block(row, column + half, size);
                break;
            case 3:
                Divide(row, column, log - 1);
                Divide(row, column + half, log - 1);
                Divide(row + half, column, log - 1);
                Divide(row + half, column + half, log - 1);
                break;
            case 4:
                Block(row, column, square);
                Block(row, column + half, square);
                Block(row + half, column, size);
                break;
            case 5:
                Block(row, column, size);
                Block(row + half, column, square);
                Block(row + half, column + half, square);
                break;
            case 6:
                Block(row, column, square);
                Block(row + half, column, square);
                Block(row, column + half, size);
                break;
            case 7:
                Block(row, column, size);
                Block(row, column + half, square);
                Block(row + half, column + half, square);
                break;
            default:
                for (var i = 0; i < 4; i++)
                {
                    var (y, x) = way == 8 ? (row + i * quarter, column) : (row, column + i * quarter);
                    if (y < _rows && x < _columns) Block(y, x, size);
                }
                break;
        }
    }

    /// <summary>
    /// At the edge of the picture only two ways are left. The chance of the second is that of all <paramref name="ways"/> together that divide the block in
    /// the direction in which it has to be divided there, a bit for each.
    /// </summary>
    private bool Either(int set, int log, int ways)
    {
        var chance = 0;
        for (var way = 1; way < (log == 5 ? 8 : 10); way++)
            if ((ways >> way & 1) != 0) chance += _odds[set + way - 1] - (way == 7 && log == 5 ? 0 : _odds[set + way]);
        var to = ((_range >> 8) * (uint)(chance >> 6) >> 1) + 4;
        var second = (uint)(_window >> 48) < to;
        if (second) Take(to, 0);
        else Take(_range, to);
        return second;
    }

    private void Block(int row, int column, int size)
    {
        if (_broken) return;
        (_row, _column, _size, _wide, _high) = (row, column, size, 1 << T.BlockWide[size], 1 << T.BlockHigh[size]);
        _hasUv = _planes > 1 && !(_high == 1 && _subY == 1 && (row & 1) == 0) && !(_wide == 1 && _subX == 1 && (column & 1) == 0);
        (_hasAbove, _hasLeft) = (row > _firstRow, column > _firstColumn);
        _hasAboveUv = _hasUv && (_subY == 1 && _high == 1 ? row - 2 >= _firstRow : _hasAbove);
        _hasLeftUv = _hasUv && (_subX == 1 && _wide == 1 ? column - 2 >= _firstColumn : _hasLeft);

        ReadModes();
        if (_broken) return;
        if (_colours > 0) ReadMap(0, _colours);
        if (_coloursUv > 0) ReadMap(1, _coloursUv);
        if (_copy && !_skip && !_lossless && _header.SelectTx && size != 0) ReadTree();
        else
        {
            _tx = LargestTx(!_copy);
            _above.Tx.AsSpan(column, _wide).Fill(T.TxWide[_tx]);
            _left.Tx.AsSpan(row & 31, _high).Fill(T.TxHigh[_tx]);
            if (_copy) _room.Sizes.AsSpan().Fill((byte)_tx);
        }
        _smoothNear = _hasAbove && _above.Mode[column] is >= Smooth and <= SmoothHorizontal || _hasLeft && _left.Mode[row & 31] is >= Smooth and <= SmoothHorizontal;
        _smoothNearUv = _hasAboveUv && _above.SmoothUv[column | _subX] || _hasLeftUv && _left.SmoothUv[row & 31 | _subY];
        Remember();
        if (_skip) ForgetLevels();
        SetQuantizers();
        if (_copy) Copy();
        Residual();
    }

    /// <summary>Leaves what the blocks to the right and below have to know, and what the filters do.</summary>
    [MethodImpl(Lanes.Hot)]
    private readonly void Remember()
    {
        var (column, row) = (_column, _row & 31);
        _above.Size.AsSpan(column, _wide).Fill(T.BlockWide[_size]);
        _left.Size.AsSpan(row, _high).Fill(T.BlockHigh[_size]);
        _above.Skipped.AsSpan(column, _wide).Fill(_skip);
        _left.Skipped.AsSpan(row, _high).Fill(_skip);
        _above.Mode.AsSpan(column, _wide).Fill((byte)_mode);
        _left.Mode.AsSpan(row, _high).Fill((byte)_mode);
        if (_hasUv)
        {
            var smooth = _modeUv is >= Smooth and <= SmoothHorizontal;
            _above.SmoothUv.AsSpan(column, _wide).Fill(smooth);
            _left.SmoothUv.AsSpan(row, _high).Fill(smooth);
        }
        if (_header.Screen)
        {
            _above.Palettes[0].AsSpan(column, _wide).Fill((byte)_colours);
            _left.Palettes[0].AsSpan(row, _high).Fill((byte)_colours);
            _above.Palettes[1].AsSpan(column, _wide).Fill((byte)_coloursUv);
            _left.Palettes[1].AsSpan(row, _high).Fill((byte)_coloursUv);
            for (var plane = 0; plane < 2; plane++)
            {
                if ((plane == 0 ? _colours : _coloursUv) == 0) continue;
                var palette = _room.Palette.AsSpan(plane * 8, 8);
                for (var i = 0; i < _wide; i++) palette.CopyTo(_above.Colours[plane].AsSpan((column + i) * 8));
                for (var i = 0; i < _high; i++) palette.CopyTo(_left.Colours[plane].AsSpan((row + i) * 8));
            }
        }
        var (wide, high) = (Math.Min(_wide, _columns - column), Math.Min(_high, _rows - _row));
        if (_header.IntraCopy)
        {
            _above.Copied.AsSpan(column, _wide).Fill(_copy);
            _left.Copied.AsSpan(row, _high).Fill(_copy);
            for (var y = 0; y < high; y++)
            {
                _frame.Blocks.AsSpan((_row + y) * _columns + column, wide).Fill((byte)(_size | (_copy ? Copied : 0)));
                _frame.Vectors.AsSpan((_row + y) * _columns + column, wide).Fill(_down << 16 | _across & 0xFFFF);
            }
        }
        if (!_skip)
            for (var y = _row >> 1; y <= _row + high - 1 >> 1; y++) _frame.Changed.AsSpan(y * (_columns >> 1) + (column >> 1), (column + wide - 1 >> 1) - (column >> 1) + 1).Fill(true);
        if (_frame.Edges.Length > 0)
        {
            var strengths = EdgeStrengths();
            for (var y = 0; y < high; y++) _frame.Edges.AsSpan((_row + y) * _columns + column, wide).Fill(strengths);
        }
    }

    /// <summary>How strongly the edges of this block are smoothed, for each of the four filters.</summary>
    private readonly uint EdgeStrengths()
    {
        var all = 0u;
        for (var i = 0; i < 4; i++)
        {
            var level = _header.LoopLevels[i];
            if (_header.DeltaLf) level = Math.Clamp(level + _room.EdgeDeltas[_header.DeltaLfMulti ? i : 0], 0, 63);
            var feature = _segment * 8 + 1 + i;
            if (_header.Segments && _header.FeatureOn[feature]) level = Math.Clamp(level + _header.Feature[feature], 0, 63);
            if (_header.LoopDeltas) level = Math.Clamp(level + (_header.IntraDelta << (level >> 5)), 0, 63);
            all |= (uint)level << i * 8;
        }
        return all;
    }

    private void SetQuantizers()
    {
        var quantizer = _header.SegmentQuantizer(_segment, _quantizer);
        if (quantizer == _lastQuantizer) return;
        _lastQuantizer = quantizer;
        var from = (_depth - 8 >> 1) * 256;
        _dcY = T.Dc[from + Math.Clamp(quantizer + _header.YDc, 0, 255)];
        _acY = T.Ac[from + quantizer];
        _dcU = T.Dc[from + Math.Clamp(quantizer + _header.UDc, 0, 255)];
        _acU = T.Ac[from + Math.Clamp(quantizer + _header.UAc, 0, 255)];
        _dcV = T.Dc[from + Math.Clamp(quantizer + _header.VDc, 0, 255)];
        _acV = T.Ac[from + Math.Clamp(quantizer + _header.VAc, 0, 255)];
    }

    private void ReadModes()
    {
        var side = _row & 31;
        _skip = false;
        if (_header.SegmentFirst) ReadSegment();
        if (_header.SegmentFirst && _header.FeatureOn[_segment * 8 + 6]) _skip = true;
        else _skip = Next(T.Skip + ((_above.Skipped[_column] ? 1 : 0) + (_left.Skipped[side] ? 1 : 0)) * 2);
        if (!_header.SegmentFirst) ReadSegment();
        _lossless = _header.Lossless[_segment];
        ReadCdef();
        ReadDeltas();
        (_colours, _coloursUv, _filter, _angle, _angleUv, _mode, _modeUv) = (0, 0, -1, 0, 0, 0, 0);
        _copy = _header.IntraCopy && Next(T.IntraCopy);
        if (_copy)
        {
            ReadVector();
            return;
        }

        _mode = Next(T.YMode + (T.ModeContext[_above.Mode[_column]] * 5 + T.ModeContext[_left.Mode[side]]) * 16, 13);
        if (_size >= T.Block8 && _mode is >= Vertical and <= Steep) _angle = Next(T.Angle + (_mode - 1) * 8, 7) - 3;
        if (_hasUv)
        {
            var small = _lossless ? _wide >> _subX <= 1 && _high >> _subY <= 1 : _wide <= 8 && _high <= 8;
            _modeUv = small ? Next(T.UvModeCfl + _mode * 16, 14) : Next(T.UvMode + _mode * 16, 13);
            if (_modeUv == FromLight)
            {
                var signs = Next(T.CflSign, 8) + 1;
                var (u, v) = (signs / 3, signs % 3);
                _lightU = u == 0 ? 0 : (Next(T.CflAlpha + ((u - 1) * 3 + v) * 16, 16) + 1) * (u == 1 ? -1 : 1);
                _lightV = v == 0 ? 0 : (Next(T.CflAlpha + ((v - 1) * 3 + u) * 16, 16) + 1) * (v == 1 ? -1 : 1);
            }
            else if (_size >= T.Block8 && _modeUv is >= Vertical and <= Steep) _angleUv = Next(T.Angle + (_modeUv - 1) * 8, 7) - 3;
        }
        if (_header.Screen && _size >= T.Block8 && _wide <= 16 && _high <= 16) ReadPalettes();
        if (_sequence.FilterIntra && _mode == 0 && _colours == 0 && _wide <= 8 && _high <= 8 && Next(T.Filter + _size * 2)) _filter = Next(T.FilterMode, 5);
    }

    private void ReadSegment()
    {
        _segment = 0;
        if (!_header.Segments) return;
        var at = _row * _columns + _column;
        var (corner, above, left) = (-1, _hasAbove ? _frame.Segments[at - _columns] : -1, _hasLeft ? _frame.Segments[at - 1] : -1);
        if (_hasAbove && _hasLeft) corner = _frame.Segments[at - _columns - 1];
        var near = above < 0 ? Math.Max(left, 0) : left < 0 || corner == above ? above : left;
        _segment = near;
        if (!_skip)
        {
            var context = corner < 0 ? 0 : corner == above && corner == left ? 2 : corner == above || corner == left || above == left ? 1 : 0;
            _segment = Nearby(Next(T.Segment + context * 8, 8), near, _header.LastSegment + 1);
            if (_segment < 0 || _segment > _header.LastSegment)
            {
                _broken = true;
                _segment = 0;
            }
        }
        for (var y = _row; y < Math.Min(_row + _high, _rows); y++) _frame.Segments.AsSpan(y * _columns + _column, Math.Min(_wide, _columns - _column)).Fill((byte)_segment);

        // Small numbers stand for segments close to the expected one, by turns above and below it.
        static int Nearby(int number, int near, int count)
        {
            if (near == 0) return number;
            if (near >= count - 1) return count - number - 1;
            var both = 2 * near < count ? 2 * near : 2 * (count - near - 1);
            if (number <= both) return (number & 1) == 1 ? near + (number + 1 >> 1) : near - (number >> 1);
            return 2 * near < count ? number : count - number - 1;
        }
    }

    private readonly bool WholeSkipped => _skip && _size == (_sequence.Big ? T.Block128 : T.Block64);

    private void ReadCdef()
    {
        if (_skip || _header.CodedLossless || !_sequence.Cdef || _header.IntraCopy) return;
        var across = _columns + 15 >> 4;
        var at = (_row >> 4) * across + (_column >> 4);
        if (_frame.Cdef[at] != -1) return;
        var value = (sbyte)Bits(_header.CdefBits);
        for (var y = 0; y < _high + 15 >> 4; y++)
            for (var x = 0; x < _wide + 15 >> 4; x++)
                if ((_row >> 4) + y < _rows + 15 >> 4 && (_column >> 4) + x < across) _frame.Cdef[at + y * across + x] = value;
    }

    private void ReadDeltas()
    {
        if (!_readDeltas || WholeSkipped)
        {
            _readDeltas = false;
            return;
        }
        _readDeltas = false;
        var delta = Delta(T.DeltaQ);
        if (delta != 0) _quantizer = Math.Clamp(_quantizer + (delta << _header.DeltaQScale), 1, 255);
        if (!_header.DeltaLf) return;
        var count = !_header.DeltaLfMulti ? 1 : _planes > 1 ? 4 : 2;
        for (var i = 0; i < count; i++)
        {
            delta = Delta(T.DeltaLf + (_header.DeltaLfMulti ? 4 + i * 4 : 0));
            if (delta != 0) _room.EdgeDeltas[i] = Math.Clamp(_room.EdgeDeltas[i] + (delta << _header.DeltaLfScale), -63, 63);
        }
    }

    private int Delta(int set)
    {
        var value = Next(set, 4);
        if (value == 3)
        {
            var bits = Bits(3) + 1;
            value = Bits(bits) + (1 << bits) + 1;
        }
        return value != 0 && Bit() == 1 ? -value : value;
    }

    /// <summary>The largest transform for the block, or what it was divided into, up to twice.</summary>
    private int LargestTx(bool choose)
    {
        if (_lossless) return T.Tx4;
        int tx = T.LargestTx[_size], depth = T.TxDepth[_size];
        if (!choose || depth == 0 || !_header.SelectTx) return tx;
        int above = _above.Copied[_column] ? _above.Size[_column] + 2 : _above.Tx[_column], side = _row & 31;
        int left = _left.Copied[side] ? _left.Size[side] + 2 : _left.Tx[side];
        var context = (_hasAbove && above >= T.TxWide[tx] ? 1 : 0) + (_hasLeft && left >= T.TxHigh[tx] ? 1 : 0);
        var steps = depth == 1 ? Next(T.TxSize8 + context * 2) ? 1 : 0 : Next(T.TxSize16 + (Math.Min(depth, 4) - 2) * 12 + context * 4, 3);
        for (; steps > 0; steps--) tx = T.SmallerTx[tx];
        return tx;
    }

    private void ReadPalettes()
    {
        var sum = T.BlockWide[_size] + T.BlockHigh[_size] - 2;
        if (_mode == 0)
        {
            var near = (_above.Palettes[0][_column] > 0 ? 1 : 0) + (_left.Palettes[0][_row & 31] > 0 ? 1 : 0);
            if (Next(T.PaletteY + (sum * 3 + near) * 2))
            {
                _colours = Next(T.PaletteYSize + sum * 8, 7) + 2;
                ReadPalette(0, _colours);
            }
        }
        if (!_hasUv || _modeUv != 0 || !Next(T.PaletteUv + (_colours > 0 ? 2 : 0))) return;
        _coloursUv = Next(T.PaletteUvSize + sum * 8, 7) + 2;
        ReadPalette(1, _coloursUv);
        var last = _room.Palette.AsSpan(16, _coloursUv);
        if (Bit() == 0)
        {
            foreach (ref var colour in last) colour = (ushort)Bits(_depth);
            return;
        }
        var bits = _depth - 4 + Bits(2);
        last[0] = (ushort)Bits(_depth);
        for (var i = 1; i < last.Length; i++)
        {
            var step = Bits(bits);
            if (step != 0 && Bit() == 1) step = -step;
            last[i] = (ushort)(last[i - 1] + step & (1 << _depth) - 1);
        }
    }

    /// <summary>Some colours are taken over from the palettes above and to the left; the others are stored in order, each as the distance from the one before.</summary>
    private void ReadPalette(int plane, int count)
    {
        var palette = _room.Palette.AsSpan(plane * 8, 8);
        var known = NearPalettes(plane);
        var at = 0;
        for (var i = 0; i < known && at < count; i++)
            if (Bit() == 1) palette[at++] = _room.Cache[i];
        if (at < count)
        {
            var most = (1 << _depth) - 1;
            palette[at++] = (ushort)Bits(_depth);
            var bits = at < count ? _depth - 3 + Bits(2) : 0;
            for (; at < count; at++)
            {
                var colour = Math.Min(palette[at - 1] + Bits(bits) + (plane == 0 ? 1 : 0), most);
                palette[at] = (ushort)colour;
                var left = most + 1 - colour - (plane == 0 ? 1 : 0);
                bits = Math.Min(bits, left <= 1 ? 0 : 32 - int.LeadingZeroCount(left - 1));
            }
        }
        palette[..count].Sort();
    }

    /// <summary>The colours of the palettes above and to the left, in order and each once.</summary>
    private readonly int NearPalettes(int plane)
    {
        var (side, count) = (_row & 31, 0);
        var above = _above.Colours[plane].AsSpan(_column * 8, (_row & 15) != 0 ? _above.Palettes[plane][_column] : 0);
        var left = _left.Colours[plane].AsSpan(side * 8, _hasLeft ? _left.Palettes[plane][side] : 0);
        while (above.Length + left.Length > 0)
        {
            ushort colour;
            if (above.Length == 0 || left.Length > 0 && left[0] < above[0])
            {
                colour = left[0];
                left = left[1..];
            }
            else
            {
                colour = above[0];
                above = above[1..];
            }
            if (count == 0 || _room.Cache[count - 1] != colour) _room.Cache[count++] = colour;
        }
        return count;
    }

    /// <summary>Which colour each pixel has. They come along slanted lines, and those before tell which colours are likely.</summary>
    [MethodImpl(Lanes.Hot)]
    private void ReadMap(int plane, int colours)
    {
        var map = _room.Map.AsSpan(plane * 64 * 64, 64 * 64);
        var (wide, high) = (_wide * 4, _high * 4);
        var (seenWide, seenHigh) = (Math.Min(wide, (_columns - _column) * 4), Math.Min(high, (_rows - _row) * 4));
        if (plane == 1)
        {
            (wide, high, seenWide, seenHigh) = (wide >> _subX, high >> _subY, seenWide >> _subX, seenHigh >> _subY);
            if (wide < 4) (wide, seenWide) = (wide + 2, seenWide + 2);
            if (high < 4) (high, seenHigh) = (high + 2, seenHigh + 2);
        }
        var sets = T.PaletteColours[plane * 7 + colours - 2];
        var places = T.Places(colours);
        map[0] = (byte)Among(colours);
        for (var line = 1; line < seenHigh + seenWide - 1; line++)
        {
            for (var x = Math.Min(line, seenWide - 1); x >= Math.Max(0, line - seenHigh + 1); x--)
            {
                var y = line - x;
                var at = y * 64 + x;
                // The colours of the neighbours, the most likely first, then all others in order.
                int first, second = -1, third = -1, context;
                if (x == 0 || y == 0) (first, context) = (x == 0 ? map[at - 64] : map[at - 1], 0);
                else
                {
                    int left = map[at - 1], above = map[at - 64], corner = map[at - 65];
                    if (left == above) (first, second, context) = left == corner ? (left, -1, 4) : (left, corner, 3);
                    else if (left == corner) (first, second, context) = (left, above, 2);
                    else if (above == corner) (first, second, context) = (above, left, 2);
                    else (first, second, third, context) = (Math.Min(left, above), Math.Max(left, above), corner, 1);
                }
                var number = Next(sets + context * places, colours);
                map[at] = (byte)(number == 0 ? first : number == 1 && second >= 0 ? second : number == 2 && third >= 0 ? third : Other(number));

                int Other(int number)
                {
                    number -= third >= 0 ? 3 : second >= 0 ? 2 : 1;
                    for (var colour = 0; ; colour++)
                        if (colour != first && colour != second && colour != third && number-- == 0) return colour;
                }
            }
        }
        for (var y = 0; y < seenHigh; y++) map.Slice(y * 64 + seenWide, wide - seenWide).Fill(map[y * 64 + seenWide - 1]);
        for (var y = seenHigh; y < high; y++) map.Slice((seenHigh - 1) * 64, wide).CopyTo(map[(y * 64)..]);
    }

    /// <summary>One of <paramref name="count"/> values, where the first few take a bit less.</summary>
    private int Among(int count)
    {
        var width = 32 - int.LeadingZeroCount(count);
        var few = (1 << width) - count;
        var value = Bits(width - 1);
        return value < few ? value : (value << 1) - few + Bit();
    }
}
