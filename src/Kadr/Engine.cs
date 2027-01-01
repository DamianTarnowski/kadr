using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kadr.Codecs;

namespace Kadr;

/// <summary>Decode, shrink the wanted part, turn the small picture upright, encode. Everything except the codecs is ours.</summary>
internal static class Engine
{
    private const int LossyWebPMaxSide = 16_383;

    /// <summary>
    /// One result to make: the part of the photo as it is stored, the size of that part afterwards, still before it is turned upright, and the size of the file.
    /// </summary>
    internal sealed record Order(int Index, PhotoRequest Request, Area Part, int Across, int Down, int Width, int Height)
    {
        /// <summary>The file to hand out instead of a new one, when the picture turns out to be sound.</summary>
        public Bare? Kept { get; init; }

        /// <summary>Whether the result has the pixels of the stored picture and no others.</summary>
        public bool Same(PhotoHeader header) => Request is { Overlay: null, Document: null } && (Across, Down, Width, Height) == (header.Width, header.Height, header.Width, header.Height)
            && Part.Width > header.Width - 0.001 && Part.Height > header.Height - 0.001; // a part hardly smaller than the whole rounds to the same size
    }

    /// <summary>The whole picture after the ordinary results, for those of a document, so that it is not decoded again.</summary>
    internal sealed class Leftover
    {
        public bool Tried { get; set; }
        public Pixels? Picture { get; set; }

        /// <summary>What still has to be done to its colours.</summary>
        public Colour? Colour { get; set; }

        /// <summary>What was missing here to read it.</summary>
        public string? Missing { get; set; }
    }

    /// <summary>
    /// The whole photo in any format but JPEG, which is read row by row. Null when it is damaged, and when something is <paramref name="missing"/> here to read it.
    /// The colours of an HDR photo with more than 8 bits are converted on the way, and there is none left in <paramref name="colour"/>.
    /// Four inks stay what they are when there is a colour profile for them.
    /// </summary>
    internal static Pixels? Decode(ReadOnlySpan<byte> data, PhotoHeader header, int table, PhotoLimits limits, ref Colour? colour, out string? missing, CancellationToken ct)
    {
        missing = null;
        var bright = header.Format is PhotoFormat.Png or PhotoFormat.Avif ? colour as HighRange : null;
        if (bright is not null) colour = null;
        return header.Format switch
        {
            PhotoFormat.Png => Png.Decode(data, header.Pixels, ct, bright),
            PhotoFormat.WebP => WebP.Decode(data, header.Pixels, ct),
            PhotoFormat.Gif => Gif.Decode(data, header.Pixels, ct),
            PhotoFormat.Bmp => Bmp.Decode(data, header.Pixels, ct),
            PhotoFormat.Avif => Avif.Decode(data, limits.MaxPixels, out missing, ct, bright),
            PhotoFormat.Tiff => Tiff.Decode(data, table, colour is { Ink: true }, header.Pixels, out missing, ct),
            _ => throw new UnreachableException($"There is no decoder for {header.Format}."),
        };
    }

    internal static PhotoResult.Rejected Unreadable(PhotoHeader header, string? missing) =>
        Photo.NotSupported(header.Format, missing) ?? new(PhotoRejection.Damaged, $"The {header.Format} file is damaged or cut short.");

    /// <summary>
    /// One result for every request, all of them for the same page, which a TIFF has a <paramref name="table"/> for. The photo is read once, as large as the largest of them needs, unless its pixels are <paramref name="ready"/>.
    /// Those are written over.
    /// </summary>
    public static PhotoResult[] Process(ReadOnlySpan<byte> data, PhotoHeader header, int table, ReadOnlySpan<PhotoRequest> requests, PhotoLimits limits, CancellationToken ct, Leftover? left = null, Pixels? ready = null) =>
        Process(data, header, table, requests, limits, ct, out _, left, ready);

