using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>
/// AVIF: a picture in AV1, or a grid of them, with another one for transparency and a list of what is known about it. Written from the AV1 Image File Format
/// of the Alliance for Open Media and the public parts of HEIF, ISO/IEC 23008-12.
/// </summary>
internal static class Avif
{
    /// <summary>A picture made of equal pictures in rows, or of one. The size is that of the whole, which may end inside the last of them.</summary>
    private sealed record Source(int Width, int Height, uint[] Cells, int Across, int CellWidth, int CellHeight);

    /// <summary>
    /// The picture as it is stored, before it is turned: <see cref="Orientation"/> tells how. Null for a damaged file, for one with more than
    /// <paramref name="maxPixels"/> pixels and when something is <paramref name="missing"/> here to read it. HDR colours come out in sRGB when they are described
    /// by <paramref name="bright"/>, because eight bits are too few for them.
    /// </summary>
    [MethodImpl(Lanes.Hot)]
    public static Pixels? Decode(ReadOnlySpan<byte> file, long maxPixels, out string? missing, CancellationToken ct = default, HighRange? bright = null)
    {
        missing = null;
        if (AvifFile.Read(file) is not { } avif) return null;
        var picture = Open(file, avif, avif.Main, maxPixels);
        missing = avif.Missing;
        if (picture is null || Seen(file, avif, picture) is not { } seen) return null;

        // Transparency belongs to the whole picture, or to each part of a grid.
        Source? alpha = null;
        var main = avif.Alpha(file, avif.Main);
        if (main is { } id) alpha = Open(file, avif, id, maxPixels);
        else if (picture.Cells.Length > 1)
        {
            var cells = Alphas(file, avif, picture.Cells);
            foreach (var cell in cells)
            {
                var readable = cell is { } one && avif.Readable(file, one) && avif.Type(one) == "av01";
                missing = avif.Missing;
                if (!readable) return null;
            }
            if (cells.Length > 0) alpha = picture with { Cells = Array.ConvertAll(cells, cell => cell.GetValueOrDefault()) };
        }
        missing = avif.Missing;
        if (main is not null && alpha is null || alpha is not null && (alpha.Width, alpha.Height) != (picture.Width, picture.Height)) return null;

        avif.Colours(file, avif.Main, out var codes, out _);
        if (codes.IsEmpty) avif.Colours(file, picture.Cells[0], out codes, out _);
        var planes = Read(file, avif, picture, ref missing, ct);
        if (planes is null) return null;
        if (codes.Length == 7)
            planes = planes with { Primaries = BinaryPrimitives.ReadUInt16BigEndian(codes), Matrix = BinaryPrimitives.ReadUInt16BigEndian(codes[4..]), Full = codes[6] >= 128 };
        var over = main is null ? picture.Cells[0] : avif.Main;
        var premultiplied = alpha is not null && Array.IndexOf(avif.To(file, over, "prem"), main ?? alpha.Cells[0]) >= 0;
        var rgba = planes.ToRgba(seen.Left, seen.Top, seen.Width, seen.Height, premultiplied ? null : bright, ref missing, ct);
        if (rgba is null || alpha is null) return rgba;

        planes = null; // it takes more memory than the result
        planes = Read(file, avif, alpha, ref missing, ct);
        if (planes is null) return null;
        planes.ToAlpha(rgba, seen.Left, seen.Top, premultiplied, ct);
        if (premultiplied) bright?.Apply(rgba, ct); // only now are the colours what they were
        return rgba;
    }

    /// <summary>
    /// The size of the picture before it is turned, or null when the start of the file does not tell. The part that is seen may be small and what is
    /// <paramref name="stored"/> large, and all of that has to be read.
    /// </summary>
    public static (int Width, int Height)? Size(ReadOnlySpan<byte> file, out (int Width, int Height) stored, out string? missing)
    {
        (stored, missing) = (default, null);
        if (AvifFile.Read(file) is not { } avif) return null;
        var picture = Open(file, avif, avif.Main, long.MaxValue, check: false);
        missing = avif.Missing;
        if (picture is null) return null;
        stored = Stored(picture);
        // Transparency is a picture of its own, and its parts may reach further beyond the edge.
        if (avif.Alpha(file, avif.Main) is { } id && Open(file, avif, id, long.MaxValue, check: false) is { } alpha)
            stored = (Math.Max(stored.Width, Stored(alpha).Width), Math.Max(stored.Height, Stored(alpha).Height));
        return Seen(file, avif, picture) is { } seen ? (seen.Width, seen.Height) : null;
    }

    /// <summary>How the picture has to be turned and mirrored, in the numbers of EXIF. What EXIF itself says does not count in this format.</summary>
    public static int Orientation(ReadOnlySpan<byte> file)
    {
        if (AvifFile.Read(file) is not { } avif) return 1;
        var turn = avif.Property(file, avif.Main, "irot") is [var quarters, ..] ? quarters & 3 : 0;
        // First it is turned to the left, then mirrored: top to bottom, or left to right.
        ReadOnlySpan<int> all = avif.Property(file, avif.Main, "imir") is not [var side, ..] ? [1, 8, 3, 6] : (side & 1) == 0 ? [4, 5, 2, 7] : [2, 7, 4, 5];
        return all[turn];
    }

