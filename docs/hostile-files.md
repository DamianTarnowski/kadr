# What a hostile file may cost

- The header is checked against the limits before any decoder runs. When a stream is read, a file over the limits is turned away after its first kilobytes.
- A PNG, JPEG or lossy WebP too short for the size it claims is refused before memory is taken for the picture.
- A GIF, BMP, AVIF or lossless WebP can still describe a large empty picture in few bytes. `PhotoLimits.MaxPixels` is the bound there, and the caller decides how many photos run at once. What an AVIF hides behind its crop counts as well.
- The most memory for a photo at the default limit is in the table in [speed.md](speed.md): about 380 MB for a thumbnail, which is a GIF, and 910 MB when an ordinary photo is saved in its full size. The worst found is a PNG with soft transparency saved whole as a WebP: 1.6 GB. A progressive JPEG inside a TIFF is unpacked whole, 680 MB for a thumbnail and 820 MB with four inks.
- Code tables of a lossless WebP take at most 64 MB.
- A GIF of 60 KB can have thousands of frames of 4000×4000. An animation is therefore counted before the first frame is decoded: at most 1000 frames and 250 million pixels in all of them by default, whatever little of each changes. The same holds for the frames of the result. Between the frames work can be cancelled.
- The decoder has to see a picture of the size that was checked. A file that shows one size to the header reader and another to the decoder is damaged.
- The tables of a TIFF may not be longer together than the file, so a chain of pages that leads in a circle ends. A page has at most 100,000 strips and tiles, all of them together take at most four times the bytes of the file, and each has to be large enough for its rows at the best its packing can do. That is checked before memory is taken for the picture.
- A TIFF of 3 KB can have twenty blank pages of 64 megapixels. One call reads at most 1000 million pixels of pages (`PhotoLimits.MaxTotalPagePixels`), which took 13 s for blank faxes made 1600 px wide on an old server. Set it lower where pages are small. The list of pages is gone through once for a call.
- A JPEG may have at most 100 scans. Work can be cancelled at every row of the long loops; between them the largest photo took at most 0.4 s as a JPEG, 1.1 s as a lossy WebP and 1.7 s as a lossless one, on a busy old processor.
