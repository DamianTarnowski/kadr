using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Shrinks with a cubic filter widened to cover every source pixel, so nothing is skipped and nothing flickers. Colours are weighted by
/// their opacity, so transparent edges get no dark rim. Pictures without transparency, which is nearly all of them, take a faster way in whole numbers.
/// </summary>
internal static class Resizer
{
    /// <summary>
    /// The part of the picture at the given size. Nothing outside of it leaves a trace, not even at the edges. A picture that was shrunk while decoding may end
    /// within its last pixels, at <paramref name="right"/> and <paramref name="bottom"/>. All of these count from the corner of the whole picture, of which
    /// <paramref name="source"/> may be only the piece described by <paramref name="frame"/>. Without <paramref name="solid"/> the way for transparent pictures is taken
    /// even when nothing is transparent.
    /// </summary>
    public static Pixels Resize(Pixels source, Area part, double right, double bottom, int width, int height, CancellationToken ct, Frame frame = default, bool solid = true)
    {
        if (Plain(source.Width, source.Height, part, width, height, frame) is var (left, top)) return Copy(source, left, top, width, height);
        var across = new Weights(part.Left, part.Width, width, frame.Left, source.Width, right);
        var down = new Weights(part.Top, part.Height, height, frame.Top, source.Height, bottom);
        if (solid && across.Tame && down.Tame && source.Width >= 8 && new Solid(source, null, source.Width, across, down, width, height, ct).Whole(default) is { } made) return made;
        return new Exact(source, null, source.Width, across, down, width, height, ct).Whole(default)!;
    }

    /// <summary>The same row by row, with only as many rows in memory as the filter needs. The source has no transparency.</summary>
    public static Rows Resize(Rows source, Area part, double right, double bottom, int width, int height, CancellationToken ct, Frame frame)
    {
        if (Plain(source.Width, source.Height, part, width, height, frame) is var (left, top))
            return width == source.Width && height == source.Height ? source : new Piece(source, left, top, width, height);
        var across = new Weights(part.Left, part.Width, width, frame.Left, source.Width, right);
        var down = new Weights(part.Top, part.Height, height, frame.Top, source.Height, bottom);
        return across.Tame && down.Tame && source.Width >= 8 ? new Solid(null, source, source.Width, across, down, width, height, ct) : new Exact(null, source, source.Width, across, down, width, height, ct);
    }

    /// <summary>Where the part begins, when all it takes is to copy its pixels.</summary>
    private static (int Left, int Top)? Plain(int sourceWidth, int sourceHeight, Area part, int width, int height, Frame frame)
    {
        var (left, top) = (part.Left - frame.Left, part.Top - frame.Top);
        return part.Width == width && part.Height == height && left == Math.Floor(left) && top == Math.Floor(top)
            && left >= 0 && top >= 0 && left + width <= sourceWidth && top + height <= sourceHeight ? ((int)left, (int)top) : null;
    }

    /// <summary>A part of a picture in its own size.</summary>
    private sealed class Piece : Rows
    {
        private readonly Rows _source;
        private readonly byte[] _line;
        private readonly int _left;

        public Piece(Rows source, int left, int top, int width, int height)
        {
            (_source, _line, _left, Width, Height) = (source, new byte[source.Width * 4], left, width, height);
            source.Skip(top);
        }

        public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
        {
            if (!_source.Next(file, _line)) return false;
            _line.AsSpan(_left * 4, Width * 4).CopyTo(row);
            return true;
        }

        public override void Skip(int rows) => _source.Skip(rows);
    }

    /// <summary>The way that takes any picture and any size: first along the rows, which then wait, already as short as the result, until the filter has passed them.</summary>
    private sealed class Exact : Rows
    {
        private readonly Pixels? _whole;
        private readonly Rows? _source;
        private readonly Weights _across, _down;
        private readonly CancellationToken _ct;
        private readonly byte[] _row;
        private readonly Vector4[][] _kept;
        private readonly Vector4[] _line, _sum;
        private readonly int _stride;
        private int _seen, _y;

