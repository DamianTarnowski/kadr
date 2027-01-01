# Kadr beside other libraries

Kadr, ImageSharp, SkiaSharp, Magick.NET, NetVips and MagicScaler on the same work: a photo that somebody uploaded becomes a smaller file for a web page. This page belongs to the project of Kadr, so do not take its word for it. Every number in the tables was printed by [bench/Kadr.Compare](https://github.com/DamianTarnowski/kadr/tree/main/bench/Kadr.Compare), and one command prints them again on your machine:

```
dotnet run -c Release --project bench/Kadr.Compare
```

How each library is used stands in a file of its own in [Libraries](https://github.com/DamianTarnowski/kadr/tree/main/bench/Kadr.Compare/Libraries), about sixty lines each. If one of them could be used better, please open an issue.

## When to take something else

- **You need as little memory as possible.** SkiaSharp and MagicScaler take a little over half of what Kadr takes for a WebP 1920 px wide, two thirds for a JPEG and about 70% for three sizes at once.
- **You make large JPEGs.** MagicScaler needs 89 ms for one 1920 px wide where Kadr needs 126, and SkiaSharp is faster than Kadr there on ARM and macOS.
- **You save screenshots without loss and time counts most.** SkiaSharp needs half the time of Kadr or less, for a file that is 85% larger.
- **You want AVIF fast, or as small as it gets.** NetVips has both, by its effort; the table is below.
- **Shrinking has to be as exact as possible.** NetVips came nearest to the reference at both sizes, with the same filter as the reference.
- **You get HEIC from iPhones, or rare formats.** Kadr refuses them. Magick.NET reads HEIC and, by its own description, [over 100 formats](https://www.nuget.org/packages/Magick.NET-Q8-AnyCPU/15.1.2).
- **You draw: text, shapes, charts.** Kadr does not. SkiaSharp has [a canvas](https://learn.microsoft.com/dotnet/api/skiasharp.skcanvas), ImageSharp [a package for drawing](https://docs.sixlabors.com/articles/imagesharp.drawing/index.html).
- **You need something that has been in use for years.** The first package of Kadr came out in December 2026.

What is left for Kadr: photos from users turned into WebP, JPEG or AVIF, without native code, with safe answers to bad files unless told otherwise.

## What they are

| | Kadr | ImageSharp | SkiaSharp | Magick.NET | NetVips | MagicScaler |
|---|---|---|---|---|---|---|
| Version here | 1.0.0, measured as 0.1.0-preview.7 | 3.1.12 | 4.159.0 | 15.1.2 (Q8) | 3.2.0, libvips 8.18.8 | 0.15.0 |
| Licence | Apache-2.0 | [Six Labors Split License](https://github.com/SixLabors/ImageSharp/blob/main/LICENSE) | [MIT](https://www.nuget.org/packages/SkiaSharp/4.159.0) | [Apache-2.0](https://www.nuget.org/packages/Magick.NET-Q8-AnyCPU/15.1.2) | [MIT](https://www.nuget.org/packages/NetVips/3.2.0), its native part [LGPL-3.0-or-later](https://www.nuget.org/packages/NetVips.Native/8.18.8) | [MIT](https://www.nuget.org/packages/PhotoSauce.MagicScaler/0.15.0) |
| Native code | none | none | Skia | ImageMagick | libvips | codecs; the packages for Linux are previews |
| Added to a published application, linux-x64 | 0.7 MB | 2.0 MB | 12.4 MB | 39.7 MB | 18.0 MB | 2.3 MB |
| NativeAOT: warnings, does the program work | none, yes | none, yes | none, yes | none, yes | none, yes | none, yes |
| That program in all | 2.8 MB | 9.5 MB | 13.3 MB | 39.9 MB | 19.6 MB | 4.0 MB |
| Writes AVIF | yes | no | no | yes | yes | no |

**ImageSharp** is free for open source, for non-profit organisations, for companies with less than 1 million USD of revenue a year and when another package brings it in; others [pay](https://sixlabors.com/pricing/). From versions 3.2.0 and 4.0.0 on a project that refers to it directly [needs a licence key to build](https://docs.sixlabors.com/articles/imagesharp/index.html), which those who do not pay can apply for. That is why 3.1.12 is measured here, the last version that builds without one. It has known vulnerabilities that 3.2.0 repairs, for example [in reading TIFF](https://github.com/advisories/GHSA-v76p-62qx-wwq2), so it is not the version to use. Version 4 was not measured and may be faster. With a key of your own, `-p:ImageSharpVersion=4.1.4` puts it in its place; the code builds with both.

**MagicScaler** [runs on Windows and Linux](https://github.com/saucecontrol/PhotoSauce/blob/master/src/MagicScaler/readme.md), so it is missing from results for macOS.

## What happens to an upload

Every library got the same files, and the answers were read from what came out.

| The shortest code | Kadr | ImageSharp | SkiaSharp | Magick.NET | NetVips | MagicScaler |
|---|---|---|---|---|---|---|
| Photo taken with the phone upright | upright | upright only by its EXIF tag | lies on its side | upright only by its EXIF tag | upright | upright |
| Place where it was taken (GPS) | removed | **stays in the file** | removed | **stays in the file** | **stays in the file** | removed |
| Camera name | removed | stays in the file | removed | stays in the file | stays in the file | removed |
| Colours of a Display P3 photo | right, turned into sRGB | right, profile kept | **wrong by 16 of 255**, profile lost | right, profile kept | right, profile kept | right, profile kept |
| HEIC, as iPhones keep photos | refused | refused | refused | read | refused | refused |
| JPEG cut off at 60% | refused | **makes a picture with a part missing** | **makes a picture with a part missing** | **makes a picture with a part missing** | **makes a picture with a part missing** | **makes a picture with a part missing** |
| PNG cut off at 60% | refused | refused | **makes a picture with a part missing** | refused | **makes a picture with a part missing** | **makes a picture with a part missing** |
| PNG of 50 KB with 400 million pixels | refused, 0.0 s, 2 MB | makes a thumbnail, 2.0 s, 399 MB | makes a thumbnail, 0.6 s, 388 MB | makes a thumbnail, 5.3 s, 790 MB | makes a thumbnail, 0.5 s, 56 MB | makes a thumbnail, 0.5 s, 8 MB |
| JPEG of 1 KB that claims 400 million pixels | refused, 0.0 s, 2 MB | makes a thumbnail, 1.4 s, 1165 MB | makes a thumbnail, 2.4 s, 1532 MB | makes a thumbnail, 6.1 s, 1191 MB | makes a thumbnail, 0.2 s, 28 MB | makes a thumbnail, 0.4 s, 5 MB |

| The code measured here | Kadr | ImageSharp | SkiaSharp | Magick.NET | NetVips | MagicScaler |
|---|---|---|---|---|---|---|
| Photo taken with the phone upright | upright | upright | upright | upright | upright | upright |
| Place where it was taken (GPS) | removed | removed | removed | removed | removed | removed |
| Camera name | removed | removed | removed | removed | removed | removed |
| Colours of a Display P3 photo | right, turned into sRGB | right, profile kept | right, turned into sRGB | right, turned into sRGB | right, turned into sRGB | right, turned into sRGB |
| HEIC, as iPhones keep photos | refused | refused | refused | read | refused | refused |
| JPEG cut off at 60% | refused | **makes a picture with a part missing** | refused | refused | **makes a picture with a part missing** | **makes a picture with a part missing** |
| PNG cut off at 60% | refused | refused | refused | refused | **makes a picture with a part missing** | **makes a picture with a part missing** |
| PNG of 50 KB with 400 million pixels | refused, 0.0 s, 2 MB | makes a thumbnail, 2.1 s, 399 MB | makes a thumbnail, 1.7 s, 2040 MB | makes a thumbnail, 4.3 s, 793 MB | makes a thumbnail, 0.6 s, 60 MB | makes a thumbnail, 0.5 s, 6 MB |
| JPEG of 1 KB that claims 400 million pixels | refused, 0.0 s, 2 MB | makes a thumbnail, 0.2 s, 32 MB | makes a thumbnail, 0.2 s, 38 MB | refused, 0.2 s, 39 MB | makes a thumbnail, 0.2 s, 31 MB | makes a thumbnail, 0.3 s, 7 MB |

The first table is about what happens when nobody asks. All of these libraries can do better when told to, as the second one shows. What it took:

- **Orientation.** ImageSharp and Magick.NET have `AutoOrient`. With SkiaSharp the photo has to be turned by hand.
- **Metadata.** Magick.NET has `Strip`, NetVips `keep: ForeignKeep.None`. In ImageSharp 3.1.12 `SkipMetadata` of the JPEG encoder did not remove the place where the photo was taken; setting `Metadata.ExifProfile` to null did.
- **Files cut short.** Magick.NET reports a JPEG that ends too early [as a warning](https://github.com/dlemstra/Magick.NET/blob/main/docs/ExceptionHandling.md), and SkiaSharp as the result of `SKCodec.GetPixels`. libvips has [`fail_on`](https://www.libvips.org/API/current/enum.FailOn.html), but with `ThumbnailBuffer` of 8.18.8 it changed nothing here; with `NewFromBuffer` the file was refused.
- **HEIC.** Magick.NET reads it as it is. MagicScaler does with [one more package](https://github.com/saucecontrol/PhotoSauce/blob/master/src/NativeCodecs/Libheif/readme.md), which was not installed here.
- **Huge pictures.** Only Kadr has a limit on pixels by default: 64 million. Elsewhere the application has to look at the size first, or set a limit: ImageSharp has [`Image.Identify` and an allocation limit](https://docs.sixlabors.com/articles/imagesharp/security.html), which is 4 GB unless set, and ImageMagick has [resource limits](https://imagemagick.org/script/security-policy.php). NetVips and MagicScaler work through such a file in little memory, so for them it is mostly a matter of time. The megabytes are those above what the process had before.

## Speed

Milliseconds on the clock for one result on one core, the median of twelve runs; lower is better, the least in bold. All three are the free machines of GitHub, in [this run](https://github.com/DamianTarnowski/kadr/actions/runs/53079969021) of the [benchmark workflow](https://github.com/DamianTarnowski/kadr/blob/main/.github/workflows/benchmark.yml).

x64: AMD EPYC 7763 64-Core Processor, 4 threads available, Ubuntu 26.04.1 LTS, .NET 11.0.1, 2027-01-01

| ms | Kadr | ImageSharp | SkiaSharp | Magick.NET | NetVips | MagicScaler |
|---|---|---|---|---|---|---|
| Photo 12 Mpx to WebP, 480 px | **53** | 132 | 65 | 125 | 95 | 68 |
| Photo 12 Mpx to JPEG, 480 px | **38** | 69 | 45 | 109 | 74 | 48 |
| Photo 12 Mpx to WebP, 1920 px | **348** | 1209 | 527 | 998 | 887 | 355 |
| Photo 12 Mpx to JPEG, 1920 px | 126 | 193 | 246 | 737 | 557 | **89** |
| Photo 12 Mpx to WebP, 1920, 960 and 320 px | **458** | 1494 | 677 | 1211 | 1005 | 541 |
| Screenshot 1920x1080, PNG to lossless WebP | 148 | 849 | **68** | 702 | 821 | 588 |
| Photo 12 Mpx to AVIF, 480 px | **179** | – | – | 558 | 1163 | – |

ARM: Arm64 processor, 4 threads available, Ubuntu 24.04.5 LTS, .NET 11.0.1, 2027-01-01

| ms | Kadr | ImageSharp | SkiaSharp | Magick.NET | NetVips | MagicScaler |
|---|---|---|---|---|---|---|
| Photo 12 Mpx to WebP, 480 px | **49** | 207 | 51 | 112 | 89 | 72 |
| Photo 12 Mpx to JPEG, 480 px | 35 | 80 | **34** | 90 | 67 | 51 |
| Photo 12 Mpx to WebP, 1920 px | **365** | 2291 | 399 | 1010 | 863 | 401 |
| Photo 12 Mpx to JPEG, 1920 px | 173 | 351 | 161 | 691 | 554 | **106** |
| Photo 12 Mpx to WebP, 1920, 960 and 320 px | **495** | 2889 | 514 | 1236 | 985 | 601 |
| Screenshot 1920x1080, PNG to lossless WebP | 153 | 848 | **79** | 902 | 747 | 649 |
| Photo 12 Mpx to AVIF, 480 px | **157** | – | – | 425 | 748 | – |

macOS: Apple M1 (Virtual), 3 threads available, macOS 26.7.3, .NET 11.0.1, 2027-01-01

| ms | Kadr | ImageSharp | SkiaSharp | Magick.NET | NetVips |
|---|---|---|---|---|---|
| Photo 12 Mpx to WebP, 480 px | **49** | 200 | 50 | 114 | 80 |
| Photo 12 Mpx to JPEG, 480 px | 35 | 74 | **33** | 84 | 57 |
| Photo 12 Mpx to WebP, 1920 px | 339 | 2261 | **321** | 774 | 636 |
| Photo 12 Mpx to JPEG, 1920 px | 152 | 292 | **94** | 515 | 375 |
| Photo 12 Mpx to WebP, 1920, 960 and 320 px | 433 | 2815 | **407** | 1095 | 718 |
| Screenshot 1920x1080, PNG to lossless WebP | 138 | 809 | **55** | 836 | 713 |
| Photo 12 Mpx to AVIF, 480 px | **227** | – | – | 353 | 561 |

- **WebP from a photo.** At 480 px Kadr needs the least time on x64, and on ARM and macOS SkiaSharp is level with it. At 1920 px MagicScaler is level with it on x64. On ARM SkiaSharp is near, and on macOS a little ahead.
- **JPEG.** At 1920 px MagicScaler is the fastest where it runs, and SkiaSharp is ahead of Kadr on macOS and, by little, on ARM. At 480 px Kadr and SkiaSharp are close on ARM and macOS.
- **A screenshot without loss.** SkiaSharp is the fastest by far, for a larger file; see below.
- **ImageSharp** is 3.1.12 here, not the current version.
- **More cores.** This is about the work of one core, which is what counts on a server with many requests. With its default settings NetVips spreads one picture over several, and then the 1920 px JPEG took 218 ms on the clock on x64 and 158 on ARM, where Kadr took 124 and 172.

These machines are shared with others, so the whole program ran twice, some hours apart. On x64 and ARM the two runs agree within 3%, but for SkiaSharp, which differed by up to 8% with photos on ARM and by 13% with the screenshot on x64. On macOS they differ by up to 47%, so the order there says little.

**AVIF** takes as long as its encoder is told to try. NetVips does so at [effort 4](https://www.libvips.org/API/current/method.Image.heifsave.html) and Magick.NET at the [speed 6 of libheif](https://github.com/strukturag/libheif/blob/master/libheif/plugins/encoder_aom.cc) unless told otherwise, and both have settings that hurry. Here is each of them at the quality that gives the same SSIM, on x64:

| AVIF, 8 photos | Estimated KiB at SSIM 0.95 | Estimated CPU time for one photo of 0.4 Mpx, ms |
|---|---|---|
| Kadr | 380 | 350 |
| NetVips, effort 4 (default) | 360 | 1741 |
| NetVips, effort 3 | 376 | 370 |
| NetVips, effort 2 | 392 | 215 |
| NetVips, effort 1 | 406 | 141 |
| NetVips, effort 0 | 427 | 41 |
| Magick.NET, speed 6 (default) | 376 | 639 |
| Magick.NET, speed 7 | 392 | 306 |
| Magick.NET, speed 8 | 406 | 190 |
| Magick.NET, speed 9 | 427 | 56 |

So the lead of Kadr in the tables above is one over default settings. One step faster, at effort 3, NetVips takes about as long as Kadr for files of the same size, and from there both NetVips and Magick.NET can be several times faster with files that are 3 to 12% larger. At its default NetVips makes the smallest files.

## Memory

The most memory the whole process took, native code included, while it made the same result ten times, one after another, with the default settings of each library. On the x64 machine above; a .NET process that only reads the photo from the disk takes 36 MB there.

| MB | Kadr | ImageSharp | SkiaSharp | Magick.NET | NetVips | MagicScaler |
|---|---|---|---|---|---|---|
| Photo 12 Mpx to WebP, 480 px | 57 | 76 | **47** | 72 | 68 | 59 |
| Photo 12 Mpx to JPEG, 480 px | 62 | 60 | **46** | 71 | 68 | 59 |
| Photo 12 Mpx to WebP, 1920 px | 144 | 130 | **81** | 169 | 168 | 83 |
| Photo 12 Mpx to JPEG, 1920 px | 120 | 112 | **78** | 171 | 156 | 82 |
| Photo 12 Mpx to WebP, 1920, 960 and 320 px | 125 | 134 | **87** | 174 | 222 | 90 |
| Screenshot 1920x1080, PNG to lossless WebP | 147 | 146 | **87** | 114 | 133 | 95 |
| Photo 12 Mpx to AVIF, 480 px | **65** | – | – | 80 | 99 | – |

SkiaSharp needs the least everywhere, and MagicScaler little more. At 480 px all of them are near each other; at 1920 px Kadr needs about as much as ImageSharp, because a photo that has to be turned is kept whole once it has been shrunk, and the WebP writer needs the picture twice. A part of it is only what .NET has not given back yet: [one setting](guide.md#on-a-server) makes that less.

What .NET allocated for one result, in MB, which is what its garbage collector has to deal with. Native memory is not in it, so the zeros do not mean that nothing was used:

| MB | Kadr | ImageSharp | SkiaSharp | Magick.NET | NetVips | MagicScaler |
|---|---|---|---|---|---|---|
| Photo 12 Mpx to WebP, 480 px | 2.0 | 10.3 | 0.0 | 0.1 | 0.0 | 0.1 |
| Photo 12 Mpx to JPEG, 480 px | 1.9 | 0.3 | 0.0 | 0.1 | 0.1 | 0.2 |
| Photo 12 Mpx to WebP, 1920 px | 23.0 | 243.0 | 0.4 | 0.5 | 0.5 | 1.0 |
| Photo 12 Mpx to JPEG, 1920 px | 16.5 | 2.8 | 0.5 | 0.6 | 0.6 | 2.6 |
| Photo 12 Mpx to WebP, 1920, 960 and 320 px | 31.5 | 291.8 | 0.6 | 0.7 | 0.7 | 1.4 |
| Screenshot 1920x1080, PNG to lossless WebP | 27.8 | 21.3 | 0.4 | 0.3 | 0.3 | 0.5 |
| Photo 12 Mpx to AVIF, 480 px | 4.2 | – | – | 0.0 | 0.0 | – |

## Size and quality

A program that is fast because its files are larger or worse has not done the same work. These are the files made above on x64, at quality 80. SSIM (1 is the same picture) and dB (more is nearer) compare with the original shrunk by definition.

| 360x480 px | Resized as | Resize alone, dB | WebP, KB | SSIM | dB | JPEG, KB | SSIM | dB | AVIF, KB | SSIM | dB |
|---|---|---|---|---|---|---|---|---|---|---|---|
| Kadr | values | 42.5 | 40.7 | 0.9693 | 31.7 | 45.6 | 0.9531 | 29.9 | 30.1 | 0.9527 | 30.2 |
| ImageSharp | values | 39.6 | 40.1 | 0.9669 | 31.4 | 48.1 | 0.9536 | 29.9 | – | – | – |
| SkiaSharp | values | 32.9 | 36.9 | 0.9373 | 29.6 | 43.7 | 0.9301 | 28.7 | – | – | – |
| Magick.NET | values | 38.1 | 44.2 | 0.9667 | 31.2 | 49.5 | 0.9501 | 29.6 | 30.9 | 0.9500 | 30.2 |
| NetVips | values | 45.8 | 43.4 | 0.9733 | 32.0 | 49.6 | 0.9572 | 30.2 | 30.2 | 0.9574 | 30.7 |
| MagicScaler | light | 36.9 | 42.5 | 0.9669 | 30.7 | 48.9 | 0.9513 | 29.3 | – | – | – |

| 1440x1920 px | Resized as | Resize alone, dB | WebP, KB | SSIM | dB | JPEG, KB | SSIM | dB |
|---|---|---|---|---|---|---|---|---|
| Kadr | values | 40.5 | 473.1 | 0.9606 | 33.9 | 554.5 | 0.9455 | 32.4 |
| ImageSharp | values | 40.5 | 489.1 | 0.9552 | 33.7 | 587.4 | 0.9467 | 32.6 |
| SkiaSharp | values | 33.8 | 429.2 | 0.9190 | 31.1 | 539.2 | 0.9231 | 30.9 |
| Magick.NET | values | 41.9 | 526.8 | 0.9637 | 34.3 | 612.1 | 0.9497 | 32.8 |
| NetVips | values | 42.1 | 522.5 | 0.9620 | 34.2 | 612.4 | 0.9499 | 32.8 |
| MagicScaler | light | 40.5 | 527.6 | 0.9616 | 33.8 | 618.7 | 0.9486 | 32.6 |

| Screenshot, lossless | KB | Every pixel the same |
|---|---|---|
| Kadr | 205.5 | yes |
| ImageSharp | 256.1 | yes |
| SkiaSharp | 380.5 | yes |
| Magick.NET | 242.9 | yes |
| NetVips | 255.8 | yes |
| MagicScaler | 255.8 | yes |

The setting "80" does not mean the same everywhere, and the filters above differ. So here are the encoders alone, without resizing, on the 24 Kodak photos: how large are all the files together when they are equally near to the original.

| WebP, 24 photos | KB at quality 80 | SSIM at quality 80 | KB at SSIM 0.95 | KB at SSIM 0.97 | KB at SSIM 0.98 | Quality like Kadr at 80 |
|---|---|---|---|---|---|---|
| Kadr | 1354 | 0.9594 | 1147 | 1676 | 2165 | 80 |
| ImageSharp | 1385 | 0.9584 | 1206 | 1764 | 2285 | 80 |
| SkiaSharp | 1399 | 0.9587 | 1211 | 1768 | 2281 | 80 |
| Magick.NET | 1401 | 0.9589 | 1209 | 1765 | 2277 | 80 |
| NetVips | 1401 | 0.9589 | 1209 | 1765 | 2277 | 80 |
| MagicScaler | 1403 | 0.9589 | 1211 | 1767 | 2280 | 80 |

| JPEG, 24 photos | KB at quality 80 | SSIM at quality 80 | KB at SSIM 0.95 | KB at SSIM 0.97 | KB at SSIM 0.98 | Quality like Kadr at 80 |
|---|---|---|---|---|---|---|
| Kadr | 1682 | 0.9536 | 1627 | 2676 | 3602 | 80 |
| ImageSharp | 1799 | 0.9537 | 1714 | 2479 | 3200 | 80 |
| SkiaSharp | 1784 | 0.9536 | 1698 | 2477 | 3200 | 80 |
| Magick.NET | 1784 | 0.9533 | 1734 | 2891 | 3895 | 80 |
| NetVips | 1808 | 0.9536 | 1751 | 2890 | 3929 | 80 |
| MagicScaler | 1809 | 0.9536 | 1735 | 2658 | 3691 | 80 |

| AVIF, 24 photos | KB at quality 80 | SSIM at quality 80 | KB at SSIM 0.95 | KB at SSIM 0.97 | KB at SSIM 0.98 | Quality like Kadr at 80 |
|---|---|---|---|---|---|---|
| Kadr | 1031 | 0.9504 | 1044 | 1557 | 2039 | 80 |
| ImageSharp | cannot write it | | | | | |
| SkiaSharp | cannot write it | | | | | |
| Magick.NET | 1919 | 0.9782 | 1050 | 1582 | 2030 | 62 |
| NetVips | 1934 | 0.9803 | 1001 | 1500 | 1948 | 61 |
| MagicScaler | cannot write it | | | | | |

- **WebP.** At the same SSIM the files of Kadr are 5% smaller than those of libwebp, which SkiaSharp, Magick.NET, NetVips and MagicScaler use.
- **JPEG.** At 0.95 Kadr is 4% smaller than SkiaSharp and 5% smaller than ImageSharp. At 0.97 and 0.98 those two are smaller, by 7% and 11%. From quality 90 on Kadr, Magick.NET and NetVips save colours at full resolution and MagicScaler at half of it, while SkiaSharp and ImageSharp keep a quarter at every quality, as the headers of the files say. This SSIM sees only luma, so it counts the better colours as nothing but size.
- **AVIF.** NetVips makes the smallest files, 4% smaller than those of Kadr.
- **The lossless screenshot.** The file of Kadr is the smallest here, a fifth smaller than those of ImageSharp, NetVips and MagicScaler. Do not expect that of every screenshot: this one has a photo in it, and it is one of the pictures that the last change in our encoder was made for. On [eleven other pages](writing.md) with photos in them, kept apart for the purpose, our files are just under 1% smaller than those of libwebp. Magick.NET has to be told quality 100 to be lossless at all. SkiaSharp takes the [least effort of libwebp](https://github.com/google/skia/blob/main/src/encode/SkWebpEncoderImpl.cpp), so it is the fastest, and its file is the largest. For MagicScaler the effort is set to what libwebp does by default.
- **SkiaSharp at 480 and 1920 px.** Its files are the smallest because the photo in them is softer: SSIM is lower. In part that is the filter, Mitchell, and in part less effort in WebP, method 3 where libwebp has 4.

## How it is measured

- **The photo** is made of 32 of the [Kodak photos](https://r0k.us/graphics/kodak/), 4032×3024 pixels, saved as a JPEG of 3.3 MB lying on its side, with an EXIF tag that says how to turn it and a place in GPS. The program downloads the photos and checks their SHA-256. One such sheet has more detail in a pixel than a photo from a phone, so files are larger and encoders slower than in life. **The screenshot** is drawn by the program.
- **The work** is the same for all: read, turn upright, shrink, convert to sRGB, leave out the metadata, save. ImageSharp 3 cannot convert colours, but this photo has no profile, so nobody had to.
- **As their documentation advises.** All but MagicScaler, which does it by itself, are told to decode a JPEG small where they can: `TargetSize` in ImageSharp, `GetScaledDimensions` in SkiaSharp, `jpeg:size` in Magick.NET, `Thumbnail` in NetVips. MagicScaler sharpens by default; that is switched off, because the others do not.
- **Quality** is 80 for JPEG and WebP. For AVIF the number means something else in every program, so each has the one with which its SSIM on the Kodak photos equals that of Kadr at 80: 62 in Magick.NET, 61 in NetVips.
- **Speed** is measured with [BenchmarkDotNet](https://benchmarkdotnet.org/articles/guides/choosing-run-strategy.html), every library in a process of its own that may use one core; macOS does not offer that, so there it is only told to use one thread. Each result is made 40 times before anything is measured, because .NET compiles code for good only after thirty calls: with ten runs ImageSharp and MagicScaler looked up to three times slower than they are. Then come twelve runs, and the tables show their median on the clock. The program prints the least processor time too, which on Linux is almost the same, and both again with the default settings, where a library may use every core.
- **The judge.** Results are read by Skia, AVIF by libvips, and never by Kadr. They are compared with the original before it became a JPEG, shrunk in double precision with a Lanczos filter of three lobes. MagicScaler averages light instead of the values in the file, which is right as well, so it is compared with a reference made in the same way. NetVips uses the same filter as the reference, which favours it in the column "Resize alone"; Kadr uses Catmull-Rom.
- **One picture is not all pictures.** The sizes of the encoders come from 24 photos, the rest from one photo and one screenshot. Yours may give another order, so try a few of them: the code of each library is short enough to copy.
- **The same colours for all.** The PNG files of Kodak say twice how their colours are meant, in `sRGB` and in `gAMA`. By the specification the first one counts, and five of the libraries go by it, but MagicScaler goes by the second. For the encoders alone `gAMA` is therefore taken out, and the program checks that each library reads exactly the same pixels. A size at some SSIM lies between two that were measured; nothing is guessed beyond them.
- **SSIM** is that of luma, so it does not see colours.

## Repeat it

You need the .NET 11 SDK, an hour, and a machine that is not busy.

```
# everything, with fewer runs
dotnet run -c Release --project bench/Kadr.Compare

# only the speed of two libraries, with more runs
dotnet run -c Release --project bench/Kadr.Compare -- speed --precise --libraries Kadr,NetVips
```

The parts are `speed`, `memory`, `quality`, `avif`, `behaviour` and `published`. The last one publishes a small program with each library and needs a C compiler for NativeAOT. Results are written to `artifacts/compare`, with those of BenchmarkDotNet next to them.
