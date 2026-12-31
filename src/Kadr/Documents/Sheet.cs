namespace Kadr.Documents;

/// <summary>The size of a sheet, from the shape it has in the photo.</summary>
internal static class Sheet
{
    /// <summary>
    /// Width and height in pixels, as many as the longest side of each direction has in the photo. A photo taken at a slant shortens one direction. The true
    /// proportions follow from the way parallel sides run together (Zhang and He, "Whiteboard scanning and image enhancement"), given that the middle of the photo
    /// is where the camera pointed.
    /// </summary>
    public static (double Width, double Height) Size(Quad quad, double middleX, double middleY, double longSide)
    {
        var (across, down) = (Math.Max(Length(quad.A, quad.B), Length(quad.D, quad.C)), Math.Max(Length(quad.A, quad.D), Length(quad.B, quad.C)));
        var ratio = Ratio(quad, middleX, middleY, longSide) ?? across / down;
        return across / down > ratio ? (across, across / ratio) : (down * ratio, down);
    }

    /// <summary>
    /// The sheet of which a part reaches out of the photo, with a straight cut where it does. The border of the photo is seldom parallel to the lines of text, so putting it in
    /// the place of a side would shear them. The missing direction is the one at right angles, in space, to the sides that are seen. Everything on the sheet that is in the
    /// photo stays, so some corners come to lie outside. Null when what is seen cannot be a sheet.
    /// </summary>
    public static Quad? Complete(Quad quad, int open, int width, int height)
    {
        // Turned until the first side is an open one.
        var turn = (open & 1) != 0 ? 0 : (open & 2) != 0 ? 1 : (open & 4) != 0 ? 2 : 3;
        var (middleX, middleY, size) = ((width - 1) / 2d, (height - 1) / 2d, Math.Max(width, height) * Usual);
        // In focal lengths from the middle, where the products below are those of directions in space.
        (double X, double Y) a = From(quad[turn]), b = From(quad[turn + 1]), c = From(quad[turn + 2]), d = From(quad[turn + 3]);
        var (left, right) = (Line(a, d), Line(b, c));
        // Where the two sides that are seen would meet.
        var far = Cross(left, right);
        var both = (open >> (turn + 2 & 3) & 1) != 0;
        // Lines across the sheet meet at a right angle to that. With one end in the photo it has to be on that end, and with none the camera is taken not to have been turned.
        var across = both ? (-far.Y, far.X, 0) : Cross(far, Line(c, d));
        var near = Outer(across, a, b, c, d);
        var other = both ? Outer(across, c, d, a, b) : Line(c, d);
        if (near is not { } first || other is not { } second) return null;
        var corners = new Spot?[] { Back(Cross(first, left)), Back(Cross(first, right)), Back(Cross(second, right)), Back(Cross(second, left)) };
        foreach (var corner in corners)
            if (corner is not { } s || !(s.X > -0.4 * width && s.X < 1.4 * width && s.Y > -0.4 * height && s.Y < 1.4 * height)) return null;
        return new(corners[(4 - turn) & 3]!.Value, corners[(5 - turn) & 3]!.Value, corners[(6 - turn) & 3]!.Value, corners[(7 - turn) & 3]!.Value);

        (double, double) From(Spot s) => ((s.X - middleX) / size, (s.Y - middleY) / size);
        Spot? Back((double X, double Y, double Z) p) => Math.Abs(p.Z) < 1e-9 ? null : new(p.X / p.Z * size + middleX, p.Y / p.Z * size + middleY);

        static (double X, double Y, double Z) Line((double X, double Y) p, (double X, double Y) q) => (p.Y - q.Y, q.X - p.X, p.X * q.Y - p.Y * q.X);
        static (double X, double Y, double Z) Cross((double X, double Y, double Z) p, (double X, double Y, double Z) q) => (p.Y * q.Z - p.Z * q.Y, p.Z * q.X - p.X * q.Z, p.X * q.Y - p.Y * q.X);

        // Of the lines across through one corner or the other, the one that leaves both corners on the side of the sheet.
        static (double X, double Y, double Z)? Outer((double X, double Y, double Z) across, (double X, double Y) one, (double X, double Y) two, (double X, double Y) c, (double X, double Y) d)
        {
            foreach (var (through, rest) in new[] { (one, two), (two, one) })
            {
                var line = Cross(across, (through.X, through.Y, 1));
                double At((double X, double Y) p) => line.X * p.X + line.Y * p.Y + line.Z;
                var side = At(c);
                if (side * At(d) > 0 && At(rest) * side >= -1e-12 * Math.Abs(side)) return line;
            }
            return null;
        }
    }

