using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// How the picture is divided, and how each block is guessed.
internal sealed partial class Av1Writer
{
    /// <summary>One block as it will be written.</summary>
    private sealed class Block(int pixels)
    {
        public int Size, Segment, Mode, ModeUv, Angle, AngleUv, Filter = -1, LightU, LightV, Tx;
        public bool Skip, HasUv;

        /// <summary>For each transform of the brightness, and at 16 and 17 for those of the colours: its kind, how many numbers it has, and what it leaves for others.</summary>
        public readonly byte[] Kinds = new byte[18], Traces = new byte[18];
        public readonly short[] Ends = new short[18];

        /// <summary>The numbers and the finished pixels: first the brightness, then each colour.</summary>
        public readonly short[] Levels = new short[pixels + 2 * Math.Max(pixels / 4, 16)];
        public readonly ushort[] Pixels = new ushort[pixels + 2 * Math.Max(pixels / 4, 16)];
    }

    /// <summary>A square of the picture and the best way to divide it.</summary>
    private sealed class Node
    {
        public readonly int Log;
        public int Way;
        public readonly Node[] Parts;
        public readonly Kept Around = new();
        /// <summary>How well each mode looked for the whole. Halves only look at those that were not much worse than the best.</summary>
        public readonly float[] Looks = new float[13];
        private readonly Block?[] _blocks = new Block?[9];

        public Node(int log)
        {
            Log = log;
            Parts = log < 2 ? [] : [new(log - 1), new(log - 1), new(log - 1), new(log - 1)];
        }

        /// <summary>The whole is number 0, halves above each other 1 and 2, side by side 3 and 4, and the quarters of 8 pixels 5 to 8.</summary>
        public Block Block(int number) => _blocks[number] ??= new(16 << 2 * Log >> (number == 0 ? 0 : number < 5 ? 1 : 2));
    }

    /// <summary>What blocks leave for those after them along the edges of a square, to come back to it before another try.</summary>
    private sealed class Kept
    {
        private readonly byte[] _above = new byte[8 * Side], _left = new byte[8 * Side];

        [MethodImpl(Lanes.Hot)]
        public void Keep(Av1Writer writer, int row, int column, int wide, int high)
        {
            Copy(writer._above, column, wide, _above, true);
            Copy(writer._left, row & 31, high, _left, true);
        }

        [MethodImpl(Lanes.Hot)]
        public void Return(Av1Writer writer, int row, int column, int wide, int high)
        {
            Copy(writer._above, column, wide, _above, false);
            Copy(writer._left, row & 31, high, _left, false);
        }

        private static void Copy(Av1Rows rows, int at, int length, byte[] to, bool keep)
        {
            One(rows.Size.AsSpan(at, length), to.AsSpan(0, length), keep);
            One(rows.Tx.AsSpan(at, length), to.AsSpan(Side, length), keep);
            One(rows.Mode.AsSpan(at, length), to.AsSpan(2 * Side, length), keep);
            One(System.Runtime.InteropServices.MemoryMarshal.AsBytes(rows.SmoothUv.AsSpan(at, length)), to.AsSpan(3 * Side, length), keep);
            One(System.Runtime.InteropServices.MemoryMarshal.AsBytes(rows.Skipped.AsSpan(at, length)), to.AsSpan(4 * Side, length), keep);
            One(rows.Levels[0].AsSpan(at, length), to.AsSpan(5 * Side, length), keep);
            One(rows.Levels[1].AsSpan(at >> 1, length + 1 >> 1), to.AsSpan(6 * Side, length + 1 >> 1), keep);
            One(rows.Levels[2].AsSpan(at >> 1, length + 1 >> 1), to.AsSpan(7 * Side, length + 1 >> 1), keep);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void One(Span<byte> own, Span<byte> kept, bool keep)
        {
            if (keep) own.CopyTo(kept);
            else kept.CopyTo(own);
        }
    }

    private readonly Node _root = new(Log);
    private readonly Kept _start = new();
    private readonly Block _try = new(64 * 64);
    private readonly ushort[] _guess = new ushort[64 * 64], _guessV = new ushort[32 * 32];
    private readonly short[] _differences = new short[64 * 64];
    private readonly short[] _some = new short[32 * 32];

    // The block that is worked on, as in the decoder.
    private int _row, _column, _size, _wide, _high;
    private bool _hasUv, _hasAbove, _hasLeft, _hasAboveUv, _hasLeftUv, _smoothNear, _smoothNearUv;

    // Limits of the search, found by trying: each gives up much time for little length.

    /// <summary>Beyond this many pixels a photo is worked out in a third of the time. Its file grows by about 5%.</summary>
    private const int Large = 2_000_000;

    /// <summary>How much worse than the best a way may look and still be tried.</summary>
    private const float FilterGate = 0.1f, TurnGate = 0.1f, HalfGate = 0.05f, SplitGate = 0.05f;

    /// <summary>How many of the pixels of a superblock are equal to a neighbour when a computer has drawn it.</summary>
    private const float Same = 0.5f;

    /// <summary>
    /// Whether the superblock looks drawn, and whether there is no time for all ways. Blocks of 4 pixels serve sharp lines on an even ground. In photos they cost more
    /// than they give.
    /// </summary>
    private bool _drawn, _quick;

    /// <summary>How many ways are worked out in full, at most.</summary>
    private int LightTries => _quick || _haste > 1 ? 1 : 3;
    private int ColourTries => _quick || _haste > 1 ? 1 : 2;
    private int Splits => _quick || _haste > 1 ? 0 : 2;

    /// <summary>How many bits a block without numbers, and one with them, may cost for every 4×4 pixels to be left whole.</summary>
    private float EmptyBits => _quick || _haste > 2 ? 2 : 1;
    private float WholeBits => _quick || _haste > 2 ? 12 : 6;

