using System.Buffers.Binary;

namespace Kadr.Codecs;

/// <summary>
/// What an AVIF file says around its picture: a list of items, where the bytes of each are, what is known about it and which belong together. Everything is
/// kept as a place in the file, so that a file cannot make this larger than itself.
/// </summary>
internal sealed class AvifFile
{
    private const int Most = 10_000; // of anything there is a list of; a picture of 48 megapixels made by a phone has about 200 items
    private const int MostParts = 1_000; // of one item

    /// <summary>One item: where the list of its parts is, and its properties by their place in <see cref="_properties"/>.</summary>
    private sealed class Item
    {
        public string Type = "";
        public int PartsAt, Parts, Construction, Sizes, KnownAt, Known;
        public long Base;
        public bool Wide, Locked, Elsewhere;
    }

    private readonly Dictionary<uint, Item> _items = [];
    private readonly List<(string Type, int At, int Length)> _properties = [];
    private readonly List<(string Type, uint From, int At, int Count, bool Long)> _links = [];
    private int _dataAt, _dataLength;
    private uint _main;
    private long _copied;
    private Dictionary<uint, uint>? _clear;

    /// <summary>Whether there is an animation beside the picture.</summary>
    public bool Animated { get; private init; }

    /// <summary>What a file needs that cannot be read here, when that is all that is wrong with it.</summary>
    public string? Missing { get; private set; }

    public uint Main => _main;

    private AvifFile() { }

    /// <summary>Null when the list of items is not there, or not yet, or damaged.</summary>
    public static AvifFile? Read(ReadOnlySpan<byte> file)
    {
        var brands = Next(file, 0, file.Length, out var next, out var type);
        if (type != "ftyp" || brands.Length < 8) return null;
        var animated = false;
        for (var i = 0; i + 4 <= brands.Length && i < 256; i += i == 0 ? 8 : 4) animated |= file.Slice(brands.At + i, 4).SequenceEqual("avis"u8);
        while (next < file.Length)
        {
            var box = Next(file, next, file.Length, out next, out type);
            if (box.Length < 0) return null;
            if (type != "meta") continue;
            var read = new AvifFile { Animated = animated };
            return box.Length >= 4 && read.Meta(file, box.At + 4, box.At + box.Length) ? read : null;
        }
        return null;
    }

    /// <summary>One box: a type and what is inside. The length is -1 when it reaches beyond <paramref name="end"/>.</summary>
    private static (int At, int Length) Next(ReadOnlySpan<byte> file, int at, int end, out int next, out string type)
    {
        (next, type) = (end, "");
        if (end - at < 8) return (0, -1);
        long length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
        type = Name(file.Slice(at + 4, 4));
        var head = 8;
        if (length == 1)
        {
            if (end - at < 16) return (0, -1);
            var large = BinaryPrimitives.ReadUInt64BigEndian(file[(at + 8)..]);
            (head, length) = (16, large > int.MaxValue ? int.MaxValue : (long)large);
        }
        else if (length == 0) length = end - at;
        if (length < head || length > end - at) return (0, -1);
        next = at + (int)length;
        return (at + head, (int)length - head);
    }

    private static string Name(ReadOnlySpan<byte> four) => string.Create(4, BinaryPrimitives.ReadUInt32BigEndian(four), static (to, value) =>
    {
        for (var i = 0; i < 4; i++) to[i] = (char)(value >> 24 - i * 8 & 255);
    });

    private bool Meta(ReadOnlySpan<byte> file, int at, int end)
    {
        var (located, listed, main) = (false, false, false);
        while (at < end)
        {
            var box = Next(file, at, end, out at, out var type);
            if (box.Length < 0) return false;
            var fine = true;
            switch (type)
            {
                case "pitm":
                    var ids = new Numbers(file.Slice(box.At, box.Length));
                    _main = (uint)ids.Read((ids.Read(4) >> 24) == 0 ? 2 : 4);
                    fine = main = !ids.Ended;
                    break;
                case "iinf":
                    fine = listed = Names(file, box.At, box.At + box.Length);
                    break;
                case "iloc":
                    fine = located = Places(file, box.At, box.Length);
                    break;
                case "idat":
                    (_dataAt, _dataLength) = box;
                    break;
                case "iprp":
                    fine = Properties(file, box.At, box.At + box.Length);
                    break;
                case "iref":
                    fine = Links(file, box.At, box.At + box.Length);
                    break;
            }
            if (!fine) return false;
        }
        return located && listed && main && _items.ContainsKey(_main);
    }

