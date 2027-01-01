# What Kadr sees in a photo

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
