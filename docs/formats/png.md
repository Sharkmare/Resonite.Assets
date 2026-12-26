# PNG

The namespace `Resonite.Assets.Textures` reads and writes PNG in .NET with no imaging library: `PngFormat.Read` and `PngFormat.Write`, or `ImageFile.Read` when the file may be PNG or JPEG. It decodes glTF and package textures to pixels, for example to feed `MetallicMap.FromGltfMetallicRoughness`. Python has the same readers and writer in `resonite_assets.textures.png` (`read`, `read_animated`, `write`), and Rust in `resonite_assets::textures::png` (`read`, `read_animated`, `write`), with `resonite-assets image decode`, `image to-png` and `image atlas` on the command line.

```csharp
PngImage png = PngFormat.Read("albedo.png");
PixelImage pixels = png.Pixels;                 // the file's own layout and bit depth
RgbaImage forMaps = pixels.ToRgbaImage();       // float RGBA, 0 to 1
byte[] file = PngFormat.Write(pixels, new PngWriteOptions { Metadata = png.Info });
byte[] map = PngFormat.Write(PixelImage.FromRgbaImage(forMaps, pixels.BitDepth));
```

`ToRgbaImage` divides each sample by the largest one at its depth, and `PixelImage.FromRgbaImage` multiplies back and rounds to the nearest sample, so an 8 or 16-bit image comes back identical. It writes RGBA at 8 or 16 bits and refuses a value outside 0 to 1, NaN included, instead of clamping it. The only exact halves a float in 0 to 1 can land on are 0.5 at either depth, which round up to 128 and 32768.

## Reading

Every colour type and bit depth the specification allows: gray at 1, 2, 4, 8 and 16 bits, gray with alpha, RGB and RGBA at 8 and 16, palette at 1, 2, 4 and 8. Interlaced (Adam7) and plain.

- **Nothing is narrowed.** A 16-bit file decodes to a 16-bit `PixelImage` (samples big-endian, as in the file). A gray file below 8 bits is widened to 8 by repeating its bits, so 1 becomes 255, 2-bit 2 becomes 170 and 4-bit 7 becomes 119.
- **Palette** images expand to RGB, or to RGBA when the file has a `tRNS` chunk. Entries past the end of `tRNS` are opaque. An index past the end of the palette is refused.
- **A colour key** (`tRNS` on a gray or RGB image) is kept in `PngInfo.TransparentColour` and not applied. `PngImage.WithTransparentColourAsAlpha()` adds the alpha channel it defines.
- **Metadata only:** `gAMA`, `sRGB` and `iCCP` (name and inflated profile) are read into `PngInfo`. The samples are not converted by them. A profile that inflates past 64 MiB refuses the file.
- Every chunk's CRC is checked. A damaged critical chunk (`IHDR`, `PLTE`, `IDAT`, `IEND`) refuses the file. A damaged ancillary chunk is dropped and named in `PngInfo.DamagedChunks`, as libpng does. An unknown ancillary chunk is skipped and named in `SkippedChunks`. An APNG's animation chunks are ancillary, so `Read` returns an APNG's default image and names the chunks in `SkippedChunks`; `ReadAnimated` reads the animation.
- The zlib stream is read to its end, so its Adler-32 is checked. A stream that inflates to fewer bytes than the image needs is refused, before the image is allocated when the compressed data is too short to fill it at all. Bytes past the image are inflated and dropped.

A broken file is refused with `InvalidDataException` naming the cause: a bad signature, an `IHDR` with an impossible colour type, bit depth, size, compression, filter or interlace method, chunks out of order or repeated, a `tRNS` or `PLTE` that does not fit the image, a filter type past 4, and missing `IDAT`, `PLTE` or `IEND`. A file this reader does not handle is refused with `NotSupportedException`: an unknown critical chunk, and Apple's `CgBI` variant, which is not PNG (raw deflate, BGRA, premultiplied alpha).

## Animated PNG

`PngFormat.IsAnimated` is true when an `acTL` chunk comes before the image data. `PngFormat.ReadAnimated` returns an `ApngImage`: the `AnimatedImage` (shared with the GIF and WebP readers), the file's `PngInfo`, every frame's `fcTL` as `ApngFrameControl`, and the play count.