    [MethodImpl(Lanes.Hot)]
    private void Judge(int row, int column)
    {
        var (stride, same) = (_frame.Strides[0], 0);
        var (left, top) = (column * 4, row * 4);
        var (wide, high) = (Math.Min(Side * 4, _header.Width - left), Math.Min(Side * 4, _header.Height - top));
        for (var y = 1; y < high; y++)
        {
            var line = _source[0].AsSpan((top + y) * stride + left, wide);
            var over = _source[0].AsSpan((top + y - 1) * stride + left, wide);
            for (var x = 1; x < line.Length; x++) if (line[x] == line[x - 1] || line[x] == over[x]) same++;
        }
        _drawn = same >= Same * (wide - 1) * (high - 1);
        var large = (long)_header.Width * _header.Height > Large;
        _quick = !_drawn && large;
        if (large) Hurry(row, column);
    }

    // ---- Division. Errors are counted here in what a bit is worth where they are, as the steps differ from block to block. ----

    /// <summary>Finds the best way to divide a square, leaves its pixels in the frame, and returns its error with its price.</summary>
    [MethodImpl(Lanes.Hot)]
    private float Divide(Node node, int row, int column, float limit)
    {
        if (row >= _rows || column >= _columns) return 0;
        var (log, half) = (node.Log, 1 << node.Log - 1);
        var (down, across) = (row + half < _rows, column + half < _columns);
        Span<float> prices = stackalloc float[4];
        WayPrices(row, column, log, down, across, prices);
        if (log == 1 && (!_drawn || _haste > 0) || log == 2 && _haste > 2 && down && across) prices[1..].Fill(float.PositiveInfinity);
        node.Around.Keep(this, row, column, 2 * half, 2 * half);
        var (best, last, clean) = (limit, -1, true);
        node.Way = -1;

        var looked = false;
        var (whole, divided) = (float.PositiveInfinity, float.PositiveInfinity);
        if (prices[0] < best && !(log >= 3 && down && across && TooBusy(row, column, 2 * half)))
        {
            var block = node.Block(0);
            Begin(0);
            _looks = node.Looks;
            var cost = prices[0] + Try(block, row, column, T.Parts[log - 1], best - prices[0]);
            _looks = null;
            looked = true;
            Take(0, cost);
            whole = cost;
            // When nothing is left to say, smaller blocks would not say it better.
            if (block.Skip && node.Way == 0 && cost < EmptyBits * Av1Coder.Bit * (4 << log)) return best;
            if (node.Way == 0 && cost < WholeBits * Av1Coder.Bit * (1 << 2 * log)) return best;
        }
        if (prices[3] < best)
        {
            Begin(3);
            var cost = prices[3];
            for (var i = 0; i < 4 && cost < best; i++)
            {
                var (y, x) = (row + (i >> 1) * half, column + (i & 1) * half);
                cost += log == 1 ? Try(node.Block(5 + i), y, x, 0, best - cost) : Divide(node.Parts[i], y, x, best - cost);
            }
            Take(3, cost);
            divided = cost;
        }
        for (var way = 1; way < 3; way++)
        {
            if (!(prices[way] < best) || divided < whole * (1 - SplitGate) || (_quick || _haste > 0) && divided < float.PositiveInfinity) continue;
            Begin(way);
            var (size, first) = (T.Parts[way * 5 + log - 1], way * 2 - 1);
            _hints = looked ? node.Looks : null;
            var cost = prices[way] + Try(node.Block(first), row, column, size, best - prices[way]);
            var (y, x) = way == 1 ? (row + half, column) : (row, column + half);
            if (cost < best && y < _rows && x < _columns) cost += Try(node.Block(first + 1), y, x, size, best - cost);
            _hints = null;
            Take(way, cost);
        }
        if (node.Way < 0) return float.PositiveInfinity;
        if (node.Way != last)
        {
            Begin(node.Way);
            Put(node, row, column);
        }
        return best;

        void Begin(int way)
        {
            if (!clean)
            {
                node.Around.Return(this, row, column, 2 * half, 2 * half);
                Decoded(row, column, 2 * half, 2 * half, false);
            }
            (clean, last) = (false, way);
        }

        void Take(int way, float cost)
        {
            if (cost < best) (best, node.Way) = (cost, way);
        }
    }

    /// <summary>Whether a large square varies so much that it is not worth trying as one block.</summary>
    private bool TooBusy(int row, int column, int size)
    {
        var (wide, sum, count) = (_columns >> 1, 0f, 0);
        // A partial block may have all four partitions but no samples past the frame.
        int bottom = Math.Min(row + size, _rows) >> 1, right = Math.Min(column + size, _columns) >> 1;
        for (var y = row >> 1; y < bottom; y++)
            for (var x = column >> 1; x < right; x++, count++) sum += _calm[y * wide + x];
        return sum / count > (_quick || _haste > 2 ? 1.5f : 2) * MathF.Log2(T.Ac[_header.Quantizer] / 8f);
    }

    private void WayPrices(int row, int column, int log, bool down, bool across, Span<float> to)
    {
        var set = WaySet(row, column, log, out _);
        to.Fill(float.PositiveInfinity);
        if (down && across) for (var way = 0; way < 4; way++) to[way] = _coder.Prices[set + way];
        else if (across) (to[3], to[1]) = (Av1Coder.Price(Either(set, log, 0b10_1101_1100), true), Av1Coder.Price(Either(set, log, 0b10_1101_1100), false));
        else if (down) (to[3], to[2]) = (Av1Coder.Price(Either(set, log, 0b01_0111_1010), true), Av1Coder.Price(Either(set, log, 0b01_0111_1010), false));
        else to[3] = 0;
    }

    private int WaySet(int row, int column, int log, out int values)
    {
        var context = (_left.Size[row & 31] < log ? 2 : 0) + (_above.Size[column] < log ? 1 : 0);
        values = log == 1 ? 4 : 10;
        return log == 1 ? T.Partition8 + context * 4 : T.Partition16 + (log - 2) * 64 + context * 16;
    }

    private int Either(int set, int log, int ways)
    {
        var chance = 0;
        for (var way = 1; way < 10; way++)
            if ((ways >> way & 1) != 0) chance += _coder.Odds(set + way - 1) - _coder.Odds(set + way);
        return chance;
    }

