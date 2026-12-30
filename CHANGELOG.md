# Changelog

## 0.1.0-preview.1 (not released yet)

First package.

- Reads JPEG (baseline, progressive, CMYK), PNG, WebP (lossy, lossless), GIF and BMP; writes WebP, JPEG and PNG.
- Checks format, file size and pixel count before decoding.
- Applies EXIF orientation, converts colours to sRGB (ICC profiles with curves and with tables, `cICP`, `gAMA`), crops, resizes, and drops metadata and colours hidden under full transparency.
- No dependencies, no native libraries, no `unsafe`. .NET 10 and 11, trimming and NativeAOT.
