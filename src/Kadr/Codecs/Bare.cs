using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Kadr.Codecs;

/// <summary>
/// The compressed picture of a file, untouched, in a new file that holds nothing else: no EXIF, no place where the photo was taken, no thumbnail of what has been cut off, nothing
/// behind the end. Only for a picture that is upright and in sRGB already, because what says otherwise goes too.
/// For a <c>Deep</c> PNG the decoder checks transparent pixels at their original 16-bit depth.
/// </summary>
internal sealed record Bare(byte[] File, PhotoOutput Output, bool Deep = false)
{
    /// <summary>Null for a format that is not written here, and for a file in which anything is unusual. Then the picture has to be saved anew.</summary>
    [MethodImpl(Lanes.Hot)]
    public static Bare? Of(ReadOnlySpan<byte> file, PhotoHeader header)
    {
        var bare = header.Format switch
        {
            PhotoFormat.Jpeg => OfJpeg(file),
            PhotoFormat.Png => OfPng(file),
            PhotoFormat.WebP => WebP.Bare(file),
            _ => null,
        };
        return bare is not null && PhotoHeader.TryRead(bare.File, out var same) && same == header ? bare : null;
    }

    [MethodImpl(Lanes.Hot)]
    private static Bare? OfJpeg(ReadOnlySpan<byte> file)
    {
        var result = new MemoryStream(file.Length);
        result.Write([0xFF, 0xD8]);
        for (var at = 2; Jpeg.NextMarker(file, ref at, out var marker);)
        {
            if (marker == 0xD9)
            {
                result.Write([0xFF, 0xD9]);
                return new(result.ToArray(), PhotoOutput.Jpeg);
            }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD8)) continue;
            if (file.Length - at < 2) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(file[at..]);
            if (length < 2 || length > file.Length - at) return null;
            var segment = at - 2;
            var body = file.Slice(at + 2, length - 2);
            at += length;
            if (marker == 0xDA)
            {
                // The scan reaches to the first marker that is not one of those inside it.
                byte next;
                do if (!Jpeg.NextMarker(file, ref at, out next)) return null;
                while (next is >= 0xD0 and <= 0xD7);
                at -= 2;
            }
            switch (marker)
            {
                case 0xC0 or 0xC1 or 0xC2 when body.Length > 5 && body[5] == 4: return null; // inks, which not every program shows
                case 0xDD when body.Length != 2: return null;
                case 0xC0 or 0xC1 or 0xC2 or 0xC4 or 0xDA or 0xDB or 0xDD:
                    result.Write(file[segment..at]);
                    break;
                // These two say how the numbers become colours, so they stay, without what else is in them.
                case 0xE0 when body.StartsWith("JFIF"u8):
                    result.Write([0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
                    break;
                case 0xEE when body.Length >= 12 && body.StartsWith("Adobe"u8):
                    result.Write([0xFF, 0xEE, 0, 14, (byte)'A', (byte)'d', (byte)'o', (byte)'b', (byte)'e', 0, 100, 0, 0, 0, 0, body[11]]);
                    break;
                case >= 0xC3 and <= 0xCF: return null;
            }
        }
        return null; // without its end marker
    }

    [MethodImpl(Lanes.Hot)]
    private static Bare? OfPng(ReadOnlySpan<byte> file)
    {
        var result = new MemoryStream(file.Length);
        result.Write(file[..8]);
        if (file.Length < 33) return null;
        var (deep, kind, heads, colours, clears) = (file[24] == 16, file[25], 0, 0u, 0);
        for (var at = 8; file.Length - at >= 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            if (length > file.Length - at - 12) return null;
            var type = file.Slice(at + 4, 4);
            var clear = type.SequenceEqual("tRNS"u8);
            // Of two only the last would count, and the first could say anything.
            if (type.SequenceEqual("IHDR"u8) && ++heads > 1 || type.SequenceEqual("PLTE"u8) && colours > 0 || clear && ++clears > 1) return null;
            // One colour, or the opacity of those in the palette. In what is longer something else could be hidden.
            if (clear && !(kind switch { 0 => length == 2, 2 => length == 6, 3 => length <= colours, _ => false })) return null;
            if (clear || type.SequenceEqual("IHDR"u8) || type.SequenceEqual("IDAT"u8)) result.Write(file.Slice(at, (int)length + 12));
            else if (type.SequenceEqual("PLTE"u8))
            {
                colours = length / 3;
                if (kind == 3) result.Write(file.Slice(at, (int)length + 12)); // otherwise it is only advice for old screens
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (length > 0) return null;
                result.Write(file.Slice(at, 12));
                return new(result.ToArray(), PhotoOutput.Png, deep);
            }
            else if ((type[0] & 0x20) == 0) return null; // nothing may be left out that is needed to show the picture
            at += 12 + (int)length;
        }
        return null;
    }
}
