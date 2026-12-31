# Kadr

[![NuGet](https://img.shields.io/nuget/vpre/Kadr)](https://www.nuget.org/packages/Kadr) [![CI](https://github.com/DamianTarnowski/kadr/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/DamianTarnowski/kadr/actions/workflows/ci.yml) [![Downloads](https://img.shields.io/nuget/dt/Kadr)](https://www.nuget.org/packages/Kadr) [![License](https://img.shields.io/badge/license-Apache--2.0-blue)](https://github.com/DamianTarnowski/kadr/blob/main/LICENSE)

**Image processing for user uploads in pure C#.** Kadr targets .NET 10 and 11. It has no package or native dependencies and uses no `unsafe` code. It works with NativeAOT.

*Kadr* is Polish for "frame".

```sh
dotnet add package Kadr --prerelease
```

## Make a thumbnail

Pass the path to a photo as the first argument to this console application. Kadr reads the format from the file, applies EXIF orientation, removes metadata and writes WebP by default.

```csharp
using Kadr;

var bytes = await File.ReadAllBytesAsync(args[0]);
var result = Photo.Process(bytes, new PhotoRequest { Width = 480, Height = 480 });
if (result is PhotoResult.Done photo)
{
    await File.WriteAllBytesAsync("thumbnail" + photo.FileExtension, photo.Bytes);
    Console.WriteLine($"{photo.Width} × {photo.Height}, {photo.ContentType}");
}
else if (result is PhotoResult.Rejected no)
{
    Console.Error.WriteLine($"{no.Reason}: {no.Message}");
}
```

## Accept an upload in ASP.NET Core

For an ASP.NET Core endpoint that accepts the image itself as the request body, use the stream overload. A multipart form needs separate form handling.

```csharp
using Kadr;

var app = WebApplication.CreateBuilder(args).Build();
app.MapPost("/photo", async (HttpRequest request, CancellationToken ct) =>
{
    var result = await Photo.ProcessAsync(request.Body,
        new PhotoRequest { Width = 1200, Height = 1200 }, cancellationToken: ct);
    return result is PhotoResult.Done photo
        ? Results.File(photo.Bytes, photo.ContentType)
        : Results.BadRequest();
});
app.Run();
```

## Produce several sizes

```csharp
var results = Photo.ProcessMany(bytes, [
    new() { Width = 96, Height = 96, Fit = PhotoFit.Cover },
    new() { Width = 480 },
    new() { Width = 1920, MaxOutputBytes = 300_000 }
]);
```

Results follow the request order and can be rejected independently. Each successful result owns its byte array. A mix of thumbnails and document scans can reuse decoded pixels. A JPEG is read by rows, and a large ordinary output can cause a second read to limit peak memory.

## Choose a request

```csharp
// A square around the subject, or around a place you know.
var smart = new PhotoRequest { Width = 400, Height = 400, Fit = PhotoFit.Smart };
var focus = new PhotoRequest { Width = 400, Height = 400, Fit = PhotoFit.Cover, Focus = new(0.7, 0.3) };

// Let Kadr choose between lossy and lossless WebP, or keep animation.
var screen = new PhotoRequest { Width = 1200, Output = PhotoOutput.Auto };
var animated = new PhotoRequest { Width = 480, KeepAnimation = true };

// A tiny placeholder and a product in a white frame.
var tiny = new PhotoRequest { Width = 16, Quality = 50 };
var framed = new PhotoRequest { Width = 800, Height = 800, Fit = PhotoFit.Pad, Background = PhotoColor.White };

// Decode a logo once and reuse it across requests.
var logo = new PhotoOverlay(File.ReadAllBytes("logo.png")) { Size = 0.2, Opacity = 0.7 };
var marked = new PhotoRequest { Width = 1600, Overlay = logo };

// Keep compatible compressed JPEG data when the pixels can stay unchanged.
var stripped = new PhotoRequest { Output = PhotoOutput.Jpeg, Quality = 90, KeepEncoded = true };

// A picture already in memory, for example a page drawn by a PDF library.
var page = Photo.Process(new PhotoPixels(bgra, width, height, PhotoPixelFormat.Bgra), new() { Width = 800 });

// A placeholder colour and a similarity check against a stored PhotoFingerprint.
var style = $"background: {photo.AverageColor}; aspect-ratio: {photo.Width} / {photo.Height}";
var similar = photo.Fingerprint?.DistanceTo(stored) <= 10;
```

Call `Photo.Inspect(bytes)` to read the format, dimensions, orientation and page count without decoding the image. A fingerprint can help group similar photos. Different invoices on the same form can look almost identical. Keep document identifiers separate.

## Work with documents

```csharp
var scan = Photo.Process(bytes, new PhotoRequest
{
    Width = 2000, Height = 2000, Output = PhotoOutput.Jpeg,
    MaxOutputBytes = 150_000, Document = new()
});
```

When a page edge is uncertain, an application can show `Photo.FindSheet(bytes)` as an editable outline and pass the adjusted corners in `PhotoDocument.Sheet`. Use `Straighten = false` to keep the full frame. Retain the original when the completeness of a scan matters.

```csharp
// Reading TIFF is opt-in. The page index starts at zero.
if (Photo.Inspect(bytes) is { Format: PhotoFormat.Tiff } info)
{
    var limits = PhotoLimits.Default.Accepting(PhotoFormat.Tiff);
    for (var i = 0; i < info.Pages; i++)
    {
        var pageResult = Photo.Process(bytes, new() { Width = 1600, PageIndex = i }, limits);
        Console.WriteLine(pageResult);
    }
}
```

![A photo of an invoice on a table, yellow and in half shadow, and next to it the same invoice laid flat, on white paper](https://raw.githubusercontent.com/DamianTarnowski/kadr/main/docs/document.jpg)

*A synthetic invoice before and after processing with the default document settings.*

Set `Document = new() { Upright = true }` to rotate a sideways or upside-down scan. When Kadr cannot tell which way the text runs, it leaves the orientation unchanged. `photo.Turned` reports the clockwise rotation in degrees.

## What Kadr handles

- **Checks first.** Format, file size and pixel count are read before any decoder runs. Only JPEG, PNG, WebP, AVIF, GIF and BMP get through, and TIFF when you ask for it; the declared content type is ignored.
- **One call.** Applies EXIF orientation, converts colours to sRGB, crops, resizes, removes metadata and saves as WebP (lossy or lossless), JPEG or PNG.
- **A bad file is a result, not an exception.**

An animated GIF or WebP gives its first frame, or with `KeepAnimation` an animated WebP: smaller, cropped, padded or with a logo, as a photo would be. `PhotoLimits` has limits for the number of frames and for the pixels in all of them. An animated PNG or AVIF gives the still picture it carries for programs that do not animate. Drawing, text and filters are out of scope.

Coming from ImageSharp or SkiaSharp? [docs/moving.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/moving.md) shows what becomes what, and what will be different.

## Measured

Milliseconds on one thread, Kadr / ImageSharp 3.1.12. Lower is better. The Xeon was busy with other work, so there it is processor time. The programs were warm: the first dozen photos after a start take two to four times as much, while .NET compiles the code.

| | Apple M2 | Xeon E5-2660 v2 (2013) |
|---|---|---|
| JPEG 12 Mpx to a WebP of 480 px | **43** / 276 | **163** / 491 |
| JPEG 12 Mpx to a WebP of 1920 px | **255** / 1759 | **647** / 2470 |
| JPEG 12 Mpx to a JPEG of 1920 px | **106** / 235 | **289** / 523 |
| JPEG 12 Mpx, read | **49** / 95 | **144** / 261 |
| PNG 0.4 Mpx, write | **20** / 81 | **170** / 194 |
| JPEG 0.4 Mpx, write | **4** / 6 | 11 / 11 |

On the 24 Kodak images the lossy WebP encoder produced 5.1% fewer bytes than default libwebp 1.6.0 at matched SSIM and 2.6% fewer at matched PSNR. On a second set of 13 images it produced 2.7% fewer bytes at matched SSIM. On Kodak, JPEG output was about 6% smaller than Skia (libjpeg-turbo) at matched quality. These are measurements on these samples. See the [method, quality curves and decoder comparisons](https://github.com/DamianTarnowski/kadr/blob/main/docs/roadmap.md).

Skia reads most formats faster on ARM. Results depend on the input, processor and encoder settings.

## Formats

All of it is in this repository, written from the specifications.

| | Read | Write |
|---|---|---|
| JPEG (baseline and progressive, grey, colour and CMYK) | yes | baseline, in colour |
| PNG | yes | yes |
| WebP, lossy and lossless, animated as well | yes | yes |
| AVIF, in 8, 10 and 12 bits, also as a grid | yes | – |
| GIF, animated as well, and BMP | yes | – |
| TIFF, when asked for: 1 to 16 bits, grey, palette, RGB, CMYK, strips and tiles, several pages; unpacked, PackBits, LZW, Deflate, fax (group 3 and 4), JPEG | yes | – |
| Colour profiles: ICC with curves or with tables (print), `cICP`, `gAMA` | yes | everything is saved as sRGB |

**HEIC**, in which iPhones keep photos, is recognised and refused as `NotSupported`, because its codec is covered by patents that are licensed for a fee. Web applications rarely meet it: when an upload field accepts only `image/jpeg,image/png,image/webp`, an iPhone or iPad turns the photo into a JPEG by itself.

**HDR** photos that phones save as JPEG are read as the ordinary picture they hold for other programs. A PNG or AVIF in HDR colours (PQ or HLG) is made darker where it is too bright for an ordinary screen, with the rest left as it is.

It runs wherever .NET does, and works with trimming and NativeAOT: a whole native program that makes thumbnails takes 2.8 MB on Windows.

## Status

Kadr is in preview. The API can change before 1.0. [CI](https://github.com/DamianTarnowski/kadr/actions/workflows/ci.yml) tests .NET 10 and 11 on Linux x64 and ARM64, and on Windows x64. The [macOS job](https://github.com/DamianTarnowski/kadr/actions/workflows/macos.yml) runs separately. The [release workflow](https://github.com/DamianTarnowski/kadr/blob/main/.github/workflows/release.yml) uses the package tested in CI. For a build with provenance, verify the original release asset with `gh attestation verify <file.nupkg> --repo DamianTarnowski/kadr`.

See the [changelog](https://github.com/DamianTarnowski/kadr/blob/main/CHANGELOG.md) for API changes and the [reporting guide](https://github.com/DamianTarnowski/kadr/blob/main/SECURITY.md) for problems with input files.
