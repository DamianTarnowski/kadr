namespace Kadr.Codecs;

/// <summary>Bits of an AV1 header, from the highest down. After the end there are only zeros, and <see cref="Ended"/> tells that it was reached.</summary>
internal ref struct Av1Bits(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;

    /// <summary>How many bits were read.</summary>
    public int At { get; private set; }

    public readonly bool Ended => At > _data.Length * 8L;

    public bool Flag() => Read(1) != 0;

    public int Read(int bits)
    {
        var value = 0;
        for (; bits > 0; bits--, At++) value = value << 1 | (At >> 3 < _data.Length ? _data[At >> 3] >> (7 - (At & 7)) & 1 : 0);
        return value;
    }

    public int Signed(int bits)
    {
        var value = Read(bits);
        return value << 32 - bits >> 32 - bits;
    }

    /// <summary>One of <paramref name="count"/> values, where the first few take a bit less.</summary>
    public int Among(int count)
    {
        var width = 32 - int.LeadingZeroCount(count);
        var few = (1 << width) - count;
        var value = Read(width - 1);
        return value < few ? value : (value << 1) - few + Read(1);
    }

    public void Long()
    {
        var zeros = 0;
        while (!Flag() && !Ended) zeros++;
        if (zeros < 32) Read(zeros);
    }

    public void Align() => At = At + 7 & ~7;
}

/// <summary>What the sequence header says about all frames.</summary>
internal sealed class Av1Sequence
{
    public bool Reduced, Still, Big, FilterIntra, EdgeFilter, Superres, Cdef, Restoration, Grain, Mono, FullRange, SeparateUv;
    public int Width, Height, Depth, SubX, SubY, Primaries, Transfer, Matrix, Position, Operating;

    private bool _timing, _equal, _frameIds;
    private int _widthBits, _heightBits, _delayBits, _removalBits, _timeBits, _idBits, _screen, _integer, _orderBits;
    private readonly int[] _points = new int[32];
    private readonly bool[] _models = new bool[32];
    private int _pointCount;

    public int Planes => Mono ? 1 : 3;

    /// <summary>Null when the header breaks a rule.</summary>
    public static Av1Sequence? Read(ReadOnlySpan<byte> data)
    {
        var bits = new Av1Bits(data);
        var s = new Av1Sequence();
        var profile = bits.Read(3);
        s.Still = bits.Flag();
        s.Reduced = bits.Flag();
        if (profile > 2 || s.Reduced && !s.Still) return null;
        if (s.Reduced) bits.Read(5);
        else
        {
            if (bits.Flag())
            {
                bits.Read(32);
                bits.Read(32);
                s._equal = bits.Flag();
                if (s._equal) bits.Long();
                s._timing = bits.Flag();
                if (s._timing)
                {
                    s._delayBits = bits.Read(5) + 1;
                    bits.Read(32);
                    s._removalBits = bits.Read(5) + 1;
                    s._timeBits = bits.Read(5) + 1;
                }
            }
            var delay = bits.Flag();
            s._pointCount = bits.Read(5) + 1;
            for (var i = 0; i < s._pointCount; i++)
            {
                s._points[i] = bits.Read(12);
                if (bits.Read(5) > 7) bits.Read(1);
                if (s._timing)
                {
                    s._models[i] = bits.Flag();
                    if (s._models[i])
                    {
                        bits.Read(s._delayBits);
                        bits.Read(s._delayBits);
                        bits.Read(1);
                    }
                }
                if (delay && bits.Flag()) bits.Read(4);
            }
            s.Operating = s._points[0];
        }
        s._widthBits = bits.Read(4) + 1;
        s._heightBits = bits.Read(4) + 1;
        s.Width = bits.Read(s._widthBits) + 1;
        s.Height = bits.Read(s._heightBits) + 1;
        if (!s.Reduced && bits.Flag())
        {
            s._frameIds = true;
            s._idBits = bits.Read(4) + 2;
            s._idBits += bits.Read(3) + 1;
        }
        s.Big = bits.Flag();
        s.FilterIntra = bits.Flag();
        s.EdgeFilter = bits.Flag();
        (s._screen, s._integer) = (2, 2);
        if (!s.Reduced)
        {
            bits.Read(4); // tools for motion
            var order = bits.Flag();
            if (order) bits.Read(2);
            if (!bits.Flag()) s._screen = bits.Read(1);
            if (s._screen > 0 && !bits.Flag()) s._integer = bits.Read(1);
            if (order) s._orderBits = bits.Read(3) + 1;
        }
        s.Superres = bits.Flag();
        s.Cdef = bits.Flag();
        s.Restoration = bits.Flag();
        s.Colours(ref bits, profile);
        s.Grain = bits.Flag();
        return bits.Ended || s.Matrix == 0 && (s.SubX | s.SubY) != 0 && !s.Mono ? null : s;
    }

