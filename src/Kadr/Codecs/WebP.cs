using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kadr.Codecs;

/// <summary>The WebP container (RFC 9649): a lossy or lossless picture, with transparency kept apart for the lossy one, or the first frame of an animation.</summary>
internal static class WebP
{
    private const byte HasProfile = 0x20;
    public const byte HasAlpha = 0x10;
    private const byte Moves = 0x02;

    /// <summary>Null for a damaged file and for one with more than <paramref name="maxPixels"/> pixels.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Pixels? Decode(ReadOnlySpan<byte> file, long maxPixels = long.MaxValue, CancellationToken ct = default)
    {
        if (!PhotoHeader.Stored(file, out var header) || header.Format != PhotoFormat.WebP || header.Pixels > maxPixels || header.Pixels > Array.MaxLength / 4) return null;
        ReadOnlySpan<byte> alpha = default;
        for (var rest = Content(file); Next(ref rest, out var type, out var body);)
        {
            if (type.SequenceEqual("ALPH"u8)) alpha = body;
            else if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8)) return Picture(type, body, alpha, header.Width, header.Height, ct);
            else if (type.SequenceEqual("ANMF"u8)) return First(file, header, ct);
        }
        return null;
    }

    /// <summary>A lossless file. Null when a side is longer than the format can hold.</summary>
    public static byte[]? EncodeLossless(Pixels picture, CancellationToken ct = default) => Vp8LWriter.Encode(picture, ct) is { } body ? File(("VP8L", body)) : null;

    /// <summary>A lossy file, with its transparency kept exactly. Null when the format cannot hold it: a side too long, or far too many small blocks to describe.</summary>
    public static byte[]? EncodeLossy(Pixels picture, int quality, CancellationToken ct = default)
    {
        byte[]? alpha = null;
        return EncodeLossy(picture, quality, ref alpha, ct);
    }

    /// <summary>
    /// The same for a picture that may be saved more than once. Its transparency does not depend on the quality, so the first file leaves it in
    /// <paramref name="alpha"/> for the next ones: empty when there is none.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[]? EncodeLossy(Pixels picture, int quality, ref byte[]? alpha, CancellationToken ct)
    {
        if (Vp8Writer.Encode(picture, quality, ct) is not { } body) return null;
        var (width, height, _) = picture;
        alpha ??= Alpha(picture, ct);
        if (alpha.Length == 0) return File(("VP8 ", body));
        return File(("VP8X", Extended(width, height)), ("ALPH", alpha), ("VP8 ", body));
    }

    /// <summary>The header of a file with transparency.</summary>
    private static byte[] Extended(int width, int height) =>
        [HasAlpha, 0, 0, 0, (byte)(width - 1), (byte)(width - 1 >> 8), 0, (byte)(height - 1), (byte)(height - 1 >> 8), 0];

    [MethodImpl(Lanes.Hot)]
    private static byte[] Alpha(Pixels picture, CancellationToken ct)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        if (pixels.IndexOfAnyExceptInRange(0xFF000000, uint.MaxValue) < 0) return [];
        var alpha = new uint[pixels.Length];
        for (var i = 0; i < alpha.Length; i++) alpha[i] = 0xFF000000 | pixels[i] >> 24 << 8;
        return [1, .. Vp8LWriter.Encode(alpha, picture.Width, picture.Height, colour: false, ct)];
    }

    /// <summary>The same for a picture without transparency that comes row by row. Null as well when the file it comes from is damaged.</summary>
    public static byte[]? EncodeLossy(Rows picture, ReadOnlySpan<byte> source, int quality, CancellationToken ct) =>
        Vp8Writer.Encode(picture, source, quality, ct) is { } body ? File(("VP8 ", body)) : null;

    private static byte[] File(params ReadOnlySpan<(string Type, byte[] Body)> chunks) => Chunks("RIFF\0\0\0\0WEBP"u8, chunks);

    /// <summary>
    /// The chunks behind this start. When that is one of a file, its length is filled in. A lossy picture counts the byte that evens it out as its own, as
    /// libwebp writes it: ImageSharp 3.1 does not step over that byte when it is none of the picture, and refuses the file.
    /// </summary>
    private static byte[] Chunks(ReadOnlySpan<byte> start, params ReadOnlySpan<(string Type, byte[] Body)> chunks)
    {
        var length = start.Length;
        foreach (var (_, body) in chunks) length += 8 + body.Length + (body.Length & 1);
        var file = new byte[length];
        start.CopyTo(file);
        if (start.Length > 0) BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), length - 8);
        var at = start.Length;
        foreach (var (type, body) in chunks)
        {
            Encoding.ASCII.GetBytes(type, file.AsSpan(at));
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at + 4), type == "VP8 " ? body.Length + 1 & ~1 : body.Length);
            body.CopyTo(file, at + 8);
            at += 8 + body.Length + (body.Length & 1);
        }
        return file;
    }

    /// <summary>The compressed picture alone, or null for an animation and for a file without a whole picture.</summary>
    public static Bare? Bare(ReadOnlySpan<byte> file)
    {
        ReadOnlySpan<byte> alpha = default;
        for (var rest = Content(file); Next(ref rest, out var type, out var body);)
        {
            if (type.SequenceEqual("ANMF"u8)) return null;
            if (type.SequenceEqual("ALPH"u8)) alpha = body;
            else if (type.SequenceEqual("VP8L"u8)) return new(File(("VP8L", body.ToArray())), PhotoOutput.WebPLossless);
            else if (type.SequenceEqual("VP8 "u8))
                return new(alpha.IsEmpty || !PhotoHeader.Stored(file, out var size) ? File(("VP8 ", body.ToArray())) : File(("VP8X", Extended(size.Width, size.Height)), ("ALPH", alpha.ToArray()), ("VP8 ", body.ToArray())), PhotoOutput.WebP);
        }
        return null;
    }

    /// <summary>What a frame of an animation holds, lossless without a quality. Null when the format cannot hold it.</summary>
    [MethodImpl(Lanes.Hot)]
    public static byte[]? Encode(Pixels picture, int? quality, out bool clear, CancellationToken ct)
    {
        clear = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan()).IndexOfAnyExceptInRange(0xFF000000, uint.MaxValue) >= 0;
        if (quality is not { } lossy) return Vp8LWriter.Encode(picture, ct) is { } exact ? Chunks([], ("VP8L", exact)) : null;
        if (Vp8Writer.Encode(picture, lossy, ct) is not { } body) return null;
        return clear ? Chunks([], ("ALPH", Alpha(picture, ct)), ("VP8 ", body)) : Chunks([], ("VP8 ", body));
    }

    /// <summary>A whole animation of the frames that <see cref="Encode"/> has made, each in a chunk of its own.</summary>
    public static byte[] Animation(int width, int height, int plays, bool clear, ReadOnlySpan<byte> frames)
    {
        byte[] start =
        [
            .. "RIFF\0\0\0\0WEBPVP8X"u8, 10, 0, 0, 0, (byte)(Moves | (clear ? HasAlpha : 0)), 0, 0, 0, (byte)(width - 1), (byte)(width - 1 >> 8), 0, (byte)(height - 1), (byte)(height - 1 >> 8), 0,
            .. "ANIM"u8, 6, 0, 0, 0, 0, 0, 0, 0, (byte)plays, (byte)(plays >> 8), // the background is transparent
        ];
        BinaryPrimitives.WriteInt32LittleEndian(start.AsSpan(4), start.Length + frames.Length - 8);
        return [.. start, .. frames];
    }

    /// <summary>The body of the first chunk of this type, or nothing.</summary>
    public static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> file, ReadOnlySpan<byte> wanted)
    {
        for (var rest = Content(file); Next(ref rest, out var type, out var body);) if (type.SequenceEqual(wanted)) return body;
        return default;
    }

    /// <summary>
    /// Goes on to the next frame of an animation, beginning at zero. False at the end, and at once for a file that holds a picture and no animation. A frame that is cut
    /// short is there, but cannot be read.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static bool Next(ReadOnlySpan<byte> file, ref int at, ref int plays, out Step step)
    {
        step = default;
        var content = Content(file);
        for (var rest = content[Math.Min(at, content.Length)..]; Next(ref rest, out var type, out var body);)
        {
            var start = at + 12;
            at = content.Length - rest.Length;
            if (type.SequenceEqual("ANIM"u8) && body.Length >= 6) plays = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
            if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8)) return false;
            if (!type.SequenceEqual("ANMF"u8)) continue;
            if (body.Length < 16) return true;
            var clear = false;
            for (var parts = body[16..]; Next(ref parts, out var kind, out var part);) clear |= kind.SequenceEqual("ALPH"u8) || kind.SequenceEqual("VP8L"u8) && part.Length >= 5 && (part[4] & 0x10) != 0;
            step = new(Three(body) * 2, Three(body[3..]) * 2, Three(body[6..]) + 1, Three(body[9..]) + 1, Step.Shown(Three(body[12..])), (body[15] & 1) != 0 ? Leaves.Nothing : Leaves.Everything, (body[15] & 2) == 0, clear, start);
            return true;
        }
        var cut = at > 0 && content[at..].StartsWith("ANMF"u8);
        at = content.Length;
        return cut;

        static int Three(ReadOnlySpan<byte> from) => from[0] | from[1] << 8 | from[2] << 16;
    }

    /// <summary>The colour profile, when the header says that there is one.</summary>
    public static ReadOnlySpan<byte> Profile(ReadOnlySpan<byte> file) =>
        Find(file, "VP8X"u8) is { Length: >= 10 } header && (header[0] & HasProfile) != 0 ? Find(file, "ICCP"u8) : default;

    // What the file says about its own length counts only when there is more.
    private static ReadOnlySpan<byte> Content(ReadOnlySpan<byte> file) =>
        file.Length < 12 ? default : file[12..(int)Math.Clamp(BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) + 8L, 12, file.Length)];

    /// <summary>Takes one whole chunk off the front.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Next(scoped ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> type, out ReadOnlySpan<byte> body)
    {
        type = body = default;
        if (rest.Length < 8) return false;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]);
        if (length > rest.Length - 8) return false;
        type = rest[..4];
        body = rest.Slice(8, (int)length);
        rest = rest[Math.Min(8 + (int)length + (int)(length & 1), rest.Length)..];
        return true;
    }

    /// <summary>The first frame, on a transparent canvas when it does not fill it.</summary>
    [MethodImpl(Lanes.Hot)]
    private static Pixels? First(ReadOnlySpan<byte> file, PhotoHeader header, CancellationToken ct)
    {
        var (at, plays) = (0, 0);
        if (!Next(file, ref at, ref plays, out var step) || Picture(file, step, header, ct) is not { } picture) return null;
        if (step.Width == header.Width && step.Height == header.Height) return picture;
        var canvas = new Pixels(header.Width, header.Height, new byte[header.Pixels * 4]);
        Place(step, picture, canvas);
        return canvas;
    }

    /// <summary>The picture of one frame, or null when it is damaged or reaches outside the canvas.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Pixels? Picture(ReadOnlySpan<byte> file, in Step step, PhotoHeader canvas, CancellationToken ct)
    {
        var chunk = file[Math.Min(step.At, file.Length)..];
        if (step.Width == 0 || step.Left + step.Width > canvas.Width || step.Top + step.Height > canvas.Height || !Next(ref chunk, out _, out var data)) return null;
        ReadOnlySpan<byte> alpha = default;
        for (var rest = data[16..]; Next(ref rest, out var type, out var body);)
        {
            if (type.SequenceEqual("ALPH"u8)) alpha = body;
            else if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8)) return Picture(type, body, alpha, step.Width, step.Height, ct);
        }
        return null;
    }

    /// <summary>Lays a frame over what is on the canvas already, or puts it in its place.</summary>
    [MethodImpl(Lanes.Hot)]
    public static void Place(in Step step, Pixels picture, Pixels canvas)
    {
        var from = MemoryMarshal.Cast<byte, uint>(picture.Rgba.AsSpan());
        var to = MemoryMarshal.Cast<byte, uint>(canvas.Rgba.AsSpan());
        for (var y = 0; y < step.Height; y++)
        {
            var line = from.Slice(y * step.Width, step.Width);
            var row = to.Slice((step.Top + y) * canvas.Width + step.Left, step.Width);
            if (!step.Over)
            {
                line.CopyTo(row);
                continue;
            }
            for (var x = 0; x < row.Length; x++)
            {
                var pixel = line[x];
                if (pixel >= 0xFF000000) row[x] = pixel;
                else if (pixel > 0xFFFFFF) row[x] = Over(pixel, row[x]);
            }
        }

        static uint Over(uint pixel, uint under)
        {
            // How much of the result each of the two makes, in parts of 255 × 255.
            var own = (pixel >> 24) * 255;
            var below = (under >> 24) * (255 - (pixel >> 24));
            var all = own + below;
            return Mix(0) | Mix(8) << 8 | Mix(16) << 16 | (all + 127) / 255 << 24;

            uint Mix(int shift) => ((pixel >> shift & 0xFF) * own + (under >> shift & 0xFF) * below + all / 2) / all;
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static Pixels? Picture(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data, ReadOnlySpan<byte> alpha, int width, int height, CancellationToken ct)
    {
        if (type[3] != 'L')
        {
            if (!Vp8.Fits(data, width, height)) return null; // before any memory is taken
            var rgba = GC.AllocateUninitializedArray<byte>(width * height * 4); // whoever returns it has filled it
            var more = false;
            if (!alpha.IsEmpty && !Alpha(alpha, width, height, rgba, out more, ct)) return null;
            return Vp8.Decode(data, width, height, rgba, alpha.IsEmpty, out var spare, ct) ? new(width, height, rgba) { Spare = spare || more } : null;
        }
        if (data.Length < 5 || data[0] != 0x2F) return null;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
        if ((size & 0x3FFF) + 1 != width || (size >> 14 & 0x3FFF) + 1 != height || size >> 29 != 0) return null;
        var whole = GC.AllocateUninitializedArray<byte>(width * height * 4);
        var pixels = MemoryMarshal.Cast<byte, uint>(whole.AsSpan());
        if (!Vp8L.Decode(data[5..], width, height, pixels, out var left, ct)) return null;
        // Blue and red change places.
        var x = 0;
        for (; x <= pixels.Length - Vector<uint>.Count; x += Vector<uint>.Count)
        {
            var some = new Vector<uint>(pixels[x..]);
            (some & new Vector<uint>(0xFF00FF00) | some >> 16 & new Vector<uint>(0xFF) | (some & new Vector<uint>(0xFF)) << 16).CopyTo(pixels[x..]);
        }
        for (; x < pixels.Length; x++) pixels[x] = pixels[x] & 0xFF00FF00 | pixels[x] >> 16 & 0xFF | (pixels[x] & 0xFF) << 16;
        return new(width, height, whole) { Spare = left };
    }

    /// <summary>Fills in the fourth byte of every pixel.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool Alpha(ReadOnlySpan<byte> data, int width, int height, Span<byte> rgba, out bool spare, CancellationToken ct)
    {
        spare = false;
        var (packing, filter) = (data[0] & 3, data[0] >> 2 & 3);
        data = data[1..];
        if (packing > 1) return false;
        if (packing == 0)
        {
            if (data.Length < width * height) return false;
            spare = data.Length > width * height;
            for (var i = 0; i < width * height; i++) rgba[i * 4 + 3] = data[i];
        }
        else
        {
            var pixels = MemoryMarshal.Cast<byte, uint>(rgba);
            if (!Vp8L.Decode(data, width, height, pixels, out spare, ct)) return false;
            var (x, top) = (0, new Vector<uint>(0xFF000000)); // it was stored as green
            for (; x <= pixels.Length - Vector<uint>.Count; x += Vector<uint>.Count) (new Vector<uint>(pixels[x..]) << 16 & top).CopyTo(pixels[x..]);
            for (; x < pixels.Length; x++) pixels[x] = pixels[x] << 16 & 0xFF000000;
        }
        if (filter == 0) return true;

        // Differences from the pixel to the left, above, or both less the one across.
        for (var y = 0; y < height; y++)
        {
            var row = rgba.Slice(y * width * 4, width * 4);
            var above = y > 0 ? rgba.Slice((y - 1) * width * 4, width * 4) : default;
            if (y > 0) row[3] += above[3];
            if (y == 0 || filter == 1) for (var x = 7; x < row.Length; x += 4) row[x] += row[x - 4];
            else if (filter == 2) for (var x = 7; x < row.Length; x += 4) row[x] += above[x];
            else for (var x = 7; x < row.Length; x += 4) row[x] += (byte)Math.Clamp(row[x - 4] + above[x] - above[x - 4], 0, 255);
        }
        return true;
    }
}
