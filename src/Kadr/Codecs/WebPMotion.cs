using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kadr.Codecs;

/// <summary>
/// Writes an animated WebP frame by frame, lossless without a quality. Every frame holds only the rectangle in which something has changed. Where nothing has, a pixel is never
/// written again, so a still background does not tremble however lossy the frames are. What has changed is found by comparing the pictures that come in and not what was
/// saved, so each pixel is as exact as in a single picture and errors do not add up.
/// </summary>
internal sealed class WebPMotion(int width, int height, int? quality)
{
    private const int LongestFrame = (1 << 24) - 1; // milliseconds
    private const int HeadBytes = 24; // of a frame: the name and the length of its chunk, and where, how large and how long it is
    private const int Longest = 1 << 30;   // bytes of a file

    private readonly uint[] _shown = new uint[width * height]; // begins transparent, as the canvas does
    private readonly MemoryStream _file = new();
    private long _last;     // where the last frame begins
    private int _duration;  // of the last frame
    private bool _clear;

    /// <summary>How many frames have been written. Those that repeat the one before only make it longer.</summary>
    public int Frames { get; private set; }

    /// <summary>What they take.</summary>
    public long Bytes => _file.Length;

    /// <summary>Whether the format could not hold one of them. Then there is no file.</summary>
    public bool Failed { get; private set; }

    /// <summary>One more picture, in which fully transparent pixels have no colour.</summary>
    [MethodImpl(Lanes.Hot)]
    public void Add(Pixels picture, int milliseconds, CancellationToken ct)
    {
        if (Failed) return;
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        if (Changed(pixels) is not var (left, top, right, bottom))
        {
            if (Frames > 0 && _duration <= LongestFrame - milliseconds)
            {
                Last(_duration + milliseconds);
                return;
            }
            // Something has to be there to be shown, and this changes nothing.
            Write(new(1, 1, new byte[4]), 0, 0, true, null, milliseconds, ct);
            return;
        }
        // The format counts places in twos.
        (left, top) = (left & ~1, top & ~1);
        var (wide, high) = (right - left, bottom - top);
        var (piece, over, still) = (new Pixels(wide, high, GC.AllocateUninitializedArray<byte>(wide * high * 4)), true, 0);
        for (var y = 0; y < high; y++)
        {
            var from = (top + y) * width + left;
            var line = pixels.Slice(from, wide);
            var shown = _shown.AsSpan(from, wide);
            line.CopyTo(MemoryMarshal.Cast<byte, uint>(piece.Rgba.AsSpan())[(y * wide)..]);
            for (var x = 0; x < line.Length; x++)
                if (line[x] == shown[x]) still++;
                else if (line[x] < 0xFF000000) over = false; // nothing laid over a pixel makes it more transparent
        }
        if (still == 0 || !over) Write(piece, left, top, false, quality, milliseconds, ct);
        else Write(Holes(piece, left, top), left, top, true, quality, milliseconds, ct);
        if (Mode == 2 && over && still > 0 && !Failed && quality is null)
        {
            var (length, duration, frames) = (_last, _duration, Frames);
            Write(piece, left, top, false, quality, milliseconds, ct);
            var (a, b) = (_last - length, _file.Length - _last);
            Console.WriteLine($"{wide}x{high} still {still * 100 / wide / high}% holes {a} whole {b}");
            Frames--;
            if (b < a) { var bytes = _file.GetBuffer().AsSpan((int)_last, (int)b).ToArray(); _file.SetLength(length); _file.Position = length; _file.Write(bytes); }
            else { _file.SetLength(_last); _file.Position = _last; }
            _last = length;
        }
        for (var y = top; y < bottom; y++) pixels.Slice(y * width + left, wide).CopyTo(_shown.AsSpan(y * width + left));
    }

    public static int Mode = int.Parse(Environment.GetEnvironmentVariable("MODE") ?? "0"), Side2 = int.Parse(Environment.GetEnvironmentVariable("SIDE") ?? "8"), Share = int.Parse(Environment.GetEnvironmentVariable("SHARE") ?? "0");