    private Item? Of(uint id)
    {
        if (_items.TryGetValue(id, out var item)) return item;
        if (_items.Count == Most) return null;
        return _items[id] = new();
    }

    private bool Names(ReadOnlySpan<byte> file, int at, int end)
    {
        if (end - at < 6) return false;
        at += file[at] == 0 ? 6 : 8;
        while (at < end)
        {
            var box = Next(file, at, end, out at, out var type);
            if (box.Length < 0) return false;
            if (type != "infe") continue;
            var bytes = new Numbers(file.Slice(box.At, box.Length));
            var version = bytes.Read(4) >> 24;
            if (version < 2) continue; // from before there were pictures
            var id = (uint)bytes.Read(version == 2 ? 2 : 4);
            var locked = bytes.Read(2) != 0;
            var name = Name(bytes.Take(4));
            if (bytes.Ended || Of(id) is not { Type: "" } item) return false;
            (item.Type, item.Locked) = (name, locked);
        }
        return true;
    }

    private bool Places(ReadOnlySpan<byte> file, int at, int length)
    {
        var bytes = new Numbers(file.Slice(at, length));
        var version = bytes.Read(4) >> 24;
        var sizes = (int)bytes.Read(2);
        if (version == 0) sizes &= 0xFFF0;
        for (var i = 0; i < 16; i += 4) if ((sizes >> i & 15) is not (0 or 4 or 8)) return false;
        for (var left = bytes.Read(version < 2 ? 2 : 4); left > 0; left--)
        {
            var id = (uint)bytes.Read(version < 2 ? 2 : 4);
            var construction = version == 0 ? 0 : (int)bytes.Read(2) & 15;
            var elsewhere = bytes.Read(2) != 0;
            var from = bytes.Read(sizes >> 4 & 15);
            var parts = (int)bytes.Read(2);
            var partsAt = bytes.At;
            bytes.Skip((long)parts * ((sizes & 15) + (sizes >> 8 & 15) + (sizes >> 12)));
            if (bytes.Ended || parts > MostParts || Of(id) is not { Sizes: 0 } item) return false;
            (item.Construction, item.Elsewhere, item.Base, item.Parts, item.PartsAt, item.Sizes) = (construction, elsewhere, from, parts, at + partsAt, sizes | 1 << 16);
        }
        return !bytes.Ended;
    }

    private bool Properties(ReadOnlySpan<byte> file, int at, int end)
    {
        while (at < end)
        {
            var box = Next(file, at, end, out at, out var type);
            if (box.Length < 0) return false;
            if (type == "ipco")
                for (var inside = box.At; inside < box.At + box.Length;)
                {
                    var one = Next(file, inside, box.At + box.Length, out inside, out var name);
                    if (one.Length < 0 || _properties.Count == Most) return false;
                    _properties.Add((name, one.At, one.Length));
                }
            if (type != "ipma") continue;
            var bytes = new Numbers(file.Slice(box.At, box.Length));
            var version = bytes.Read(4);
            var wide = (version & 1) != 0;
            for (var left = bytes.Read(4); left > 0; left--)
            {
                var id = (uint)bytes.Read(version >> 24 == 0 ? 2 : 4);
                var count = (int)bytes.Read(1);
                var knownAt = bytes.At;
                bytes.Skip(count * (wide ? 2 : 1));
                if (bytes.Ended || Of(id) is not { Known: 0 } item) return false;
                (item.Known, item.KnownAt, item.Wide) = (count, box.At + knownAt, wide);
            }
        }
        return true;
    }

    private bool Links(ReadOnlySpan<byte> file, int at, int end)
    {
        if (end - at < 4) return false;
        var large = file[at] != 0;
        for (at += 4; at < end;)
        {
            var box = Next(file, at, end, out at, out var type);
            if (box.Length < 0 || _links.Count == Most) return false;
            var bytes = new Numbers(file.Slice(box.At, box.Length));
            var from = (uint)bytes.Read(large ? 4 : 2);
            var count = (int)bytes.Read(2);
            var to = box.At + bytes.At;
            bytes.Skip(count * (large ? 4L : 2));
            if (bytes.Ended) return false;
            _links.Add((type, from, to, count, large));
        }
        return true;
    }