    public static (bool Animated, bool Clear) Kind(ReadOnlySpan<byte> file)
    {
        if (AvifFile.Read(file) is not { } avif) return default;
        var clear = avif.Alpha(file, avif.Main) is not null;
        return (avif.Animated, clear || avif.Type(avif.Main) == "grid" && Alphas(file, avif, avif.To(file, avif.Main, "dimg")).Length > 0);
    }

    /// <summary>
    /// The colours of the picture as four numbers of which the first two count here, or as a profile. The peak is that of an HDR picture in nits: its brightest
    /// pixel or, when that is not known, what the screen could show on which it was made, or zero.
    /// </summary>
    public static void Colours(ReadOnlySpan<byte> file, out (int Primaries, int Transfer) codes, out ReadOnlySpan<byte> profile, out double peak)
    {
        codes = (2, 2);
        peak = 0;
        profile = default;
        if (AvifFile.Read(file) is not { } avif) return;
        avif.Colours(file, avif.Main, out var numbers, out profile);
        var first = avif.Type(avif.Main) == "grid" && avif.To(file, avif.Main, "dimg") is [var cell, ..] ? cell : avif.Main;
        if (numbers.IsEmpty && profile.IsEmpty) avif.Colours(file, first, out numbers, out profile);
        if (!numbers.IsEmpty) codes = (BinaryPrimitives.ReadUInt16BigEndian(numbers), BinaryPrimitives.ReadUInt16BigEndian(numbers[2..]));
        else if (profile.IsEmpty && Av1.Sequence(avif.Bytes(file, first)) is { } sequence) codes = (sequence.Primaries, sequence.Transfer);
        foreach (var id in (ReadOnlySpan<uint>)[avif.Main, first])
        {
            if (peak == 0 && avif.Property(file, id, "clli") is { Length: >= 4 } brightest) peak = BinaryPrimitives.ReadUInt16BigEndian(brightest);
            if (peak == 0 && avif.Property(file, id, "mdcv") is { Length: >= 24 } screen) peak = BinaryPrimitives.ReadUInt32BigEndian(screen[16..]) / 10_000d;
        }
    }

    public static ReadOnlySpan<byte> Exif(ReadOnlySpan<byte> file) => AvifFile.Read(file) is { } avif ? avif.Exif(file) : default;

    /// <summary>The transparent picture for each of these, or nothing when none has any.</summary>
    private static uint?[] Alphas(ReadOnlySpan<byte> file, AvifFile avif, uint[] cells)
    {
        if (cells.Length == 0 || avif.Alpha(file, cells[0]) is null) return [];
        var all = new uint?[cells.Length];
        for (var i = 0; i < all.Length; i++) all[i] = avif.Alpha(file, cells[i]);
        return all;
    }

    /// <summary>What an item consists of. With <paramref name="check"/> also whether all of it is there and as large as it says, as far as headers tell.</summary>
    private static Source? Open(ReadOnlySpan<byte> file, AvifFile avif, uint id, long maxPixels, bool check = true)
    {
        if (!avif.Readable(file, id)) return null;
        var size = avif.Size(file, id);
        Source source;
        if (avif.Type(id) == "av01")
        {
            if (size is not var (width, height)) return null;
            source = new(width, height, [id], 1, width, height);
        }
        else if (avif.Type(id) == "grid")
        {
            var grid = avif.Bytes(file, id);
            var wide = grid.Length > 1 && (grid[1] & 1) != 0;
            if (grid.Length < (wide ? 12 : 8) || grid[0] != 0) return null;
            var (down, across) = (grid[2] + 1, grid[3] + 1);
            var (width, height) = wide ? (BinaryPrimitives.ReadInt32BigEndian(grid[4..]), BinaryPrimitives.ReadInt32BigEndian(grid[8..]))
                : (BinaryPrimitives.ReadUInt16BigEndian(grid[4..]), BinaryPrimitives.ReadUInt16BigEndian(grid[6..]));
            var cells = avif.To(file, id, "dimg");
            if (cells.Length != down * across || size is not null && size != (width, height) || avif.Size(file, cells[0]) is not var (cellWidth, cellHeight)) return null;
            // Small cells would take much more time than their pixels. The cells cover the picture, and none of them is outside.
            if (cells.Length > 1 && Math.Min(cellWidth, cellHeight) < 64) return null;
            if (width <= (long)cellWidth * (across - 1) || width > (long)cellWidth * across || height <= (long)cellHeight * (down - 1) || height > (long)cellHeight * down) return null;
            foreach (var cell in check ? cells : cells.AsSpan(0, 1))
                if (!avif.Readable(file, cell) || avif.Type(cell) != "av01" || avif.Size(file, cell) != (cellWidth, cellHeight)) return null;
            source = new(width, height, cells, across, cellWidth, cellHeight);
        }
        else
        {
            avif.Miss(avif.Type(id) is "hvc1" or "hev1" ? "pictures in HEVC" : $"pictures of the kind '{AvifFile.Printed(avif.Type(id))}'");
            return null;
        }
        var stored = Stored(source);
        return (long)stored.Width * stored.Height <= Math.Min(maxPixels, check ? Array.MaxLength / 4 : long.MaxValue) ? source : null;
    }

