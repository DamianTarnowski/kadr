using System.Runtime.CompilerServices;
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

    /// <summary>The next row as RGBA. False when the file turns out to be damaged: then there is no picture, and what has been given before does not count.</summary>
    public abstract bool Next(ReadOnlySpan<byte> file, Span<byte> row);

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
}

/// <summary>One picture for several readers, each at its own pace. A row is kept until all of them have seen it.</summary>
internal sealed class Shared(Rows source)
{
    private readonly List<One> _readers = [];
    private readonly byte[]?[] _rows = new byte[source.Height][];
    private readonly Stack<byte[]> _free = [];
    private int _first, _read; // of the rows: the first one kept, and how many have been read

    public Rows Reader()
    {
        _readers.Add(new(this, source.Width, source.Height));
        return _readers[^1];
    }

    /// <summary>
    /// The whole pictures that are made of what the readers give, in the order of the readers. The one that has seen the least always goes on, so few rows have to
    /// wait for the others. Null when the file is damaged.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public Pixels[]? Collect(ReadOnlySpan<byte> file, Rows[] pictures)
    {
        var made = new int[pictures.Length];
        var whole = Array.ConvertAll(pictures, rows => new Pixels(rows.Width, rows.Height, GC.AllocateUninitializedArray<byte>(rows.Width * rows.Height * 4)));
        while (true)
        {
            var next = -1;
            for (var i = 0; i < made.Length; i++) if (made[i] < whole[i].Height && (next < 0 || _readers[i].Seen < _readers[next].Seen)) next = i;
            if (next < 0) return whole;
            var bytes = whole[next].Width * 4;
            if (!pictures[next].Next(file, whole[next].Rgba.AsSpan(made[next]++ * bytes, bytes))) return null;
            if (made[next] == whole[next].Height) _readers[next].Seen = int.MaxValue; // whatever is left does not matter to it
            for (var seen = _readers.Min(reader => reader.Seen); _first < _read && _first < seen; _first++)
            {
                _free.Push(_rows[_first]!);
                _rows[_first] = null;
            }
        }
    }

    private bool Copy(ReadOnlySpan<byte> file, int number, Span<byte> into)
    {
        if (number == _read)
        {
            var row = _free.TryPop(out var used) ? used : new byte[source.Width * 4];
            if (!source.Next(file, row)) return false;
            _rows[_read++] = row;
        }
        _rows[number].CopyTo(into);
        return true;
    }

    private sealed class One : Rows
    {
        private readonly Shared _shared;

        public One(Shared shared, int width, int height) => (_shared, Width, Height) = (shared, width, height);

        public int Seen { get; set; }

        public override bool Next(ReadOnlySpan<byte> file, Span<byte> row) => _shared.Copy(file, Seen++, row);
    }
}
