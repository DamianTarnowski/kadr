using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr.Documents;

/// <summary>
/// Says how likely each candidate is a sheet, above zero when more likely than not. A first network goes through all of them, a second one takes a closer look at the best: at each side
/// alone, at what lies beyond it, and at the other candidates around it and inside. Their numbers are in Page.bin and were learned by eng/train_page.py.
/// </summary>
/// <remarks>The sums are always made in the same four parts, so that the answer is the same on every processor.</remarks>
internal static class PageJudge
{
    private const int Most = 48; // candidates that get a closer look
    public const int Sides = 20, Mixed = 16, Around = 4; // numbers seen along a side, what is made of them, and numbers about the other candidates
    public const int Together = 2 * Mixed + PageFinder.Features + Around;

    private static readonly Lazy<Network> Loaded = new(Network.Load);

    /// <summary>The best candidates with their scores.</summary>
    public static List<PageFinder.Candidate> Judged(PageFinder.Edges picture, CancellationToken ct)
    {
        var kept = Kept(picture, ct);
        Span<float> sides = stackalloc float[4 * Sides], around = stackalloc float[Around];
        var scores = new float[kept.Count];
        for (var i = 0; i < kept.Count; i++)
        {
            Look(picture, kept[i], sides);
            Compare(kept, i, around);
            scores[i] = Loaded.Value.Second(sides, kept[i].Seen, around);
        }
        for (var i = 0; i < kept.Count; i++) kept[i].Score = scores[i];
        return kept;
    }

    /// <summary>Those the first network likes most, the best first.</summary>
    public static List<PageFinder.Candidate> Kept(PageFinder.Edges picture, CancellationToken ct)
    {
        var kept = new List<PageFinder.Candidate>(Most + 1);
        var network = Loaded.Value;
        foreach (var candidate in PageFinder.Candidates(picture, ct))
        {
            candidate.Score = network.First(candidate.Seen);
            if (kept.Count == Most && !(candidate.Score > kept[^1].Score)) continue;
            var at = kept.Count;
            while (at > 0 && candidate.Score > kept[at - 1].Score) at--;
            kept.Insert(at, candidate.Copy());
            if (kept.Count > Most) kept.RemoveAt(Most);
        }
        return kept;
    }

    /// <summary>What is seen along each side.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void Look(PageFinder.Edges picture, PageFinder.Candidate candidate, Span<float> seen)
    {
        var (quad, open) = (candidate.Quad, candidate.Open);
        var view = new Perspective(quad);
        Span<PageFinder.Strip> strips = stackalloc PageFinder.Strip[4];
        Span<double> length = stackalloc double[4];
        double round = 0;
        for (var i = 0; i < 4; i++)
        {
            strips[i] = candidate.Side(i).Between(quad[i], quad[i + 1]);
            var (x, y) = (quad[i + 1].X - quad[i].X, quad[i + 1].Y - quad[i].Y);
            round += length[i] = Math.Sqrt(x * x + y * y);
        }
        seen.Clear();
        for (var i = 0; i < 4; i++)
        {
            var side = seen.Slice(i * Sides, Sides);
            side[19] = (float)(length[i] / round);
            if ((open >> i & 1) != 0)
            {
                side[14] = 1;
                continue;
            }
            var s = strips[i];
            var (edge, visible) = candidate.Side(i).Along(quad[i], quad[i + 1]);
            side[0] = edge;
            side[1] = candidate.Side(i).Weakest(quad[i], quad[i + 1]);
            side[2] = visible;
            side[3] = Math.Min(s.Before, s.After);
            side[4] = Math.Max(s.Before, s.After);
            // The sides next to this one, beyond it.
            var before = (open >> (i + 3 & 3) & 1) != 0 ? 0.15f : strips[i + 3 & 3].After;
            var after = (open >> (i + 1 & 3) & 1) != 0 ? 0.15f : strips[i + 1 & 3].Before;
            side[5] = Math.Min(before, after);
            side[6] = Math.Max(before, after);
            side[7] = s.GoesOn;
            float red = s.InRed - s.OutRed, green = s.InGreen - s.OutGreen, blue = s.InBlue - s.OutBlue;
            var step = MathF.Sqrt(red * red + green * green + blue * blue);
            side[8] = step / (step + 20);
            var light = (red + green + blue) / 3;
            side[9] = light / (Math.Abs(light) + 15);
            side[10] = Math.Min(1, s.Tint);
            side[11] = s.RoughIn / (s.RoughIn + 4);
            side[12] = s.RoughOut / (s.RoughOut + 4);
            side[13] = s.Cross;
            Outside(picture, view, i, candidate.Seen, s, side[15..19]);
        }
    }

