using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr.Documents;

/// <summary>
/// Tells which way up the text on a page is. Letters lie nearer to those before and after them than to those in other lines, which gives the direction of the lines. Then a small
/// neural network looks at short pieces of lines, each as it is and upside down, and says which of the two is upright. Its weights are in Upright.bin.
/// </summary>
/// <remarks>Up to the network there are only whole numbers, and in it every number is computed alone and in the same order, so the answer is the same on every processor.</remarks>
internal static class Upright
{
    public const int Looked = 1_000_000; // pixels of the page, enough for letters of 10 points on A4

    private const int Around = 16; // how far the light of the paper is measured from each pixel
    private const int Least = 5, Most = 110, Longest = 400; // pixels of a letter, and of a word whose letters have run together
    private const int Clear = 2; // times as much has to speak for one direction as for the other, or both are looked at
    private const double Enough = 12, Agree = 3, Each = 0.5; // when the network is believed
    private const int Tall = 24, Wide = 64; // of a piece as the network sees it
    private const int Pieces = 64; // the network looks at no more in one direction
    private const int Compared = 30_000_000; // pairs of letters: a page full of small print needs a tenth of that, and a narrow strip of dashes would take fifteen times as many

    private static readonly Lazy<Network> Loaded = new(Network.Load);

    /// <summary>How many quarter turns clockwise make the text upright; null when it cannot be told.</summary>
    public static int? Turns(Pixels page, CancellationToken ct) => Decide(See(page, ct));

    /// <summary>What speaks for lines across the page and what for lines down it, and what the network says to pieces of them. When the first is clear only one direction has pieces.</summary>
    internal readonly record struct Seen(long Along, long Down, float[] Across, float[] Aside, byte[] Pieces);

    internal static Seen See(Pixels page, CancellationToken ct, bool both = false)
    {
        var scale = Math.Min(1, Math.Sqrt(Looked / ((double)page.Width * page.Height)));
        var (pageWidth, pageHeight) = ((int)Math.Round(page.Width * scale), (int)Math.Round(page.Height * scale));
        if (Math.Min(pageWidth, pageHeight) < 2 * Around + 1) return new(0, 0, [], [], []);
        var grey = Grey(page, pageWidth, pageHeight, ct);
        ct.ThrowIfCancellationRequested();
        var letters = Letters(grey, pageWidth, pageHeight);
        ct.ThrowIfCancellationRequested();
        // The page as it is, and a quarter turn clockwise from that.
        var aside = new Box[letters.Count];
        for (var i = 0; i < aside.Length; i++)
        {
            var b = letters[i];
            aside[i] = new(pageHeight - b.Bottom, b.Left, pageHeight - b.Top, b.Right);
        }
        var asIs = letters.ToArray();
        var (next, nextAside) = (Neighbours(asIs, out var near), Neighbours(aside, out var nearAside));
        long along = 0, down = 0;
        // Both lists were put in order by Neighbours, so each letter is known by its place in the page.
        var other = new Dictionary<Box, int>(aside.Length);
        for (var i = 0; i < aside.Length; i++) other[new(aside[i].Top, pageHeight - aside[i].Right, aside[i].Bottom, pageHeight - aside[i].Left)] = nearAside[i];
        for (var i = 0; i < asIs.Length; i++)
        {
            var b = asIs[i];
            var (width, height) = (b.Right - b.Left, b.Bottom - b.Top);
            if (width >= 2 * height) along += Math.Min(width / height, 8);
            else if (height >= 2 * width && Math.Min(width, height) >= Least) down += Math.Min(height / width, 8);
            var (a, d) = (near[i], other[b]);
            if (a < d) along += 2;
            else if (d < a) down += 2;
        }
        ct.ThrowIfCancellationRequested();
        both |= Math.Max(along, down) < Clear * Math.Min(along, down);
        var pieces = both || along >= down ? Cut(asIs, next, grey, pageWidth, pageHeight, false) : [];
        var piecesAside = both || down > along ? Cut(aside, nextAside, grey, pageWidth, pageHeight, true) : [];
        return new(along, down, Weighed(pieces), Weighed(piecesAside), [.. pieces, .. piecesAside]);

        static float[] Weighed(byte[] pieces) => pieces.Length == 0 ? [] : Loaded.Value.Weigh(pieces);
    }

