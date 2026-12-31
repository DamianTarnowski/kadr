using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using T = Kadr.Codecs.Av1Tables;

namespace Kadr.Codecs;

// The numbers of a transform: which of them are worth their bits, what they cost, and how they are written.
internal sealed partial class Av1Writer
{
    internal static float DownLimit = 1f;
    private readonly float[][] _ofKinds = Enumerable.Range(0, 16).Select(_ => new float[32 * 32]).ToArray();
    private readonly float[] _turning = new float[64 * 64];
    private readonly float[][] _halfway = [new float[32 * 64], new float[32 * 64], new float[32 * 64]];
    private static readonly ushort[]?[] s_lasts = new ushort[3 * 19][];
    private readonly int[] _rounded = new int[32 * 32];
    // The numbers around the one that is priced, with room beyond the right and lower edge: up to 15, and up to 3.
    private readonly byte[] _small = new byte[36 * 36 + 80], _least = new byte[36 * 36 + 80];

    /// <summary>Where the probabilities for one kind of transform are.</summary>
    private readonly ref struct Places
    {
        public readonly int LogWide, LogHigh, Stride, Far1, Far2, Far3, None, Ends, EndExtra, BaseEnd, Base, More, Sign, Flat;
        public readonly ReadOnlySpan<ushort> Order;
        public readonly ReadOnlySpan<byte> Contexts;

        public Places(int plane, int tx, int kind, int noneContext, int signContext)
        {
            var colour = plane == 0 ? 0 : 1;
            (LogWide, LogHigh) = (T.TxWide[tx], T.TxHigh[tx]);
            var group = Math.Min(LogWide, LogHigh) + Math.Max(LogWide, LogHigh) - 3 >> 1;
            (LogWide, LogHigh) = (Math.Min(LogWide, 5), Math.Min(LogHigh, 5));
            var scan = T.Scan(tx, kind);
            Order = scan.Order;
            Contexts = scan.Context;
            Flat = scan.Direction == 0 ? 0 : 1;
            Stride = (1 << LogWide) + 4;
            (Far1, Far2, Far3) = scan.Direction switch { 0 => (Stride + 1, 2, 2 * Stride), 1 => (2, 3, 4), _ => (2 * Stride, 3 * Stride, 4 * Stride) };
            None = T.NoneLeft + (group * 13 + noneContext) * 2;
            Ends = (LogWide + LogHigh) switch
            {
                4 => T.End16 + (colour * 2 + Flat) * 8,
                5 => T.End32 + (colour * 2 + Flat) * 8,
                6 => T.End64 + (colour * 2 + Flat) * 8,
                7 => T.End128 + (colour * 2 + Flat) * 8,
                8 => T.End256 + (colour * 2 + Flat) * 16,
                9 => T.End512 + colour * 16,
                _ => T.End1024 + colour * 16,
            };
            EndExtra = T.EndExtra + (group * 2 + colour) * 9 * 2;
            BaseEnd = T.BaseEnd + (group * 2 + colour) * 4 * 4;
            Base = T.Base + (group * 2 + colour) * 42 * 4;
            More = T.More + (Math.Min(group, 3) * 2 + colour) * 21 * 4;
            Sign = T.DcSign + (colour * 3 + signContext) * 2;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int EndContext(int end) => end == 1 ? 0 : end - 1 <= 1 << LogWide + LogHigh - 3 ? 1 : end - 1 <= 1 << LogWide + LogHigh - 2 ? 2 : 3;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int BaseContext(int place, ReadOnlySpan<byte> least)
        {
            if (place == 0 && Flat == 0) return 0;
            var sum = least[Far3] + least[1] + least[Stride] + least[Far1] + least[Far2];
            return (Contexts[place] & 63) + Math.Min(sum + 1 >> 1, 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int MoreSet(int place, ReadOnlySpan<byte> near) => More + ((Contexts[place] >> 6) * 7 + Math.Min(near[1] + near[Stride] + near[Far1] + 1 >> 1, 6)) * 4;
    }

    private static int EndPrice(ReadOnlySpan<int> prices, in Places p, int end)
    {
        if (end == 1) return prices[p.Ends];
        var log = BitOperations.Log2((uint)(end - 1));
        var price = prices[p.Ends + log + 1];
        return log == 0 ? price : price + prices[p.EndExtra + (log - 1) * 2 + (end - 1 >> log - 1 & 1)] + (log - 1) * Av1Coder.Bit;
    }

    /// <summary>What it costs to say how far above 2 a number is.</summary>
    private static int MorePrice(ReadOnlySpan<int> prices, int set, int value)
    {
        var (rest, price) = (value - 3, 0);
        for (var i = 0; i < 4; i++)
        {
            price += prices[set + Math.Min(rest, 3)];
            if (rest < 3) return price;
            rest -= 3;
        }
        return price + (2 * BitOperations.Log2((uint)rest + 1) + 1) * Av1Coder.Bit;
    }

    /// <summary>What the numbers would roughly cost, error and price together: the square of those that stay out, and for the others a little more the larger they are.</summary>
    [MethodImpl(Lanes.Hot)]
    private float Estimate(ReadOnlySpan<float> numbers, Scale scale)
    {
        ReadOnlySpan<float> bys = scale.By.AsSpan(0, numbers.Length);
        var bit = _steps.Worth * Av1Coder.Bit;
        // Always eight sums, so that every processor rounds them in the same way.
        var sums = Vector256<float>.Zero;
        for (var i = 0; i < numbers.Length; i += 8)
        {
            var size = Vector256.Create(numbers.Slice(i, 8));
            var ratio = Vector256.Max(Vector256.Abs(size) * Vector256.Create(bys.Slice(i, 8)), Vector256.Create(0.5f));
            // The exponent of a number with its fraction behind it is close to its logarithm.
            var log = Vector256.ConvertToSingle(ratio.AsInt32() - Vector256.Create(127 << 23)) * (1f / (1 << 23));
            sums += Vector256.Min(size * size, (log * 2 + Vector256.Create(4.6f)) * bit);
        }
        var four = sums.GetLower() + sums.GetUpper();
        return four[0] + four[1] + (four[2] + four[3]);
    }

    /// <summary>
    /// Rounds the numbers in <paramref name="all"/> so that error and price together are least, and returns how much that is above the error of having none.
    /// <paramref name="end"/> is how many there are in the order of the scan.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private float Round(ReadOnlySpan<float> all, int plane, int tx, int kind, int noneContext, int signContext, int kindPrice, Span<short> levels, out int end)
    {
        var p = new Places(plane, tx, kind, noneContext, signContext);
        ReadOnlySpan<int> prices = _coder.Prices;
        var worth = _steps.Worth;
        var nothing = worth * prices[p.None + 1];
        var count = 1 << p.LogWide + p.LogHigh;
        var numbers = all[..count];
        var rounded = _rounded.AsSpan(0, count);
        var scale = _steps.For(plane, tx, kind);
        var steps = scale.Step.AsSpan(0, count);
        var bys = scale.By.AsSpan(0, count);
        end = 0;

        // To the nearest step at first.
        var last = -1;
        var lasts = Lasts(tx, kind, p.Order);
        var half = new Vector<float>(0.5f);
        for (var i = 0; i < count; i += Vector<int>.Count)
        {
            var some = Vector.ConvertToInt32(Vector.Abs(new Vector<float>(numbers[i..])) * new Vector<float>(bys[i..]) + half);
            some.CopyTo(rounded[i..]);
            if (some == Vector<int>.Zero) continue;
            foreach (var place in lasts.Slice(i >> 2, Vector<int>.Count >> 2)) last = Math.Max(last, place);
        }
        if (last < 0) return nothing;

        var order = p.Order;
        while (rounded[order[last]] == 0) last--;
        var small = _small.AsSpan(0, p.Stride * ((1 << p.LogHigh) + 4));
        var least = _least.AsSpan(0, small.Length);
        small.Clear();
        least.Clear();
        var (total, enough) = (0f, -12f * Av1Coder.Bit * worth);
        for (var i = last; i >= 0; i--)
        {
            int place = order[i], level = rounded[place], at = place + (place >> p.LogWide) * 4;
            var set = end > 0 ? prices.Slice(p.Base + p.BaseContext(place, least[at..]) * 4, 4) : default;
            if (level == 0)
            {
                if (end > 0) total += worth * set[0];
                continue;
            }
            var near = small[at..];
            var (step, size, weight) = ((float)steps[place], MathF.Abs(numbers[place]), scale.Weight[place]);
            var (go, goLevel) = (float.PositiveInfinity, 0);
            var sign = i > 0 ? Av1Coder.Bit : prices[p.Sign + (numbers[0] < 0 ? 1 : 0)];
            if (end > 0)
            {
                var more = level > 2 ? p.MoreSet(place, near) : 0;
                go = Cost(level, set, more);
                goLevel = level;
                // Down is only worth a look from where the number was rounded up, or little down.
                if (size * scale.By[place] < level + DownLimit)
                {
                    var less = level == 1 ? worth * set[0] : Cost(level - 1, set, more);
                    if (less < go) (go, goLevel) = (less, level - 1);
                }
                go += total;

                float Cost(int value, ReadOnlySpan<int> set, int more) =>
                    weight * value * step * (value * step - 2 * size) + worth * (sign + (value < 3 ? set[value] : set[3] + MorePrice(_coder.Prices, more, value)));
            }

            // Or all numbers after this one are left out. Not when they win so much that a shorter way to say the others could not make up for it.
            if (total > enough)
            {
                set = prices.Slice(p.BaseEnd + p.EndContext(i + 1) * 4, 4);
                var more = p.More + (p.Contexts[place] >> 6) * 7 * 4;
                var (fresh, freshLevel) = (First(level, set, more), level);
                if (level > 1 && size * scale.By[place] < level + DownLimit && First(level - 1, set, more) is var less && less < fresh) (fresh, freshLevel) = (less, level - 1);
                fresh += worth * EndPrice(prices, p, i + 1);
                if (fresh < go)
                {
                    for (var j = i + 1; j < end; j++)
                    {
                        var other = order[j] + (order[j] >> p.LogWide) * 4;
                        small[other] = least[other] = 0;
                    }
                    (go, goLevel, end) = (fresh, freshLevel, i + 1);
                }

                float First(int value, ReadOnlySpan<int> set, int more) =>
                    weight * value * step * (value * step - 2 * size) + worth * (sign + (value < 3 ? set[value - 1] : set[2] + MorePrice(_coder.Prices, more, value)));
            }
            total = go;
            near[0] = (byte)Math.Min(goLevel, 15);
            least[at] = (byte)Math.Min(goLevel, 3);
            rounded[place] = goLevel;
        }
        total += worth * (prices[p.None] + kindPrice);
        if (total >= nothing)
        {
            end = 0;
            return nothing;
        }
        levels[..count].Clear();
        for (var i = 0; i < end; i++)
        {
            int place = order[i], level = small[place + (place >> p.LogWide) * 4];
            if (level == 15) level = rounded[place];
            levels[place] = (short)(numbers[place] < 0 ? -level : level);
        }
        return total;
    }

    /// <summary>For every four numbers beside each other how far the last of them is in the order of the scan.</summary>
    private static ReadOnlySpan<ushort> Lasts(int tx, int kind, ReadOnlySpan<ushort> order)
    {
        ref var known = ref s_lasts[T.Scan(tx, kind).Direction * 19 + tx];
        if (known is null)
        {
            var all = new ushort[order.Length >> 2];
            for (var i = 0; i < order.Length; i++) all[order[i] >> 2] = (ushort)i;
            known = all;
        }
        return known;
    }

    /// <summary>What a transform leaves for those beside it: the sum of its numbers, up to 63, and the sign of the first.</summary>
    [MethodImpl(Lanes.Hot)]
    private static byte Trace(ReadOnlySpan<short> levels, int tx, int kind, int end)
    {
        if (end == 0) return 0;
        var (total, order) = (0, T.Scan(tx, kind).Order);
        for (var i = 0; i < end; i++) total += Math.Abs((int)levels[order[i]]);
        return (byte)(Math.Min(total, 63) | (levels[0] == 0 ? 0 : levels[0] < 0 ? 1 : 2) << 6);
    }

    /// <summary>Adds the numbers to the prediction, as a decoder does.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Add(int plane, int tx, int kind, ReadOnlySpan<short> levels, int end, Span<ushort> to, int stride)
    {
        if (end == 0) return;
        var (logWide, logHigh) = (Math.Min((int)T.TxWide[tx], 5), Math.Min((int)T.TxHigh[tx], 5));
        var shift = logWide + logHigh <= 8 ? 0 : T.TxWide[tx] + T.TxHigh[tx] <= 10 ? 1 : 2;
        var order = T.Scan(tx, kind).Order;
        var numbers = _room.Numbers.AsSpan(0, 1 << logWide + logHigh);
        var steps = _steps.For(plane, tx, kind).Step;
        for (var i = 0; i < end; i++)
        {
            int place = order[i], level = levels[place];
            if (level == 0) continue;
            var number = (int)((uint)Math.Abs(level) * (uint)steps[place] & 0xFFFFFF) >> shift;
            numbers[place] = level < 0 ? -Math.Min(number, 1 << 15) : Math.Min(number, (1 << 15) - 1);
        }
        Av1Transform.Add(_room, to, stride, tx, kind, false, end, 8);
    }

    [MethodImpl(Lanes.Hot)]
    private int NoneContext(int plane, int tx, ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        if (plane > 0)
        {
            int up = 0, side = 0;
            foreach (var level in above) up |= level;
            foreach (var level in left) side |= level;
            var (wide, high) = (Math.Max(2, T.BlockWide[_size] + 1), Math.Max(2, T.BlockHigh[_size] + 1));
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
    private static int SignContext(ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        var sum = 0;
        foreach (var level in above) sum += (level >> 7) - (level >> 6 & 1);
        foreach (var level in left) sum += (level >> 7) - (level >> 6 & 1);
        return sum < 0 ? 1 : sum > 0 ? 2 : 0;
    }

    /// <summary>Which set of kinds a transform of the brightness can choose from, or 0 when there is no choice.</summary>
    private static int KindSet(int tx, int mode, int filter, out ReadOnlySpan<byte> kinds)
    {
        var (small, large) = (Math.Min(T.TxWide[tx], T.TxHigh[tx]) - 2, Math.Max(T.TxWide[tx], T.TxHigh[tx]) - 2);
        kinds = [0];
        if (large >= T.Tx32) return 0;
        var way = filter switch { < 0 => mode, 0 or 4 => 0, 1 => Vertical, 2 => Horizontal, _ => 6 };
        kinds = small == 2 ? T.IntraTx5 : T.IntraTx7;
        return (small == 2 ? T.IntraTx5Set : T.IntraTx7Set) + (small * 13 + way) * 8;
    }

    /// <summary>Writes one transform, with its kind when there is a choice.</summary>
    [MethodImpl(Lanes.Hot)]
    private void WriteNumbers(int plane, int tx, int kind, int noneContext, int signContext, int kindSet, ReadOnlySpan<byte> kinds, ReadOnlySpan<short> levels, int end)
    {
        var p = new Places(plane, tx, kind, noneContext, signContext);
        _coder.Write(p.None, end == 0);
        if (end == 0) return;
        if (kindSet > 0) _coder.Write(kindSet, kinds.IndexOf((byte)kind), kinds.Length);
        var log = end == 1 ? -1 : BitOperations.Log2((uint)(end - 1));
        _coder.Write(p.Ends, log + 1, p.LogWide + p.LogHigh + 1);
        if (log > 0)
        {
            _coder.Write(p.EndExtra + (log - 1) * 2, (end - 1 >> log - 1 & 1) != 0);
            _coder.WriteBits(end - 1 & (1 << log - 1) - 1, log - 1);
        }
        var small = _small.AsSpan(0, p.Stride * ((1 << p.LogHigh) + 4));
        var least = _least.AsSpan(0, small.Length);
        small.Clear();
        least.Clear();
        for (var i = end - 1; i >= 0; i--)
        {
            int place = p.Order[i], level = Math.Min(Math.Abs((int)levels[place]), 15);
            var at = place + (place >> p.LogWide) * 4;
            var near = small[at..];
            if (i == end - 1) _coder.Write(p.BaseEnd + p.EndContext(end) * 4, Math.Min(level, 3) - 1, 3);
            else _coder.Write(p.Base + p.BaseContext(place, least[at..]) * 4, Math.Min(level, 3), 4);
            if (level > 2)
            {
                var set = p.MoreSet(place, near);
                for (var (j, rest) = (0, level - 3); j < 4; j++, rest -= 3)
                {
                    _coder.Write(set, Math.Min(rest, 3), 4);
                    if (rest < 3) break;
                }
            }
            near[0] = (byte)level;
            least[at] = (byte)Math.Min(level, 3);
        }
        for (var i = 0; i < end; i++)
        {
            int level = levels[p.Order[i]];
            if (level == 0) continue;
            if (i == 0) _coder.Write(p.Sign, level < 0);
            else _coder.WriteBit(level < 0 ? 1 : 0);
            var rest = Math.Abs(level) - 14;
            if (rest <= 0) continue;
            var length = BitOperations.Log2((uint)rest);
            _coder.WriteBits(0, length);
            _coder.WriteBits(rest, length + 1);
        }
    }
}
