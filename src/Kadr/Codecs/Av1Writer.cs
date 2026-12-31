using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

/// <summary>
/// Writes a picture as one AV1 frame that needs no other: 8 bits, colours of half the size. The picture is divided into blocks of 64 to 4 pixels, and for every
/// block several ways to guess and transform it are tried; the one with the least error for its price in bits wins. Written from the AV1 specification.
/// </summary>
internal sealed partial class Av1Writer
{
    private const int Log = 4, Side = 1 << Log; // superblocks of 64 pixels, in 4 pixels

    private readonly Av1Header _header;
    private readonly Av1Frame _frame;
    private readonly ushort[][] _source;
    private readonly Av1Coder _coder = new();
    private readonly Av1Room _room = new();
    private readonly Av1Rows _above, _left;
    private readonly int _columns, _rows;
    private readonly Steps[] _segments;
    private Steps _steps;
    private readonly List<uint[]> _tiles = [];
    private readonly List<(int Tile, int At, int Place)> _choices = []; // where the tiles say which strengths the filter for contours has
    private int _firstRow, _endRow, _firstColumn, _endColumn;

    /// <summary>The steps between the values that are kept, and what a bit is worth.</summary>
    private sealed class Steps
    {
        public readonly int[] Dc, Ac;

        /// <summary>What a bit is worth, as a squared error 64 times that of the pixels, and as an error of <see cref="Av1Forward.Rough"/>.</summary>
        public readonly float Worth, WorthRough;

        private readonly Av1Header _header;
        private readonly Scale?[] _scales = new Scale?[2 * 2 * 19];

        public Steps(Av1Header header, int segment)
        {
            _header = header;
            var quantizer = header.SegmentQuantizer(segment, header.Quantizer);
            Dc = [T.Dc[Within(quantizer + header.YDc)], T.Dc[Within(quantizer + header.UDc)], T.Dc[Within(quantizer + header.VDc)]];
            Ac = [T.Ac[quantizer], T.Ac[Within(quantizer + header.UAc)], T.Ac[Within(quantizer + header.VAc)]];
            float step = Ac[0];
            (Worth, WorthRough) = (BitWorth * step * step / Av1Coder.Bit, RoughWorth * step / 8 / Av1Coder.Bit);
        }

        private static int Within(int quantizer) => Math.Clamp(quantizer, 0, 255);

        /// <summary>The step of every number of a transform.</summary>
        public Scale For(int plane, int tx, int kind)
        {
            var level = _header.Matrices && kind < T.Identity ? _header.MatrixLevels[plane] : 15;
            return _scales[((plane == 0 ? 0 : 1) * 2 + (level < 15 ? 1 : 0)) * 19 + tx] ??= new Scale(Dc[plane], Ac[plane], tx, level < 15 ? T.Matrix(level, plane > 0, tx) : null);
        }
    }

    /// <summary>The steps of all numbers of a transform, what they are divided by, and what an error in them counts.</summary>
    private sealed class Scale
    {
        public readonly int[] Step;
        public readonly float[] By, Weight;

        public Scale(int dc, int ac, int tx, byte[]? matrix)
        {
            var count = Math.Min(1 << T.TxWide[tx], 32) * Math.Min(1 << T.TxHigh[tx], 32);
            (Step, By, Weight) = (new int[count], new float[count], new float[count]);
            for (var i = 0; i < count; i++)
            {
                Step[i] = i == 0 ? dc : ac;
                if (matrix is not null) Step[i] = Step[i] * matrix[i] + 16 >> 5;
                By[i] = 1f / Step[i];
                Weight[i] = matrix is null ? 1 : MathF.Pow(32f / matrix[i], MatrixWeight);
            }
        }
    }

    // What was found out by trying, over photos of different sizes and qualities.
    internal static float BitWorth = 0.13f, RoughWorth = 0.45f, MatrixWeight = 0f, Calm = 0.3f, CalmMiddle = 7.5f;
    internal static int ColourStep = 0, LightMatrix = 15, ColourMatrix = 15, Segments = 8;

    private Av1Writer(Av1Header header, ushort[][] source)
    {
        (_header, _source, _columns, _rows) = (header, source, header.Columns, header.Rows);
        _frame = new Av1Frame(header);
        (_above, _left) = (new Av1Rows(_columns + 64, false), _room.Left);
        _segments = new Steps[header.LastSegment + 1];
        for (var i = 0; i < _segments.Length; i++) _segments[i] = new Steps(header, i);
        _steps = _segments[0];
        _calm = header.Segments ? Calmness() : [];
    }

    /// <summary>What a decoder will see. For the tests.</summary>
    internal Av1Frame Frame => _frame;
    internal ushort[][] Source => _source;

