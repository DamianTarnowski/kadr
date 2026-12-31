using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Kadr.Codecs;

namespace Kadr;

/// <summary>
/// A picture without transparency that comes row by row, from the top, so that nobody has to keep all of it. The file is handed in with every call, because an
/// object cannot hold on to a span.
/// </summary>
internal abstract class Rows
{
    public int Width { get; protected set; }
    public int Height { get; protected set; }

    /// <summary>The next row as RGBA, with every byte of it written. False when the file turns out to be damaged: then there is no picture, and what has been given before does not count.</summary>
    public abstract bool Next(ReadOnlySpan<byte> file, Span<byte> row);

    /// <summary>Passes over rows that are not needed. That costs nothing here, and less than reading them later.</summary>
    public abstract void Skip(int rows);

    /// <summary>All rows at once, or null for a damaged file.</summary>
    [MethodImpl(Lanes.Hot)]
    public virtual Pixels? Whole(ReadOnlySpan<byte> file)
    {
        var rgba = GC.AllocateUninitializedArray<byte>(Width * Height * 4);
        for (var y = 0; y < Height; y++) if (!Next(file, rgba.AsSpan(y * Width * 4, Width * 4))) return null;
        return new(Width, Height, rgba);
    }
}

/// <summary>A picture that is there already.</summary>
internal sealed class Kept : Rows
{
    private readonly Pixels _picture;
    private int _y;

    public Kept(Pixels picture) => (_picture, Width, Height) = (picture, picture.Width, picture.Height);

    public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
    {
        _picture.Rgba.AsSpan(_y++ * Width * 4, Width * 4).CopyTo(row);
        return true;
    }

    public override void Skip(int rows) => _y += rows;

    public override Pixels Whole(ReadOnlySpan<byte> file) => _picture;
}

/// <summary>The same picture with its colours turned into sRGB.</summary>
internal sealed class Converted : Rows
{
    private readonly Rows _source;
    private readonly Colour _colour;

    public Converted(Rows source, Colour colour) => (_source, _colour, Width, Height) = (source, colour, source.Width, source.Height);

    public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
    {
        if (!_source.Next(file, row)) return false;
        _colour.Convert(row);
        return true;
    }

    public override void Skip(int rows) => _source.Skip(rows);
}

/// <summary>The same picture, with its average colour known at the end.</summary>
internal sealed class Averaged : Rows
{
    private readonly Rows _source;
    private Mean _mean;

    public Averaged(Rows source) => (_source, _mean, Width, Height) = (source, new(source.Height), source.Width, source.Height);

    public PhotoColor Mean => _mean.Colour;

    public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
    {
        if (!_source.Next(file, row)) return false;
        _mean.Add(row);
        return true;
    }

    public override void Skip(int rows) => _source.Skip(rows);
}

/// <summary>The average colour of a picture, from a few hundred of its rows.</summary>
internal struct Mean(int height)
{
    private readonly int _every = Math.Max(1, height / 256);
    private long _red, _green, _blue, _seen;
    private int _y;

    public readonly PhotoColor Colour => _seen == 0 ? PhotoColor.White : new((byte)((_red + _seen / 2) / _seen), (byte)((_green + _seen / 2) / _seen), (byte)((_blue + _seen / 2) / _seen));

    public static PhotoColor Of(Pixels picture)
    {
        var mean = new Mean(picture.Height);
        for (var y = 0; y < picture.Height; y++) mean.Add(picture.Rgba.AsSpan(y * picture.Width * 4, picture.Width * 4));
        return mean.Colour;
    }

    [MethodImpl(Lanes.Hot)]
    public void Add(ReadOnlySpan<byte> row)
    {
        if (_y++ % _every != 0) return;
        long red = 0, green = 0, blue = 0, seen = 0;
        for (var i = 0; i + 3 < row.Length; i += 4)
        {
            int alpha = row[i + 3];
            (red, green, blue, seen) = (red + row[i] * alpha, green + row[i + 1] * alpha, blue + row[i + 2] * alpha, seen + alpha);
        }
        (_red, _green, _blue, _seen) = (_red + red, _green + green, _blue + blue, _seen + seen);
    }
}

