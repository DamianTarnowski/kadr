using System.Numerics;
using System.Runtime.CompilerServices;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

/// <summary>
/// The other end of the arithmetic decoder in <see cref="Av1Tile"/>: values with changing probabilities, what each of them would cost, and the bytes they become.
/// Values are first kept as the part of the range they take, because a few of them are known only when all blocks are done.
/// </summary>
internal sealed class Av1Coder
{
    /// <summary>The price of one bit.</summary>
    public const int Bit = 512;

    private const uint First = 1 << 24, Nothing = 1 << 25;
    private const int Half = 256;

    private static readonly int[] s_bits = Bits();

    private readonly ushort[] _odds = new ushort[T.Total];
    private uint[] _kept = new uint[1 << 14];
    private int _count;

    /// <summary>What each value of each set costs, as of the last <see cref="Reprice"/>. The places are those of the probabilities.</summary>
    public readonly int[] Prices = new int[T.Total];

    /// <summary>How many values are kept.</summary>
    public int Count => _count;

    private static int[] Bits()
    {
        var bits = new int[2049];
        for (var i = 0; i < bits.Length; i++) bits[i] = (int)Math.Round(-Math.Log2(Math.Max(i, 0.6) / 2048) * Bit);
        return bits;
    }

    public void Start(int quantizer)
    {
        T.Start(quantizer).CopyTo(_odds);
        _count = 0;
    }

    /// <summary>Works out all prices from the probabilities as they are now.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Reprice()
    {
        var sets = T.Sets;
        var at = 0;
        var odds = _odds.AsSpan();
        var prices = Prices.AsSpan();
        var bits = s_bits.AsSpan();
        for (var i = 0; i < sets.Length; i += 2)
        {
            var (count, values) = (sets[i], sets[i + 1]);
            var places = T.Places(values);
            for (; count > 0; count--, at += places)
            {
                var before = 32768;
                var from = odds.Slice(at, places);
                var to = prices.Slice(at, places);
                for (var value = 0; value < values; value++)
                {
                    var after = value == values - 1 ? 0 : from[value];
                    to[value] = bits[before - after >> 4];
                    before = after;
                }
            }
        }
    }

    /// <summary>The price of a yes or no whose chance is the sum of several.</summary>
    public static int Price(int chance, bool yes) => s_bits[(yes ? chance : 32768 - chance) >> 4];

    public int Odds(int place) => _odds[place];

    /// <summary>Writes a value and lets its set learn from it.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Write(int set, int value, int values)
    {
        var odds = _odds.AsSpan(set, T.Places(values));
        Keep((value == 0 ? First : (uint)(odds[value - 1] >> 6) << 14) | (value == values - 1 ? 0 : (uint)(odds[value] >> 6) << 4) | (uint)(values - 1 - value));
        Av1Tile.Learn(odds, value, values);
    }

    public void Write(int set, bool yes) => Write(set, yes ? 1 : 0, 2);

    /// <summary>A yes or no of the given chance, from which nothing learns.</summary>
    public void WriteFixed(int chance, bool yes) => Keep(Two(chance >> 6, yes));

    public void WriteBit(int bit) => Keep(Two(Half, bit != 0));

    public void WriteBits(int value, int count)
    {
        while (--count >= 0) WriteBit(value >> count & 1);
    }

    /// <summary>All that was written.</summary>
    public uint[] Take() => _kept.AsSpan(0, _count).ToArray();

    /// <summary>Changes bits that were written before. Of those at <paramref name="at"/> only the last <paramref name="count"/> stay.</summary>
    public static void Change(Span<uint> written, int at, int room, int value, int count)
    {
        for (var i = room - 1; i >= 0; i--, at++) written[at] = i < count ? Two(Half, (value >> i & 1) != 0) : Nothing;
    }

    private static uint Two(int chance, bool yes) => yes ? (uint)chance << 14 : First | (uint)chance << 4 | 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Keep(uint part)
    {
        if (_count == _kept.Length) Array.Resize(ref _kept, _count * 2);
        _kept[_count++] = part;
    }

    /// <summary>Values as bytes.</summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[] ToBytes(ReadOnlySpan<uint> written)
    {
        var to = new byte[written.Length / 4 + 64];
        // The lowest 16 bits of the window are those the range is counted in. Above them wait the ones that are done, and one more for what is carried over.
        var (at, range, window, waiting) = (0, 1u << 15, 0UL, -1);
        foreach (var part in written)
        {
            if (part == Nothing) continue;
            var after = part & 15;
            var end = ((range >> 8) * (part >> 4 & 1023) >> 1) + 4 * after;
            if (part < First)
            {
                var start = ((range >> 8) * (part >> 14 & 1023) >> 1) + 4 * (after + 1);
                window += range - start;
                range = start;
            }
            range -= end;
            var shift = BitOperations.LeadingZeroCount(range) - 16;
            range <<= shift;
            window <<= shift;
            waiting += shift;
            if (waiting >= 24) Leave(24);
        }
        // The shortest number inside the range that ends with a one, as the format asks for.
        window = (window + 0x3FFF & ~0x3FFFUL) | 0x4000;
        window <<= 2;
        waiting += 2;
        while (waiting >= 8) Leave(8);
        if (waiting > 0)
        {
            window <<= 8 - waiting;
            waiting = 8;
            Leave(8);
        }
        return to[..at];

        void Leave(int bits)
        {
            if (at + 4 > to.Length) Array.Resize(ref to, to.Length * 2);
            var done = window >> 16 + waiting - bits;
            window &= (1UL << 16 + waiting - bits) - 1;
            waiting -= bits;
            if (done >> bits != 0)
                for (var i = at - 1; ++to[i] == 0; i--) { }
            for (var i = bits - 8; i >= 0; i -= 8) to[at++] = (byte)(done >> i);
        }
    }
}
