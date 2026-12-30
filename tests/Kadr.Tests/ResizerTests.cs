using Kadr.Codecs;
using Xunit;

namespace Kadr.Tests;

public sealed class ResizerTests
{
    /// <summary>
    /// Pictures without transparency are shrunk in whole numbers and with every register the processor has. Here the same is computed the slow way, from the
    /// formula of the filter: one level of difference is all that rounding may cost.
    /// </summary>
    [Fact]
    public void Shrinks_as_the_formula_says()
    {
        var random = new Random(11);
        foreach (var (width, height, across, down) in new[] { (640, 40, 333, 21), (8, 9, 3, 2), (9, 8, 8, 5), (67, 45, 66, 44), (301, 200, 7, 5), (1200, 16, 30, 3), (5, 700, 2, 40) })
            foreach (var hard in new[] { false, true })
                foreach (var cut in new[] { 0, 0.3 })
                {
                    var rgba = new byte[width * height * 4];
                    random.NextBytes(rgba);
                    for (var i = 0; i < rgba.Length; i++) rgba[i] = i % 4 == 3 ? (byte)255 : hard ? (byte)((rgba[i] >> 7) * 255) : rgba[i];
                    var part = new Area(cut * 2, cut, width - cut * 3, height - cut * 2);
                    var small = Resizer.Resize(new(width, height, rgba), part, width, height, across, down, TestContext.Current.CancellationToken);
                    var (columns, rows) = (Weights(part.Left, part.Width, across, width), Weights(part.Top, part.Height, down, height));
                    for (var y = 0; y < down; y++)
                        for (var x = 0; x < across; x++)
                            for (var c = 0; c < 4; c++)
                            {
                                double sum = 0;
                                foreach (var (row, weight) in rows[y])
                                    foreach (var (column, other) in columns[x]) sum += weight * other * rgba[(row * width + column) * 4 + c];
                                Assert.InRange(small.Rgba[(y * across + x) * 4 + c] - Math.Clamp(sum, 0, 255), -1, 1);
                            }
                }
    }

    /// <summary>A part narrower than a register is read with its neighbours. Whether those are transparent must not decide how the part is computed.</summary>
    [Theory, InlineData(1, 8), InlineData(26, 24)]
    public void What_lies_outside_a_narrow_part_changes_nothing(int left, int outside)
    {
        const int Width = 32, Height = 108, Part = 6;
        var rgba = new byte[Width * Height * 4];
        new Random(711).NextBytes(rgba);
        for (var i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        var before = Shrink();
        for (var y = 0; y < Height; y++) rgba[(y * Width + outside) * 4 + 3] = 0;
        Assert.Equal(before, Shrink());

        byte[] Shrink() => Resizer.Resize(new(Width, Height, rgba), new(left, 0, Part, Height), Width, Height, Part - 1, 73, TestContext.Current.CancellationToken).Rgba;
    }

    /// <summary>Catmull-Rom, as wide as the step from one result to the next, over the pixels that lie wholly in the part.</summary>
    private static (int At, double Weight)[][] Weights(double start, double length, int target, int source)
    {
        var step = length / target;
        return [.. Enumerable.Range(0, target).Select(i =>
        {
            var centre = start + (i + 0.5) * step;
            var near = Enumerable.Range(0, source).Where(at => at >= start - 1e-6 && at + 1 <= start + length + 1e-6)
                .Select(at => (At: at, Weight: Cubic(Math.Abs(at + 0.5 - centre) / Math.Max(1, step)))).ToArray();
            var all = near.Sum(one => one.Weight);
            return near.Where(one => one.Weight != 0).Select(one => (one.At, one.Weight / all)).ToArray();
        })];

        static double Cubic(double x) => x < 1 ? 1.5 * x * x * x - 2.5 * x * x + 1 : x < 2 ? -0.5 * x * x * x + 2.5 * x * x - 4 * x + 2 : 0;
    }
}
