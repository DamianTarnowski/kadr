using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr.Documents;

/// <summary>
/// The light on a sheet of paper: how bright white paper is in every place, and in what colour. Dividing by it takes away shadows and the yellow of a lamp.
/// </summary>
internal sealed class Light
{
    private const int Look = 512; // the longer side of the small picture in which the light is measured
    private const int Cell = 8; // its pixels to a cell
    private const int Fraction = 12; // bits of a gain behind the point
    private const float White = 0.95f; // of the light of paper; what is brighter becomes white, and the grain of the paper with it

    private readonly int _across, _down;
    private readonly double _scale; // pixels of the page to a cell
    private readonly int[] _gains; // three and an empty one for each cell
    private readonly int _black;

    private Light(int across, int down, double scale, int[] gains, int black) => (_across, _down, _scale, _gains, _black) = (across, down, scale, gains, black);

    /// <summary>Null when too little of the picture is paper. A picture in which no sheet was found has to be nearly all paper.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Light? Of(Pixels page, bool found, CancellationToken ct)
    {
        var scale = Math.Max(1, Math.Max(page.Width, page.Height) / (double)Look);
        var (width, height) = (Math.Max(1, (int)Math.Round(page.Width / scale)), Math.Max(1, (int)Math.Round(page.Height / scale)));
        if (Math.Min(width, height) < Cell || Math.Max(width, height) < 8 * Cell) return null;
        var small = scale == 1 ? page : Resizer.Resize(page, new(0, 0, page.Width, page.Height), page.Width, page.Height, width, height, ct);
        var (across, down) = ((width + Cell - 1) / Cell, (height + Cell - 1) / Cell);
        var printed = new bool[across * down];
        var levels = Levels(small, across, down, printed);
        var paper = Paper(levels, across, down, found);
        if (paper is null || !found && !Written(paper, printed, across, down)) return null;
        ct.ThrowIfCancellationRequested();
        Fill(levels, paper, across, down);
        var (sharp, step) = (levels, scale * Cell);
        levels = Smooth(levels, across, down);
        var black = Black(page, levels, across, down, step);
        if (Edges(small, sharp, levels, across, down) is { } fine) (levels, across, down, step) = (fine, width, height, scale);
        // What lies between black and white is spread over all of the scale.
        var gains = new int[across * down * 4];
        for (var i = 0; i < across * down; i++)
            for (var c = 0; c < 3; c++) gains[i * 4 + c] = (int)Math.Min(255 / (Math.Max(levels[i * 3 + c], 1) * (White - black)) * (1 << Fraction), 12 << Fraction);
        return new(across, down, step, gains, (int)(255 * black / (White - black) * (1 << Fraction)));
    }