    /// <summary>Puts a square that was worked out before into the frame again.</summary>
    private void Put(Node node, int row, int column)
    {
        if (row >= _rows || column >= _columns) return;
        var half = 1 << node.Log - 1;
        switch (node.Way)
        {
            case 0:
                Put(node.Block(0), row, column);
                break;
            case 1 or 2:
                Put(node.Block(node.Way * 2 - 1), row, column);
                var (y, x) = node.Way == 1 ? (row + half, column) : (row, column + half);
                if (y < _rows && x < _columns) Put(node.Block(node.Way * 2), y, x);
                break;
            default:
                for (var i = 0; i < 4; i++)
                {
                    (y, x) = (row + (i >> 1) * half, column + (i & 1) * half);
                    if (node.Log == 1) Put(node.Block(5 + i), y, x);
                    else Put(node.Parts[i], y, x);
                }
                break;
        }
    }

    private void Put(Block block, int row, int column)
    {
        Enter(row, column, block.Size);
        var at = 0;
        for (var plane = 0; plane < (_hasUv ? 3 : 1); plane++)
        {
            var (to, stride, wide, high) = Area(plane);
            for (var y = 0; y < high; y++, at += wide) block.Pixels.AsSpan(at, wide).CopyTo(to[(y * stride)..]);
        }
        Remember(block);
    }

    // ---- One block ----

    private void Enter(int row, int column, int size)
    {
        (_row, _column, _size, _wide, _high) = (row, column, size, 1 << T.BlockWide[size], 1 << T.BlockHigh[size]);
        _hasUv = Planes > 1 && !(_high == 1 && (row & 1) == 0) && !(_wide == 1 && (column & 1) == 0);
        (_hasAbove, _hasLeft) = (row > _firstRow, column > _firstColumn);
        _hasAboveUv = _hasUv && (_high == 1 ? row - 2 >= _firstRow : _hasAbove);
        _hasLeftUv = _hasUv && (_wide == 1 ? column - 2 >= _firstColumn : _hasLeft);
        _smoothNear = _hasAbove && _above.Mode[column] is >= Smooth and <= SmoothHorizontal || _hasLeft && _left.Mode[row & 31] is >= Smooth and <= SmoothHorizontal;
        _smoothNearUv = _hasAboveUv && _above.SmoothUv[column | 1] || _hasLeftUv && _left.SmoothUv[row & 31 | 1];
    }

    /// <summary>The pixels of the block in the frame, and its size in pixels.</summary>
    private Span<ushort> AreaOf(ushort[][] planes, int plane, out int stride, out int wide, out int high)
    {
        var sub = plane == 0 ? 0 : 1;
        stride = _frame.Strides[plane];
        (wide, high) = (Math.Max(_wide >> sub, 1) * 4, Math.Max(_high >> sub, 1) * 4);
        return planes[plane].AsSpan(((_row >> sub) * stride + (_column >> sub)) * 4);
    }

    private AreaOfPlane Area(int plane) => new(AreaOf(_frame.Planes, plane, out var stride, out var wide, out var high), stride, wide, high);

    private readonly ref struct AreaOfPlane(Span<ushort> to, int stride, int wide, int high)
    {
        private readonly Span<ushort> _to = to;

        public void Deconstruct(out Span<ushort> to, out int step, out int across, out int down)
        {
            to = _to;
            (step, across, down) = (stride, wide, high);
        }
    }

    /// <summary>What later blocks have to know of this one.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Remember(Block block)
    {
        var (column, row) = (_column, _row & 31);
        _above.Size.AsSpan(column, _wide).Fill(T.BlockWide[_size]);
        _left.Size.AsSpan(row, _high).Fill(T.BlockHigh[_size]);
        _above.Skipped.AsSpan(column, _wide).Fill(block.Skip);
        _left.Skipped.AsSpan(row, _high).Fill(block.Skip);
        _above.Mode.AsSpan(column, _wide).Fill((byte)block.Mode);
        _left.Mode.AsSpan(row, _high).Fill((byte)block.Mode);
        _above.Tx.AsSpan(column, _wide).Fill(T.TxWide[block.Tx]);
        _left.Tx.AsSpan(row, _high).Fill(T.TxHigh[block.Tx]);
        RememberSegment(block.Segment);
        if (_hasUv)
        {
            var smooth = block.ModeUv is >= Smooth and <= SmoothHorizontal;
            _above.SmoothUv.AsSpan(column, _wide).Fill(smooth);
            _left.SmoothUv.AsSpan(row, _high).Fill(smooth);
        }
        var (wide, high) = (1 << T.TxWide[block.Tx] - 2, 1 << T.TxHigh[block.Tx] - 2);
        for (var (y, i) = (0, 0); y < _high; y += high)
            for (var x = 0; x < _wide; x += wide, i++) Leave(0, _row + y, column + x, wide, high, block.Skip ? (byte)0 : block.Traces[i]);
        if (_hasUv)
            for (var plane = 1; plane < 3; plane++) Leave(plane, _row >> 1, column >> 1, Math.Max(_wide >> 1, 1), Math.Max(_high >> 1, 1), block.Skip ? (byte)0 : block.Traces[15 + plane]);
        Decoded(0, _row, column, _wide, _high, true);
        if (_hasUv) for (var plane = 1; plane < 3; plane++) Decoded(plane, _row >> 1, column >> 1, Math.Max(_wide >> 1, 1), Math.Max(_high >> 1, 1), true);
    }

    /// <summary>Notes what a transform leaves for those beside it. Beyond the edge of the picture there is nothing.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Leave(int plane, int row, int column, int wide, int high, byte trace)
    {
        var sub = plane == 0 ? 0 : 1;
        var (columns, rows) = (_columns >> sub, _rows >> sub);
        if (row >= rows || column >= columns) return;
        var above = _above.Levels[plane].AsSpan(column, wide);
        var left = _left.Levels[plane].AsSpan(row & 31 >> sub, high);
        above.Fill(trace);
        left.Fill(trace);
        if (column + wide > columns) above[(columns - column)..].Clear();
        if (row + high > rows) left[(rows - row)..].Clear();
    }

    private static readonly byte[] s_colourTx = ColourTx();

