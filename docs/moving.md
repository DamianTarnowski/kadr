# Moving to Kadr

For applications that resize what their users upload with ImageSharp, SkiaSharp or Magick.NET. Kadr is not a drop-in replacement: there is no image object to load, change and save. One call says what should come out.

## From ImageSharp

```csharp
// before
using var image = await Image.LoadAsync(stream);
image.Mutate(x => x.AutoOrient().Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new(480, 480) }));
image.Metadata.ExifProfile = null;
await image.SaveAsWebpAsync(output, new WebpEncoder { Quality = 80 });

// after
var result = await Photo.ProcessAsync(stream, new PhotoRequest { Width = 480, Height = 480, Quality = 80 });
if (result is PhotoResult.Done photo) await output.WriteAsync(photo.Bytes);
```

| ImageSharp | Kadr |
|---|---|
| `Image.Identify` | `Photo.Inspect`. The size is the one people see, after EXIF orientation |
| `AutoOrient` | always done |
| `ResizeMode.Max` | `PhotoFit.Inside`, the default |
| `ResizeMode.Crop` | `PhotoFit.Cover`, with `Focus` for `CenterCoordinates` |
| `ResizeMode.Pad` | `PhotoFit.Pad` |
| `ResizeMode.Stretch`, `Min`, `Manual` | – |
| `Crop(rectangle)` | `PhotoRequest.Crop`, before resizing, in pixels of the upright photo |
| `BackgroundColor(colour)` | `PhotoRequest.Background` |
| `DrawImage(logo, …)` | `PhotoRequest.Overlay` |
| `ExifProfile = null` and the like | always done |
| `WebpEncoder`, `JpegEncoder`, `PngEncoder` | `PhotoRequest.Output` and `Quality` |
| `WebpFileFormatType.Lossless` | `PhotoOutput.WebPLossless` |
| `WebpEncoder` without `FileFormat`, for a PNG | `PhotoOutput.Auto`, see [below](#what-will-be-different) |
| `Clone` for every size | `Photo.ProcessMany` |
| `Image.LoadPixelData<Bgra32>` | `new PhotoPixels(bytes, width, height, PhotoPixelFormat.Bgra)` |
| `UnknownImageFormatException`, `InvalidImageContentException` | `PhotoResult.Rejected` and its `Reason` |
| An animated GIF or WebP that stays animated | `PhotoRequest.KeepAnimation`, saved as WebP |
| `Frames` of a TIFF | `PhotoRequest.PageIndex`, once `PhotoLimits` accepts TIFF |
| Text, filters, GIF or TIFF as output | – |

## From SkiaSharp

```csharp
// before
using var bitmap = SKBitmap.Decode(bytes);          // lies on its side when the phone was held upright
using var small = bitmap.Resize(new SKImageInfo(480, 360), new SKSamplingOptions(SKCubicResampler.Mitchell));
using var data = small.Encode(SKEncodedImageFormat.Webp, 80);

// after
var result = Photo.Process(bytes, new PhotoRequest { Width = 480, Quality = 80 });
```

| SkiaSharp | Kadr |
|---|---|
| `SKCodec.Create(…).Info` | `Photo.Inspect` |
| `SKCodec.EncodedOrigin` and turning by hand | always done |
| `SKBitmap.Resize` with a size worked out by hand | `Width`, `Height` and `Fit`; the proportions are kept |
| `ExtractSubset` | `PhotoRequest.Crop` |
| `SKBitmap.InstallPixels` with `Bgra8888` | `new PhotoPixels(bytes, width, height, PhotoPixelFormat.Bgra)`, with colours that are not multiplied by opacity (`SKAlphaType.Unpremul`) |
| `SKColorSpace.CreateSrgb` | everything is saved as sRGB |
| `null` from `Decode` | `PhotoResult.Rejected`, which says why |
| `SKCanvas`, text, paths | –, except `PhotoRequest.Overlay` for a logo |

The native packages (`SkiaSharp.NativeAssets.*`) can go when nothing else needs them.

## From Magick.NET

```csharp
// before
using var image = new MagickImage(bytes);
image.AutoOrient();
image.Resize(480, 480);
image.Strip();
image.Quality = 80;
var small = image.ToByteArray(MagickFormat.WebP);

// after
var result = Photo.Process(bytes, new PhotoRequest { Width = 480, Height = 480, Quality = 80 });
```

| Magick.NET | Kadr |
|---|---|
| `new MagickImageInfo(bytes)` | `Photo.Inspect` |
| `AutoOrient`, `Strip` | always done |
| `TransformColorSpace(ColorProfiles.SRGB)` | always done. `Strip` alone throws the profile away, and the colours of an iPhone photo come out pale |
| `Resize` or `Thumbnail` | `Width`, `Height` and `PhotoFit.Inside` |
| `FillArea` and a crop with `Gravity.Center` | `PhotoFit.Cover`, or `Smart` |
| `Extent` with a colour | `PhotoFit.Pad` and `Background` |
| `Composite` of a logo | `PhotoRequest.Overlay` |
| `MagickFormat.Avif` | `PhotoOutput.Avif` |
| `MagickImageCollection` and `Coalesce` | `PhotoRequest.KeepAnimation` |
| `ResourceLimits`, for the whole process | `PhotoLimits`, for every call |
| `MagickException`, and `Warning` for a file that is cut short | `PhotoResult.Rejected`, for both |
| HEIC, PDF, PSD, SVG, raw photos | – |

## What will be different

- **Nothing is enlarged.** `ResizeMode.Max` enlarges a small photo to the requested size, and `SKBitmap.Resize` and `MagickImage.Resize` do so too. Here it keeps its size, except that `PhotoFit.Pad` puts it in a frame of the requested one. A page that relied on exact dimensions needs CSS for them.
- **A bad file is not an exception.** A `catch` around the old call has to become a look at the result. The compiler does not remind you.
- **`Photo` may be a name of yours as well.** Then `using KadrPhoto = Kadr.Photo;` at the top of the file tells them apart.
- **Fewer files get in.** 30 MB, 64 million pixels and the formats in the table of the README. Set `PhotoLimits` when that is too little, or too much. `Rejected.Source` tells how large a photo that was refused is, if the file got as far as that.
- **An animation becomes its first frame**, unless `KeepAnimation` is set for a GIF or WebP. ImageSharp keeps all frames by itself, SkiaSharp the first one.
- **The files are not the same byte for byte.** Colours of a photo with a profile of its own (every iPhone writes Display P3) become right for every program, and may look different from before when the old code dropped the profile.
- **Logos may lose their sharp edges.** ImageSharp 3.1.12 saves a PNG as lossless WebP when `WebpEncoder.FileFormat` is not set, whatever `Quality` says. `PhotoOutput.WebP` is always lossy. Ask for `PhotoOutput.Auto` when the file is a PNG: a logo or drawing stays lossless, and a photo becomes a much smaller file than before.
- **A small photo is saved anew**, unless `KeepEncoded` is set. Use that where the code skipped photos that were small enough: the picture stays as it is and only the metadata goes, also the place where it was taken. That works for a photo that is in the format you ask for, upright and in sRGB, and not for AVIF.

## A safe order

1. Leave the old library where it is and add Kadr next to it.
2. Run both over photos that your users really sent, including those with EXIF orientation, transparency and a colour profile, and look at the pairs.
3. Compare what each of them refuses. Decide about every file that only one accepts.
4. Switch, and keep the old code for one release. Thumbnails that exist already need not be made again.