    public string Type(uint id) => _items.TryGetValue(id, out var item) ? item.Type : "";

    /// <summary>The items that this one refers to.</summary>
    public uint[] To(ReadOnlySpan<byte> file, uint id, string type)
    {
        foreach (var link in _links)
            if (link.From == id && link.Type == type) return Targets(file, link.At, link.Count, link.Long);
        return [];
    }

    private static uint[] Targets(ReadOnlySpan<byte> file, int at, int count, bool large)
    {
        var all = new uint[count];
        for (var i = 0; i < count; i++) all[i] = large ? BinaryPrimitives.ReadUInt32BigEndian(file[(at + i * 4)..]) : BinaryPrimitives.ReadUInt16BigEndian(file[(at + i * 2)..]);
        return all;
    }

    /// <summary>The picture that says how clear this one is.</summary>
    public uint? Alpha(ReadOnlySpan<byte> file, uint id)
    {
        if (_clear is null)
        {
            _clear = [];
            foreach (var link in _links)
            {
                if (link.Type != "auxl" || Property(file, link.From, "auxC") is not { Length: > 4 } kind) continue;
                if (!kind[4..].StartsWith("urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0"u8) && !kind[4..].StartsWith("urn:mpeg:hevc:2015:auxid:1\0"u8)) continue;
                if (link.Count + _clear.Count <= Most) foreach (var to in Targets(file, link.At, link.Count, link.Long)) _clear.TryAdd(to, link.From);
            }
        }
        return _clear.TryGetValue(id, out var from) ? from : null;
    }

    /// <summary>What the camera wrote about the picture, without the four bytes before it that say where it begins.</summary>
    public ReadOnlySpan<byte> Exif(ReadOnlySpan<byte> file)
    {
        foreach (var link in _links)
        {
            if (link.Type != "cdsc" || Type(link.From) != "Exif" || Array.IndexOf(Targets(file, link.At, link.Count, link.Long), _main) < 0) continue;
            var bytes = Bytes(file, link.From);
            return bytes.Length > 4 && BinaryPrimitives.ReadUInt32BigEndian(bytes) is var skip && skip < bytes.Length - 4 ? bytes[(4 + (int)skip)..] : default;
        }
        return default;
    }

    /// <summary>What is said about an item under this name, or nothing.</summary>
    public ReadOnlySpan<byte> Property(ReadOnlySpan<byte> file, uint id, string name)
    {
        if (!_items.TryGetValue(id, out var item)) return default;
        for (var i = 0; i < item.Known; i++)
            if (Known(file, item, i, out _) is { } index && _properties[index].Type == name) return file.Slice(_properties[index].At, _properties[index].Length);
        return default;
    }

    /// <summary>The colours of a picture: four numbers that stand for them, or a profile. A picture may have both.</summary>
    public void Colours(ReadOnlySpan<byte> file, uint id, out ReadOnlySpan<byte> codes, out ReadOnlySpan<byte> profile)
    {
        codes = default;
        profile = default;
        if (!_items.TryGetValue(id, out var item)) return;
        for (var i = 0; i < item.Known; i++)
        {
            if (Known(file, item, i, out _) is not { } index || _properties[index] is not ("colr", var at, >= 4 and var length)) continue;
            var kind = file.Slice(at, 4);
            var rest = file.Slice(at + 4, length - 4);
            if (kind.SequenceEqual("nclx"u8) && rest.Length >= 7) codes = rest[..7];
            else if (kind.SequenceEqual("prof"u8) || kind.SequenceEqual("rICC"u8)) profile = rest;
        }
    }

    /// <summary>The place of a property of an item, which counts from one in the file, and whether nobody may show the item without knowing what it means.</summary>
    private int? Known(ReadOnlySpan<byte> file, Item item, int number, out bool needed)
    {
        int value = item.Wide ? BinaryPrimitives.ReadUInt16BigEndian(file[(item.KnownAt + number * 2)..]) : file[item.KnownAt + number];
        needed = (value & (item.Wide ? 0x8000 : 0x80)) != 0;
        value &= item.Wide ? 0x7FFF : 0x7F;
        return value > 0 && value <= _properties.Count ? value - 1 : null;
    }

