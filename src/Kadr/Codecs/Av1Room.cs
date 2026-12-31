namespace Kadr.Codecs;

/// <summary>What the blocks along one edge leave for those after them, for every 4 pixels: the last ones above, or the last ones to the left.</summary>
internal sealed class Av1Rows
{
    /// <summary>How long the edge of the block is, as a power of two of 4 pixels, and how long that of its transform, as a power of two of pixels.</summary>
    public readonly byte[] Size, Tx;

    /// <summary>The way of prediction, and whether that of the colours was a smooth one.</summary>
    public readonly byte[] Mode;
    public readonly bool[] SmoothUv, Skipped, Copied;

    /// <summary>For each plane how large the last numbers were, up to 63, and in the upper two bits the sign of the first: 1 below zero, 2 above.</summary>
    public readonly byte[][] Levels;

    /// <summary>How many colours the palettes had, of the brightness and of the first colour, and what they were.</summary>
    public readonly byte[][] Palettes;
    public readonly ushort[][] Colours;

    public Av1Rows(int length, bool palettes)
    {
        (Size, Tx, Mode) = (new byte[length], new byte[length], new byte[length]);
        (SmoothUv, Skipped, Copied) = (new bool[length], new bool[length], new bool[length]);
        Levels = [new byte[length], new byte[length], new byte[length]];
        Palettes = [new byte[length], new byte[length]];
        Colours = palettes ? [new ushort[length * 8], new ushort[length * 8]] : [[], []];
    }

    public void Clear(int from, int to)
    {
        var length = Math.Min(to + 32, Size.Length) - from;
        Size.AsSpan(from, length).Fill(255);
        Tx.AsSpan(from, length).Clear();
        Mode.AsSpan(from, length).Clear();
        SmoothUv.AsSpan(from, length).Clear();
        Skipped.AsSpan(from, length).Clear();
        Copied.AsSpan(from, length).Clear();
        foreach (var levels in Levels) levels.AsSpan().Clear();
        foreach (var palette in Palettes) palette.AsSpan(from, length).Clear();
    }
}

/// <summary>Room for the work on one block after another. One is enough for all tiles of a picture.</summary>
internal sealed class Av1Room
{
    public readonly Av1Rows Left = new(64, true);
    public readonly ushort[] Odds = new ushort[Av1Tables.Total];

    /// <summary>For each plane a bit for every 4 pixels of the superblock that were already read, with one row and one column before it.</summary>
    public readonly ulong[] Decoded = new ulong[3 * 34];

    /// <summary>How strongly the edges are changed by the blocks since then, and what the units of the last filter build on.</summary>
    public readonly int[] EdgeDeltas = new int[4];
    public readonly Av1Unit[] LastUnits = new Av1Unit[3];
    public readonly (int, int)[] LastGuided = new (int, int)[3];

    /// <summary>The palettes of the block, for each plane eight colours, and which of them each pixel has, for the brightness and for the colours.</summary>
    public readonly ushort[] Palette = new ushort[3 * 8], Cache = new ushort[16];
    public readonly byte[] Map = new byte[2 * 64 * 64];

    /// <summary>The numbers of a block, small for the choice of probabilities, with four more columns and rows, and as they are.</summary>
    public readonly byte[] Small = new byte[37 * 37];
    public readonly int[] Numbers = new int[32 * 32];

    /// <summary>The kinds and the sizes of the transforms in a copied block, for every 4 pixels.</summary>
    public readonly byte[] Kinds = new byte[32 * 32], Sizes = new byte[32 * 32];

    /// <summary>The pixels above and to the left of a block, and the brightness that colours are predicted from.</summary>
    public readonly ushort[] Above = new ushort[320], Side = new ushort[320], Turned = new ushort[64 * 64];
    public readonly short[] Light = new short[32 * 32];
    public readonly System.Runtime.Intrinsics.Vector128<int>[] Lines = new System.Runtime.Intrinsics.Vector128<int>[64 * 17];
}
