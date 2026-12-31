using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Finds the part of a picture to keep when something has to be cut off. A small neural network, trained on photos in which people have marked persons, faces, animals and
/// things, gives every place of a small copy a weight, and the part that holds the most weight stays. The weights are in Subject.bin.
/// </summary>
/// <remarks>Every number is computed alone and in the same order whatever the processor, without any function that it may round in its own way, so the answer is the same everywhere.</remarks>
internal static class Subject
{
    private const int Looked = 6912; // pixels of the small copy: 96×72 of an ordinary photo
    private const int Least = 24; // pixels a side, below which there is nothing to look at
    private const double Middle = 0.02; // the share of the weight by which a place at the very edge has to be better than the middle

    private static readonly Lazy<Network> Loaded = new(Network.Load);

    /// <summary>How many times larger a small picture should be made before one looks for the subject, as far as the photo allows.</summary>
    public static int Times(int width, int height, int mostWidth, int mostHeight) =>
        Math.Max(1, Math.Min((int)Math.Ceiling(Math.Sqrt(Looked / (double)width / height)), Math.Min(mostWidth / width, mostHeight / height)));

    /// <summary>Where a window of this size lies best.</summary>
    [MethodImpl(Lanes.Hot)]
    public static (int Left, int Top) Place(Pixels picture, int width, int height, CancellationToken ct)
    {
        var (spareAcross, spareDown) = (picture.Width - width, picture.Height - height);
        if (Math.Min(picture.Width, picture.Height) < Least || (spareAcross | spareDown) == 0) return (spareAcross / 2, spareDown / 2);
        var shape = picture.Width / (double)picture.Height;
        var (across, down) = (Side(Math.Sqrt(Looked * shape), picture.Width), Side(Math.Sqrt(Looked / shape), picture.Height));
        var small = Resizer.Resize(picture, new(0, 0, picture.Width, picture.Height), picture.Width, picture.Height, across, down, ct);
        var weights = Loaded.Value.Weigh(small);
        return (Best(Along(weights, true), picture.Width, width), Best(Along(weights, false), picture.Height, height));

        // The network halves the picture three times. Of a very long picture it sees a shorter one.
        static int Side(double wanted, int most) => Math.Max(Least, Math.Min((int)Math.Round(Math.Min(wanted, Looked / Least) / 8) * 8, most / 8 * 8));
    }

    /// <summary>The weight of every column or row.</summary>
    [MethodImpl(Lanes.Hot)]
    private static double[] Along(Planes weights, bool across)
    {
        var sums = new double[across ? weights.Width : weights.Height];
        for (var y = 0; y < weights.Height; y++)
        {
            var row = weights.Row(0, y);
            for (var x = 0; x < row.Length; x++) sums[across ? x : y] += row[x];
        }
        return sums;
    }

    /// <summary>Where a window begins that holds the most, with some preference for the middle.</summary>
    [MethodImpl(Lanes.Hot)]
    private static int Best(double[] weights, int side, int window)
    {
        var spare = side - window;
        if (spare == 0) return 0;
        var before = new double[weights.Length + 1];
        for (var i = 0; i < weights.Length; i++) before[i + 1] = before[i] + weights[i];
        var (best, most) = (spare / 2, double.MinValue);
        for (var at = 0; at <= spare; at++)
        {
            var off = 2d * at / spare - 1;
            var held = (Before(at + window) - Before(at)) / before[^1] - Middle * off * off;
            if (held > most) (best, most) = (at, held);
        }
        return best;

        double Before(int place)
        {
            var exact = place * (double)weights.Length / side;
            var i = Math.Min((int)exact, weights.Length - 1);
            return before[i] + (exact - i) * weights[i];
        }
    }

    /// <summary>Pictures of numbers, one for each thing the network looks for, with a rim of zeros.</summary>
    private sealed class Planes(int count, int width, int height)
    {
        private readonly float[] _values = new float[count * (width + 2) * (height + 2)];

        public int Count => count;
        public int Width => width;
        public int Height => height;

        public Span<float> Row(int plane, int y) => WithRim(plane, y).Slice(1, width);

        public Span<float> WithRim(int plane, int y) => _values.AsSpan((plane * (height + 2) + y + 1) * (width + 2), width + 2);
    }

    /// <summary>The strengths with which planes are mixed into others, and what is added to each.</summary>
    private sealed record Mix(float[][] By, float[] Plus);

    /// <summary>Every plane is filtered alone, and then all of them are mixed.</summary>
    private sealed record Block(float[][] Filter, Mix Mix, int Step);

