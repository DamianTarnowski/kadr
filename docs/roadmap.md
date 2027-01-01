# Roadmap

The goal: the best way in .NET to take a photo from a stranger and make a small, clean and safe file of it, without any dependency.

## Now

`0.1.0` without "preview" comes when Kadr works in several applications and nothing in the API had to change for them.

1. Speed where native libraries are ahead: reading JPEG and lossy WebP on ARM, and the first photos after a start.
2. Photos of documents on which the sheet is still not found: white paper on a white table, a sheet on a pile of others, bent receipts.

## Later, when somebody needs it

- Resizing in linear light. Today it happens in sRGB, as in Skia and ImageSharp. Measure first, then compare by eye on real photos.
- HDR: how bright the photo really is could be measured when the file does not say. The light level that is written only inside the AV1 data, and the map in an Ultra HDR JPEG, are not read.
- AVIF with 10 bits or with colours at full resolution, and lossless.
- BigTIFF.
- A build for WebAssembly inside the package. [The page in the samples](../samples/Browser) builds its own, which is twice as fast there.

## Not planned

- Drawing, text and filters.
- HEIC, for as long as its codec, HEVC, needs a patent licence.
- Native code or a dependency, also an optional one.

If something you need is missing, [open an issue](https://github.com/DamianTarnowski/kadr/issues) and say what you make with it.

## What was measured

Every claim in the README comes from one of these, with how it was measured and where Kadr is worse.

| | |
|---|---|
| [comparison.md](comparison.md) | Kadr beside other .NET libraries: what each does, how fast, how large the files are, and how to repeat it |
| [speed.md](speed.md) | Time and memory by format and processor, several sizes at once, a limit on the size of the file |
| [reading.md](reading.md) | JPEG, PNG, WebP, GIF, BMP, AVIF, TIFF, HDR and colour profiles: how the pixels were checked and what is refused |
| [writing.md](writing.md) | WebP, JPEG, AVIF and animations: size at the same quality, against libwebp, libjpeg-turbo and libaom |
| [documents.md](documents.md) | Photos of documents: how often the sheet is found, how often it is cut wrongly, what the networks learned from |
| [seeing.md](seeing.md) | Finding the subject of a photo, and knowing a photo again |
| [hostile-files.md](hostile-files.md) | Limits, and the most time and memory a file can take |
