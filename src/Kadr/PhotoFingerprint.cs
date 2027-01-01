using System.Globalization;
using System.Numerics;

namespace Kadr;

/// <summary>
/// A short sign by which a photo is known again when it comes a second time in another size or format, or worn by a messenger that compressed it. It says how light
/// and dark lie in the picture, not what is in it. Two photos of the same thing have different signs, and so has a photo that was turned or cropped by more than a little.
/// It is of no use for documents: two invoices on the same form have almost the same one, whatever is written on them.
/// </summary>
/// <param name="Bits">All of it, to store in a database.</param>
public readonly record struct PhotoFingerprint(ulong Bits)
{
    /// <summary>In how many of its 64 places another one differs. Up to 10 it is most likely the same photo; two that have nothing in common differ in about 32.</summary>
    public int DistanceTo(PhotoFingerprint other) => BitOperations.PopCount(Bits ^ other.Bits);

    /// <summary>Sixteen digits and letters, which <see cref="TryParse"/> reads.</summary>
    public override string ToString() => Bits.ToString("x16", CultureInfo.InvariantCulture);

    /// <summary>Reads what <see cref="ToString"/> wrote.</summary>
    public static bool TryParse(string? text, out PhotoFingerprint fingerprint)
    {
        // The framework would let zero characters pass at the end.
        var bits = 0ul;
        var read = text is { Length: 16 } && !text.Contains('\0') && ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bits);
        fingerprint = new(read ? bits : 0);
        return read;
    }
}
