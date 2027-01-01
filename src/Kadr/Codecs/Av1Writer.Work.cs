namespace Kadr.Codecs;

// How much work a large picture may be, whatever it shows. Work is counted and not timed, so the same picture always makes the same file.
internal sealed partial class Av1Writer
{
    /// <summary>
    /// What takes the time: a look at a way to guess a block, as much as 46 pixels that are transformed, and a number that is rounded, as much as 5. Over photos, text and noise
    /// the sum is mostly within 15% of the time.
    /// </summary>
    private const int LookWork = 46, NumberWork = 5;

    /// <summary>
    /// The most work for a pixel, on the average of all so far: 2 to 3 times that of a photo, which a full page of small text stays below. Transparency takes its part of it, so
    /// that a picture with it is no more work than one without.
    /// </summary>
    public const int MostPerPixel = 113, ClearPerPixel = 26;

    /// <summary>How many superblocks the work may run ahead, and how many more until the next of the <see cref="_haste"/>.</summary>
    private const int Ahead = 16, Behind = 4, MostHaste = 4;

    private int _workPerPixel;
    private long _work, _handled;

    /// <summary>
    /// What is left out because the work has run ahead. 1: blocks of 4 pixels, and halves of a square where quarters do. 2: all ways but the one that looks best, and smaller
    /// transforms. 3: squares below 16 pixels. 4: the ways that need many looks.
    /// </summary>
    private int _haste;

    /// <summary>The work so far, and the most it may have been by then. For the tests.</summary>
    internal long Work => _work;
    internal long MostWork => (_handled + (Ahead + MostHaste * Behind) * 16 * Side * Side) * _workPerPixel;

    /// <summary>Chooses the haste for the next superblock.</summary>
    private void Hurry(int row, int column)
    {
        var over = _work - (_handled + Ahead * 16 * Side * Side) * _workPerPixel;
        _haste = over <= 0 ? 0 : (int)Math.Min(1 + over / (Behind * 16 * Side * Side * _workPerPixel), MostHaste);
        _handled += 16 * Math.Min(Side, _rows - row) * Math.Min(Side, _columns - column);
    }
}
