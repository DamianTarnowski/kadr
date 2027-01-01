namespace Kadr.Compare;

public sealed class WithKadr : ILibrary
{
    public void OneThread() { } // it never uses more

    public byte[] Make(byte[] photo, int side, Format format, int quality) => Bytes(Photo.Process(photo, Request(side, format, quality)));

    public byte[][] MakeMany(byte[] photo, int[] sides, int quality) =>
        [.. Photo.ProcessMany(photo, [.. sides.Select(side => Request(side, Format.WebP, quality))]).Select(Bytes)];

    public byte[] Shortest(byte[] photo) => Bytes(Photo.Process(photo, new PhotoRequest { Width = 480, Height = 480, Output = PhotoOutput.Jpeg }));

    private static PhotoRequest Request(int side, Format format, int quality) => new()
    {
        Width = side == 0 ? null : side,
        Height = side == 0 ? null : side,
        Quality = quality,
        Output = format switch
        {
            Format.Jpeg => PhotoOutput.Jpeg,
            Format.WebP => PhotoOutput.WebP,
            Format.WebPLossless => PhotoOutput.WebPLossless,
            Format.Avif => PhotoOutput.Avif,
            _ => PhotoOutput.Png,
        },
    };

    private static byte[] Bytes(PhotoResult result) => result is PhotoResult.Done done ? done.Bytes
        : throw new InvalidDataException(result is PhotoResult.Rejected no ? $"{no.Reason}: {no.Message}" : "");
}
