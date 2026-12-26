# JPEG

The namespace `Resonite.Assets.Textures` reads JPEG in .NET with no imaging library: `JpegFormat.Read`, or `ImageFile.Read` when the file may be PNG or JPEG. It does not write JPEG: every encoder in this library is lossless unless asked otherwise, and a lossy one, when it comes, is opt-in and named for what it loses. Python reads it with `resonite_assets.textures.jpeg.read` (numpy, no imaging library), and Rust with `resonite_assets::textures::jpeg::read` (`resonite-assets image decode` prints it as JSON).

```csharp
JpegImage jpeg = JpegFormat.Read("albedo.jpg");
PixelImage pixels = jpeg.Pixels;        // 8-bit Gray or RGB
int? orientation = jpeg.Info.Orientation;
```

## Reading

- Baseline and extended sequential Huffman (SOF0, SOF1) and progressive Huffman (SOF2), 8-bit samples.
- One component (gray) or three (YCbCr or RGB), with any sampling factors that divide the largest one: 4:4:4, 4:2:2, 4:2:0, 4:4:0, 4:1:1 and the rest.
- Restart intervals, with the markers checked in sequence.
- Output is a `PixelImage`, 8-bit Gray or RGB, at the frame's size.

How the three components are read: an Adobe `APP14` transform flag decides first (0 is RGB, 1 YCbCr), then a JFIF `APP0` means YCbCr, then component ids `R`, `G`, `B` mean RGB, and anything else is YCbCr. `JpegInfo.ColourTransform` says which was used.

Metadata only, never applied to the pixels:

- `Orientation`: the EXIF orientation tag from `APP1`, 1 to 8, or null. The pixels are in stored order; a viewer that honours EXIF rotates or mirrors them.
- `IccProfile`: the profile reassembled from its `APP2` chunks.
- `SkippedMarkers`: the application and comment markers passed over.

Refused with `NotSupportedException`, each by name; `JpegFormat.Unsupported` lists them:

- arithmetic coding (SOF9 to SOF15, DAC)
- 12-bit and 16-bit sample precision
- lossless JPEG (SOF3, SOF7, SOF11, SOF15)
- hierarchical JPEG (SOF5 to SOF7, SOF13 to SOF15, DHP, EXP)
- four-component CMYK and YCCK
- two-component images
- a frame height given later by a DNL marker
- sampling factors that do not divide the largest one

A damaged file is refused with `InvalidDataException`: a cut-off scan, a missing Huffman or quantisation table, a code no table holds, a DCT coefficient that does not fit 16 bits (named with its component, block and value), a restart marker out of sequence.

## How it decodes

The decoder follows libjpeg's choices wherever the standard leaves one open, so its output sits as close to libjpeg-turbo's as the IDCT allows:

- **Inverse DCT:** the floating-point Arai, Agui and Nakajima transform (libjpeg's `jidctflt`), with the scale factors folded into dequantisation, rounded to nearest after the level shift. With AVX2 it runs eight lanes at once; each lane performs the scalar operations in the same order with no fused multiply-add, and a test holds the two byte for byte together.
- **Upsampling:** libjpeg's triangle filter ("fancy upsampling") for 2x1, 1x2 and 2x2, with its rounding biases; every other ratio repeats samples.
- **Colour:** YCbCr to RGB by the JFIF equations in libjpeg's 16-bit fixed point. A test checks all 16.7 million inputs against the equations in double precision.
- **Progressive:** DC first and refinement scans, AC first and refinement scans with end-of-band runs, quantisation tables latched at each component's first scan.

## Tolerance

The standard does not fix a JPEG decoder's output exactly. T.83 sets the accuracy an inverse DCT must meet by pointing to IEEE 1180-1990: no output sample more than 1 from the exact transform, with limits on mean and mean squared error. Decoders that all pass it may still differ by 1 per sample.

So this library compares JPEG decoders within these tolerances, stated in 8-bit steps:

| Image | Tolerance | Why |
|---|---|---|
| Gray | 1 | IEEE 1180's peak error. |
| Colour | 3 | A difference of 1 in Y and 1 in Cr or Cb is multiplied by up to 1 + 1.772 by the colour equations. |

`JpegTests` runs IEEE 1180's procedure (10,000 random blocks in each of three ranges) against the decoder's own transform and holds its limits.

## Tests

- `JpegTests` (.NET): fifteen fixtures in `fixtures/jpeg` (made by `build_jpeg_fixtures.py` with Pillow's libjpeg-turbo 8.0, which also wrote each `.expected`) decode within tolerance and differ from libjpeg-turbo on under a quarter of samples; header fields; every refused process, made by patching a fixture's SOF; a cut file; restarts out of order; a missing Huffman table; the colour equations; IEEE 1180; the vector and scalar transforms byte for byte.
- `checks/mutations/jpeg.json`: fourteen faults across Huffman decoding, truncation, restarts, the four progressive scan types, the IDCT, upsampling, colour and markers; `python checks/mutate.py checks/mutations/jpeg.json` shows the tests catch each.
- The oracle compares with ImageSharp 3.1.12 and SkiaSharp 2.88.9 (libjpeg-turbo). An item is `Matched` when ImageSharp agrees within tolerance and `OracleDisputed` when only Skia does. ImageSharp's chroma upsampling is not libjpeg's, so on 4:2:0 and 4:2:2 files it differs from both by up to about 120 steps.

Measured on 2026-12-15 with `compare --format jpeg --glb` on every JPEG of the asset archive and every JPEG embedded in its GLBs:

| Items | Matched | `OracleDisputed` | Mismatched or refused |
|---|---|---|---|
| 704 | 339 | 365 | 0 |

Every colour item is within 3 steps of Skia and every gray one within 1; Skia differs on 0.6 to 2.4% of samples. 22 of the files named `.jpg` hold a PNG; `ImageFile.Read` decodes them as PNG and they match exactly.

## Speed

`time --format jpeg` on 44 PBR texture JPEGs from the archive (110 MiB, 1K and 2K), median of 3 rounds, Release, one thread:

| Decoder | Mpixel/s |
|---|---|
| `JpegFormat.Read` | 136.1 |
| ImageSharp 3.1.12 to `Rgba32` | 139.6 |
| SkiaSharp 2.88.9 to RGBA8 | 107.9 |