    private void Colours(ref Av1Bits bits, int profile)
    {
        var high = bits.Flag();
        Depth = !high ? 8 : profile == 2 && bits.Flag() ? 12 : 10;
        Mono = profile != 1 && bits.Flag();
        (Primaries, Transfer, Matrix) = bits.Flag() ? (bits.Read(8), bits.Read(8), bits.Read(8)) : (2, 2, 2);
        (SubX, SubY) = (1, 1);
        if (Mono)
        {
            FullRange = bits.Flag();
            return;
        }
        if ((Primaries, Transfer, Matrix) == (1, 13, 0)) (FullRange, SubX, SubY) = (true, 0, 0);
        else
        {
            FullRange = bits.Flag();
            if (profile == 1) (SubX, SubY) = (0, 0);
            else if (profile == 2)
            {
                SubX = Depth == 12 ? bits.Read(1) : 1;
                SubY = Depth == 12 && SubX == 1 ? bits.Read(1) : 0;
            }
            if ((SubX & SubY) == 1) Position = bits.Read(2);
        }
        SeparateUv = bits.Flag();
    }

    /// <summary>Everything in a frame header before the size of the frame. Null when a picture alone cannot need it, or when it breaks a rule.</summary>
    public (bool Shown, bool Screen, bool OwnSize, bool Existing, bool Updates)? Start(ref Av1Bits bits, int temporal, int spatial, out bool inter)
    {
        inter = false;
        if (Reduced)
        {
            var frozen = bits.Flag();
            var tools = _screen == 2 ? bits.Flag() : _screen == 1;
            if (tools && _integer == 2) bits.Read(1);
            return (true, tools, false, false, !frozen);
        }
        if (bits.Flag()) return (true, false, false, true, false);
        var type = bits.Read(2);
        inter = type is 1 or 3;
        var shown = bits.Flag();
        if (shown && _timing && !_equal) bits.Read(_timeBits);
        if (!shown) bits.Read(1);
        var resilient = type == 3 || type == 0 && shown || bits.Flag();
        var still = bits.Flag();
        var screen = _screen == 2 ? bits.Flag() : _screen == 1;
        if (screen && _integer == 2) bits.Read(1);
        if (_frameIds) bits.Read(_idBits);
        var own = type == 3 || bits.Flag();
        bits.Read(_orderBits);
        if (inter) return (shown, screen, own, false, !still);
        if (_timing && bits.Flag())
            for (var i = 0; i < _pointCount; i++)
                if (_models[i] && (_points[i] == 0 || (_points[i] >> temporal & _points[i] >> spatial + 8 & 1) != 0)) bits.Read(_removalBits);
        var refreshed = type == 0 && shown ? 255 : bits.Read(8);
        if (type == 2 && refreshed == 255) return null;
        if (refreshed != 255 && resilient && _orderBits > 0)
            for (var i = 0; i < 8; i++) bits.Read(_orderBits);
        return (shown, screen, own, false, !still);
    }

