using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kadr.Codecs;

/// <summary>One way to pack the strips and tiles of a TIFF. The same object unpacks all of them, one after another and each row by row, so none is in memory whole.</summary>
internal abstract class TiffPacking
{
    /// <summary>Begins a strip or tile. False when it is damaged.</summary>
    public virtual bool Start(ReadOnlySpan<byte> data) => true;

    /// <summary>The next row, with every byte of it written. False when it is not there.</summary>
    public abstract bool Next(ReadOnlySpan<byte> data, Span<byte> row);

    /// <summary>Whether what is left is in order, as far as that can be told. To be asked after the last row that is needed.</summary>
    public virtual bool End(ReadOnlySpan<byte> data) => true;
}

/// <summary>Rows as they are.</summary>
internal sealed class TiffPlain : TiffPacking
{
    private int _at;

    public override bool Start(ReadOnlySpan<byte> data)
    {
        _at = 0;
        return true;
    }

    public override bool Next(ReadOnlySpan<byte> data, Span<byte> row)
    {
        if (data.Length - _at < row.Length) return false;
        data.Slice(_at, row.Length).CopyTo(row);
        _at += row.Length;
        return true;
    }
}

/// <summary>PackBits: a number, then as many bytes, or one byte to repeat.</summary>
internal sealed class TiffRuns : TiffPacking
{
    private int _at, _left;
    private bool _repeat;

    public override bool Start(ReadOnlySpan<byte> data)
    {
        (_at, _left) = (0, 0);
        return true;
    }

    [MethodImpl(Lanes.Hot)]
    public override bool Next(ReadOnlySpan<byte> data, Span<byte> row)
    {
        while (!row.IsEmpty)
        {
            if (_left == 0)
            {
                if (_at >= data.Length) return false;
                int count = (sbyte)data[_at++];
                if (count == -128) continue; // means nothing
                (_left, _repeat) = (Math.Abs(count) + 1, count < 0);
            }
            var some = Math.Min(_left, row.Length);
            if (data.Length - _at < (_repeat ? 1 : some)) return false;
            if (_repeat) row[..some].Fill(data[_at]);
            else data.Slice(_at, some).CopyTo(row);
            _left -= some;
            _at += _repeat ? _left == 0 ? 1 : 0 : some;
            row = row[some..];
        }
        return true;
    }
}

/// <summary>LZW as in TIFF 6.0: the highest bit comes first, and codes grow by a bit one code earlier than they have to.</summary>
internal sealed class TiffLzw : TiffPacking
{
    private const int Reset = 256, Stop = 257, Most = 4096;

    // Every code is an earlier one and a byte behind it.
    private readonly ushort[] _before = new ushort[Most], _length = new ushort[Most];
    private readonly byte[] _last = new byte[Most], _first = new byte[Most], _text = new byte[Most];
    private int _at, _bits, _count, _next, _size, _previous, _left; // of the text that did not fit into the last row this much is left, at its end

    public TiffLzw()
    {
        for (var i = 0; i < Reset; i++) (_length[i], _last[i], _first[i]) = (1, (byte)i, (byte)i);
    }

    /// <summary>The first programs wrote the bits the other way round. Every strip begins with a reset, which is seen in both.</summary>
    public static bool IsOld(ReadOnlySpan<byte> data) => data.Length > 1 && data[0] == 0 && (data[1] & 1) != 0;

    public override bool Start(ReadOnlySpan<byte> data)
    {
        (_at, _bits, _count, _left) = (0, 0, 0, 0);
        (_next, _size, _previous) = (Stop + 1, 9, -1);
        return true;
    }

    [MethodImpl(Lanes.Hot)]
    public override bool Next(ReadOnlySpan<byte> data, Span<byte> row)
    {
        var done = Math.Min(_left, row.Length);
        _text.AsSpan(Most - _left, done).CopyTo(row);
        _left -= done;
        var (before, last, at, bits, count, next, size, previous) = (_before, _last, _at, _bits, _count, _next, _size, _previous);
        while (done < row.Length)
        {
            while (count < size)
            {
                if (at >= data.Length) return false;
                bits = bits << 8 | data[at++];
                count += 8;
            }
            count -= size;
            var code = bits >> count & (1 << size) - 1;
            if (code == Reset)
            {
                (next, size, previous) = (Stop + 1, 9, -1);
                continue;
            }
            if (code == Stop || code > next || code == next && previous < 0) return false;
            if (previous >= 0 && next < Most)
            {
                (before[next], _first[next], _length[next]) = ((ushort)previous, _first[previous], (ushort)(_length[previous] + 1));
                last[next] = _first[code]; // of a code that is only now being made, too: it begins as the one before
                if (++next == (1 << size) - 1 && size < 12) size++;
            }
            else if (code == next) return false; // the table is full
            previous = code;
            // The text is found from its end.
            int length = _length[code], room = row.Length - done;
            var to = length <= room ? row.Slice(done, length) : _text.AsSpan(Most - length);
            for (var i = to.Length - 1; i >= 0; i--) (to[i], code) = (last[code], before[code]);
            if (length > room)
            {
                to[..room].CopyTo(row[done..]);
                _left = length - room;
            }
            done += Math.Min(length, room);
        }
        (_at, _bits, _count, _next, _size, _previous) = (at, bits, count, next, size, previous);
        return true;
    }
}