/// <summary>The same picture with something laid over it.</summary>
internal sealed class Covered : Rows
{
    private readonly Rows _source;
    private readonly PhotoOverlay.Fitted _overlay;
    private int _y;

    public Covered(Rows source, PhotoOverlay overlay, CancellationToken ct) => (_source, _overlay, Width, Height) = (source, overlay.For(source.Width, source.Height, ct), source.Width, source.Height);

    public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
    {
        if (!_source.Next(file, row)) return false;
        _overlay.Cover(row, _y++);
        return true;
    }

    public override void Skip(int rows)
    {
        _source.Skip(rows);
        _y += rows;
    }
}

/// <summary>The same picture at half the size: every pixel is the mean of four. A row or a column without another is taken twice.</summary>
internal sealed class Halved : Rows
{
    private readonly Shared.Reader _source;
    private readonly byte[] _one, _two;
    private uint _half; // is rounded up in every other row and down in the rest, or a picture halved many times would become lighter

    public Halved(Shared.Reader source) =>
        (_source, _one, _two, Width, Height) = (source, new byte[(source.Width + 1) / 2 * 8], new byte[(source.Width + 1) / 2 * 8], (source.Width + 1) / 2, (source.Height + 1) / 2);

    public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
    {
        if (!Take(file, _one)) return false;
        var last = _source.Seen == _source.Height;
        if (!last && !Take(file, _two)) return false;
        Mean(MemoryMarshal.Cast<byte, uint>(_one.AsSpan()), MemoryMarshal.Cast<byte, uint>((last ? _one : _two).AsSpan()), MemoryMarshal.Cast<byte, uint>(row), 0x00010001 + _half);
        _half ^= 0x00010001;
        return true;
    }

    public override void Skip(int rows)
    {
        _source.Skip(Math.Min(rows * 2, _source.Height - _source.Seen));
        if (rows % 2 > 0) _half ^= 0x00010001;
    }

    /// <summary>Nobody asks for more rows.</summary>
    public void Leave() => _source.Leave();

    private bool Take(ReadOnlySpan<byte> file, byte[] row)
    {
        var bytes = _source.Width * 4;
        if (!_source.Next(file, row.AsSpan(0, bytes))) return false;
        if (bytes < row.Length) row.AsSpan(bytes - 4, 4).CopyTo(row.AsSpan(bytes));
        return true;
    }

    [MethodImpl(Lanes.Hot)]
    private static void Mean(ReadOnlySpan<uint> one, ReadOnlySpan<uint> two, Span<uint> into, uint round)
    {
        const uint Even = 0x00FF00FF; // two of the four values, with room for their sums
        var x = 0;
        for (; x <= into.Length - 4; x += 4)
        {
            var (a, b, c, d) = (Vector128.Create(one.Slice(x * 2, 4)), Vector128.Create(one.Slice(x * 2 + 4, 4)), Vector128.Create(two.Slice(x * 2, 4)), Vector128.Create(two.Slice(x * 2 + 4, 4)));
            var (even, odd) = (Fold(Values(a) + Values(c), Values(b) + Values(d), round), Fold(Values(a >> 8) + Values(c >> 8), Values(b >> 8) + Values(d >> 8), round));
            (even | odd << 8).CopyTo(into[x..]);
        }
        for (; x < into.Length; x++)
        {
            var (a, b, c, d) = (one[x * 2], one[x * 2 + 1], two[x * 2], two[x * 2 + 1]);
            var even = (a & Even) + (b & Even) + (c & Even) + (d & Even) + round;
            var odd = (a >> 8 & Even) + (b >> 8 & Even) + (c >> 8 & Even) + (d >> 8 & Even) + round;
            into[x] = even >> 2 & Even | (odd >> 2 & Even) << 8;
        }

        static Vector128<uint> Values(Vector128<uint> pixels) => pixels & Vector128.Create(Even);

        // Each pixel with its neighbour, from two vectors into one.
        static Vector128<uint> Fold(Vector128<uint> left, Vector128<uint> right, uint round) =>
            Values(Vector128.Narrow(left.AsUInt64() + (left.AsUInt64() >> 32), right.AsUInt64() + (right.AsUInt64() >> 32)) + Vector128.Create(round) >> 2);
    }
}

