# Files we write

## Lossy WebP files we write

24 Kodak photos, the same quality setting: total KB / distance from the original in dB / milliseconds on an AMD EPYC 9V45 / on ARM / on an Apple M1, all of them machines of GitHub, one thread.

| Quality | Kadr | ImageSharp | Skia (libwebp) |
|---|---|---|---|
| 50 | 775 / 32.95 / 393 / 560 / 476 | 810 / 33.16 / 1816 / 5587 / 5833 | 830 / 33.23 / 760 / 823 / 810 |
| 75 | 1076 / 34.83 / 477 / 638 / 702 | 1130 / 35.04 / 1958 / 5958 / 6371 | 1148 / 35.09 / 811 / 880 / 763 |
| 85 | 1644 / 37.47 / 624 / 761 / 821 | 1750 / 37.77 / 2109 / 6499 / 6980 | 1748 / 37.77 / 920 / 971 / 864 |
| 92 | 2379 / 39.77 / 742 / 895 / 935 | 2664 / 40.41 / 2275 / 7060 / 7492 | 2637 / 40.35 / 1015 / 1091 / 1049 |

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

Total KB / milliseconds on the same three machines, every file checked to be exact. The screen is a drawn window with text, 1280×800; sizes are those from Linux on x64, as fonts differ between systems.

| | 24 Kodak photos | A screen |
|---|---|---|
| Kadr | 11,044 / 783 / 1,266 / 1,132 ms | 19.9 / 35 / 51 / 46 ms |
| ImageSharp | 11,080 / 5,638 / 8,222 / 8,083 ms | 20.3 / 48 / 89 / 69 ms |
| Skia, effort 100 | 11,954 / 1,048 / 1,876 / 1,397 ms | 75.9 / 17 / 25 / 22 ms |
| libwebp, method 4, quality 75 (its defaults) | 11,071 | 19.9 |
| libwebp, method 6, quality 100 | 10,941 | 19.0 |
| Kadr, PNG | 15,480 / 335 / 481 / 498 ms | 109.7 / 7 / 13 / 12 ms |

Not only screens. Pictures made for the test, of 1 to 2 megapixels unless said otherwise, KB / milliseconds on the M2, 0.1.0-preview.2 / now / ImageSharp:

| | KB | ms |
|---|---|---|
| Code editor, dark | 45.5 / 44.7 / 58.1 | 273 / 46 / 125 |
| Web page | 37.2 / 35.0 / 36.3 | 296 / 80 / 109 |
| Screen of 3840×2400 | 67.7 / 68.0 / 68.4 | 1533 / 237 / 468 |
| Drawing, 12 colours | 17.0 / 17.6 / 18.1 | 131 / 47 / 60 |
| Drawing, 200 colours | 61.1 / 60.9 / 60.7 | 185 / 71 / 75 |
| Drawing with slopes | 65.0 / 47.5 / 45.9 | 156 / 72 / 290 |
| Scan of text, grey, clean paper | 325.5 / 327.2 / 327.6 | 364 / 109 / 114 |
| Scan of text, grey, noisy paper | 1188.9 / 1188.9 / 1210.7 | 403 / 172 / 688 |
| Scan of text, black and white | 32.6 / 32.6 / 37.5 | 66 / 29 / 39 |
| Noise of 300 colours, every one eight pixels wide | 198.2 / 198.3 / 209.4 | 130 / 108 / 65 |

How it became faster: a look at some of the rows tells whether prediction is worth trying, so mostly one way is tried instead of two or three; the inside of a long repeat is passed over, both when repeats are looked for and when the cheapest way is chosen; and in noise the search gives up sooner. A drawing with few colours pays for it with up to 4%.

Pages with photos in them. Letters and drawn areas repeat, and prediction spoils that; a photo needs prediction. One way for the whole picture is therefore wrong for a part of it. Now each block of 16×16 pixels goes its own way: where its pixels are cheaper as they are, it is "predicted" to be black, which leaves them unchanged, and they can be copied from other such blocks. In a page of 1600×900 with one small photo, the photo alone took 52 KB and the page without it 23, but both together 105 when nothing was predicted and 108 when all was. Now they take 78.

Eleven drawn pages of 1 to 2 megapixels with one to six Kodak photos each: an article, cards with soft shadows, tables, a chat, a photo viewer, and a page with transparency. The rules were chosen on eleven other pages with other photos. Total KB / processor time on the old Xeon, which was busy with other work, all in one run on one core, every library warmed up with 60 files or more first, every file of ours checked to be exact:

| | Eleven pages | Screenshot of 1920×1080 with a photo |
|---|---|---|
| Kadr | 4,245 / 2,943 ms | 206 / 482 ms |
| Kadr, 0.1.0-preview.6 | 4,512 / 4,531 ms | 278 / 1,030 ms |
| ImageSharp | 4,277 / 20,678 ms | 256 / 2,574 ms |
| Skia, effort 100 | 5,069 / 2,094 ms | 331 / 232 ms |
| libwebp, method 4, quality 75 | 4,276 | 256 |

A look at some of the rows tells whether the parts of a picture differ enough for this. Where that is not certain, and in small pictures, the two ways for the whole picture are tried too, and the smallest file is taken. Pictures of up to 256 colours are written as before, and so are nearly all photos alone and screens alone: of 689 test pictures, hardly any with a photo on a page, two changed, and both became smaller.

A page with the same photo twice gains nothing from this. The second photo can only be a copy of the first when the first is not predicted, so where a good part of a picture comes again, all of it goes one way, as before.

