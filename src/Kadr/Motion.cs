using System.Runtime.CompilerServices;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// Results that move. Each frame goes the way of a photo, one after another, so besides the file there are only the canvas and one small picture for every result in
/// memory. The same is done to every pixel of every frame, with one choice of place and arithmetic for all of them, so what stands still stays still.
/// </summary>
internal static class Motion
{
    /// <summary>Whether somebody wants the animation and there is one.</summary>
    public static bool Wanted(ReadOnlySpan<byte> data, PhotoHeader header, ReadOnlySpan<PhotoRequest> requests, out Reel reel)
    {
        reel = default;
        if (header.Format is not (PhotoFormat.Gif or PhotoFormat.WebP)) return false;
        foreach (var request in requests)
        {
            if (!request.KeepAnimation) continue;
            reel = Reel.Of(data, header);
            return reel.Frames > 1;
        }
        return false;
    }

    /// <summary>Requests for a still picture go back to the engine together, the others are made in one go through the frames.</summary>
    [MethodImpl(Lanes.Hot)]
    public static PhotoResult[] Process(ReadOnlySpan<byte> data, PhotoHeader header, Reel reel, ReadOnlySpan<PhotoRequest> requests, PhotoLimits limits, CancellationToken ct)
    {
        var results = new PhotoResult[requests.Length];
        var orientation = new Exif(data, header.Format).Orientation;
        List<PhotoRequest> still = [];
        List<Print> prints = [];
        for (var i = 0; i < results.Length; i++)
        {
            var request = requests[i];
            if (!request.KeepAnimation) still.Add(request);
            else if (Check(reel.Frames, reel.Pixels, limits) is { } much) results[i] = much;
            else if (Engine.Plan(i, request, header, orientation, limits, out var order) is { } no) results[i] = no;
            // A frame around the picture can make the result larger than the original.
            else if (Check(reel.Frames, (long)reel.Frames * order!.Width * order.Height, limits) is { } more) results[i] = new PhotoResult.Rejected(PhotoRejection.OutputTooLarge, more.Message);
            else prints.Add(new(order, orientation, ct));
        }
        if (still.Count > 0)
        {
            var made = Engine.Process(data, header, 0, still.ToArray(), limits, ct);
            for (int i = 0, next = 0; i < results.Length; i++) if (!requests[i].KeepAnimation) results[i] = made[next++];
        }
        if (prints.Count == 0) return results;

        var colour = Colour.Of(data, header.Format);
        var sound = Run(data, header, ref reel, colour, prints, null, ct);
        foreach (var print in prints) results[print.Order.Index] = sound ? Finish(print, data) : Engine.Unreadable(header, null);
        return results;

        PhotoResult Finish(Print print, ReadOnlySpan<byte> data)
        {
            var request = print.Order.Request;
            var (lossy, exact) = (print.Lossy, print.Exact);
            var (output, file, quality, made) = (PhotoOutput.WebPLossless, exact?.File(reel.Plays), (int?)null, exact is null ? default : (exact.Frames, exact.Still));
            if (lossy is not null)
            {
                var first = lossy.File(reel.Plays);
                var fits = first is not null && !(first.Length > request.MaxOutputBytes);
                if (file is null || file.Length > request.MaxOutputBytes || fits && file.Length > first!.Length * 5L / 4)
                {
                    output = PhotoOutput.WebP;
                    var tries = new Dictionary<int, (int Frames, bool Still)> { [request.Quality] = (lossy.Frames, lossy.Still) }; // small changes are left out at a low quality, so they may differ in frames
                    (file, quality) = Engine.Fitting(data, (source, tried) =>
                    {
                        if (tried == request.Quality) return first;
                        Run(source, header, ref reel, colour, [print], tried, ct);
                        tries[tried] = (print.Lossy!.Frames, print.Lossy.Still);
                        return print.Lossy!.File(reel.Plays);
                    }, Vp8Writer.Step, request);
                    made = tries[quality.Value];
                }
            }
            // When all frames look the same at this size, it is a picture.
            return made.Still ? Engine.Process(data, header, 0, [request with { KeepAnimation = false }], limits, ct)[0]
                : Engine.Result(file, quality, print.Look, print.Order with { Request = request with { Output = output } }, header, null, made.Frames);
        }
    }

    private static PhotoResult.Rejected? Check(int frames, long pixels, PhotoLimits limits) =>
        frames > limits.MaxFrames || pixels > limits.MaxAnimationPixels
            ? new(PhotoRejection.TooLarge, $"An animation of {frames} frames and {pixels} pixels in all of them is over the limit of {limits.MaxFrames} frames and {limits.MaxAnimationPixels} pixels.")
            : null;

