using Kadr.Codecs;

namespace Kadr.Documents;

/// <summary>Photos of paper documents: the way from the file to the finished sheet.</summary>
internal static class Paper
{
    private const int Look = 1000; // the longer side of the picture in which the sheet is looked for; a quarter of a phone photo is just enough

    public static bool Wanted(ReadOnlySpan<PhotoRequest> requests)
    {
        foreach (var request in requests) if (request.Document is not null) return true;
        return false;
    }

    /// <summary>Requests without a document go back to the engine together, the others are made one after another, each as if it were the only one. The sheet is looked for once.</summary>
    public static PhotoResult[] Process(ReadOnlySpan<byte> data, PhotoHeader header, int table, ReadOnlySpan<PhotoRequest> requests, PhotoLimits limits, CancellationToken ct, out bool attemptedTiff, Pixels? ready = null)
    {
        attemptedTiff = false;
        var results = new PhotoResult[requests.Length];
        var left = new Engine.Leftover { Tried = ready is not null, Picture = ready };
        List<PhotoRequest> plain = [];
        foreach (var request in requests) if (request.Document is null) plain.Add(request);
        if (plain.Count > 0)
        {
            var made = Engine.Process(data, header, table, plain.ToArray(), limits, ct, out attemptedTiff, left, ready);
            for (int i = 0, next = 0; i < results.Length; i++) if (requests[i].Document is null) results[i] = made[next++];
        }
        var source = new Source(data, header, table, limits, ct, left);
        var found = new List<(PhotoCrop Crop, Quad? Page, bool Doubt)>();
        var turned = new Dictionary<(PhotoCrop, Quad?), int>();
        for (var i = 0; i < results.Length; i++)
        {
            if (requests[i].Document is not { } document) continue;
            var crop = requests[i].Crop ?? new(0, 0, source.Width, source.Height);
            if (crop.X < 0 || crop.Y < 0 || (long)crop.X + crop.Width > source.Width || (long)crop.Y + crop.Height > source.Height)
            {
                results[i] = new PhotoResult.Rejected(PhotoRejection.CropOutside, $"The crop reaches outside the {source.Width}×{source.Height} photo.");
                continue;
            }
            // The frame size is fixed before we find or rotate the sheet.
            if (requests[i] is { Fit: PhotoFit.Pad, Width: int w, Height: int h } frame && Engine.CheckOutput(frame, w, h, limits) is { } tooLarge)
            {
                results[i] = tooLarge;
                continue;
            }
            Quad? sheet = null;
            var doubt = false;
            if (document.Sheet is { } given) sheet = new(Corner(given.TopLeft), Corner(given.TopRight), Corner(given.BottomRight), Corner(given.BottomLeft));
            else if (document.Straighten)
            {
                var known = found.FindIndex(one => one.Crop == crop);
                if (known < 0)
                {
                    if (!source.Find(data, crop, out sheet, out doubt))
                    {
                        results[i] = Engine.Unreadable(header, source.Missing);
                        continue;
                    }
                    found.Add((crop, sheet, doubt));
                }
                else (_, sheet, doubt) = found[known];
            }
            results[i] = Make(data, source, requests[i], i, crop, sheet, doubt, turned, limits, ct);
        }
        attemptedTiff |= header.Format == PhotoFormat.Tiff && ready is null && left.Tried;
        return results;

        Spot Corner(PhotoPoint p) => new(p.X * source.Width, p.Y * source.Height);
    }

    /// <summary>The sheet as an application sees it, or null.</summary>
    public static PhotoSheet? Find(ReadOnlySpan<byte> data, PhotoHeader header, int table, PhotoLimits limits, CancellationToken ct)
    {
        var source = new Source(data, header, table, limits, ct, new());
        return source.Find(data, new(0, 0, source.Width, source.Height), out var sheet, out _) && sheet is { } quad ? source.Public(quad) : null;
    }