    private sealed class Network
    {
        private float[][] _first = [], _place = [];
        private float[] _firstPlus = [];
        private Block _half = null!, _fine = null!, _quarter = null!, _last = null!;
        private Block[] _deep = [];
        private Mix _whole = null!, _back = null!, _head = null!;

        [MethodImpl(Lanes.Hot)]
        public Planes Weigh(Pixels picture)
        {
            var fine = Filter(Filter(First(picture), _half), _fine);
            var deep = Filter(fine, _quarter);
            AddPlace(deep);
            for (var i = 0; i < _deep.Length; i++)
            {
                deep = Filter(deep, _deep[i]);
                if (i == 0) AddWhole(deep);
            }
            // What was seen in the large is laid under the finer picture.
            var back = Mixed(deep, _back, false);
            for (var plane = 0; plane < fine.Count; plane++)
                for (var y = 0; y < fine.Height; y++)
                {
                    var row = fine.Row(plane, y);
                    var under = back.Row(plane, y / 2);
                    for (var x = 0; x < row.Length; x++) row[x] += under[x / 2];
                }
            var weights = Mixed(Filter(fine, _last), _head, false);
            for (var y = 0; y < weights.Height; y++)
                foreach (ref var value in weights.Row(0, y)) value = 0.5f * (value + MathF.Sqrt(value * value + 1)); // always above zero
            return weights;
        }

        /// <summary>Colours to numbers around zero, what is transparent to zero, and the first filter over all three at once.</summary>
        [MethodImpl(Lanes.Hot)]
        private Planes First(Pixels picture)
        {
            var colours = new Planes(3, picture.Width, picture.Height);
            for (var colour = 0; colour < 3; colour++)
                for (var y = 0; y < picture.Height; y++)
                {
                    var row = colours.Row(colour, y);
                    var pixels = picture.Rgba.AsSpan(y * picture.Width * 4, picture.Width * 4);
                    for (var x = 0; x < row.Length; x++) row[x] = (pixels[x * 4 + colour] - 128) * pixels[x * 4 + 3] / (64f * 255);
                }
            var result = new Planes(_first.Length, picture.Width / 2, picture.Height / 2);
            var some = new float[picture.Width + 2];
            for (var plane = 0; plane < result.Count; plane++)
                for (var y = 0; y < result.Height; y++)
                {
                    var row = result.Row(plane, y);
                    row.Fill(_firstPlus[plane]);
                    for (var colour = 0; colour < 3; colour++) AddFiltered(row, colours, colour, y, 2, _first[plane].AsSpan(colour * 9, 9), some);
                    Positive(row);
                }
            return result;
        }

        [MethodImpl(Lanes.Hot)]
        private static Planes Filter(Planes planes, Block block)
        {
            var filtered = new Planes(planes.Count, planes.Width / block.Step, planes.Height / block.Step);
            var some = new float[planes.Width + 2];
            for (var plane = 0; plane < planes.Count; plane++)
                for (var y = 0; y < filtered.Height; y++) AddFiltered(filtered.Row(plane, y), planes, plane, y, block.Step, block.Filter[plane], some);
            var result = Mixed(filtered, block.Mix, true);
            if (block.Step == 1 && planes.Count == result.Count)
                for (var plane = 0; plane < planes.Count; plane++)
                    for (var y = 0; y < planes.Height; y++) Add(result.Row(plane, y), planes.Row(plane, y), 1);
            return result;
        }

        /// <summary>One row of what a filter of 3×3 makes of a plane, with or without leaving out every other place.</summary>
        [MethodImpl(Lanes.Hot)]
        private static void AddFiltered(Span<float> row, Planes planes, int plane, int y, int step, ReadOnlySpan<float> filter, Span<float> some)
        {
            for (var i = 0; i < 3; i++)
            {
                var from = planes.WithRim(plane, y * step + i - 1);
                if (step == 1)
                {
                    for (var j = 0; j < 3; j++) Add(row, from.Slice(j, row.Length), filter[i * 3 + j]);
                    continue;
                }
                var even = some[..(row.Length + 1)];
                var odd = some.Slice(row.Length + 1, row.Length);
                for (var x = 0; x < odd.Length; x++) (even[x], odd[x]) = (from[x * 2], from[x * 2 + 1]);
                even[^1] = from[row.Length * 2];
                Add(row, even[..row.Length], filter[i * 3]);
                Add(row, odd, filter[i * 3 + 1]);
                Add(row, even.Slice(1, row.Length), filter[i * 3 + 2]);
            }
        }

