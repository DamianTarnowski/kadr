# Kadr

Safe handling of user-uploaded photos for .NET 10 and 11. *Kadr* is Polish for "frame".

```csharp
var result = Photo.Process(bytes, new PhotoRequest { Width = 480, Height = 480 });

if (result is PhotoResult.Done photo) await Save(photo.Bytes, photo.ContentType);
else if (result is PhotoResult.Rejected no) log.LogWarning("{Reason}: {Message}", no.Reason, no.Message);
```

- **Checks first.** Format, file size and pixel count are read before any decoder runs. Only JPEG, PNG, WebP, GIF and BMP get through; the declared content type is ignored.
- **One call.** Applies EXIF orientation, converts colours to sRGB, crops, resizes, removes metadata and saves as WebP (lossy or lossless), JPEG or PNG.
- **A bad file is a result, not an exception.**

An animated GIF or WebP gives its first frame, an animated PNG the still picture it carries for programs that do not animate. Drawing, text, filters and TIFF are out of scope.

## How much of it is ours

The goal is plain C# with no native dependencies and no `unsafe`.

| | Read | Write |
|---|---|---|
| PNG | Kadr | Kadr |
| JPEG | Kadr | Kadr |
| WebP, lossless | Kadr | Kadr |
| WebP, lossy | Kadr | SkiaSharp |
| GIF, BMP | Kadr | – |
| ICC profiles with primaries and curves | Kadr | – |
| ICC profiles with tables (CMYK and other print profiles) | SkiaSharp | – |

Header checks, orientation, crop and resize are ours too. [SkiaSharp](https://github.com/mono/SkiaSharp) (MIT) fills the gaps until the last codec is replaced. The order of work and all measurements, good and bad, are in [docs/roadmap.md](docs/roadmap.md).

## Status

Early development. No package on NuGet yet, and the API may change.