    /// <summary>Also tells whether the TIFF decoder ran, including a failed attempt.</summary>
    public static PhotoResult[] Process(ReadOnlySpan<byte> data, PhotoHeader header, int table, ReadOnlySpan<PhotoRequest> requests, PhotoLimits limits, CancellationToken ct, out bool attemptedTiff, Leftover? left = null, Pixels? ready = null)
    {
        attemptedTiff = false;
        if (Motion.Wanted(data, header, requests, out var reel)) return Motion.Process(data, header, reel, requests, limits, ct);
        if (Documents.Paper.Wanted(requests)) return Documents.Paper.Process(data, header, table, requests, limits, ct, out attemptedTiff, ready);
        var results = new PhotoResult[requests.Length];
        var orientation = new Exif(data, header.Format, table).Orientation;
        var orders = new List<Order>(requests.Length);
        for (var i = 0; i < requests.Length; i++)
            if (Plan(i, requests[i], header, orientation, limits, out var order) is { } no) results[i] = no;
            else orders.Add(order!);
        if (orders.Count == 0) return results;

        // Twice the target keeps the detail that the final resize needs.
        var (scale, all) = (0d, orders[0].Part);
        for (var i = 0; i < orders.Count; i++)
        {
            var part = orders[i].Part;
            scale = Math.Max(scale, Math.Max(orders[i].Across / part.Width, orders[i].Down / part.Height) * 2);
            if (i > 0) all = Area.Around(all, part);
        }
        var colour = Colour.Of(data, header.Format, table);
        // A decoder that shrinks mixes pixels before their colours can be converted. In a scale as different as a linear one that would show.
        if (colour is { LevelsFromSrgb: > 12 }) scale = 1;
        if (orientation == 1 && (colour is null || colour == Colour.Unknown) && orders.Exists(order => order.Request.KeepEncoded && order.Same(header)) && Bare.Of(data, header) is { } bare)
        {
            var given = false;
            for (var i = 0; i < orders.Count; i++)
            {
                if (!orders[i].Request.KeepEncoded || !orders[i].Same(header) || !Fits(orders[i].Request, bare)) continue;
                orders[i] = orders[i] with { Kept = given ? bare with { File = [.. bare.File] } : bare }; // whoever changes the bytes of one result must not change another
                given = true;
            }
            if (given) data = bare.File; // so that whoever gets this file gets one that has been read in full
        }
        var jpeg = header.Format == PhotoFormat.Jpeg ? Jpeg.Open(data, scale, header.Pixels, ct, colour is { Ink: true }, all) : null;
        string? missing = null;
        attemptedTiff = header.Format == PhotoFormat.Tiff && ready is null;
        var picture = header.Format == PhotoFormat.Jpeg ? null : ready ?? Decode(data, header, table, limits, ref colour, out missing, ct);
        if (jpeg is null && picture is null)
        {
            if (left is not null) (left.Tried, left.Missing) = (true, missing);
            return Damaged();
        }
        if (picture is { Spare: true }) Renounce();
        var frame = jpeg?.Frame ?? new(0, 0, picture?.Width ?? 0, picture?.Height ?? 0);
        // The decoder must have seen the picture that was checked against the limits, not another one hidden in the same file.
        if (Shrunk(header, frame) is not { } shrunk) return Damaged();
        var (right, bottom) = (header.Width * shrunk, header.Height * shrunk);
        ct.ThrowIfCancellationRequested();

        // Mixing pixels in a scale that differs a lot from sRGB would make the small photo lighter or darker than the large one. Otherwise colours are
        // converted after the resize, when there are fewer pixels.
        var early = colour is { LevelsFromSrgb: > 2 } ? colour : null;
        var late = early is null ? colour : null;
        if (jpeg is not null) return FromRows(data, jpeg);

        early?.Apply(picture!, ct);
        for (var i = 0; i < orders.Count; i++)
        {
            var small = Resizer.Resize(picture!, orders[i].Part.Scale(shrunk), right, bottom, orders[i].Across, orders[i].Down, ct, frame);
            // What comes next writes over the pixels, and the large picture is still needed until the last of the results.
            if (i == orders.Count - 1)
            {
                if (left is not null && ready is not null && small == picture) small = small with { Rgba = [.. small.Rgba] }; // the document is made of the same pixels
                // Next to a large result it would take too much memory.
                if (left is not null && small.Rgba.Length <= picture!.Rgba.Length / 4) (left.Tried, left.Picture, left.Colour) = (true, picture, late);
                picture = null!;
            }
            else if (small == picture) small = small with { Rgba = [.. small.Rgba] };
            late?.Apply(small, ct);
            Finish(small, orders[i]);
        }
        return results;

        // A JPEG has no transparency, so there is no need to see all of it before the first row is resized, and it is never in memory whole. Whether the file was in
        // order is known only at its end.
        PhotoResult[] FromRows(ReadOnlySpan<byte> data, Jpeg jpeg)
        {
            Rows large = early is null ? jpeg : new Converted(jpeg, early);
            if (orders is not [var only])
            {
                // The large picture, then half of it, a quarter and so on. Small results begin with those, because a filter would have to go through all of its pixels.
                List<Shared> sizes = [new(large)];
                var halvings = orders.ConvertAll(Halvings);
                while (sizes.Count <= halvings.Max()) sizes.Add(new(new Halved(sizes[^1].Add())));
                var readers = halvings.Select(times => sizes[times].Add()).ToArray();
                var several = orders.Select((order, i) => Smaller(readers[i], order, halvings[i])).ToArray();
                if (Shared.Collect(data, several, readers, orientation) is not { } pictures || !jpeg.Sound(data)) return Damaged();
                if (jpeg.Spare(data)) Renounce();
                for (var i = 0; i < pictures.Length; i++)
                {
                    results[orders[i].Index] = Save(pictures[i], orders[i], header, ct);
                    pictures[i] = null!;
                }
                return results;
            }
            if (only.Kept is { } kept)
            {
                var read = new Seen(large);
                var row = new byte[large.Width * 4];
                for (var y = 0; y < large.Height; y++) if (!read.Next(data, row)) return Damaged();
                if (!jpeg.Sound(data)) return Damaged();
                results[only.Index] = jpeg.Spare(data) ? Process(data, header, table, [only.Request with { KeepEncoded = false }], limits, ct)[0] : Result(kept, read.Look, only, header);
                return results;
            }
            var rows = Smaller(large, only);
            if (orientation != 1)
            {
                if (Turn.Upright(rows, data, orientation) is not { } upright) return Damaged();
                rows = new Kept(upright);
            }
            var request = only.Request;
            // A WebP file is made of a picture that is there whole. Nothing is gained by handing that over in rows when it had to be turned.
            if ((orientation == 1 || request.Output == PhotoOutput.Jpeg) && request is { Fit: not (PhotoFit.Pad or PhotoFit.Smart), MaxOutputBytes: null, Output: PhotoOutput.Jpeg or PhotoOutput.WebP })
            {
                // These two are saved as the rows come.
                if (request.Overlay is { } overlay) rows = new Covered(rows, overlay, ct);
                var seen = new Seen(rows);
                var file = request.Output == PhotoOutput.Jpeg ? JpegWriter.Encode(seen, data, request.Quality, FullChroma(request.Quality), ct) : WebP.EncodeLossy(seen, data, request.Quality, ct);
                if (!jpeg.Sound(data)) return Damaged();
                results[only.Index] = Result(file, request.Quality, seen.Look, only, header);
                return results;
            }
            if (rows.Whole(data) is not { } whole || !jpeg.Sound(data)) return Damaged();
            results[only.Index] = Save(whole, only, header, ct);
            return results;
        }

        // How often the picture can be halved for this result. The filter is left with at least three times as much as it has to give, so nothing is seen of that.
        int Halvings(Order order)
        {
            var spare = Math.Min(order.Part.Width / order.Across, order.Part.Height / order.Down) * shrunk;
            var times = 0;
            while (spare >= 6 && ((frame.Left | frame.Top) >> times & 1) == 0) (times, spare) = (times + 1, spare / 2);
            return times;
        }

        Rows Smaller(Rows large, Order order, int halvings = 0)
        {
            var size = 1d / (1 << halvings);
            var rows = Resizer.Resize(large, order.Part.Scale(shrunk * size), right * size, bottom * size, order.Across, order.Down, ct, new(frame.Left >> halvings, frame.Top >> halvings, 0, 0));
            return late is null ? rows : new Converted(rows, late);
        }

        void Finish(Pixels small, Order order) => results[order.Index] = Save(Turn.Upright(small, orientation), order, header, ct);

        // A file with something behind the data of its picture is not handed on.
        void Renounce()
        {
            for (var i = 0; i < orders.Count; i++) orders[i] = orders[i] with { Kept = null };
        }

        PhotoResult[] Damaged()
        {
            var no = Unreadable(header, missing);
            foreach (var order in orders) results[order.Index] = no;
            return results;
        }
    }

