using System.Globalization;
using System.Runtime.InteropServices;
using Kadr;
using Kadr.Codecs;
using Kadr.Documents;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
// name, file, corners as eight shares of the photo or "-"
var photos = File.ReadAllLines(args[1]).Select(line => line.Split('\t')).Select(c => (Name: c[0], Path: c[1], Corners: c[2] == "-" ? null : c[2].Split(',').Select(double.Parse).ToArray())).ToArray();
var rows = new string[photos.Length];
var most = new ParallelOptions { MaxDegreeOfParallelism = 8 };
if (args[0] == "find")
{
    Parallel.For(0, photos.Length, most, i =>
    {
        var (name, path, corners) = photos[i];
        var page = Photo.FindSheet(File.ReadAllBytes(path));
        var (alike, kept) = corners is null || page is null ? (0, 0) : Shape.Compare(Shape.Of(corners), Shape.Of(page.Value));
        rows[i] = $"{name}\t{(page is null ? 0 : 1)}\t{alike:0.0000}\t{kept:0.0000}\t{(page is { } p ? string.Join(',', new[] { p.TopLeft, p.TopRight, p.BottomRight, p.BottomLeft }.Select(c => $"{c.X:0.00000},{c.Y:0.00000}")) : "")}";
    });
    File.WriteAllLines(args[2], rows);
    var cells = rows.Select(r => r.Split('\t')).ToArray();
    Console.WriteLine($"{Path.GetFileNameWithoutExtension(args[1]),-14} {rows.Length,5} photos, found {cells.Count(c => c[1] == "1"),4}, right {cells.Count(c => double.Parse(c[2]) >= 0.9),4}, cut {cells.Count(c => c[1] == "1" && double.Parse(c[3]) < 0.9),3}");
}
else if (args[0] == "score")
{
    // The best candidate of each photo: its score, how much of the photo it covers, how much it and the sheet have in common, and how much of the sheet it keeps.
    Parallel.For(0, photos.Length, most, i =>
    {
        var small = Small(photos[i].Path);
        var best = PageJudge.Judged(small, default).MaxBy(one => one.Score);
        var (alike, kept) = best is null || photos[i].Corners is not { } corners ? (0, 0) : Shape.Compare(Shape.Of(corners), Shape.Of(best.Quad, small.Width, small.Height));
        rows[i] = $"{photos[i].Name}\t{best?.Score ?? -99:0.000}\t{(best is null ? 0 : best.Quad.Area / (small.Width * small.Height)):0.000}\t{alike:0.000}\t{kept:0.000}";
    });
    File.WriteAllLines(args[2], rows);
}
else
{
    // Rows of numbers for train_page.py: the photo, how much of the candidate and the sheet is common to both, how much of the sheet is kept, and what is seen. "first" writes what the first
    // network sees of up to so many candidates of each photo, "second" what the second one sees of those the first has kept.
    var (second, limit) = (args[0] == "second", args.Length > 3 ? int.Parse(args[3]) : 48);
    using var file = File.Create(args[2]);
    Parallel.For(0, photos.Length, most, i =>
    {
        var small = Small(photos[i].Path);
        var truth = photos[i].Corners is { } corners ? Shape.Of(corners) : null;
        var random = new Random(i);
        var rows = new List<float[]>();
        if (second)
        {
            var kept = PageJudge.Kept(small, default);
            for (var k = 0; k < kept.Count; k++)
            {
                float[] row = [.. Known(kept[k]), .. new float[4 * PageJudge.Sides], .. kept[k].Seen, .. new float[PageJudge.Around]];
                PageJudge.Look(small, kept[k], row.AsSpan(3, 4 * PageJudge.Sides));
                PageJudge.Compare(kept, k, row.AsSpan(row.Length - PageJudge.Around));
                rows.Add(row);
            }
        }
        else
        {
            // As many right ones as wrong ones at most, any of them as likely as another.
            var chosen = new[] { new List<float[]>(), new List<float[]>() };
            var met = new int[2];
            foreach (var candidate in PageFinder.Candidates(small, default))
            {
                float[] row = [.. Known(candidate), .. candidate.Seen];
                var k = row[1] >= 0.8f ? 1 : 0;
                if (++met[k] <= limit) chosen[k].Add(row);
                else if (random.Next(met[k]) is var at && at < limit) chosen[k][at] = row;
            }
            rows = [.. chosen[0], .. chosen[1]];
        }
        lock (file) foreach (var row in rows) file.Write(MemoryMarshal.AsBytes(row.AsSpan()));

        float[] Known(PageFinder.Candidate c)
        {
            var (alike, kept) = truth is null ? (0, 0) : Shape.Compare(truth, Shape.Of(c.Quad, small.Width, small.Height));
            return [i, (float)alike, (float)kept];
        }
    });
}