    private static PhotoResult Make(ReadOnlySpan<byte> data, Source source, PhotoRequest request, int index, PhotoCrop crop, Quad? page, bool doubt, Dictionary<(PhotoCrop, Quad?), int> turned, PhotoLimits limits, CancellationToken ct)
    {
        var document = request.Document!;
        double width = crop.Width, height = crop.Height;
        if (page is { } sheet)
        {
            (width, height) = Sheet.Size(sheet, source.Width / 2d, source.Height / 2d, Math.Max(source.Width, source.Height));
            // Never more pixels than were there.
            var shrink = Math.Min(1, Math.Min(Math.Sqrt((double)crop.Width * crop.Height / (width * height)), Math.Max(crop.Width, crop.Height) / Math.Max(width, height)));
            (width, height) = (width * shrink, height * shrink);
            var round = Math.Round(width) * Math.Round(height) > (double)crop.Width * crop.Height ? MidpointRounding.ToZero : MidpointRounding.ToEven;
            (width, height) = (Math.Max(1, Math.Round(width, round)), Math.Max(1, Math.Round(height, round)));
        }
        // From here on the sheet is the photo.
        var focus = request.Focus;
        if (focus is { } place)
        {
            var (x, y) = (place.X * source.Width, place.Y * source.Height);
            var spot = page is { } quad ? new Perspective(quad).Back(x, y) : new Spot((x - crop.X) / crop.Width, (y - crop.Y) / crop.Height);
            focus = new(double.IsFinite(spot.X) ? Math.Clamp(spot.X, 0, 1) : 0.5, double.IsFinite(spot.Y) ? Math.Clamp(spot.Y, 0, 1) : 0.5);
        }
        // This is told from one picture of the sheet, the same whatever is asked for, so that a small result never lies another way than a large one.
        var turns = 0;
        Pixels? seen = null;
        if (document.Upright && !turned.TryGetValue((crop, page), out turns))
        {
            var shrink = Math.Min(1, Math.Sqrt(Upright.Looked / (width * height)));
            var across = Math.Max(1, (int)Math.Round(width * shrink));
            var down = Math.Max(1, (int)Math.Round(height * shrink));
            seen = Read(data, 0, new(0, 0, width, height), across, down, null);
            if (seen is null) return Engine.Unreadable(source.Header, source.Missing);
            turned[(crop, page)] = turns = Upright.Turns(seen, ct) ?? 0;
        }
        if (Plan(turns, out var planned) is { } no) return no;
        var order = planned!;
        // Often that picture is what was asked for. A sheet that was straightened and then turned is not quite the same as one straightened the other way up.
        var picture = seen is not null && (page is null || turns == 0) && (request.Background is null || request.Background == PhotoColor.White)
            && order.Part.Width * order.Part.Height == width * height
            && (order.Across, order.Down) == (turns is 1 or 3 ? (seen.Height, seen.Width) : (seen.Width, seen.Height))
            ? Turn.Upright(seen, Way(turns))
            : Read(data, turns, order.Part, order.Across, order.Down, request.Background);
        if (picture is null) return Engine.Unreadable(source.Header, source.Missing);
        // A sheet that was pointed out or found is one even when little of its paper is seen.
        // Where one may lie on a table, the table could pass for paper and the letters would be lost.
        var light = document.EvenLight && !doubt ? Light.Of(picture, page is not null, ct) : null;
        light?.Apply(picture, ct);
        if (page is not null) Engine.Flatten(picture, request.Background ?? PhotoColor.White); // where the sheet reaches out of the photo
        if (document.Sharpen && (light is not null || page is not null || !document.EvenLight)) Sharpener.Apply(picture, ct);
        var result = Engine.Save(picture, order, source.Header, ct, page is { } straightened ? source.Public(straightened) : null);
        if (result is PhotoResult.Done done) done.DocumentTurn = turns * 90;
        return result;

        // The sheet may be turned clockwise by quarters first, and is then the photo.
        PhotoResult.Rejected? Plan(int turns, out Engine.Order? order)
        {
            var place = focus is { } p ? turns switch { 1 => new(1 - p.Y, p.X), 2 => new(1 - p.X, 1 - p.Y), 3 => new(p.Y, 1 - p.X), _ => p } : focus;
            var (across, down) = turns is 1 or 3 ? ((int)height, (int)width) : ((int)width, (int)height);
            return Engine.Plan(index, request with { Crop = null, Focus = place }, new(source.Header.Format, across, down), 1, limits, out order);
        }

        Pixels? Read(ReadOnlySpan<byte> data, int turns, Area part, int across, int down, PhotoColor? background)
        {
            Pixels? picture;
            if (page is { } quad)
            {
                var view = new Perspective(new(quad[4 - turns], quad[5 - turns], quad[6 - turns], quad[7 - turns]));
                var (wide, high) = turns is 1 or 3 ? (height, width) : (width, height);
                var cut = new Area(part.Left / wide, part.Top / high, part.Width / wide, part.Height / high);
                var wanted = new Quad(view[cut.Left, cut.Top], view[cut.Left + cut.Width, cut.Top], view[cut.Left + cut.Width, cut.Top + cut.Height], view[cut.Left, cut.Top + cut.Height]);
                if (source.Read(data, wanted, crop, across, down) is not var (large, there)) return null;
                source.Flatten(large, background);
                return Straightener.Straighten(large, there, new(0, 0, 1, 1), across, down, ct);
            }
            part = Turn.Back(part, Way(turns), crop.Width, crop.Height);
            if (turns is 1 or 3) (across, down) = (down, across);
            picture = source.Read(data, new(part.Left + crop.X, part.Top + crop.Y, part.Width, part.Height), across, down);
            if (picture is null) return null;
            source.Flatten(picture, background);
            return Turn.Upright(picture, Way(turns));
        }

        // As EXIF calls it.
        static int Way(int turns) => turns switch { 1 => 6, 2 => 3, 3 => 8, _ => 1 };
    }