    internal static PhotoResult.Rejected? Plan(int index, PhotoRequest request, PhotoHeader header, int orientation, PhotoLimits limits, out Order? order)
    {
        order = null;
        var (width, height) = orientation >= 5 ? (header.Height, header.Width) : (header.Width, header.Height);
        var crop = request.Crop ?? new(0, 0, width, height);
        if (crop.X < 0 || crop.Y < 0 || (long)crop.X + crop.Width > width || (long)crop.Y + crop.Height > height)
            return new(PhotoRejection.CropOutside, $"The crop reaches outside the {width}×{height} photo.");
        var (part, targetWidth, targetHeight) = Measure(crop, request, width, height);
        var (savedWidth, savedHeight) = request.Fit switch
        {
            PhotoFit.Pad => (request.Width!.Value, request.Height!.Value),
            PhotoFit.Smart when Measure(crop, request with { Fit = PhotoFit.Cover }, width, height) is var cover => (Math.Min(cover.Width, targetWidth), Math.Min(cover.Height, targetHeight)),
            _ => (targetWidth, targetHeight),
        };
        if (request.Fit == PhotoFit.Smart && (targetWidth > savedWidth || targetHeight > savedHeight))
        {
            var times = Subject.Times(targetWidth, targetHeight, crop.Width, crop.Height);
            (targetWidth, targetHeight) = (targetWidth * times, targetHeight * times);
        }
        if (CheckOutput(request, savedWidth, savedHeight, limits) is { } no) return no;
        var (across, down) = orientation >= 5 ? (targetHeight, targetWidth) : (targetWidth, targetHeight);
        order = new(index, request, Turn.Back(part, orientation, header.Width, header.Height), across, down, savedWidth, savedHeight);
        return null;
    }

