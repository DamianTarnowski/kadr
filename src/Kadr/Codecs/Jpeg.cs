using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Kadr.Codecs;

/// <summary>
/// JPEG reader written from ITU-T T.81: baseline and progressive, grey, YCbCr, RGB, CMYK and YCCK, any sampling, restart markers. It can decode
/// straight to 1/2, 1/4 or 1/8 of the size. The inverse transform and the chroma filter round the way the IJG reference does, so the pixels agree.
/// A photo with part of its data missing gives null; one that lacks only the end marker is whole.
/// Rows are made when they are asked for. Most photos have all of their data in one place and are read no further than that.
/// </summary>
internal sealed class Jpeg : Rows
{
    private const int MaxScans = 100; // real files have about ten; every scan of a crafted one costs a pass over the whole picture

    internal static ReadOnlySpan<byte> ZigZag =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    private readonly int[]?[] _quantisation = new int[]?[4];
    private readonly Huffman?[] _dc = new Huffman?[4], _ac = new Huffman?[4];
    private Component[] _components = [];
    private int _width, _height, _hMax, _vMax, _mcuWide, _mcuHigh, _restart, _size, _adobe = -1;
    private int _left, _top, _right, _bottom; // the pixels wanted, at the size decoded
    private bool _progressive, _jfif, _inks, _rgb;
    private bool? _luma;
    private Area? _part;
    private CancellationToken _ct;

    private Scan _scan;
    private int _endOfBand, _untilRestart;
    private bool _waiting;                             // the scan is read together with the rows
    private (ulong, int, int, int) _bits;              // and this is where it goes on
    private int _done, _given;                         // rows of MCUs whose samples have been made, and rows of the picture
    private bool _damaged;
    private bool _spare;                               // something lies between two parts of a scan or behind one
    private byte[][] _lines = [];
    private ushort[] _sums = [];

    /// <summary>
    /// Scale is the smallest useful size; the result is the nearest of 1/8, 1/4, 1/2 and 1 that is not below it. With <paramref name="inks"/> a CMYK photo
    /// comes back as the four inks it stores, 255 meaning none, for a colour profile to turn into something visible.
    /// </summary>
    public static Pixels? Decode(ReadOnlySpan<byte> file, double scale = 1, long maxPixels = 64_000_000, CancellationToken ct = default, bool inks = false) =>
        Decode(file, scale, maxPixels, ct, inks, null, out _);

    /// <summary>
    /// The same for one part of the photo, given in its full size. All of the file is read, but only blocks around the part become pixels. They are exactly those
    /// that the whole photo has there; <paramref name="frame"/> says where.
    /// </summary>
    public static Pixels? Decode(ReadOnlySpan<byte> file, double scale, long maxPixels, CancellationToken ct, bool inks, Area? part, out Frame? frame)
    {
        frame = null;
        if (Open(file, scale, maxPixels, ct, inks, part) is not { } jpeg || jpeg.Whole(file) is not { } picture || !jpeg.Sound(file)) return null;
        frame = jpeg.Frame;
        return picture;
    }

    /// <summary>
    /// The same row by row. Null for a file that is seen to be damaged before the first row; <see cref="Sound"/> tells about the rest. Where a JPEG is only a part of
    /// something else, its <paramref name="tables"/> may be kept apart, and whether three components are <paramref name="luma"/> and two differences is said there.
    /// Four then come as they are.
    /// </summary>
    public static Jpeg? Open(ReadOnlySpan<byte> file, double scale, long maxPixels, CancellationToken ct, bool inks, Area? part, Jpeg? tables = null, bool? luma = null)
    {
        var jpeg = new Jpeg { _inks = inks, _size = scale <= 1 / 8d ? 1 : scale <= 1 / 4d ? 2 : scale <= 1 / 2d ? 4 : 8, _part = part, _ct = ct, _luma = luma };
        tables?._quantisation.CopyTo(jpeg._quantisation, 0);
        tables?._dc.CopyTo(jpeg._dc, 0);
        tables?._ac.CopyTo(jpeg._ac, 0);
        if (!jpeg.Read(file, maxPixels)) return null;
        jpeg.Prepare();
        return jpeg;
    }

    /// <summary>Only the tables of a file, which need not have a picture.</summary>
    public static Jpeg Tables(ReadOnlySpan<byte> file)
    {
        var jpeg = new Jpeg();
        jpeg.Read(file, 0);
        return jpeg;
    }

    public int Channels => _components.Length;

    /// <summary>Where the rows lie in the whole picture.</summary>
    public Frame Frame => new(_left, _top, Up(_width * _size, 8), Up(_height * _size, 8));

    /// <summary>
    /// Reads what is left of the file and says whether all of it was in order. To be asked before anything made of the rows is used. No more rows come after that.
    /// </summary>
    public bool Sound(ReadOnlySpan<byte> file) => _waiting ? Reach(file, _mcuHigh - 1) : !_damaged;

    /// <summary>Whether the scans hold more than the picture. Known when <see cref="Sound"/> has been asked. It does no harm here, but must not be handed on with them.</summary>
    public bool Spare(ReadOnlySpan<byte> file) => _spare || _waiting && Goes(file, new(file, _bits));

    /// <summary>Whether a scan goes on although all of its blocks have been read.</summary>
    private static bool Goes(ReadOnlySpan<byte> file, Bits bits)
    {
        var at = bits.Position;
        return bits.Left || NextMarker(file, ref at, out var marker) && marker is >= 0xD0 and <= 0xD7;
    }