    private static byte[] ColourTx()
    {
        var all = new byte[T.BlockSizes];
        for (var size = 0; size < all.Length; size++)
        {
            var (wide, high) = (Math.Clamp(T.BlockWide[size] + 1, 2, 5), Math.Clamp(T.BlockHigh[size] + 1, 2, 5));
            while (T.TxWide[all[size]] != wide || T.TxHigh[all[size]] != high) all[size]++;
        }
        return all;
    }

    /// <summary>Works out a block, leaves its pixels in the frame, and returns its error with its price.</summary>
    [MethodImpl(Lanes.Hot)]
    private float Try(Block block, int row, int column, int size, float limit)
    {
        Enter(row, column, size);
        (block.Size, block.HasUv) = (size, _hasUv);
        ChooseSegment();
        limit *= _steps.Worth;
        var worth = _steps.Worth;
        var skipSet = T.Skip + ((_above.Skipped[column] ? 1 : 0) + (_left.Skipped[row & 31] ? 1 : 0)) * 2;
        var segmentPrice = _header.Segments ? _coder.Prices[_segmentSet + SegmentNumber(_segment)] : 0;
        var said = worth * (_coder.Prices[skipSet] + segmentPrice);
        var cost = said + TryLight(block, limit - said);
        if (cost >= limit) return float.PositiveInfinity;
        if (_hasUv) cost += TryColours(block, limit - cost);
        var any = _hasUv && block.Ends[16] + block.Ends[17] > 0;
        for (var i = 0; i < 16; i++) any |= block.Ends[i] > 0;
        block.Skip = !any;
        if (block.Skip) cost += worth * (_coder.Prices[skipSet + 1] - _coder.Prices[skipSet] - _nonePrice - segmentPrice);
        block.Segment = block.Skip ? _segmentNear : _segment;
        if (cost >= limit) return float.PositiveInfinity;
        var at = 0;
        for (var plane = 0; plane < (_hasUv ? 3 : 1); plane++)
        {
            var (from, stride, wide, high) = Area(plane);
            for (var y = 0; y < high; y++, at += wide) from.Slice(y * stride, wide).CopyTo(block.Pixels.AsSpan(at));
        }
        Remember(block);
        return cost / worth;
    }

    /// <summary>What it cost to say that the transforms of the block are empty, for those that are. Not needed when all are.</summary>
    private int _nonePrice;

    // ---- The brightness ----

    [MethodImpl(Lanes.Hot)]
    private float TryLight(Block block, float limit)
    {
        var prices = _coder.Prices;
        var (wide, high, tx) = (_wide * 4, _high * 4, (int)T.LargestTx[_size]);
        var modeSet = T.YMode + (T.ModeContext[_above.Mode[_column]] * 5 + T.ModeContext[_left.Mode[_row & 31]]) * 16;
        var mayTurn = _size >= T.Block8;
        var mayFilter = _wide <= 8 && _high <= 8;
        var filterSet = T.Filter + _size * 2;
        var source = AreaOf(_source, 0, out var stride, out _, out _);
        TakeEdges(0, _column, _row, wide, high);

        // A rough look at every way, and a full one at the best.
        const int Most = 13 + 5 + 8;
        Span<(float Cost, int Mode, int Angle, int Filter)> found = stackalloc (float, int, int, int)[Most];
        var count = 0;
        var most = float.PositiveInfinity;
        if (_hints is not null)
        {
            foreach (var one in _hints) most = Math.Min(most, one);
            most *= 1 + HalfGate;
        }
        for (var mode = 0; mode <= Paeth; mode++)
        {
            if (mode == 0 || _hints is null || _hints[mode] <= most) Look(source, found, mode, 0, -1);
            else found[count++] = (float.PositiveInfinity, mode, 0, -1);
        }
        if (_looks is not null) for (var mode = 0; mode <= Paeth; mode++) _looks[mode] = found[mode].Cost;
        var lead = float.PositiveInfinity;
        foreach (var one in found[..count]) lead = Math.Min(lead, one.Cost);
        if (mayTurn && _haste < 4)
            for (var i = 0; i < 2; i++)
            {
                var (best, at) = (float.PositiveInfinity, -1);
                for (var j = Vertical; j <= Steep; j++) if (found[j].Cost < best && (i == 0 || j != _turned)) (best, at) = (found[j].Cost, j);
                if (best > lead * (1 + TurnGate)) break;
                _turned = at;
                Look(source, found, at, -2, -1);
                Look(source, found, at, 2, -1);
                var (low, high2) = (found[count - 2].Cost, found[count - 1].Cost);
                var middle = low < best && low <= high2 ? -2 : high2 < best ? 2 : 0;
                Look(source, found, at, middle - 1, -1);
                Look(source, found, at, middle + 1, -1);
            }
        if (mayFilter && !_quick && _haste < 4 && Math.Min(found[0].Cost, Math.Min(found[Smooth].Cost, found[Paeth].Cost)) <= lead * (1 + FilterGate)) for (var filter = 0; filter < 5; filter++) Look(source, found, 0, 0, filter);

        var result = limit;
        for (var i = 0; i < LightTries; i++)
        {
            var at = 0;
            for (var j = 1; j < count; j++) if (found[j].Cost < found[at].Cost) at = j;
            var (rough, mode, angle, filter) = found[at];
            found[at].Cost = float.PositiveInfinity;
            if (float.IsInfinity(rough)) break;
            var cost = TryLight(mode, angle, filter, tx, _steps.Worth * ModePrice(mode, angle, filter), result, 1 | 1 << T.ModeTx[mode]);
            if (cost < result) result = Take(block, cost);
        }
        if (result >= limit) return float.PositiveInfinity;
        {
            var price = _steps.Worth * ModePrice(block.Mode, block.Angle, block.Filter);
            if (!_quick && _haste < 4 && Math.Max(T.TxWide[tx], T.TxHigh[tx]) < 5 && block.Ends[0] > 0)
            {
                var cost = TryLight(block.Mode, block.Angle, block.Filter, tx, price, result, AllKinds & ~(1 | 1 << T.ModeTx[block.Mode]));
                if (cost < result) result = Take(block, cost);
            }
            var kinds = 1 | 1 << T.ModeTx[block.Mode] | 1 << block.Kinds[0];
            var deepest = block.Ends[0] > 0 ? Splits : 0;
            for (var depth = 0; depth < deepest && tx != T.Tx4; depth++)
            {
                tx = T.SmallerTx[tx];
                var cost = TryLight(block.Mode, block.Angle, block.Filter, tx, price, result, kinds);
                if (cost >= result) break;
                result = Take(block, cost);
            }
        }
        // The winner goes into the frame, unless it is there.
        _nonePrice = _tryNone;
        Build(block);
        return result;

        int ModePrice(int mode, int angle, int filter)
        {
            var price = prices[modeSet + mode];
            if (mayTurn && mode is >= Vertical and <= Steep) price += prices[T.Angle + (mode - 1) * 8 + angle + 3];
            if (mode == 0 && mayFilter) price += filter < 0 ? prices[filterSet] : prices[filterSet + 1] + prices[T.FilterMode + filter];
            return price;
        }

        void Look(ReadOnlySpan<ushort> source, Span<(float, int, int, int)> found, int mode, int angle, int filter)
        {
            _work += LookWork;
            Predict(0, mode, angle, filter, wide, high, _guess, wide);
            found[count++] = (Av1Forward.Rough(source, stride, _guess, wide, high) + _steps.WorthRough * ModePrice(mode, angle, filter), mode, angle, filter);
        }

        float Take(Block to, float cost)
        {
            (to.Mode, to.Angle, to.Filter, to.Tx) = (_try.Mode, _try.Angle, _try.Filter, _try.Tx);
            _try.Kinds.AsSpan(0, 16).CopyTo(to.Kinds);
            _try.Traces.AsSpan(0, 16).CopyTo(to.Traces);
            _try.Ends.AsSpan(0, 16).CopyTo(to.Ends);
            _try.Levels.AsSpan(0, wide * high).CopyTo(to.Levels);
            _tryNone = _tryNoneNow;
            return cost;
        }
    }

