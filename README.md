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

## Nothing underneath

Plain C#: no packages, no native libraries and no `unsafe`. All of it is in this repository.

| | Read | Write |
|---|---|---|
| JPEG (baseline and progressive, grey, colour and CMYK) | yes | baseline, in colour |
| PNG | yes | yes |
| WebP, lossy and lossless | yes | yes |
| GIF, BMP | yes | – |
| Colour profiles: ICC with curves or with tables (print), `cICP`, `gAMA` | yes | everything is saved as sRGB |

It runs wherever .NET does, and works with trimming and NativeAOT: a whole native program that makes thumbnails takes 1.7 MB on Windows. How it compares with ImageSharp and Skia, for better and for worse, is measured in [docs/roadmap.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/roadmap.md).

## Status

Early development. No package on NuGet yet, and the API may change.