    internal static PhotoResult.Rejected? CheckOutput(PhotoRequest request, int savedWidth, int savedHeight, PhotoLimits limits)
    {
        // Only a frame can make the result larger than the photo. The size asked for may come from outside, as the photo does, so the limits hold for it too.
        if (request.Fit == PhotoFit.Pad && Photo.CheckSize(savedWidth, savedHeight, limits) is { } no) return new(PhotoRejection.OutputTooLarge, $"The frame: {no.Message}");
        var maxSide = request.Output switch { PhotoOutput.WebP or PhotoOutput.Auto => LossyWebPMaxSide, PhotoOutput.WebPLossless => Vp8LWriter.MaxSide, PhotoOutput.Avif => AvifWriter.MaxSide, _ => int.MaxValue };
        if (Math.Max(savedWidth, savedHeight) > maxSide)
            return new(PhotoRejection.OutputTooLarge, $"{savedWidth}×{savedHeight} does not fit in {request.Output}, which ends at {maxSide} pixels a side.");
        return null;
    }

    internal static PhotoResult Save(Pixels picture, Order order, PhotoHeader header, CancellationToken ct, PhotoSheet? page = null)
    {
        var request = order.Request;
        // Colours under full transparency must not get out, and here they would.
        if (order.Kept is { } kept && (kept.Deep ? picture.NothingHidden : MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan()).IndexOfAnyInRange(1u, 0xFFFFFFu) < 0)) return Result(kept, Look.At(picture), order, header);
        if (picture.Width > order.Width || picture.Height > order.Height) picture = Cut(picture, order.Width, order.Height, ct);
        picture = Dress(picture, order, request.Overlay?.For(order.Width, order.Height, ct));
        ct.ThrowIfCancellationRequested();
        var look = Look.At(picture);
        if (request.Output == PhotoOutput.Auto)
        {
            // In a photo hardly any pixels are equal, and lossless files of photos are many times larger. There is no need to try.
            var output = PhotoOutput.WebP;
            var (lossy, lowered) = Encode(picture, request with { Output = output }, ct);
            if (Flat(picture) && WebP.EncodeLossless(picture, ct) is { } exact && !(exact.Length > request.MaxOutputBytes) && (lossy is null || lowered < request.Quality || exact.Length <= lossy.Length * 5L / 4))
                (lossy, lowered, output) = (exact, null, PhotoOutput.WebPLossless);
            return Result(lossy, lowered, look, order with { Request = request with { Output = output } }, header, page);
        }
        var (file, quality) = Encode(picture, request, ct);
        return Result(file, quality, look, order, header, page);
    }

    /// <summary>Whether a file that is there already is what was asked for.</summary>
    private static bool Fits(PhotoRequest request, Bare bare) => (bare.Output == request.Output || request.Output == PhotoOutput.Auto && bare.Output is PhotoOutput.WebP or PhotoOutput.WebPLossless)
        && (request.Background is null || bare.Output == PhotoOutput.Jpeg) && !(bare.File.Length > request.MaxOutputBytes);

    private static PhotoResult.Done Result(Bare kept, Look look, Order order, PhotoHeader header) => new(kept.File, kept.Output, null, order.Width, order.Height, look, header);

    /// <summary>What is around the small upright picture, under it and over it. All but the frame around it is done in place.</summary>
    internal static Pixels Dress(Pixels picture, Order order, PhotoOverlay.Fitted? overlay)
    {
        var request = order.Request;
        if (request.Fit == PhotoFit.Pad) picture = Pad(picture, order.Width, order.Height);
        if (request.Background is { } background) Flatten(picture, background);
        else if (request.Output == PhotoOutput.Jpeg) Flatten(picture, PhotoColor.White);
        else Erase(picture);
        overlay?.Cover(picture);
        return picture;
    }

    internal static PhotoResult Result(byte[]? file, int? quality, Look look, Order order, PhotoHeader header, PhotoSheet? page = null, int frames = 1)
    {
        var (request, width, height) = (order.Request, order.Width, order.Height);
        if (file is null) return new PhotoResult.Rejected(PhotoRejection.OutputTooLarge, $"{width}×{height} cannot be saved as {request.Output}.");
        if (file.Length > request.MaxOutputBytes)
            return new PhotoResult.Rejected(PhotoRejection.OutputTooLarge, $"{width}×{height} as {request.Output} takes {file.Length} bytes{(quality is null ? "" : $" at quality {quality}")}, over the limit of {request.MaxOutputBytes}.");
        return new PhotoResult.Done(file, request.Output, quality, width, height, look, header, page, frames);
    }

    /// <summary>Whether a JPEG keeps colour at full resolution. On a document red and blue letters would blur without it.</summary>
    private static bool FullChroma(int quality, bool document = false) => quality >= 90 || document;

    private static (byte[]? File, int? Quality) Encode(Pixels picture, PhotoRequest request, CancellationToken ct)
    {
        byte[]? alpha = null;
        return request.Output switch
        {
            PhotoOutput.Png => (Png.Encode(picture, ct: ct), null),
            PhotoOutput.WebPLossless => (WebP.EncodeLossless(picture, ct), null),
            PhotoOutput.Jpeg => Fitting(quality => JpegWriter.Encode(picture, quality, FullChroma(quality, request.Document is not null), ct), JpegWriter.Percent, request),
            PhotoOutput.Avif => Fitting(quality => AvifWriter.Encode(picture, quality, ref alpha, ct), AvifWriter.Step, request),
            _ => Fitting(quality => WebP.EncodeLossy(picture, quality, ref alpha, ct), Vp8Writer.Step, request),
        };
    }

    /// <summary>
    /// The file at the quality asked for, or, when that takes more bytes than allowed, at one as high as they let it be. When even the lowest does not help,
    /// that file comes back, over the limit. Every try means saving the picture again, so the size is foreseen from those before: it falls evenly with the
    /// step between the values that are kept, both on a scale of ratios.
    /// </summary>
    internal static (byte[]? File, int Quality) Fitting(Func<int, byte[]?> save, Func<int, int> steps, PhotoRequest request) => Fitting(default, (_, quality) => save(quality), steps, request);

    /// <summary>Saves something made of this file at a quality.</summary>
    internal delegate byte[]? Saver(ReadOnlySpan<byte> source, int quality);

    /// <inheritdoc cref="Fitting(Func{int, byte[]}, Func{int, int}, PhotoRequest)"/>
    internal static (byte[]? File, int Quality) Fitting(ReadOnlySpan<byte> source, Saver save, Func<int, int> steps, PhotoRequest request)
    {
        const double Near = 0.98; // one step of quality changes the size by 1 to 4%, so what is this close to the limit stays
        const int Foreseen = 5; // tries; then the rest is halved, for a picture that behaves unlike others
        const int Most = 13; // tries in all
        const int Little = 32, Small = 8_192; // bytes
        (byte[]? File, int Quality) best = (save(source, request.Quality), request.Quality);
        if (request.MaxOutputBytes is not { } most || best.File?.Length <= most) return best;
        var lowest = Math.Max(1, request.MinQuality ?? request.Quality / 2);
        var (fits, over, tries) = (lowest - 1, request.Quality, 1);
        var tried = new HashSet<int> { steps(over) };
        var (step, size, slope) = (Step(over), Math.Log(best.File?.Length ?? 0), -0.6);
        for (; over - fits > 1; tries++)
        {
            var quality = over - 1;
            // A quality at which the format could not hold the picture says nothing about sizes. A lower one may do.
            if (tries > Foreseen || !double.IsFinite(size)) quality = (fits + over) / 2;
            else for (var wanted = step + (Math.Log(most * (1 + Near) / 2) - size) / slope; quality > fits + 1 && Step(quality) < wanted;) quality--;
            var file = save(source, quality);
            tried.Add(steps(quality));
            var (lastStep, lastSize) = (step, size);
            (step, size) = (Step(quality), Math.Log(file?.Length ?? 0));
            if (step != lastStep && (size - lastSize) / (step - lastStep) is < -0.1 and > -3 and var measured) slope = measured;
            if (file is null || file.Length > most)
            {
                over = quality;
                if (best.File is null || best.File.Length > most) best = (file, quality);
                continue;
            }
            best = (file, fits = quality);
            if (file.Length >= most * Near) break;
        }
        // Now and then a file is a few bytes smaller at a higher quality, most often at one of the next. Where hardly anything is in the picture it can be any,
        // so the way up is made in ever longer steps. Of 190,000 limits that were tried it never helped with a file over 4 kB, and for those a try takes long.
        if (best.File is not { } last || last.Length <= most || last.Length - most > Little || last.Length > Small) return best;
        for (int up = 1, next = 2; lowest + up < request.Quality && tries < Most; (up, next) = (next, up + next))
        {
            var quality = lowest + up;
            if (!tried.Add(steps(quality))) continue;
            tries++;
            if (save(source, quality) is { } file && file.Length <= most) return (file, quality);
        }
        return best;

        double Step(int quality) => Math.Log(steps(quality) + 1);
    }

    /// <summary>Whether most pixels are the same as the one to the left or the one above, as in what a computer has drawn.</summary>
    [MethodImpl(Lanes.Hot)]
    internal static bool Flat(Pixels picture)
    {
        const double Most = 0.6; // photos stay below a third, screenshots that were made smaller above it
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        var (width, same) = (picture.Width, 0L);
        for (var row = width; row < pixels.Length; row += width)
        {
            var line = pixels.Slice(row, width);
            var over = pixels.Slice(row - width, width);
            for (var x = 1; x < line.Length; x++) if (line[x] == line[x - 1] || line[x] == over[x]) same++;
        }
        return same >= Most * (width - 1) * (picture.Height - 1);
    }

    /// <summary>The picture in the middle of a larger transparent one.</summary>
    private static Pixels Pad(Pixels picture, int width, int height)
    {
        if (picture.Width == width && picture.Height == height) return picture;
        var rgba = new byte[width * height * 4];
        var (left, top) = ((width - picture.Width) / 2, (height - picture.Height) / 2);
        for (var y = 0; y < picture.Height; y++)
            picture.Rgba.AsSpan(y * picture.Width * 4, picture.Width * 4).CopyTo(rgba.AsSpan(((top + y) * width + left) * 4));
        return new(width, height, rgba);
    }

    /// <summary>The part of the picture where the subject is. The picture may have been left some times larger for this.</summary>
    private static Pixels Cut(Pixels picture, int width, int height, CancellationToken ct)
    {
        var times = Math.Min(picture.Width / width, picture.Height / height);
        var (left, top) = Subject.Place(picture, width * times, height * times, ct);
        return Resizer.Resize(picture, new(left, top, width * times, height * times), picture.Width, picture.Height, width, height, ct);
    }

    /// <summary>
    /// By how much a decoder has shrunk the photo. It works in eighths and rounds sides up, so 97 pixels become 13 at 1/8, and the sizes alone would put
    /// everything in a slightly wrong place.
    /// </summary>
    internal static double? Shrunk(PhotoHeader header, Frame picture)
    {
        foreach (var eighths in header.Format == PhotoFormat.Jpeg ? (ReadOnlySpan<int>)[8, 4, 2, 1] : [8])
            if ((header.Width * eighths + 7) / 8 == picture.Width && (header.Height * eighths + 7) / 8 == picture.Height) return eighths / 8d;
        return null;
    }

    /// <summary>Which part of the photo is read and how big the result is. Never larger than the part itself.</summary>
    private static (Area Part, int Width, int Height) Measure(PhotoCrop crop, PhotoRequest request, int photoWidth, int photoHeight)
    {
        if (request.Fit != PhotoFit.Cover)
        {
            // What is cut off by its content is cut off after the resize, so all of the photo has to cover the size asked for and not to fit inside.
            var (byWidth, byHeight) = ((request.Width ?? crop.Width) / (double)crop.Width, (request.Height ?? crop.Height) / (double)crop.Height);
            var scale = Math.Min(1d, request.Fit == PhotoFit.Smart ? Math.Max(byWidth, byHeight) : Math.Min(byWidth, byHeight));
            return (new(crop.X, crop.Y, crop.Width, crop.Height), Side(crop.Width * scale), Side(crop.Height * scale));
        }
        double wantedWidth = request.Width!.Value, wantedHeight = request.Height!.Value;
        var cover = Math.Max(wantedWidth / crop.Width, wantedHeight / crop.Height);
        var (width, height) = (wantedWidth / cover, wantedHeight / cover);
        var shrink = Math.Min(1d, cover);
        var (left, top) = (crop.X + (crop.Width - width) / 2, crop.Y + (crop.Height - height) / 2);
        if (request.Focus is { } focus)
        {
            left = Math.Max(crop.X, Math.Min(focus.X * photoWidth - width / 2, crop.X + crop.Width - width));
            top = Math.Max(crop.Y, Math.Min(focus.Y * photoHeight - height / 2, crop.Y + crop.Height - height));
        }
        return (new(left, top, width, height), Side(width * shrink), Side(height * shrink));

        static int Side(double value) => Math.Max(1, (int)Math.Round(value));
    }

    /// <summary>What was made transparent has usually been removed on purpose, but its colours are still in the file. They do not go into ours.</summary>
    private static void Erase(Pixels picture)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        for (var i = pixels.IndexOfAnyInRange(0u, 0xFFFFFFu); i >= 0 && i < pixels.Length; i++) if (pixels[i] <= 0xFFFFFF) pixels[i] = 0;
    }

    [MethodImpl(Lanes.Hot)]
    internal static void Flatten(Pixels picture, PhotoColor background)
    {
        var rgba = picture.Rgba;
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            if (alpha == 255) continue;
            rgba[i] = Mix(rgba[i], background.Red, alpha);
            rgba[i + 1] = Mix(rgba[i + 1], background.Green, alpha);
            rgba[i + 2] = Mix(rgba[i + 2], background.Blue, alpha);
            rgba[i + 3] = 255;
        }

        static byte Mix(int over, int under, int alpha) => (byte)((over * alpha + under * (255 - alpha) + 127) / 255);
    }
}

