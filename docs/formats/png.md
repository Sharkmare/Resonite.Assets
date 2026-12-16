# PNG

The namespace `Resonite.Assets.Textures` reads and writes PNG in .NET with no imaging library: `PngFormat.Read` and `PngFormat.Write`, or `ImageFile.Read` when the file may be PNG or JPEG. It decodes glTF and package textures to pixels, for example to feed `MetallicMap.FromGltfMetallicRoughness`. Python and Rust follow (see the [roadmap](../../ROADMAP.md#image-codecs)).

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
- **Metadata only:** `gAMA`, `sRGB` and `iCCP` (name and inflated profile) are read into `PngInfo`. The samples are not converted by them.
- Every chunk's CRC is checked. A damaged critical chunk (`IHDR`, `PLTE`, `IDAT`, `IEND`) refuses the file. A damaged ancillary chunk is dropped and named in `PngInfo.DamagedChunks`, as libpng does. An unknown ancillary chunk is skipped and named in `SkippedChunks`. An APNG's animation chunks are ancillary, so an APNG reads as its default image.
- The zlib stream is read to its end, so its Adler-32 is checked. A stream that inflates to fewer bytes than the image needs is refused.

A broken file is refused with `InvalidDataException` naming the cause: a bad signature, an `IHDR` with an impossible colour type, bit depth, size, compression, filter or interlace method, chunks out of order or repeated, a `tRNS` or `PLTE` that does not fit the image, a filter type past 4, and missing `IDAT`, `PLTE` or `IEND`. A file this reader does not handle is refused with `NotSupportedException`: an unknown critical chunk, and Apple's `CgBI` variant, which is not PNG (raw deflate, BGRA, premultiplied alpha).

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
- `checks/mutations/png.json`: twelve faults, from a skipped CRC check to a wrong Paeth tie; `python checks/mutate.py checks/mutations/png.json` puts each one in and shows the tests fail.
- The oracle (`dotnet/tests/Resonite.Assets.ImageOracle`) decodes with ImageSharp 3.1.12 and with SkiaSharp 2.88.9 (libpng) and compares. A PNG must match exactly. `self-check` runs it on a generated corpus of 180 files covering every colour type, bit depth, filter and interlace; the `dotnet-image-oracle` test group runs that. On the generated corpus ImageSharp misreads or writes invalid files for some tiny Adam7 images; those are classed `OracleDisputed` when Skia agrees with this reader, and Pillow agrees as well.
- Skia cannot return 16 bits a channel, so 16-bit files are compared with Skia at 8 bits, within one step, and with ImageSharp exactly.

Measured on 2026-12-15 with `compare --format png`:

| Corpus | Files | Matched exactly |
|---|---|---|
| Every 25th PNG of the asset archive | 2,115 | 2,115 |
| Every PNG embedded in the archive's GLBs | 4,881 from 1,439 GLBs | 4,881 |
| Generated corpus | 180 | 163, and 10 `OracleDisputed`, 7 refused by both (ImageSharp wrote invalid files) |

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