    private const int AllKinds = 0xFFFF;
    private readonly float[] _ratios = Enumerable.Repeat(1f, 19).ToArray();
    private float[]? _looks, _hints;
    private int _turned, _tryNone, _tryNoneNow;

    /// <summary>Works out the brightness of the block in one way, into <see cref="_try"/>. Only with several transforms are the pixels in the frame afterwards.</summary>
    [MethodImpl(Lanes.Hot)]
    private float TryLight(int mode, int angle, int filter, int tx, float price, float limit, int mask)
    {
        var (t, worth, prices) = (_try, _steps.Worth, _coder.Prices);
        (t.Mode, t.Angle, t.Filter, t.Tx) = (mode, angle, filter, tx);
        var (wide, high) = (1 << T.TxWide[tx], 1 << T.TxHigh[tx]);
        var (wide4, high4) = (wide >> 2, high >> 2);
        var several = wide4 < _wide || high4 < _high;
        var numbers = Math.Min(wide, 32) * Math.Min(high, 32);
        var cost = price + worth * TxPrice(tx);
        Span<byte> above = stackalloc byte[Side], left = stackalloc byte[Side];
        _above.Levels[0].AsSpan(_column, _wide).CopyTo(above);
        _left.Levels[0].AsSpan(_row & 31, _high).CopyTo(left);
        t.Ends.AsSpan(0, 16).Clear();
        t.Traces.AsSpan(0, 16).Clear();
        var set = KindSet(tx, mode, filter, out var kinds);
        var source = AreaOf(_source, 0, out var stride, out _, out _);
        var to = AreaOf(_frame.Planes, 0, out _, out _, out _);
        var differences = _differences.AsSpan(0, wide * high);
        _tryNoneNow = 0;
        if (several) Decoded(0, _row, _column, _wide, _high, false);
        for (var (y, i) = (0, 0); y < _high; y += high4)
            for (var x = 0; x < _wide; x += wide4, i++)
            {
                if (_row + y >= _rows || _column + x >= _columns) continue;
                TakeEdges(0, _column + x, _row + y, wide, high);
                Predict(0, mode, angle, filter, wide, high, _guess, wide);
                Av1Forward.Differences(source[((y * stride + x) * 4)..], stride, _guess, wide, wide, high, differences);
                var levels = t.Levels.AsSpan(i * numbers, numbers);
                var none = NoneContext(0, tx, above.Slice(x, wide4), left.Slice(y, high4));
                var sign = SignContext(above.Slice(x, wide4), left.Slice(y, high4));
                var error = 64f * Av1Forward.Squares(differences);
                // The kind that would roughly cost least is worked out, unless even that is much against what blocks of this size cost lately.
                var (ready, chosen, guess) = (0, -1, float.PositiveInfinity);
                for (var k = 0; k < kinds.Length; k++)
                {
                    int one = kinds[k];
                    if ((mask >> one & 1) == 0) continue;
                    var columns = Av1Forward.OfColumns(one);
                    if ((ready >> columns & 1) == 0) Av1Forward.Columns(differences, tx, columns, _halfway[columns], _turning);
                    ready |= 1 << columns;
                    Av1Forward.Rows(_halfway[columns], tx, Av1Forward.OfRows(one), _ofKinds[k], _turning);
                    _work += differences.Length;
                    var rough = Estimate(_ofKinds[k].AsSpan(0, numbers), _steps.For(0, tx, one)) + worth * (set == 0 ? 0 : prices[set + k]);
                    if (rough < guess) (chosen, guess) = (k, rough);
                }
                if (chosen < 0 || cost + guess * _ratios[tx] > limit) return float.PositiveInfinity;
                int kind = kinds[chosen];
                var best = Round(_ofKinds[chosen], 0, tx, kind, none, sign, set == 0 ? 0 : prices[set + chosen], _some, out var end);
                _ratios[tx] += ((best + error) / (guess + 1) - _ratios[tx]) * 0.02f;
                (t.Kinds[i], t.Ends[i]) = ((byte)(end == 0 ? 0 : kind), (short)end);
                if (end > 0) _some.AsSpan(0, numbers).CopyTo(levels);
                if (t.Ends[i] == 0) _tryNoneNow += prices[T.NoneLeft + ((T.TxWide[tx] + T.TxHigh[tx] - 3 >> 1) * 13 + none) * 2 + 1];
                cost += best + error;
                if (cost >= limit) return float.PositiveInfinity;
                t.Traces[i] = Trace(levels, tx, t.Kinds[i], t.Ends[i]);
                if (!several) return cost;
                above.Slice(x, wide4).Fill(t.Traces[i]);
                left.Slice(y, high4).Fill(t.Traces[i]);
                if (_column + x + wide4 > _columns) above[(_columns - _column)..].Clear();
                if (_row + y + high4 > _rows) left[(_rows - _row)..].Clear();
                Finish(to[((y * stride + x) * 4)..], stride, wide, high, 0, tx, t.Kinds[i], levels, t.Ends[i], _guess);
                Decoded(0, _row + y, _column + x, wide4, high4, true);
            }
        return cost;
    }

