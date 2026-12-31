# Files we read

## Agreement with Skia

570 files made from the 24 Kodak photos (see `eng/make_corpus.py`): every pixel of JPEG, WebP, BMP, GIF and photographic PNG is the same. So it is in the 131 WebP files with which libwebp itself is tested. PngSuite: at most 1 per channel, from 16-bit samples; the damaged files are refused. Display P3, Adobe RGB, Rec. 2020 and linear profiles: at most 2 per channel. The result is the same on x64 processors with and without AVX2 and on ARM64 (Apple M2, macOS), where all tests pass too.

Profiles with tables are checked in three ways. Eleven made in the tests describe colours known from a formula: at most 3 per channel from the exact answer, 6 where the profile itself keeps only whole steps. Three of real printers, on a chart and a photo, against Little CMS 2.17 going to sRGB as a version 2 profile: at most 5, 0.15 on average, apart from a few nearly black mixtures that no printer would use, where the two blend differently. Against Skia at most 3, except for 16-bit Lab of the older kind and tables leading to XYZ: there Skia gives other colours than Little CMS and we do, for example 253, 254, 255 for white paper.

Colours of a print profile are shown as measured, as browsers do. Black ink on paper is not quite black, and it stays so; programs with "black point compensation" would darken it. Little CMS does so on its own when the sRGB it goes to is a version 4 profile, like the one it makes itself.

## AVIF

The container, the decoder of AV1 pictures and the way back to red, green and blue are written from the specifications of the Alliance for Open Media and public descriptions of HEIF. It is the largest codec here: 4,600 lines and 143 KB of the library, 30 of them tables.

**Agreement.** An AV1 decoder may not differ from another by a single level, so every sample was compared with dav1d before the colours are converted.

| Encoder | What was varied | Files | Different |
|---|---|---|---|
| libaom, SVT-AV1, rav1e | 8, 10 and 12 bits; 4:2:0, 4:2:2, 4:4:4 and grey; quality from lossless to the worst; sizes from 1×1; tiles; segments; quantizer matrices; palettes; every filter; stored narrower than shown; film grain | 316 | none |
| the same, for screens | blocks copied from elsewhere in the picture | 35 | none |
| libaom, SVT-AV1 | 12 megapixels | 4 | none |

The result is the same on x64 with and without AVX2 and AVX, on ARM64, and for the files in the tests also without any vectors.

After the conversion to RGB, 114 sample files of the AVIF specification were compared with libavif: at most 4 levels apart, and in blue up to 11. The difference is not ours: on 14 files, among them one with those 11, both were compared with exact arithmetic on the same samples. We are at most 0.52 off, which is rounding, and libavif, which calculates with fewer bits, up to 4.6 in most and 11 in that one. Four sample files with a crop could not be compared, because the program around libavif ignores it; a test compares a crop with the whole picture instead.

**Time** on one thread for 12 megapixels in 4:2:0, best of several, in milliseconds. dav1d is ffmpeg as a whole program on the same file, and has assembly for every step.

| | Apple M2 | Xeon E5-2660 v2, very busy |
|---|---|---|
| AV1 to samples, four files with and without each filter | 300 | 910–1000 |
| the same with dav1d | not measured | 330–390 |
| AVIF to RGB | 380 | 1090 |
| AVIF to a WebP of 1000 px | 470 | 1260 |
| AVIF with transparency to a WebP of 1000 px | 800 | 2360 |
| the first photo after a start, to a WebP of 1000 px | 720 | 2200 |

About 40% is reading numbers with changing probabilities, one after another. Learning the probabilities with vectors or without jumps was tried and gave nothing. Neither did compiling every method for good at once: the first photo even took 40 ms longer, because many of them run only now and then. So only those with loops are marked.

**Memory** for 8000×8000 pixels, the highest of the whole process: 522 MB to 480 px, 583 MB to a JPEG in full size, 879 MB with 4:4:4 and transparency. The samples of the whole picture have to be there before the last filters.

**Broken files:** 423,000 on .NET 10 and 11 gave no exception. The size in the container has to be that in the AV1 data. The parts of a grid may share their data, but not without limit: a file of 46 KB with 15,000 times the same noise would have taken half a minute, and is refused now.