    /// <summary>
    /// The direction in which the pieces say more, as long as they agree. What has no way up gives opinions by chance, which add up to about the root of their squares.
    /// Rows of the same thing over and over agree without meaning much, so each piece must also say something on average.
    /// </summary>
    internal static int? Decide(Seen seen)
    {
        var ((across, chance), (aside, chanceAside)) = (Sum(seen.Across), Sum(seen.Aside));
        var turned = Math.Abs(aside) > Math.Abs(across);
        if (turned) (across, aside, chance) = (aside, across, chanceAside);
        if (Math.Abs(across) < Enough || Math.Abs(across) < 2 * Math.Abs(aside) || Math.Abs(across) < Each * (turned ? seen.Aside : seen.Across).Length || across * across < Agree * Agree * chance) return null;
        return (turned ? 1 : 0) + (across < 0 ? 2 : 0);

        static (double, double) Sum(float[] scores)
        {
            var (sum, squares) = (0d, 0d);
            foreach (var score in scores)
            {
                var some = Math.Clamp((double)score, -4, 4);
                (sum, squares) = (sum + some, squares + some * some);
            }
            return (sum, squares);
        }
    }

    /// <summary>Where a letter lies, or a few that run together. The right and the lower end are the first pixels beyond.</summary>
    private readonly record struct Box(int Left, int Top, int Right, int Bottom);

    /// <summary>The page in grey and no larger than it was. Each pixel is the mean of the area it covers.</summary>
    [MethodImpl(Lanes.Hot)]
    private static byte[] Grey(Pixels page, int width, int height, CancellationToken ct)
    {
        const int Bits = 8;
        var grey = GC.AllocateUninitializedArray<byte>(width * height);
        // For every column of the page, the one it goes to, and what share of it still does. The rest goes to the next.
        var (across, down) = (Shares(page.Width, width), Shares(page.Height, height));
        var (line, above, below) = (new int[width + 1], new int[width + 1], new int[width + 1]);
        var whole = (double)(1 << 2 * Bits) * page.Width / width * page.Height / height;
        var scale = (long)Math.Round((1L << 40) / (whole * 4));
        for (var y = 0; y < page.Height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            Array.Clear(line);
            var row = page.Rgba.AsSpan(y * page.Width * 4, page.Width * 4);
            for (var x = 0; x < across.Length; x++)
            {
                var value = row[x * 4] + 2 * row[x * 4 + 1] + row[x * 4 + 2];
                var (to, share) = across[x];
                line[to] += value * share;
                line[to + 1] += value * ((1 << Bits) - share);
            }
            var (into, part) = down[y];
            Add(above, line, part);
            Add(below, line, (1 << Bits) - part);
            if (y + 1 < page.Height && down[y + 1].To == into) continue;
            for (var x = 0; x < width; x++) grey[into * width + x] = (byte)Math.Min(255, above[x] * scale * (1 << Fewer) >> 40);
            (above, below) = (below, above);
            Array.Clear(below);
        }
        return grey;

        static (int To, int Share)[] Shares(int from, int to)
        {
            var shares = new (int, int)[from];
            for (var i = 0; i < from; i++)
            {
                // In parts of 1/256 of a pixel of the page, where it begins and where the next one of the small picture does.
                var into = (int)((long)i * to / from);
                var next = (int)((((long)(into + 1) * from << Bits) + to / 2) / to);
                shares[i] = (into, Math.Clamp(next - (i << Bits), 0, 1 << Bits));
            }
            return shares;
        }

        static void Add(Span<int> to, ReadOnlySpan<int> from, int share)
        {
            from = from[..to.Length];
            for (var x = 0; x < to.Length; x++) to[x] += (from[x] >> Fewer) * share;
        }
    }

    private const int Fewer = 6; // bits, so that the sums of a large page still fit

