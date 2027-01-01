namespace Kadr.Compare;

public enum Format { Jpeg, WebP, Avif, WebPLossless, Png }

/// <summary>One library, used the way its own documentation advises. Each file next to this one is also a complete example of that library.</summary>
public interface ILibrary
{
    /// <summary>Turns off the library's own threads, where it has a setting for them.</summary>
    void OneThread();

    /// <summary>
    /// The photo inside a square of the given side (0 keeps its size), upright, in sRGB, without metadata. Throws when the library refuses the photo,
    /// <see cref="NotSupportedException"/> when it cannot write the format.
    /// </summary>
    byte[] Make(byte[] photo, int side, Format format, int quality);

    /// <summary>The same in several sizes as WebP, the largest first, from one read of the photo where the library allows it.</summary>
    byte[][] MakeMany(byte[] photo, int[] sides, int quality);

    /// <summary>The shortest code that makes a JPEG thumbnail, with nothing set that does not have to be: this shows what the library does by default.</summary>
    byte[] Shortest(byte[] photo);
}
