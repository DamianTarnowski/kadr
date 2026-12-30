# Changelog

## 0.1.0-preview.2 (2026-12-30)

Faster, with less memory and smaller files. Nothing changes in the API.

- A 12-megapixel JPEG becomes a thumbnail in two thirds of the time. Resizing alone is three times as fast, and a crop of a JPEG computes only the blocks it shows.
- Lossy WebP gives smooth and busy parts of a picture steps of their own. At the same SSIM files are 4 to 5% smaller than before and than those of libwebp, and they are written a third faster.
- Lossless WebP takes a quarter of the memory and of the time for the largest photos (0.9 GB instead of 3.6 GB for 64 megapixels), with slightly smaller files.
- The first photos after a start take about half the processor time they did.

## 0.1.0-preview.1 (2026-12-30)

First package.

- Reads JPEG (baseline, progressive, CMYK), PNG, WebP (lossy, lossless), GIF and BMP; writes WebP, JPEG and PNG.
- Checks format, file size and pixel count before decoding.
- Applies EXIF orientation, converts colours to sRGB (ICC profiles with curves and with tables, `cICP`, `gAMA`), crops, resizes, and drops metadata and colours hidden under full transparency.
- No dependencies, no native libraries, no `unsafe`. .NET 10 and 11, trimming and NativeAOT.
