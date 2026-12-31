using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kadr.Codecs;

/// <summary>
/// Writes an animated WebP frame by frame, lossless without a quality. Every frame holds only the rectangle in which something has changed, and what stands still in it is left
/// out where the format allows that, so a still background does not tremble however lossy the frames are. What has changed is found by comparing the pictures that come in, not what
/// was saved, so each pixel is as good as in a single picture and errors do not add up.
/// </summary>
internal sealed class WebPMotion
{
    private const int LongestFrame = (1 << 24) - 1; // milliseconds
    private const int Longest = 1 << 30; // bytes of all frames
    private const int HeadBytes = 24; // of a frame: the name and the length of its chunk, and where, how large and how long it is
    private const int Side = 8;
    private const int Sure = 4, Again = 8; // after so many frames won by the same way the other is tried only for every eighth

    private readonly int _width, _height, _tolerance;
    private readonly int? _quality;
    private readonly uint[] _shown; // begins transparent, as the canvas does
    private readonly MemoryStream _file = new();
    private long _last;    // where the last frame begins
    private int _duration; // of the last frame
    private bool _clear, _fine = true;
    private int _won;

    public WebPMotion(int width, int height, int? quality)
    {
        (_width, _height, _quality, _shown) = (width, height, quality, new uint[width * height]);
        // Next to the step of the coefficients so small a difference is not seen, and resizing leaves many of them around everything that moves.
        if (quality is { } lossy) _tolerance = Math.Min(Vp8Writer.Step(lossy) / 5, 5);
    }

    /// <summary>How many frames have been written. Those that repeat the one before only make it last longer.</summary>
    public int Frames { get; private set; }

    /// <summary>What they take.</summary>
    public long Bytes => _file.Length;

    /// <summary>Whether the format could not hold one of them. Then there is no file.</summary>
    public bool Failed { get; private set; }

    /// <summary>One more picture, in which fully transparent pixels have no colour. It may be changed.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Add(Pixels picture, int milliseconds, CancellationToken ct)
    {
        if (Failed) return;
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        if (_tolerance > 0 && Frames > 0) Calm(pixels);
        if (Changed(pixels) is not var (left, top, right, bottom))
        {
            if (Frames > 0 && _duration <= LongestFrame - milliseconds)
            {
                _duration += milliseconds;
                var place = _file.GetBuffer().AsSpan((int)_last + HeadBytes - 4);
                BinaryPrimitives.WriteInt32LittleEndian(place, _duration | place[3] << 24);
            }
            else Write(WebP.Encode(new(1, 1, new byte[4]), null, out _, ct), 0, 0, 1, 1, true, true, milliseconds); // something has to be there to be shown, and this changes nothing
            return;
        }
        (left, top) = (left & ~1, top & ~1); // the format counts places in twos
        var (wide, high) = (right - left, bottom - top);
        var (still, over) = (0, true);
        for (var y = top; y < bottom; y++)
        {
            var line = pixels.Slice(y * _width + left, wide);
            var shown = _shown.AsSpan(y * _width + left, wide);
            for (var x = 0; x < line.Length; x++)
                if (line[x] == shown[x]) still++;
                else if (line[x] < 0xFF000000) over = false; // nothing laid over a pixel makes it more transparent
        }
        byte[]? body = null;
        var clear = false;
        if (still == 0 || !over) (over, body) = (false, WebP.Encode(Piece(pixels, left, top, wide, high, 0, out _), _quality, out clear, ct));
        else
        {
            // Leaving out every pixel that stands still makes an outline that may take more room than those pixels. So there is a second way: a lossless frame has all of them,
            // and a lossy one those in the same small square as something that has changed.
            var both = _won < Sure || Frames % Again == 0;
            var fine = both || _fine;
            if (fine) body = WebP.Encode(Piece(pixels, left, top, wide, high, 1, out _), _quality, out clear, ct);
            if (both || !fine)
            {
                var coarse = Piece(pixels, left, top, wide, high, _quality is null ? 0 : Side, out var holes);
                if (!fine || holes != still) // otherwise it is the same picture
                {
                    var other = WebP.Encode(coarse, _quality, out var otherClear, ct);
                    // The fine one shakes fewer pixels, which is worth a little.
                    var better = body is null || other is not null && other.Length < (_quality is null ? body.Length : body.Length * 9L / 10);
                    if (both) (_won, _fine) = (better == _fine ? 0 : _won + 1, !better);
                    if (better) (body, clear, over) = (other, otherClear, _quality is not null);
                }
            }
        }
        Write(body, left, top, wide, high, over, clear, milliseconds);
        for (var y = top; y < bottom; y++) pixels.Slice(y * _width + left, wide).CopyTo(_shown.AsSpan(y * _width + left));
    }

    /// <summary>Whether nothing has moved, so that it is a picture. One that could not be saved is none.</summary>
    public bool Still => !Failed && Frames == 1;

    /// <summary>The whole file, or null when a frame could not be saved.</summary>
    public byte[]? File(int plays) => Failed ? null : WebP.Animation(_width, _height, plays, _clear, _file.GetBuffer().AsSpan(0, (int)_file.Length));