    /// <summary>
    /// The sequence header and the frame. The planes have the rows of <see cref="Av1Frame"/>: whole blocks of 64 pixels, filled up beyond the edges of the picture.
    /// </summary>
    public static byte[] Encode(ushort[][] source, int width, int height, int quantizer, out Av1Writer writer, CancellationToken ct)
    {
        var header = Header(width, height, quantizer);
        writer = new Av1Writer(header, source);
        for (var row = 0; row < header.TileRows.Length - 1; row++)
            for (var column = 0; column < header.TileColumns.Length - 1; column++) writer.Tile(row, column, ct);
        writer.Finish(ct);
        return writer.File(writer._tiles.ConvertAll(tile => Av1Coder.ToBytes(tile)));
    }

    private static Av1Header Header(int width, int height, int quantizer)
    {
        var sequence = new Av1Sequence
        {
            Reduced = true, Still = true, FilterIntra = true, EdgeFilter = true, Cdef = true, Width = width, Height = height, Depth = 8, SubX = 1, SubY = 1,
            Primaries = 1, Transfer = 13, Matrix = 6, FullRange = true,
        };
        var header = new Av1Header
        {
            Sequence = sequence, Shown = true, Adapts = true, SelectTx = true, Width = width, Height = height, CodedWidth = width,
            Columns = 2 * (width + 7 >> 3), Rows = 2 * (height + 7 >> 3), Quantizer = quantizer,
        };
        header.UDc = header.VDc = header.UAc = header.VAc = ColourStep;
        if (Math.Min(LightMatrix, ColourMatrix) < 15)
        {
            header.Matrices = true;
            (header.MatrixLevels[0], header.MatrixLevels[1], header.MatrixLevels[2]) = (LightMatrix, ColourMatrix, ColourMatrix);
        }
        if (Calm > 0) LaySegments(header);
        header.LoopLevels[0] = header.LoopLevels[1] = 1; // makes room for the levels; the true ones come last
        header.LayTiles();
        return header;
    }

    [MethodImpl(Lanes.Hot)]
    private void Tile(int tileRow, int tileColumn, CancellationToken ct)
    {
        (_firstRow, _endRow) = (_header.TileRows[tileRow], _header.TileRows[tileRow + 1]);
        (_firstColumn, _endColumn) = (_header.TileColumns[tileColumn], _header.TileColumns[tileColumn + 1]);
        _coder.Start(_header.Quantizer);
        _above.Clear(_firstColumn, _endColumn);
        for (var row = _firstRow; row < _endRow; row += Side)
        {
            ct.ThrowIfCancellationRequested();
            _left.Clear(0, 32);
            for (var column = _firstColumn; column < _endColumn; column += Side)
            {
                _coder.Reprice();
                StartDecoded(row, column);
                _start.Keep(this, row, column, Side, Side);
                Divide(_root, row, column, float.PositiveInfinity);
                _start.Return(this, row, column, Side, Side);
                _cdefKept = false;
                Write(_root, row, column);
            }
        }
        _tiles.Add(_coder.Take());
    }

    // ---- The headers ----

    /// <summary>Bits from the highest down.</summary>
    private sealed class BitsOut
    {
        private readonly List<byte> _bytes = [];
        private int _free;

        public void Add(int value, int count)
        {
            while (--count >= 0)
            {
                if (_free == 0)
                {
                    _bytes.Add(0);
                    _free = 8;
                }
                _bytes[^1] |= (byte)((value >> count & 1) << --_free);
            }
        }

        public void Add(bool value) => Add(value ? 1 : 0, 1);

        public void Align() => _free = 0;

        public byte[] ToArray() => [.. _bytes];

        public byte[] Closed()
        {
            Add(1, 1);
            return ToArray();
        }
    }

    /// <summary>The lowest of the format's levels that lets a picture of this size be. 31 is without limits.</summary>
    public static int Level(int width, int height)
    {
        ReadOnlySpan<int> levels = [0, 147_456, 2048, 1152, 1, 278_784, 2816, 1584, 4, 665_856, 4352, 2448, 5, 1_065_024, 5504, 3096, 8, 2_359_296, 6144, 3456, 12, 8_912_896, 8192, 4352, 16, 35_651_584, 16_384, 8704];
        for (var i = 0; i < levels.Length; i += 4)
            if ((long)width * height <= levels[i + 1] && width <= levels[i + 2] && height <= levels[i + 3]) return levels[i];
        return 31;
    }