    /// <summary>A strip beyond a side, a sixth of the sheet wide: how much of it is in the photo, how far its colour and its light are from those of the paper, and how much has print on it.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Outside(PageFinder.Edges picture, Perspective view, int i, ReadOnlySpan<float> all, PageFinder.Strip side, Span<float> seen)
    {
        const int Points = 8;
        var paper = Math.Max(1, (side.InRed + side.InGreen + side.InBlue) / 3);
        float off = 0, light = 0, print = 0;
        var inside = 0;
        for (var j = 0; j < 2 * Points; j++)
        {
            double along = (j % Points + 0.5) / Points, away = j < Points ? 0.08 : 0.15;
            var (x, y) = i switch { 0 => view[along, -away], 1 => view[1 + away, along], 2 => view[along, 1 + away], _ => view[-away, along] };
            if (!(x >= 0 && y >= 0 && x <= picture.Width - 1 && y <= picture.Height - 1)) continue;
            inside++;
            var cell = picture.Cells[(int)y / 8 * picture.Across + (int)x / 8];
            var own = Math.Max(1, (cell.Red + cell.Green + cell.Blue) / 3);
            off += Math.Min(0.5f, Math.Abs(cell.Red / own - side.InRed / paper) + Math.Abs(cell.Green / own - side.InGreen / paper) + Math.Abs(cell.Blue / own - side.InBlue / paper));
            light += Math.Min(2, own / paper);
            if (1 - cell.Darkest / own > 0.12f) print++;
        }
        seen[0] = inside / (2f * Points);
        seen[1] = inside == 0 ? 0.2f : off / inside;
        seen[2] = inside == 0 ? 0.7f : light / inside;
        seen[3] = inside == 0 ? 0.2f : print / inside;
    }

    /// <summary>The score of the first network, how far it is from the best, and how much better or worse the best candidate is that has this one inside, and the best one inside this one.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void Compare(List<PageFinder.Candidate> all, int which, Span<float> seen)
    {
        var one = all[which];
        float larger = -10, smaller = -10;
        var area = one.Quad.Area;
        foreach (var other in all)
        {
            var its = other.Quad.Area;
            if (its > 1.1 * area && Holds(other.Quad, one.Quad)) larger = Math.Max(larger, other.Score - one.Score);
            else if (area > 1.1 * its && Holds(one.Quad, other.Quad)) smaller = Math.Max(smaller, other.Score - one.Score);
        }
        seen[0] = Math.Clamp(one.Score, -20, 20) / 10;
        seen[1] = Math.Min(20, all[0].Score - one.Score) / 10;
        seen[2] = Math.Min(10, larger) / 10;
        seen[3] = Math.Min(10, smaller) / 10;

        // Whether the other lies within, give or take a few pixels.
        static bool Holds(Quad quad, Quad other)
        {
            for (var i = 0; i < 4; i++)
            {
                Spot a = quad[i], b = quad[i + 1];
                var (dx, dy) = (b.X - a.X, b.Y - a.Y);
                var room = -6 * Math.Sqrt(dx * dx + dy * dy);
                for (var j = 0; j < 4; j++) if (dx * (other[j].Y - a.Y) - dy * (other[j].X - a.X) < room) return false;
            }
            return true;
        }
    }

    private sealed class Network
    {
        private const int FirstRows = 12, SecondRows = 24;
        private readonly float[] _first, _sides, _second;

        public Network(ReadOnlySpan<float> numbers)
        {
            _first = numbers[..(PageFinder.Features + FirstRows * (PageFinder.Features + 1))].ToArray();
            _sides = numbers.Slice(_first.Length, Mixed * Sides).ToArray();
            _second = numbers.Slice(_first.Length + _sides.Length, Together + SecondRows * (Together + 1)).ToArray();
        }

        public static Network Load()
        {
            using var stream = typeof(PageJudge).Assembly.GetManifestResourceStream("Kadr.Sheet.bin")!;
            var file = new byte[stream.Length];
            stream.ReadExactly(file);
            var numbers = new float[file.Length / 4];
            for (var i = 0; i < numbers.Length; i++) numbers[i] = BinaryPrimitives.ReadSingleLittleEndian(file.AsSpan(i * 4));
            return new(numbers);
        }

        public float First(ReadOnlySpan<float> seen) => Mix(_first, seen);

        /// <summary>Every side goes through the same mixture, and of the four results the sum and the largest count.</summary>
        [MethodImpl(Lanes.Hot)]
        public float Second(ReadOnlySpan<float> sides, ReadOnlySpan<float> seen, ReadOnlySpan<float> around)
        {
            Span<float> all = stackalloc float[Together];
            all.Clear();
            for (var i = 0; i < 4; i++)
                for (var row = 0; row < Mixed; row++)
                {
                    var made = Math.Max(0, Sum(_sides.AsSpan(row * Sides, Sides), sides.Slice(i * Sides, Sides)));
                    all[row] += made;
                    all[Mixed + row] = Math.Max(all[Mixed + row], made);
                }
            seen.CopyTo(all[(2 * Mixed)..]);
            around.CopyTo(all[(2 * Mixed + PageFinder.Features)..]);
            return Mix(_second, all);
        }

        /// <summary>What each number adds by itself, and then in each row a mixture of them, followed by what it adds where it is above zero.</summary>
        [MethodImpl(Lanes.Hot)]
        private static float Mix(float[] numbers, ReadOnlySpan<float> seen)
        {
            var score = Sum(numbers.AsSpan(0, seen.Length), seen);
            for (var row = seen.Length; row < numbers.Length; row += seen.Length + 1)
            {
                var sum = Sum(numbers.AsSpan(row, seen.Length), seen);
                if (sum > 0) score += sum * numbers[row + seen.Length];
            }
            return score;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Sum(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        {
            var one = MemoryMarshal.Cast<float, Vector128<float>>(a);
            var other = MemoryMarshal.Cast<float, Vector128<float>>(b);
            var sum = Vector128<float>.Zero;
            for (var i = 0; i < one.Length && i < other.Length; i++) sum += one[i] * other[i];
            return sum[0] + sum[1] + (sum[2] + sum[3]);
        }
    }
}