    /// <summary>All frames for all results. With a quality only the lossy file is made. False when a frame is damaged.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Run(ReadOnlySpan<byte> data, PhotoHeader header, ref Reel reel, Colour? colour, List<Print> prints, int? quality, CancellationToken ct)
    {
        var animation = new Animation(header);
        var early = colour is { LevelsFromSrgb: > 2 } ? colour : null; // as for a photo
        var converted = early is null ? null : new Pixels(header.Width, header.Height, new byte[animation.Canvas.Rgba.Length]);
        var solid = false;
        for (var i = 0; i < reel.Frames; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!animation.Next(data, ct)) return false;
            // Pictures with and without transparency are resized in two ways that differ by a level here and there. All frames have to go the same one.
            if (i == 0) solid = reel.Closed && Resizer.Opaque(animation.Canvas.Rgba);
            else if (solid && !Resizer.Opaque(animation.Canvas.Rgba))
            {
                reel = reel with { Closed = false };
                return Run(data, header, ref reel, colour, prints, quality, ct);
            }
            var picture = animation.Canvas;
            if (early is not null)
            {
                picture.Rgba.CopyTo(converted!.Rgba, 0);
                early.Apply(converted, ct);
                picture = converted;
            }
            foreach (var print in prints)
            {
                if (i == 0) print.Begin(picture, solid, quality, ct);
                print.Add(picture, early is null ? colour : null, solid, animation.Milliseconds, ct);
            }
        }
        return true;
    }

    /// <summary>One result on its way.</summary>
    private sealed class Print
    {
        private readonly int _orientation;
        private readonly PhotoOverlay.Fitted? _overlay;
        private Engine.Order? _placed; // with the part that stays when something is cut off by its content

        public Print(Engine.Order order, int orientation, CancellationToken ct) => (Order, _orientation, _overlay) = (order, orientation, order.Request.Overlay?.For(order.Width, order.Height, ct));

        public Engine.Order Order { get; }
        public WebPMotion? Lossy { get; private set; }
        public WebPMotion? Exact { get; private set; }

        /// <summary>What the first frame looks like, also when the file is made again at another quality. There is none until it has been added.</summary>
        public Look Look { get; private set; } = null!;

        public void Begin(Pixels first, bool solid, int? quality, CancellationToken ct)
        {
            _placed ??= Order.Request.Fit == PhotoFit.Smart ? Place(first, solid, ct) : Order;
            var output = Order.Request.Output;
            Exact = quality is null && output is PhotoOutput.WebPLossless or PhotoOutput.Auto ? new(Order.Width, Order.Height, null) : null;
            Lossy = output != PhotoOutput.WebPLossless ? new(Order.Width, Order.Height, quality ?? Order.Request.Quality) : null;
        }

        [MethodImpl(Lanes.Hot)]
        public void Add(Pixels picture, Colour? colour, bool solid, int milliseconds, CancellationToken ct)
        {
            var small = Small(picture, _placed!, solid, ct);
            colour?.Apply(small, ct);
            small = Engine.Dress(Turn.Upright(small, _orientation), Order, _overlay);
            Look ??= Look.At(small);
            if (Order.Request.Output == PhotoOutput.Auto && Exact is { Frames: 0 } && !Engine.Flat(small)) Exact = null;
            Exact?.Add(small, milliseconds, ct);
            Lossy?.Add(small, milliseconds, ct); // may change the picture
            // A lossless file so much larger will not catch up.
            if (Lossy is { Failed: false } lossy && Exact?.Bytes > 100_000 + 3 * lossy.Bytes) Exact = null;
        }

        private static Pixels Small(Pixels picture, Engine.Order order, bool solid, CancellationToken ct)
        {
            var small = Resizer.Resize(picture, order.Part, picture.Width, picture.Height, order.Across, order.Down, ct, solid: solid);
            return small == picture ? small with { Rgba = [.. small.Rgba] } : small; // the canvas is still needed
        }

        /// <summary>The part around the subject of the first frame, for all of them.</summary>
        private Engine.Order Place(Pixels first, bool solid, CancellationToken ct)
        {
            var (order, turned) = (Order, _orientation >= 5);
            var whole = Turn.Upright(Small(first, order, solid, ct), _orientation);
            var times = Math.Min(whole.Width / order.Width, whole.Height / order.Height);
            var (left, top) = Subject.Place(whole, order.Width * times, order.Height * times, ct);
            var (width, height) = turned ? (order.Part.Height, order.Part.Width) : (order.Part.Width, order.Part.Height);
            var (across, down) = (width / whole.Width, height / whole.Height);
            var part = Turn.Back(new(left * across, top * down, order.Width * times * across, order.Height * times * down), _orientation, order.Part.Width, order.Part.Height);
            return order with { Part = part with { Left = part.Left + order.Part.Left, Top = part.Top + order.Part.Top }, Across = turned ? order.Height : order.Width, Down = turned ? order.Width : order.Height };
        }
    }
}
