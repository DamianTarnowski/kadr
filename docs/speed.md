# Speed and memory

## Speed

Milliseconds on one thread, best of 60 runs, on the machines that GitHub gives to public projects, 31 December 2026, .NET 11. ImageSharp is 3.1.12, the last version that builds without a licence key, so newer ones may be faster.

| Kadr / ImageSharp / Skia | AMD EPYC 9V45, Linux | AMD EPYC 7763, Windows | ARM, Linux | Apple M1, macOS |
|---|---|---|---|---|
| JPEG 12 Mpx, read | 35 / 46 / 67 | 57 / 82 / 108 | 73 / 145 / 52 | 54 / 105 / 45 |
| Progressive JPEG, 8 photos of 0.4 Mpx, read | 22 / 27 / 33 | 36 / 40 / 47 | 32 / 50 / 25 | 27 / 53 / 23 |
| PNG 12 Mpx, read | 102 / 214 / 148 | 124 / 310 / 172 | 124 / 248 / 158 | 124 / 277 / 182 |
| PNG, 8 photos of 0.4 Mpx, read | 24 / 44 / 35 | 32 / 62 / 44 | 29 / 50 / 37 | 29 / 59 / 40 |
| WebP 12 Mpx, read | 137 / 229 / 138 | 204 / 321 / 216 | 183 / 396 / 141 | 169 / 366 / 175 |
| Lossless WebP, 4 photos of 0.4 Mpx, read | 16 / 35 / 23 | 29 / 56 / 32 | 30 / 53 / 30 | 36 / 64 / 36 |
| PNG 0.4 Mpx, write | 10 / 96 / 36 | 17 / 132 / 52 | 16 / 95 / 40 | 14 / 87 / 38 |
| JPEG 0.4 Mpx, write | 4 / 2 / 5 | 6 / 3 / 8 | 6 / 6 / 3 | 5 / 7 / 3 |
| JPEG 12 Mpx to WebP 480 px | 36 / 76 / – | 56 / 134 / – | 49 / 210 / – | 44 / 191 / – |
| JPEG 12 Mpx to WebP 1920 px | 221 / 691 / – | 343 / 1219 / – | 353 / 2218 / – | 293 / 2088 / – |
| JPEG 12 Mpx to JPEG 1920 px | 73 / 90 / – | 123 / 177 / – | 169 / 334 / – | 122 / 267 / – |

The [benchmark workflow](../.github/workflows/benchmark.yml) makes this table and those in [writing.md](writing.md) again, and so does `dotnet run --project bench/Kadr.Bench -c Release -- corpus` at home, with photos made by `eng/make_corpus.py`. GitHub gives another machine each time. In a run on other ones the times differed by up to a third, the ratios between the three libraries mostly by less than a tenth. The PNG written by all three: 752 / 768 / 762 KB. How the whole way from a photo to a small file compares with four more libraries is in [comparison.md](comparison.md).

Up to 0.1.0-preview.6 this table was kinder to us than it should have been. The slow rows had only twelve runs, and .NET compiles a method for good after thirty calls, so ImageSharp was measured before it was at its best. And for the small pictures it read the photo in full size, although it can read a JPEG small when it is told the size it needs. The table had 43 to 276 for a WebP of 480 px on an Apple M2.

A CMYK JPEG of 12 megapixels with a print profile, read to sRGB, takes 2189 ms of processor time on a Xeon from 2013 and 521 on an Apple M2, Skia 2574 and 766. Our time includes writing a PNG. ImageSharp ignores the profile.

Resize quality, as distance from a Lanczos reference in dB (higher is closer), Skia / Kadr: to 75% 32.4 / 40.5, to 51% 30.0 / 40.6, to 20% 31.6 / 40.8.

What 0.1.0-preview.6 changed, old and new in turns, on the i7 with AVX2 switched off:

| ms, before / after | i7 | Xeon | M2 |
|---|---|---|---|
| PNG 12 Mpx, read | 168 / 141 | 317 / 267 | 186 / 111 |
| PNG, 8 photos of 0.4 Mpx, read | 44 / 32 | 86 / 62 | 45 / 26 |
| PNG with 16 bits, read | 95 / 24 | 210 / 62 | 85 / 23 |
| Lossless WebP, 4 photos of 0.4 Mpx, read | 25 / 18 | 59 / 45 | 35 / 27 |
| PNG 0.4 Mpx, write | 26 / 14 | 103 / 33 | 20 / 13 |
| PNG, 24 photos of 0.4 Mpx, write | 651 / 438 | 2955 / 991 | 484 / 399 |
| PNG with soft transparency, write | not measured | 718 / 220 | 113 / 94 |
| PNG of a screenshot, write | not measured | 39 / 34 | 11 / 13 |

- PNG is now unpacked by our own code, which takes two bytes from one look into its table, and the filters work on whole vectors. Most of the time was in the unpacking, not in the filters.
- The filter of each row is chosen by how many bits the differences have, not by their sum. By itself that makes a photo 0.3% smaller and one with soft transparency 6%.
- Photos are packed by our own code as well. It looks at two earlier places for a repeat and leaves out those that would take more room than their bytes. The 24 Kodak photos come out 0.1% larger than before, single ones from 1.7% smaller to 1.9% larger. Looking at up to sixteen places made them 0.5% smaller, but took longer.
- Flat pictures and palettes stay with the zlib of .NET: for a screenshot ours took three times as long, and the file was 7% larger.
- A level of zlib below 6 was measured and left out: level 2 is 1.8 times as fast, but the photos come out 3% larger and a screenshot by half.
- Millions of empty blocks in a PNG of 30 MB take 0.1 to 2.7 s, about what the zlib of .NET takes for them.