    /// <summary>The mean colour of the brightest quarter of each cell. Between letters there is always that much paper. Cells with something much darker in them are "printed".</summary>
    [MethodImpl(Lanes.Hot)]
    private static float[] Levels(Pixels small, int across, int down, bool[] printed)
    {
        var levels = new float[across * down * 3];
        Span<int> counts = stackalloc int[64];
        for (var cy = 0; cy < down; cy++)
            for (var cx = 0; cx < across; cx++)
            {
                // Cells at the end reach back, so that all are whole where the picture is large enough.
                var (left, top) = (Math.Max(0, Math.Min(cx * Cell, small.Width - Cell)), Math.Max(0, Math.Min(cy * Cell, small.Height - Cell)));
                var (right, bottom) = (Math.Min(left + Cell, small.Width), Math.Min(top + Cell, small.Height));
                counts.Clear();
                for (var y = top; y < bottom; y++)
                    for (var x = left; x < right; x++)
                    {
                        var at = (y * small.Width + x) * 4;
                        if (small.Rgba[at + 3] == 255) counts[Bright(small.Rgba, at)]++;
                    }
                var all = 0;
                foreach (var count in counts) all += count;
                if (all < Cell) continue; // outside of the photo
                var (wanted, from) = (all / 4, 63);
                for (var seen = counts[63]; seen < wanted; seen += counts[from]) from--;
                var dark = 0;
                for (var i = 0; i < from * 3 / 4; i++) dark += counts[i];
                printed[cy * across + cx] = dark >= 3;
                int red = 0, green = 0, blue = 0, n = 0;
                for (var y = top; y < bottom; y++)
                    for (var x = left; x < right; x++)
                    {
                        var at = (y * small.Width + x) * 4;
                        if (small.Rgba[at + 3] < 255 || Bright(small.Rgba, at) < from) continue;
                        (red, green, blue, n) = (red + small.Rgba[at], green + small.Rgba[at + 1], blue + small.Rgba[at + 2], n + 1);
                    }
                var cell = levels.AsSpan((cy * across + cx) * 3, 3);
                // Zero is only for what lies outside of the photo.
                (cell[0], cell[1], cell[2]) = (Math.Max(1, (float)red / n), Math.Max(1, (float)green / n), Math.Max(1, (float)blue / n));
            }
        return levels;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Bright(byte[] rgba, int at) => (rgba[at] + 2 * rgba[at + 1] + rgba[at + 2]) >> 4;

    /// <summary>
    /// Which cells show paper. Light changes little from one cell to the next, so cells that hardly differ from each other belong together, and the largest such
    /// piece is paper. A photo, a logo or a dark field in the page is another piece inside of it and does not count. A piece in a sharp shadow is another one as
    /// well, but it comes in from the edge of the page and has the colour of paper.
    /// </summary>
    private static bool[]? Paper(float[] levels, int across, int down, bool found)
    {
        var cells = across * down;
        var piece = new int[cells];
        var pieces = new List<(int Cells, float Red, float Green, float Blue, int AtEdge)>();
        var waiting = new Stack<int>();
        for (var first = 0; first < cells; first++)
        {
            if (piece[first] != 0) continue;
            piece[first] = pieces.Count + 1;
            waiting.Push(first);
            (int Cells, float Red, float Green, float Blue, int AtEdge) all = default;
            while (waiting.TryPop(out var at))
            {
                var (x, y) = (at % across, at / across);
                all = (all.Cells + 1, all.Red + levels[at * 3], all.Green + levels[at * 3 + 1], all.Blue + levels[at * 3 + 2], all.AtEdge + (x == 0 || y == 0 || x == across - 1 || y == down - 1 ? 1 : 0));
                if (x > 0) Visit(at, at - 1);
                if (x < across - 1) Visit(at, at + 1);
                if (y > 0) Visit(at, at - across);
                if (y < down - 1) Visit(at, at + across);
            }
            pieces.Add((all.Cells, all.Red / all.Cells, all.Green / all.Cells, all.Blue / all.Cells, all.AtEdge));
        }

        var main = 0;
        for (var i = 1; i < pieces.Count; i++) if (pieces[i].Cells > pieces[main].Cells && pieces[i].Green > 0 || pieces[main].Green == 0) main = i;
        var (count, red, green, blue, _) = pieces[main];
        var light = (red + green + blue) / 3;
        var most = Math.Max(red, Math.Max(green, blue));
        if (light < 40 || Math.Min(red, Math.Min(green, blue)) < 0.35f * most) return null;
        var good = new bool[pieces.Count];
        var total = 0;
        for (var i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            if (p.Red + p.Green + p.Blue == 0) cells -= p.Cells; // outside of the photo
        }
        for (var i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            var own = Math.Max(1, (p.Red + p.Green + p.Blue) / 3);
            var tint = Math.Abs(p.Red / own - red / light) + Math.Abs(p.Green / own - green / light) + Math.Abs(p.Blue / own - blue / light);
            var share = own / light;
            // Nothing printed is brighter than paper, wherever it is.
            good[i] = i == main || tint < 0.12f && (share > 1.02f || share > 0.35f && p.AtEdge >= 3 && p.Cells * 50 >= cells);
            if (good[i]) total += p.Cells;
        }
        // Without a sheet only light and at most two shadows may lie on the paper. A grey photo has many such pieces.
        if (!found) total = pieces.Where((_, i) => good[i]).Select(p => p.Cells).OrderDescending().Take(3).Sum();
        if (total < cells * (found ? 0.3 : 0.85)) return null;
        return Array.ConvertAll(piece, number => good[number - 1]);

        void Visit(int from, int to)
        {
            if (piece[to] != 0) return;
            for (var c = 0; c < 3; c++)
            {
                var (a, b) = (levels[from * 3 + c], levels[to * 3 + c]);
                if (Math.Abs(a - b) > 0.07f * Math.Max(a, b)) return;
            }
            piece[to] = piece[from];
            waiting.Push(to);
        }
    }

    /// <summary>
    /// Whether the paper has print or writing on it in enough places. Sky, snow and white walls look like paper but for that. Only cells with paper all around them count,
    /// because next to anything else there is always something darker.
    /// </summary>
    private static bool Written(bool[] paper, bool[] printed, int across, int down)
    {
        var (all, written) = (0, 0);
        for (var y = 1; y < down - 1; y++)
            for (var x = 1; x < across - 1; x++)
            {
                var at = y * across + x;
                if (!paper[at] || !paper[at - 1] || !paper[at + 1] || !paper[at - across] || !paper[at + across]) continue;
                all++;
                if (printed[at]) written++;
            }
        return all > 0 && written * 20 >= all;
    }

    /// <summary>Cells without paper get the light of those around them, from the edge inwards.</summary>
    private static void Fill(float[] levels, bool[] known, int across, int down)
    {
        var next = new List<int>();
        for (var left = known.Count(k => !k); left > 0; left -= next.Count)
        {
            next.Clear();
            for (var at = 0; at < known.Length; at++)
            {
                if (known[at]) continue;
                var (x, y) = (at % across, at / across);
                float red = 0, green = 0, blue = 0;
                var n = 0;
                for (var j = Math.Max(0, y - 1); j <= Math.Min(down - 1, y + 1); j++)
                    for (var i = Math.Max(0, x - 1); i <= Math.Min(across - 1, x + 1); i++)
                    {
                        var other = j * across + i;
                        if (!known[other]) continue;
                        (red, green, blue, n) = (red + levels[other * 3], green + levels[other * 3 + 1], blue + levels[other * 3 + 2], n + 1);
                    }
                if (n == 0) continue;
                (levels[at * 3], levels[at * 3 + 1], levels[at * 3 + 2]) = (red / n, green / n, blue / n);
                next.Add(at);
            }
            if (next.Count == 0) return;
            foreach (var at in next) known[at] = true;
        }
    }

    private static float[] Smooth(float[] levels, int across, int down)
    {
        var result = new float[levels.Length];
        for (var y = 0; y < down; y++)
            for (var x = 0; x < across; x++)
                for (var c = 0; c < 3; c++)
                {
                    float sum = 0;
                    for (var j = -1; j <= 1; j++)
                        for (var i = -1; i <= 1; i++)
                            sum += levels[(Math.Clamp(y + j, 0, down - 1) * across + Math.Clamp(x + i, 0, across - 1)) * 3 + c] * ((2 - i * i) * (2 - j * j));
                    result[(y * across + x) * 3 + c] = sum / 16;
                }
        return result;
    }

    /// <summary>
    /// Cells are too coarse for the edge of a sharp shadow: a grey line would stay along it. There the light is taken for every pixel of the small picture, from the
    /// paper seen at that place, which can only lie between the brightest and the darkest paper around. Null when the light changes slowly everywhere.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static float[]? Edges(Pixels small, float[] levels, float[] smooth, int across, int down)
    {
        const int Numbers = 10; // of a cell: smooth light, brightest and darkest light around, how sharp the edge is
        var cells = new float[across * down * Numbers];
        var any = false;
        for (var y = 0; y < down; y++)
            for (var x = 0; x < across; x++)
            {
                var (most, least) = (y * across + x, y * across + x);
                for (var j = Math.Max(0, y - 1); j <= Math.Min(down - 1, y + 1); j++)
                    for (var i = Math.Max(0, x - 1); i <= Math.Min(across - 1, x + 1); i++)
                    {
                        var other = j * across + i;
                        if (Sum(other) > Sum(most)) most = other;
                        if (Sum(other) < Sum(least)) least = other;
                    }
                var cell = cells.AsSpan((y * across + x) * Numbers, Numbers);
                smooth.AsSpan((y * across + x) * 3, 3).CopyTo(cell);
                levels.AsSpan(most * 3, 3).CopyTo(cell[3..]);
                levels.AsSpan(least * 3, 3).CopyTo(cell[6..]);
                cell[9] = Math.Clamp((Sum(most) / Math.Max(1, Sum(least)) - 1.12f) * 8, 0, 1);
                any |= cell[9] > 0;
            }
        if (!any) return null;

        var paper = Closed(small);
        var fine = new float[small.Width * small.Height * 3];
        Span<float> here = stackalloc float[Numbers];
        for (var y = 0; y < small.Height; y++)
        {
            var row = Math.Clamp((y + 0.5f) / Cell - 0.5f, 0, down - 1);
            var upper = (int)row;
            var lower = Math.Min(upper + 1, down - 1);
            for (var x = 0; x < small.Width; x++)
            {
                var column = Math.Clamp((x + 0.5f) / Cell - 0.5f, 0, across - 1);
                var left = (int)column;
                var right = Math.Min(left + 1, across - 1);
                var a = cells.AsSpan((upper * across + left) * Numbers, Numbers);
                var b = cells.AsSpan((upper * across + right) * Numbers, Numbers);
                var c = cells.AsSpan((lower * across + left) * Numbers, Numbers);
                var d = cells.AsSpan((lower * across + right) * Numbers, Numbers);
                var (down1, across1) = (row - upper, column - left);
                for (var i = 0; i < Numbers; i++) here[i] = (a[i] * (1 - across1) + b[i] * across1) * (1 - down1) + (c[i] * (1 - across1) + d[i] * across1) * down1;
                var into = fine.AsSpan((y * small.Width + x) * 3, 3);
                here[..3].CopyTo(into);
                if (here[9] == 0) continue;
                var (bright, dark) = (here[3] + 2 * here[4] + here[5], here[6] + 2 * here[7] + here[8]);
                var seen = paper[y * small.Width + x] * 4f;
                // Much darker than the darkest paper: print, which says nothing about the light.
                var weight = here[9] * Math.Clamp((seen / Math.Max(1, dark) - 0.7f) * 5, 0, 1);
                var part = Math.Clamp((seen - dark) / Math.Max(1, bright - dark), 0, 1);
                for (var i = 0; i < 3; i++) into[i] += (here[6 + i] + (here[3 + i] - here[6 + i]) * part - into[i]) * weight;
            }
        }
        return fine;

        float Sum(int cell) => levels[cell * 3] + levels[cell * 3 + 1] + levels[cell * 3 + 2];
    }

    /// <summary>
    /// How bright the paper is at every pixel. Print is filled from both ends of a short line through it, in each of eight directions, and the brightest answer counts:
    /// a line along the edge of a shadow meets paper in the same light, one across it only darker paper. The edges themselves stay where they are.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static byte[] Closed(Pixels small)
    {
        var (width, height) = (small.Width, small.Height);
        var seen = new byte[width * height];
        for (var i = 0; i < seen.Length; i++) seen[i] = (byte)((small.Rgba[i * 4] + 2 * small.Rgba[i * 4 + 1] + small.Rgba[i * 4 + 2] + 2) >> 2);
        var (best, most, least) = ((byte[])seen.Clone(), new byte[seen.Length], new byte[seen.Length]);
        foreach (var (across, down, reach) in Lines)
        {
            seen.CopyTo(most, 0);
            for (var k = -reach; k <= reach; k++) if (k != 0) Slide(seen, most, across * k, down * k, true);
            most.CopyTo(least, 0);
            for (var k = -reach; k <= reach; k++) if (k != 0) Slide(most, least, across * k, down * k, false);
            Slide(least, best, 0, 0, true);
        }
        return best;

        void Slide(byte[] from, byte[] into, int x, int y, bool brighter)
        {
            var (left, count) = (Math.Max(0, -x), width - Math.Abs(x));
            if (count <= 0) return;
            for (var row = Math.Max(0, -y); row < Math.Min(height, height - y); row++)
            {
                var line = into.AsSpan(row * width + left, count);
                var other = from.AsSpan((row + y) * width + left + x, count);
                var i = 0;
                for (; i <= count - 16; i += 16)
                {
                    var (a, b) = (Vector128.Create<byte>(line[i..]), Vector128.Create<byte>(other[i..]));
                    (brighter ? Vector128.Max(a, b) : Vector128.Min(a, b)).CopyTo(line[i..]);
                }
                for (; i < count; i++) line[i] = brighter ? Math.Max(line[i], other[i]) : Math.Min(line[i], other[i]);
            }
        }
    }

    private static readonly (int Across, int Down, int Reach)[] Lines = [(1, 0, 7), (0, 1, 7), (1, 1, 5), (1, -1, 5), (2, 1, 3), (1, 2, 3), (2, -1, 3), (1, -2, 3)];

    /// <summary>How dark the darkest ink is, as a share of the light, so that it can become black. Never more than a quarter: pale print stays pale.</summary>
    [MethodImpl(Lanes.Hot)]
    private static float Black(Pixels page, float[] levels, int across, int down, double cell)
    {
        Span<int> counts = stackalloc int[256];
        const int Every = 5;
        var seen = 0;
        for (var y = Every / 2; y < page.Height; y += Every)
        {
            var row = Math.Min((int)(y / cell), down - 1) * across;
            for (var x = Every / 2; x < page.Width; x += Every)
            {
                var at = (y * page.Width + x) * 4;
                if (page.Rgba[at + 3] < 255) continue;
                var level = (row + Math.Min((int)(x / cell), across - 1)) * 3;
                var share = (page.Rgba[at] + page.Rgba[at + 1] + page.Rgba[at + 2]) / (levels[level] + levels[level + 1] + levels[level + 2] + 1);
                counts[Math.Min((int)(share * 200), 255)]++;
                seen++;
            }
        }
        var dark = 0;
        for (var left = seen / 200; dark < 255 && (left -= counts[dark]) > 0;) dark++;
        return Math.Min(0.25f, dark / 200f * 0.8f);
    }

    /// <summary>Makes paper white, whatever light fell on it. What is transparent stays so.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Apply(Pixels page, CancellationToken ct)
    {
        var line = new int[(_across + 2) * 4]; // gains of this row, with the first and the last cell twice
        for (var y = 0; y < page.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var at = Math.Clamp((y + 0.5) / _scale - 0.5, 0, _down - 1);
            var upper = (int)at;
            var part = (int)((at - upper) * 256);
            var lower = Math.Min(upper + 1, _down - 1);
            for (var i = 0; i < line.Length; i++)
            {
                var cell = Math.Clamp(i / 4 - 1, 0, _across - 1) * 4 + i % 4;
                line[i] = (_gains[upper * _across * 4 + cell] * (256 - part) + _gains[lower * _across * 4 + cell] * part) >> 8;
            }
            var row = page.Rgba.AsSpan(y * page.Width * 4, page.Width * 4);
            // Between the middles of two cells the gain changes evenly.
            for (var cell = 0; cell <= _across; cell++)
            {
                double begin = (cell - 0.5) * _scale;
                var (from, to) = (Math.Clamp((int)Math.Ceiling(begin - 0.5), 0, page.Width), cell == _across ? page.Width : Math.Clamp((int)Math.Ceiling(begin + _scale - 0.5), 0, page.Width));
                if (from >= to) continue;
                var (a, b) = (Vector128.Create(line.AsSpan(cell * 4, 4)), Vector128.Create(line.AsSpan(cell * 4 + 4, 4)));
                var step = Vector128.ConvertToInt32(Vector128.ConvertToSingle(b - a) * (float)(16 / _scale));
                var now = (a << 4) + Vector128.ConvertToInt32(Vector128.ConvertToSingle(b - a) * (float)(16 * (from + 0.5 - begin) / _scale));
                var black = Vector128.Create(_black - (1 << Fraction - 1));
                for (var x = from; x < to; x++, now += step)
                {
                    var before = MemoryMarshal.Read<uint>(row[(x * 4)..]);
                    var pixel = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(before).AsByte())).AsInt32();
                    var words = Lanes.Pack(pixel * (now >> 4) - black >> Fraction, default);
                    MemoryMarshal.Write(row[(x * 4)..], Lanes.Pack(words, words).AsUInt32().ToScalar() & 0xFFFFFF | before & 0xFF000000);
                }
            }
        }
    }
}