    /// <summary>What is darker than its surroundings, in pieces that hang together, without specks, long lines and pictures.</summary>
    [MethodImpl(Lanes.Hot)]
    private static List<Box> Letters(byte[] grey, int width, int height)
    {
        var sums = new int[width]; // of the rows around this one
        for (var y = 0; y < Around; y++) Add(sums, grey.AsSpan(y * width, width));
        var boxes = new List<(int Left, int Top, int Right, int Bottom, int Count)>();
        var parents = new List<int>();
        var (before, now) = (new List<(int From, int To, int Label)>(), new List<(int From, int To, int Label)>());
        for (var y = 0; y < height; y++)
        {
            if (y + Around < height) Add(sums, grey.AsSpan((y + Around) * width, width));
            if (y - Around - 1 >= 0) Subtract(sums, grey.AsSpan((y - Around - 1) * width, width));
            var rows = Math.Min(y + Around, height - 1) - Math.Max(y - Around, 0) + 1;
            var row = grey.AsSpan(y * width, width);
            (before, now) = (now, before);
            now.Clear();
            var sum = 0;
            for (var x = 0; x < Around; x++) sum += sums[x];
            var (start, above) = (-1, 0);
            for (var x = 0; x <= width; x++)
            {
                var ink = false;
                if (x < width)
                {
                    if (x + Around < width) sum += sums[x + Around];
                    if (x - Around - 1 >= 0) sum -= sums[x - Around - 1];
                    var count = rows * (Math.Min(x + Around, width - 1) - Math.Max(x - Around, 0) + 1);
                    // Darker by an eighth, and by a few steps where it is dark anyway.
                    ink = (row[x] + 4) * 8 * count < sum * 7;
                }
                if (ink == start >= 0) continue;
                if (ink)
                {
                    start = x;
                    continue;
                }
                // A run has ended. It belongs to those above that touch it, also at a corner.
                while (above < before.Count && before[above].To < start) above++;
                var label = -1;
                for (var i = above; i < before.Count && before[i].From <= x; i++)
                {
                    var root = Root(parents, before[i].Label);
                    if (label < 0) label = root;
                    else if (root != label)
                    {
                        var (one, two) = (boxes[label], boxes[root]);
                        parents[root] = label;
                        boxes[label] = (Math.Min(one.Left, two.Left), Math.Min(one.Top, two.Top), Math.Max(one.Right, two.Right), Math.Max(one.Bottom, two.Bottom), one.Count + two.Count);
                    }
                }
                if (label < 0)
                {
                    label = boxes.Count;
                    boxes.Add((start, y, x, y + 1, x - start));
                    parents.Add(label);
                }
                else
                {
                    var box = boxes[label];
                    boxes[label] = (Math.Min(box.Left, start), box.Top, Math.Max(box.Right, x), y + 1, box.Count + x - start);
                }
                now.Add((start, x, label));
                start = -1;
            }
        }
        var letters = new List<Box>();
        for (var i = 0; i < boxes.Count; i++)
        {
            if (parents[i] != i) continue;
            var (left, top, right, bottom, count) = boxes[i];
            var (small, large) = (Math.Min(right - left, bottom - top), Math.Max(right - left, bottom - top));
            if (large < Least || small > Most || large > Longest || small * 16 < large || small < 2 || count * 12 < small * large) continue;
            letters.Add(new(left, top, right, bottom));
        }
        return letters;
    }