    public (int Width, int Height) FrameSize(ref Av1Bits bits, bool own) => own ? (bits.Read(_widthBits) + 1, bits.Read(_heightBits) + 1) : (Width, Height);
}

/// <summary>What the header of one frame says. Only for frames that need no other frame.</summary>
internal sealed class Av1Header
{
    public const int MaxTiles = 64;

    public required Av1Sequence Sequence;
    public bool Shown, Screen, IntraCopy, Adapts, SelectTx, ReducedTx, CodedLossless;

    /// <summary>The width of the coded picture, before <see cref="Width"/> is made of it.</summary>
    public int CodedWidth;
    public int Width, Height, Denominator = 8;
    public int Columns, Rows;

    public int[] TileColumns = [], TileRows = [];
    public int TileColumnsLog, TileRowsLog, TileSizeBytes;

    public int Quantizer, YDc, UDc, UAc, VDc, VAc;
    public bool Matrices;
    public readonly int[] MatrixLevels = new int[3];
    public bool DeltaQ, DeltaLf, DeltaLfMulti;
    public int DeltaQScale, DeltaLfScale;

    public bool Segments, SegmentFirst;
    public int LastSegment;
    public readonly bool[] FeatureOn = new bool[64];
    public readonly int[] Feature = new int[64];
    public readonly bool[] Lossless = new bool[8];

    public readonly int[] LoopLevels = new int[4];
    public int Sharpness, IntraDelta;
    public bool LoopDeltas;

    public int CdefDamping = 3, CdefBits;
    public readonly int[] CdefY = new int[8], CdefUv = new int[8];

    /// <summary>For each plane: 0 none, 1 Wiener, 2 self-guided, 3 a choice in every unit.</summary>
    public readonly int[] RestorationType = new int[3], RestorationSize = new int[3];

    public Av1Grain? Grain;

    /// <summary>Whether the picture is made wider after decoding. One of a few pixels may stay as wide as it is, and then the rest of the header is that of any other.</summary>
    public bool SuperRes => CodedWidth != Width;

    /// <summary>The quantizer of a segment, without what the blocks add to it.</summary>
    public int SegmentQuantizer(int segment, int from) => Segments && FeatureOn[segment * 8] ? Math.Clamp(from + Feature[segment * 8], 0, 255) : from;

    /// <summary>
    /// Reads the header of a frame. <paramref name="other"/> is true when the frame is made from other frames or shows one again. Null then and when the
    /// header breaks a rule.
    /// </summary>
    public static Av1Header? Read(Av1Sequence s, ref Av1Bits bits, int temporal, int spatial, out bool other)
    {
        other = false;
        if (s.Start(ref bits, temporal, spatial, out var inter) is not { } start) return null;
        if (inter || start.Existing)
        {
            other = !bits.Ended;
            return null;
        }
        var h = new Av1Header { Sequence = s, Shown = start.Shown, Screen = start.Screen, Adapts = start.Updates };
        (h.Width, h.Height) = s.FrameSize(ref bits, start.OwnSize);
        if (h.Width > s.Width || h.Height > s.Height) return null;
        if (s.Superres && bits.Flag()) h.Denominator = bits.Read(3) + 9;
        h.CodedWidth = (h.Width * 8 + h.Denominator / 2) / h.Denominator;
        (h.Columns, h.Rows) = (2 * (h.CodedWidth + 7 >> 3), 2 * (h.Height + 7 >> 3));
        if (bits.Flag())
        {
            bits.Read(16);
            bits.Read(16);
        }
        if (h.Screen && !h.SuperRes) h.IntraCopy = bits.Flag();
        if (!s.Reduced && h.Adapts) bits.Read(1); // whether the frame leaves its probabilities to others
        if (!h.Tiles(ref bits)) return null;
        h.Quantizers(ref bits);
        h.Segmentation(ref bits);
        if (h.Quantizer > 0 && bits.Flag())
        {
            h.DeltaQ = true;
            h.DeltaQScale = bits.Read(2);
            if (!h.IntraCopy && bits.Flag()) (h.DeltaLf, h.DeltaLfScale, h.DeltaLfMulti) = (true, bits.Read(2), bits.Flag());
        }
        h.CodedLossless = true;
        for (var i = 0; i < 8; i++)
        {
            h.Lossless[i] = h.SegmentQuantizer(i, h.Quantizer) == 0 && (h.YDc | h.UDc | h.UAc | h.VDc | h.VAc) == 0;
            h.CodedLossless &= h.Lossless[i];
        }
        h.Filters(ref bits);
        h.SelectTx = !h.CodedLossless && bits.Flag();
        h.ReducedTx = bits.Flag();
        if (s.Grain && h.Shown && bits.Flag()) h.Grain = Av1Grain.Read(ref bits, s);
        return bits.Ended || h.Grain is { Broken: true } ? null : h;
    }

