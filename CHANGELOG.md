# Changelog

## 1.0.2 (2027-01-02)

- The library is that of 1.0.1, built again. The entry of 1.0.1 under Releases on GitHub was deleted by mistake, and GitHub does not let one be opened twice for the same tag. The package of 1.0.1 on nuget.org, its tag and its attestation are as they were.

## 1.0.1 (2027-01-01)

- ImageSharp 3.1 can read all WebP files that Kadr writes. It refused about half of those with transparency or with several frames: when a lossy picture in them has an odd length, it does not step over the byte that follows. Files of libwebp never have one, and now ours do not either. They are as long as before, and the picture is the same. Browsers, libwebp and Skia could read the older files too.

## 1.0.0 (2027-01-01)

The first version with a promise: code that compiles and works with 1.0 does so with every 1.x. [docs/versions.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/versions.md) says what that covers and what may still change.

What Kadr does, in C# only, without dependencies and without `unsafe`, on .NET 10 and 11 and in NativeAOT:

- It takes a photo from a stranger, checks its format, size and number of pixels before a decoder runs, turns it upright, crops and shrinks it, leaves the metadata out and saves it as WebP, AVIF, JPEG or PNG. A bad file is a result with a reason, not an exception.
- It reads JPEG, PNG, WebP, AVIF, GIF and BMP, and TIFF when asked to.
- It keeps animations as WebP, keeps a file under the size that you name, and makes several sizes from one read.
- It finds a sheet of paper in a photo, lays it flat and evens out the light.

