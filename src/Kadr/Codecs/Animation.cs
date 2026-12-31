using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kadr.Codecs;

/// <summary>What of a frame is still there when the next one comes.</summary>
internal enum Leaves
{
    Everything,

    /// <summary>Its place becomes transparent. Files also name a colour for that, which browsers have never shown.</summary>
    Nothing,

    /// <summary>What was in its place before.</summary>
    WhatWasBefore,
}

/// <summary>One frame as the file describes it, before it is decoded. One without a size is damaged.</summary>
/// <param name="Left">Where it begins on the canvas.</param>
/// <param name="Top">Where it begins on the canvas.</param>
/// <param name="Width">Its own width.</param>
/// <param name="Height">Its own height.</param>
/// <param name="Milliseconds">How long it is shown.</param>
/// <param name="After">What happens to it then.</param>
/// <param name="Over">Whether what is transparent in it shows the canvas. Otherwise the canvas becomes transparent there.</param>
/// <param name="MayBeClear">Whether it says that something in it may be transparent.</param>
/// <param name="At">Where in the file it is.</param>
/// <param name="Clear">The number of the transparent colour of a GIF, or -1.</param>
internal readonly record struct Step(int Left, int Top, int Width, int Height, int Milliseconds, Leaves After, bool Over, bool MayBeClear, int At, int Clear = -1)
{
    /// <summary>Browsers show for a tenth of a second what asks for a hundredth or less.</summary>
    public static int Shown(int milliseconds) => milliseconds <= 10 ? 100 : milliseconds;
}

/// <summary>All frames together, as far as the file tells without being decoded.</summary>
/// <param name="Frames">How many there are; none in a WebP that is a single picture.</param>
/// <param name="Milliseconds">How long all of them take.</param>
/// <param name="Plays">How many times they are played; zero is for ever.</param>
/// <param name="Pixels">The pixels to go through: for each frame those of the canvas, or its own if there are more.</param>
/// <param name="Clear">Whether the first frame may leave something transparent.</param>
/// <param name="Closed">Whether a canvas without transparency should stay so. A colour that is not in the palette of a GIF can still open it.</param>
internal readonly record struct Reel(int Frames, long Milliseconds, int Plays, long Pixels, bool Clear, bool Closed)
{
    [MethodImpl(Lanes.Hot)]
    public static Reel Of(ReadOnlySpan<byte> file, PhotoHeader header)
    {
        var (at, plays, frames, time, pixels) = (Animation.Start(file, header.Format), 1, 0, 0L, 0L);
        // A canvas that the first frame has covered may open again. What was under the last frame counts as well, because it may come back.
        var (clear, closed, last, bare) = (false, true, default(Step), true);
        for (; Animation.Next(file, header.Format, ref at, ref plays, out var step); last = step)
        {
            if (frames++ == 0) clear = step.MayBeClear || (step.Left | step.Top) != 0 || step.Width < header.Width || step.Height < header.Height;
            else
            {
                // What the last one leaves open has to be covered at once.
                var covers = !step.MayBeClear && step.Left <= last.Left && step.Top <= last.Top && step.Left + step.Width >= last.Left + last.Width && step.Top + step.Height >= last.Top + last.Height;
                bare = last.After == Leaves.Nothing || last.After == Leaves.WhatWasBefore && bare;
                if (bare && !covers || !step.Over && step.MayBeClear) closed = false;
            }
            (time, pixels) = (time + step.Milliseconds, Math.Min(pixels + Math.Max(header.Pixels, (long)step.Width * step.Height), long.MaxValue / 2));
        }
        return new(frames, time, plays, pixels, clear, closed);
    }
}

/// <summary>Puts the frames of an animated GIF or WebP together, one after another. Only the canvas and the frame at hand are in memory, never all of them.</summary>
internal sealed class Animation(PhotoHeader header)
{
    private uint[]? _before; // what the frame at hand has covered
    private byte[]? _numbers;
    private Step _last;
    private int _at = -1, _plays;

    /// <summary>What is seen now.</summary>
    public Pixels Canvas { get; } = new(header.Width, header.Height, new byte[header.Pixels * 4]);

    /// <summary>For how long.</summary>
    public int Milliseconds => _last.Milliseconds;

    public static int Start(ReadOnlySpan<byte> file, PhotoFormat format) => format == PhotoFormat.Gif ? Gif.Start(file) : 0;

    /// <summary>Goes on to the next frame without decoding it. Formats other than GIF and WebP have none here.</summary>
    public static bool Next(ReadOnlySpan<byte> file, PhotoFormat format, ref int at, ref int plays, out Step step)
    {
        if (format == PhotoFormat.Gif) return Gif.Next(file, ref at, ref plays, out step);
        if (format == PhotoFormat.WebP) return WebP.Next(file, ref at, ref plays, out step);
        step = default;
        return false;
    }

    /// <summary>Shows the next frame. False when it is damaged or there is none.</summary>
    [MethodImpl(Lanes.Hot)]
    public bool Next(ReadOnlySpan<byte> file, CancellationToken ct)
    {
        if (_at < 0) _at = Start(file, header.Format);
        else if (_last.After != Leaves.Everything)
            for (var (y, rows) = (0, Rows(_last)); y < rows; y++)
                if (_last.After == Leaves.Nothing) Row(_last, y).Clear();
                else _before.AsSpan(y * header.Width, Row(_last, y).Length).CopyTo(Row(_last, y));

        if (!Next(file, header.Format, ref _at, ref _plays, out var step)) return false;
        Pixels? picture = null;
        if (header.Format == PhotoFormat.Gif)
        {
            if (Gif.Numbers(file, step, header.Pixels, _numbers, ct) is not { } numbers) return false;
            _numbers = numbers;
        }
        else if ((picture = WebP.Picture(file, step, header, ct)) is null) return false;

        if (step.After == Leaves.WhatWasBefore)
        {
            _before ??= new uint[header.Pixels];
            for (var (y, rows) = (0, Rows(step)); y < rows; y++) Row(step, y).CopyTo(_before.AsSpan(y * header.Width));
        }
        if (picture is null) Gif.Place(file, step, _numbers, Canvas);
        else WebP.Place(step, picture, Canvas);
        _last = step;
        return true;
    }

    // A frame of a GIF may reach outside the canvas.
    private int Rows(in Step step) => Math.Clamp(header.Height - step.Top, 0, step.Height);

    /// <summary>What a row of the frame covers.</summary>
    private Span<uint> Row(in Step step, int y)
    {
        var width = Math.Clamp(header.Width - step.Left, 0, step.Width);
        return width == 0 ? default : MemoryMarshal.Cast<byte, uint>(Canvas.Rgba.AsSpan()).Slice((step.Top + y) * header.Width + step.Left, width);
    }
}
