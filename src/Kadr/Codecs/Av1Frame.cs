namespace Kadr.Codecs;

/// <summary>
/// A picture being read: the pixels, and for every block what the filters have to know. The planes hold 16 bits a pixel for any depth and have room for
/// whole blocks of 64 beyond the right and lower edge.
/// </summary>
internal sealed class Av1Frame
{
    public readonly Av1Header Header;
    public readonly ushort[][] Planes = new ushort[3][];

    /// <summary>How many pixels there are from one row to the next, for the brightness and for the colours.</summary>
    public readonly int[] Strides = new int[3];

    /// <summary>The size of the transform at every 4 pixels, for the brightness and for the colours.</summary>
    public readonly byte[] Tx, TxUv;

    /// <summary>How strongly the edges of the block at every 4 pixels are smoothed: a byte each for upright and level edges, and for the two colours.</summary>
    public readonly uint[] Edges;

    /// <summary>For every 8 pixels whether anything was added to the prediction, and for every 64 which strengths of the next filter apply, or -1.</summary>
    public readonly bool[] Changed;
    public readonly sbyte[] Cdef;

    /// <summary>The segment at every 4 pixels, when there are segments.</summary>
    public readonly byte[] Segments;

    /// <summary>For pictures with copied blocks: the vector at every 4 pixels, and the size of the block there, with 128 added when it is a copy.</summary>
    public readonly int[] Vectors;
    public readonly byte[] Blocks;

    /// <summary>For each plane the filters of all units of the last step.</summary>
    public readonly Av1Unit[][] Units = [[], [], []];
    public readonly int[] UnitColumns = new int[3], UnitRows = new int[3];

    public Av1Frame(Av1Header header)
    {
        Header = header;
        var s = header.Sequence;
        var (columns, rows) = (header.Columns, header.Rows);
        for (var plane = 0; plane < s.Planes; plane++)
        {
            var (subX, subY) = plane == 0 ? (0, 0) : (s.SubX, s.SubY);
            Strides[plane] = (columns * 4 + 63 & ~63) >> subX;
            Planes[plane] = new ushort[Strides[plane] * ((rows * 4 + 63 & ~63) >> subY)];
            if (header.RestorationType[plane] == 0) continue;
            UnitColumns[plane] = Count(header.RestorationSize[plane], header.Width + subX >> subX);
            UnitRows[plane] = Count(header.RestorationSize[plane], header.Height + subY >> subY);
            Units[plane] = new Av1Unit[UnitColumns[plane] * UnitRows[plane]];
        }
        Tx = new byte[columns * rows];
        TxUv = s.Mono ? [] : new byte[(columns >> s.SubX) * (rows >> s.SubY)];
        Edges = (header.LoopLevels[0] | header.LoopLevels[1]) == 0 ? [] : new uint[columns * rows];
        Changed = new bool[(columns >> 1) * (rows >> 1)];
        Cdef = new sbyte[(columns + 15 >> 4) * (rows + 15 >> 4)];
        Segments = header.Segments ? new byte[columns * rows] : [];
        (Vectors, Blocks) = header.IntraCopy ? (new int[columns * rows], new byte[columns * rows]) : ([], []);

        static int Count(int unit, int size) => Math.Max((size + (unit >> 1)) / unit, 1);
    }

    /// <summary>How many bytes a picture of this size takes while it is read, at most.</summary>
    public static long Memory(Av1Header header)
    {
        long pixels = (header.Columns * 4L + 63) * (header.Rows * 4L + 63);
        return header.Sequence.Mono ? pixels * 2 : pixels * 2 + (pixels * 4 >> header.Sequence.SubX + header.Sequence.SubY);
    }
}

/// <summary>One unit of the last filter: 0 for none, 1 for Wiener with three weights for the columns and three for the rows, 2 for self-guided with the set and two weights.</summary>
internal struct Av1Unit
{
    public byte Type, Set;
    public short A0, A1, A2, B0, B1, B2;
}
