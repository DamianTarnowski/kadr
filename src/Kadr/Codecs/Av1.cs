using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>
/// AV1, as far as it is used for pictures: frames that need no other frame, in all depths and samplings. Written from the AV1 Bitstream and Decoding
/// Process Specification of the Alliance for Open Media.
/// </summary>
internal static class Av1
{
    private const int MostUnits = 10_000; // there can be 4,096 tiles, and few of the others
    private const int SequenceHeader = 1, FrameHeader = 3, TileGroup = 4, Frame = 6, RepeatedHeader = 7;

    /// <summary>
    /// The first picture in <paramref name="data"/>. Null when it is damaged or not of the given size. When it uses what cannot be read here,
    /// <paramref name="missing"/> says what that is.
    /// </summary>
    public static Av1Frame? Decode(ReadOnlySpan<byte> data, int width, int height, out string? missing, CancellationToken ct = default)
    {
        missing = null;
        Av1Sequence? sequence = null;
        ReadOnlySpan<byte> described = default;
        Av1Header? header = null;
        var tiles = new List<(int At, int Length)>();
        var (at, units) = (0, 0);
        while (units++ < MostUnits && Next(data, ref at, out var type, out var temporal, out var spatial, out var start, out var length))
        {
            var body = data.Slice(start, length);
            if (type == SequenceHeader && header is null)
            {
                // It may come again. Another one would belong to another picture, while Sequence() tells of the first.
                if (sequence is not null && !body.SequenceEqual(described)) return null;
                described = body;
                sequence ??= Av1Sequence.Read(body);
                if (sequence is null) return null;
            }
            if (sequence is null || type is not (FrameHeader or TileGroup or Frame)) continue;
            // Parts that do not belong to what is to be shown.
            if (sequence.Operating != 0 && spatial >= 0 && (sequence.Operating >> temporal & sequence.Operating >> spatial + 8 & 1) == 0) continue;
            var bits = new Av1Bits(body);
            if (type != TileGroup)
            {
                if (header is not null)
                {
                    if (!Whole(header, tiles)) return null;
                    missing = "a picture in several layers";
                    return null;
                }
                header = Av1Header.Read(sequence, ref bits, Math.Max(temporal, 0), Math.Max(spatial, 0), out var other);
                if (header is null || !header.Shown) missing = other || header is not null ? "a picture made from other frames" : null;
                if (header is null || !header.Shown) return null;
                if (type == FrameHeader) continue;
                bits.Align();
            }
            if (header is null || !Tiles(header, body, start, ref bits, tiles)) return null;
        }
        // Only now, because the first of several layers may be smaller than the whole.
        if (header is null || !Whole(header, tiles) || header.Width != width || header.Height != height) return null;
        return Decode(data, header, tiles, ct);
    }

    /// <summary>What the first sequence header says. Null when there is none.</summary>
    public static Av1Sequence? Sequence(ReadOnlySpan<byte> data)
    {
        for (int at = 0, units = 0; units < MostUnits && Next(data, ref at, out var type, out _, out _, out var start, out var length); units++)
            if (type == SequenceHeader) return Av1Sequence.Read(data.Slice(start, length));
        return null;
    }

    private static bool Whole(Av1Header header, List<(int, int)> tiles) => tiles.Count == (header.TileColumns.Length - 1) * (header.TileRows.Length - 1);

    /// <summary>One unit of the data. <paramref name="spatial"/> is -1 when it does not say where it belongs.</summary>
    private static bool Next(ReadOnlySpan<byte> data, ref int at, out int type, out int temporal, out int spatial, out int start, out int length)
    {
        (type, temporal, spatial, start, length) = (0, -1, -1, 0, 0);
        if (at >= data.Length) return false;
        int first = data[at++];
        type = first >> 3 & 15;
        if ((first & 128) != 0) return false;
        if ((first & 4) != 0)
        {
            if (at >= data.Length) return false;
            (temporal, spatial) = (data[at] >> 5, data[at] >> 3 & 3);
            at++;
        }
        long size = data.Length - at;
        if ((first & 2) != 0)
        {
            size = 0;
            for (var i = 0; ; i++)
            {
                if (at >= data.Length || i == 8) return false;
                size |= (long)(data[at] & 127) << i * 7;
                if (data[at++] < 128) break;
            }
        }
        if (size > data.Length - at) return false;
        (start, length) = (at, (int)size);
        at += length;
        return true;
    }

    /// <summary>Notes where the tiles of a group are.</summary>
    private static bool Tiles(Av1Header header, ReadOnlySpan<byte> body, int start, ref Av1Bits bits, List<(int At, int Length)> tiles)
    {
        var count = (header.TileColumns.Length - 1) * (header.TileRows.Length - 1);
        var (first, last) = (0, count - 1);
        if (count > 1 && bits.Flag())
        {
            var width = header.TileColumnsLog + header.TileRowsLog;
            (first, last) = (bits.Read(width), bits.Read(width));
        }
        bits.Align();
        if (bits.Ended || first != tiles.Count || last < first || last >= count) return false;
        var at = bits.At >> 3;
        for (var i = first; i <= last; i++)
        {
            var length = body.Length - at;
            if (i < last)
            {
                if (length < header.TileSizeBytes) return false;
                long size = 1;
                for (var j = 0; j < header.TileSizeBytes; j++) size += (long)body[at + j] << j * 8;
                at += header.TileSizeBytes;
                if (size > body.Length - at) return false;
                length = (int)size;
            }
            if (length <= 0) return false;
            tiles.Add((start + at, length));
            at += length;
        }
        return true;
    }

    [MethodImpl(Lanes.Hot)]
    private static Av1Frame? Decode(ReadOnlySpan<byte> data, Av1Header header, List<(int At, int Length)> tiles, CancellationToken ct)
    {
        var frame = new Av1Frame(header);
        var (room, above) = (new Av1Room(), new Av1Rows(header.Columns + 64, header.Screen));
        var columns = header.TileColumns.Length - 1;
        for (var i = 0; i < tiles.Count; i++)
            if (!new Av1Tile(data.Slice(tiles[i].At, tiles[i].Length), frame, above, room, i / columns, i % columns).Read(ct)) return null;

        Av1Filters.Edges(frame, ct);
        var borders = Av1Filters.Borders(frame);
        Av1Filters.Contours(frame, ct);
        for (var plane = 0; plane < header.Sequence.Planes; plane++)
        {
            if (header.SuperRes)
            {
                var (stride, lines, wider) = (frame.Strides[plane], header.Height + (plane > 0 ? header.Sequence.SubY : 0) >> (plane > 0 ? header.Sequence.SubY : 0), header.Width + 15 & ~7);
                frame.Planes[plane] = Av1Filters.Widen(header, plane, frame.Planes[plane], stride, lines, wider, ct);
                if (borders[plane] is { } kept) borders[plane] = Av1Filters.Widen(header, plane, kept, stride, kept.Length / stride, wider, ct);
                frame.Strides[plane] = wider;
            }
            if (borders[plane] is { } border) Av1Filters.Units(frame, plane, border, ct);
        }
        header.Grain?.Add(frame, ct);
        return frame;
    }
}