    /// <summary>The file as something parts can be read from, turned upright. Places are counted in pixels from the upper left corner of the upright photo.</summary>
    private sealed class Source
    {
        private readonly int _table, _orientation;
        private readonly Colour? _colour;
        private readonly PhotoLimits _limits;
        private readonly CancellationToken _ct;
        private readonly Engine.Leftover _left;
        private Pixels? _whole; // of a format that is read only at once

        public Source(ReadOnlySpan<byte> data, PhotoHeader header, int table, PhotoLimits limits, CancellationToken ct, Engine.Leftover left)
        {
            (Header, _table, _limits, _ct, _left) = (header, table, limits, ct, left);
            (_orientation, _colour) = (new Exif(data, header.Format, table).Orientation, Colour.Of(data, header.Format, table));
            (Width, Height) = _orientation >= 5 ? (header.Height, header.Width) : (header.Width, header.Height);
        }

        /// <summary>What the file needs that cannot be read here, when that is why nothing was read.</summary>
        public string? Missing => _left.Missing;

        public PhotoHeader Header { get; }
        public int Width { get; }
        public int Height { get; }

        /// <summary>False when the file is damaged. No sheet is null.</summary>
        public bool Find(ReadOnlySpan<byte> data, PhotoCrop crop, out Quad? page, out bool doubt)
        {
            (page, doubt) = (null, false);
            var scale = Math.Min(1, Look / (double)Math.Max(crop.Width, crop.Height));
            var (width, height) = (Math.Max(1, (int)Math.Round(crop.Width * scale)), Math.Max(1, (int)Math.Round(crop.Height * scale)));
            if (Read(data, new(crop.X, crop.Y, crop.Width, crop.Height), width, height, 1) is not { } picture) return false;
            Flatten(picture, null);
            if (PageFinder.Find(picture, out doubt, _ct) is not { } quad) return true;
            double back = crop.Width / (double)width, backY = crop.Height / (double)height;
            // The corner that is upper left in the photo comes first, whichever the sheet calls so.
            var first = 0;
            for (var i = 1; i < 4; i++) if (quad[i].X + quad[i].Y < quad[first].X + quad[first].Y) first = i;
            page = new(Large(quad[first]), Large(quad[first + 1]), Large(quad[first + 2]), Large(quad[first + 3]));
            return true;

            Spot Large(Spot s) => new(crop.X + (s.X + 0.5) * back, crop.Y + (s.Y + 0.5) * backY);
        }

        /// <summary>An upright part of the photo at the given size, or null for a damaged file.</summary>
        public Pixels? Read(ReadOnlySpan<byte> data, Area part, int width, int height, double detail = 2) =>
            ReadStored(data, Turn.Back(part, _orientation, Header.Width, Header.Height), _orientation >= 5 ? height : width, _orientation >= 5 ? width : height, detail) is { } stored ? Turn.Upright(stored, _orientation) : null;

