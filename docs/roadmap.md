# Roadmap and measurements

Goal: no dependencies, and better than ImageSharp at the one thing Kadr does. The first half is done; Skia is only in the tests, as the judge.

| Part | State |
|---|---|
| Format, size and limits | ours |
| EXIF orientation, crop, resize, background under transparency | ours |
| PNG, read and write | ours |
| JPEG, read (baseline, progressive, CMYK, YCCK, restart markers, 1/2, 1/4 and 1/8 size) | ours |
| GIF (first frame) and BMP, read | ours |
| Colours: ICC with primaries and curves, `cICP`, `gAMA`, `cHRM` | ours |
| Colours: ICC with tables, mostly print profiles (`mft1`, `mft2`, `mAB`; three channels and four inks) | ours |
| JPEG, write (4:2:0, from quality 90 up 4:4:4, fitted Huffman tables) | ours |
| WebP, read (lossy, lossless, transparency, first frame of an animation) | ours |
| WebP, write (lossy, lossless, transparency) | ours |

## Order

1. First package on NuGet.
2. Speed where others are still ahead, the first photos after a start, and memory: buffers from a pool, large lossless WebP.
3. Different steps for busy and smooth parts of a lossy WebP.

## Agreement with Skia

570 files made from the 24 Kodak photos (see `eng/make_corpus.py`): every pixel of JPEG, WebP, BMP, GIF and photographic PNG is the same. So it is in the 131 WebP files with which libwebp itself is tested. PngSuite: at most 1 per channel, from 16-bit samples; the damaged files are refused. Display P3, Adobe RGB, Rec. 2020 and linear profiles: at most 2 per channel. The result is the same on x64 processors with and without AVX2 and on ARM64 (Apple M2, macOS), where all tests pass too.

Profiles with tables are checked in three ways. Eleven made in the tests describe colours known from a formula: at most 3 per channel from the exact answer, 6 where the profile itself keeps only whole steps. Three of real printers, on a chart and a photo, against Little CMS 2.17 going to sRGB as a version 2 profile: at most 5, 0.15 on average, apart from a few nearly black mixtures that no printer would use, where the two blend differently. Against Skia at most 3, except for 16-bit Lab of the older kind and tables leading to XYZ: there Skia gives other colours than Little CMS and we do, for example 253, 254, 255 for white paper.

Colours of a print profile are shown as measured, as browsers do. Black ink on paper is not quite black, and it stays so; programs with "black point compensation" would darken it. Little CMS does so on its own when the sRGB it goes to is a version 4 profile, like the one it makes itself.

## Speed

Milliseconds on one thread, best of several runs, so after .NET has compiled the code for good. ImageSharp is 3.1.12, the last version that builds without a licence key, so newer ones may be faster.

| Kadr / ImageSharp / Skia | i7-12700H, Windows | Xeon E5-2660 v2 (2013, no AVX2), Linux, busy machine | Apple M2, macOS |
|---|---|---|---|
| JPEG 12 Mpx, read | 54 / 61 / 73 | 146 / 279 / 195 | 53 / 92 / 37 |
| Progressive JPEG, 8 photos of 0.4 Mpx, read | 36 / 34 / 34 | 84 / 114 / 81 | 31 / 37 / 20 |
| PNG 12 Mpx, read | 147 / 248 / 149 | 331 / 596 / 303 | 186 / 236 / 160 |
| PNG, 8 photos of 0.4 Mpx, read | 39 / 49 / 37 | 98 / 105 / 74 | 43 / 49 / 35 |
| WebP 12 Mpx, read | 210 / 278 / 171 | 468 / 697 / 440 | 188 / 314 / 121 |
| Lossless WebP, 4 photos of 0.4 Mpx, read | 26 / 44 / 24 | 94 / 133 / 47 | 34 / 48 / 29 |
| PNG 0.4 Mpx, write | 25 / 109 / 40 | 106 / 193 / 81 | 19 / 79 / 34 |
| JPEG 12 Mpx to WebP 480 px | 142 / 403 / – (busy) | 442 / 870 / – | 67 / 267 / – |
| JPEG 12 Mpx to WebP 1920 px | 864 / 1706 / – (busy) | 1252 / 3098 / – | 429 / 1715 / – |
| CMYK JPEG 12 Mpx with a print profile, read to sRGB | | see below | 613 / – / 769 |
| JPEG 0.4 Mpx, write | see below | 10 / 7 / 12 | 3 / 6 / 2 |
| JPEG 12 Mpx to JPEG 1920 px | about even | 491 / 513 / – | 150 / 227 / – |

The PNG written by all three: 738 / 768 / 762 KB on Windows. For CMYK our time includes writing a PNG, which Skia did not do. On the busy Xeon it was 2822 against 2798. ImageSharp ignores the profile there.

Resize quality, as distance from a Lanczos reference in dB (higher is closer), Skia / Kadr: to 75% 32.4 / 40.5, to 51% 30.0 / 40.6, to 20% 31.6 / 40.8.

Where there is work left: on ARM Skia reads everything faster, progressive JPEG is only level with the others on a new processor, writing JPEG is slower than ImageSharp on an old one, Skia reads and writes PNG and reads lossless WebP faster on an old one, it reads lossy WebP a little faster on both, and resizing takes most of the time of a large JPEG-to-JPEG photo.

