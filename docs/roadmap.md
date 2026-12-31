# Roadmap and measurements

Goal: no dependencies, and better than ImageSharp at the one thing Kadr does. The first half is done; Skia is only in the tests, as the judge.

| Part | State |
|---|---|
| Format, size and limits | ours |
| EXIF orientation, crop, resize, background under transparency | ours |
| PNG, read and write | ours |
| JPEG, read (baseline, progressive, CMYK, YCCK, restart markers, 1/2, 1/4 and 1/8 size) | ours |
| GIF (one frame or all) and BMP, read | ours |
| Colours: ICC with primaries and curves, `cICP`, `gAMA`, `cHRM` | ours |
| Colours: HDR (PQ and HLG, in `nclx`, `cICP` and ICC profiles with `cicp`) to sRGB | ours |
| Colours: ICC with tables, mostly print profiles (`mft1`, `mft2`, `mAB`; three channels and four inks) | ours |
| JPEG, write (4:2:0, from quality 90 up and for documents 4:4:4, fitted Huffman tables, coefficients chosen by their cost) | ours |
| WebP, read (lossy, lossless, transparency, one frame of an animation or all) | ours |
| WebP, write (lossy, lossless, transparency, animations) | ours |
| Photos of documents: finding the sheet, laying it flat, even light | ours |
| AVIF, read (one picture or a grid, all depths and samplings, transparency) | ours |
| AVIF, write (8 bits, 4:2:0, transparency) | ours |
| TIFF, read when asked for (scans and faxes, several pages) | ours |

## Order

1. Speed where others are still ahead: reading on ARM.
2. Output to a stream.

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

## Photos of documents

The sheet is looked for in a picture of 400 px: edges, then lines, then every four lines that could be a sheet. A small network of 28 inputs and 12 hidden units goes through all of them and keeps the best 48. A second one looks closer at those: at each side alone, at what lies beyond it, and at the other candidates around it and inside. Something that covers less than a tenth of the photo has to be surer than the rest, because on a photo of a sheet it is more often a stamp or a table printed on it. The sides of the winner are then measured again at 1000 px. When there is doubt the whole photo stays.