    /// <summary>The same with nothing where nothing has changed.</summary>
    [MethodImpl(Lanes.Hot)]
    private Pixels Holes(Pixels piece, int left, int top)
    {
        var made = new Pixels(piece.Width, piece.Height, (byte[])piece.Rgba.Clone());
        var pixels = MemoryMarshal.Cast<byte, uint>(made.Rgba.AsSpan());
        var side = quality is null ? 1 : Side2;
        for (var y = 0; y < piece.Height; y += side)
            for (var x = 0; x < piece.Width; x += side)
            {
                var (wide, high, changed) = (Math.Min(side, piece.Width - x), Math.Min(side, piece.Height - y), 0);
                for (var line = 0; line < high; line++)
                    for (var i = 0; i < wide; i++) if (pixels[(y + line) * piece.Width + x + i] != _shown[(top + y + line) * width + left + x + i]) changed++;
                if (changed * 100 > Share * wide * high) continue;
                for (var line = 0; line < high; line++)
                    for (var i = 0; i < wide; i++) if (pixels[(y + line) * piece.Width + x + i] == _shown[(top + y + line) * width + left + x + i]) pixels[(y + line) * piece.Width + x + i] = 0;
            }
        return made;
    }

    /// <summary>The smallest rectangle around all that has changed.</summary>
    [MethodImpl(Lanes.Hot)]
    private (int Left, int Top, int Right, int Bottom)? Changed(ReadOnlySpan<uint> pixels)
    {
        var top = pixels.CommonPrefixLength(_shown) / width;
        if (top >= height) return null;
        var bottom = height;
        while (Row(pixels, bottom - 1).SequenceEqual(Row(_shown, bottom - 1))) bottom--;
        var (left, right) = (width, 0);
        for (var y = top; y < bottom; y++)
        {
            var now = Row(pixels, y);
            var before = Row(_shown, y);
            left = Math.Min(left, now.CommonPrefixLength(before));
            var end = width;
            while (end > right && now[end - 1] == before[end - 1]) end--;
            right = Math.Max(right, end);
        }
        return (left, top, right, bottom);

        ReadOnlySpan<uint> Row(ReadOnlySpan<uint> all, int y) => all.Slice(y * width, width);
    }

    [MethodImpl(Lanes.Hot)]
    private void Write(Pixels piece, int left, int top, bool over, int? kept, int milliseconds, CancellationToken ct)
    {
        if (WebP.Encode(piece, kept, out var clear, ct) is not { } body || _file.Length + body.Length > Longest)
        {
            Failed = true;
            return;
        }
        Span<byte> head = stackalloc byte[HeadBytes];
        "ANMF"u8.CopyTo(head);
        BinaryPrimitives.WriteInt32LittleEndian(head[4..], HeadBytes - 8 + body.Length);
        // Each number has three bytes, so the next one covers the fourth.
        BinaryPrimitives.WriteInt32LittleEndian(head[8..], left / 2);
        BinaryPrimitives.WriteInt32LittleEndian(head[11..], top / 2);
        BinaryPrimitives.WriteInt32LittleEndian(head[14..], piece.Width - 1);
        BinaryPrimitives.WriteInt32LittleEndian(head[17..], piece.Height - 1);
        BinaryPrimitives.WriteInt32LittleEndian(head[20..], milliseconds | (over ? 0 : 2 << 24));
        _last = _file.Length;
        _file.Write(head);
        _file.Write(body);
        (_duration, Frames, _clear) = (milliseconds, Frames + 1, _clear | clear);
    }

    /// <summary>Makes the last frame last longer.</summary>
    private void Last(int milliseconds)
    {
        _duration = milliseconds;
        var place = _file.GetBuffer().AsSpan((int)_last + HeadBytes - 4);
        BinaryPrimitives.WriteInt32LittleEndian(place, milliseconds | place[3] << 24);
    }

    /// <summary>The whole file, or null when a frame could not be saved.</summary>
    public byte[]? File(int plays) => Failed ? null : WebP.Animation(width, height, plays, _clear, _file.GetBuffer().AsSpan(0, (int)_file.Length));
}