/// <summary>A rectangle with fractions of a pixel.</summary>
internal readonly record struct Area(double Left, double Top, double Width, double Height)
{
    public Area Scale(double by) => new(Left * by, Top * by, Width * by, Height * by);

    /// <summary>The smallest one that holds both.</summary>
    public static Area Around(Area one, Area other)
    {
        var (left, top) = (Math.Min(one.Left, other.Left), Math.Min(one.Top, other.Top));
        return new(left, top, Math.Max(one.Left + one.Width, other.Left + other.Width) - left, Math.Max(one.Top + one.Height, other.Top + other.Height) - top);
    }
}

/// <summary>Where the pixels at hand begin in the whole picture, and how large that is. A decoder may leave out what will not be used.</summary>
internal readonly record struct Frame(int Left, int Top, int Width, int Height);

/// <summary>The eight EXIF orientations.</summary>
internal static class Turn
{
    /// <summary>Where a part of the upright photo lies in the stored one.</summary>
    public static Area Back(Area part, int orientation, double storedWidth, double storedHeight)
    {
        var (x, y, w, h) = part;
        var left = orientation switch { 1 or 4 => x, 2 or 3 => storedWidth - x - w, 5 or 6 => y, _ => storedWidth - y - h };
        var top = orientation switch { 1 or 2 => y, 3 or 4 => storedHeight - y - h, 5 or 8 => x, _ => storedHeight - x - w };
        return orientation >= 5 ? new(left, top, h, w) : new(left, top, w, h);
    }