    /// <summary>The prediction and what is added to it, into the frame.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Finish(Span<ushort> to, int stride, int wide, int high, int plane, int tx, int kind, ReadOnlySpan<short> levels, int end, ReadOnlySpan<ushort> guess)
    {
        for (var line = 0; line < high; line++) guess.Slice(line * wide, wide).CopyTo(to[(line * stride)..]);
        Add(plane, tx, kind, levels, end, to, stride);
    }

    private int TxPrice(int tx)
    {
        int largest = T.LargestTx[_size], depth = T.TxDepth[_size];
        if (depth == 0) return 0;
        var set = TxSet(largest, depth);
        var steps = 0;
        for (; largest != tx; largest = T.SmallerTx[largest]) steps++;
        return _coder.Prices[set + steps];
    }

    private int TxSet(int largest, int depth)
    {
        var context = (_hasAbove && _above.Tx[_column] >= T.TxWide[largest] ? 1 : 0) + (_hasLeft && _left.Tx[_row & 31] >= T.TxHigh[largest] ? 1 : 0);
        return depth == 1 ? T.TxSize8 + context * 2 : T.TxSize16 + (Math.Min(depth, 4) - 2) * 12 + context * 4;
    }

    /// <summary>Puts the brightness of a block that was worked out into the frame.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Build(Block block)
    {
        var tx = block.Tx;
        var (wide, high) = (1 << T.TxWide[tx], 1 << T.TxHigh[tx]);
        var (wide4, high4, numbers) = (wide >> 2, high >> 2, Math.Min(wide, 32) * Math.Min(high, 32));
        var to = AreaOf(_frame.Planes, 0, out var stride, out _, out _);
        Decoded(0, _row, _column, _wide, _high, false);
        for (var (y, i) = (0, 0); y < _high; y += high4)
            for (var x = 0; x < _wide; x += wide4, i++)
            {
                if (_row + y >= _rows || _column + x >= _columns) continue;
                TakeEdges(0, _column + x, _row + y, wide, high);
                Predict(0, block.Mode, block.Angle, block.Filter, wide, high, _guess, wide);
                Finish(to[((y * stride + x) * 4)..], stride, wide, high, 0, tx, block.Kinds[i], block.Levels.AsSpan(i * numbers, numbers), block.Ends[i], _guess);
                Decoded(0, _row + y, _column + x, wide4, high4, true);
            }
    }

    // ---- The colours ----

