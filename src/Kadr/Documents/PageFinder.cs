using System.Runtime.CompilerServices;
using Kadr.Codecs;

namespace Kadr.Documents;

/// <summary>Four corners in pixels, going round from the upper left one.</summary>
internal readonly record struct Quad(Spot A, Spot B, Spot C, Spot D)
{
    public Spot this[int i] => (i & 3) switch { 0 => A, 1 => B, 2 => C, _ => D };

    public double Area => ((A.X - C.X) * (B.Y - D.Y) - (B.X - D.X) * (A.Y - C.Y)) / 2;

    /// <summary>Whether every corner turns the same way, by more than a share of the area. At zero the corners may lie on one line.</summary>
    public bool Turns(double share)
    {
        var least = Math.Max(0, share * Area);
        for (var i = 0; i < 4; i++)
        {
            Spot a = this[i], b = this[i + 1], c = this[i + 2];
            if (!((b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X) > least)) return false;
        }
        return true;
    }

    /// <summary>Something that can be laid flat.</summary>
    public bool Sound => Turns(0.02);
}

internal readonly record struct Spot(double X, double Y);

/// <summary>
/// Finds a sheet of paper in a photo. In a small picture edges vote for straight lines. Every four lines that could be the sides of a sheet are compared by
/// what is seen along them: an edge from corner to corner that does not go on beyond, plain paper inside and something else outside, see <see cref="PageJudge"/>.
/// The four of the best one are then measured again in a larger picture. Only sums, products, quotients and square roots are used, so the answer is the same on every processor.
/// </summary>
internal static class PageFinder
{
    private const int Side = 400; // of the small picture
    private const int Angles = 180, MostLines = 44, MostAlike = 15, MostOuter = 10;

    /// <summary>The sheet, in pixels of the picture, or null when none is seen clearly enough. "Doubt" tells that there may be one which is only a part of the photo, or several.</summary>
    public static Quad? Find(Pixels picture, out bool doubt, CancellationToken ct)
    {
        doubt = false;
        if (Math.Min(picture.Width, picture.Height) < 40) return null;
        var scale = Math.Min(1, Side / (double)Math.Max(picture.Width, picture.Height));
        var (width, height) = ((int)Math.Round(picture.Width * scale), (int)Math.Round(picture.Height * scale));
        if (Math.Min(width, height) < 40) return null;
        var small = new Edges(scale == 1 ? picture : Resizer.Resize(picture, new(0, 0, picture.Width, picture.Height), picture.Width, picture.Height, width, height, ct));
        var likely = PageJudge.Judged(small, ct);
        likely.RemoveAll(one => one.Score <= Maybe);
        var best = likely.MaxBy(one => one.Score);
        // Something small in a photo of a sheet is more often a stamp or a table on it than the sheet, and to cut that out would throw the rest away.
        if (best is null || best.Score <= (Covered(best.Quad) < 0.1 * width * height ? SureOfSmall : Sure))
        {
            doubt = likely.Exists(one => Covered(one.Quad) < 0.8 * width * height);
            return null;
        }
        var (sheet, ends) = (best.Quad, best.Open);
        // Of several that differ by little, one side of which is only half on an edge, the one that lies on edges all round.
        var clearest = best.Score + 3 * Clear(best);
        foreach (var one in likely)
            if (Alike(one, best) && one.Score + 3 * Clear(one) is var its && its > clearest) (sheet, clearest) = (one.Quad, its);
        // With two sheets side by side, one alone would be half of what was meant.
        doubt = likely.Exists(one => Apart(sheet, one.Quad));
        if (doubt) return null;
        double back = picture.Width / (double)width, backY = picture.Height / (double)height;
        var found = PageEdges.Refine(picture, new(Large(sheet.A), Large(sheet.B), Large(sheet.C), Large(sheet.D)), ends, 3.2 * back + 2);
        if ((ends == 0 ? found : Sheet.Complete(found, ends, picture.Width, picture.Height)) is { Sound: true } page) return page;
        doubt = true;
        return null;

        Spot Large(Spot s) => new((s.X + 0.5) * back - 0.5, (s.Y + 0.5) * backY - 0.5);

        static float Clear(Candidate one)
        {
            var least = 1f;
            for (var i = 0; i < 4; i++) if ((one.Open >> i & 1) == 0) least = Math.Min(least, one.Side(i).Along(one.Quad[i], one.Quad[i + 1]).Edge);
            return least;
        }

        // Which corner comes first may differ, unless a side is open and has its place.
        static bool Alike(Candidate one, Candidate other)
        {
            if (one.Open != other.Open) return false;
            for (var turn = 0; turn < (one.Open == 0 ? 4 : 1); turn++)
            {
                double most = 0;
                for (var i = 0; i < 4; i++) most = Math.Max(most, Math.Abs(one.Quad[i + turn].X - other.Quad[i].X) + Math.Abs(one.Quad[i + turn].Y - other.Quad[i].Y));
                if (most <= 24) return true;
            }
            return false;
        }

        static bool Apart(Quad one, Quad other)
        {
            var (a, b) = (new Perspective(one).Back(Middle(other).X, Middle(other).Y), new Perspective(other).Back(Middle(one).X, Middle(one).Y));
            return a is not { X: > 0 and < 1, Y: > 0 and < 1 } && b is not { X: > 0 and < 1, Y: > 0 and < 1 };
        }

        static double Covered(Quad q) => Math.Abs((q.C.X - q.A.X) * (q.D.Y - q.B.Y) - (q.C.Y - q.A.Y) * (q.D.X - q.B.X)) / 2;

        static Spot Middle(Quad q) => new((q.A.X + q.B.X + q.C.X + q.D.X) / 4, (q.A.Y + q.B.Y + q.C.Y + q.D.Y) / 4);
    }