**Not there, and refused as `NotSupported`:** a picture in several layers, a picture that needs other frames of a video, protected pictures, HEVC in the same container, and colours stored as ICtCp or in other ways that are not used for photos. A crop to a part of a pixel is rounded.

## HDR

PQ and HLG are turned into light by the formulas of BT.2100, HLG for a screen of 1000 nits. The white of paper, 203 nits (BT.2408), becomes 229 of 255, and everything up to about 90 nits stays exactly as bright as it was. What is above goes along the curve of BT.2390 up to the peak of the photo. The peak is its brightest pixel (`clli`, `cLLI`), else that of the screen on which it was made (`mdcv`, `mDCV`), else 1000 nits, and never more than 4000, because room for a few sparks would make all the rest darker.

Red, green and blue are made darker by the same factor, so the hue stays. A colour outside sRGB moves towards grey of the same brightness; that begins a little before the edge, so that two such colours stay different. Making each channel darker alone was tried: skies and faces turned white. So was measuring the brightest channel before the change of primaries: orange became pink.

**Exactness.** Against the same formulas in double precision, on random colours in two sets of primaries: less than 1.1 levels off. Grey stays grey to the last bit. The result is the same on every processor. The colours are converted before 10, 12 or 16 bits become 8: a grey ramp then has every level. From 8 bits a ramp in PQ reaches 148 of 256, which is seen as bands.

**By eye and against ffmpeg,** on four frames of the film Cosmos Laundromat that Netflix gave to the AVIF test files, both in HDR and as graded by hand for ordinary screens. Read as sRGB they were grey and flat; now they have the colours and the contrast of the graded ones. Mean difference in levels:

| Frame | From ours to ffmpeg, `mobius` | To the graded one: read as sRGB | ours | `mobius` | `hable` |
|---|---|---|---|---|---|
| 01000 | 2.2 | 23.6 | 19.1 | 17.3 | 7.1 |
| 01650 | 4.4 | 20.7 | 19.6 | 15.9 | 5.9 |
| 07296 | 1.6 | 29.1 | 11.9 | 11.5 | 7.9 |
| 12920 | 6.5 | 38.0 | 17.5 | 13.9 | 10.0 |

Ours are brighter than the graded ones. `hable` is closer to them because it darkens the whole picture, white paper too, which would be wrong for most photos. These files do not say how bright they are and reach 3000 to 10,000 nits, so the brightest places, such as the light around the bush in 01650, become one flat colour.

**Speed**, in milliseconds on one thread of a laptop, the same file marked as sRGB / PQ / HLG:

| | read | to a WebP of 1000 px |
|---|---|---|
| 10.5 Mpx, 1.2 MB, full of detail | 399 / 492 / 491 | 442 / 510 / 537 |
| 12 Mpx, 0.25 MB, blurred | 236 / 332 / 350 | 312 / 403 / 409 |

## TIFF

For scans and faxes. Browsers do not show TIFF and few applications expect it, so it is read only where `PhotoLimits.Formats` has it. Written from TIFF 6.0 with its supplements, and from ITU-T T.4 and T.6. It adds 28 KB to the library.

**What is read.** Both orders of bytes; strips and tiles; 1, 2, 4, 8 and 16 bits, of 16 the upper eight; grey from either end, palette, RGB, CMYK, opacity, all of them also in separate planes; differences between neighbours; bits in either order; the turn, and an ICC profile. Packed as nothing, PackBits, LZW, Deflate, fax of group 3 in one and two dimensions and of group 4, and JPEG. A file may have 10,000 pages; small copies and masks among them are not counted.

**Agreement** with libtiff 4.7.1, through Pillow 12.1:

| | Pages | Different |
|---|---|---|
| Written by libtiff, read by both: fax, LZW, Deflate, PackBits, JPEG, 1×1 to 2480×3508 | 970 | none |
| Written by the tests, read by both | 1984 | see below |
| The sample files of libtiff that both can read | 30 | see below |

Of the 1984 pages 1650 are the same, and so is every fax. 216 with colours multiplied by their opacity are one level apart, because Pillow cuts where we round. The other 118 Pillow reads wrongly: 16-bit planes that are not packed, 16-bit grey where zero is white, which it does not turn round, and grey with opacity in planes, whose opacity it leaves out. Two of the sample files differ for the first of these reasons; we read them as we read their twins without planes. Another one is a level apart, again by rounding.