        public Exact(Pixels? whole, Rows? source, int sourceWidth, Weights across, Weights down, int width, int height, CancellationToken ct)
        {
            (_whole, _source, _across, _down, _ct, Width, Height, _stride) = (whole, source, across, down, ct, width, height, sourceWidth * 4);
            _row = source is null ? [] : new byte[_stride];
            _kept = new Vector4[down.Most][];
            for (var i = 0; i < _kept.Length; i++) _kept[i] = new Vector4[width];
            (_line, _sum) = (new Vector4[across.Highest + 1 - across.Lowest], new Vector4[width]);
            source?.Skip(down.Lowest);
            _seen = down.Lowest;
        }

        [MethodImpl(Lanes.Hot)]
        public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
        {
            _ct.ThrowIfCancellationRequested();
            var (first, weights) = _down[_y++];
            for (; _seen < first + weights.Length; _seen++)
            {
                if (_source is not null && !_source.Next(file, _row)) return false;
                var from = _whole is null ? _row : _whole.Rgba.AsSpan(_seen * _stride, _stride);
                Across(from.Slice(_across.Lowest * 4, _line.Length * 4), _line, _across, _kept[_seen % _kept.Length]);
            }
            _sum.AsSpan().Clear();
            for (var i = 0; i < weights.Length; i++) Add(_kept[(first + i) % _kept.Length], weights[i], _sum);
            Store(_sum, row);
            return true;
        }

        public override void Skip(int rows) => _y += rows;
    }

    private const int Fraction = 7; // bits behind the point between the two passes of the faster way

    /// <summary>
    /// The faster way, for a picture without transparency: first the columns, which leaves fewer rows for the second pass. Between the passes a value is kept less 128
    /// and with <see cref="Fraction"/> more bits, so that it fits 16. That and weights of 15 bits stay well within one level of the exact sum. The source is there
    /// already, and then there are no more rows as soon as something turns out to be transparent, or it comes row by row.
    /// </summary>
    private sealed class Solid : Rows
    {
        private readonly Rows? _source;
        private readonly Weights _across, _down;
        private readonly CancellationToken _ct;
        private readonly byte[] _rows; // of the source, beginning with number _start
        private readonly short[] _line;
        private readonly int _stride, _from, _columns;
        private int _start, _seen, _y;

        public Solid(Pixels? whole, Rows? source, int sourceWidth, Weights across, Weights down, int width, int height, CancellationToken ct)
        {
            (_source, _across, _down, _ct, Width, Height, _stride) = (source, across, down, ct, width, height, sourceWidth * 4);
            _from = Math.Min(across.Lowest, sourceWidth - 8);
            _columns = Math.Max(across.Highest + 1 - _from, 8);
            _line = new short[(_columns + 3) * 4]; // the pairs and fours of the second pass may reach over the end, with weights of zero
            // With some room to spare the rows have to be moved up only now and then. All of them are never too many for one array.
            _rows = whole?.Rgba ?? new byte[Math.Min(down.Most * 2 + 8, source!.Height) * _stride];
            _seen = down.Lowest;
            if (source is null) return;
            source.Skip(_seen);
            _start = _seen;
        }

        public override void Skip(int rows) => _y += rows;

        [MethodImpl(Lanes.Hot)]
        public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
        {
            _ct.ThrowIfCancellationRequested();
            var (first, pairs) = _down.Pairs(_y++);
            // Just before they are used, so that they come from memory only once.
            for (var last = Math.Min(first + pairs.Length * 2 - 1, _down.Highest); _seen <= last; _seen++)
                if (!(_source is null ? Opaque(_rows.AsSpan(_seen * _stride + _across.Lowest * 4, (_across.Highest + 1 - _across.Lowest) * 4)) : Take(_source, file, first))) return false; // without the spare columns
            Downwards(_rows.AsSpan((first - _start) * _stride), _stride, _from * 4, pairs, _down.Bits, _line.AsSpan(0, _columns * 4));
            Sideways(_line, _from, _across, MemoryMarshal.Cast<byte, uint>(row));
            return true;
        }

        /// <summary>One more row of the source, in place of those before <paramref name="first"/> when there is no other.</summary>
        private bool Take(Rows source, ReadOnlySpan<byte> file, int first)
        {
            if ((_seen - _start + 1) * _stride > _rows.Length)
            {
                var start = Math.Min(first, _seen);
                _rows.AsSpan((start - _start) * _stride, (_seen - start) * _stride).CopyTo(_rows);
                _start = start;
            }
            return source.Next(file, _rows.AsSpan((_seen - _start) * _stride, _stride));
        }
    }