```csharp
ApngImage apng = PngFormat.ReadAnimated("sparkle.png");
foreach (AnimationFrame frame in apng.Animation.Frames)
    Show(frame.Canvas, frame.Delay);            // full canvas, RGBA, the file's bit depth; delay exact
```

- **Every frame is the whole composited canvas**, the output buffer the APNG specification defines: it starts transparent black, each frame is drawn into its region by `Source` (replace) or `Over`, and after it is shown its region is kept, cleared (`Background`) or put back as it was (`Previous`). `Previous` on the first frame puts back the transparent start, which is the `Background` the specification asks for.
- **Nothing is narrowed.** Frames are RGBA at the file's depth: 16-bit files composite at 16 bits. A palette expands with its `tRNS`, and a gray or RGB colour key becomes alpha before compositing.
- **`Over` is exact.** Colour and alpha are computed in integers scaled by the largest sample squared and rounded to nearest once, so no intermediate step loses precision. A fully opaque source pixel replaces, a fully transparent one leaves the canvas alone.
- **Delays are exact fractions**: `delay_num / delay_den` seconds, reduced, with a denominator of 0 read as 100. A zero delay stays zero.
- When the `fcTL` comes after `IDAT`, the default image is not part of the animation and is returned as `StillFallback`. When it comes before, `IDAT` is frame 0.

The animation is refused with `InvalidDataException` naming the fault: no `acTL` before `IDAT`, a second `acTL`, a damaged `acTL`, `fcTL` or `fdAT` (the still reader drops them and reads on), sequence numbers that are not 0, 1, 2 in order, a frame count other than `acTL` declares, a frame with no data, a frame outside the canvas, a default-image frame that does not cover the whole canvas, `fdAT` before `IDAT` or before any `fcTL`, and dispose or blend values past those APNG defines.

[docs/animation-atlas.md](../animation-atlas.md) packs the frames into one texture for `UVAtlasAnimator`.

## Writing

`PngFormat.Write` is lossless: it writes the `PixelImage` it is given, at its bit depth and layout, and `PngFormat.Read` of the result returns the same samples. The unit tests round-trip every layout at 8 and 16 bits through every filter and through Adam7.

| Option | Default | Effect |
|---|---|---|
| `Filter` | `Adaptive` | `Adaptive` picks a filter per row, the one whose filtered bytes have the smallest sum of absolute values taken as signed. Or one of `None`, `Sub`, `Up`, `Average`, `Paeth` for every row. |
| `Compression` | `Optimal` | The platform deflate's level (`System.IO.Compression.ZLibStream`). |
| `Interlaced` | false | Writes Adam7. |
| `Metadata` | none | Writes `iCCP`, `sRGB`, `gAMA` and a `tRNS` colour key from a `PngInfo`. |

`IDAT` is split into chunks of 256 KiB.

## Tests