What could still be better: ImageSharp is faster on pictures that are nothing but short runs of colour, and its files are up to 9% smaller for photos with soft transparency. The slowest setting of libwebp saves another 1 to 2%.

## JPEG files we write

24 Kodak photos, 4:2:0, the same quality setting: total KB / distance from the original in dB / milliseconds on an AMD EPYC 9V45 / on ARM / on an Apple M1, all of them machines of GitHub, one thread.

| Quality | Kadr | ImageSharp | Skia |
|---|---|---|---|
| 60 | 1082 / 32.81 / 58 / 95 / 88 | 1189 / 32.92 / 53 / 135 / 167 | 1157 / 32.91 / 89 / 62 / 55 |
| 75 | 1445 / 34.46 / 67 / 103 / 95 | 1568 / 34.54 / 45 / 140 / 172 | 1548 / 34.52 / 97 / 67 / 70 |
| 85 | 1995 / 36.41 / 83 / 121 / 117 | 2125 / 36.49 / 51 / 146 / 183 | 2114 / 36.46 / 108 / 75 / 73 |
| 92 | 2839 / 38.89 / 104 / 145 / 138 | 2965 / 38.91 / 60 / 157 / 180 | 2947 / 38.86 / 125 / 85 / 78 |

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

## AVIF files we write

One AV1 picture in 8 bits and 4:2:0, and a second one for transparency, written from the specification in 3,000 lines. The version that brought it is 75 KB larger than the one before, with everything else that changed. It was to stay only if files were at least 15% smaller than our WebP at the same quality and a photo of 480 px took less than 0.3 s on one thread.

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

**Time** on one thread of a laptop: 0.13 to 0.17 s for 480 px, 9 to 10 times that of WebP; 0.35 s for 768 px; 1.4 s for 1800×1012. Above 2 megapixels photos are worked out in a third of the time, which costs 4 to 6% in size: 0.9 s for 1800×1200, 4 to 6 s for 12 megapixels, 5 times that of WebP. Without that, and with blocks of 4 pixels everywhere, it was 16 to 24 s. A JPEG of 12 megapixels saved in its own size takes 240 MB as the highest of the whole process, against 88 MB as a WebP. Cancelling takes effect within some milliseconds, at 12 megapixels too. Tiles on several threads would be faster still, but a server has other requests for those.

**The most time.** Above 2 megapixels the work for a pixel has a limit, so that nobody can keep a processor busy with a picture made for it. What is counted is work, not time, so the same picture makes the same file everywhere: guesses that are looked at, pixels that are transformed and numbers that are rounded. When that runs ahead of 2 to 3 times what a photo needs, the next blocks of 64 pixels get fewer tries, in four steps: first no blocks of 4 pixels, at last only squares of 16 and more with the simplest guesses. Transparency has a part of the same limit. Twelve megapixels at quality 80, seconds of processor time on one thread of a Xeon from 2013 that had other work too:

| 4032×3024 | Without the limit | With it | File |
|---|---|---|---|
| Two sheets of photos | 17.2, 16.7 | 18.0, 16.7 | the same |
| Two full pages of small text | 33.8, 30.1 | 33.4, 29.6 | the same |
| Noise in colours | 26.8 | 26.7 | the same |
| Noise in black and white | 60.3 | 36.1 | 1.2% smaller |
| Squares of 2 pixels in random colours | 81.3 | 35.2 | 0.1% smaller |
| The same with black and white noise as transparency | 136.8 | 38.8 | 9% larger |

Noise and dense regular patterns pay for it. At 3 megapixels the black and white noise lost 1 dB (PSNR of the brightness); an invented page of letters in cells of 8×12 pixels grew by 6% and lost 1.8 dB, and a dithered slope grew by 5%. Six sheets and enlargements of photos and six pages of real text, of 2.5 to 4.4 megapixels, came out byte for byte as before.

**Transparency** is a picture of its own without colours, at a fine step that does not depend on the quality. On soft and hard edges, shadows and noise no pixel was off by more than 3 of 255. A lossless WebP keeps it exactly. It may take more or less room than there: a circle with a soft edge 3.5 KB against 2.3, a shadow 4.9 against 14, and a fine pattern that repeats 119 against 0.5. Colours are not multiplied by it. Pixels that are not seen at all get the colour of those around them, as in WebP, so nothing of what they were is in the file. libavif (Pillow) and Edge show such files as they should be.

**Agreement.** The decoder here and dav1d see exactly the samples the writer meant, at 82 random sizes from 1×1 to 100×100, with every kind of content in the tests, and with several tiles, and the same transparency. The bytes are the same on x64, with and without AVX2, AVX or any vectors, and on ARM, under Linux, Windows and macOS. A test keeps it so.

**Reading** did not become slower by what the two now have in common: six files of 2 megapixels, one of 1 and one of 12 take the same time as before within the noise of 3%.

**How.** Squares of 64 pixels are divided down to 8×8, whole, in halves or in quarters, and to 4×4 where most pixels equal a neighbour, as in a drawing. In photos blocks of 4 pixels made the result worse by both measures that follow the eye, and took a third of the time. Every block looks at all ways to guess it by a simple transform of the difference, works out the best three with their real prices, and tries other transforms for the winner. Tried and left out: the filter for contours (CDEF), which made Butteraugli and PSNR 2% better, SSIMULACRA 2 1% worse and the time 17% longer; and halves of blocks at the edges of the picture and where a large block is not even tried, which changed nothing beyond 0.1% on 12 photos of 300 to 744 px.

**Not there:** 4:4:4, 10 bits, lossless, palettes, animations, colour profiles (everything is sRGB), and work on several threads.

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