    public const int Features = 28;
    private const float Sure = 0.5f, SureOfSmall = 1.5f, Maybe = -2; // scores from which there is a sheet, from which there is one that covers less than a tenth of the photo, and from which there may be another
    private const double Beyond = 0.15;

    /// <summary>
    /// Every four lines that could be a sheet, with what is seen along them. A sheet may reach out of the photo at one end or at two opposite ones. The border of the photo
    /// then stands in for the side that is missing, and its number, from 0 to 3, has a bit in "open". What is seen is only good until the next one.
    /// </summary>
    public static IEnumerable<Candidate> Candidates(Edges picture, CancellationToken ct)
    {
        var lines = Lines(picture);
        ct.ThrowIfCancellationRequested();
        var real = lines.Count;
        double w = picture.Width, h = picture.Height;
        lines.AddRange([new(1, 0, 0), new(1, 0, w - 1), new(0, 1, 0), new(0, 1, h - 1)]);
        var tracks = lines.ConvertAll(line => new Track(picture, line));
        // Two lines that could be opposite sides.
        var pairs = new List<(int One, int Two)>();
        for (var i = 0; i < lines.Count; i++)
            for (var j = i + 1; j < lines.Count; j++)
                if (Math.Abs(lines[i].X * lines[j].Y - lines[i].Y * lines[j].X) < 0.5) pairs.Add((i, j));
        // Where each line meets each other one, if that can be a corner.
        var (all, meets) = (lines.Count, new Spot?[lines.Count * lines.Count]);
        for (var i = 0; i < all; i++)
            for (var j = 0; j < all; j++)
                if (Across(lines[i], lines[j]) && Meet(lines[i], lines[j]) is { } corner && Inside(corner)) meets[i * all + j] = corner;
        var found = new Candidate();
        for (var p = 0; p < pairs.Count; p++)
        {
            ct.ThrowIfCancellationRequested();
            var (a, c) = pairs[p];
            for (var q = p + 1; q < pairs.Count; q++)
            {
                var (b, d) = pairs[q];
                if (a == b || a == d || c == b || c == d) continue;
                if (c >= real && d >= real) continue; // at most one pair has the border in it, and the border comes last
                // Round the quad: a, b, c, d.
                if (meets[d * all + a] is not { } one || meets[a * all + b] is not { } two || meets[b * all + c] is not { } three || meets[c * all + d] is not { } four) continue;
                var quad = new Quad(one, two, three, four);
                Track ta = tracks[a], tb = tracks[b], tc = tracks[c], td = tracks[d];
                var area = quad.Area;
                var open = Open(a, b, c, d);
                if (area < 0) (quad, open, ta, tb, tc, td, area) = (new(one, four, three, two), Open(d, c, b, a), tracks[d], tracks[c], tracks[b], tracks[a], -area);
                if (area < 0.05 * w * h || !quad.Turns(0)) continue;
                (found.Quad, found.Open, found.A, found.B, found.C, found.D) = (quad, open, ta, tb, tc, td);
                if (Look(found, area, picture)) yield return found;
            }
        }

        int Open(int a, int b, int c, int d) => (a >= real ? 1 : 0) | (b >= real ? 2 : 0) | (c >= real ? 4 : 0) | (d >= real ? 8 : 0);
        // A corner may be outside of the photo, though not far.
        bool Inside(Spot s) => s.X > -Beyond * w && s.Y > -Beyond * h && s.X < (1 + Beyond) * w && s.Y < (1 + Beyond) * h;
        static bool Across(Line a, Line b) => Math.Abs(a.X * b.X + a.Y * b.Y) < 0.6;
    }

    /// <summary>Four lines that could be a sheet, and what is seen along them.</summary>
    internal sealed class Candidate
    {
        public Quad Quad;
        public int Open;
        public Track A = null!, B = null!, C = null!, D = null!; // the lines, each from a corner to the next
        public readonly float[] Seen = new float[Features];
        public float Score;