        [MethodImpl(Lanes.Hot)]
        private static Planes Mixed(Planes planes, Mix mix, bool positive)
        {
            var result = new Planes(mix.By.Length, planes.Width, planes.Height);
            for (var plane = 0; plane < result.Count; plane++)
                for (var y = 0; y < planes.Height; y++)
                {
                    var row = result.Row(plane, y);
                    row.Fill(mix.Plus[plane]);
                    for (var i = 0; i < planes.Count; i++) Add(row, planes.Row(i, y), mix.By[plane][i]);
                    if (positive) Positive(row);
                }
            return result;
        }

        /// <summary>How far from the middle a place is.</summary>
        private void AddPlace(Planes planes)
        {
            var across = new float[planes.Width];
            for (var x = 0; x < across.Length; x++) across[x] = Far(x, planes.Width);
            for (var plane = 0; plane < planes.Count; plane++)
                for (var y = 0; y < planes.Height; y++)
                {
                    var row = planes.Row(plane, y);
                    var plus = Far(y, planes.Height) * _place[plane][1];
                    for (var x = 0; x < row.Length; x++) row[x] += across[x] * _place[plane][0] + plus;
                }

            static float Far(int at, int side)
            {
                var off = (at + 0.5f) / side * 2 - 1;
                return off * off;
            }
        }

        /// <summary>What the picture is like as a whole, told to every place.</summary>
        private void AddWhole(Planes planes)
        {
            var means = new float[planes.Count];
            for (var plane = 0; plane < means.Length; plane++)
            {
                var sum = 0d;
                for (var y = 0; y < planes.Height; y++) foreach (var value in planes.Row(plane, y)) sum += value;
                means[plane] = (float)(sum / (planes.Width * planes.Height));
            }
            for (var plane = 0; plane < means.Length; plane++)
            {
                var plus = _whole.Plus[plane];
                for (var i = 0; i < means.Length; i++) plus += means[i] * _whole.By[plane][i];
                for (var y = 0; y < planes.Height; y++) foreach (ref var value in planes.Row(plane, y)) value += plus;
            }
        }

        [MethodImpl(Lanes.Hot)]
        private static void Add(Span<float> to, ReadOnlySpan<float> from, float by)
        {
            from = from[..to.Length];
            var wideTo = MemoryMarshal.Cast<float, Vector<float>>(to);
            var wideFrom = MemoryMarshal.Cast<float, Vector<float>>(from);
            var all = new Vector<float>(by);
            for (var i = 0; i < wideTo.Length; i++) wideTo[i] += wideFrom[i] * all;
            for (var i = wideTo.Length * Vector<float>.Count; i < to.Length; i++) to[i] += from[i] * by;
        }

        [MethodImpl(Lanes.Hot)]
        private static void Positive(Span<float> row)
        {
            foreach (ref var value in row) value = value > 0 ? value : 0;
        }

        /// <summary>
        /// The file: how many planes there are at a half, a quarter and an eighth of the size, how many blocks lie at the bottom, and then the strengths. For every
        /// plane there is a scale and its strengths as signed bytes, and after a mix what is added to each plane.
        /// </summary>
        public static Network Load()
        {
            using var stream = typeof(Subject).Assembly.GetManifestResourceStream("Kadr.Subject.bin")!;
            var file = new byte[stream.Length];
            stream.ReadExactly(file);
            var (half, quarter, eighth, at) = (file[0], file[1], file[2], 4);
            var network = new Network();
            (network._first, network._firstPlus) = (Strengths(half, 27), Numbers(half));
            network._half = Next(half, quarter, 2);
            network._fine = Next(quarter, quarter, 1);
            network._quarter = Next(quarter, eighth, 2);
            network._place = Strengths(eighth, 2);
            network._deep = new Block[file[3]];
            for (var i = 0; i < network._deep.Length; i++) network._deep[i] = Next(eighth, eighth, 1);
            network._whole = Mixing(eighth, eighth);
            network._back = Mixing(eighth, quarter);
            network._last = Next(quarter, quarter, 1);
            network._head = Mixing(quarter, 1);
            return network;

            Block Next(int from, int to, int step) => new(Strengths(from, 9), Mixing(from, to), step);

            Mix Mixing(int from, int to) => new(Strengths(to, from), Numbers(to));

            float[][] Strengths(int planes, int each)
            {
                var all = new float[planes][];
                foreach (ref var strengths in all.AsSpan())
                {
                    var scale = Number();
                    strengths = new float[each];
                    foreach (ref var strength in strengths.AsSpan()) strength = (sbyte)file[at++] * scale;
                }
                return all;
            }

            float[] Numbers(int count)
            {
                var all = new float[count];
                foreach (ref var number in all.AsSpan()) number = Number();
                return all;
            }

            float Number() => BinaryPrimitives.ReadSingleLittleEndian(file.AsSpan((at += 4) - 4));
        }
    }
}