    private const double Usual = 0.75; // focal length of a phone, in longer sides of the photo
    private const double Flat = 0.0001; // the share by which distances along a side differ when it tells nothing about the lens; from ten times as much it is trusted

    private static double Length(Spot a, Spot b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double? Ratio(Quad quad, double middleX, double middleY, double longSide)
    {
        // In lengths of the longer side, so that nothing below depends on the size of the photo.
        (double X, double Y) one = From(quad.A), two = From(quad.B), three = From(quad.D), four = From(quad.C);
        var k2 = Volume(one, four, three) / Volume(two, four, three);
        var k3 = Volume(one, four, two) / Volume(three, four, two);
        if (!double.IsFinite(k2) || !double.IsFinite(k3)) return null;
        // The directions of the two sides in space, but for the focal length that x and y have to be divided by.
        var (ax, ay, az) = (k2 * two.X - one.X, k2 * two.Y - one.Y, k2 - 1);
        var (bx, by, bz) = (k3 * three.X - one.X, k3 * three.Y - one.Y, k3 - 1);
        // They are at right angles, which gives the focal length, unless one pair of sides is parallel in the photo: near that the last digit of a corner decides, so the usual
        // lens takes over. The corners are as far away as 1, k2, k2 + k3 - 1 and k3, and measured by the farthest it does not matter which one comes first. What no camera
        // people use would have is an error of measurement.
        var focal = Usual * Usual;
        var slant = Math.Min(Math.Abs(az), Math.Abs(bz)) / Math.Max(Math.Max(1, k2), Math.Max(k3, k2 + k3 - 1));
        if (slant > Flat && -(ax * bx + ay * by) / (az * bz) is > 0.3 and < 4 and var measured)
            focal += Math.Min(1, (slant - Flat) / (9 * Flat)) * (Math.Clamp(measured, 0.45, 1.6) - focal);
        var ratio = Math.Sqrt(((ax * ax + ay * ay) / focal + az * az) / ((bx * bx + by * by) / focal + bz * bz));
        var seen = (Length(quad.A, quad.B) + Length(quad.D, quad.C)) / (Length(quad.A, quad.D) + Length(quad.B, quad.C));
        return double.IsFinite(ratio) && ratio / seen is > 0.4 and < 2.5 ? ratio : null;

        (double, double) From(Spot s) => ((s.X - middleX) / longSide, (s.Y - middleY) / longSide);

        // (a × b) · c, all with a third coordinate of one.
        static double Volume((double X, double Y) a, (double X, double Y) b, (double X, double Y) c) =>
            (a.Y - b.Y) * c.X + (b.X - a.X) * c.Y + a.X * b.Y - a.Y * b.X;
    }
}

/// <summary>The one way to see a rectangle in perspective that puts its corners where they are.</summary>
internal readonly struct Perspective
{
    private readonly double _a, _b, _c, _d, _e, _f, _g, _h; // x = (a·u + b·v + c) / (g·u + h·v + 1)

    /// <summary>From 0, 0 to 1, 1 into the quad.</summary>
    public Perspective(Quad q)
    {
        double dx1 = q.B.X - q.C.X, dx2 = q.D.X - q.C.X, dx3 = q.A.X - q.B.X + q.C.X - q.D.X, dy1 = q.B.Y - q.C.Y, dy2 = q.D.Y - q.C.Y, dy3 = q.A.Y - q.B.Y + q.C.Y - q.D.Y;
        var size = dx1 * dy2 - dx2 * dy1;
        (_g, _h) = ((dx3 * dy2 - dx2 * dy3) / size, (dx1 * dy3 - dx3 * dy1) / size);
        (_a, _b, _c) = (q.B.X - q.A.X + _g * q.B.X, q.D.X - q.A.X + _h * q.D.X, q.A.X);
        (_d, _e, _f) = (q.B.Y - q.A.Y + _g * q.B.Y, q.D.Y - q.A.Y + _h * q.D.Y, q.A.Y);
    }

    public Spot this[double u, double v]
    {
        get
        {
            var w = _g * u + _h * v + 1;
            return new((_a * u + _b * v + _c) / w, (_d * u + _e * v + _f) / w);
        }
    }

    /// <summary>Where a point of the photo lies on the sheet.</summary>
    public Spot Back(double x, double y)
    {
        double a = _a - _g * x, b = _b - _h * x, c = x - _c, d = _d - _g * y, e = _e - _h * y, f = y - _f;
        var size = a * e - b * d;
        return new((c * e - b * f) / size, (a * f - c * d) / size);
    }
}