    /// <summary>What the file says about the whole, as one unit.</summary>
    public byte[] SequenceUnit()
    {
        var (s, bits) = (_header.Sequence, new BitsOut());
        bits.Add(0, 3);
        bits.Add(true);
        bits.Add(true);
        bits.Add(Level(s.Width, s.Height), 5);
        var (wide, high) = (Math.Max(Length(s.Width - 1), 1), Math.Max(Length(s.Height - 1), 1));
        bits.Add(wide - 1, 4);
        bits.Add(high - 1, 4);
        bits.Add(s.Width - 1, wide);
        bits.Add(s.Height - 1, high);
        bits.Add(s.Big);
        bits.Add(s.FilterIntra);
        bits.Add(s.EdgeFilter);
        bits.Add(s.Superres);
        bits.Add(s.Cdef);
        bits.Add(s.Restoration);
        bits.Add(false); // 8 bits
        bits.Add(s.Mono);
        bits.Add(true);
        bits.Add(s.Primaries, 8);
        bits.Add(s.Transfer, 8);
        bits.Add(s.Matrix, 8);
        bits.Add(s.FullRange);
        if (!s.Mono)
        {
            bits.Add(0, 2); // where the colours lie is not said, which means in the middle for pictures
            bits.Add(s.SeparateUv);
        }
        bits.Add(false); // no grain
        return Unit(1, bits.Closed());

        static int Length(int value) => 32 - int.LeadingZeroCount(value);
    }

    private static byte[] Unit(int type, params ReadOnlySpan<byte[]> parts)
    {
        var length = 0;
        foreach (var part in parts) length += part.Length;
        var unit = new List<byte>(length + 6) { (byte)(type << 3 | 2) };
        for (var rest = length; ; rest >>= 7)
        {
            unit.Add((byte)(rest & 127 | (rest > 127 ? 128 : 0)));
            if (rest <= 127) break;
        }
        foreach (var part in parts) unit.AddRange(part);
        return [.. unit];
    }

    private byte[] File(List<byte[]> tiles)
    {
        var (h, s, bits) = (_header, _header.Sequence, new BitsOut());
        bits.Add(!h.Adapts);
        bits.Add(h.Screen);
        bits.Add(false); // shown in the size it has
        // Tiles as few as the format allows.
        bits.Add(true);
        var (moreColumns, moreRows) = h.LayTiles();
        if (moreColumns) bits.Add(false);
        if (moreRows) bits.Add(false);
        const int SizeBytes = 4;
        if (h.TileColumnsLog + h.TileRowsLog > 0)
        {
            bits.Add(0, h.TileColumnsLog + h.TileRowsLog);
            bits.Add(SizeBytes - 1, 2);
        }
        bits.Add(h.Quantizer, 8);
        Delta(h.YDc);
        if (!s.Mono)
        {
            if (s.SeparateUv) bits.Add(true);
            Delta(h.UDc);
            Delta(h.UAc);
            if (s.SeparateUv)
            {
                Delta(h.VDc);
                Delta(h.VAc);
            }
        }
        bits.Add(h.Matrices);
        if (h.Matrices)
        {
            bits.Add(h.MatrixLevels[0], 4);
            bits.Add(h.MatrixLevels[1], 4);
            if (s.SeparateUv) bits.Add(h.MatrixLevels[2], 4);
        }
        bits.Add(h.Segments);
        if (h.Segments)
            for (var i = 0; i < 64; i++)
            {
                bits.Add(h.FeatureOn[i]);
                if (h.FeatureOn[i]) bits.Add(h.Feature[i] & 511, 9);
            }
        if (h.Quantizer > 0) bits.Add(false); // steps that change from block to block
        bits.Add(h.LoopLevels[0], 6);
        bits.Add(h.LoopLevels[1], 6);
        if (!s.Mono && (h.LoopLevels[0] | h.LoopLevels[1]) != 0)
        {
            bits.Add(h.LoopLevels[2], 6);
            bits.Add(h.LoopLevels[3], 6);
        }
        bits.Add(h.Sharpness, 3);
        bits.Add(false);
        bits.Add(h.CdefDamping - 3, 2);
        bits.Add(h.CdefBits, 2);
        for (var i = 0; i < 1 << h.CdefBits; i++)
        {
            bits.Add(h.CdefY[i], 6);
            if (!s.Mono) bits.Add(h.CdefUv[i], 6);
        }
        bits.Add(h.SelectTx);
        bits.Add(h.ReducedTx);
        bits.Align();
        if (tiles.Count > 1) bits.Add(false); // all tiles are in this one group
        bits.Align();
        var parts = new List<byte[]> { bits.ToArray() };
        for (var i = 0; i < tiles.Count; i++)
        {
            var size = tiles[i].Length - 1;
            if (i < tiles.Count - 1) parts.Add([(byte)size, (byte)(size >> 8), (byte)(size >> 16), (byte)(size >> 24)]);
            parts.Add(tiles[i]);
        }
        return [.. SequenceUnit(), .. Unit(6, [.. parts])];

        void Delta(int value)
        {
            bits.Add(value != 0);
            if (value != 0) bits.Add(value & 127, 7);
        }
    }
}