/// <summary>Deflate with the frame of zlib.</summary>
internal sealed class TiffDeflate : TiffPacking, IDisposable
{
    private byte[] _data = [];
    private ZLibStream? _stream;

    public override bool Start(ReadOnlySpan<byte> data)
    {
        if (_data.Length < data.Length) _data = GC.AllocateUninitializedArray<byte>(data.Length);
        data.CopyTo(_data);
        _stream?.Dispose();
        _stream = new(new MemoryStream(_data, 0, data.Length), CompressionMode.Decompress);
        return true;
    }

    public override bool Next(ReadOnlySpan<byte> data, Span<byte> row) => Read(row) == row.Length;

    /// <summary>The checksum is compared at the end of the data, which comes right after the last row, unless the lowest rows of a tile are not needed.</summary>
    public override bool End(ReadOnlySpan<byte> data)
    {
        Span<byte> rest = stackalloc byte[64];
        return Read(rest) >= 0;
    }

    private int Read(Span<byte> into)
    {
        try
        {
            return _stream!.ReadAtLeast(into, into.Length, throwOnEndOfStream: false);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return -1;
        }
    }

    public void Dispose() => _stream?.Dispose();
}

/// <summary>A JPEG in every strip or tile. Its tables may be kept once for all of them, and the page says what the colours mean.</summary>
internal sealed class TiffJpeg(TiffPage page, ReadOnlySpan<byte> tables, long maxPixels, CancellationToken ct) : TiffPacking
{
    private readonly Jpeg? _tables = tables.IsEmpty ? null : Jpeg.Tables(tables);
    private readonly byte[] _pixels = GC.AllocateUninitializedArray<byte>(page.PieceWidth * 4);

    // A progressive JPEG is in memory whole, so the limit of the caller holds for each of them as well. Tiles of 512 × 512 are common and always small enough.
    private readonly long _most = Math.Min((long)page.PieceWidth * page.PieceHeight, Math.Max(maxPixels, 512 * 512));
    private Jpeg? _jpeg;
    private int _given;

    public override bool Start(ReadOnlySpan<byte> data)
    {
        _jpeg = Jpeg.Open(data, 1, _most, ct, true, null, _tables, page.Meaning == TiffPage.Luma);
        _given = 0;
        return _jpeg is not null && _jpeg.Width == page.PieceWidth && _jpeg.Channels == (page.Apart ? 1 : page.Samples);
    }

    /// <summary>Whether the JPEG gives the very pixels of the page, so that <see cref="Paint"/> can take the place of <see cref="Next"/>.</summary>
    public bool Paints { get; } = !page.Apart && (page.Channels, page.Samples) is (3, 3) || page is { Samples: 1, Meaning: TiffPage.Black };

    /// <summary>The next row, or its beginning, as pixels.</summary>
    [MethodImpl(Lanes.Hot)]
    public bool Paint(ReadOnlySpan<byte> data, Span<uint> to)
    {
        if (_given++ == _jpeg!.Height) return false;
        var row = MemoryMarshal.AsBytes(to);
        if (row.Length == _pixels.Length) return _jpeg.Next(data, row);
        if (!_jpeg.Next(data, _pixels)) return false;
        _pixels.AsSpan(0, row.Length).CopyTo(row);
        return true;
    }

    [MethodImpl(Lanes.Hot)]
    public override bool Next(ReadOnlySpan<byte> data, Span<byte> row)
    {
        if (_given++ == _jpeg!.Height || !_jpeg.Next(data, _pixels)) return false;
        ReadOnlySpan<byte> pixels = _pixels;
        switch (_jpeg.Channels)
        {
            case 1:
                for (var x = 0; x < row.Length; x++) row[x] = pixels[x * 4];
                break;
            case 3:
                for (int to = 0, from = 0; to + 2 < row.Length; to += 3, from += 4) (row[to], row[to + 1], row[to + 2]) = (pixels[from], pixels[from + 1], pixels[from + 2]);
                break;
            default: pixels.CopyTo(row); break;
        }
        return true;
    }

    public override bool End(ReadOnlySpan<byte> data) => _jpeg!.Sound(data);
}
