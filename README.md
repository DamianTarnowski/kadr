# Kadr

Safe handling of user-uploaded photos for .NET 10 and 11. *Kadr* is Polish for "frame".

```csharp
var result = Photo.Process(bytes, new PhotoRequest { Width = 480, Height = 480 });

if (result is PhotoResult.Done photo) await Save(photo.Bytes, photo.ContentType);
else if (result is PhotoResult.Rejected no) log.LogWarning("{Reason}: {Message}", no.Reason, no.Message);
```

- **Checks first.** Format, file size and pixel count are read in managed code before any decoder runs. Only JPEG, PNG, WebP, GIF and BMP get through; the declared content type is ignored.
- **One call.** Applies EXIF orientation, converts colours to sRGB, crops, resizes, removes metadata and saves as WebP, JPEG or PNG.
- **A bad file is a result, not an exception.**

Animated files give their first frame. Drawing, text, filters and TIFF are out of scope.

The goal is no native dependencies. Header checks, orientation, crop, resize and PNG are managed C# without `unsafe`. The other codecs still come from [SkiaSharp](https://github.com/mono/SkiaSharp) (MIT) and will be replaced one by one.

Status: early development, not published.