The start is a weak side of plain C#. A service that made 15 thumbnails right after it was started used 8.7 s of processor time on the old Xeon, then about 3.5 s for each further 15; with Skia inside, native from the first moment, it was 2.8 s and about 3.1 s. With `TieredCompilation` turned off the first batch took 3.5 s. A NativeAOT program has no such start.

Broken files: 3.3 million damaged JPEG, GIF and BMP files (JPEG 112,000 of them) on .NET 10 and 11 gave no exception, nor did 597,000 damaged WebP files on .NET 11 and 390,000 damaged colour profiles with tables on both.

## Lossy WebP files we write

24 Kodak photos, the same quality setting: total KB / distance from the original in dB / milliseconds, the old Xeon.

| Quality | Kadr | ImageSharp | Skia (libwebp) |
|---|---|---|---|
| 50 | 786 / 33.15 / 3187 | 810 / 33.16 / 9985 | 830 / 33.23 / 1857 |
| 75 | 1086 / 35.05 / 3415 | 1130 / 35.04 / 5717 | 1148 / 35.09 / 2935 |
| 85 | 1642 / 37.60 / 4084 | 1750 / 37.77 / 7256 | 1748 / 37.77 / 3794 |
| 92 | 2367 / 39.87 / 4325 | 2664 / 40.41 / 10278 | 2637 / 40.35 / 3653 |

At the same dB our files are 3.5 to 4.7% smaller than those of Skia, and those of libwebp's own default setting (method 4) as well. At the same SSIM, which weighs structure more than single pixels, they are about 1% larger than the latter. Every file reads back the same in our decoder and in Skia, and transparency is kept exactly.

Skia adds some work of its own to libwebp. Called directly, libwebp 1.6.0 took 1.95 s of processor time for the 24 photos at 75, Skia 2.53, Kadr 3.25 and ImageSharp 8.14 (median of three runs, the same machine).

The format gives half a megabyte to the description of how blocks were guessed. A detailed picture of some forty megapixels or more, saved whole at a high quality, would need more; such a picture is written with whole blocks only, which makes the file 5 to 24% larger.

What could still be better: libwebp is a little faster, and we do not yet give busy and smooth parts of a picture different steps, which is what helps its SSIM.

## Lossless WebP files we write

Total KB and milliseconds, the old Xeon, every file checked to be exact. The screen is a drawn window with text, 1280×800.

| | 24 Kodak photos | A screen |
|---|---|---|
| Kadr | 11,084 / 11,088 ms | 20.0 / 414 ms |
| ImageSharp | 11,080 / 19,557 ms | 19.9 / 202 ms |
| Skia, effort 100 | 11,954 / 3,125 ms | 82.9 / 46 ms |
| libwebp, method 4, quality 75 (its defaults) | 11,071 | 19.9 |
| libwebp, method 6, quality 100 | 10,941 | 19.0 |
| Kadr, PNG | 15,457 / 3,076 ms | 98.6 / 41 ms |

What could still be better: Skia is much faster, ImageSharp is twice as fast on screens, and the slowest setting of libwebp saves another 1 to 5%.

## JPEG files we write

24 Kodak photos, 4:2:0, the same quality setting: total KB / distance from the original in dB.

| Quality | Kadr | ImageSharp | Skia |
|---|---|---|---|
| 60 | 1153 / 32.92 | 1189 / 32.92 | 1157 / 32.91 |
| 75 | 1541 / 34.54 | 1568 / 34.54 | 1548 / 34.52 |
| 85 | 2101 / 36.49 | 2125 / 36.49 | 2114 / 36.46 |
| 92 | 2923 / 38.91 | 2965 / 38.91 | 2947 / 38.86 |

At 75 writing took 55 / 55 / 130 ms for all 24. The next gain would be choosing coefficients by what they cost in bits (trellis quantisation), as MozJPEG does.

## What a hostile file may cost

- The header is checked against the limits before any decoder runs. When a stream is read, a file over the limits is turned away after its first kilobytes.
- A PNG, JPEG or lossy WebP too short for the size it claims is refused before memory is taken for the picture.
- A GIF, BMP or lossless WebP can still describe a large empty picture in few bytes. `PhotoLimits.MaxPixels` is the bound there, and the caller decides how many photos run at once.
- Highest memory of the whole process for 8000×8000, the default limit: progressive JPEG to 480 px 403 MB, GIF 523 MB, progressive CMYK 533 MB; a JPEG saved as WebP in its full size 820 MB, turned as well 1063 MB, and as lossless WebP 3.6 GB and 171 s of processor time.
- Code tables of a lossless WebP take at most 64 MB.
- The decoder has to see a picture of the size that was checked. A file that shows one size to the header reader and another to the decoder is damaged.
- A JPEG may have at most 100 scans. Work can be cancelled at every row of the long loops; between them it can take about a second for the largest photo.

## Later

- Resizing in linear light. Today it happens in sRGB, as in Skia and ImageSharp. Measure first, then compare by eye on real photos.
- A photo in Display P3, whose numbers grow with light as in sRGB, is converted after the resize, on far fewer pixels. That differs from converting first by 1.4 levels of 255 on average between neighbouring pixels of strong contrast, and neither way is always the closer one to a mix of real light. Profiles with another scale are converted first.
- Pixel buffers from a pool. Today every photo is a new array.
- HDR pictures (`cICP` with PQ or HLG) are read as if they were sRGB, as in Skia, and look flat. So is every photo whose colour description is damaged or of a kind we do not know.
- HEIC photos are refused as an unknown format.