    [MethodImpl(Lanes.Hot)]
    private float TryColours(Block block, float limit)
    {
        var (prices, worth) = (_coder.Prices, _steps.Worth);
        int tx = s_colourTx[_size];
        var (wide, high, area) = (1 << T.TxWide[tx], 1 << T.TxHigh[tx], 1 << T.TxWide[tx] + T.TxHigh[tx]);
        var (column, row) = (_column >> 1, _row >> 1);
        var mayUseLight = _wide <= 8 && _high <= 8;
        var set = mayUseLight ? T.UvModeCfl + block.Mode * 16 : T.UvMode + block.Mode * 16;
        var mayTurn = _size >= T.Block8;
        var sources = new Two(AreaOf(_source, 1, out var stride, out _, out _), AreaOf(_source, 2, out _, out _, out _));
        Span<(float Cost, int Mode, int Angle)> found = stackalloc (float, int, int)[15];
        var count = 0;
        Span<int> rough = stackalloc int[15];
        rough.Clear();
        var (lightU, lightV) = (0, 0);
        if (mayUseLight)
        {
            // How far the last transform of the brightness reaches.
            var (txWide, txHigh) = (1 << T.TxWide[block.Tx] - 2, 1 << T.TxHigh[block.Tx] - 2);
            var (lastX, lastY) = ((Math.Min(_wide, _columns - _column) + txWide - 1) / txWide * txWide, (Math.Min(_high, _rows - _row) + txHigh - 1) / txHigh * txHigh);
            TakeLight(column * 4, row * 4, wide, high, (_column + lastX) * 4, (_row + lastY) * 4);
        }
        for (var plane = 1; plane < 3; plane++)
        {
            var source = plane == 1 ? sources.First : sources.Second;
            TakeEdges(plane, column, row, wide, high);
            for (var i = 0; i < 15; i++)
            {
                var (mode, angle) = i < 13 ? (i, 0) : i == 13 ? (FromLight, 0) : (block.Mode, block.Angle);
                if (i == 13 && !mayUseLight || i == 14 && (block.Angle == 0 || block.Mode is 0 or > Steep)) continue;
                _work += LookWork;
                Predict(plane, mode, angle, -1, wide, high, _guess, wide);
                if (mode == FromLight)
                {
                    var much = Slope(source, stride, wide, high);
                    if (plane == 1) lightU = much;
                    else lightV = much;
                    AddLight(much, wide, high, _guess, wide);
                }
                rough[i] += Av1Forward.Rough(source, stride, _guess, wide, high);
            }
        }
        for (var i = 0; i < 15; i++)
        {
            var (mode, angle) = i < 13 ? (i, 0) : i == 13 ? (FromLight, 0) : (block.Mode, block.Angle);
            if (i == 13 && (!mayUseLight || (lightU | lightV) == 0) || i == 14 && (block.Angle == 0 || block.Mode is 0 or > Steep)) continue;
            found[count++] = (rough[i] + _steps.WorthRough * ModePrice(mode, angle), mode, angle);
        }

        var result = limit;
        Span<byte> kept = stackalloc byte[2];
        for (var i = 0; i < ColourTries && i < count; i++)
        {
            var at = 0;
            for (var j = 1; j < count; j++) if (found[j].Cost < found[at].Cost) at = j;
            var (_, mode, angle) = found[at];
            found[at].Cost = float.PositiveInfinity;
            var (cost, none) = (worth * ModePrice(mode, angle), 0);
            int kind = Math.Max(wide, high) == 32 ? 0 : T.ModeTx[mode];
            for (var plane = 1; plane < 3 && cost < result; plane++)
            {
                TakeEdges(plane, column, row, wide, high);
                Predict(plane, mode, angle, -1, wide, high, _guess, wide);
                if (mode == FromLight) AddLight(plane == 1 ? lightU : lightV, wide, high, _guess, wide);
                var differences = _differences.AsSpan(0, area);
                Av1Forward.Differences(plane == 1 ? sources.First : sources.Second, stride, _guess, wide, wide, high, differences);
                Av1Forward.Columns(differences, tx, Av1Forward.OfColumns(kind), _halfway[0], _turning);
                Av1Forward.Rows(_halfway[0], tx, Av1Forward.OfRows(kind), _ofKinds[0], _turning);
                _work += area;
                var above = _above.Levels[plane].AsSpan(column, wide >> 2);
                var left = _left.Levels[plane].AsSpan(row & 15, high >> 2);
                var noneContext = NoneContext(plane, tx, above, left);
                cost += Round(_ofKinds[0], plane, tx, kind, noneContext, SignContext(above, left), 0, _some, out var end) + 64f * Av1Forward.Squares(differences);
                (_try.Ends[15 + plane], _try.Kinds[15 + plane]) = ((short)end, (byte)(end == 0 ? 0 : kind));
                if (end > 0) _some.AsSpan(0, area).CopyTo(_try.Levels.AsSpan(area * (plane - 1)));
                else none += prices[T.NoneLeft + ((T.TxWide[tx] + T.TxHigh[tx] - 3 >> 1) * 13 + noneContext) * 2 + 1];
                _try.Traces[15 + plane] = end == 0 ? (byte)0 : Trace(_some, tx, kind, end);
            }
            if (cost >= result) continue;
            result = cost;
            (block.ModeUv, block.AngleUv, block.LightU, block.LightV) = (mode, angle, mode == FromLight ? lightU : 0, mode == FromLight ? lightV : 0);
            _tryNoneNow = none;
            _try.Kinds.AsSpan(16, 2).CopyTo(block.Kinds.AsSpan(16));
            _try.Traces.AsSpan(16, 2).CopyTo(block.Traces.AsSpan(16));
            _try.Ends.AsSpan(16, 2).CopyTo(block.Ends.AsSpan(16));
            _try.Levels.AsSpan(0, 2 * area).CopyTo(block.Levels.AsSpan(_wide * _high * 16));
        }
        if (result >= limit) return float.PositiveInfinity;
        _nonePrice += _tryNoneNow;
        for (var plane = 1; plane < 3; plane++)
        {
            TakeEdges(plane, column, row, wide, high);
            Predict(plane, block.ModeUv, block.AngleUv, -1, wide, high, _guess, wide);
            if (block.ModeUv == FromLight) AddLight(plane == 1 ? block.LightU : block.LightV, wide, high, _guess, wide);
            Finish(AreaOf(_frame.Planes, plane, out _, out _, out _), stride, wide, high, plane, tx, block.Kinds[15 + plane], block.Levels.AsSpan(_wide * _high * 16 + area * (plane - 1), area), block.Ends[15 + plane], _guess);
        }
        return result;

        int ModePrice(int mode, int angle)
        {
            var price = prices[set + mode];
            if (mode == FromLight)
            {
                var (signU, signV) = (Sign(lightU), Sign(lightV));
                price += prices[T.CflSign + signU * 3 + signV - 1];
                if (signU > 0) price += prices[T.CflAlpha + ((signU - 1) * 3 + signV) * 16 + Math.Abs(lightU) - 1];
                if (signV > 0) price += prices[T.CflAlpha + ((signV - 1) * 3 + signU) * 16 + Math.Abs(lightV) - 1];
            }
            else if (mayTurn && mode is >= Vertical and <= Steep) price += prices[T.Angle + (mode - 1) * 8 + angle + 3];
            return price;
        }
    }

    private readonly ref struct Two(ReadOnlySpan<ushort> first, ReadOnlySpan<ushort> second)
    {
        public readonly ReadOnlySpan<ushort> First = first, Second = second;
    }

    /// <summary>0 for none, 1 below zero, 2 above.</summary>
    private static int Sign(int value) => value == 0 ? 0 : value < 0 ? 1 : 2;

    /// <summary>How much of the light has to be added to the even colour in <see cref="_guess"/> to come closest to the picture, from -16 to 16.</summary>
    [MethodImpl(Lanes.Hot)]
    private int Slope(ReadOnlySpan<ushort> source, int stride, int wide, int high)
    {
        long both = 0, squares = 0;
        for (var y = 0; y < high; y++)
        {
            var line = source.Slice(y * stride, wide);
            var light = _light.AsSpan(y * wide, wide);
            var guess = _guess.AsSpan(y * wide, wide);
            for (var x = 0; x < line.Length; x++)
            {
                both += light[x] * (line[x] - guess[x]);
                squares += light[x] * light[x];
            }
        }
        return squares == 0 ? 0 : (int)Math.Clamp(Math.Round(64d * both / squares), -16, 16);
    }

    // ---- Writing what was found ----

