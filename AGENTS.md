# Rules for contributors and coding agents

Kadr is a small library for photos uploaded by users, written in plain C#. Order of work: `docs/roadmap.md`. What was measured, and how: the other files in `docs`.

1. **Write from specifications** (W3C PNG, ITU-T T.81, RFC 6386, the VP8L description, GIF89a, ICC.1, AV1, AVIF, TIFF 6.0, ITU-T T.4 and T.6). Do not copy or port ImageSharp code; its licence differs. If anything comes from libwebp or the IJG/libjpeg-turbo sources, say so in `NOTICE`.
2. **No `unsafe`, `Unsafe.*` or `MemoryMarshal.GetReference`.** A damaged file ends in a refusal, never in an exception or a stray write.
3. **Every loop and buffer has a bound** that follows from the header or the limits. Managed code does not protect against hangs or decompression bombs. Where the format allows it, refuse a file that is too short for its picture before allocating.
4. **The library depends on nothing.** Skia is the judge in the tests and lives only there. Where it strays from a specification, compare with a formula or with another program and write down why.
5. **A codec enters `Engine` only after** it agrees with the judge on a public set of files, survives broken files, and has its time and size measured against Skia and ImageSharp. Write the result into `docs/reading.md`, `docs/writing.md` or `docs/speed.md` even when it is bad.
6. **Methods whose loops run over pixels, coefficients or bits carry `[MethodImpl(Lanes.Hot)]`**, so that the first photos after a start do not wait for .NET to compile them twice. Methods that run once or a few times per photo go without: a quick version of them costs a fraction to compile. Neither LINQ, `Frozen` collections nor other generic code of .NET over our own structs belongs in what every photo passes: all of it is compiled at the first photo. `stackalloc` in a method with a loop asks for the slow way as well. Small methods called in a loop there ask for `AggressiveInlining`. `ColourTable` and the block reader of `Jpeg` go without: they were slower with it.
7. The scope is narrow: no drawing, text or filters. A format that browsers do not show may be read, but `PhotoLimits` lets it in only when asked.
8. No photos of real people in the repository.

## Tests

`dotnet run --project tests/Kadr.Tests -c Release -f net11.0`

Run once more with `DOTNET_EnableAVX2=0`: older processors take a different path through the JPEG decoder.

The comparison with Skia needs a corpus outside the repository:

1. Put lossless photos, for example the Kodak set, in `corpus/kodak`.
2. Unpack [PngSuite](http://www.schaik.com/pngsuite/) into `corpus/pngsuite`.
3. Run `python eng/make_corpus.py corpus/kodak corpus`.
4. Set `KADR_CORPUS` to the full path of `corpus`.

CMYK profiles put into `corpus/icc` before step 3 are tested as well. Most belong to somebody, so they stay out of the repository.

`KADR_FUZZ=120` lets the test of broken files run for that many seconds with random damage. Do that after every change in a decoder.

Benchmark: `dotnet run --project bench/Kadr.Bench -c Release -- corpus`. It uses ImageSharp 3.1.12, the last version that builds without a licence key.