0.1.0-preview.7 makes small pictures from JPEG photos faster: a photo of 12 megapixels to a JPEG of 480 px takes 0.79 of the time, to a WebP 0.85, on the Xeon. A decoder that shrinks a photo by four needs four of the 64 coefficients of a block; the rest are now skipped several at a time.

Where there is work left: on ARM Skia reads JPEG and lossy WebP in up to a quarter less time and writes JPEG in two thirds of ours, and a screenshot is written as a PNG a fifth slower there than before. On x64 ImageSharp writes JPEG in two thirds of our time, with files that are 4 to 10% larger at the same setting.

The start is a weak side of plain C#: .NET compiles the code while the first photos are made. The hot loops are therefore marked to be compiled for good at once, and what runs once for a photo is not. Processor time on the old Xeon, the best of seven starts, while it had much other work:

| ms, 0.1.0-preview.6 / now | to JPEG | to WebP |
|---|---|---|
| The first photo, 0.4 Mpx | 531 / 327 | 725 / 508 |
| The first photo, 12 Mpx | 948 / 588 | 1166 / 767 |
| The first 18 photos of 0.4 Mpx | 1043 / 824 | 2697 / 1617 |

A service that cares can process one small photo while it starts. A NativeAOT program has no such start.

How much memory a photo takes, as the highest of the whole process, for 8000×8000 pixels, the default limit:

| | 0.1.0-preview.1 | Now |
|---|---|---|
| JPEG to 480 px | 63 MB | 58 MB |
| Progressive JPEG to 480 px | 256 MB | 78 MB |
| GIF to 480 px | 381 MB | 381 MB |
| Progressive CMYK JPEG to 480 px | 584 MB | 104 MB |
| JPEG to a JPEG in full size | 457 MB | 124 MB |
| JPEG to a WebP in full size | 1222 MB | 419 MB |
| The same, turned by EXIF | 1478 MB | 562 MB |
| JPEG to a lossless WebP in full size | 3586 MB | 905 MB |
| The same, smooth or grey | not measured | 887 and 827 MB |
| PNG with soft transparency to a WebP in full size | not measured | 1598 MB |
| Progressive CMYK JPEG to a lossless WebP in full size | not measured | 1387 MB |

About 50 MB of each is .NET itself and the file. A JPEG is read, shrunk and saved row by row: two rows of its blocks and the rows under the filter are in memory, never the whole picture. A lossy WebP needs the picture twice, so it keeps it as luma and chroma, 1.5 bytes a pixel, and besides that every decision until the chances for them are known. What still needs the whole picture: PNG, WebP, GIF and BMP as a source, a photo turned by EXIF once it has been shrunk (but only the turned one: rows go to their new places as they come), the two lossless outputs, and a JPEG in several scans, where a progressive one keeps two bytes for each sample of the size decoded.

Writing the result to a stream was measured and left out. A photo may be handed out only when it is known to be sound, and that is known at its end, so nothing could be sent sooner. What it would save is the last copy of the file: 14 to 19% of the memory for a JPEG of 64 megapixels saved in its full size, and 3 MB for a photo from a phone.

Taking arrays from a pool was considered for reading and left out. A 12-megapixel JPEG to 480 px takes 2 MB of new arrays in all, to 1920 px 6 to 24 MB, the most when it has to be turned, and new arrays of 15 MB cost half a millisecond on the M2, where the whole photo takes 100 to 260. A pool hands out memory with somebody else's photo in it, which is not worth that. Saving a PNG is the exception: it needs 1 MB of working space even for a thumbnail, so that is borrowed, and wiped before it goes back.

What .NET itself holds on to can be [halved by a setting](guide.md#on-a-server).

Broken files: on 31 December 2026 the workflow `damage.yml` ran for 15 minutes on two machines of GitHub, x64 and ARM. 1,047 million small damaged files went through the decoders (BMP 548, JPEG 360, GIF 69, TIFF 50, WebP 13, AVIF 6) and 9.6 million of all formats the whole way from the file to the result, on .NET 10 and 11, with and without vector instructions. None gave an exception. It runs again every week with other damage. Earlier 390,000 damaged colour profiles with tables gave none either.

## Several sizes at once

`ProcessMany` reads a JPEG once, as large as the largest result needs, and all results are resized while it is read. A result that is at least six times smaller begins with rows that have been halved, once or more, because a filter would have to go through every pixel. Milliseconds on the M2 for 96, 480, 1280 and 1920 px (the last as a JPEG, the rest as WebP):

| | One call each | Together |
|---|---|---|
| JPEG 12 Mpx | 288 | 218 |
| Progressive JPEG 12 Mpx | 389 | 238 |
| PNG 3 Mpx | 321 | 183 |

The small results differ a little from those made alone. Against resizing the whole photo in its full size, on a sheet of the Kodak photos from 48 to 1280 px, those made together reach 50 dB or more and those made alone the same.

## A limit on the size of the result

`MaxOutputBytes` saves the picture again until it fits, and foresees each size from those before. On 27 pictures with every quality from 1 to 100 written out beforehand, 60,000 random limits took 3 to 5 files on average, and the quality found was 0.1 to 0.2 lower than the best that fits (at most 3). No limit that could be met was refused. On the Kodak photos at quality 85 with a limit of 80% of the file, a WebP takes 94 ms instead of 31 on the M2, a JPEG 21 instead of 10. When the first file fits, there is no second one.
