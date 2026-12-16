# WebP

The namespace `Resonite.Assets.Textures` reads WebP in .NET with no imaging library: `WebPFormat.Read` returns a still as a `PixelImage` or an animation as the same `AnimatedImage` the APNG and GIF readers fill, so `AnimationAtlas.Pack` takes it unchanged. Lossless files (VP8L) and animations of them are read; lossy files (VP8) are refused with `NotSupportedException` until the VP8 decoder lands. Python and Rust follow (see the [roadmap](../../ROADMAP.md#image-codecs)). There is no writer.

```csharp
WebPImage webp = WebPFormat.Read("sprite.webp");
if (webp.Animation is { } animation) Pack(AnimationAtlas.Pack(animation));   // frames composited, delays in exact milliseconds
else Show(webp.Still!);                                                       // RGB or RGBA 8-bit
```

## Reading

- **Container.** A simple file (`VP8L` alone) and an extended one (`VP8X` with its flags, canvas, `ICCP`, `EXIF` and `XMP ` chunks) are read. Unknown chunks are skipped, odd chunk sizes are padded, and the RIFF size bounds the read.
- **Lossless (VP8L).** The five transforms (predictor with all 14 modes, cross colour, subtract green, colour indexing with its 1, 2 and 4 bit packing), prefix codes simple and normal, the colour cache, back references with the distance map, and the entropy image that picks a prefix group per tile. Every sample is the file's, so a still decodes to exactly the pixels the encoder was given.
- **Alpha.** A still has alpha, and is `Rgba`, when the VP8L header says so or any decoded pixel is not opaque; otherwise it is `Rgb`. Colour under alpha 0 is kept as stored, which an encoder that discards it (the default) writes as black.
- **Animation.** Every frame is the whole canvas as RGBA 8-bit. A frame is placed at its (even) offset and blended over the canvas with libwebp's integer arithmetic on straight alpha, or copied when its blend flag says not to blend. A frame disposed to background clears its rectangle to transparent before the next one. Delays are milliseconds as exact fractions, and the loop count is the number of plays, 0 for forever.
- **The background colour is not painted.** The `ANIM` chunk's colour is kept in `WebPInfo.BackgroundBgra` and ignored, which is what libwebp does; the spec allows either.
- **Metadata.** `WebPInfo` holds the canvas size, the alpha flag, whether it animates, the background colour and the raw `ICCP`, `EXIF` and `XMP ` payloads. `WebPFrameControl` holds each frame's position, size, duration, blend flag, dispose flag and compression.

A broken file is refused with `InvalidDataException` naming the cause: not `RIFF` and `WEBP`, a chunk longer than the file, a `VP8L` signature other than `0x2F` or a version other than 0, a prefix code that names no symbols or is not complete, a transform used twice, a colour cache of 0 or more than 11 bits, a back reference that leaves the image, a stream that ends early, a frame outside the canvas or of a different size than its image, and an animation with no `ANIM` or no frame.

## Tests

- `WebPTests` (.NET): every file in `fixtures/webp` against its expected pixels exactly, the container metadata, the frame controls, and refusals on files edited one field at a time.
- `fixtures/webp/build_webp_fixtures.py` writes them with Pillow's libwebp encoder: gradients at encoder methods 0 and 6 (predictor and cross colour), 2, 3, 4, 16 and about 200 colours (every colour indexing packing), noise, tiled images (back references), single pixels and strips, ICC, Exif and XMP chunks, and two animations. Lossless stills are checked against their source pixels, so the encoder cannot make a decoder mistake agree. A third animation is assembled chunk by chunk with every blend and dispose combination; its expected canvases are libwebp's.
- `checks/mutations/webp.json`: 24 faults, from the select predictor's side to a frame offset that is not doubled; `python checks/mutate.py checks/mutations/webp.json` puts each one in and shows the tests fail.
- `compare-webp` in the oracle decodes with ImageSharp 3.1.12 and SkiaSharp 2.88.9 and compares every frame sample by sample, with delays. The `dotnet-image-oracle` test group runs it on `fixtures/webp` with `--tolerance 2`.

Measured on 2026-12-16 with `compare-webp` on the 26 fixtures and every WebP in the asset archive (86 files: 79 lossless, 7 lossy):

| Decoder | Files matching | Not matching |
|---|---|---|
| This reader | 105 read | 7 lossy refused |
| SkiaSharp | 105 | 0 |
| ImageSharp | 104 | `blend_and_dispose`: it paints the `ANIM` background colour on dispose where libwebp and Skia clear to transparent |

Skia's blended frames differ from libwebp's integer blend by at most 2 steps, which is why the group tolerates 2; this reader equals libwebp's exactly on that file.