    public static Pixels Upright(Pixels stored, int orientation) => orientation == 1 ? stored : Upright(new Kept(stored), default, orientation)!;

    /// <summary>The upright photo, or null when the file that the rows come from is damaged.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Pixels? Upright(Rows stored, ReadOnlySpan<byte> file, int orientation)
    {
        var upright = new Turned(stored.Width, stored.Height, orientation);
        for (var y = 0; y < stored.Height; y++)
        {
            if (!stored.Next(file, upright.Row)) return null;
            upright.Taken();
        }
        return upright.Picture;
    }
}

/// <summary>An upright photo that is filled with the rows of the stored one, from the top, so that the stored one is never there whole.</summary>
internal sealed class Turned
{
    private const int Together = 16; // rows, so that every piece of memory written to is visited once and not for each pixel in it
    private readonly int _across, _down, _step, _next, _first;
    private readonly byte[]? _some; // null when rows stay as they are
    private int _y;

    public Turned(int across, int down, int orientation)
    {
        (_across, _down) = (across, down);
        var width = orientation >= 5 ? down : across;
        Picture = new(width, orientation >= 5 ? across : down, GC.AllocateUninitializedArray<byte>(across * down * 4));
        // From one stored pixel to the next, and from one row to the next.
        (_step, _next) = orientation switch { 2 => (-1, width), 3 => (-1, -width), 4 => (1, -width), 5 => (width, 1), 6 => (width, -1), 7 => (-width, -1), 8 => (-width, 1), _ => (1, width) };
        _first = (_step < 0 ? (across - 1) * -_step : 0) + (_next < 0 ? (down - 1) * -_next : 0);
        _some = (_step, _next) == (1, width) ? null : new byte[across * Math.Min(Together, down) * 4]; // never more than the picture
    }

    public Pixels Picture { get; }

    /// <summary>The place for the next stored row.</summary>
    public Span<byte> Row => (_some is null ? Picture.Rgba.AsSpan(_y * _across * 4) : _some.AsSpan(_y % Together * _across * 4))[..(_across * 4)];

    /// <summary>That row is there.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Taken()
    {
        _y++;
        if (_some is null || _y % Together > 0 && _y < _down) return;
        var result = MemoryMarshal.Cast<byte, uint>(Picture.Rgba.AsSpan());
        var pixels = MemoryMarshal.Cast<byte, uint>(_some.AsSpan());
        var (from, across) = ((_y - 1) / Together * Together, _across);
        var rows = _y - from;
        for (var x = 0; x < across; x++)
            for (var (i, to) = (0, _first + x * _step + from * _next); i < rows; i++, to += _next) result[to] = pixels[i * across + x];
    }
}