    private static int Root(List<int> parents, int label)
    {
        while (parents[label] != label) label = parents[label] = parents[parents[label]];
        return label;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Add(Span<int> sums, ReadOnlySpan<byte> row)
    {
        for (var x = 0; x < sums.Length; x++) sums[x] += row[x];
    }

    [MethodImpl(Lanes.Hot)]
    private static void Subtract(Span<int> sums, ReadOnlySpan<byte> row)
    {
        for (var x = 0; x < sums.Length; x++) sums[x] -= row[x];
    }

    /// <summary>
    /// Puts the boxes in order from left to right and finds for each the nearest one to the right that is of about the same height and in the same line, or -1. The distance
    /// is to the nearer of the neighbours on both sides. Where that would take too long it is not a page of text, and nothing has a neighbour.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static int[] Neighbours(Box[] boxes, out int[] near)
    {
        Array.Sort(boxes, (a, b) => a.Left != b.Left ? a.Left - b.Left : a.Top - b.Top);
        var next = new int[boxes.Length];
        near = new int[boxes.Length];
        Array.Fill(near, int.MaxValue);
        var left = Compared;
        for (var i = 0; i < boxes.Length; i++)
        {
            var one = boxes[i];
            var height = one.Bottom - one.Top;
            var (best, least) = (-1, height + 1);
            for (var j = i + 1; j < boxes.Length && boxes[j].Left < one.Right + least; j++)
            {
                if (--left < 0)
                {
                    Array.Fill(next, -1);
                    Array.Fill(near, int.MaxValue);
                    return next;
                }
                var two = boxes[j];
                var tall = two.Bottom - two.Top;
                if (tall * 5 < height * 2 || height * 5 < tall * 2 || (Math.Min(one.Bottom, two.Bottom) - Math.Max(one.Top, two.Top)) * 2 < Math.Min(height, tall) || two.Right <= one.Right) continue;
                var gap = Math.Max(0, two.Left - one.Right);
                if (gap < least) (best, least) = (j, gap);
            }
            next[i] = best;
            if (best < 0) continue;
            near[i] = Math.Min(near[i], least);
            near[best] = Math.Min(near[best], least);
        }
        return next;
    }

    /// <summary>Cuts lines into pieces of a few letters, all brought to one size, and takes some from everywhere on the page.</summary>
    [MethodImpl(Lanes.Hot)]
    private static byte[] Cut(Box[] boxes, int[] next, byte[] grey, int width, int height, bool turned)
    {
        var pieces = new List<Box>();
        var used = new bool[boxes.Length];
        for (var i = 0; i < boxes.Length; i++)
        {
            for (var at = i; at >= 0 && !used[at];)
            {
                var piece = boxes[at];
                used[at] = true;
                for (at = next[at]; at >= 0 && !used[at]; at = next[at])
                {
                    var box = boxes[at];
                    var all = new Box(piece.Left, Math.Min(piece.Top, box.Top), Math.Max(piece.Right, box.Right), Math.Max(piece.Bottom, box.Bottom));
                    if (box.Left - piece.Right > (piece.Bottom - piece.Top) * 3 / 5 || (all.Right - all.Left) * 10 > (all.Bottom - all.Top) * 38) break;
                    piece = all;
                    used[at] = true;
                }
                var (wide, tall) = (piece.Right - piece.Left, piece.Bottom - piece.Top);
                if (tall < 6 || tall > Most || wide * 5 < tall * 7) continue;
                // Where letters have run together a piece can be long. It is cut into as many as fit.
                var count = Math.Clamp(wide / (tall * 3), 1, 8);
                for (var k = 0; k < count; k++) pieces.Add(new(piece.Left + wide * k / count, piece.Top, piece.Left + wide * (k + 1) / count, piece.Bottom));
            }
        }
        var taken = Math.Min(pieces.Count, Pieces);
        var (origin, right, below) = turned ? ((height - 1) * width, -width, 1) : (0, 1, width);
        var (across, down) = turned ? (height, width) : (width, height);
        var cut = new byte[taken * Tall * Wide];
        for (var i = 0; i < taken; i++) Bring(pieces[(int)((2L * i + 1) * pieces.Count / (2 * taken))], cut.AsSpan(i * Tall * Wide, Tall * Wide));
        return cut;

        // Four places are looked at for each pixel, with two times eight bits of a fraction. The piece takes three quarters of the height.
        void Bring(Box piece, Span<byte> to)
        {
            var step = ((piece.Bottom - piece.Top) * 4 << 16) / (3 * Tall); // 16 bits of a fraction
            Span<int> columns = stackalloc int[Wide * 2 * 2];
            var middle = (piece.Left + piece.Right << 15) - (1 << 15);
            for (var x = 0; x < Wide * 2; x++)
            {
                var at = Math.Clamp(middle + (x * 2 + 1 - Wide * 2) * (step >> 2), 0, across - 1 << 16);
                (columns[x * 2], columns[x * 2 + 1]) = (at >> 16, at >> 8 & 255);
            }
            middle = (piece.Top + piece.Bottom << 15) - (1 << 15);
            Span<int> values = stackalloc int[Wide], counts = stackalloc int[256];
            for (var y = 0; y < Tall; y++)
            {
                values.Clear();
                for (var half = 0; half < 2; half++)
                {
                    var at = Math.Clamp(middle + ((y * 2 + half) * 2 + 1 - Tall * 2) * (step >> 2), 0, down - 1 << 16);
                    var (row, part) = (at >> 16, at >> 8 & 255);
                    var (upper, lower) = (origin + row * below, origin + Math.Min(row + 1, down - 1) * below);
                    for (var x = 0; x < Wide * 2; x++)
                    {
                        var (column, share) = (columns[x * 2], columns[x * 2 + 1]);
                        var (one, two) = (column * right, Math.Min(column + 1, across - 1) * right);
                        values[x >> 1] += ((grey[upper + one] * (256 - share) + grey[upper + two] * share) * (256 - part) + (grey[lower + one] * (256 - share) + grey[lower + two] * share) * part) >> 8;
                    }
                }
                for (var x = 0; x < Wide; x++)
                {
                    var value = (byte)(values[x] >> 10);
                    to[y * Wide + x] = value;
                    counts[value]++;
                }
            }
            // The paper becomes zero and the ink 255.
            var (dark, light) = (Level(counts, to.Length / 50), Level(counts, to.Length * 4 / 5));
            var scale = (255 << 8) / Math.Max(light - dark, 1);
            foreach (ref var value in to) value = (byte)Math.Clamp((light - value) * scale >> 8, 0, 255);
        }

        static int Level(ReadOnlySpan<int> counts, int below)
        {
            var level = 0;
            for (var seen = counts[0]; seen <= below && level < 255; seen += counts[level]) level++;
            return level;
        }
    }

    /// <summary>Filters of 3×3 over all planes at once, some leaving out every other place, then a sum. Sixteen pieces go through it side by side, each as it is and upside down.</summary>
    private sealed class Network
    {
        private const int Lanes = 4, Together = Lanes * 4; // of eight numbers each

        private sealed record Layer(int From, int To, int Step, float[] By, float[] Plus);

        private Layer[] _layers = [];
        private float[] _last = [];

        /// <summary>For each piece how much more it looks upright than upside down.</summary>
        [MethodImpl(Codecs.Lanes.Hot)]
        public float[] Weigh(byte[] pieces)
        {
            var result = new float[pieces.Length / (Tall * Wide)];
            // Memory for all that is seen on the way, each picture with a rim of zeros.
            var input = new Vector256<float>[(Tall + 2) * (Wide + 2) * Lanes];
            var made = new Vector256<float>[_layers.Length][];
            var (width, height) = (Wide, Tall);
            for (var i = 0; i < made.Length; i++)
            {
                (width, height) = (width / _layers[i].Step, height / _layers[i].Step);
                made[i] = new Vector256<float>[_layers[i].To * (width + 2) * (height + 2) * Lanes];
            }
            Span<float> sums = stackalloc float[Lanes * 8];
            for (var first = 0; first < result.Length; first += Together)
            {
                var some = Math.Min(Together, result.Length - first);
                var numbers = MemoryMarshal.Cast<Vector256<float>, float>(input.AsSpan());
                numbers.Clear();
                for (var i = 0; i < some; i++)
                    for (var y = 0; y < Tall; y++)
                    {
                        var row = pieces.AsSpan(((first + i) * Tall + y) * Wide, Wide);
                        for (var x = 0; x < Wide; x++)
                        {
                            var value = row[x] / 128f;
                            numbers[((y + 1) * (Wide + 2) + x + 1) * Lanes * 8 + i] = value;
                            numbers[((Tall - y) * (Wide + 2) + Wide - x) * Lanes * 8 + Together + i] = value;
                        }
                    }
                (width, height) = (Wide, Tall);
                for (var i = 0; i < made.Length; i++)
                {
                    Filter(i == 0 ? input : made[i - 1], width, height, _layers[i], made[i]);
                    (width, height) = (width / _layers[i].Step, height / _layers[i].Step);
                }
                sums.Clear();
                numbers = MemoryMarshal.Cast<Vector256<float>, float>(made[^1].AsSpan());
                for (var i = 0; i < _last.Length; i++)
                    for (var x = 0; x < width; x++)
                    {
                        var cell = numbers.Slice((((i / height * (height + 2)) + i % height + 1) * (width + 2) + x + 1) * sums.Length, sums.Length);
                        for (var k = 0; k < sums.Length; k++) sums[k] += cell[k] * _last[i];
                    }
                for (var i = 0; i < some; i++) result[first + i] = sums[i] - sums[Together + i];
            }
            return result;
        }

        [MethodImpl(Codecs.Lanes.Hot)]
        private static void Filter(ReadOnlySpan<Vector256<float>> values, int width, int height, Layer layer, Span<Vector256<float>> made)
        {
            var (across, down) = (width / layer.Step, height / layer.Step);
            // Where the numbers for one place lie, counted from that place in the first plane.
            var places = new int[layer.From * 9];
            for (var i = 0; i < places.Length; i++) places[i] = ((i / 9 * (height + 2) + i / 3 % 3 - 1) * (width + 2) + i % 3 - 1) * Lanes;
            for (var plane = 0; plane < layer.To; plane++)
            {
                var strengths = layer.By.AsSpan(plane * places.Length, places.Length);
                for (var y = 0; y < down; y++)
                    for (var x = 0; x < across; x++)
                    {
                        var at = ((y * layer.Step + 1) * (width + 2) + x * layer.Step + 1) * Lanes;
                        var a = Vector256.Create(layer.Plus[plane]);
                        var (b, c, d) = (a, a, a);
                        for (var i = 0; i < places.Length; i++)
                        {
                            var by = Vector256.Create(strengths[i]);
                            var from = values.Slice(at + places[i], Lanes);
                            a += from[0] * by;
                            b += from[1] * by;
                            c += from[2] * by;
                            d += from[3] * by;
                        }
                        var to = made.Slice(((plane * (down + 2) + y + 1) * (across + 2) + x + 1) * Lanes, Lanes);
                        (to[0], to[1], to[2], to[3]) = (Positive(a), Positive(b), Positive(c), Positive(d));
                    }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> Positive(Vector256<float> value) => Vector256.GreaterThan(value, Vector256<float>.Zero) & value;

        /// <summary>
        /// The file: how many layers there are, and for each how many planes it makes and how many places it steps. Then for every plane a scale, its strengths as signed bytes
        /// and what is added, and at the end a scale and the strengths of the sum.
        /// </summary>
        public static Network Load()
        {
            using var stream = typeof(Upright).Assembly.GetManifestResourceStream("Kadr.Upright.bin")!;
            var file = new byte[stream.Length];
            stream.ReadExactly(file);
            var at = 1 + file[0] * 2;
            var network = new Network { _layers = new Layer[file[0]] };
            var (from, height) = (1, Tall);
            for (var i = 0; i < network._layers.Length; i++)
            {
                var (to, step) = (file[1 + i * 2], file[2 + i * 2]);
                var (by, plus) = (new float[to * from * 9], new float[to]);
                for (var plane = 0; plane < to; plane++)
                {
                    Strengths(by.AsSpan(plane * from * 9, from * 9));
                    plus[plane] = Number();
                }
                network._layers[i] = new(from, to, step, by, plus);
                (from, height) = (to, height / step);
            }
            network._last = new float[from * height];
            Strengths(network._last);
            return network;

            void Strengths(Span<float> strengths)
            {
                var scale = Number();
                foreach (ref var strength in strengths) strength = (sbyte)file[at++] * scale;
            }

            float Number() => BinaryPrimitives.ReadSingleLittleEndian(file.AsSpan((at += 4) - 4));
        }
    }
}