    private void Write(Node node, int row, int column)
    {
        if (row >= _rows || column >= _columns) return;
        var half = 1 << node.Log - 1;
        var (down, across) = (row + half < _rows, column + half < _columns);
        var set = WaySet(row, column, node.Log, out var values);
        if (down && across) _coder.Write(set, node.Way, values);
        else if (across) _coder.WriteFixed(Either(set, node.Log, 0b10_1101_1100), node.Way == 3);
        else if (down) _coder.WriteFixed(Either(set, node.Log, 0b01_0111_1010), node.Way == 3);
        switch (node.Way)
        {
            case 0:
                Write(node.Block(0), row, column);
                break;
            case 1 or 2:
                Write(node.Block(node.Way * 2 - 1), row, column);
                var (y, x) = node.Way == 1 ? (row + half, column) : (row, column + half);
                if (y < _rows && x < _columns) Write(node.Block(node.Way * 2), y, x);
                break;
            default:
                for (var i = 0; i < 4; i++)
                {
                    (y, x) = (row + (i >> 1) * half, column + (i & 1) * half);
                    if (node.Log == 1) Write(node.Block(5 + i), y, x);
                    else Write(node.Parts[i], y, x);
                }
                break;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private void Write(Block block, int row, int column)
    {
        Enter(row, column, block.Size);
        var side = row & 31;
        _coder.Write(T.Skip + ((_above.Skipped[column] ? 1 : 0) + (_left.Skipped[side] ? 1 : 0)) * 2, block.Skip);
        if (!block.Skip && _header.Segments)
        {
            ExpectSegment();
            _coder.Write(_segmentSet, SegmentNumber(block.Segment), 8);
        }
        _coder.Write(T.YMode + (T.ModeContext[_above.Mode[column]] * 5 + T.ModeContext[_left.Mode[side]]) * 16, block.Mode, 13);
        var mayTurn = _size >= T.Block8;
        if (mayTurn && block.Mode is >= Vertical and <= Steep) _coder.Write(T.Angle + (block.Mode - 1) * 8, block.Angle + 3, 7);
        if (_hasUv)
        {
            if (_wide <= 8 && _high <= 8) _coder.Write(T.UvModeCfl + block.Mode * 16, block.ModeUv, 14);
            else _coder.Write(T.UvMode + block.Mode * 16, block.ModeUv, 13);
            if (block.ModeUv == FromLight)
            {
                var (u, v) = (Sign(block.LightU), Sign(block.LightV));
                _coder.Write(T.CflSign, u * 3 + v - 1, 8);
                if (u > 0) _coder.Write(T.CflAlpha + ((u - 1) * 3 + v) * 16, Math.Abs(block.LightU) - 1, 16);
                if (v > 0) _coder.Write(T.CflAlpha + ((v - 1) * 3 + u) * 16, Math.Abs(block.LightV) - 1, 16);
            }
            else if (mayTurn && block.ModeUv is >= Vertical and <= Steep) _coder.Write(T.Angle + (block.ModeUv - 1) * 8, block.AngleUv + 3, 7);
        }
        if (block.Mode == 0 && _wide <= 8 && _high <= 8)
        {
            _coder.Write(T.Filter + _size * 2, block.Filter >= 0);
            if (block.Filter >= 0) _coder.Write(T.FilterMode, block.Filter, 5);
        }
        int largest = T.LargestTx[_size], depth = T.TxDepth[_size];
        if (depth > 0)
        {
            var steps = 0;
            for (var tx = largest; tx != block.Tx; tx = T.SmallerTx[tx]) steps++;
            _coder.Write(TxSet(largest, depth), steps, depth == 1 ? 2 : 3);
        }
        if (!block.Skip) WriteNumbers(block);
        Remember(block);
        Mark(block);
    }

    private void WriteNumbers(Block block)
    {
        var tx = block.Tx;
        var (wide, high) = (1 << T.TxWide[tx] - 2, 1 << T.TxHigh[tx] - 2);
        var numbers = Math.Min(wide * 4, 32) * Math.Min(high * 4, 32);
        var set = KindSet(tx, block.Mode, block.Filter, out var kinds);
        for (var (y, i) = (0, 0); y < _high; y += high)
            for (var x = 0; x < _wide; x += wide, i++)
            {
                if (_row + y >= _rows || _column + x >= _columns) continue;
                var above = _above.Levels[0].AsSpan(_column + x, wide);
                var left = _left.Levels[0].AsSpan((_row & 31) + y, high);
                WriteNumbers(0, tx, block.Kinds[i], NoneContext(0, tx, above, left), SignContext(above, left), set, kinds, block.Levels.AsSpan(i * numbers, numbers), block.Ends[i]);
                Leave(0, _row + y, _column + x, wide, high, block.Traces[i]);
            }
        if (!_hasUv) return;
        tx = s_colourTx[_size];
        (wide, high, numbers) = (1 << T.TxWide[tx] - 2, 1 << T.TxHigh[tx] - 2, 1 << T.TxWide[tx] + T.TxHigh[tx]);
        for (var plane = 1; plane < 3; plane++)
        {
            var above = _above.Levels[plane].AsSpan(_column >> 1, wide);
            var left = _left.Levels[plane].AsSpan((_row & 31) >> 1, high);
            WriteNumbers(plane, tx, block.Kinds[15 + plane], NoneContext(plane, tx, above, left), SignContext(above, left), 0, [], block.Levels.AsSpan(_wide * _high * 16 + numbers * (plane - 1), numbers), block.Ends[15 + plane]);
        }
    }

    /// <summary>Notes for the filters where the edges of the transforms are and where anything was added.</summary>
    private void Mark(Block block)
    {
        var (wide, high) = (Math.Min(_wide, _columns - _column), Math.Min(_high, _rows - _row));
        for (var y = 0; y < high; y++) _frame.Tx.AsSpan((_row + y) * _columns + _column, wide).Fill((byte)block.Tx);
        if (_hasUv)
        {
            var (wideUv, highUv, half) = (Math.Max(wide >> 1, 1), Math.Max(high >> 1, 1), _columns >> 1);
            for (var y = 0; y < highUv; y++) _frame.TxUv.AsSpan(((_row >> 1) + y) * half + (_column >> 1), wideUv).Fill(s_colourTx[_size]);
        }
        if (block.Skip) return;
        for (var y = _row >> 1; y <= _row + high - 1 >> 1; y++) _frame.Changed.AsSpan(y * (_columns >> 1) + (_column >> 1), (_column + wide - 1 >> 1) - (_column >> 1) + 1).Fill(true);
    }
}