    [MethodImpl(Lanes.Hot)]
    internal static bool Opaque(ReadOnlySpan<byte> row)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(row);
        var together = Vector<uint>.AllBitsSet;
        var i = 0;
        for (; i + Vector<uint>.Count <= pixels.Length; i += Vector<uint>.Count) together &= new Vector<uint>(pixels[i..]);
        if (!Vector.GreaterThanOrEqualAll(together, new Vector<uint>(0xFF000000))) return false;
        for (; i < pixels.Length; i++) if (pixels[i] < 0xFF000000) return false;
        return true;
    }

    /// <summary>One row of the result, still as wide as the source. The rows are taken two at a time.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Downwards(ReadOnlySpan<byte> rows, int stride, int left, ReadOnlySpan<int> pairs, int bits, Span<short> into)
    {
        var (start, shift) = ((1 << bits - Fraction - 1) - (128 << bits), bits - Fraction);
        for (var x = 0; x < into.Length;)
        {
            if (Avx2.IsSupported && x + 32 <= into.Length)
            {
                var (a, b, c, d) = (Vector256.Create(start), Vector256.Create(start), Vector256.Create(start), Vector256.Create(start));
                for (int i = 0, at = left + x; i < pairs.Length; i++, at += stride * 2)
                {
                    var upper = Vector256.Create(rows.Slice(at, 32));
                    // The last pair may be half empty, below the last row of the picture.
                    var lower = at + stride + 32 <= rows.Length ? Vector256.Create(rows.Slice(at + stride, 32)) : default;
                    var (low, high, weights) = (Avx2.UnpackLow(upper, lower), Avx2.UnpackHigh(upper, lower), Vector256.Create(pairs[i]).AsInt16());
                    a += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(low, default).AsInt16(), weights);
                    b += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(low, default).AsInt16(), weights);
                    c += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(high, default).AsInt16(), weights);
                    d += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(high, default).AsInt16(), weights);
                }
                // Everything above works within the halves of a register, so the first halves of all four belong together.
                var (one, two) = (Avx2.PackSignedSaturate(a >> shift, b >> shift), Avx2.PackSignedSaturate(c >> shift, d >> shift));
                Vector256.Create(one.GetLower(), two.GetLower()).CopyTo(into[x..]);
                Vector256.Create(one.GetUpper(), two.GetUpper()).CopyTo(into[(x + 16)..]);
                x += 32;
            }
            else
            {
                x = Math.Min(x, into.Length - 16); // what is left at the end is done together with some of what is there already
                var (a, b, c, d) = (Vector128.Create(start), Vector128.Create(start), Vector128.Create(start), Vector128.Create(start));
                for (int i = 0, at = left + x; i < pairs.Length; i++, at += stride * 2)
                {
                    var upper = Vector128.Create(rows.Slice(at, 16));
                    var lower = at + stride + 16 <= rows.Length ? Vector128.Create(rows.Slice(at + stride, 16)) : default;
                    var (low, high, weights) = (Lanes.Low(upper, lower), Lanes.High(upper, lower), Vector128.Create(pairs[i]).AsInt16());
                    a += Lanes.SumPairs(Vector128.WidenLower(low).AsInt16(), weights);
                    b += Lanes.SumPairs(Vector128.WidenUpper(low).AsInt16(), weights);
                    c += Lanes.SumPairs(Vector128.WidenLower(high).AsInt16(), weights);
                    d += Lanes.SumPairs(Vector128.WidenUpper(high).AsInt16(), weights);
                }
                Vector128.NarrowWithSaturation(a >> shift, b >> shift).CopyTo(into[x..]);
                Vector128.NarrowWithSaturation(c >> shift, d >> shift).CopyTo(into[(x + 8)..]);
                x += 16;
            }
        }
    }

    /// <summary>From one row of sums to finished pixels. The columns are taken two at a time, or four where the processor can.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Sideways(ReadOnlySpan<short> line, int from, Weights across, Span<uint> into)
    {
        var shift = across.Bits + Fraction;
        var start = Vector128.Create((128 << shift) + (1 << shift - 1));
        for (var x = 0; x < into.Length; x++)
        {
            var (first, pairs) = across.Pairs(x);
            var pixels = line[((first - from) * 4)..];
            var sum = start;
            var i = 0;
            if (Avx2.IsSupported)
            {
                var both = Vector256<int>.Zero;
                var order = Vector256.Create((byte)0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15, 0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15);
                for (; i + 2 <= pairs.Length; i += 2)
                    both += Avx2.MultiplyAddAdjacent(Avx2.Shuffle(Vector256.Create(pixels.Slice(i * 8, 16)).AsByte(), order).AsInt16(), Vector256.Create(Vector128.Create(pairs[i]), Vector128.Create(pairs[i + 1])).AsInt16());
                sum += both.GetLower() + both.GetUpper();
            }
            for (; i < pairs.Length; i++)
                sum += Lanes.SumPairs(Vector128.Shuffle(Vector128.Create(pixels.Slice(i * 8, 8)), Vector128.Create(0, 4, 1, 5, 2, 6, 3, 7)), Vector128.Create(pairs[i]).AsInt16());
            var words = Vector128.NarrowWithSaturation(sum >> shift, default);
            into[x] = Lanes.Pack(words, words).AsUInt32().ToScalar() | 0xFF000000;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Add(ReadOnlySpan<Vector4> row, float weight, Span<Vector4> sum)
    {
        var from = MemoryMarshal.Cast<Vector4, Vector<float>>(row);
        var to = MemoryMarshal.Cast<Vector4, Vector<float>>(sum);
        for (var i = 0; i < to.Length && i < from.Length; i++) to[i] += from[i] * weight;
        for (var i = to.Length * Vector<float>.Count / 4; i < sum.Length; i++) sum[i] += row[i] * weight;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Across(ReadOnlySpan<byte> row, Span<Vector4> line, Weights across, Span<Vector4> into)
    {
        Load(row, line);
        for (var x = 0; x < into.Length; x++)
        {
            var (first, weights) = across[x];
            var pixels = line.Slice(first - across.Lowest, weights.Length);
            // Even and odd pixels are summed apart, so that neither sum has to wait for the other.
            var (even, odd) = (Vector4.Zero, Vector4.Zero);
            for (var i = 0; i + 1 < pixels.Length; i += 2)
            {
                even += pixels[i] * weights[i];
                odd += pixels[i + 1] * weights[i + 1];
            }
            if ((pixels.Length & 1) != 0) even += pixels[^1] * weights[^1];
            into[x] = even + odd;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Load(ReadOnlySpan<byte> row, Span<Vector4> line)
    {
        for (int x = 0, from = 0; x < line.Length && from + 3 < row.Length; x++, from += 4)
        {
            var pixel = BinaryPrimitives.ReadUInt32LittleEndian(row[from..]);
            var colour = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(pixel).AsByte())).AsInt32());
            if (pixel < 0xFF000000) colour = colour.WithElement(3, 255) * ((pixel >> 24) / 255f);
            line[x] = colour.AsVector4();
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void Store(ReadOnlySpan<Vector4> line, Span<byte> row)
    {
        var (full, half) = (Vector128.Create(255f), Vector128.Create(0.5f));
        for (int x = 0, to = 0; x < line.Length && to + 3 < row.Length; x++, to += 4)
        {
            var alpha = Math.Clamp(line[x].W, 0, 255);
            if (alpha < 0.5f)
            {
                row.Slice(to, 4).Clear(); // there may be anything in it
                continue;
            }
            var pixel = Vector128.Min(Vector128.Max(line[x].AsVector128() * (255 / alpha), Vector128<float>.Zero), full);
            var whole = Vector128.ConvertToInt32(pixel + half);
            var words = Vector128.Narrow(whole, whole);
            var colour = Vector128.Narrow(words.AsUInt16(), words.AsUInt16()).AsUInt32().ToScalar();
            BinaryPrimitives.WriteUInt32LittleEndian(row[to..], colour & 0xFFFFFF | (uint)(alpha + 0.5f) << 24);
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static Pixels Copy(Pixels source, int left, int top, int width, int height)
    {
        if (width == source.Width && height == source.Height) return source;
        var result = new byte[width * height * 4];
        for (var y = 0; y < height; y++) source.Rgba.AsSpan(((top + y) * source.Width + left) * 4, width * 4).CopyTo(result.AsSpan(y * width * 4));
        return new(width, height, result);
    }

    /// <summary>
    /// For every target position: the first source position and the weights from there on. They add up to one. The source positions count from the first of the
    /// pixels at hand.
    /// </summary>
    private sealed class Weights
    {
        private readonly float[] _values;
        private readonly int[] _pairs = [], _pairsFrom;
        private readonly (int First, int Start, int Count)[] _spans;

        public Weights(double start, double length, int target, int from, int source, double border)
        {
            // Pixels cut by the edge of the part hold colours from both sides, so they do not count, unless there is no other. Where the picture itself
            // ends there is no other side.
            const double Rounding = 1e-6;
            var end = start + length + Rounding;
            var (lowest, highest) = ((int)Math.Ceiling(start - Rounding), end >= border ? from + source - 1 : (int)Math.Floor(end) - 1);
            if (highest < lowest) lowest = highest = (int)(start + length / 2);
            (lowest, highest) = (Math.Clamp(lowest, from, from + source - 1), Math.Clamp(highest, from, from + source - 1));
            var ratio = length / target;
            var stretch = Math.Max(1, ratio);
            _spans = new (int, int, int)[target];
            _values = new float[(int)(target * (4 * stretch + 2))]; // the most there can be
            var (tame, count, most) = (true, 0, 0f);
            (Lowest, Highest) = (int.MaxValue, 0);
            for (var i = 0; i < target; i++)
            {
                var centre = start + (i + 0.5) * ratio - 0.5;
                var first = Math.Clamp((int)Math.Ceiling(centre - 2 * stretch), lowest, highest);
                var last = Math.Clamp((int)Math.Floor(centre + 2 * stretch), first, highest);
                double sum = 0, size = 0;
                for (var at = first; at <= last; at++) (sum, size) = (sum + Cubic((at - centre) / stretch), size + Math.Abs(Cubic((at - centre) / stretch)));
                _spans[i] = (first - from, count, last - first + 1);
                for (var at = first; at <= last; at++) most = Math.Max(most, _values[count++] = (float)(Cubic((at - centre) / stretch) / sum));
                (Lowest, Highest) = (Math.Min(Lowest, first - from), Math.Max(Highest, last - from));
                Most = Math.Max(Most, last - first + 1);
                tame &= size / sum < 1.7;
            }

            _pairsFrom = new int[target + 1];
            for (var i = 0; i < target; i++) _pairsFrom[i + 1] = _pairsFrom[i] + (_spans[i].Count + 1) / 2;
            Tame = tame && Most <= 160;
            if (!Tame) return;
            Bits = most < 0.999f ? 15 : 14;
            _pairs = new int[_pairsFrom[target]];
            for (var i = 0; i < target; i++)
            {
                // Not every weight but the running sum is rounded. So they add up to exactly one, and in smooth places the errors cancel out.
                var (sum, before) = (0d, 0);
                for (var k = 0; k < _spans[i].Count; k++)
                {
                    sum += _values[_spans[i].Start + k];
                    var now = (int)Math.Round(sum * (1 << Bits));
                    _pairs[_pairsFrom[i] + k / 2] |= k % 2 == 0 ? now - before & 0xFFFF : now - before << 16;
                    before = now;
                }
            }
        }

        public int Most { get; }

        /// <summary>The first and the last source position that counts.</summary>
        public int Lowest { get; }

        /// <inheritdoc cref="Lowest"/>
        public int Highest { get; }

        /// <summary>Whether whole numbers will do. A great many weights would add up their rounding, and large ones of both signs could leave the range.</summary>
        public bool Tame { get; }

        /// <summary>How many bits of a whole weight are behind the point.</summary>
        public int Bits { get; }

        /// <summary>The first source position, and the weights from there on as whole numbers, two 16-bit ones in each. The last may be zero.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Row<int> Pairs(int i) => new(_spans[i].First, _pairs.AsSpan(_pairsFrom[i].._pairsFrom[i + 1]));

        public Row<float> this[int i]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_spans[i].First, _values.AsSpan(_spans[i].Start, _spans[i].Count));
        }

        /// <summary>Catmull-Rom.</summary>
        private static double Cubic(double x)
        {
            x = Math.Abs(x);
            return x < 1 ? (1.5 * x - 2.5) * x * x + 1 : x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0;
        }
    }

    private readonly ref struct Row<T>(int first, ReadOnlySpan<T> values)
    {
        private readonly int _first = first;
        private readonly ReadOnlySpan<T> _values = values;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deconstruct(out int first, out ReadOnlySpan<T> values)
        {
            first = _first;
            values = _values;
        }
    }
}