        /// <summary>
        /// What is needed of the photo to lay a sheet flat, still as it is stored, and where the sheet lies in it. It is not much larger than the result, so that the filter which
        /// lays the sheet flat has no pixel to pass over.
        /// </summary>
        public (Pixels Picture, Quad There)? Read(ReadOnlySpan<byte> data, Quad sheet, PhotoCrop crop, int across, int down)
        {
            // How many pixels of the photo there are to one of the result, where there are the most.
            var most = 0d;
            var view = new Perspective(sheet);
            for (var i = 0; i < 4; i++)
            {
                double u = i & 1, v = i >> 1, stepU = (u == 0 ? 1 : -1) / 64d, stepV = (v == 0 ? 1 : -1) / 64d;
                Spot at = view[u, v], right = view[u + stepU, v], below = view[u, v + stepV];
                most = Math.Max(most, Math.Max(Distance(at, right) * 64 / across, Distance(at, below) * 64 / down));
            }
            const double Room = 1.3; // pixels to one, which the filter still takes without visible steps
            var scale = Math.Min(1, Room / most);
            double left = Header.Width, top = Header.Height, rightmost = 0, bottom = 0;
            Span<Spot> corners = stackalloc Spot[4];
            var limits = Turn.Back(new(crop.X, crop.Y, crop.Width, crop.Height), _orientation, Header.Width, Header.Height);
            for (var i = 0; i < 4; i++)
            {
                var place = Turn.Back(new(sheet[i].X, sheet[i].Y, 0, 0), _orientation, Header.Width, Header.Height);
                corners[i] = new(place.Left, place.Top);
                (left, top, rightmost, bottom) = (Math.Min(left, place.Left), Math.Min(top, place.Top), Math.Max(rightmost, place.Left), Math.Max(bottom, place.Top));
            }
            // A little more than the sheet, because the filter looks around.
            var margin = 3 / scale;
            (left, top) = (Math.Clamp(Math.Floor(left - margin), limits.Left, limits.Left + limits.Width - 1), Math.Clamp(Math.Floor(top - margin), limits.Top, limits.Top + limits.Height - 1));
            var wide = Math.Clamp(Math.Ceiling(rightmost + margin) - left, 1, limits.Left + limits.Width - left);
            var high = Math.Clamp(Math.Ceiling(bottom + margin) - top, 1, limits.Top + limits.Height - top);
            var (width, height) = (Math.Max(1, (int)Math.Round(wide * scale)), Math.Max(1, (int)Math.Round(high * scale)));
            if (ReadStored(data, new(left, top, wide, high), width, height, 2) is not { } picture) return null;
            for (var i = 0; i < 4; i++) corners[i] = new((corners[i].X - left) * width / wide, (corners[i].Y - top) * height / high);
            return (picture, new(corners[0], corners[1], corners[2], corners[3]));

            static double Distance(Spot a, Spot b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
        }

        /// <summary>A part of the photo as it is stored, in sRGB.</summary>
        private Pixels? ReadStored(ReadOnlySpan<byte> data, Area part, int width, int height, double detail)
        {
            Pixels? picture;
            if (Header.Format == PhotoFormat.Jpeg)
            {
                // A detail of two, twice the target, is what the resize needs to lose nothing. Mixing pixels in a scale that differs a lot from sRGB would change how light they are.
                var scale = _colour is { LevelsFromSrgb: > 12 } ? 1 : Math.Max(width / part.Width, height / part.Height) * detail;
                if (Jpeg.Open(data, scale, Header.Pixels, _ct, _colour is { Ink: true }, part) is not { } jpeg || Engine.Shrunk(Header, jpeg.Frame) is not { } shrunk) return null;
                var early = _colour is { LevelsFromSrgb: > 2 };
                Rows rows = early ? new Converted(jpeg, _colour!) : jpeg;
                rows = Resizer.Resize(rows, part.Scale(shrunk), Header.Width * shrunk, Header.Height * shrunk, width, height, _ct, jpeg.Frame);
                picture = rows.Whole(data);
                if (picture is null || !jpeg.Sound(data)) return null;
                if (!early) _colour?.Apply(picture, _ct);
                return picture;
            }
            if (_whole is null)
            {
                if (!_left.Tried)
                {
                    var colour = _colour;
                    (_left.Tried, _left.Picture, _left.Missing) = (true, Engine.Decode(data, Header, _table, _limits, ref colour, out var missing, _ct), missing);
                    _left.Colour = colour;
                }
                if (_left.Picture is not { } whole || whole.Width != Header.Width || whole.Height != Header.Height) return null;
                _left.Colour?.Apply(whole, _ct);
                (_whole, _left.Picture) = (whole, null);
            }
            picture = Resizer.Resize(_whole, part, Header.Width, Header.Height, width, height, _ct, new(0, 0, Header.Width, Header.Height));
            return picture == _whole ? picture with { Rgba = [.. picture.Rgba] } : picture; // what comes next writes over the pixels
        }

        /// <summary>Paper is not transparent.</summary>
        public void Flatten(Pixels picture, PhotoColor? background)
        {
            if (Header.Format != PhotoFormat.Jpeg) Engine.Flatten(picture, background ?? PhotoColor.White);
        }

        public PhotoSheet Public(Quad quad)
        {
            return new(Place(quad.A), Place(quad.B), Place(quad.C), Place(quad.D));

            PhotoPoint Place(Spot s) => new(s.X / Width, s.Y / Height);
        }
    }
}