static PageFinder.Edges Small(string path)
{
    var picture = ((PhotoResult.Done)Photo.Process(File.ReadAllBytes(path), new() { Width = 1000, Height = 1000, Output = PhotoOutput.Png })).Bytes;
    var pixels = Png.Decode(picture)!;
    var scale = Math.Min(1, 400d / Math.Max(pixels.Width, pixels.Height));
    return new(Resizer.Resize(pixels, new(0, 0, pixels.Width, pixels.Height), pixels.Width, pixels.Height, (int)Math.Round(pixels.Width * scale), (int)Math.Round(pixels.Height * scale), default));
}

internal static class Shape
{
    public static (double X, double Y)[] Of(double[] c) => [(c[0], c[1]), (c[2], c[3]), (c[4], c[5]), (c[6], c[7])];

    public static (double X, double Y)[] Of(PhotoSheet p) => [(p.TopLeft.X, p.TopLeft.Y), (p.TopRight.X, p.TopRight.Y), (p.BottomRight.X, p.BottomRight.Y), (p.BottomLeft.X, p.BottomLeft.Y)];

    public static (double X, double Y)[] Of(Quad q, int width, int height) => [.. new[] { q.A, q.B, q.C, q.D }.Select(s => ((s.X + 0.5) / width, (s.Y + 0.5) / height))];

    /// <summary>What both have in common as a share of what either has, and as a share of the first, both only within the photo.</summary>
    public static (double Alike, double Kept) Compare((double X, double Y)[] truth, (double X, double Y)[] found)
    {
        (double X, double Y)[] photo = [(0, 0), (1, 0), (1, 1), (0, 1)];
        List<(double X, double Y)> one = Cut(truth, photo), other = Cut(found, photo);
        double a = Area(one), b = Area(other), both = other.Count < 3 ? 0 : Area(Cut(one, [.. other]));
        return (both / Math.Max(1e-9, a + b - both), both / Math.Max(1e-9, a));
    }

    private static double Area(IReadOnlyList<(double X, double Y)> p)
    {
        double sum = 0;
        for (var i = 0; i < p.Count; i++) sum += p[i].X * p[(i + 1) % p.Count].Y - p[(i + 1) % p.Count].X * p[i].Y;
        return Math.Abs(sum) / 2;
    }

    private static List<(double X, double Y)> Cut(IReadOnlyList<(double X, double Y)> what, (double X, double Y)[] by)
    {
        double turn = 0;
        for (var i = 0; i < by.Length; i++) turn += by[i].X * by[(i + 1) % by.Length].Y - by[(i + 1) % by.Length].X * by[i].Y;
        var left = what.ToList();
        for (var i = 0; i < by.Length; i++)
        {
            var (a, b) = (by[i], by[(i + 1) % by.Length]);
            double Side((double X, double Y) p) => ((b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X)) * (turn < 0 ? -1 : 1);
            var next = new List<(double X, double Y)>();
            for (var k = 0; k < left.Count; k++)
            {
                var (p, q) = (left[k], left[(k + 1) % left.Count]);
                double sp = Side(p), sq = Side(q);
                if (sp >= 0) next.Add(p);
                if (sp >= 0 != sq >= 0) next.Add((p.X + (q.X - p.X) * sp / (sp - sq), p.Y + (q.Y - p.Y) * sp / (sp - sq)));
            }
            left = next;
        }
        return left;
    }
}
