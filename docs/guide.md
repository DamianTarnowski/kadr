# Guide

One call says what should come out. It gives back `PhotoResult.Done` with the finished file, or `PhotoResult.Rejected` with a reason. `bytes` below is the file as it came, `photo` a `PhotoResult.Done`.

## What to ask for

```csharp
// At most 300 kB: as good as fits, or a little less where trying again would take time.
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

// Without the place where it was taken and all other metadata. A JPEG that is upright and in sRGB loses nothing, all else is saved anew. For a WebP or PNG name that as the output.
new PhotoRequest { Output = PhotoOutput.Jpeg, Quality = 90, KeepEncoded = true }

// About a hundred bytes to show blurred while the photo loads: "data:image/webp;base64," + Convert.ToBase64String(photo.Bytes)
new PhotoRequest { Width = 16, Quality = 50 }
```

## Several sizes

```csharp
// From one read of the photo, faster than one after another. Each result is finished or refused on its own; a request that makes no sense is an exception before any work.
var results = Photo.ProcessMany(bytes, [new() { Width = 96, Height = 96, Fit = PhotoFit.Cover }, new() { Width = 480 }, new() { Width = 1920 }]);
```

## Documents and scans

```csharp
// A photo of an invoice: the sheet is found, laid flat, made white and saved in at most 150 kB.
new PhotoRequest { Width = 2000, Height = 2000, Output = PhotoOutput.Jpeg, MaxOutputBytes = 150_000, Document = new() }

// A page photographed sideways or upside down is also turned so that its print can be read. When that is not clear it stays as it was.
new PhotoRequest { Width = 2000, Document = new() { Upright = true } }

// The corners of the sheet, for a person to correct before they go into PhotoDocument.Sheet.
PhotoSheet? sheet = Photo.FindSheet(bytes);

// Scans and faxes in TIFF, up to 50 pages. Browsers do not show TIFF, so it is let in only when asked for. A small file can have thousands of large pages: one call reads up to
// PhotoLimits.MaxTotalPagePixels of them, 114 pages of A4 at 300 dpi, and refuses the rest as TooManyPages: ask for those in another call.
var limits = PhotoLimits.Default.Accepting(PhotoFormats.Tiff);
var pages = Photo.ProcessMany(bytes, [.. Enumerable.Range(0, Math.Min(Photo.Inspect(bytes)?.Pages ?? 1, 50)).Select(i => new PhotoRequest { Width = 1600, PageIndex = i })], limits);

// A page that a PDF library has drawn, straight from its memory.
var page = Photo.Process(new PhotoPixels(bgra, width, height, PhotoPixelFormat.Bgra), new PhotoRequest { Width = 800 });
```

## About a photo

```csharp
// What the file says, without decoding it: format, size as people see it, pages, transparency, frames, when and where the photo was taken.
PhotoInfo? info = Photo.Inspect(bytes);

// Something to show in its place until it loads.
var style = $"background: {photo.AverageColor}; aspect-ratio: {photo.Width} / {photo.Height}";

// Most likely the same photo again, even if a messenger made it smaller. Compare results that were cropped and framed alike, best not at all.
// Two invoices on the same form can look the same as well.
var again = photo.Fingerprint?.DistanceTo(stored) <= 10;
```

A fingerprint goes into a database as `unchecked((long?)photo.Fingerprint?.Bits)`, for which every one has a type, and comes back as `new PhotoFingerprint(unchecked((ulong)number))`. A picture of one colour has none. In JSON use its `ToString()`, sixteen characters that `PhotoFingerprint.TryParse` reads: JavaScript would round the number.

## When a photo is refused

```csharp
var text = result switch
{
    PhotoResult.Done => "Saved.",
    PhotoResult.Rejected { Reason: PhotoRejection.NotSupported } => "Please send it as a JPEG.", // HEIC and others that are known but not read
    PhotoResult.Rejected { Reason: PhotoRejection.TooLarge or PhotoRejection.TooManyBytes } => "This photo is too large.",
    PhotoResult.Rejected { Reason: PhotoRejection.OutputTooLarge or PhotoRejection.CropOutside } => "We asked for something that this photo cannot give.",
    _ => "This is not a photo we can read."
};
```

`Message` says the same for programmers, in English, and its words may change. `OutputTooLarge` and `CropOutside` are about what was asked for and not about the photo.

The limits are in `PhotoLimits`: 30 MB, 64 million pixels and 16,384 pixels to a side unless you change them. They and a `PhotoRequest` can also come from the settings of an application:

```csharp
// "Photos": { "MaxBytes": 10000000, "Formats": "Jpeg, Png" }
var limits = builder.Configuration.GetSection("Photos").Get<PhotoLimits>();
```

Write the formats as one text. A list, `["Jpeg", "Png"]`, is something that .NET passes over here without a word, and then the usual formats are let in.

## On a server

- A photo keeps one thread busy, and nothing inside Kadr starts another. So let through no more photos at once than there are processors, as [the sample](../samples/PhotoUpload/Program.cs) does, and no more than fit in memory: `PhotoLimits.MaxPixels` says what one may take.
- `MaxOutputBytes` and the number of results are work as well. When sizes, crops or their number come from outside, check them first: a width of zero is a mistake in the program, and throws.
- Do not return a `PhotoResult` from an endpoint as it is. In JSON it would be empty, or carry the whole file as text. Return the address and what the page needs.
- Set a limit for the size of the request as well. `ProcessAsync` stops reading a stream one byte after `MaxBytes`, but the server in front of it may have taken the whole file by then.
- Store the result under a new name, never under the one that came with the file.
- If you keep originals, keep them where nobody can download them: they still hold the place where they were taken.
- .NET keeps memory it no longer needs until it is worth collecting, and pictures are large. Where memory is short, tell it to hold on to less, in a file `runtimeconfig.template.json` next to your project file: `{ "configProperties": { "System.GC.ConserveMemory": 5 } }`. Four photos of 12 megapixels at a time, each to a WebP 1920 px high, then took 170 MB as the highest of the whole process in place of 320 to 370, and about the same time. 9 saved no more and took 15% more processor time. The setting is [one of .NET](https://learn.microsoft.com/dotnet/core/runtime-config/garbage-collector#conserve-memory) and holds for the whole application, so measure yours.
- The first photos after a start take longer, while .NET compiles the code. If that matters, let the application make one thumbnail before it takes requests, or publish it with NativeAOT.
