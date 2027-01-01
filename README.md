# Kadr

[![NuGet](https://img.shields.io/nuget/v/Kadr)](https://www.nuget.org/packages/Kadr) [![CI](https://github.com/DamianTarnowski/kadr/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/DamianTarnowski/kadr/actions/workflows/ci.yml) [![Downloads](https://img.shields.io/nuget/dt/Kadr)](https://www.nuget.org/packages/Kadr) [![License](https://img.shields.io/badge/license-Apache--2.0-blue)](https://github.com/DamianTarnowski/kadr/blob/main/LICENSE)

**Pure C# image processing for photos uploaded by users.** .NET 10 and 11. No dependencies, no native libraries, no `unsafe` code. Works with NativeAOT.

*Kadr* is Polish for "frame". It makes the thumbnails of HomelabBlob, the author's own photo and file store, and is built into [SportRental](https://github.com/DamianTarnowski/SportRental), a platform for rentals whose code is public.

```
dotnet add package Kadr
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

**[Try it in your browser](https://damiantarnowski.github.io/kadr/)**: the whole library runs inside the page, as WebAssembly, and your photo stays on your device.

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

A whole page that takes a photo and shows it in three sizes is in [samples](https://github.com/DamianTarnowski/kadr/tree/main/samples).

## What to ask for

| | `PhotoRequest` |
|---|---|
| At most 300 kB, as good as fits | `Width = 1920, MaxOutputBytes = 300_000` |
| A square around whatever the photo is of | `Width = 400, Height = 400, Fit = PhotoFit.Smart` |
| A product in a white frame | `Width = 800, Height = 800, Fit = PhotoFit.Pad, Background = PhotoColor.White` |
| A logo in the corner | `Width = 1600, Overlay = logo` |
| Lossless for screenshots, lossy for photos | `Width = 1200, Output = PhotoOutput.Auto` |
| AVIF, a fifth to a quarter smaller than WebP and ten times slower to write | `Width = 480, Output = PhotoOutput.Avif` |
| A GIF as a small animated WebP | `Width = 480, KeepAnimation = true` |
| Only the metadata gone, and the picture untouched when it is upright and in sRGB | `Output = PhotoOutput.Jpeg, KeepEncoded = true` |
| A photo of an invoice, laid flat, white and easy to read | `Width = 2000, Document = new()` |

`Photo.ProcessMany` makes several sizes from one read of the photo, `Photo.Inspect` tells format, size, date and place without decoding it, and `PhotoResult.Done` also has an average colour for the time until the photo is there and a fingerprint by which it is known again. All of it with examples, scans in TIFF and advice for servers: [docs/guide.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/guide.md).

![A photo of an invoice on a table, yellow and in half shadow, and next to it the same invoice laid flat, on white paper](https://raw.githubusercontent.com/DamianTarnowski/kadr/main/docs/document.jpg)

*`Document`: the photo and what comes out, with nothing set by hand. The photo is drawn, so that the names on it are nobody's.*

## What it does not do

Drawing, text and filters are out of scope.

An animated GIF or WebP gives its first frame, or with `KeepAnimation` an animated WebP: smaller, cropped, padded or with a logo, as a photo would be. `PhotoLimits` has limits for the number of frames and for the pixels in all of them. An animated PNG or AVIF gives the still picture it carries for programs that do not animate.

Coming from ImageSharp, SkiaSharp or Magick.NET? [docs/moving.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/moving.md) shows what becomes what, and what will be different.

## Measured

A photo of 12 megapixels becomes a small file. Milliseconds on one thread, lower is better, on an AMD EPYC 7763 that GitHub lends to public projects, 1 January 2027, with every library used as its documentation advises:

| | Kadr | ImageSharp 3.1.12 | SkiaSharp | Magick.NET | NetVips | MagicScaler |
|---|---|---|---|---|---|---|
| To a WebP of 480 px | **53** | 132 | 65 | 125 | 95 | 68 |
| To a WebP of 1920 px | **348** | 1209 | 527 | 998 | 887 | 355 |
| To a JPEG of 480 px | **38** | 69 | 45 | 109 | 74 | 48 |
| To a JPEG of 1920 px | 126 | 193 | 246 | 737 | 557 | **89** |
| To an AVIF of 480 px, equally good by SSIM | **179** | – | – | 558 | 1163 | – |
| MB added to a published program | **0.7** | 2.0 | 12.4 | 39.7 | 18.0 | 2.3 |

Kadr and ImageSharp are C# alone, the others are native code or bring some. It is not first everywhere: MagicScaler makes a large JPEG in less time, Skia and MagicScaler need a little over half of our memory for a WebP of 1920 px, Skia reads JPEG faster on ARM, and libvips makes an AVIF about as fast as Kadr when it is asked for less effort. [docs/comparison.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/comparison.md) has all of it, also on ARM and a Mac, with what each library does to a bad file, and the program to repeat it. The single codecs are in [docs/speed.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/speed.md).

The programs were warm. The first photos after a start take longer, while .NET compiles the code.

At equal quality our lossy WebP files are smaller than those of libwebp 1.6.0 at its default setting: on 24 Kodak photos by 5.1% when quality is measured by SSIM and by 2.6% when by PSNR, on 13 other pictures by 2.7% (SSIM). Our JPEG files are 6% smaller than those of Skia (libjpeg-turbo) at the same SSIM, on the same photos at quality 80. From 90 on they keep colours at full resolution, as those of ImageMagick do, and are larger. Every pixel we read from JPEG, WebP, BMP and GIF is the same as in Skia.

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

It runs wherever .NET does on a little-endian processor, which is everywhere but on IBM mainframes, and works with trimming and NativeAOT: a whole native program that makes thumbnails takes 2.8 MB on Windows.

## Status

Kadr follows semantic versioning: what compiles and works with 1.0 does so with every 1.x. [docs/versions.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/versions.md) says what that covers, for example file sizes and stored fingerprints. It is young all the same: the first package came out in December 2026.

Every change is tested on Linux, Windows and macOS, on x64 and ARM. Packages are built and tested by [a workflow in this repository](https://github.com/DamianTarnowski/kadr/blob/main/.github/workflows/release.yml), and `gh attestation verify` shows for a package of [a release](https://github.com/DamianTarnowski/kadr/releases) from which commit it was built. Changes are in [CHANGELOG.md](https://github.com/DamianTarnowski/kadr/blob/main/CHANGELOG.md); how to report a file that breaks it, in [SECURITY.md](https://github.com/DamianTarnowski/kadr/blob/main/SECURITY.md).

Something wrong or missing? [Open an issue](https://github.com/DamianTarnowski/kadr/issues), or read [CONTRIBUTING.md](https://github.com/DamianTarnowski/kadr/blob/main/CONTRIBUTING.md) first.