    /// <summary>Whether an item can be shown. When it cannot, <see cref="Missing"/> says why.</summary>
    public bool Readable(ReadOnlySpan<byte> file, uint id)
    {
        if (!_items.TryGetValue(id, out var item) || item.Sizes == 0) return false;
        if (item.Locked) Missing = "protected pictures";
        else if (item.Elsewhere) Missing = "pictures that are kept in another file";
        else if (item.Construction > 1) Missing = "pictures that are part of another item";
        for (var i = 0; i < item.Known; i++)
        {
            if (Known(file, item, i, out var needed) is not { } index) continue;
            var (type, at, length) = _properties[index];
            // A file can hold several versions of a picture. The one with everything is what comes out without choosing.
            if (type == "a1op" && length > 0 && file[at] != 0 || type == "lsel" && !(length >= 2 && file[at] == 255 && file[at + 1] == 255)) Missing = "a picture in several layers";
            else if (needed && type is not ("ispe" or "av1C" or "pixi" or "colr" or "irot" or "imir" or "clap" or "auxC" or "a1op" or "lsel" or "a1lx" or "pasp" or "clli" or "mdcv" or "cclv" or "amve"))
                Missing = $"the property '{Printed(type)}'";
        }
        return Missing is null;
    }

    public void Miss(string what) => Missing = what;

    /// <summary>A name from the file for people to read.</summary>
    public static string Printed(string type) => string.Concat(type.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '?'));

    /// <summary>The size of a picture, as large as it is stored.</summary>
    public (int Width, int Height)? Size(ReadOnlySpan<byte> file, uint id)
    {
        if (Property(file, id, "ispe") is not { Length: >= 12 } size) return null;
        var (width, height) = (BinaryPrimitives.ReadInt32BigEndian(size[4..]), BinaryPrimitives.ReadInt32BigEndian(size[8..]));
        return width > 0 && height > 0 ? (width, height) : null;
    }

    /// <summary>The bytes of an item. Nothing when some of them are not in the file.</summary>
    public ReadOnlySpan<byte> Bytes(ReadOnlySpan<byte> file, uint id)
    {
        if (!_items.TryGetValue(id, out var item) || item.Sizes == 0 || item.Construction > 1) return default;
        var source = item.Construction == 0 ? file : file.Slice(_dataAt, _dataLength);
        var (ofOffset, ofLength, ofIndex) = (item.Sizes >> 12 & 15, item.Sizes >> 8 & 15, item.Sizes & 15);
        byte[]? whole = null;
        var filled = 0L;
        // First all is added up, and only then copied. Parts do not overlap, so together they are not longer than the file.
        for (var copying = false; ; copying = true)
        {
            var parts = new Numbers(file[item.PartsAt..]);
            var total = 0L;
            for (var i = 0; i < item.Parts; i++)
            {
                parts.Skip(ofIndex);
                var offset = parts.Read(ofOffset);
                var length = parts.Read(ofLength);
                var at = item.Base + offset;
                if ((item.Base | offset | at) < 0 || at > source.Length) return default;
                if (length == 0 && item.Parts == 1) length = source.Length - at;
                if (length < 0 || length > source.Length - at || (total += length) > source.Length) return default;
                if (item.Parts == 1) return source.Slice((int)at, (int)length);
                if (copying) source.Slice((int)at, (int)length).CopyTo(whole.AsSpan((int)filled));
                if (copying) filled += length;
            }
            if (copying || total == 0) return whole;
            // Many items may consist of the same parts. Those of an honest file are copied once or twice.
            if ((_copied += total) > 8L * file.Length) return default;
            whole = new byte[total];
        }
    }

    /// <summary>Numbers one after another, the highest byte first. After the end there are only zeros.</summary>
    private ref struct Numbers(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int At { get; private set; }

        public bool Ended { get; private set; }

        public long Read(int count)
        {
            var value = 0L;
            foreach (var one in Take(count)) value = value << 8 | one;
            return value;
        }

        public ReadOnlySpan<byte> Take(int count)
        {
            if (Ended || count > _data.Length - At)
            {
                Ended = true;
                return "\0\0\0\0\0\0\0\0"u8[..count];
            }
            At += count;
            return _data.Slice(At - count, count);
        }

        public void Skip(long count)
        {
            if (Ended || count > _data.Length - At) Ended = true;
            else At += (int)count;
        }
    }
}