    /// <summary>For the encoder: as few tiles as the format allows, all of the same size, and whether it would allow more.</summary>
    public (bool Columns, bool Rows) LayTiles()
    {
        var shift = Sequence.Big ? 5 : 4;
        var (across, down) = (Columns + (1 << shift) - 1 >> shift, Rows + (1 << shift) - 1 >> shift);
        TileColumnsLog = Log(4096 >> shift + 2, across);
        TileRowsLog = Math.Max(Log(4096 * 2304 >> 2 * (shift + 2), across * down) - TileColumnsLog, 0);
        (TileColumns, TileRows) = (Even(across, TileColumnsLog, shift, Columns), Even(down, TileRowsLog, shift, Rows));
        return (TileColumnsLog < Log(1, Math.Min(across, MaxTiles)), TileRowsLog < Log(1, Math.Min(down, MaxTiles)));
    }

    private bool Tiles(ref Av1Bits bits)
    {
        var shift = Sequence.Big ? 5 : 4;
        var (across, down) = (Columns + (1 << shift) - 1 >> shift, Rows + (1 << shift) - 1 >> shift);
        var (widest, area) = (4096 >> shift + 2, 4096 * 2304 >> 2 * (shift + 2));
        var leastColumns = Log(widest, across);
        var least = Math.Max(leastColumns, Log(area, across * down));
        if (leastColumns > 6) return false;
        if (bits.Flag())
        {
            TileColumnsLog = leastColumns;
            while (TileColumnsLog < Log(1, Math.Min(across, MaxTiles)) && bits.Flag()) TileColumnsLog++;
            TileColumns = Even(across, TileColumnsLog, shift, Columns);
            TileRowsLog = Math.Max(least - TileColumnsLog, 0);
            while (TileRowsLog < Log(1, Math.Min(down, MaxTiles)) && bits.Flag()) TileRowsLog++;
            TileRows = Even(down, TileRowsLog, shift, Rows);
        }
        else
        {
            TileColumns = Uneven(ref bits, across, widest, shift, Columns, out var wide);
            TileRows = Uneven(ref bits, down, Math.Max((across * down >> (least > 0 ? least + 1 : 0)) / wide, 1), shift, Rows, out _);
            (TileColumnsLog, TileRowsLog) = (Log(1, TileColumns.Length - 1), Log(1, TileRows.Length - 1));
        }
        if (TileColumns.Length - 1 > MaxTiles || TileRows.Length - 1 > MaxTiles) return false;
        if (TileColumnsLog + TileRowsLog > 0)
        {
            bits.Read(TileColumnsLog + TileRowsLog);
            TileSizeBytes = bits.Read(2) + 1;
        }
        return !bits.Ended;
    }

    private static int Log(int from, int to)
    {
        var log = 0;
        while ((long)from << log < to) log++;
        return log;
    }

    private static int[] Even(int blocks, int log, int shift, int end)
    {
        var each = blocks + (1 << log) - 1 >> log;
        var starts = new int[(blocks + each - 1) / each + 1];
        for (var i = 0; i < starts.Length; i++) starts[i] = i * each << shift;
        starts[^1] = end;
        return starts;
    }