The library is that of 0.1.0-preview.7, and no longer needs `--prerelease`. Coming from an older preview? What has to change in your code is marked in [the changelog](https://github.com/DamianTarnowski/kadr/blob/main/CHANGELOG.md).

## 0.1.0-preview.7 (2027-01-01)

AVIF files, written by our own encoder.

- `PhotoOutput.Avif` is new: 8 bits, lossy, with transparency. At the same quality a photo is about a fifth smaller than as a lossy WebP, a large one a quarter. The same `Quality` looks about the same in both formats, and `MaxOutputBytes` works as for WebP.
- It is slow: writing a picture of 480 px takes 0.13 to 0.17 s on one thread of a laptop, about ten times as long as a WebP, and one of 12 megapixels 4 to 6 s. With reading and shrinking a photo of 12 megapixels, 480 px took 0.16 to 0.23 s on three machines of GitHub, three to five times as long as a WebP. It is for pictures that are written once and read often. Above 2 megapixels the work has a limit, whatever is in the picture: 12 megapixels of the worst noise we found take 39 s in place of 137 on a Xeon from 2013, where photos take 17 to 18. The limit is counted and not timed, so the same picture always gives the same file.
- For a screenshot full of text `WebPLossless` or `Auto` is still the choice: it is smaller and exact.
- `KeepAnimation` does not go with it, and `KeepEncoded` has no effect on AVIF.
- The library grows by 75 KB.
- The first photo after a program starts takes about a third less processor time, because .NET has less code to compile, and the first 18 photos to WebP 40% less.
- Small pictures from large JPEG photos are made in up to a fifth less time: coefficients that a smaller picture does not need are skipped several at a time. Every byte of the results stays the same.
- [docs/comparison.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/comparison.md): Kadr beside ImageSharp, SkiaSharp, Magick.NET, NetVips and MagicScaler, with speed, memory, file size, what happens to a bad file, and where another library is the better choice. One command repeats it. The older tables were too hard on ImageSharp and have been [measured again](https://github.com/DamianTarnowski/kadr/blob/main/docs/speed.md).
- Lossless WebP of pages with photos in them is smaller: by 6% on average on eleven test pages, by 26% for a screenshot of 1920×1080 with one photo, and it mostly takes less time to write. Letters and photos in one picture are now each written the way that suits them. Pictures of up to 256 colours, pages with the same photo more than once and nearly all photos alone are written as before.
- Less memory for photos that have to be turned, as most upright ones from phones do: 119 MB in place of 205 to 231 as the highest of the whole process for three WebP files from one photo of 12 megapixels. Saving a JPEG takes a quarter fewer new arrays. Every byte of the files stays the same. How to [halve what .NET holds on to](https://github.com/DamianTarnowski/kadr/blob/main/docs/guide.md#on-a-server) is in the guide.
- A TIFF with thousands of pages: its list of pages is read once for a call and not several times for every page. 1000 pages out of 10,000 small ones take 0.9 s in place of 6.
- `PhotoLimits.MaxTotalPagePixels` is new: most pixels in all pages of a TIFF that one call reads, 1000 million by default, enough for 114 pages of A4 at 300 dpi. A page that no longer fits is refused with the new `PhotoRejection.TooManyPages` and can be asked for in another call; one that is larger than the limit by itself is `TooLarge`. A page that is refused before it is read, for a crop outside of it for example, does not count.
- A fax of group 3 with damaged rows is read: such a row is replaced by the one before it, up to one row in twenty and five together. It was refused as a whole.
- A fax with 204 columns and 98 rows to the inch no longer comes out flat. Every row counts twice, in `Photo.Inspect`, crops and limits as well.
- Saving a PNG takes 1 MB less memory, and a thumbnail of 128 px is written about an eighth faster. The files are the same to the byte.
- `MaxOutputBytes` refuses fewer small WebP and JPEG files. Now and then a file is a few bytes smaller at a quality just above `MinQuality` than at the lowest one, so when that is hardly too large, some others are tried as well. That is done for files of up to 8 kB.

The public API was reviewed before 1.0, in which it will be kept.

- **To change in your code:** `PhotoLimits.Formats` and `Accepting` take the new `PhotoFormats`, of which several are joined: `Formats = PhotoFormats.Jpeg | PhotoFormats.Png`, `PhotoLimits.Default.Accepting(PhotoFormats.Tiff)`. Limits are now equal when they say the same, cannot be changed through a set that was passed in, and can be narrowed in a file with settings: `"Formats": "Jpeg, Png"`. A list there was added to the formats that are let in by default, and nothing said so. Limits that you keep as JSON have to be written again: a number in place of the list, or names with `JsonStringEnumConverter`.
- **To change in your code:** `PhotoResult.Done.Turned` is `DocumentTurn`. It tells about `PhotoDocument.Upright` only, and not about EXIF orientation.
- `PhotoHeader`, which is the `Source` of a result and what `PhotoHeader.TryRead` gives, has the size as people see the photo, like `Photo.Inspect`. It was the stored one, so for most upright photos from phones the two numbers change places. Where the start of a stream is enough to refuse a file but does not tell which way up it is, `Source` is null, and for a page that is not there as well.
- A crop that begins left of the photo or above it is refused as `CropOutside`, as one that ends beyond it was. It threw an exception.
- What was asked for and not the photo is too large: a side too long for the format of the result and a `Pad` over the limits are `OutputTooLarge`. They were `TooLarge`.
- What follows the end of a PNG no longer turns it on its side, a damaged first page of a TIFF no longer stands in the way of the others, and the transparency of an AVIF keeps to `MaxSide` in every part that is read.
- A JPEG with arithmetic coding, with 12 bits a colour or without losses is `NotSupported`. It was called damaged.
- A `PhotoRequest` can be kept as JSON, all but its `Overlay`. It threw an exception.
- `ProcessAsync` and `ProcessManyAsync` throw at once when the request makes no sense, and not when they are awaited, which matters to code that first collects the tasks. A call that is already cancelled does not touch the stream, and neither does one without requests.
- `PhotoInfo.ToString()` leaves out when and where the photo was taken, so that it does not end up in a log.
- `Document`: a transparent BMP gets white paper as other formats do, and a sheet laid flat never has a few pixels more than `MaxPixels`.
- An AVIF is written with at most 32,768 pixels a side, because many programs open no longer ones.
- Values of enums have fixed numbers.

## 0.1.0-preview.6 (2026-12-31)

Scans in TIFF, animations, HDR, documents found far more often, and files that stay as they are compressed.

- `PhotoRequest.KeepEncoded`: when nothing about the picture has to change, it stays as it is compressed and loses nothing. Only the metadata goes, also the place where the photo was taken.
- `PhotoPixels`: a picture that the program already has in memory, such as a page drawn by a PDF library, as RGBA, BGRA, BGRX, RGB, BGR or grey. `PhotoFormat.Pixels` stands for it in `PhotoResult.Done.Source`; it is not a format of files.
- `PhotoResult.Done.AverageColor`: a colour to fill the place of the photo while it loads. `PhotoColor` turns into text as CSS writes it.
- `PhotoResult.Done.Fingerprint`: 64 bits by which a photo is known again when it comes a second time in another size, quality or format. Null for a picture without anything on it. Not for documents: two on the same form have almost the same one. [What it can and cannot do](https://github.com/DamianTarnowski/kadr/blob/main/docs/seeing.md#knowing-a-photo-again).
- `PhotoResult.Done.FileExtension`, beside `ContentType`.
- `PhotoResult.Rejected.Source`: format and size of a photo that was refused, when they were known.
- `PhotoInfo.IsTurned`: whether the picture is stored another way up.
- `Photo.ProcessMany` decodes a photo only once for a thumbnail and a `Document` together, unless it is a JPEG.
- HDR pictures in PQ or HLG (AVIF, PNG with `cICP`, ICC profiles with `cicp`) become ordinary sRGB pictures instead of coming out flat and grey. The light level in the file is used when it is there. Other photos are unchanged.
- `PhotoRequest.KeepAnimation`: an animated GIF or WebP stays animated and is saved as an animated WebP, resized, cropped, padded or with a logo as a photo would be. Without it the result is the first frame, as before. `PhotoLimits.MaxFrames` (1000) and `MaxAnimationPixels` (250 million) limit the work, `PhotoResult.Done.Frames` tells how many frames there are, `PhotoInfo.Frames` and `Duration` what the file has.
- TIFF files are read, page by page: 1 to 16 bits, grey, palette, RGB and CMYK, strips and tiles, unpacked or packed with PackBits, LZW, Deflate, fax (group 3 and 4) or JPEG. They are for scans and faxes, so they are let in only by `PhotoLimits.Default.Accepting(PhotoFormat.Tiff)`. `PhotoRequest.PageIndex` chooses the page, `PhotoInfo.Pages` counts them.
- New reasons of a refusal, for whoever has a `switch` over them: `PhotoRejection.NoSuchPage`, for a `PageIndex` that the file does not have. A TIFF is now `FormatNotAllowed` by default; it was `NotSupported`.
- `Document` finds the sheet much more often: of 98 photographed receipts that it had not learned from 56 are cut out rightly instead of 29, of 600 frames of the SmartDoc videos 440 instead of 269, with 2 of them cut wrongly, as before. In 744 photos without a sheet it sees one 3 times instead of 8. The end of a shadow is no longer taken for the end of the sheet, nor a stamp or a table printed on it for the sheet. White paper on white paper is still hard.
- **To change in your code:** what says where the sheet of paper lies in a photo is now called a sheet, because files have pages too: `PhotoPage` is `PhotoSheet`, `Photo.FindPage` is `Photo.FindSheet`, `PhotoDocument.Page` and `PhotoResult.Done.Page` are `Sheet`. It works as before. The third argument of `FindSheet` is the page of a TIFF, so write `cancellationToken: ct` where a token stood there.
- `PhotoDocument.Upright` turns a page photographed sideways or upside down so that its text is upright. When that is not clear the page stays as it was. It is off unless asked for. `PhotoResult.Done.Turned` tells what was done. Of 363 photos of printed documents 96% were put right, of 180 blurred frames of video 27%, none wrongly, and none that was upright was turned. It knows Latin, Cyrillic and Greek letters.
- PNG files are read in a sixth to three quarters less time, and photos are written in a sixth to two thirds less, which depends on the processor. In our measurements that is faster than ImageSharp and Skia, on x64 and on ARM. Photos take 0.1% more room on average, a single one at most 2%. A screenshot can take a fifth longer to write on ARM. Lossless WebP is read in a quarter less time.
- [docs/moving.md](https://github.com/DamianTarnowski/kadr/blob/main/docs/moving.md): from ImageSharp and SkiaSharp to Kadr.

## 0.1.0-preview.5 (2026-12-31)

AVIF photos, and documents with a sharp shadow on them.

- AVIF files are read: 8, 10 and 12 bits, every sampling of colours, transparency, pictures made of a grid, film grain, and the colours, the crop and the turn that the file asks for. A 12-megapixel photo takes 0.4 s on one thread of an M2. Pictures in several layers and those that need frames of a video are refused as `NotSupported`. HEIC still is.
- `PhotoFormat.Avif` is new, and is one of the formats that `PhotoLimits` lets in by default. Whoever stores originals and cannot show AVIF should set `PhotoLimits.Formats`.
- The library grows by 143 KB.
- `Document`: a shadow that ends sharply no longer leaves a grey line on the paper. Print that lies on its edge stays as dark as elsewhere.

## 0.1.0-preview.4 (2026-12-31)

Photographed documents, a crop that finds the subject, a logo, smaller JPEG files, and a look at a file without decoding it.

- `PhotoRequest.Document`: finds the sheet in a photo of an invoice, a receipt or a letter, lays it flat, makes its paper white and its letters crisp. When no sheet is seen clearly, the whole photo stays.
- `PhotoDocument.Page` takes the corners from the application, `Photo.FindPage` gives them to it, and `PhotoResult.Done.Page` tells what was straightened.
- `PhotoFit.Smart`: as `Cover`, but the part is kept in which the subject of the photo is, found by a small neural network inside the library. On 2,500 photos with things marked by people it keeps 80% of them, where the middle keeps 76%, and 70% of the faces whole, where the middle keeps 57%. It adds 15 KB to the library.
- `PhotoOutput.Auto`: lossless WebP for screenshots, drawings and text, lossy WebP for photos.
- `PhotoOverlay`: a logo or another picture laid over the result, sized by its shorter side, in any place and as strong as you like. JPEG photos still go through row by row.
- `Photo.Inspect`: format, size after EXIF orientation, whether there is transparency or animation, when and where the photo was taken, without decoding it.
- HEIC, AVIF, JPEG XL and TIFF files are refused by name with the new `PhotoRejection.NotSupported`, so that a program can tell its users what to do. They were `UnknownFormat` before.
- Reading a lossy WebP takes a fifth less time on the M2 and a tenth less on the others, reading a JPEG 7 to 10% less.
- JPEG files are 4 to 6% smaller at the same quality, measured by SSIM and by PSNR. Saving one takes about twice as long, a 12-megapixel JPEG to 1920 px about a tenth longer.

## 0.1.0-preview.3 (2026-12-31)

Several sizes at once, a limit on the size of the file, a point to keep in view, and much less memory.

- `Photo.ProcessMany`: several sizes and formats from one read of the photo. Four typical sizes of a 12-megapixel JPEG take a quarter less time than four calls, of a progressive one 40% less.
- A JPEG is read, shrunk and saved row by row and is never in memory whole. At 64 megapixels a full-size JPEG takes 124 MB instead of 454, a full-size WebP 419 instead of 658, a thumbnail of a progressive photo 78 instead of 266.
- `MaxOutputBytes`: a WebP or JPEG no larger than this many bytes, saved at the best quality between `MinQuality` and `Quality` that fits, or a rejection.
- `PhotoFit.Pad`: the whole photo in a frame of exactly the requested size.
- `Focus`: what `PhotoFit.Cover` keeps in view, instead of always the middle.
- `PhotoResult.Done.Quality`: the quality the file was saved with.
- Lossless WebP of screens, drawings and scans takes a half to a sixth of the time, a 1280×800 screen 39 ms instead of 145 on the M2. Most files are the same size or smaller; a drawing with a dozen colours can be 4% larger.
- `Background` now fills transparent areas in WebP and PNG as well, when it is set. By default they stay transparent, and white in a JPEG, as before.

## 0.1.0-preview.2 (2026-12-30)

Faster, with less memory and smaller files. Nothing changes in the API.

- A 12-megapixel JPEG becomes a thumbnail in two thirds of the time. Resizing alone is three times as fast, and a crop of a JPEG computes only the blocks it shows.
- Lossy WebP gives calm and busy parts of a picture steps of their own. At the same SSIM the files are about 5% smaller than those of libwebp on the Kodak photos and 3% on another set, where they used to be 1% larger. They are written in little more than half the time.
- Lossless WebP of photos takes less than half the time, and for the largest ones a quarter of the time and of the memory (0.9 GB instead of 3.6 GB for 64 megapixels). The files are slightly smaller.
- The first photos after a start take a third to two thirds of the processor time they did, except those with a print profile.

## 0.1.0-preview.1 (2026-12-30)

First package.

- Reads JPEG (baseline, progressive, CMYK), PNG, WebP (lossy, lossless), GIF and BMP; writes WebP, JPEG and PNG.
- Checks format, file size and pixel count before decoding.
- Applies EXIF orientation, converts colours to sRGB (ICC profiles with curves and with tables, `cICP`, `gAMA`), crops, resizes, and drops metadata and colours hidden under full transparency.
- No dependencies, no native libraries, no `unsafe`. .NET 10 and 11, trimming and NativeAOT.
