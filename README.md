# Kadr

[![NuGet](https://img.shields.io/nuget/vpre/Kadr)](https://www.nuget.org/packages/Kadr) [![CI](https://github.com/DamianTarnowski/kadr/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/DamianTarnowski/kadr/actions/workflows/ci.yml) [![Downloads](https://img.shields.io/nuget/dt/Kadr)](https://www.nuget.org/packages/Kadr) [![License](https://img.shields.io/badge/license-Apache--2.0-blue)](https://github.com/DamianTarnowski/kadr/blob/main/LICENSE)

**Pure C# image processing for photos uploaded by users.** .NET 10 and 11. No dependencies, no native libraries, no `unsafe` code. Works with NativeAOT.

*Kadr* is Polish for "frame".

```
dotnet add package Kadr --prerelease
```

```csharp
using Kadr;

var result = Photo.Process(File.ReadAllBytes("photo.jpg"), new PhotoRequest { Width = 480, Height = 480 });

if (result is PhotoResult.Done photo) File.WriteAllBytes("thumbnail" + photo.FileExtension, photo.Bytes);
else if (result is PhotoResult.Rejected no) Console.WriteLine($"{no.Reason}: {no.Message}");
```

- **Checks first.** Format, file size and pixel count are read before any decoder runs. Only JPEG, PNG, WebP, AVIF, GIF and BMP get through, and TIFF when you ask for it; the declared content type is ignored.
- **One call.** Applies EXIF orientation, converts colours to sRGB, crops, resizes, removes metadata and saves as WebP (lossy or lossless), AVIF, JPEG or PNG.
- **A bad file is a result, not an exception.**

## An upload in ASP.NET Core

```csharp
// What the browser says about the file does not matter, only what is in it. As for every form, the application needs app.UseAntiforgery().
app.MapPost("/photo", async (IFormFile file, CancellationToken ct) =>
{
    await using var stream = file.OpenReadStream();
    var result = await Photo.ProcessAsync(stream, new PhotoRequest { Width = 1200 }, cancellationToken: ct);
    return result is PhotoResult.Done photo ? Results.File(photo.Bytes, photo.ContentType) : Results.BadRequest();
});
```

## Several sizes

```csharp
// From one read of the photo, faster than one after another. Each result is finished or refused on its own.
var results = Photo.ProcessMany(bytes, [new() { Width = 96, Height = 96, Fit = PhotoFit.Cover }, new() { Width = 480 }, new() { Width = 1920 }]);
```

## What to ask for

```csharp
// The best quality that fits in 300 kB.
new PhotoRequest { Width = 1920, MaxOutputBytes = 300_000 }

// A square around whatever the photo is of, or around a place that you know.
new PhotoRequest { Width = 400, Height = 400, Fit = PhotoFit.Smart }
new PhotoRequest { Width = 400, Height = 400, Fit = PhotoFit.Cover, Focus = new(0.7, 0.3) }

// A product in a white frame.
new PhotoRequest { Width = 800, Height = 800, Fit = PhotoFit.Pad, Background = PhotoColor.White }

// A logo in the lower right corner. The overlay is decoded once; keep it for all photos.
var logo = new PhotoOverlay(File.ReadAllBytes("logo.png")) { Size = 0.2, Opacity = 0.7 };
new PhotoRequest { Width = 1600, Overlay = logo }

// Lossless WebP for screenshots and drawings, lossy for photos.
new PhotoRequest { Width = 1200, Output = PhotoOutput.Auto }

// AVIF: a fifth to a quarter smaller than WebP for a photo, but ten times slower to write. Worth it for what is written once and read often.
new PhotoRequest { Width = 480, Output = PhotoOutput.Avif }

// An animated GIF as a small animated WebP. Without KeepAnimation the result is its first frame.
new PhotoRequest { Width = 480, KeepAnimation = true }

// Without the place where it was taken and all other metadata. A photo that is upright and in sRGB loses nothing, others are saved anew.
new PhotoRequest { Output = PhotoOutput.Jpeg, Quality = 90, KeepEncoded = true }

// About a hundred bytes to show blurred while the photo loads: "data:image/webp;base64," + Convert.ToBase64String(photo.Bytes)
new PhotoRequest { Width = 16, Quality = 50 }
```

## Documents and scans

```csharp
// A photo of an invoice: the sheet is found, laid flat, made white and saved in at most 150 kB.
new PhotoRequest { Width = 2000, Height = 2000, Output = PhotoOutput.Jpeg, MaxOutputBytes = 150_000, Document = new() }

// A page photographed sideways or upside down is also turned so that its print can be read. When that is not clear it stays as it was.
new PhotoRequest { Width = 2000, Document = new() { Upright = true } }

// The corners of the sheet, for a person to correct before they go into PhotoDocument.Sheet.
PhotoSheet? sheet = Photo.FindSheet(bytes);

// Scans and faxes in TIFF, up to 50 pages. Browsers do not show TIFF, so it is let in only when asked for. A small file can have thousands of large pages, so set a limit.
var limits = PhotoLimits.Default.Accepting(PhotoFormat.Tiff);
var pages = Photo.ProcessMany(bytes, [.. Enumerable.Range(0, Math.Min(Photo.Inspect(bytes)?.Pages ?? 1, 50)).Select(i => new PhotoRequest { Width = 1600, PageIndex = i })], limits);

// A page that a PDF library has drawn, straight from its memory.
var page = Photo.Process(new PhotoPixels(bgra, width, height, PhotoPixelFormat.Bgra), new PhotoRequest { Width = 800 });
```

![A photo of an invoice on a table, yellow and in half shadow, and next to it the same invoice laid flat, on white paper](https://raw.githubusercontent.com/DamianTarnowski/kadr/main/docs/document.jpg)

*`Document`: the photo and what comes out, with nothing set by hand. The photo is drawn, so that the names on it are nobody's.*

## About a photo

```csharp
// What the file says, without decoding it: format, size as people see it, pages, transparency, frames, when and where the photo was taken.
PhotoInfo? info = Photo.Inspect(bytes);

// Something to show in its place until it loads.
var style = $"background: {photo.AverageColor}; aspect-ratio: {photo.Width} / {photo.Height}";

// The same photo again, even if a messenger made it smaller. Store photo.Fingerprint.Bits. Two invoices on the same form can look the same as well.
var again = photo.Fingerprint?.DistanceTo(stored) <= 10;
```

## What it does not do

Drawing, text and filters are out of scope.

An animated GIF or WebP gives its first frame, or with `KeepAnimation` an animated WebP: smaller, cropped, padded or with a logo, as a photo would be. `PhotoLimits` has limits for the number of frames and for the pixels in all of them. An animated PNG or AVIF gives the still picture it carries for programs that do not animate.

Coming from ImageSharp or SkiaSharp? [docs/moving.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/moving.md) shows what becomes what, and what will be different.

## Measured

Milliseconds on one thread, Kadr / ImageSharp 3.1.12. Lower is better. The Xeon was busy with other work, so there it is processor time. The programs were warm: the first dozen photos after a start take two to four times as much, while .NET compiles the code.

| | Apple M2 | Xeon E5-2660 v2 (2013) |
|---|---|---|
| JPEG 12 Mpx to a WebP of 480 px | **43** / 276 | **163** / 491 |
| JPEG 12 Mpx to a WebP of 1920 px | **255** / 1759 | **647** / 2470 |
| JPEG 12 Mpx to a JPEG of 1920 px | **106** / 235 | **289** / 523 |
| JPEG 12 Mpx, read | **49** / 95 | **144** / 261 |
| PNG 12 Mpx, read | **112** / 242 | **238** / 515 |
| PNG 0.4 Mpx, write | **13** / 81 | **36** / 203 |
| JPEG 0.4 Mpx, write | **4** / 6 | 11 / 11 |

At equal quality our lossy WebP files are smaller than those of libwebp 1.6.0 at its default setting: on 24 Kodak photos by 5.1% when quality is measured by SSIM and by 2.6% when by PSNR, on 13 other pictures by 2.7% (SSIM). At equal quality our JPEG files are 6% smaller than those of Skia (libjpeg-turbo), on the same photos. Every pixel we read from JPEG, WebP, BMP and GIF is the same as in Skia.

It is not first everywhere: Skia, which is native code, reads JPEG and lossy WebP faster on ARM. All the numbers, for better and for worse, are in [docs/roadmap.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/roadmap.md).

## Formats

All of it is in this repository, written from the specifications.

| | Read | Write |
|---|---|---|
| JPEG (baseline and progressive, grey, colour and CMYK) | yes | baseline, in colour |
| PNG | yes | yes |
| WebP, lossy and lossless, animated as well | yes | yes |
| AVIF, in 8, 10 and 12 bits, also as a grid | yes | in 8 bits, lossy, colours at half resolution, with transparency |
| GIF, animated as well, and BMP | yes | – |
| TIFF, when asked for: 1 to 16 bits, grey, palette, RGB, CMYK, strips and tiles, several pages; unpacked, PackBits, LZW, Deflate, fax (group 3 and 4), JPEG | yes | – |
| Colour profiles: ICC with curves or with tables (print), `cICP`, `gAMA` | yes | everything is saved as sRGB |

**HEIC**, in which iPhones keep photos, is recognised and refused as `NotSupported`, because its codec is covered by patents that are licensed for a fee. Web applications rarely meet it: when an upload field accepts only `image/jpeg,image/png,image/webp`, an iPhone or iPad turns the photo into a JPEG by itself.

**HDR** photos that phones save as JPEG are read as the ordinary picture they hold for other programs. A PNG or AVIF in HDR colours (PQ or HLG) is made darker where it is too bright for an ordinary screen, with the rest left as it is.

It runs wherever .NET does, and works with trimming and NativeAOT: a whole native program that makes thumbnails takes 2.8 MB on Windows.

## Status

A preview: it works in one application in production so far, and the API may still change. Every change is tested on Linux, Windows and macOS, on x64 and ARM. Packages are built and sent by [a workflow in this repository](https://github.com/DamianTarnowski/kadr/blob/main/.github/workflows/release.yml), and `gh attestation verify` shows for a package of [a release](https://github.com/DamianTarnowski/kadr/releases) from which commit it was built. Changes are in [CHANGELOG.md](https://github.com/DamianTarnowski/kadr/blob/main/CHANGELOG.md); how to report a file that breaks it, in [SECURITY.md](https://github.com/DamianTarnowski/kadr/blob/main/SECURITY.md).