    private bool Read(ReadOnlySpan<byte> file, long maxPixels)
    {
        if (!file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8])) return false;
        var scans = 0;
        for (var at = 2; ;)
        {
            _ct.ThrowIfCancellationRequested();
            if (!NextMarker(file, ref at, out var marker)) return Whole(ended: false);
            if (marker == 0xD9) return Whole(ended: true);
            if (marker is 0x01 or (>= 0xD0 and <= 0xD8)) continue;
            if (file.Length - at < 2) return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(file[at..]);
            if (length < 2 || length > file.Length - at) return false;
            var body = file.Slice(at + 2, length - 2);
            at += length;
            var fine = marker switch
            {
                0xC0 or 0xC1 or 0xC2 => ReadFrame(body, marker == 0xC2, maxPixels, file.Length - at),
                0xC4 => ReadHuffman(body),
                0xDB => ReadQuantisation(body),
                0xDD => ReadRestart(body),
                0xDA => ++scans <= MaxScans && ReadScan(body, file, ref at, scans == 1),
                >= 0xC3 and <= 0xCF => false, // lossless, hierarchical and arithmetic files are not photos anyone uploads
                _ => true,
            };
            if (!fine || _waiting) return fine;
            if (marker == 0xE0) _jfif |= body.StartsWith("JFIF"u8);
            if (marker == 0xEE && body.Length >= 12 && body.StartsWith("Adobe"u8)) _adobe = body[11];
        }
    }

    [MethodImpl(Lanes.Hot)]
    internal static bool NextMarker(ReadOnlySpan<byte> file, ref int at, out byte marker)
    {
        for (; at + 1 < file.Length; at++)
        {
            var next = file[at..^1].IndexOf((byte)0xFF);
            if (next < 0) break;
            at += next;
            if (file[at + 1] is 0 or 0xFF) continue;
            marker = file[at + 1];
            at += 2;
            return true;
        }
        marker = 0;
        return false;
    }

    /// <summary>Whether nothing but the end comes after the scan that begins here.</summary>
    [MethodImpl(Lanes.Hot)]
    private static bool IsLast(ReadOnlySpan<byte> file, int at)
    {
        while (NextMarker(file, ref at, out var marker)) if (marker is not (0x01 or (>= 0xD0 and <= 0xD8))) return marker == 0xD9;
        return true;
    }

    /// <summary>Without the end marker a progressive photo counts as whole only when every coefficient has arrived in full.</summary>
    private bool Whole(bool ended) => _components.Length > 0 && Array.TrueForAll(_components, c => c.Missing[0] >= 0
        && (ended || !_progressive || Array.TrueForAll(c.Missing, bits => bits == 0)));

    private bool ReadFrame(ReadOnlySpan<byte> body, bool progressive, long maxPixels, int bytesLeft)
    {
        if (_components.Length > 0 || body.Length < 6 || body[0] != 8) return false;
        (_height, _width, _progressive) = (BinaryPrimitives.ReadUInt16BigEndian(body[1..]), BinaryPrimitives.ReadUInt16BigEndian(body[3..]), progressive);
        int count = body[5];
        if (_width == 0 || _height == 0 || count is not (1 or 3 or 4) || body.Length < 6 + count * 3) return false;
        if ((long)_width * _height > Math.Min(maxPixels, Array.MaxLength / 4)) return false;
        var components = new Component[count];
        for (var i = 0; i < count; i++)
        {
            var from = body.Slice(6 + i * 3, 3);
            var c = components[i] = new() { Id = from[0], H = from[1] >> 4, V = from[1] & 15, Quantisation = from[2] };
            if (c.H is 0 or > 4 || c.V is 0 or > 4 || c.Quantisation > 3) return false;
            if (count == 1) c.H = c.V = 1; // with one component the factors mean nothing
            (_hMax, _vMax) = (Math.Max(_hMax, c.H), Math.Max(_vMax, c.V));
        }
        (_mcuWide, _mcuHigh) = (Up(_width, 8 * _hMax), Up(_height, 8 * _vMax));
        // A block takes at least one bit for its average and, in a sequential file, another to say that nothing follows. A file too short
        // for its picture is turned away before any memory is taken for it.
        var blocks = 0L;
        foreach (var c in components) blocks += (long)Up(Up(_width * c.H, _hMax), 8) * Up(Up(_height * c.V, _vMax), 8);
        if (blocks * (progressive ? 1 : 2) > bytesLeft * 8L) return false;
        var part = (_part ?? new(0, 0, _width, _height)).Scale(_size / 8d);
        ((_left, _right), (_top, _bottom)) = (Around(part.Left, part.Width, Up(_width * _size, 8)), Around(part.Top, part.Height, Up(_height * _size, 8)));
        foreach (var c in components)
        {
            // Chroma stored at half the size can be decoded at twice the luma scale, and then needs no enlarging.
            c.Size = _size;
            while (c.Size < 8 && _hMax % (c.H * (c.Size / _size) * 2) == 0 && _vMax % (c.V * (c.Size / _size) * 2) == 0) c.Size *= 2;
            (c.BlocksWide, c.BlocksHigh) = (Up(Up(_width * c.H, _hMax), 8), Up(Up(_height * c.V, _vMax), 8));
            (c.Stride, c.Rows) = (_mcuWide * c.H, _mcuHigh * c.V);
            if ((long)c.Stride * c.Rows * 64 > Array.MaxLength) return false;
            if (progressive) (c.Coefficients, c.Filled) = (new short[c.Stride * c.Rows * c.Stored], new ulong[c.Stride * c.Rows]);
            (c.FirstX, c.LastX) = Blocks(_left, _right, c.H * c.Size, _hMax * _size, c.Size);
            (c.FirstY, c.LastY) = Blocks(_top, _bottom, c.V * c.Size, _vMax * _size, c.Size);
        }
        _components = components;
        return true;
    }

    private static int Up(int value, int by) => (value + by - 1) / by;

    /// <summary>The whole pixels that a part touches, from the first to the one after the last. At least eight where there are as many, which is what the resizer likes.</summary>
    private static (int First, int End) Around(double start, double length, int all)
    {
        var first = (int)Math.Clamp(Math.Floor(start), 0, all - 1);
        var end = (int)Math.Clamp(Math.Ceiling(start + length), first + 1, all);
        end = Math.Min(Math.Max(end, first + 8), all);
        return (Math.Max(Math.Min(first, end - 8), 0), end);
    }

    /// <summary>The blocks that hold the samples for these pixels, and one more sample on both sides for the blend with the neighbours.</summary>
    private static (int First, int Last) Blocks(int first, int end, int own, int full, int size) => (Math.Max(first * own / full - 1, 0) / size, ((end - 1) * own / full + 1) / size);

    private bool ReadQuantisation(ReadOnlySpan<byte> body)
    {
        while (!body.IsEmpty)
        {
            var (wide, id) = (body[0] >> 4, body[0] & 15);
            var size = wide == 0 ? 64 : 128;
            if (wide > 1 || id > 3 || body.Length < 1 + size) return false;
            var table = new int[64];
            for (var i = 0; i < 64; i++) table[ZigZag[i]] = wide == 0 ? body[1 + i] : BinaryPrimitives.ReadUInt16BigEndian(body[(1 + i * 2)..]);
            _quantisation[id] = table;
            body = body[(1 + size)..];
        }
        return true;
    }

    private bool ReadHuffman(ReadOnlySpan<byte> body)
    {
        while (!body.IsEmpty)
        {
            if (body.Length < 17) return false;
            var (kind, id) = (body[0] >> 4, body[0] & 15);
            var total = 0;
            foreach (var count in body.Slice(1, 16)) total += count;
            if (kind > 1 || id > 3 || total > 256 || body.Length < 17 + total || Huffman.Build(body.Slice(1, 16), body.Slice(17, total)) is not { } table) return false;
            (kind == 0 ? _dc : _ac)[id] = table;
            body = body[(17 + total)..];
        }
        return true;
    }

    private bool ReadRestart(ReadOnlySpan<byte> body)
    {
        if (body.Length < 2) return false;
        _restart = BinaryPrimitives.ReadUInt16BigEndian(body);
        return true;
    }

    private bool ReadScan(ReadOnlySpan<byte> body, ReadOnlySpan<byte> file, ref int at, bool isFirst)
    {
        if (body.IsEmpty || _components.Length == 0) return false;
        int count = body[0];
        if (count == 0 || count > _components.Length || body.Length < 4 + count * 2) return false;
        var (first, last, before, shift) = (body[1 + count * 2], body[2 + count * 2], body[3 + count * 2] >> 4, body[3 + count * 2] & 15);
        if (!_progressive) (first, last, before, shift) = (0, 63, 0, 0);
        else if (last > 63 || first > last || shift > 13 || (first == 0) != (last == 0) || (first > 0 && count > 1) || (before > 0 && shift != before - 1)) return false;
        var scan = new Component[count];
        var blocks = 0;
        for (var i = 0; i < count; i++)
        {
            int id = body[1 + i * 2], tables = body[2 + i * 2];
            if (Array.Find(_components, c => c.Id == id) is not { } c || Array.IndexOf(scan, c) >= 0) return false;
            if (tables >> 4 > 3 || (tables & 15) > 3 || _quantisation[c.Quantisation] is not { } quantisation) return false;
            (c.Dc, c.Ac, c.Previous) = (_dc[tables >> 4], _ac[tables & 15], 0);
            if (c.Table is null) // a later table with the same number does not matter
            {
                c.Table = quantisation;
                // Steps beyond these are legal and pointless, and would not fit the 16-bit transform.
                if (Array.TrueForAll(quantisation, step => step < 4096)) c.Steps = Array.ConvertAll(quantisation, step => (short)step);
            }
            if ((first == 0 && before == 0 && c.Dc is null) || (last > 0 && c.Ac is null)) return false;
            for (var k = first; k <= last; k++)
            {
                // Every scan has to continue where the last one with these frequencies stopped.
                if (_progressive && before != Math.Max((int)c.Missing[k], 0)) return false;
                c.Missing[k] = (sbyte)shift;
            }
            blocks += c.H * c.V;
            scan[i] = c;
        }
        if (count > 1 && blocks > 10) return false;

        _scan = new(scan, first, last, before, shift);
        (_endOfBand, _untilRestart) = (0, _restart);
        var bits = new Bits(file, at);
        _waiting = !_progressive && isFirst && count == _components.Length && IsLast(file, at);
        if (_waiting)
        {
            _bits = bits.State;
            return true;
        }
        if (!_progressive) foreach (var c in scan) if (c.Samples.Length == 0) c.Keep(c.Rows);
        for (var y = 0; y < (count == 1 ? scan[0].BlocksHigh : _mcuHigh); y++) if (!ReadRow(ref bits, y)) return false;
        _spare |= Goes(file, bits);
        at = bits.Position;
        return true;
    }

    /// <summary>One row of MCUs, or of blocks when the scan has only one component.</summary>
    [MethodImpl(Lanes.Hot)]
    private bool ReadRow(ref Bits bits, int y)
    {
        _ct.ThrowIfCancellationRequested();
        var (scan, first, last, before, shift) = _scan;
        Span<short> block = stackalloc short[64];
        var only = scan[0];
        var wide = scan.Length == 1 ? only.BlocksWide : _mcuWide;
        for (var x = 0; x < wide; x++)
        {
            if (_restart > 0 && _untilRestart-- == 0)
            {
                _spare |= bits.Left;
                if (!bits.Restart()) return false;
                foreach (var c in scan) c.Previous = 0;
                (_endOfBand, _untilRestart) = (0, _restart - 1);
            }
            if (scan.Length == 1)
            {
                if (!ReadBlock(ref bits, only, x, y, first, last, before, shift, block)) return false;
                continue;
            }
            foreach (var c in scan)
                for (var v = 0; v < c.V; v++)
                    for (var h = 0; h < c.H; h++)
                        if (!ReadBlock(ref bits, c, x * c.H + h, y * c.V + v, first, last, before, shift, block)) return false;
        }
        return !bits.Exhausted;
    }

    [MethodImpl(Lanes.Hot)]
    private bool ReadBlock(ref Bits bits, Component c, int x, int y, int first, int last, int before, int shift, scoped Span<short> block)
    {
        if (!_progressive)
        {
            var seen = x >= c.FirstX && x <= c.LastX && y >= c.FirstY && y <= c.LastY;
            var used = bits.Block(c, block, !seen || c.Size == 1 ? 0 : c.Size == 2 ? 4 : c.Size == 4 ? 24 : 63);
            if (used < 0) return false;
            if (seen) Transform(block, c, used, c.Place(x, y), c.Stride * c.Size, c.Size);
            block.Clear();
            return true;
        }
        var stored = c.Coefficients.AsSpan((y * c.Stride + x) * c.Stored, c.Stored);
        if (first > 0)
        {
            ref var filled = ref c.Filled[y * c.Stride + x];
            if (_endOfBand == 0) return before == 0 ? bits.Band(c.Ac!, stored, c.Places, ref filled, first, last, shift, ref _endOfBand) : bits.Refine(c.Ac!, stored, c.Places, ref filled, first, last, shift, ref _endOfBand);
            _endOfBand--;
            if (before > 0 && filled != 0) bits.Refine(stored, c.Places, filled, first, last, shift);
            return true;
        }
        if (before > 0)
        {
            if (bits.Take(1) != 0) stored[0] |= (short)(1 << shift);
            return true;
        }
        var size = bits.Symbol(c.Dc!);
        if (size is < 0 or > 15) return false;
        c.Previous += bits.Signed(size);
        stored[0] = (short)(c.Previous << shift);
        return true;
    }

    private void Prepare()
    {
        (Width, Height) = (_right - _left, _bottom - _top);
        // A blend of neighbours reaches into the row of MCUs before or after its own, never both, so two of them are enough at any time.
        foreach (var c in _components) if (c.Samples.Length == 0) c.Keep(Math.Min(2, _mcuHigh) * c.V);
        _lines = new byte[_components.Length][];
        for (var i = 0; i < _lines.Length; i++) _lines[i] = new byte[Up(_width * _size, 8) + 16];
        _sums = new ushort[Up(_width * _size, 8) + 2];
        _rgb = _components.Length == 3 && (_luma is { } luma ? !luma : _adobe == 0 || (_adobe < 0 && !_jfif && _components is [{ Id: 'R' }, { Id: 'G' }, { Id: 'B' }]));
    }

    /// <summary>Makes the samples down to this row of MCUs.</summary>
    private bool Reach(ReadOnlySpan<byte> file, int row)
    {
        for (; _done <= row && !_damaged; _done++)
        {
            if (_waiting || _progressive) foreach (var c in _components) c.Above = (_done & ~1) * c.V;
            if (_waiting)
            {
                var bits = new Bits(file, _bits);
                _damaged = !ReadRow(ref bits, _done);
                _bits = bits.State;
            }
            else if (_progressive) foreach (var c in _components) Unpack(c, _done);
        }
        return !_damaged;
    }

    [MethodImpl(Lanes.Hot)]
    private void Unpack(Component c, int row)
    {
        _ct.ThrowIfCancellationRequested();
        Span<short> low = stackalloc short[64];
        for (var y = Math.Max(row * c.V, c.FirstY); y < (row + 1) * c.V && y < c.BlocksHigh && y <= c.LastY; y++)
            for (var x = c.FirstX; x < c.BlocksWide && x <= c.LastX; x++)
            {
                scoped ReadOnlySpan<short> stored = c.Coefficients.AsSpan((y * c.Stride + x) * c.Stored, c.Stored);
                if (c.Size < 8)
                {
                    for (var v = 0; v < c.Size; v++) stored.Slice(v * c.Size, c.Size).CopyTo(low[(v * 8)..]);
                    stored = low;
                }
                var filled = c.Filled[y * c.Stride + x]; // by the order in the file
                Transform(stored, c, filled == 0 ? 0 : (filled & ~0x1063BFFul) == 0 ? 0b011_011 : 63, c.Place(x, y), c.Stride * c.Size, c.Size);
            }
    }

    public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
    {
        var y = _top + _given;
        if (!Reach(file, Math.Min((y + 1) / (_vMax * _size), _mcuHigh - 1))) return false;
        for (var i = 0; i < _lines.Length; i++) Enlarge(_components[i], y, Up(_width * _size, 8), _lines[i], _sums);
        ReadOnlySpan<byte> one = Line(0), two = Line(1), three = Line(2), four = Line(3);
        switch (_components.Length)
        {
            case 1: Grey(one, row); break;
            case 3 when _rgb: Interleave(one, two, three, row); break;
            case 3: ToRgb(one, two, three, row); break;
            default: Ink(one, two, three, four, _adobe == 2 && _luma is null, _inks, row); break;
        }
        if (++_given == Height) foreach (var c in _components) (c.Coefficients, c.Filled) = ([], []); // whoever asks for rows has much left to do with them
        return true;

        ReadOnlySpan<byte> Line(int i) => i < _lines.Length ? _lines[i].AsSpan(_left) : default;
    }

    public override void Skip(int rows) => _given += rows;

    /// <summary>One row of a component at full width. Half-size chroma gets the usual 3:1 blend with its neighbours.</summary>
    [MethodImpl(Lanes.Hot)]
    private void Enlarge(Component c, int y, int width, Span<byte> into, Span<ushort> sums)
    {
        var (ownWidth, ownHeight) = (Up(_width * c.H * c.Size, _hMax * 8), Up(_height * c.V * c.Size, _vMax * 8));
        var (timesX, timesY) = (Ratio(_hMax * _size, c.H * c.Size), Ratio(_vMax * _size, c.V * c.Size));
        if (timesX > 2 || timesY > 2 || timesX == 0 || timesY == 0)
        {
            // Rare samplings are repeated. The sampling says which sample belongs to a pixel, not the sizes, which are rounded up.
            var (ownX, fullX, ownY, fullY) = (c.H * c.Size, _hMax * _size, c.V * c.Size, _vMax * _size);
            var line = c.Line(Math.Min(y * ownY / fullY, ownHeight - 1))[..ownWidth];
            for (var x = 0; x < width; x++) into[x] = line[Math.Min(x * ownX / fullX, ownWidth - 1)];
            return;
        }
        var at = y / timesY;
        var near = c.Line(at)[..ownWidth];
        if (timesY == 1)
        {
            if (timesX == 1) near.CopyTo(into);
            else
            {
                sums = sums[..(ownWidth + 2)];
                for (var x = 0; x < near.Length; x++) sums[x + 1] = near[x];
                Double(sums, 1, 2, 2, into);
            }
            return;
        }
        var far = c.Line(Math.Clamp((y & 1) == 0 ? at - 1 : at + 1, 0, ownHeight - 1))[..ownWidth];
        if (timesX == 1)
        {
            var round = (y & 1) == 0 ? 1 : 2;
            for (var x = 0; x < near.Length && x < far.Length && x < into.Length; x++) into[x] = (byte)(3 * near[x] + far[x] + round >> 2);
            return;
        }
        // Twice in both directions: blend the rows first, then the columns.
        sums = sums[..(ownWidth + 2)];
        var done = 0;
        for (; done + Vector<byte>.Count <= near.Length; done += Vector<byte>.Count)
        {
            Vector.Widen(new Vector<byte>(near[done..]), out var nearLow, out var nearHigh);
            Vector.Widen(new Vector<byte>(far[done..]), out var farLow, out var farHigh);
            (nearLow * 3 + farLow).CopyTo(sums[(done + 1)..]);
            (nearHigh * 3 + farHigh).CopyTo(sums[(done + 1 + Vector<ushort>.Count)..]);
        }
        for (; done < near.Length; done++) sums[done + 1] = (ushort)(3 * near[done] + far[done]);
        Double(sums, 8, 7, 4, into);

        static int Ratio(int full, int own) => full % own == 0 ? full / own : 0;
    }

    /// <summary>Twice as many samples, each a 3:1 blend of the two nearest. The first and last place of the line are for repeated edges.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Double(Span<ushort> line, ushort roundLeft, ushort roundRight, int shift, Span<byte> into)
    {
        (line[0], line[^1]) = (line[1], line[^2]);
        var pairs = MemoryMarshal.Cast<byte, ushort>(into);
        var (left, right) = (new Vector<ushort>(roundLeft), new Vector<ushort>(roundRight));
        var x = 0;
        for (; x + 2 + Vector<ushort>.Count <= line.Length && x + Vector<ushort>.Count <= pairs.Length; x += Vector<ushort>.Count)
        {
            var own = new Vector<ushort>(line[(x + 1)..]) * 3;
            (own + new Vector<ushort>(line[x..]) + left >> shift | (own + new Vector<ushort>(line[(x + 2)..]) + right >> shift) << 8).CopyTo(pairs[x..]);
        }
        for (; x + 2 < line.Length && x < pairs.Length; x++)
            pairs[x] = (ushort)(3 * line[x + 1] + line[x] + roundLeft >> shift | (3 * line[x + 1] + line[x + 2] + roundRight >> shift) << 8);
    }

    private static void Grey(ReadOnlySpan<byte> line, Span<byte> row)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(row);
        for (var x = 0; x < pixels.Length && x < line.Length; x++) pixels[x] = line[x] * 0x010101u | 0xFF000000;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Interleave(ReadOnlySpan<byte> red, ReadOnlySpan<byte> green, ReadOnlySpan<byte> blue, Span<byte> row)
    {
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var opaque = Vector128.Create((byte)255);
            for (; x * 4 + 64 <= row.Length; x += 16)
            {
                var (r, g, b) = (Vector128.Create(red.Slice(x, 16)), Vector128.Create(green.Slice(x, 16)), Vector128.Create(blue.Slice(x, 16)));
                var (low, high) = (Lanes.Low(r, g).AsInt16(), Lanes.High(r, g).AsInt16());
                var (lowRest, highRest) = (Lanes.Low(b, opaque).AsInt16(), Lanes.High(b, opaque).AsInt16());
                Lanes.Low(low, lowRest).AsByte().CopyTo(row[(x * 4)..]);
                Lanes.High(low, lowRest).AsByte().CopyTo(row[(x * 4 + 16)..]);
                Lanes.Low(high, highRest).AsByte().CopyTo(row[(x * 4 + 32)..]);
                Lanes.High(high, highRest).AsByte().CopyTo(row[(x * 4 + 48)..]);
            }
        }
        for (var to = x * 4; to + 3 < row.Length; x++, to += 4) (row[to], row[to + 1], row[to + 2], row[to + 3]) = (red[x], green[x], blue[x], 255);
    }

    // Colour equations of JFIF in 16-bit fixed point.
    private const int CrToRed = 91_881, CbToGreen = -22_554, CrToGreen = -46_802, CbToBlue = 116_130, Half = 1 << 15;

    [MethodImpl(Lanes.Hot)]
    private static void ToRgb(ReadOnlySpan<byte> luma, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr, Span<byte> row)
    {
        var pixels = MemoryMarshal.Cast<byte, int>(row);
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            // The same equations in 16 bits, less the whole multiples: 1.402 = 1 + 0.402, 1.772 = 2 - 0.228, 0.714 = 1 - 0.286.
            // For every possible sample the rounding comes out exactly as in the loop at the end.
            var (middle, green, half) = (Vector128.Create((short)128), Vector128.Create(CbToGreen & 0xFFFF | CrToGreen + 65_536 << 16).AsInt16(), Vector128.Create(Half));
            var opaque = Vector128.Create((byte)255);
            for (; x + 8 <= pixels.Length; x += 8)
            {
                var (y, b, r) = (Words(luma, x), Words(cb, x) - middle, Words(cr, x) - middle);
                var reds = y + r + Lanes.MultiplyHighRounded(r, 13_172);
                var blues = y + b + b + Lanes.MultiplyHighRounded(b, -7_471);
                var greens = y - r + Vector128.NarrowWithSaturation(Lanes.SumPairs(Lanes.Low(b, r), green) + half >> 16, Lanes.SumPairs(Lanes.High(b, r), green) + half >> 16);
                var redGreen = Lanes.Low(Lanes.Pack(reds, reds), Lanes.Pack(greens, greens)).AsInt16();
                var blueAlpha = Lanes.Low(Lanes.Pack(blues, blues), opaque).AsInt16();
                Lanes.Low(redGreen, blueAlpha).AsInt32().CopyTo(pixels[x..]);
                Lanes.High(redGreen, blueAlpha).AsInt32().CopyTo(pixels[(x + 4)..]);
            }
        }
        for (; x < pixels.Length; x++)
        {
            int y = luma[x], b = cb[x] - 128, r = cr[x] - 128;
            pixels[x] = Clamp(y + (r * CrToRed + Half >> 16)) | Clamp(y + (b * CbToGreen + r * CrToGreen + Half >> 16)) << 8 | Clamp(y + (b * CbToBlue + Half >> 16)) << 16 | 255 << 24;
        }

        static Vector128<short> Words(ReadOnlySpan<byte> from, int at) =>
            Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(from[at..])).AsByte()).AsInt16();
    }

    /// <summary>CMYK as Photoshop stores it, which is upside down: 255 means no ink.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Ink(ReadOnlySpan<byte> cyan, ReadOnlySpan<byte> magenta, ReadOnlySpan<byte> yellow, ReadOnlySpan<byte> black, bool ycck, bool raw, Span<byte> row)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(row);
        if (ycck) ToRgb(cyan, magenta, yellow, row); // of which the inks are the opposite
        else Interleave(cyan, magenta, yellow, row);
        for (var x = 0; x < pixels.Length && x < black.Length; x++)
        {
            var inks = ycck ? ~pixels[x] & 0xFFFFFF : pixels[x] & 0xFFFFFF;
            pixels[x] = raw ? inks | (uint)black[x] << 24 : Times(inks & 255, black[x]) | Times(inks >> 8 & 255, black[x]) << 8 | Times(inks >> 16, black[x]) << 16 | 0xFF000000;
        }

        static uint Times(uint ink, uint black) => (ink * black + 127) / 255;
    }

    private static int Clamp(int value) => Math.Clamp(value, 0, 255);

    [MethodImpl(Lanes.Hot)]
    private static void Transform(ReadOnlySpan<short> block, Component c, int used, Span<byte> into, int stride, int size)
    {
        var table = c.Table!;
        if (size == 1 || used == 0)
        {
            var flat = (byte)Clamp((block[0] * table[0] + 4 >> 3) + 128);
            for (var y = 0; y < size; y++) into.Slice(y * stride, size).Fill(flat);
        }
        else if (size == 8 && Vector128.IsHardwareAccelerated && c.Steps.Length > 0)
        {
            if ((used & 0b100_100) == 0) QuickLow(block, c.Steps, into, stride);
            else Quick(block, c.Steps, into, stride);
        }
        else if (size == 8) Full(block, table, into, stride);
        else if (size == 4) Reduced(block, table, into, stride);
        else Smallest(block, table, into, stride);
    }

    /// <summary>
    /// The 8×8 inverse DCT by Loeffler, Ligtenberg and Moschytz in 13-bit fixed point. All eight columns are computed at once; a transposition
    /// in between turns the rows into columns.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static void Full(ReadOnlySpan<short> block, int[] table, Span<byte> into, int stride)
    {
        ReadOnlySpan<int> steps = table;
        Eight rows = default;
        for (var i = 0; i < 8; i++)
        {
            var words = Vector128.Create(block.Slice(i * 8, 8));
            rows[i] = Vector256.Create(Vector128.WidenLower(words), Vector128.WidenUpper(words)) * Vector256.Create(steps.Slice(i * 8, 8));
        }
        Pass(ref rows, 11);
        Transpose(ref rows);
        Pass(ref rows, 18);
        Transpose(ref rows);
        var (zero, full, middle) = (Vector256<int>.Zero, Vector256.Create(255), Vector256.Create(128));
        for (var i = 0; i < 8; i++)
        {
            var row = Vector256.Min(Vector256.Max(rows[i] + middle, zero), full);
            var words = Vector128.Narrow(row.GetLower(), row.GetUpper()).AsUInt16();
            BinaryPrimitives.WriteUInt64LittleEndian(into[(i * stride)..], Vector128.Narrow(words, words).AsUInt64().ToScalar());
        }
    }

    /// <summary>
    /// The same transform written as plain sums of products, which is what the processor does best with 16-bit numbers. The constants are those
    /// of <see cref="Pass"/> multiplied out, so for any real photo both give the same bytes.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    private static void Quick(ReadOnlySpan<short> block, ReadOnlySpan<short> steps, Span<byte> into, int stride)
    {
        ReadOnlySpan<Vector128<short>> values = MemoryMarshal.Cast<short, Vector128<short>>(block)[..8], by = MemoryMarshal.Cast<short, Vector128<short>>(steps)[..8];
        Span<Vector128<short>> r = stackalloc Vector128<short>[8];
        for (var i = 0; i < 8; i++) r[i] = values[i] * by[i];
        QuickPass(r, 11);
        // Rows become columns: a perfect shuffle of all 64 values moves the bits of their places round by one, and there are three bits for the row.
        var (a, b, c, d, e, f, g, h) = (r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7]);
        for (var i = 0; i < 3; i++)
            (a, b, c, d, e, f, g, h) = (Lanes.Low(a, e), Lanes.High(a, e), Lanes.Low(b, f), Lanes.High(b, f), Lanes.Low(c, g), Lanes.High(c, g), Lanes.Low(d, h), Lanes.High(d, h));
        (r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7]) = (a, b, c, d, e, f, g, h);
        QuickPass(r, 18);
        Store(r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7], into, stride);
    }

    /// <summary>The same for a block whose lower and right half are empty, as in most blocks of a photo.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void QuickLow(ReadOnlySpan<short> block, ReadOnlySpan<short> steps, Span<byte> into, int stride)
    {
        ReadOnlySpan<Vector128<short>> values = MemoryMarshal.Cast<short, Vector128<short>>(block)[..8], by = MemoryMarshal.Cast<short, Vector128<short>>(steps)[..8];
        var (a, b, c, d) = (values[0] * by[0], values[1] * by[1], values[2] * by[2], values[3] * by[3]);
        QuickHalfLow(Lanes.Low(a, c), Lanes.Low(b, d), 11, out var r0, out var r1, out var r2, out var r3, out var r4, out var r5, out var r6, out var r7);
        // Four columns of eight become four rows, as in the whole block.
        (a, b, c, d) = (Lanes.Cut(r0, r1), Lanes.Cut(r2, r3), Lanes.Cut(r4, r5), Lanes.Cut(r6, r7));
        for (var i = 0; i < 3; i++) (a, b, c, d) = (Lanes.Low(a, c), Lanes.High(a, c), Lanes.Low(b, d), Lanes.High(b, d));
        QuickHalfLow(Lanes.Low(a, c), Lanes.Low(b, d), 18, out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7);
        QuickHalfLow(Lanes.High(a, c), Lanes.High(b, d), 18, out var s0, out var s1, out var s2, out var s3, out var s4, out var s5, out var s6, out var s7);
        Store(Lanes.Cut(r0, s0), Lanes.Cut(r1, s1), Lanes.Cut(r2, s2), Lanes.Cut(r3, s3), Lanes.Cut(r4, s4), Lanes.Cut(r5, s5), Lanes.Cut(r6, s6), Lanes.Cut(r7, s7), into, stride);
    }

    /// <summary>Eight columns as bytes, turned into rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<short> c0, Vector128<short> c1, Vector128<short> c2, Vector128<short> c3, Vector128<short> c4, Vector128<short> c5, Vector128<short> c6, Vector128<short> c7, Span<byte> into, int stride)
    {
        var middle = Vector128.Create((short)128);
        var (a, b) = (Lanes.Pack(Vector128.AddSaturate(c0, middle), Vector128.AddSaturate(c1, middle)), Lanes.Pack(Vector128.AddSaturate(c2, middle), Vector128.AddSaturate(c3, middle)));
        var (c, d) = (Lanes.Pack(Vector128.AddSaturate(c4, middle), Vector128.AddSaturate(c5, middle)), Lanes.Pack(Vector128.AddSaturate(c6, middle), Vector128.AddSaturate(c7, middle)));
        for (var i = 0; i < 3; i++) (a, b, c, d) = (Lanes.Low(a, c), Lanes.High(a, c), Lanes.Low(b, d), Lanes.High(b, d));
        Two(a, into, stride);
        Two(b, into[(2 * stride)..], stride);
        Two(c, into[(4 * stride)..], stride);
        Two(d, into[(6 * stride)..], stride);

        static void Two(Vector128<byte> rows, Span<byte> into, int stride)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(into, rows.AsUInt64().ToScalar());
            BinaryPrimitives.WriteUInt64LittleEndian(into[stride..], rows.AsUInt64().GetElement(1));
        }
    }

    [MethodImpl(Lanes.Hot)]
    private static void QuickPass(Span<Vector128<short>> r, int shift)
    {
        r = r[..8];
        QuickHalf(Lanes.Low(r[0], r[4]), Lanes.Low(r[2], r[6]), Lanes.Low(r[1], r[3]), Lanes.Low(r[5], r[7]), shift, out var r0, out var r1, out var r2, out var r3, out var r4, out var r5, out var r6, out var r7);
        QuickHalf(Lanes.High(r[0], r[4]), Lanes.High(r[2], r[6]), Lanes.High(r[1], r[3]), Lanes.High(r[5], r[7]), shift, out var s0, out var s1, out var s2, out var s3, out var s4, out var s5, out var s6, out var s7);
        (r[0], r[1], r[2], r[3]) = (Lanes.Cut(r0, s0), Lanes.Cut(r1, s1), Lanes.Cut(r2, s2), Lanes.Cut(r3, s3));
        (r[4], r[5], r[6], r[7]) = (Lanes.Cut(r4, s4), Lanes.Cut(r5, s5), Lanes.Cut(r6, s6), Lanes.Cut(r7, s7));
    }

    /// <summary>Four columns. The arguments are pairs of rows, value by value: 0 and 4, 2 and 6, 1 and 3, 5 and 7.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QuickHalf(Vector128<short> outer, Vector128<short> inner, Vector128<short> a, Vector128<short> b, int shift,
        out Vector128<int> r0, out Vector128<int> r1, out Vector128<int> r2, out Vector128<int> r3, out Vector128<int> r4, out Vector128<int> r5, out Vector128<int> r6, out Vector128<int> r7)
    {
        var round = Vector128.Create(1 << shift - 1);
        var (sum, difference) = (Sum(outer, 8192, 8192) + round, Sum(outer, 8192, -8192) + round);
        var (wide, narrow) = (Sum(inner, 10703, 4433), Sum(inner, 4433, -10704));
        Ends(sum + wide, Sum(a, 11363, 9633) + Sum(b, 6437, 2260), shift, out r0, out r7);
        Ends(difference + narrow, Sum(a, 9633, -2259) + Sum(b, -11362, -6436), shift, out r1, out r6);
        Ends(difference - narrow, Sum(a, 6437, -11362) + Sum(b, 2261, 9633), shift, out r2, out r5);
        Ends(sum - wide, Sum(a, 2260, -6436) + Sum(b, 9633, -11363), shift, out r3, out r4);
    }

    /// <summary>The same when rows 4 to 7 are empty. The arguments are rows 0 and 2, and 1 and 3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QuickHalfLow(Vector128<short> even, Vector128<short> odd, int shift,
        out Vector128<int> r0, out Vector128<int> r1, out Vector128<int> r2, out Vector128<int> r3, out Vector128<int> r4, out Vector128<int> r5, out Vector128<int> r6, out Vector128<int> r7)
    {
        var first = Sum(even, 8192, 0) + Vector128.Create(1 << shift - 1);
        var (wide, narrow) = (Sum(even, 0, 10703), Sum(even, 0, 4433));
        Ends(first + wide, Sum(odd, 11363, 9633), shift, out r0, out r7);
        Ends(first + narrow, Sum(odd, 9633, -2259), shift, out r1, out r6);
        Ends(first - narrow, Sum(odd, 6437, -11362), shift, out r2, out r5);
        Ends(first - wide, Sum(odd, 2260, -6436), shift, out r3, out r4);
    }

    /// <summary>Two rows as far from the top as from the bottom.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Ends(Vector128<int> even, Vector128<int> odd, int shift, out Vector128<int> upper, out Vector128<int> lower) => (upper, lower) = (even + odd >> shift, even - odd >> shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Sum(Vector128<short> pairs, short first, short second) => Lanes.SumPairs(pairs, Vector128.Create((ushort)first | second << 16).AsInt16());

    [InlineArray(8)]
    private struct Eight
    {
        private Vector256<int> _first;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Pass(ref Eight r, int shift)
    {
        var round = Vector256.Create(1 << shift - 1);
        var z1 = (r[2] + r[6]) * 4433;
        var (even2, even3) = (z1 - r[6] * 15137, z1 + r[2] * 6270);
        var (even0, even1) = ((r[0] + r[4] << 13) + round, (r[0] - r[4] << 13) + round);
        var (a0, a3, a1, a2) = (even0 + even3, even0 - even3, even1 + even2, even1 - even2);

        var (t0, t1, t2, t3) = (r[7], r[5], r[3], r[1]);
        var (y1, y2, y3, y4) = ((t0 + t3) * -7373, (t1 + t2) * -20995, t0 + t2, t1 + t3);
        var y5 = (y3 + y4) * 9633;
        (y3, y4) = (y3 * -16069 + y5, y4 * -3196 + y5);
        t0 = t0 * 2446 + y1 + y3;
        t1 = t1 * 16819 + y2 + y4;
        t2 = t2 * 25172 + y2 + y3;
        t3 = t3 * 12299 + y1 + y4;

        (r[0], r[7]) = (a0 + t3 >> shift, a0 - t3 >> shift);
        (r[1], r[6]) = (a1 + t2 >> shift, a1 - t2 >> shift);
        (r[2], r[5]) = (a2 + t1 >> shift, a2 - t1 >> shift);
        (r[3], r[4]) = (a3 + t0 >> shift, a3 - t0 >> shift);
    }

    [MethodImpl(Lanes.Hot)]
    private static void Transpose(ref Eight r)
    {
        if (Avx2.IsSupported)
        {
            var (a0, a1, a2, a3) = (Avx2.UnpackLow(r[0], r[1]), Avx2.UnpackHigh(r[0], r[1]), Avx2.UnpackLow(r[2], r[3]), Avx2.UnpackHigh(r[2], r[3]));
            var (a4, a5, a6, a7) = (Avx2.UnpackLow(r[4], r[5]), Avx2.UnpackHigh(r[4], r[5]), Avx2.UnpackLow(r[6], r[7]), Avx2.UnpackHigh(r[6], r[7]));
            var (b0, b1) = (Avx2.UnpackLow(a0.AsInt64(), a2.AsInt64()), Avx2.UnpackHigh(a0.AsInt64(), a2.AsInt64()));
            var (b2, b3) = (Avx2.UnpackLow(a1.AsInt64(), a3.AsInt64()), Avx2.UnpackHigh(a1.AsInt64(), a3.AsInt64()));
            var (b4, b5) = (Avx2.UnpackLow(a4.AsInt64(), a6.AsInt64()), Avx2.UnpackHigh(a4.AsInt64(), a6.AsInt64()));
            var (b6, b7) = (Avx2.UnpackLow(a5.AsInt64(), a7.AsInt64()), Avx2.UnpackHigh(a5.AsInt64(), a7.AsInt64()));
            (r[0], r[4]) = (Avx2.Permute2x128(b0, b4, 0x20).AsInt32(), Avx2.Permute2x128(b0, b4, 0x31).AsInt32());
            (r[1], r[5]) = (Avx2.Permute2x128(b1, b5, 0x20).AsInt32(), Avx2.Permute2x128(b1, b5, 0x31).AsInt32());
            (r[2], r[6]) = (Avx2.Permute2x128(b2, b6, 0x20).AsInt32(), Avx2.Permute2x128(b2, b6, 0x31).AsInt32());
            (r[3], r[7]) = (Avx2.Permute2x128(b3, b7, 0x20).AsInt32(), Avx2.Permute2x128(b3, b7, 0x31).AsInt32());
            return;
        }
        Span<int> from = stackalloc int[64], to = stackalloc int[64];
        for (var i = 0; i < 8; i++) r[i].CopyTo(from[(i * 8)..]);
        for (var i = 0; i < 64; i++) to[(i & 7) << 3 | i >> 3] = from[i];
        for (var i = 0; i < 8; i++) r[i] = Vector256.Create((ReadOnlySpan<int>)to.Slice(i * 8, 8));
    }

    /// <summary>The low frequencies alone, turned into a 2×2 or 4×4 block: the same picture at a fraction of the size.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Reduced(ReadOnlySpan<short> block, ReadOnlySpan<int> steps, Span<byte> into, int stride)
    {
        ReadOnlySpan<Vector128<float>> waves = Waves4;
        var (r0, r1, r2, r3) = (Row(block, steps, 0), Row(block, steps, 1), Row(block, steps, 2), Row(block, steps, 3));
        for (var y = 0; y < 4; y++)
        {
            var half = r0 * waves[0][y] + r1 * waves[1][y] + r2 * waves[2][y] + r3 * waves[3][y];
            BinaryPrimitives.WriteUInt32LittleEndian(into[(y * stride)..], Bytes(waves[0] * half[0] + waves[1] * half[1] + waves[2] * half[2] + waves[3] * half[3]));
        }

        static Vector128<float> Row(ReadOnlySpan<short> block, ReadOnlySpan<int> steps, int v) =>
            Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.Create(block.Slice(v * 8, 8))) * Vector128.Create(steps.Slice(v * 8, 4)));
    }

    /// <summary>The same for 2×2, with all four pixels in one vector.</summary>
    [MethodImpl(Lanes.Hot)]
    private static void Smallest(ReadOnlySpan<short> block, ReadOnlySpan<int> steps, Span<byte> into, int stride)
    {
        var (flat, wave) = (Waves2[0], Waves2[1]);
        var (flatDown, waveDown) = (Vector128.Shuffle(flat, Vector128.Create(0, 0, 1, 1)), Vector128.Shuffle(wave, Vector128.Create(0, 0, 1, 1)));
        var left = flatDown * (block[0] * steps[0]) + waveDown * (block[8] * steps[8]);
        var right = flatDown * (block[1] * steps[1]) + waveDown * (block[9] * steps[9]);
        var four = Bytes(Vector128.Shuffle(flat, Vector128.Create(0, 1, 0, 1)) * left + Vector128.Shuffle(wave, Vector128.Create(0, 1, 0, 1)) * right);
        BinaryPrimitives.WriteUInt16LittleEndian(into, (ushort)four);
        BinaryPrimitives.WriteUInt16LittleEndian(into[stride..], (ushort)(four >> 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Bytes(Vector128<float> samples)
    {
        var whole = Vector128.ConvertToInt32(Vector128.Min(Vector128.Max(samples + Vector128.Create(128.5f), Vector128<float>.Zero), Vector128.Create(255f)));
        var words = Vector128.Narrow(whole, whole).AsUInt16();
        return Vector128.Narrow(words, words).AsUInt32().ToScalar();
    }

    // For every frequency its value at each place.
    private static readonly Vector128<float>[] Waves2 = BuildWaves(2), Waves4 = BuildWaves(4);

    private static Vector128<float>[] BuildWaves(int size)
    {
        var waves = new Vector128<float>[size];
        for (var u = 0; u < size; u++)
            for (var x = 0; x < size; x++)
                waves[u] = waves[u].WithElement(x, (float)((u == 0 ? Math.Sqrt(0.5) : 1) * Math.Cos((2 * x + 1) * u * Math.PI / (2 * size)) / 2));
        return waves;
    }

    private static readonly byte[][] PlacesOf = [BuildPlaces(1), BuildPlaces(2), BuildPlaces(4), ZigZag.ToArray()];

    private static byte[] BuildPlaces(int size)
    {
        var places = new byte[64];
        for (var k = 0; k < 64; k++) places[k] = (byte)((ZigZag[k] & 7) < size && ZigZag[k] >> 3 < size ? (ZigZag[k] >> 3) * size + (ZigZag[k] & 7) : size * size);
        return places;
    }

    /// <summary>The components that take turns, the frequencies, and the bits of them that came before and are still to come.</summary>
    private readonly record struct Scan(Component[] Components, int First, int Last, int Before, int Shift);

    private sealed class Component
    {
        public int Id, H, V, Quantisation, Size, BlocksWide, BlocksHigh, Stride, Rows, Previous;
        public int FirstX, LastX, FirstY, LastY; // the blocks whose pixels are wanted
        public Huffman? Dc, Ac;
        public int[]? Table;
        public short[] Steps = [];
        public short[] Coefficients = []; // of a progressive file, as many as are stored for each block

        /// <summary>A smaller picture needs only the lowest frequencies. All others, on which no later bit of the file depends, share one more place.</summary>
        public int Stored => Size == 8 ? 64 : Size * Size + 1;

        /// <summary>Where a coefficient is stored, in the order of the zigzag.</summary>
        public byte[] Places => PlacesOf[BitOperations.Log2((uint)Size)];
        public ulong[] Filled = []; // for every block of a progressive file, which frequencies above the average have arrived, in the order of the zigzag
        public byte[] Samples = []; // either all of them or two rows of MCUs, the odd one below the even one, whichever comes first in the photo
        public int Above;           // how many rows of blocks are missing above those that are being made
        private int _lines;

        public void Keep(int rows) => (Samples, _lines) = (new byte[Stride * Size * rows * Size], rows * Size);

        /// <summary>Where the pixels of a block go.</summary>
        public Span<byte> Place(int x, int y) => Samples.AsSpan(((y - Above) * Stride * Size + x) * Size);

        /// <summary>One line of samples.</summary>
        public ReadOnlySpan<byte> Line(int y) => Samples.AsSpan(y % _lines * Stride * Size, Stride * Size);

        /// <summary>For every coefficient, how many low bits have not arrived yet; -1 when nothing has.</summary>
        public readonly sbyte[] Missing = new sbyte[64];

        public Component()
        {
            for (var k = 0; k < 64; k++) Missing[k] = -1;
        }
    }

    private sealed class Huffman
    {
        public const int FastBits = 9;
        public const int ShortcutBits = 10, LeapBits = 12;
        public readonly ushort[] Fast = new ushort[1 << FastBits]; // length and symbol of every short code

        /// <summary>Stands in the place of the zeros when nothing follows in the block.</summary>
        public const int Nothing = 64 << 8;

        /// <summary>All about a coefficient that its code tells, in four bytes: bits of code and value together, zeros before it, bits of the code, bits of the value. Zero for long codes.</summary>
        public readonly int[] Shortcut = new int[1 << ShortcutBits];
        private readonly int[] _limit = new int[18], _offset = new int[17];
        private byte[] _symbols = [];
        private int[]? _leaps;

        /// <summary>Marks a leap to the end of the block, which counts as one place more.</summary>
        public const int Ends = 1 << 16;

        /// <summary>
        /// For coefficients nobody needs: as many of them at once as have their codes in the next bits. Bits of codes and values together, places, <see cref="Ends"/>,
        /// and in the highest byte whether there is any coefficient. Zero for long codes.
        /// </summary>
        public int[] Leaps => _leaps ??= BuildLeaps();

        private int[] BuildLeaps()
        {
            var leaps = new int[1 << LeapBits];
            for (var i = 0; i < leaps.Length; i++)
            {
                var (bits, places, marks) = (0, 0, 0);
                while (bits < LeapBits && Shortcut[(i << bits & leaps.Length - 1) >> LeapBits - ShortcutBits] is not 0 and var entry && bits + (entry >> 16 & 255) <= LeapBits)
                {
                    bits += entry & 255;
                    if ((entry & 0xFF00) == Nothing) { (places, marks) = (places + 1, marks | Ends); break; }
                    (places, marks) = (places + (entry >> 8 & 255) + 1, 1 << 24 | marks);
                }
                leaps[i] = marks | places << 8 | bits;
            }
            return leaps;
        }

        public static Huffman? Build(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> symbols)
        {
            var table = new Huffman { _symbols = symbols.ToArray() };
            int code = 0, at = 0;
            for (var length = 1; length <= 16; length++)
            {
                table._offset[length] = at - code;
                for (var i = 0; i < counts[length - 1]; i++, code++, at++)
                {
                    if (code >= 1 << length) return null; // more codes than fit
                    if (length <= FastBits) table.Fast.AsSpan(code << FastBits - length, 1 << FastBits - length).Fill((ushort)(length << 8 | symbols[at]));
                    var (zeros, size) = (symbols[at] >> 4, symbols[at] & 15);
                    if (length <= ShortcutBits && (size > 0 || zeros == 0))
                        table.Shortcut.AsSpan(code << ShortcutBits - length, 1 << ShortcutBits - length).Fill(size << 24 | length << 16 | (size == 0 ? Nothing : zeros << 8) | length + size);
                }
                table._limit[length] = code << 16 - length;
                code <<= 1;
            }
            return table;
        }

        /// <summary>Codes longer than the fast table. Returns the length and the symbol, or -1.</summary>
        [MethodImpl(Lanes.Hot)]
        public int Slow(int next16)
        {
            for (var length = FastBits + 1; length <= 16; length++)
                if (next16 < _limit[length])
                {
                    var at = (next16 >> 16 - length) + _offset[length];
                    return (uint)at < (uint)_symbols.Length ? length << 8 | _symbols[at] : -1;
                }
            return -1;
        }
    }

    /// <summary>Bits of one scan. Past the end or a marker it supplies zeros and remembers that they were not real.</summary>
    private ref struct Bits(ReadOnlySpan<byte> data, int at)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private ulong _bits;
        private int _count, _made;

        /// <summary>Goes on where another one has stopped.</summary>
        public Bits(ReadOnlySpan<byte> data, (ulong Bits, int Count, int Made, int At) state) : this(data, state.At) => (_bits, _count, _made) = (state.Bits, state.Count, state.Made);

        public readonly (ulong, int, int, int) State => (_bits, _count, _made, Position);

        public int Position { get; private set; } = at;

        /// <summary>Whether whole bytes are left before the next marker. Single bits fill up the last one.</summary>
        public readonly bool Left => _count - _made >= 8 || Position < _data.Length && (_data[Position] != 0xFF || Position + 1 < _data.Length && _data[Position + 1] == 0);

        /// <summary>True once a bit that was not in the file has been used.</summary>
        public readonly bool Exhausted => _count < _made;

        [MethodImpl(Lanes.Hot)]
        private void Fill()
        {
            if (More(ref _bits, ref _count)) return;
            var at = Position;
            while (_count <= 56)
            {
                var value = 0;
                if (_made == 0 && at < _data.Length && (_data[at] != 0xFF || (at + 1 < _data.Length && _data[at + 1] == 0)))
                {
                    value = _data[at];
                    at += value == 0xFF ? 2 : 1;
                }
                else _made += 8;
                _bits |= (ulong)value << 56 - _count;
                _count += 8;
            }
            Position = at;
        }

        /// <summary>Fills up at once if none of the next eight bytes is 0xFF, which stands for something else than itself.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool More(ref ulong bits, ref int count)
        {
            var at = Position;
            if (at > _data.Length - 8 || _made != 0) return false;
            var next = BinaryPrimitives.ReadUInt64BigEndian(_data[at..]);
            if (((~next - 0x0101010101010101) & next & 0x8080808080808080) != 0) return false;
            // Bits that do not count yet are put in again next time, with the same values.
            bits |= next >> count;
            Position = at + (64 - count >> 3);
            count += 64 - count & ~7;
            return true;
        }

        /// <summary>
        /// One block of a sequential file. Returns the places of all coefficients but the first, joined by "or", or -1 for data that makes no sense.
        /// Those after <paramref name="last"/> are not needed, which only has to be told apart from a block without any.
        /// </summary>
        public int Block(Component c, scoped Span<short> block, int last)
        {
            if (_count < 32) Fill();
            int size, average = c.Dc!.Shortcut[(int)(_bits >> 64 - Huffman.ShortcutBits)];
            if (average != 0 && (average & 0xFF00) == 0) // an average has no zeros before it
            {
                c.Previous += Value(_bits, average);
                _bits <<= average & 255;
                _count -= average & 255;
            }
            else
            {
                size = Symbol(c.Dc!);
                if (size is < 0 or > 15) return -1;
                c.Previous += Signed(size);
            }
            block[0] = (short)c.Previous;
            var table = c.Ac!;
            ReadOnlySpan<int> shortcut = table.Shortcut, leaps = last < 63 ? table.Leaps : default;
            var (bits, count, used) = (_bits, _count, 0); // kept in registers; the fields are brought up to date before any call
            for (var k = 1; k < 64; k++)
            {
                if (count < Huffman.LeapBits + 15 && !More(ref bits, ref count))
                {
                    (_bits, _count) = (bits, count);
                    Fill();
                    (bits, count) = (_bits, _count);
                }
                if (k > last && leaps[(int)(bits >> 64 - Huffman.LeapBits)] is not 0 and var leap && k + (leap >> 8 & 255) <= 64)
                {
                    bits <<= leap & 255;
                    count -= leap & 255;
                    used |= leap >> 24;
                    k += (leap >> 8 & 255) - 1;
                    if ((leap & Huffman.Ends) == 0) continue;
                    break;
                }
                var entry = shortcut[(int)(bits >> 64 - Huffman.ShortcutBits)];
                if (entry != 0)
                {
                    var before = bits;
                    bits <<= entry & 255;
                    count -= entry & 255;
                    k += entry >> 8 & 255;
                    if (k > 63)
                    {
                        (_bits, _count) = (bits, count);
                        return (entry & 0xFF00) == Huffman.Nothing ? used : -1;
                    }
                    var place = ZigZag[k];
                    block[place] = (short)Value(before, entry);
                    used |= place;
                    continue;
                }
                (_bits, _count) = (bits, count);
                var symbol = Symbol(table);
                if (symbol < 0) return -1;
                size = symbol & 15;
                if (size == 0)
                {
                    if (symbol != 0xF0) return used;
                    k += 15;
                }
                else
                {
                    k += symbol >> 4;
                    if (k > 63) return -1;
                    block[ZigZag[k]] = (short)Signed(size);
                    used |= ZigZag[k];
                }
                (bits, count) = (_bits, _count);
            }
            (_bits, _count) = (bits, count);
            return used;
        }

        /// <summary>The value behind a code, given the bits from the beginning of the code.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Value(ulong bits, int entry)
        {
            var size = entry >> 24;
            bits <<= entry >> 16; // of which the processor takes the lowest six bits, the length of the code
            // A value that begins with a zero is negative. Which one it is cannot be guessed, so there is no jump here.
            return (int)(bits >> 64 - size) + (int)(~(long)bits >> 63 & (-1L << size) + 1);
        }

        /// <summary>The first look at some frequencies of one block of a progressive file.</summary>
        [MethodImpl(Lanes.Hot)]
        public bool Band(Huffman table, scoped Span<short> block, ReadOnlySpan<byte> places, ref ulong filled, int first, int last, int shift, ref int endOfBand)
        {
            ReadOnlySpan<int> shortcut = table.Shortcut;
            var (bits, count) = (_bits, _count);
            for (var k = first; k <= last; k++)
            {
                if (count < 32)
                {
                    (_bits, _count) = (bits, count);
                    Fill();
                    (bits, count) = (_bits, _count);
                }
                var entry = shortcut[(int)(bits >> 64 - Huffman.ShortcutBits)];
                if (entry != 0)
                {
                    var before = bits;
                    bits <<= entry & 255;
                    count -= entry & 255;
                    k += entry >> 8 & 255;
                    if (k > last)
                    {
                        (_bits, _count) = (bits, count);
                        return (entry & 0xFF00) == Huffman.Nothing;
                    }
                    block[places[k]] = (short)(Value(before, entry) << shift);
                    filled |= 1ul << k;
                    continue;
                }
                (_bits, _count) = (bits, count);
                var symbol = Symbol(table);
                if (symbol < 0) return false;
                var (run, size) = (symbol >> 4, symbol & 15);
                if (size == 0)
                {
                    if (run < 15)
                    {
                        endOfBand = (1 << run) - 1 + Take(run);
                        return true;
                    }
                    k += 15;
                }
                else
                {
                    k += run;
                    if (k > last) return false;
                    block[places[k]] = (short)(Signed(size) << shift);
                    filled |= 1ul << k;
                }
                (bits, count) = (_bits, _count);
            }
            (_bits, _count) = (bits, count);
            return true;
        }

        /// <summary>One more bit for some frequencies of one block: new coefficients, and in between a correction for each one already there.</summary>
        [MethodImpl(Lanes.Hot)]
        public bool Refine(Huffman table, scoped Span<short> block, ReadOnlySpan<byte> places, ref ulong filled, int first, int last, int shift, ref int endOfBand)
        {
            for (var k = first; k <= last; k++)
            {
                var symbol = Symbol(table);
                if (symbol < 0) return false;
                var (run, size) = (symbol >> 4, symbol & 15);
                var added = 0;
                if (size > 1) return false; // what is new here is worth one bit
                if (size > 0) added = Take(1) != 0 ? 1 << shift : -1 << shift;
                else if (run < 15)
                {
                    endOfBand = (1 << run) - 1 + Take(run);
                    Refine(block, places, filled, k, last, shift);
                    return true;
                }
                k = Refine(block, places, filled, k, last, shift, run);
                if (added == 0) continue;
                if (k > last) return false;
                block[places[k]] = (short)added;
                filled |= 1ul << k;
            }
            return true;
        }

        /// <summary>Corrects coefficients until <paramref name="zeros"/> empty places have been passed. Returns the next empty place.</summary>
        [MethodImpl(Lanes.Hot)]
        public int Refine(scoped Span<short> block, ReadOnlySpan<byte> places, ulong filled, int k, int last, int shift, int zeros = 64)
        {
            var (bits, count, step) = (_bits, _count, 1 << shift);
            for (var rest = filled & ulong.MaxValue << k & ulong.MaxValue >> 63 - last; rest != 0; rest &= rest - 1)
            {
                var next = BitOperations.TrailingZeroCount(rest);
                if (next - k > zeros) break;
                zeros -= next - k;
                k = next + 1;
                if (count == 0)
                {
                    (_bits, _count) = (bits, count);
                    Fill();
                    (bits, count) = (_bits, _count);
                }
                ref var value = ref block[places[next]];
                if ((long)bits < 0 && (value & step) == 0) value += (short)(value > 0 ? step : -step);
                bits <<= 1;
                count--;
            }
            (_bits, _count) = (bits, count);
            return Math.Min(k + zeros, last + 1);
        }

        /// <summary>Leaves at least 16 bits for the value that follows the symbol.</summary>
        [MethodImpl(Lanes.Hot)]
        public int Symbol(Huffman table)
        {
            if (_count < 32) Fill();
            int entry = table.Fast[(int)(_bits >> 64 - Huffman.FastBits)];
            if (entry == 0 && (entry = table.Slow((int)(_bits >> 48))) < 0) return -1;
            _bits <<= entry >> 8;
            _count -= entry >> 8;
            return entry & 255;
        }

        [MethodImpl(Lanes.Hot)]
        public int Take(int count)
        {
            if (count == 0) return 0;
            if (_count < count) Fill();
            var value = (int)(_bits >> 64 - count);
            _bits <<= count;
            _count -= count;
            return value;
        }

        [MethodImpl(Lanes.Hot)]
        public int Signed(int size)
        {
            if (size == 0) return 0;
            var value = Take(size);
            return value < 1 << size - 1 ? value - (1 << size) + 1 : value;
        }

        public bool Restart()
        {
            if (Exhausted) return false;
            (_bits, _count, _made) = (0, 0, 0);
            var at = Position;
            if (!NextMarker(_data, ref at, out var marker) || marker is < 0xD0 or > 0xD7) return false;
            Position = at;
            return true;
        }
    }
}