    private static int[] Uneven(ref Av1Bits bits, int blocks, int most, int shift, int end, out int widest)
    {
        var starts = new List<int>();
        widest = 1;
        for (var at = 0; at < blocks && starts.Count <= MaxTiles;)
        {
            starts.Add(at << shift);
            var size = bits.Among(Math.Min(blocks - at, most)) + 1;
            widest = Math.Max(widest, size);
            at += size;
        }
        starts.Add(end);
        return [.. starts];
    }

    private void Quantizers(ref Av1Bits bits)
    {
        Quantizer = bits.Read(8);
        YDc = Delta(ref bits);
        if (!Sequence.Mono)
        {
            var differ = Sequence.SeparateUv && bits.Flag();
            (UDc, UAc) = (Delta(ref bits), Delta(ref bits));
            (VDc, VAc) = differ ? (Delta(ref bits), Delta(ref bits)) : (UDc, UAc);
        }
        Matrices = bits.Flag();
        if (!Matrices) return;
        MatrixLevels[0] = bits.Read(4);
        MatrixLevels[1] = bits.Read(4);
        MatrixLevels[2] = Sequence.SeparateUv ? bits.Read(4) : MatrixLevels[1];

        static int Delta(ref Av1Bits bits) => bits.Flag() ? bits.Signed(7) : 0;
    }

    private void Segmentation(ref Av1Bits bits)
    {
        Segments = bits.Flag();
        if (!Segments) return;
        for (var i = 0; i < 64; i++)
        {
            if (!bits.Flag()) continue;
            var kind = i & 7;
            FeatureOn[i] = true;
            Feature[i] = kind switch
            {
                0 => Math.Clamp(bits.Signed(9), -255, 255),
                < 5 => Math.Clamp(bits.Signed(7), -63, 63),
                5 => bits.Read(3),
                _ => 0,
            };
            LastSegment = i >> 3;
            SegmentFirst |= kind >= 5;
        }
    }

    private void Filters(ref Av1Bits bits)
    {
        IntraDelta = 1;
        if (!CodedLossless && !IntraCopy)
        {
            (LoopLevels[0], LoopLevels[1]) = (bits.Read(6), bits.Read(6));
            if (!Sequence.Mono && (LoopLevels[0] | LoopLevels[1]) != 0) (LoopLevels[2], LoopLevels[3]) = (bits.Read(6), bits.Read(6));
            Sharpness = bits.Read(3);
            LoopDeltas = bits.Flag();
            if (LoopDeltas && bits.Flag())
                for (var i = 0; i < 10; i++)
                    if (bits.Flag())
                    {
                        var delta = bits.Signed(7);
                        if (i == 0) IntraDelta = delta;
                    }
            if (Sequence.Cdef)
            {
                CdefDamping = bits.Read(2) + 3;
                CdefBits = bits.Read(2);
                for (var i = 0; i < 1 << CdefBits; i++)
                {
                    CdefY[i] = bits.Read(6);
                    if (!Sequence.Mono) CdefUv[i] = bits.Read(6);
                }
            }
        }
        if (CodedLossless && !SuperRes || IntraCopy || !Sequence.Restoration) return;
        for (var i = 0; i < Sequence.Planes; i++) RestorationType[i] = bits.Read(2) switch { 0 => 0, 1 => 3, 2 => 1, _ => 2 };
        if ((RestorationType[0] | RestorationType[1] | RestorationType[2]) == 0) return;
        var (shift, halved) = (bits.Read(1), 0);
        if (Sequence.Big) shift++;
        else if (shift == 1) shift += bits.Read(1);
        RestorationSize[0] = 64 << shift;
        if ((Sequence.SubX & Sequence.SubY) == 1 && (RestorationType[1] | RestorationType[2]) != 0 && bits.Flag()) halved = 1;
        RestorationSize[1] = RestorationSize[2] = 64 << shift >> halved;
    }
}