    /// <summary>
    /// Puts squares in which hardly anything has changed back as they were. They are compared with what the file was last asked to show, so a slow change is not missed: it
    /// comes in small steps.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private void Calm(Span<uint> pixels)
    {
        for (var top = 0; top < _height; top += Side)
            for (var left = 0; left < _width; left += Side)
            {
                var (bottom, wide, near) = (Math.Min(top + Side, _height), Math.Min(Side, _width - left), true);
                for (var y = top; y < bottom && near; y++)
                {
                    var now = pixels.Slice(y * _width + left, wide);
                    var before = _shown.AsSpan(y * _width + left, wide);
                    for (var x = 0; x < now.Length; x++) if (now[x] != before[x] && !Near(now[x], before[x])) near = false;
                }
                if (near) for (var y = top; y < bottom; y++) _shown.AsSpan(y * _width + left, wide).CopyTo(pixels[(y * _width + left)..]);
            }

        bool Near(uint one, uint other) => one >> 24 == other >> 24 && Off(one, other, 0) && Off(one, other, 8) && Off(one, other, 16);

        bool Off(uint one, uint other, int shift) => Math.Abs((int)(one >> shift & 0xFF) - (int)(other >> shift & 0xFF)) <= _tolerance;
    }

    /// <summary>
    /// A part of the picture as it is, or, with the size of a square, one to be laid over the canvas. That has <paramref name="holes"/> where whole squares stand still, and
    /// where pixels are not opaque. Those stand still as well, or the part could not be laid over.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private Pixels Piece(ReadOnlySpan<uint> picture, int left, int top, int width, int height, int side, out int holes)
    {
        var rgba = GC.AllocateUninitializedArray<byte>(width * height * 4);
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        for (var y = 0; y < height; y++) picture.Slice((top + y) * _width + left, width).CopyTo(pixels[(y * width)..]);
        holes = 0;
        for (var y = 0; side > 0 && y < height; y += side)
            for (var x = 0; x < width; x += side)
            {
                var (bottom, wide, still) = (Math.Min(y + side, height), Math.Min(side, width - x), true);
                for (var line = y; line < bottom && still; line++) still = pixels.Slice(line * width + x, wide).SequenceEqual(_shown.AsSpan((top + line) * _width + left + x, wide));
                for (var line = y; line < bottom; line++)
                    foreach (ref var pixel in pixels.Slice(line * width + x, wide))
                        if (still || pixel < 0xFF000000) (pixel, holes) = (0, holes + 1); // half transparent and laid over itself, a pixel would cover more
            }
        return new(width, height, rgba);
    }

    /// <summary>The smallest rectangle around all that has changed.</summary>
    [MethodImpl(Lanes.Hot)]
    private (int Left, int Top, int Right, int Bottom)? Changed(ReadOnlySpan<uint> pixels)
    {
        var top = pixels.CommonPrefixLength(_shown) / _width;
        if (top >= _height) return null;
        var bottom = _height;
        while (Row(pixels, bottom - 1).SequenceEqual(Row(_shown, bottom - 1))) bottom--;
        var (left, right) = (_width, 0);
        for (var y = top; y < bottom; y++)
        {
            var now = Row(pixels, y);
            var before = Row(_shown, y);
            left = Math.Min(left, now.CommonPrefixLength(before));
            var end = _width;
            while (end > right && now[end - 1] == before[end - 1]) end--;
            right = end;
        }
        return (left, top, right, bottom);

        ReadOnlySpan<uint> Row(ReadOnlySpan<uint> all, int y) => all.Slice(y * _width, _width);
    }

    /// <summary>One more frame, laid over the canvas or put in the place of what is there.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Write(byte[]? body, int left, int top, int width, int height, bool over, bool clear, int milliseconds)
    {
        if (body is null || _file.Length + body.Length > Longest)
        {
            Failed = true;
            return;
        }
        Span<byte> head = stackalloc byte[HeadBytes];
        "ANMF"u8.CopyTo(head);
        BinaryPrimitives.WriteInt32LittleEndian(head[4..], HeadBytes - 8 + body.Length);
        // Each number has three bytes, and the next one takes the fourth.
        BinaryPrimitives.WriteInt32LittleEndian(head[8..], left / 2);
        BinaryPrimitives.WriteInt32LittleEndian(head[11..], top / 2);
        BinaryPrimitives.WriteInt32LittleEndian(head[14..], width - 1);
        BinaryPrimitives.WriteInt32LittleEndian(head[17..], height - 1);
        BinaryPrimitives.WriteInt32LittleEndian(head[20..], milliseconds | (over ? 0 : 2 << 24));
        _last = _file.Length;
        _file.Write(head);
        _file.Write(body);
        // What the first frame leaves free stays transparent.
        (_duration, Frames, _clear) = (milliseconds, Frames + 1, _clear | clear | (Frames == 0 && (width < _width || height < _height)));
    }
}
