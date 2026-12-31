// Compiled in an empty directory against the package, without a project reference.
using Kadr;

static PhotoResult.Done Done(PhotoResult result) =>
    result as PhotoResult.Done ?? throw new InvalidOperationException(result.ToString());

static void Check(bool success, string reason)
{
    if (!success) throw new InvalidOperationException(reason);
}

var icon = File.ReadAllBytes(args[0]);
var avif = File.ReadAllBytes(args[1]);
var requests = new PhotoRequest[]
{
    new() { Width = 48, Height = 48, Fit = PhotoFit.Cover },
    new() { Width = 64, Output = PhotoOutput.Jpeg, Quality = 85 },
    new() { Width = 32, Output = PhotoOutput.Png, Document = new() { Upright = true } },
};
var outputs = Photo.ProcessMany(icon, requests);
Check(outputs.Count == 3, "Missing output");
foreach (var result in outputs)
{
    var photo = Done(result);
    var info = Photo.Inspect(photo.Bytes);
    Check(info is not null && (info.Width, info.Height) == (photo.Width, photo.Height), "Inconsistent dimensions");
    Check(photo.Source.Format == PhotoFormat.Png && photo.Width <= 64, "Unexpected source or width");
}
Check(PhotoHeader.DetectFormat(Done(outputs[0]).Bytes) == PhotoFormat.WebP, "WebP output");
Check(Done(outputs[0]).FileExtension == ".webp", "File extension");
Check(PhotoHeader.DetectFormat(Done(outputs[1]).Bytes) == PhotoFormat.Jpeg, "JPEG output");
Check(PhotoHeader.DetectFormat(Done(outputs[2]).Bytes) == PhotoFormat.Png, "PNG output");
using var stream = new MemoryStream(avif);
var decoded = Done(Photo.ProcessAsync(stream, new() { Width = 48 }).GetAwaiter().GetResult());
Check(decoded.Source.Format == PhotoFormat.Avif && decoded.Width <= 48, "AVIF resources");
var raw = new PhotoPixels([255, 0, 0, 0, 0, 255], 2, 1, PhotoPixelFormat.Rgb);
var png = Done(Photo.Process(raw, new() { Output = PhotoOutput.Png }));
Check(png.AverageColor == new PhotoColor(128, 0, 128), "Average colour");
var keep = new PhotoRequest { KeepEncoded = true, Output = PhotoOutput.Png };
var pair = Photo.ProcessMany(png.Bytes, [keep, keep]);
Check(!ReferenceEquals(Done(pair[0]).Bytes, Done(pair[1]).Bytes), "Shared mutable outputs");
Check(Photo.Process(icon, new(), new PhotoLimits { MaxPixels = 1 }) is PhotoResult.Rejected { Reason: PhotoRejection.TooLarge }, "Pixel limit");
Console.WriteLine($"Kadr package passed on {Environment.Version} ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}).");
