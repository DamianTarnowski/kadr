# Photos of documents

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

**Tried and left out.** When a sheet reaches out of the photo, the number of its open side depends on the order in which the lines were found, so the same sheet found twice is not always recognised as the same. Comparing all four turns moves some corners but finds no more sheets: on 2,351 turned and cut versions of the receipts for learning 107 outlines changed, 50 for the better and 52 for the worse, with 3 bad cuts instead of 2.

**Even light.** The paper is made white where it is paper, and coloured ink stays coloured. Without a sheet the light is touched only when nearly all of the photo looks like paper with print on it, and not at all when there may be a sheet somewhere in it. Of the 24 Kodak photos, in colour and in grey, none changes. Something else can still pass for paper: the light changed in 20 of the 400 drawn photos without a sheet, 15 bare wooden tables and 5 views of sea, beach or sails. Coloured paper becomes white, and faint print stays faint. Where a shadow ends sharply the light is measured finely along its edge: on 60 drawn photos made once with a shadow and once without, 0.07% of the paper stays grey instead of 0.44%, and the print is as dark as without the shadow. At the corner of a shadow a small spot can stay.

**Colour in a JPEG.** At quality 80 keeping all colour (4:4:4) makes the file 17% larger. Text was read equally well either way, but small red and blue letters are 2.8 dB closer to the original, and 1.8 dB when both files are of the same size.

**Cost.** On the M2 a 12-megapixel JPEG to a JPEG of 2000 px takes 112 ms of processor time instead of 78, of which 29 are the search. That was before the second network; measured side by side on another computer, eight photos of 12 megapixels each took as long as before, within the noise. In its full size a 64-megapixel JPEG takes 583 MB instead of 119, because the sheet cannot be turned row by row; at 2000 px 118 MB instead of 66. A cancelled call ended after at most 0.12 s.