**Time** for a page of A4 at 300 dpi, 2480×3508, in milliseconds on one thread of a busy i7-12700H, best of several; ImageSharp is 3.1.12.

| | File | Kadr | ImageSharp | Kadr, to a WebP of 1000 px |
|---|---|---|---|---|
| Black and white, fax group 4 | 55 KB | 12 | 36 | 126 |
| Black and white, fax group 3 | 208 KB | 12 | 52 | 123 |
| Black and white, LZW | 145 KB | 12 | 20 | 124 |
| Grey, LZW | 6.7 MB | 78 | 127 | 146 |
| RGB, not packed | 24.9 MB | 5 | 21 | 65 |
| RGB, LZW with differences | 11.0 MB | 183 | 262 | 252 |
| RGB, Deflate with differences | 9.5 MB | 91 | 83 | 150 |
| RGB, JPEG | 1.2 MB | 54 | 69 | 132 |

**Memory:** a blank fax of 8000×8000 pixels to 480 px took 295 MB as the highest of the whole process. The page is there whole, with four bytes a pixel; strips and tiles are unpacked row by row.

**Broken files:** 2.8 million damaged TIFF files through the decoder on .NET 11, a ninth of them still readable, gave no exception, nor did 105,000 damaged files of every format on the whole way. A file of 1 MB with 97,500 tiles took under a second.

**Many pages.** Every table of a TIFF leads to the next, so to find a page all before it have to be gone through. That is done once for a call: 1000 pages out of 10,000 small ones take 0.9 s of processor time, and 6 s when it was done for every page.

**Damaged faxes.** In group 3 a mark before every row tells where to go on, so a row that cannot be read is replaced by the one before it. In two dimensions the rows that depend on it are lost too, up to the next that stands alone. More than one row in twenty, or more than five together, and the page is damaged; HylaFAX uses the same numbers by default. With one wrong bit at any place of a sample, 4518 of 4518 files were read in one dimension and 3327 of 3350 in two. Of 36 worse damaged pages in one dimension 28 came out the same as in FFmpeg 6.1; in two dimensions the rows differ, about as many are wrong, and six very bad ones are refused. The result does not say that rows were replaced. Group 4 has no marks and is refused.

**Faxes with half the rows**, 204 × 98 to the inch, are read with every row twice, as if they were 204 × 196. `Photo.Inspect`, crops and limits see that size too. Faxes of 204 × 391 come out as they are stored, too high.

**Not there, and refused as `NotSupported`:** BigTIFF, JPEG in the old way (6), LZW in the old order of bits, YCbCr without JPEG, Lab, 10, 12, 24 and 32 bits, numbers with a sign or a point, inks other than CMYK, more than eight channels, tiles far larger than the page, and the raw photos of cameras. The opacity of a CMYK page is ignored, and the page is opaque.

## Only the metadata

`KeepEncoded` copies the compressed picture into a new file and leaves out everything that is not needed to show it. What stays is a list, not what goes, so an unknown kind of metadata goes as well. When the decoder finds more in the compressed data than the picture, the photo is saved anew: behind the checksum of a PNG, before a marker inside a JPEG scan, at the end of a part of a WebP. Of 834 files at hand this concerned none but three WebP with two or three zeros there, which are let through.

- The new file is the one that is decoded, so what is handed out has been read in full, as with every other result.
- It is only for a picture that is upright and in sRGB. The orientation and the profile are metadata too, and without them the colours or the way up would change.
- Pixels under full transparency can carry a picture that nobody sees. When any of them has a colour, the photo is saved anew.
- A JPEG in inks is always saved anew, because not every program shows it. So is a file with anything unusual in it.

An 8000×8000 JPEG of 30 MB takes a third of the time that saving it anew does.

## Colours

- A photo in Display P3, whose numbers grow with light as in sRGB, is converted after the resize, on far fewer pixels. That differs from converting first by 1.4 levels of 255 on average between neighbouring pixels of strong contrast, and neither way is always the closer one to a mix of real light. Profiles with another scale are converted first.
- A photo whose colour description is damaged or of a kind we do not know is read as if it were sRGB.