**What the numbers were learned from.** `eng/train_page.py` makes `Page.bin` (2,320 numbers, SHA-256 `4b671057feeafb9af431631f3174ee222ff46bb7e79e4d08860a92a921f8a8f9`) from drawn photos (5,400 for the first network, 5,700 for the second) and from real ones: 98 receipts of a [data set of restaurant receipts](https://doi.org/10.5281/zenodo.13688441), 720 frames of SmartDoc 2015, both CC BY 4.0, and 794 photos without a sheet from COCO train2017 and Wikimedia Commons, most of them also turned, cut and lit in other ways. The receipts were sorted by the SHA-256 of their files, and every other one was kept for the test. Of SmartDoc the documents 1 to 3 of each kind were for learning and 4 and 5 for the test, so no page is in both; the tables they lie on are the same five. The threshold was chosen on the learning part, each photo judged by a network that had not seen it.

**Real photos.** Measured once, after everything was settled, on photos that were not learned from; those from Commons were seen when they were chosen. DocScanner is CC BY-NC and was only measured. An earlier try of the same work had been measured on these receipts by someone else, and its result was known, but nothing was chosen by it. "Right" means that sheet and outline have at least 90% of what they cover in common, "cut" that more than 10% of the sheet in the photo is lost.

| | photos | before: found, right, cut | now: found, right, cut |
|---|---|---|---|
| Receipts, the half kept for the test | 98 | 34, 29, 1 | 63, 56, 0 |
| SmartDoc, documents 4 and 5 | 600 | 271, 269, 2 | 451, 440, 2 |
| DocScanner | 160 | 124, 121, 0 | 126, 121, 0 |
| One sheet, Wikimedia Commons, judged by eye | 29 | 15, 14, 1 | 20, 19, 0 |
| No sheet: COCO val2017 | 400 | 8 | 3 |
| No sheet: BSDS500, Kodak, Commons | 344 | 0 | 0 |

The corners given for the receipts often follow the print and not the paper: the 7 found but not right all keep about 95% or more of what was marked, and take more around it. In COCO the three are a microwave oven, the door of a refrigerator and a photo in a frame, none a sheet. On 30 receipts of CORD-v2, looked at but not learned from, 7 found became 16; one of them, as before, loses the last line of small print. Still weak: white paper on white paper, paper on a pile of paper (on the fifth table of SmartDoc none of 120 is found rightly; in 9 the whole table is taken for the sheet), receipts bent so much that no side is straight, and tickets with a pattern.

**Drawn photos.** This table is from the version before, with one network, and was not made again. Sheets of six kinds on seven kinds of ground, with perspective, shadows, warm light, curled edges, fingers, noise and JPEG, 600 with a sheet and 400 without. None of them was used for learning or for choosing a threshold, and the pictures behind the sheets are others. Right means that no side is off by more than 2% of the diagonal.

| | Kadr | Apple Vision |
|---|---|---|
| Whole sheet in the photo (432): found | 92.1% | 94.2% |
| found and right | 91.2% | 79.4% |
| error, middle and 95th percentile, % of the diagonal | 0.01, 0.09 | 0.38, 0.63 |
| Sheet that fills the photo (21): cut out by mistake | 0 | 4 |
| No sheet (400): found by mistake | 0 | 18 |

Real sheets are not as flat as drawn ones, so in life the error is larger than 0.01%. White paper on white paper (75% found) and on a checked cloth (72%), and sheets held in a hand (75%) are the hardest. When a sheet reaches out of the photo, 28% are found and 22% are right; the rest stay whole photos, and 9 of 147 were cut wrongly. The proportions of the sheet are off by 0.3% at the 95th percentile and by 4% at most.

Drawn again in another way (`train_page.py draw`, 1,000 photos with other grounds than those for learning, much harder: folds, crumpled paper, shadows as dark as the table), the version before found 417 of 803 sheets, 338 rightly, and cut 75. Now it is 441, 410 and 13. On 197 grounds without a sheet both see one twice.

**Which way up?** `PhotoDocument.Upright` turns the page by quarters until its text is upright, and says "not clear" by leaving it alone. It is off unless asked for. The letters are found in a copy of at most a million pixels and put in lines, which tells lines across the page from lines down it. Up to 64 pieces of the lines, 24 by 64 pixels each, then go through a small convolutional network that says how much more a piece looks like text upright than like text upside down. The page is turned only when the pieces agree far more than chance would have it, and when each says enough on average, because rows of the same bar over and over also agree.

The network has 19,124 numbers, `Upright.bin`, SHA-256 `8f14dbea7aab65277bf8793f2de8f6de1116a1590a296c1ad8697d4880ac34a2`. `eng/train_upright.py` makes it from pictures that it draws itself: words in about 120 fonts of Google Fonts (the SIL Open Font License, two of them the Apache License 2.0), bent, blurred, faded and saved as JPEG, and dirt, bars and shapes of which it should have no opinion. No photo was used for learning, and neither the fonts nor the pictures are in the library. The margins were chosen on the photos of the table, except for the half of the receipts marked as kept, which was measured once, after everything was settled. The sheets were laid flat first, by the corners that come with the sets, and each was tried in all four positions.

| | photos | upright: turned by mistake | turned by 90, 180, 270: put right | put wrong |
|---|---|---|---|---|
| Receipts, the half kept for the test | 98 | 0 | 96.9% | 0 |
| Receipts, the other half | 98 | 0 | 99.0% | 0 |
| DocScanner, print | 120 | 0 | 99.2% | 0 |
| Documents from Wikimedia Commons | 47 | 0 | 79% | 0 |
| SmartDoc, frames of video | 180 | 0 | 27% | 0 |

All others stay as they were. None of 363 photos turned by mistake still leaves room for almost 1 in 100. In the frames of SmartDoc the small letters are about 3 pixels high; a program that reads text finds at most three words in any of them, and here most of them are simply not clear. With them the share put right is 73%, without them 96%.

None of 603 other pictures was turned while upright: 424 photos of COCO, BSDS500 and Kodak without a document, 45 pictures from Commons without enough print, 40 pages of handwriting, and 94 drawn pages that were empty or had only a drawing, an empty table, handwriting, or Chinese, Japanese, Korean, Arabic, Hebrew, Thai or Hindi text. Such text and handwriting are often put right when turned, but do not rely on it. Drawn pages in fonts that were not learned from were put right in 95% (Latin, 60 pages), 100% (Cyrillic, 30) and 99% (Greek, 30), and none wrongly. The whole way, with the sheet found by itself, on DocScanner: none of 120 turned by mistake, 96% put right, none wrongly. In 6 of those 480 results a thumbnail lay another way than the large picture. Since then the answer comes from one picture of the sheet on white, the same for every size, background and order of requests. It takes up to 20 ms for a page of 1400 by 1980 pixels on one thread of a laptop, and mostly a second read of the photo. The answer is the same on every processor.

**Can it be read?** 50 drawn 12-megapixel photos, read by Apple's text recognition; the share of words that came out right, in any order.

| | Without the mode | With it |
|---|---|---|
| The photo itself | 79.5% | |
| 2000 px, JPEG 80 | 91.3% | 97.4% |
| 2000 px, at most 150 kB | 89.6% | 97.4% |
| 2000 px, at most 80 kB | 83.5% | 95.9% |

Counting characters in the order they are read, 95.2% become 97.3% at 2000 px, but receipts get worse, from 88.7% to 85.1%: laid flat, the names and the prices are read as two columns. Straightening does most of it. Even light and crisper letters are for people; the program reads the sheet as well without them.

**Even light.** The paper is made white where it is paper, and coloured ink stays coloured. Without a sheet the light is touched only when nearly all of the photo looks like paper with print on it, and not at all when there may be a sheet somewhere in it. Of the 24 Kodak photos, in colour and in grey, none changes. Something else can still pass for paper: the light changed in 20 of the 400 drawn photos without a sheet, 15 bare wooden tables and 5 views of sea, beach or sails. Coloured paper becomes white, and faint print stays faint. Where a shadow ends sharply the light is measured finely along its edge: on 60 drawn photos made once with a shadow and once without, 0.07% of the paper stays grey instead of 0.44%, and the print is as dark as without the shadow. At the corner of a shadow a small spot can stay.

**Colour in a JPEG.** At quality 80 keeping all colour (4:4:4) makes the file 17% larger. Text was read equally well either way, but small red and blue letters are 2.8 dB closer to the original, and 1.8 dB when both files are of the same size.

**Cost.** On the M2 a 12-megapixel JPEG to a JPEG of 2000 px takes 112 ms of processor time instead of 78, of which 29 are the search. That was before the second network; measured side by side on another computer, eight photos of 12 megapixels each took as long as before, within the noise. In its full size a 64-megapixel JPEG takes 583 MB instead of 119, because the sheet cannot be turned row by row; at 2000 px 118 MB instead of 66. A cancelled call ended after at most 0.12 s.

## Only the metadata

`KeepEncoded` copies the compressed picture into a new file and leaves out everything that is not needed to show it. What stays is a list, not what goes, so an unknown kind of metadata goes as well. When the decoder finds more in the compressed data than the picture, the photo is saved anew: behind the checksum of a PNG, before a marker inside a JPEG scan, at the end of a part of a WebP. Of 834 files at hand this concerned none but three WebP with two or three zeros there, which are let through.

- The new file is the one that is decoded, so what is handed out has been read in full, as with every other result.
- It is only for a picture that is upright and in sRGB. The orientation and the profile are metadata too, and without them the colours or the way up would change.
- Pixels under full transparency can carry a picture that nobody sees. When any of them has a colour, the photo is saved anew.
- A JPEG in inks is always saved anew, because not every program shows it. So is a file with anything unusual in it.

An 8000×8000 JPEG of 30 MB takes a third of the time that saving it anew does.

## Knowing a photo again

`Fingerprint` holds for each of the 64 slowest waves of light in the picture whether it is above or below the middle one. It is taken from the result, so it costs next to nothing beside the decoder. Measured on 1,456 photos of COCO and BSDS, 1,059,240 pairs:

| distance | different photos taken for the same |
|---|---|
| up to 10 | 0 |
| up to 12 | 3 |

| what happened to the photo | farthest | over 10 |
|---|---|---|
| 320 px, JPEG quality 30 | 4 | 0 |
| 320 px, JPEG quality 10 | 6 | 0 |
| 120 px | 10 | 0 |
| WebP quality 50 | 6 | 0 |
| grey | 6 | 0 |
| darker | 4 | 0 |
| lighter by 20% | | 0.8% |
| 2% cut off each side | | 0.8% |
| 5% cut off each side | | 46.5% |
| a large watermark | | 58% |
| a white frame of 5% | | 88% |

So it finds the same photo after resizing and compression, not after cropping, framing or turning.

It is of no use for documents. Three different applications written on the same form were 2 to 10 apart, because the sign says where it is dark, not what is written there. Whoever looks for an invoice that came twice should compare its number.

## Finding the subject

`PhotoFit.Smart` cuts off what matters least. The whole photo is first resized so that it covers the size asked for, and a copy of about 7,000 pixels goes through a convolutional network of 13,000 numbers that gives every place a weight. The part that holds the most of it stays, with some preference for the middle. On an Apple M2 a square of 400 px from a photo 3840 px wide takes 44 ms instead of 40.

The network was trained by `eng/train_subject.py` on 30,000 photos of COCO 2017 and is checked on 2,500 others. In them people have marked persons, animals, vehicles, food and other things, and the places of eyes, noses and ears. Every photo is cut to 1:1, 9:16 and 3:1. Things count by the square root of their area, persons half as much again:

| | Things kept | The main one kept | Half of it lost | Faces whole |
|---|---|---|---|---|
| The middle, as `Cover` does | 76.0% | 81.9% | 14.7% | 56.6% |
| libvips 8.18, `entropy` | 75.6% | 80.0% | 16.2% | 58.3% |
| libvips 8.18, `attention` | 70.9% | 75.5% | 20.9% | 57.3% |
| Edges, saturation, skin and contrast, weighed by a random search | 78.8% | 83.9% | 12.2% | 60.6% |
| **`Smart`** | **80.4%** | **85.5%** | **11.1%** | **70.5%** |
| The best place for things | 87.9% | 90.8% | 7.2% | 63.7% |

The measure is close to what the network was trained for, and libvips was not made with it in mind; it also saw copies of 160 px. A photo of a kind that COCO does not have, such as a drawing or a product on white, mostly keeps its middle.

A network of 38,000 numbers, trained the same way, was 0.1 points better after a quarter of the training, so the small one stayed. The answer is the same on every processor: the arithmetic goes in the same order whatever the width of its registers, and uses nothing that is rounded differently.

## Choosing the kind of WebP

`PhotoOutput.Auto` saves a lossy file, and also a lossless one when more than 60% of the pixels are equal to the one to the left or the one above. The lossless one is taken when it needs at most a quarter more room, or when the lossy one would have to go below `Quality` to keep to `MaxOutputBytes`. At quality 80, lossless size as a share of the lossy one:

| | Equal pixels | Full size | 1000 px | 480 px |
|---|---|---|---|---|
| Screen 1280×800 | 94% | 0.21 | 0.98 | 1.01 |
| Screen 3840×2400 | 94% | 0.08 | 2.10 | 2.65 |
| Web page | 92% | 0.15 | 1.16 | 1.20 |
| Code editor, dark | 97% | 0.75 | 4.03 | 4.84 |
| Drawing, 12 colours | 99% | 0.25 | 1.83 | 2.34 |
| Scan of text, black and white | 99% | 0.15 | 0.93 | 1.12 |
| Screen with a photo in it | 74% | 3.10 | 3.72 | 3.54 |
| Kodak photos | 1 to 25% | 4.8 to 10.8 | – | 5.2 to 10.6 |

So it pays mostly in full size. Shrinking blends the edges of letters and lines, and lossless files grow with every new colour.

## Animations

With `KeepAnimation` an animated GIF or WebP becomes an animated WebP. The canvas is put together once, frame by frame, and every frame goes the way of a photo: crop, resize, colours, frame around it, logo. Never more than one frame is in memory for each result.

- **What stands still stays still.** The same arithmetic is used for all frames, also when only some of them are transparent. A frame holds only the rectangle that has changed, and in it holes for what has not, so those pixels are never written again. The holes follow either single pixels or squares of 8×8; both are tried on the first frames and on every eighth later, and the smaller file wins.
- **Errors do not add up.** Changes are looked for between the pictures that go in, not in what was saved. In a lossy file a square of 8×8 whose pixels differ by at most 4 levels at quality 80, 5 below that and 2 at 92, from what was last written there counts as unchanged. It is always compared with that and not with the frame before, so a slow change comes in small steps and none is lost.
- **Times.** What asks for 10 ms or less is shown for 100, as browsers do. Frames that repeat the one before make it last longer. The number of repeats is that of the original.
- **Choices for the whole file:** `Smart` looks at the first frame, `MaxOutputBytes` finds one quality for all frames, `Auto` one kind of WebP. JPEG, PNG and `Document` cannot move and are refused as a mistake in the program.

**Agreement.** Every frame of 60 random GIFs (all ways to leave a frame, transparency, small frames, palettes of their own, interlaced rows) is the same as in Skia, and of 60 random WebP animations as well, up to rounding where half transparent pixels are blended. Of 80 such files saved lossless, Skia shows the same pixels, times and repeats as in the original. So does libwebp, called by Pillow, for the six GIFs below in their own size, 675 frames.

**Size.** Six GIFs from Wikimedia Commons, 9.0 MB together: moving dots, a drawing of a sextant, a heart on a transparent ground, two medical scans and an old film, reduced to at most 320 px, quality 80, KB:

| | Dots | Sextant | Heart | Brain | PET | Film | All |
|---|---|---|---|---|---|---|---|
| The GIF in its own size | 398 | 2155 | 3349 | 444 | 1694 | 993 | 9034 |
| Kadr, `WebP` | 1423 | 120 | 245 | 721 | 188 | 270 | 2968 |
| libwebp 1.6.0, lossy | 1559 | 133 | 236 | 664 | 190 | 280 | 3062 |
| ImageSharp 3.1.12, lossy | 1431 | 169 | 245 | 1376 | 181 | 1206 | 4608 |
| Kadr, `WebPLossless` | 206 | 765 | 1215 | 404 | 1686 | 888 | 5164 |
| libwebp 1.6.0, lossless | 377 | 709 | 1140 | 462 | 1747 | 926 | 5362 |
| ImageSharp 3.1.12, lossless | 209 | 800 | 1139 | 464 | 1540 | 927 | 5079 |
| Kadr, `Auto` | 206 | 120 | 245 | 404 | 188 | 270 | 1434 |

libwebp was called by Pillow with method 4 and got the pictures that Kadr had already read and resized; ImageSharp resized them itself. The same quality does not mean the same in all of them: against the lossless pictures Kadr reaches 30.8 to 38.9 dB, libwebp 30.4 to 38.0 on the same files, and is 0.3 dB better in the PET scan and 0.1 in the sextant.

**Where it is weak**

- An ordinary lossy file of a simple drawing with few changes is much larger than a lossless one, 1.4 MB against 0.2 in the first GIF. `Auto` finds that out, and makes both for it.
- When something that was visible becomes transparent, nothing can be laid over it, so the whole rectangle is written again. In a lossy file of a picture with a transparent background, what stands still inside of that rectangle can therefore tremble slightly.
- Next to something that moves, in the same square of 8×8, still pixels may tremble too when the file is smaller that way.
- `MaxOutputBytes` makes the whole animation again for every try, two to four times as a rule.
- In its own size a very large animation takes much memory: three frames of 8000×8000 took 3.1 GB, and 395 MB when reduced to 480 px. `MaxPixels` and `MaxAnimationPixels` are there for whoever cannot give so much.
- There are no frames to begin from in the middle, so a player that jumps has to go through all of them from the start. Browsers do not jump.
- A frame that is cut short makes the file `Damaged`, where a browser shows the frames before it.

## Agreement with Skia

570 files made from the 24 Kodak photos (see `eng/make_corpus.py`): every pixel of JPEG, WebP, BMP, GIF and photographic PNG is the same. So it is in the 131 WebP files with which libwebp itself is tested. PngSuite: at most 1 per channel, from 16-bit samples; the damaged files are refused. Display P3, Adobe RGB, Rec. 2020 and linear profiles: at most 2 per channel. The result is the same on x64 processors with and without AVX2 and on ARM64 (Apple M2, macOS), where all tests pass too.

Profiles with tables are checked in three ways. Eleven made in the tests describe colours known from a formula: at most 3 per channel from the exact answer, 6 where the profile itself keeps only whole steps. Three of real printers, on a chart and a photo, against Little CMS 2.17 going to sRGB as a version 2 profile: at most 5, 0.15 on average, apart from a few nearly black mixtures that no printer would use, where the two blend differently. Against Skia at most 3, except for 16-bit Lab of the older kind and tables leading to XYZ: there Skia gives other colours than Little CMS and we do, for example 253, 254, 255 for white paper.

Colours of a print profile are shown as measured, as browsers do. Black ink on paper is not quite black, and it stays so; programs with "black point compensation" would darken it. Little CMS does so on its own when the sRGB it goes to is a version 4 profile, like the one it makes itself.

## Speed

Milliseconds on one thread, best of at least twelve runs, so after .NET has compiled the code for good. The Xeon had much other work, so there it is processor time (`--cpu` in `bench/Kadr.Bench`). The i7 was not idle either. ImageSharp is 3.1.12, the last version that builds without a licence key, so newer ones may be faster.

| Kadr / ImageSharp / Skia | i7-12700H, Windows | Xeon E5-2660 v2 (2013, no AVX2), Linux | Apple M2, macOS |
|---|---|---|---|
| JPEG 12 Mpx, read | 67 / 78 / 97 | 144 / 261 / 195 | 49 / 95 / 39 |
| Progressive JPEG, 8 photos of 0.4 Mpx, read | 34 / 38 / 34 | 72 / 121 / 113 | 25 / 38 / 20 |
| PNG 12 Mpx, read | 236 / 438 / 245 | 238 / 515 / 275 | 112 / 242 / 163 |
| PNG, 8 photos of 0.4 Mpx, read | 40 / 61 / 55 | 63 / 116 / 76 | 26 / 51 / 36 |
| WebP 12 Mpx, read | 177 / 276 / 174 | 375 / 628 / 421 | 157 / 323 / 125 |
| Lossless WebP, 4 photos of 0.4 Mpx, read | 28 / 56 / 29 | 46 / 160 / 48 | 27 / 48 / 30 |
| PNG 0.4 Mpx, write | 19 / 168 / 64 | 36 / 203 / 85 | 13 / 81 / 35 |
| JPEG 0.4 Mpx, write | 5 / 3 / 6 | 11 / 11 / 12 | 4 / 6 / 3 |
| JPEG 12 Mpx to WebP 480 px | 54 / 153 / – | 163 / 491 / – | 43 / 276 / – |
| JPEG 12 Mpx to WebP 1920 px | 313 / 879 / – | 647 / 2470 / – | 255 / 1759 / – |
| JPEG 12 Mpx to JPEG 1920 px | 112 / 141 / – | 289 / 523 / – | 106 / 235 / – |
| CMYK JPEG 12 Mpx with a print profile, read to sRGB | | 2189 / – / 2574 | 521 / – / 766 |

The rows for PNG and lossless WebP are newer than the others, all three libraries in one run each. The i7 was busier then, so compare it only within a row. The PNG written by all three: 752 / 768 / 762 KB. For CMYK our time includes writing a PNG, which Skia did not do. ImageSharp ignores the profile there.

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

Where there is work left: on ARM Skia reads JPEG and lossy WebP in a fifth less time and writes JPEG faster, and a screenshot is written as a PNG a fifth slower there than before.

The start is a weak side of plain C#: .NET compiles the code while the first photos are made. The hot loops are therefore marked to be compiled for good at once. Processor time for the first 18 photos of 0.4 Mpx turned into JPEG thumbnails, on the old Xeon: 2.3 s in 0.1.0-preview.1, 0.64 s now, and 0.19 s for each further 18. A NativeAOT program has no such start.

How much memory a photo takes, as the highest of the whole process, for 8000×8000 pixels, the default limit:

| | 0.1.0-preview.1 | Now |
|---|---|---|
| JPEG to 480 px | 63 MB | 58 MB |
| Progressive JPEG to 480 px | 256 MB | 78 MB |
| GIF to 480 px | 381 MB | 381 MB |
| Progressive CMYK JPEG to 480 px | 584 MB | 104 MB |
| JPEG to a JPEG in full size | 457 MB | 124 MB |
| JPEG to a WebP in full size | 1222 MB | 419 MB |
| The same, turned by EXIF | 1478 MB | 676 MB |
| JPEG to a lossless WebP in full size | 3586 MB | 905 MB |
| The same, smooth or grey | not measured | 887 and 827 MB |
| PNG with soft transparency to a WebP in full size | not measured | 1598 MB |
| Progressive CMYK JPEG to a lossless WebP in full size | not measured | 1387 MB |

About 50 MB of each is .NET itself and the file. A JPEG is read, shrunk and saved row by row: two rows of its blocks and the rows under the filter are in memory, never the whole picture. A lossy WebP needs the picture twice, so it keeps it as luma and chroma, 1.5 bytes a pixel, and besides that every decision until the chances for them are known. What still needs the whole picture: PNG, WebP, GIF and BMP as a source, a photo turned by EXIF once it has been shrunk, the two lossless outputs, and a JPEG in several scans, where a progressive one keeps two bytes for each sample of the size decoded.

Writing the result to a stream was measured and left out. A photo may be handed out only when it is known to be sound, and that is known at its end, so nothing could be sent sooner. What it would save is the last copy of the file: 14 to 19% of the memory for a JPEG of 64 megapixels saved in its full size, and 3 MB for a photo from a phone.

Taking arrays from a pool was considered and left out. A 12-megapixel JPEG to 480 px takes 2 MB of new arrays in all, to 1920 px 15 to 17 MB, and new arrays of 15 MB cost half a millisecond on the M2, where the whole photo takes 100 to 260. A pool hands out memory with somebody else's photo in it, which is not worth that.

Broken files: on 31 December 2026 the workflow `damage.yml` ran for 15 minutes on two machines of GitHub, x64 and ARM. 1,047 million small damaged files went through the decoders (BMP 548, JPEG 360, GIF 69, TIFF 50, WebP 13, AVIF 6) and 9.6 million of all formats the whole way from the file to the result, on .NET 10 and 11, with and without vector instructions. None gave an exception. It runs again every week with other damage. Earlier 390,000 damaged colour profiles with tables gave none either.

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

**Not there, and refused as `NotSupported`:** BigTIFF, JPEG in the old way (6), LZW in the old order of bits, YCbCr without JPEG, Lab, 10, 12, 24 and 32 bits, numbers with a sign or a point, inks other than CMYK, more than eight channels, tiles far larger than the page, and the raw photos of cameras. A fax with a damaged row is refused as a whole, where other programs repeat the row before. Faxes with fewer rows than columns to the inch come out as they are stored, too flat. The opacity of a CMYK page is ignored, and the page is opaque.

## AVIF files we write

One AV1 picture in 8 bits and 4:2:0, and a second one for transparency, written from the specification in 2,950 lines and 63 KB of the library. It was to stay only if files were at least 15% smaller than our WebP at the same quality and a photo of 480 px took less than 0.3 s on one thread.

**Size at the same quality** against our lossy WebP, the average over the whole range of qualities (BD-rate). libaom is 3.12.1, in Pillow 12.1 with libavif 1.3.0, at speed 6. Smaller is better.

| | SSIMULACRA 2 | Butteraugli, 3-norm | PSNR |
|---|---|---|---|
| 24 Kodak photos at 480 px | −20% | −16% | −10% |
| the same, libaom | −13% | −9% | −19% |
| 8 Kodak photos at 768 px | −24% | −21% | −16% |
| the same, libaom | −16% | −13% | −22% |
| 5 photos at 1800 px | −25% | −22% | −14% |
| the same, libaom | −26% | −16% | −23% |
| 7 screenshots and drawings, 900 to 1280 px | −35% | −38% | −37% |
| the same, libaom | −46% | −46% | −45% |
| the same 7 at 480 px | −26% | −23% | −25% |
| the same, libaom | −32% | −34% | −33% |

A newer libaom, 3.14.1, has caught up. In a separate run on the 24 Kodak photos at 480 px, made by a reviewer with other tools, our files were 3% larger than its by SSIMULACRA 2, 3% smaller by Butteraugli and 5% larger by PSNR.

Single photos at 480 px gain between 12% and 28% by SSIMULACRA 2 and between 10% and 24% by Butteraugli. PSNR gains less because high frequencies get larger steps (quantizer matrices) and calm places smaller ones, which the eye prefers.

**Screenshots and drawings** differ a lot. A logo is 60% smaller, a cartoon 48%, a chart 37%, a table 21%, but a page of text only 7%, and at 480 px that page is 4% larger. There a lossless WebP is the better file anyway: as large as on the screen the text takes 46 KB lossless and 110 KB as AVIF at quality 80, the table 14 and 40, a page of code 34 and 80. The logo, the cartoon, the chart and a page of panels with shadows are 3 to 5 times smaller as AVIF than lossless. AV1 has tools for such pictures, palettes and copies of blocks, that our writer does not use. That is where libaom is ahead.

**Time** on one thread of a laptop: 0.13 to 0.17 s for 480 px, 9 to 10 times that of WebP; 0.35 s for 768 px; 1.4 s for 1800×1012. Above 2 megapixels photos are worked out in a third of the time, which costs 4 to 6% in size: 0.9 s for 1800×1200, 4 to 6 s for 12 megapixels, 5 times that of WebP. Without that, and with blocks of 4 pixels everywhere, it was 16 to 24 s. Beside the picture itself 12 megapixels take 170 MB. Cancelling takes effect within some milliseconds, at 12 megapixels too. Tiles on several threads would be faster still, but a server has other requests for those.

**Transparency** is a picture of its own without colours, at a fine step that does not depend on the quality. On soft and hard edges, shadows and noise no pixel was off by more than 3 of 255. A lossless WebP keeps it exactly. It may take more or less room than there: a circle with a soft edge 3.5 KB against 2.3, a shadow 4.9 against 14, and a fine pattern that repeats 119 against 0.5. Colours are not multiplied by it. Pixels that are not seen at all get the colour of those around them, as in WebP, so nothing of what they were is in the file. libavif (Pillow) and Edge show such files as they should be.

**Agreement.** The decoder here and dav1d see exactly the samples the writer meant, at 82 random sizes from 1×1 to 100×100, with every kind of content in the tests, and with several tiles, and the same transparency. The bytes are the same with and without AVX2, AVX or any vectors on x64. ARM is not checked yet.

**Reading** did not become slower by what the two now have in common: six files of 2 megapixels, one of 1 and one of 12 take the same time as before within the noise of 3%.

**How.** Squares of 64 pixels are divided down to 8×8, whole, in halves or in quarters, and to 4×4 where most pixels equal a neighbour, as in a drawing. In photos blocks of 4 pixels made the result worse by both measures that follow the eye, and took a third of the time. Every block looks at all ways to guess it by a simple transform of the difference, works out the best three with their real prices, and tries other transforms for the winner. Tried and left out: the filter for contours (CDEF), which made Butteraugli and PSNR 2% better, SSIMULACRA 2 1% worse and the time 17% longer.

**Not there:** 4:4:4, 10 bits, lossless, palettes, animations, colour profiles (everything is sRGB), and work on several threads.

## Lossy WebP files we write

24 Kodak photos, the same quality setting: total KB / distance from the original in dB / milliseconds on the old Xeon / on the M2.

| Quality | Kadr | ImageSharp | Skia (libwebp) |
|---|---|---|---|
| 50 | 775 / 32.95 / 1250 / 393 | 810 / 33.16 / 7595 / 4303 | 830 / 33.23 / 2234 / 531 |
| 75 | 1076 / 34.83 / 1620 / 466 | 1130 / 35.04 / 7128 / 4640 | 1148 / 35.09 / 2284 / 634 |
| 85 | 1644 / 37.47 / 1580 / 629 | 1750 / 37.77 / 6556 / 5239 | 1748 / 37.77 / 2889 / 681 |
| 92 | 2379 / 39.77 / 2064 / 717 | 2664 / 40.41 / 6415 / 5810 | 2637 / 40.35 / 2522 / 809 |

The encoders do not mean the same by a quality, so sizes compare only at an equal result. There are two ways to measure it, and they disagree on how much smaller our files are than those of libwebp at its default method 4:

| Total size against libwebp 1.6.0, method 4 | At the same SSIM | At the same PSNR |
|---|---|---|
| 24 Kodak photos, quality 75 | 5.1% smaller | 2.6% smaller |
| 13 other pictures (the samples of scikit-image), quality 75 | 2.7% smaller | not measured |

SSIM is that of the luminance, in a Gaussian window with a sigma of 1.5; PSNR is over red, green and blue. For every photo the size of libwebp's file is interpolated between the two nearest qualities. At qualities 50, 75, 85 and 92 our file was the smaller one at the same SSIM in 95 of 96 cases.

SSIM, like the eye, notices an error sooner in a sky than in grass. Macroblocks are therefore put into four groups by how busy they are, with smaller steps for the calm ones. This costs PSNR on purpose: 0.1.0-preview.1, without groups, was up to 4.7% smaller than libwebp by PSNR and 1% larger by SSIM. What cannot be seen, under full transparency, has no say in the choice of steps.

Every file reads back the same in our decoder and in Skia, and transparency is kept exactly.

Skia adds some work of its own to libwebp. Called directly, libwebp 1.6.0 took 1.95 s on the old Xeon where Skia took 2.53 (24 photos at 75, processor time, median of three runs), so Kadr is about as fast as libwebp itself.

The format gives half a megabyte to the description of how blocks were guessed. A detailed picture of some forty megapixels or more, saved whole at a high quality, would need more; such a picture is written with whole blocks only, which makes the file 5 to 24% larger.

What could still be better: the groups are only four and chosen by one measure, and colours follow the luma of their group.

## Lossless WebP files we write

Total KB / milliseconds on the old Xeon / on the M2, every file checked to be exact. The screen is a drawn window with text, 1280×800; sizes are those from the Xeon, as fonts differ between systems.

| | 24 Kodak photos | A screen |
|---|---|---|
| Kadr | 11,044 / 2,480 / 926 ms | 19.2 / 107 / 39 ms |
| ImageSharp | 11,080 / 18,342 / 5,962 ms | 19.9 / 204 / 61 ms |
| Skia, effort 100 | 11,954 / 2,992 / 1,013 ms | 82.9 / 44 / 17 ms |
| libwebp, method 4, quality 75 (its defaults) | 11,071 | 19.9 |
| libwebp, method 6, quality 100 | 10,941 | 19.0 |
| Kadr, PNG | 15,457 / 3,137 / 480 ms | 98.6 / 41 / 10 ms |

Not only screens. Pictures made for the test, of 1 to 2 megapixels unless said otherwise, KB / milliseconds on the M2, 0.1.0-preview.2 / now / ImageSharp:

| | KB | ms |
|---|---|---|
| Code editor, dark | 45.5 / 44.7 / 58.1 | 273 / 46 / 125 |
| Web page | 37.2 / 35.0 / 36.3 | 296 / 80 / 109 |
| Screen of 3840×2400 | 67.7 / 68.0 / 68.4 | 1533 / 237 / 468 |
| Screen with a photo in it | 293.7 / 293.6 / 285.6 | 136 / 60 / 362 |
| Drawing, 12 colours | 17.0 / 17.6 / 18.1 | 131 / 47 / 60 |
| Drawing, 200 colours | 61.1 / 60.9 / 60.7 | 185 / 71 / 75 |
| Drawing with slopes | 65.0 / 47.5 / 45.9 | 156 / 72 / 290 |
| Scan of text, grey, clean paper | 325.5 / 327.2 / 327.6 | 364 / 109 / 114 |
| Scan of text, grey, noisy paper | 1188.9 / 1188.9 / 1210.7 | 403 / 172 / 688 |
| Scan of text, black and white | 32.6 / 32.6 / 37.5 | 66 / 29 / 39 |
| Noise of 300 colours, every one eight pixels wide | 198.2 / 198.3 / 209.4 | 130 / 108 / 65 |

How it became faster: a look at some of the rows tells whether prediction is worth trying, so mostly one way is tried instead of two or three; the inside of a long repeat is passed over, both when repeats are looked for and when the cheapest way is chosen; and in noise the search gives up sooner. A drawing with few colours pays for it with up to 4%.

What could still be better: ImageSharp is faster on pictures that are nothing but short runs of colour, and its files are about 3% smaller where a photo or slopes take a part of a screen. The slowest setting of libwebp saves another 1 to 2%.

## JPEG files we write

24 Kodak photos, 4:2:0, the same quality setting: total KB / distance from the original in dB / milliseconds on the old Xeon / on the M2.

| Quality | Kadr | ImageSharp | Skia |
|---|---|---|---|
| 60 | 1082 / 32.81 / 200 / 74 | 1190 / 32.92 / 549 / 153 | 1157 / 32.91 / 263 / 43 |
| 75 | 1445 / 34.46 / 252 / 82 | 1568 / 34.54 / 229 / 136 | 1548 / 34.52 / 288 / 49 |
| 85 | 1995 / 36.41 / 261 / 98 | 2125 / 36.49 / 179 / 142 | 2114 / 36.46 / 356 / 57 |
| 92 | 2839 / 38.89 / 340 / 119 | 2965 / 38.91 / 250 / 151 | 2947 / 38.86 / 351 / 67 |

Coefficients are chosen by what they cost in bits (trellis quantisation). For every block the cheapest way through its coefficients is found, where one may become zero or, if that makes its value a bit shorter, one less. What a bit may cost grows with how busy the block is, up to five times. What an error counts follows the table of steps, but not as steeply as its squares. The lengths of the codes are learned from the rows before. Steps are 5% finer than before, so that a quality still means the same SSIM.

How much smaller our files are at the same result, where the size of the other file is interpolated between its nearest qualities for every photo:

| Quality | 0.1.0-preview.3, same SSIM / same PSNR | Skia (libjpeg-turbo), same SSIM / same PSNR | 24 other photos, against Skia |
|---|---|---|---|
| 50 | 4.2% / 4.3% | 4.6% / 4.8% | 5.0% / 4.5% |
| 75 | 5.8% / 5.9% | 6.5% / 6.7% | 6.3% / 5.7% |
| 85 | 4.9% / 4.5% | 5.9% / 5.4% | 5.3% / 4.6% |
| 92 | 4.5% / 3.9% | 6.1% / 5.4% | 5.6% / 4.4% |

SSIM is that of the luminance, in a Gaussian window with a sigma of 1.5; PSNR is over red, green and blue. Our file was the smaller one in all 192 cases. The gain is there as well when both pictures are halved before SSIM is measured (4.3% on average), so it does not come from the finest detail alone. The other photos were reduced to about 320×240, to be rid of the traces of their own compression.

Saving takes 1.6 to 2.1 times as long as in 0.1.0-preview.3, and the whole way from a JPEG of 12 megapixels to one of 1920 px 13% longer. Memory stays as it was.

Tried and left out:

- Several scans (progressive), as libjpeg-turbo writes them. With the coefficients chosen as above, they save 0.7% at quality 75, 2.4% at 85 and 3.8% at 92, and make the file larger at 50. Reading takes two to two and a half times as long, and all coefficients would have to stay in memory.
- Flatter tables of steps, with less difference between low and high frequencies. They look like a large gain, another 2 to 7% at the same SSIM, but in the halved pictures they lose up to half of what was won: that trades coarse detail for fine.

## What a hostile file may cost

- The header is checked against the limits before any decoder runs. When a stream is read, a file over the limits is turned away after its first kilobytes.
- A PNG, JPEG or lossy WebP too short for the size it claims is refused before memory is taken for the picture.
- A GIF, BMP, AVIF or lossless WebP can still describe a large empty picture in few bytes. `PhotoLimits.MaxPixels` is the bound there, and the caller decides how many photos run at once. What an AVIF hides behind its crop counts as well.
- The most memory for a photo at the default limit is in the table under Speed: about 380 MB for a thumbnail, which is a GIF, and 910 MB when an ordinary photo is saved in its full size. The worst found is a PNG with soft transparency saved whole as a WebP: 1.6 GB. A progressive JPEG inside a TIFF is unpacked whole, 680 MB for a thumbnail and 820 MB with four inks.
- Code tables of a lossless WebP take at most 64 MB.
- A GIF of 60 KB can have thousands of frames of 4000×4000. An animation is therefore counted before the first frame is decoded: at most 1000 frames and 250 million pixels in all of them by default, whatever little of each changes. The same holds for the frames of the result. Between the frames work can be cancelled.
- The decoder has to see a picture of the size that was checked. A file that shows one size to the header reader and another to the decoder is damaged.
- The tables of a TIFF may not be longer together than the file, so a chain of pages that leads in a circle ends. A page has at most 100,000 strips and tiles, all of them together take at most four times the bytes of the file, and each has to be large enough for its rows at the best its packing can do. That is checked before memory is taken for the picture.
- A JPEG may have at most 100 scans. Work can be cancelled at every row of the long loops; between them the largest photo took at most 0.4 s as a JPEG, 1.1 s as a lossy WebP and 1.7 s as a lossless one, on a busy old processor.

## Later

- Resizing in linear light. Today it happens in sRGB, as in Skia and ImageSharp. Measure first, then compare by eye on real photos.
- A photo in Display P3, whose numbers grow with light as in sRGB, is converted after the resize, on far fewer pixels. That differs from converting first by 1.4 levels of 255 on average between neighbouring pixels of strong contrast, and neither way is always the closer one to a mix of real light. Profiles with another scale are converted first.
- A photo whose colour description is damaged or of a kind we do not know is read as if it were sRGB.
- HDR: how bright the photo really is could be measured when the file does not say. The light level that is written only inside the AV1 data, and the map in an Ultra HDR JPEG, are not read.
- HEIC stays out for as long as its codec, HEVC, needs a patent licence.