        public Track Side(int i) => (i & 3) switch { 0 => A, 1 => B, 2 => C, _ => D };

        public Candidate Copy()
        {
            var copy = new Candidate { Quad = Quad, Open = Open, A = A, B = B, C = C, D = D, Score = Score };
            Seen.CopyTo(copy.Seen, 0);
            return copy;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static bool Look(Candidate found, double area, Edges picture)
    {
        var (quad, open) = (found.Quad, found.Open);
        Span<float> seen = found.Seen;
        Span<double> length = stackalloc double[4];
        double round = 0;
        for (var i = 0; i < 4; i++)
        {
            Spot from = quad[i], to = quad[i + 1];
            length[i] = Math.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Y - from.Y) * (to.Y - from.Y));
            if ((open >> i & 1) == 0) round += length[i];
            if (length[i] < 0.08 * Math.Max(picture.Width, picture.Height)) return false;
        }
        float least = 1, second = 1, sum = 0, whole = 1;
        for (var i = 0; i < 4; i++)
        {
            if ((open >> i & 1) != 0) continue;
            var (edge, visible) = found.Side(i).Along(quad[i], quad[i + 1]);
            if (edge < 0.35f || visible < 0.3f) return false;
            whole = Math.Min(whole, visible);
            sum += edge * (float)(length[i] / round);
            if (edge < least) (least, second) = (edge, least);
            else if (edge < second) second = edge;
        }
        if (sum < 0.55f) return false;
        Span<Strip> strips = stackalloc Strip[4];
        for (var i = 0; i < 4; i++) strips[i] = found.Side(i).Between(quad[i], quad[i + 1]);
        // A side that is the border of the photo tells only what paper looks like there.
        var ends = open == 0 ? 0 : (open & open - 1) == 0 ? 1 : 2;
        float goesOn = 0, mostOn = 0, beyond = 0, rough = 0, roughOut = 0, step = 0, leastStep = 1000, darker = 1000, red = 0, green = 0, blue = 0;
        for (var i = 0; i < 4; i++)
        {
            var s = strips[i];
            rough += s.RoughIn / 4;
            (red, green, blue) = (red + s.InRed / 4, green + s.InGreen / 4, blue + s.InBlue / 4);
            if ((open >> i & 1) != 0) continue;
            beyond += s.Beyond / (4 - ends);
            roughOut += s.RoughOut / (4 - ends);
            goesOn += s.GoesOn / (4 - ends);
            mostOn = Math.Max(mostOn, s.GoesOn);
            var difference = MathF.Sqrt(Square(s.InRed - s.OutRed) + Square(s.InGreen - s.OutGreen) + Square(s.InBlue - s.OutBlue));
            step += difference / (4 - ends);
            leastStep = Math.Min(leastStep, difference);
            darker = Math.Min(darker, (s.InRed + s.InGreen + s.InBlue - s.OutRed - s.OutGreen - s.OutBlue) / 3);
        }
        var light = Math.Max(1, (red + green + blue) / 3);
        // Where a shadow or a fold passes for the end of the sheet, the sides next to it go on beyond.
        float on = 0, onAlike = 0, cross = 0;
        for (var i = 0; i < 4; i++)
        {
            if ((open >> i & 1) != 0) continue;
            Strip s = strips[i], before = strips[i + 3 & 3], after = strips[i + 1 & 3];
            cross = Math.Max(cross, s.Cross);
            if ((open >> (i + 3 & 3) & 1) != 0 || (open >> (i + 1 & 3) & 1) != 0) continue;
            var both = Math.Min(before.After, after.Before);
            on = Math.Max(on, both);
            onAlike = Math.Max(onAlike, both * Math.Max(0, 1 - s.Tint / 0.15f));
        }
        // How much the four sides differ in colour, and how much in light.
        float spread = 0, lights = 0;
        for (var i = 0; i < 4; i++)
        {
            var s = strips[i];
            var own = Math.Max(1, (s.InRed + s.InGreen + s.InBlue) / 3);
            spread = Math.Max(spread, Math.Abs(s.InRed / own - red / light) + Math.Abs(s.InGreen / own - green / light) + Math.Abs(s.InBlue / own - blue / light));
            lights = Math.Max(lights, Math.Abs(own / light - 1));
        }
        var (one, two) = (Math.Max(length[0], length[2]) / Math.Min(length[0], length[2]), Math.Max(length[1], length[3]) / Math.Min(length[1], length[3]));
        var (wide, high) = (length[0] + length[2], length[1] + length[3]);
        seen[0] = least;
        seen[1] = sum;
        seen[2] = beyond;
        seen[3] = second;
        seen[4] = rough / (rough + 4);
        seen[5] = step / (step + 20);
        seen[6] = leastStep / (leastStep + 10);
        seen[7] = darker / (Math.Abs(darker) + 15);
        seen[8] = spread;
        seen[9] = lights;
        seen[10] = (Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue))) / light;
        seen[11] = light / picture.Bright;
        seen[12] = (float)Math.Sqrt(area / ((double)picture.Width * picture.Height));
        seen[13] = (float)Math.Max(one, two) - 1;
        seen[14] = roughOut / (roughOut + 4);
        seen[15] = ends == 1 ? 1 : 0;
        seen[16] = ends == 2 ? 1 : 0;
        seen[17] = whole;
        seen[18] = (float)(Math.Min(wide, high) / Math.Max(wide, high));
        seen[19] = goesOn;
        seen[20] = mostOn;
        Within(quad, picture, red, green, blue, seen[21..24]);
        seen[24] = on;
        seen[25] = onAlike;
        seen[26] = cross;
        seen[27] = 1;
        return true;

        static float Square(float x) => x * x;
    }

    /// <summary>How much of the inside is of the colour the sides have, how much of it has something printed on it, and how strong the print is.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Within(Quad quad, Edges picture, float red, float green, float blue, Span<float> seen)
    {
        const int Points = 6;
        var light = Math.Max(1, (red + green + blue) / 3);
        float alike = 0, printed = 0, strength = 0;
        var all = 0;
        for (var j = 0; j < Points; j++)
            for (var i = 0; i < Points; i++)
            {
                double u = (i + 0.5) / Points, v = (j + 0.5) / Points;
                var x = (quad.A.X * (1 - u) + quad.B.X * u) * (1 - v) + (quad.D.X * (1 - u) + quad.C.X * u) * v;
                var y = (quad.A.Y * (1 - u) + quad.B.Y * u) * (1 - v) + (quad.D.Y * (1 - u) + quad.C.Y * u) * v;
                if (x < 0 || y < 0 || x > picture.Width - 1 || y > picture.Height - 1) continue;
                all++;
                var cell = picture.Cells[(int)y / 8 * picture.Across + (int)x / 8];
                var own = Math.Max(1, (cell.Red + cell.Green + cell.Blue) / 3);
                var off = Math.Abs(cell.Red / own - red / light) + Math.Abs(cell.Green / own - green / light) + Math.Abs(cell.Blue / own - blue / light);
                if (off < 0.12f && own > 0.55f * light && own < 1.5f * light) alike++;
                var print = 1 - cell.Darkest / own;
                if (print > 0.12f) printed++;
                strength += print;
            }
        all = Math.Max(all, 1);
        seen[0] = alike / all;
        seen[1] = printed / all;
        seen[2] = strength / all;
    }

    private static Spot? Meet(Line a, Line b)
    {
        var across = a.X * b.Y - a.Y * b.X;
        if (Math.Abs(across) < 0.1) return null;
        return new((a.At * b.Y - b.At * a.Y) / across, (b.At * a.X - a.At * b.X) / across);
    }

    /// <summary>The lines most edges lie on, each fitted to its own edges.</summary>
    [MethodImpl(Lanes.Hot)]
    public static List<Line> Lines(Edges picture)
    {
        // Directions of the normals over half a turn. Taken from squares and roots, because sines differ between systems in their last bits.
        Span<double> xs = stackalloc double[Angles], ys = stackalloc double[Angles];
        for (var i = 0; i < Angles; i++)
        {
            // An eighth of a turn is 45 steps, on each of which the tangent of half the angle grows evenly.
            var t = i % 45 / 45d * (Math.Sqrt(2) - 1);
            var (x, y) = ((1 - t * t) / (1 + t * t), 2 * t / (1 + t * t));
            var half = Math.Sqrt(0.5);
            (xs[i], ys[i]) = (i / 45) switch { 0 => (x, y), 1 => ((x - y) * half, (x + y) * half), 2 => (-y, x), _ => (-(x + y) * half, (x - y) * half) };
        }
        var (width, height) = (picture.Width, picture.Height);
        var reach = (int)Math.Sqrt(width * width + height * height) + 2;
        var votes = new int[Angles * reach * 2];
        for (var y = 2; y < height - 2; y++)
            for (var x = 2; x < width - 2; x++)
            {
                var at = y * width + x;
                var weight = picture.Peak[at];
                if (weight == 0) continue;
                double gx = picture.X[at], gy = picture.Y[at];
                var angle = Direction(gx, gy, xs, ys);
                for (var k = -3; k <= 3; k++)
                {
                    var a = angle + k;
                    a = a < 0 ? a + Angles : a >= Angles ? a - Angles : a;
                    var row = (int)(x * xs[a] + y * ys[a] + reach + 0.5);
                    votes[a * reach * 2 + row] += weight;
                }
            }
        // Neighbouring distances belong together: an edge is seldom exactly straight.
        var peaks = new List<(int Votes, int Angle, int Row)>();
        for (var a = 0; a < Angles; a++)
        {
            var row = votes.AsSpan(a * reach * 2, reach * 2);
            for (var r = 1; r < row.Length - 1; r++)
            {
                var sum = row[r - 1] + 2 * row[r] + row[r + 1];
                if (sum > 600 * 6 && row[r] >= row[r - 1] && row[r] >= row[r + 1]) peaks.Add((sum, a, r));
            }
        }
        peaks.Sort((one, other) => other.Votes != one.Votes ? other.Votes.CompareTo(one.Votes) : one.Angle != other.Angle ? one.Angle.CompareTo(other.Angle) : one.Row.CompareTo(other.Row));
        var lines = new List<Line>();
        foreach (var (_, a, r) in peaks)
        {
            if (lines.Count == MostLines) break;
            var line = new Line(xs[a], ys[a], r - reach);
            if (Known(line)) continue;
            line = Fit(picture, line);
            if (!Known(line)) lines.Add(line);
        }
        // Many lines of text may be stronger than the edge of the sheet. It is further out than all of them.
        var enough = lines.Count + MostOuter;
        foreach (var (_, a, r) in peaks)
        {
            if (lines.Count == enough) break;
            var line = new Line(xs[a], ys[a], r - reach);
            if (!Outer(line) || Known(line, int.MaxValue)) continue;
            line = Fit(picture, line);
            if (Outer(line) && !Known(line, int.MaxValue)) lines.Add(line);
        }
        return lines;

        // Whether a line is further from the middle than all others of its direction on that side.
        bool Outer(Line line)
        {
            var own = line.At - line.X * width / 2d - line.Y * height / 2d;
            foreach (var other in lines)
            {
                if (Math.Abs(line.X * other.Y - line.Y * other.X) >= 0.35) continue;
                var its = (other.At - other.X * width / 2d - other.Y * height / 2d) * (line.X * other.X + line.Y * other.Y < 0 ? -1 : 1);
                if (own * its > 0 && Math.Abs(its) >= Math.Abs(own)) return false;
            }
            return true;
        }

        // Whether a line runs along one that is there already, or there are enough of this direction.
        bool Known(Line line, int most = MostAlike)
        {
            var alike = 0;
            foreach (var other in lines)
            {
                var across = Math.Abs(line.X * other.Y - line.Y * other.X);
                if (across < 0.35) alike++;
                if (across > 0.12) continue;
                // How far apart they are in the middle of the picture and towards its sides.
                var facing = line.X * other.X + line.Y * other.Y < 0 ? -1 : 1;
                var (cx, cy) = (width / 2d, height / 2d);
                var apart = Math.Abs(line.At - line.X * cx - line.Y * cy - facing * (other.At - other.X * cx - other.Y * cy));
                if (apart + across * reach * 0.3 < 5) return true;
            }
            return alike >= most;
        }
    }

    private static int Direction(double x, double y, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys)
    {
        // Halving the half turn by the sign of the cross product.
        if (y < 0 || y == 0 && x < 0) (x, y) = (-x, -y);
        var (low, high) = (0, Angles);
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (xs[middle] * y - ys[middle] * x >= 0) low = middle;
            else high = middle;
        }
        return low;
    }

    /// <summary>The line through the edges near this one, weighted by their strength.</summary>
    [MethodImpl(Lanes.Hot)]
    private static Line Fit(Edges picture, Line line)
    {
        var (width, height) = (picture.Width, picture.Height);
        for (var turn = 0; turn < 2; turn++)
        {
            double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
            var steep = Math.Abs(line.X) > Math.Abs(line.Y); // the line goes rather down than across
            for (var along = 2; along < (steep ? height : width) - 2; along++)
            {
                var centre = steep ? (line.At - line.Y * along) / line.X : (line.At - line.X * along) / line.Y;
                var from = (int)Math.Round(centre) - 2;
                for (var i = from; i < from + 5; i++)
                {
                    if (i < 2 || i >= (steep ? width : height) - 2) continue;
                    var (x, y) = steep ? (i, along) : (along, i);
                    var at = y * width + x;
                    double weight = picture.Peak[at];
                    if (weight == 0 || Square(picture.X[at] * line.X + picture.Y[at] * line.Y) < 0.9 * (Square(picture.X[at]) + Square(picture.Y[at]))) continue;
                    var off = Math.Abs(x * line.X + y * line.Y - line.At);
                    if (off > 2) continue;
                    weight *= 1 - off * off / 5;
                    (n, sx, sy, sxx, sxy, syy) = (n + weight, sx + weight * x, sy + weight * y, sxx + weight * x * x, sxy + weight * x * y, syy + weight * y * y);
                }
            }
            if (n == 0) return line;
            var (mx, my) = (sx / n, sy / n);
            double a = sxx / n - mx * mx, b = sxy / n - mx * my, c = syy / n - my * my;
            // The direction in which the edges spread most lies along the line.
            var root = Math.Sqrt((a - c) * (a - c) + 4 * b * b);
            var (tx, ty) = a > c ? ((a - c + root) / 2, b) : (b, (c - a + root) / 2);
            var size = Math.Sqrt(tx * tx + ty * ty);
            if (size < 1e-9) return line;
            var (nx, ny) = (-ty / size, tx / size);
            if (Math.Abs(nx * line.X + ny * line.Y) < 0.98) return line;
            line = new(nx, ny, nx * mx + ny * my);
        }
        return line;

        static double Square(double x) => x * x;
    }

    /// <summary>All points with X·x + Y·y = At.</summary>
    internal readonly record struct Line(double X, double Y, double At);

    /// <summary>A small picture, smoothed, with the slope of its strongest colour at every pixel.</summary>
    internal sealed class Edges
    {
        public readonly int Width, Height;
        public readonly short[] Colours; // smoothed, sixteen times the level, three for each pixel
        public readonly short[] X, Y; // the slope, 32 times the levels per pixel
        public readonly float[] Slope; // levels per pixel
        public readonly byte[] Peak; // how much an edge weighs where it is steepest, and zero elsewhere
        public readonly float Bright; // the light of the brightest places
        public readonly int Across; // cells in a row, each eight pixels wide and high
        public readonly (float Red, float Green, float Blue, float Darkest)[] Cells; // the brightest place in each cell, which is what is printed on, and the light of its darkest

        [MethodImpl(Lanes.Hot)]
        public Edges(Pixels picture)
        {
            var (w, h) = (Width, Height) = (picture.Width, picture.Height);
            Colours = Smooth(picture);
            (X, Y, Slope, Peak) = (new short[w * h], new short[w * h], new float[w * h], new byte[w * h]);
            for (var y = 1; y < h - 1; y++)
                for (var x = 1; x < w - 1; x++)
                {
                    var at = y * w + x;
                    var most = 0;
                    for (var c = 0; c < 3; c++)
                    {
                        var (dx, dy) = (Colours[(at + 1) * 3 + c] - Colours[(at - 1) * 3 + c], Colours[(at + w) * 3 + c] - Colours[(at - w) * 3 + c]);
                        var size = dx * dx + dy * dy;
                        if (size > most) (most, X[at], Y[at]) = (size, (short)dx, (short)dy);
                    }
                    Slope[at] = MathF.Sqrt(most) / 32;
                }
            for (var y = 2; y < h - 2; y++)
                for (var x = 2; x < w - 2; x++)
                {
                    var at = y * w + x;
                    var slope = Slope[at];
                    if (slope < 1) continue;
                    // Steeper than its neighbours up and down the slope.
                    int ax = Math.Abs(X[at]), ay = Math.Abs(Y[at]);
                    var next = ax > 2 * ay ? 1 : ay > 2 * ax ? w : X[at] > 0 == Y[at] > 0 ? w + 1 : w - 1;
                    if (slope >= Slope[at - next] && slope > Slope[at + next]) Peak[at] = (byte)(255 * slope / (slope + 6) * Step(x, y));
                }
            Span<int> counts = stackalloc int[256];
            for (var i = 0; i < Colours.Length; i += 3) counts[Math.Clamp((Colours[i] + Colours[i + 1] + Colours[i + 2]) / 48, 0, 255)]++;
            var (left, level) = (w * h / 50, 255);
            while (level > 1 && (left -= counts[level]) > 0) level--;
            Bright = level;
            Across = (w + 7) / 8;
            Cells = new (float, float, float, float)[Across * ((h + 7) / 8)];
            for (var cell = 0; cell < Cells.Length; cell++)
            {
                var (lightest, darkest, most) = (0, int.MaxValue, -1);
                for (var y = cell / Across * 8; y < Math.Min(h, cell / Across * 8 + 8); y++)
                    for (var x = cell % Across * 8; x < Math.Min(w, cell % Across * 8 + 8); x++)
                    {
                        var at = (y * w + x) * 3;
                        var sum = Colours[at] + Colours[at + 1] + Colours[at + 2];
                        if (sum > most) (most, lightest) = (sum, at);
                        darkest = Math.Min(darkest, sum);
                    }
                Cells[cell] = (Colours[lightest] / 16f, Colours[lightest + 1] / 16f, Colours[lightest + 2] / 16f, darkest / 48f);
            }
        }

        /// <summary>
        /// At the edge of a sheet one side is unlike the other some way off as well. Letters and printed lines have paper on both sides, and there are so many of them that without
        /// this they would leave no room for the edges of the sheet. From a quarter to one.
        /// </summary>
        [MethodImpl(Lanes.Hot)]
        private float Step(int x, int y)
        {
            var at = y * Width + x;
            var slope = Slope[at] * 32;
            var (dx, dy) = (X[at] / slope, Y[at] / slope);
            Span<int> difference = stackalloc int[3];
            for (var d = 5; d <= 9; d += 2)
            {
                var one = (Math.Clamp((int)(y + dy * d + 0.5f), 0, Height - 1) * Width + Math.Clamp((int)(x + dx * d + 0.5f), 0, Width - 1)) * 3;
                var two = (Math.Clamp((int)(y - dy * d + 0.5f), 0, Height - 1) * Width + Math.Clamp((int)(x - dx * d + 0.5f), 0, Width - 1)) * 3;
                for (var c = 0; c < 3; c++) difference[c] += Colours[one + c] - Colours[two + c];
            }
            // An edge about four pixels wide would make a difference of four slopes.
            var most = Math.Max(Math.Abs(difference[0]), Math.Max(Math.Abs(difference[1]), Math.Abs(difference[2]))) / 48f;
            return 0.25f + 0.75f * Math.Min(1, most / (Slope[at] * 3));
        }

        [MethodImpl(Lanes.Hot)]
        private static short[] Smooth(Pixels picture)
        {
            var (w, h, from) = (picture.Width, picture.Height, picture.Rgba);
            var rows = new short[w * h * 3];
            var result = new short[w * h * 3];
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    int a = (y * w + Math.Max(x - 2, 0)) * 4, b = (y * w + Math.Max(x - 1, 0)) * 4, c = (y * w + x) * 4, d = (y * w + Math.Min(x + 1, w - 1)) * 4, e = (y * w + Math.Min(x + 2, w - 1)) * 4;
                    for (var i = 0; i < 3; i++) rows[(y * w + x) * 3 + i] = (short)(from[a + i] + from[e + i] + 4 * (from[b + i] + from[d + i]) + 6 * from[c + i]);
                }
            for (var y = 0; y < h; y++)
            {
                int a = Math.Max(y - 2, 0) * w * 3, b = Math.Max(y - 1, 0) * w * 3, c = y * w * 3, d = Math.Min(y + 1, h - 1) * w * 3, e = Math.Min(y + 2, h - 1) * w * 3;
                for (var x = 0; x < w * 3; x++) result[c + x] = (short)(rows[a + x] + rows[e + x] + 4 * (rows[b + x] + rows[d + x]) + 6 * rows[c + x] + 8 >> 4);
            }
            return result;
        }
    }

    /// <summary>What is seen along a part of a line. "In" is the side of the sheet.</summary>
    internal readonly record struct Strip(float Before, float After, float Beyond, float InRed, float InGreen, float InBlue, float OutRed, float OutGreen, float OutBlue, float RoughIn, float RoughOut, float GoesOn, float Cross)
    {
        /// <summary>How much the two sides differ in colour whatever the light.</summary>
        public float Tint
        {
            get
            {
                float one = Math.Max(1, (InRed + InGreen + InBlue) / 3), other = Math.Max(1, (OutRed + OutGreen + OutBlue) / 3);
                return Math.Abs(InRed / one - OutRed / other) + Math.Abs(InGreen / one - OutGreen / other) + Math.Abs(InBlue / one - OutBlue / other);
            }
        }
    }

    /// <summary>Everything along a line, added up, so that any part of it can be asked about at once.</summary>
    internal sealed class Track
    {
        // The edge, then red, green, blue and roughness on one side and on the other, then how far each side goes on like the other, and then edges that run across the line, as those of letters do.
        private const int Values = 12;
        private readonly float[] _sums;
        private readonly Line _line;
        private readonly double _first;
        private readonly int _count;

        [MethodImpl(Lanes.Hot)]
        public Track(Edges picture, Line line)
        {
            _line = line;
            var (w, h) = (picture.Width, picture.Height);
            double tx = -line.Y, ty = line.X, px = line.X * line.At, py = line.Y * line.At;
            double low = -4 * (w + h), high = 4 * (w + h);
            Clip(px, tx, w - 1);
            Clip(py, ty, h - 1);
            _first = low;
            _count = high < low ? 0 : (int)(high - low) + 1;
            _sums = new float[(_count + 1) * Values];
            Span<float> now = stackalloc float[Values];
            for (var i = 0; i < _count; i++)
            {
                double x = px + tx * (low + i), y = py + ty * (low + i);
                now.Clear();
                for (var d = -2; d <= 2; d++)
                {
                    var at = At(x + line.X * d, y + line.Y * d);
                    var along = MathF.Abs((float)(picture.X[at] * line.X + picture.Y[at] * line.Y)) / 32;
                    if (along > 0.85f * picture.Slope[at]) now[0] = Math.Max(now[0], along / (along + 3));
                }
                var middle = At(x, y);
                var across = MathF.Abs((float)(picture.X[middle] * tx + picture.Y[middle] * ty)) / 32;
                if (across > 0.7f * picture.Slope[middle]) now[11] = across / (across + 3);
                for (var side = 0; side < 2; side++)
                    for (var d = 3; d <= 7; d += 2)
                    {
                        var at = At(x + line.X * (side == 0 ? d : -d), y + line.Y * (side == 0 ? d : -d));
                        for (var c = 0; c < 3; c++) now[1 + side * 4 + c] += picture.Colours[at * 3 + c] / 48f;
                        now[4 + side * 4] += picture.Slope[at] / 3;
                    }
                // A line printed on the sheet has the same paper on both sides, if one looks a little further.
                for (var side = 0; side < 2; side++)
                {
                    var other = 5 - side * 4;
                    for (var d = 13; d <= 29; d += 8)
                    {
                        double fx = x + line.X * (side == 0 ? d : -d), fy = y + line.Y * (side == 0 ? d : -d);
                        if (fx < 0 || fy < 0 || fx > w - 1 || fy > h - 1) continue;
                        var at = At(fx, fy) * 3;
                        float off = 0, light = 1;
                        for (var c = 0; c < 3; c++)
                        {
                            var here = picture.Colours[at + c] / 16f;
                            off = Math.Max(off, Math.Abs(here - now[other + c]));
                            light = Math.Max(light, now[other + c]);
                        }
                        now[9 + side] += Math.Max(0, 1 - off / (light * 0.12f)) / 3;
                    }
                }
                for (var v = 0; v < Values; v++) _sums[(i + 1) * Values + v] = _sums[i * Values + v] + now[v];
            }

            int At(double x, double y) => Math.Clamp((int)(y + 0.5), 0, h - 1) * w + Math.Clamp((int)(x + 0.5), 0, w - 1);

            void Clip(double start, double by, double most)
            {
                if (Math.Abs(by) < 1e-9) return;
                var (one, two) = (-start / by, (most - start) / by);
                (low, high) = (Math.Max(low, Math.Min(one, two)), Math.Min(high, Math.Max(one, two)));
            }
        }

        /// <summary>How clear an edge it is from one corner to the next, and how much of that is in the photo.</summary>
        public (float Edge, float Visible) Along(Spot from, Spot to)
        {
            var (first, last, length, _) = Part(from, to);
            return (Sum(first, last, 0) / Math.Max(1, last - first), (float)(last - first) / Math.Max(1, length - 3));
        }

        /// <summary>The same for the weakest quarter of the way.</summary>
        public float Weakest(Spot from, Spot to)
        {
            var (first, last, _, _) = Part(from, to);
            var (least, all) = (1f, last - first);
            for (var i = 0; all >= 4 && i < 4; i++)
            {
                var (low, high) = (first + all * i / 4, first + all * (i + 1) / 4);
                least = Math.Min(least, Sum(low, high, 0) / (high - low));
            }
            return least;
        }

        private (int First, int Last, int Length, bool Forward) Part(Spot from, Spot to)
        {
            double tx = -_line.Y, ty = _line.X;
            double a = from.X * tx + from.Y * ty - _first, b = to.X * tx + to.Y * ty - _first;
            var (low, high) = ((int)Math.Min(a, b), (int)Math.Max(a, b));
            return (Math.Clamp(low + 2, 0, _count), Math.Clamp(high - 1, 0, _count), high - low, b > a);
        }

        /// <summary>The part from one corner to the next. Going that way round, the sheet is on the right, in a picture whose rows go down.</summary>
        public Strip Between(Spot from, Spot to)
        {
            var (first, last, length, forward) = Part(from, to);
            // The first of the two sides lies along the normal, which is on the right only when the line is followed the way it runs.
            var inside = forward ? 5 : 1;
            var (low, high) = (first, last);
            var n = Math.Max(1, last - first);
            var more = Math.Max(6, length / 6);
            var (before, after) = (Math.Clamp(low - more, 0, _count), Math.Clamp(high + more, 0, _count));
            var (start, end) = (Math.Clamp(low - 4, 0, _count), Math.Clamp(high + 4, 0, _count));
            var outside = Math.Max(0, start - before) + Math.Max(0, after - end);
            // What lies past the corners, where the edge of a sheet does not go on.
            float early = Sum(before, Math.Max(before, start), 0), late = Sum(Math.Min(end, after), after, 0);
            var beyond = outside < 3 ? 0.15f : (early + late) / outside;
            (early, late) = (start - before < 3 ? 0.15f : early / (start - before), after - end < 3 ? 0.15f : late / (after - end));
            if (!forward) (early, late) = (late, early);
            var other = 6 - inside;
            return new(early, late, beyond, Sum(first, last, inside) / n, Sum(first, last, inside + 1) / n, Sum(first, last, inside + 2) / n,
                Sum(first, last, other) / n, Sum(first, last, other + 1) / n, Sum(first, last, other + 2) / n, Sum(first, last, inside + 3) / n, Sum(first, last, other + 3) / n, Sum(first, last, inside == 1 ? 10 : 9) / n, Sum(first, last, 11) / n);
        }

        private float Sum(int from, int to, int value) => to <= from ? 0 : _sums[to * Values + value] - _sums[from * Values + value];
    }
}