    /// <summary>
    /// The size of the picture, or of one part in the direction in which that is larger. As only the last part of a row or column may reach beyond the picture,
    /// all parts together have less than four times as many pixels as this.
    /// </summary>
    private static (int Width, int Height) Stored(Source source) => (Math.Max(source.Width, source.CellWidth), Math.Max(source.Height, source.CellHeight));

    /// <summary>The part of the picture that is meant to be seen.</summary>
    private static (int Left, int Top, int Width, int Height)? Seen(ReadOnlySpan<byte> file, AvifFile avif, Source picture)
    {
        var clap = avif.Property(file, avif.Main, "clap");
        if (clap.IsEmpty) return (0, 0, picture.Width, picture.Height);
        if (clap.Length < 32) return null;
        // Four fractions: the width, the height, and how far the middle is from that of the picture.
        Span<double> values = stackalloc double[4];
        for (var i = 0; i < 4; i++)
        {
            var under = BinaryPrimitives.ReadInt32BigEndian(clap[(i * 8 + 4)..]);
            if (under <= 0) return null;
            values[i] = (double)BinaryPrimitives.ReadInt32BigEndian(clap[(i * 8)..]) / under;
        }
        var (width, height) = (Math.Floor(values[0]), Math.Floor(values[1]));
        var (left, top) = (Math.Floor((picture.Width - width) / 2 + values[2]), Math.Floor((picture.Height - height) / 2 + values[3]));
        return width < 1 || height < 1 || left < 0 || top < 0 || left + width > picture.Width || top + height > picture.Height ? null : ((int)left, (int)top, (int)width, (int)height);
    }

    /// <summary>The planes of a picture, with those of a grid put together.</summary>
    [MethodImpl(Lanes.Hot)]
    private static Yuv? Read(ReadOnlySpan<byte> file, AvifFile avif, Source source, ref string? missing, CancellationToken ct)
    {
        var data = avif.Bytes(file, source.Cells[0]);
        if (Av1.Sequence(data) is not { } first) return null;
        var (subX, subY) = (first.SubX, first.SubY);
        if (source.Cells.Length == 1) return Av1.Decode(data, source.CellWidth, source.CellHeight, out missing, ct) is { } only ? Of(only.Planes, only.Strides) : null;

        // With colours of half the size the parts have to meet at an even pixel.
        if (!first.Mono && (source.CellWidth & subX | source.CellHeight & subY) != 0) return null;
        var (planes, strides) = (new ushort[3][], new int[3]);
        // Parts that look the same may share their data, as those of a clear sky do. Without a limit a small file could keep the decoder busy for a minute.
        var left = 4_000_000 + 16L * file.Length;
        for (var i = 0; i < source.Cells.Length; i++)
        {
            if (i > 0) data = avif.Bytes(file, source.Cells[i]);
            if ((left -= data.Length) < 0) return null;
            if (Av1.Sequence(data) is not { } s || (s.Depth, s.Mono, s.SubX, s.SubY, s.FullRange, s.Matrix) != (first.Depth, first.Mono, subX, subY, first.FullRange, first.Matrix)) return null;
            if (Av1.Decode(data, source.CellWidth, source.CellHeight, out missing, ct) is not { } frame) return null;
            for (var plane = 0; plane < first.Planes; plane++)
            {
                var (x, y) = plane == 0 ? (0, 0) : (subX, subY);
                var (across, down) = (source.Width + x >> x, source.Height + y >> y);
                var to = planes[plane] ??= new ushort[(long)across * down];
                strides[plane] = across;
                var (from, top) = (i % source.Across * (source.CellWidth >> x), i / source.Across * (source.CellHeight >> y));
                var (wide, high) = (Math.Min(source.CellWidth >> x, across - from), Math.Min(source.CellHeight >> y, down - top));
                for (var row = 0; row < high; row++) frame.Planes[plane].AsSpan(row * frame.Strides[plane], wide).CopyTo(to.AsSpan((top + row) * across + from));
            }
        }
        return Of(planes, strides);

        Yuv Of(ushort[][] planes, int[] strides) => new(planes, strides, source.Width, source.Height, first.Depth, subX, subY, first.Mono, first.Matrix, first.Primaries, first.FullRange);
    }
}