- `PngTests` (.NET): CRC-32's check value, round trips, the low-depth scaling, palettes with partial `tRNS`, colour keys, Adam7 images too small to fill some passes, damaged critical and ancillary chunks, a zlib checksum hidden behind extra data, and the Paeth tie order on 1, 3 and 4 byte pixels, filtered by hand so the writer cannot hide a reader fault.
- `ApngTests` (.NET): every frame of every file in `fixtures/apng` against its expected canvas, exactly, plus the refusals above on files edited one field at a time with the CRC repaired, so each refusal is the one under test.
- `fixtures/apng/build_apng_fixtures.py` writes the fixtures. Pillow 12.1 writes and decodes four of them (RGBA with every dispose, a default image apart from the animation, RGB, palette). Its reader blends `Over` by pasting through the frame's alpha, which also mixes alpha, so its cases blend by `Source` only. The script writes the other five chunk by chunk (16-bit RGBA, 8-bit RGBA with a still fallback, 16-bit gray with a colour key, and 8-bit and 16-bit RGBA with every pair of extreme alphas and colours blended `Over`, where a narrow integer overflows or rounds wrongly; every dispose and blend, fractional delays, a zero `delay_den`, frames split over two `fdAT` each) and composites them exactly in Python fractions.
- `compare-apng` in the oracle compares every frame and delay with ImageSharp 3.1.12, colour where both sides are fully transparent counted apart. On the original seven fixtures: the 8-bit files match exactly; the 16-bit RGBA file differs in one sample by one step (ImageSharp composites in floats); the 16-bit gray file differs because ImageSharp ignores a 16-bit gray colour key, in a still PNG as well, where Skia agrees with this reader.
- `PngSuiteTests` (.NET) on Willem van Schaik's PngSuite (2017-07-19, 176 files, in `fixtures/pngsuite`): each of the 14 corrupt `x` files is refused, each of the 161 others reads with the colour type, bit depth and interlace its name gives, and 44 pairs of one image stored two ways (Adam7 against plain, image data split over many `IDAT` chunks, every zlib level) read to the same samples. PngSuite holds no APNG.
- `checks/mutations/apng.json`: twelve faults in the APNG reader and the atlas packer, from unchecked sequence numbers to a grid counted from the bottom.
- `checks/mutations/png.json`: twelve faults, from a skipped CRC check to a wrong Paeth tie; `python checks/mutate.py checks/mutations/png.json` puts each one in and shows `PngTests` and `PngSuiteTests` fail.
- The oracle (`dotnet/tests/Resonite.Assets.ImageOracle`) decodes with ImageSharp 3.1.12, SkiaSharp 2.88.9 (libpng) and StbImageSharp 2.30.16 (a port of stb_image) and compares. A PNG must match exactly. `self-check` runs it on a generated corpus of 180 files covering every colour type, bit depth, filter and interlace; the `dotnet-image-oracle` test group runs that. On the generated corpus ImageSharp misreads or writes invalid files for some tiny Adam7 images; those are classed `OracleDisputed` when Skia or StbImageSharp agrees with this reader, and Pillow agrees as well.
- Skia and StbImageSharp return 8 bits a channel here, so 16-bit files are compared with them at 8 bits, within one step, and with ImageSharp exactly.

Measured on 2026-12-15 with `compare --format png`:

| Corpus | Files | Matched exactly |
|---|---|---|
| Every 25th PNG of the asset archive | 2,115 | 2,115 |
| Every PNG embedded in the archive's GLBs | 4,881 from 1,439 GLBs | 4,881 |
| Generated corpus | 180 | 163, and 10 `OracleDisputed`, 7 refused by both (ImageSharp wrote invalid files) |
| PngSuite | 176 | 157, and 3 `OracleDisputed`, 2 refused by ImageSharp only, 14 refused by both |

On PngSuite the 14 refused by both are the corrupt `x` files. The 3 disputed are tiny Adam7 palette images (`s02i3p01`, `s03i3p01`, `s04i3p01`) that ImageSharp misreads; Skia and StbImageSharp match this reader exactly. ImageSharp throws on `oi9n0g16` and `oi9n2c16`, whose image data comes one byte per `IDAT` chunk; Skia and StbImageSharp agree with this reader within one 8-bit step, and `PngSuiteTests` shows both equal their single-chunk forms exactly.

The archive sample covered gray 8 and 16, gray with alpha 8, palette 2, 4 and 8, RGB 8 and 16 and RGBA 8 and 16 bits.

## Speed

`time --format png` on 273 PNGs from the archive (236 MiB, mostly RGBA 8), median of 3 rounds, Release, one thread:

| Decoder | Mpixel/s |
|---|---|
| `PngFormat.Read` | 200.6 |
| `PngFormat.Read` then `ToRgba()` | 163.3 |
| ImageSharp 3.1.12 to `Rgba32` | 160.6 |
| SkiaSharp 2.88.9 to RGBA8 | 164.4 |

Average and Paeth carry each pixel into the next, so they cannot run many pixels at a time; the reader filters a whole 3, 4, 6 or 8 byte pixel at once in a 128-bit vector, with the left pixel held in a register. The rows of a plain 8 or 16-bit image inflate straight into the output.