/// <summary>One picture for several readers, each at its own pace. A row is kept until all of them have seen it. All readers have to be there before one of them moves.</summary>
internal sealed class Shared(Rows source)
{
    private readonly List<Reader> _readers = [];
    private readonly byte[]?[] _rows = new byte[source.Height][];
    private readonly Stack<byte[]> _free = [];
    private int _first, _read; // of the rows: the first one kept, and how many have been read

    public Reader Add()
    {
        _readers.Add(new(this, source.Width, source.Height));
        return _readers[^1];
    }

    /// <summary>
    /// Several pictures at once, each made of the rows of one reader. The one that is the least far down in the photo always goes on, so few rows have to wait for
    /// the others. Null when the file is damaged.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static Pixels[]? Collect(ReadOnlySpan<byte> file, Rows[] pictures, Reader[] readers)
    {
        var made = new int[pictures.Length];
        var whole = Array.ConvertAll(pictures, rows => new Pixels(rows.Width, rows.Height, GC.AllocateUninitializedArray<byte>(rows.Width * rows.Height * 4)));
        while (true)
        {
            var next = -1;
            for (var i = 0; i < made.Length; i++) if (made[i] < whole[i].Height && (next < 0 || Far(readers[i]) < Far(readers[next]))) next = i;
            if (next < 0) return whole;
            var bytes = whole[next].Width * 4;
            if (!pictures[next].Next(file, whole[next].Rgba.AsSpan(made[next]++ * bytes, bytes))) return null;
            if (made[next] == whole[next].Height) readers[next].Leave();
        }

        static double Far(Reader reader) => (double)reader.Seen / reader.Height;
    }

    private bool Copy(ReadOnlySpan<byte> file, int number, Span<byte> into)
    {
        while (_read <= number)
        {
            var row = _free.TryPop(out var used) ? used : new byte[source.Width * 4];
            if (!source.Next(file, row)) return false;
            _rows[_read++] = row;
        }
        _rows[number].CopyTo(into);
        return true;
    }

    /// <summary>Lets go of rows that everybody has seen or does not want to see.</summary>
    private void Forget()
    {
        var seen = int.MaxValue;
        foreach (var reader in _readers) seen = Math.Min(seen, reader.Seen);
        for (; _first < _read && _first < seen; _first++)
        {
            _free.Push(_rows[_first]!);
            _rows[_first] = null;
        }
        if (seen == int.MaxValue) (source as Halved)?.Leave();
        else if (seen > _read)
        {
            source.Skip(seen - _read);
            _first = _read = seen;
        }
    }

    public sealed class Reader : Rows
    {
        private readonly Shared _shared;

        public Reader(Shared shared, int width, int height) => (_shared, Width, Height) = (shared, width, height);

        /// <summary>How many rows it has been given or has passed over.</summary>
        public int Seen { get; private set; }

        public override bool Next(ReadOnlySpan<byte> file, Span<byte> row)
        {
            if (!_shared.Copy(file, Seen, row)) return false;
            Seen++;
            _shared.Forget();
            return true;
        }

        public override void Skip(int rows)
        {
            Seen += rows;
            _shared.Forget();
        }

        /// <summary>It needs no more rows, so none has to wait for it.</summary>
        public void Leave()
        {
            Seen = int.MaxValue;
            _shared.Forget();
        }
    }
}
