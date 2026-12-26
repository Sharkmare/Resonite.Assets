# WebP

The namespace `Resonite.Assets.Textures` reads WebP in .NET with no imaging library: `WebPFormat.Read` returns a still as a `PixelImage` or an animation as the same `AnimatedImage` the APNG and GIF readers fill, so `AnimationAtlas.Pack` takes it unchanged. Lossless files (VP8L), lossy files (VP8) with their alpha plane, and animations of either are read. Python reads it with `resonite_assets.textures.webp.read`, and Rust with `resonite_assets::textures::webp::read` (`resonite-assets image decode` prints it as JSON). There is no writer.

```csharp
WebPImage webp = WebPFormat.Read("sprite.webp");
if (webp.Animation is { } animation) Pack(AnimationAtlas.Pack(animation));   // frames composited, delays in exact milliseconds
else Show(webp.Still!);                                                       // RGB or RGBA 8-bit
```

## Reading

- **Container.** A simple file (`VP8L` alone) and an extended one (`VP8X` with its flags, canvas, `ICCP`, `EXIF` and `XMP ` chunks) are read. Unknown chunks are skipped, odd chunk sizes are padded, and the RIFF size bounds the read.
- **Lossless (VP8L).** The five transforms (predictor with all 14 modes, cross colour, subtract green, colour indexing with its 1, 2 and 4 bit packing), prefix codes simple and normal, the colour cache, back references with the distance map, and the entropy image that picks a prefix group per tile. Every sample is the file's, so a still decodes to exactly the pixels the encoder was given.
- **Lossy (VP8).** Key frames only, which is all WebP holds: the first-partition header (segments, loop filter, filter deltas, 1 to 8 token partitions, quantizer deltas, coefficient probability updates, skip probability), every intra mode (four whole-block modes and the ten subblock modes with their contexts), the token trees with their extra bits, the inverse Walsh-Hadamard and DCT, the normal and simple loop filters, and libwebp's fancy chroma upsampling, so pixels equal libwebp's default output. The probability, tree and quantizer tables come from image-webp (see `THIRD-PARTY-NOTICES.md`); the decoder is this repository's own.
- **Alpha.** A lossless still has alpha, and is `Rgba`, when the VP8L header says so or any decoded pixel is not opaque; otherwise it is `Rgb`. A lossy still or frame takes alpha from its `ALPH` chunk, stored raw or as a VP8L stream of the green channel, with the horizontal, vertical or gradient prediction undone. Colour under alpha 0 is kept as stored, which an encoder that discards it (the default) writes as black.
- **Animation.** Every frame is the whole canvas as RGBA 8-bit. A frame is placed at its (even) offset and blended over the canvas with libwebp's integer arithmetic on straight alpha, or copied when its blend flag says not to blend. A frame disposed to background clears its rectangle to transparent before the next one. libwebp also copies, without blending, a first frame, a full-canvas frame with no alpha, and a frame after one that was disposed to background and was full-canvas or itself copied this way, and it copies the pixels inside a rectangle just cleared; this reader does the same, because blending them would move colours by one step. Delays are milliseconds as exact fractions, and the loop count is the number of plays, 0 for forever.
- **The background colour is not painted.** The `ANIM` chunk's colour is kept in `WebPInfo.BackgroundBgra` and ignored, which is what libwebp does; the spec allows either.
- **Metadata.** `WebPInfo` holds the canvas size, the alpha flag, whether it animates, the background colour and the raw `ICCP`, `EXIF` and `XMP ` payloads. `WebPFrameControl` holds each frame's position, size, duration, blend flag, dispose flag and compression.

A broken file is refused with `InvalidDataException` naming the cause: not `RIFF` and `WEBP`, a chunk longer than the file, a VP8 frame that is not a key frame, lacks its `9D 01 2A` start code, has size 0 or a first partition longer than its chunk, a partition that ends early, an `ALPH` chunk with an unknown compression or too few bytes, a `VP8L` signature other than `0x2F` or a version other than 0, a prefix code that names no symbols or is not complete, a transform used twice, a colour cache of 0 or more than 11 bits, a back reference that leaves the image, a stream that ends early, a canvas whose RGBA pixels pass 2,147,483,591 bytes, a frame outside the canvas or of a different size than its image, and an animation with no `ANIM` or no frame.

## Tests

- `WebPTests` (.NET): every file in `fixtures/webp` against its expected pixels exactly, the container metadata, the frame controls, and refusals on files edited one field at a time.
- `fixtures/webp/build_webp_fixtures.py` writes them with Pillow's libwebp encoder: gradients at encoder methods 0 and 6 (predictor and cross colour), 2, 3, 4, 16 and about 200 colours (every colour indexing packing), noise, tiled images (back references), single pixels and strips, ICC, Exif and XMP chunks, and two animations. Lossless stills are checked against their source pixels, so the encoder cannot make a decoder mistake agree. Three more animations are assembled chunk by chunk: every blend and dispose combination, every extreme alpha and colour blended over a translucent frame, and a run of frames that exercises each copy rule above. Lossy files are written by Pillow at several qualities and methods, with alpha at two qualities, in odd sizes down to 1x1, and as lossy animations. Their expected canvases are libwebp's own decode through Pillow.
- `fixtures/webp/vp8_stream_writer.py` writes VP8 key frames from random syntax elements, because libwebp's encoder only ever writes one partition, the strong filter and a few modes: eighteen files of 1x1 to 100x20, and four smooth ones at filter levels 15, 17, 19 and 40 with 1 to 8 token partitions, the simple and the normal loop filter, segments, filter deltas, sharpness, every intra mode, skipped macroblocks, probability updates and coefficients up to the largest token category. Eight more carry an `ALPH` chunk in each of the four filter modes, raw and compressed. libwebp decodes them to the expected canvases.
- `checks/mutations/webp.json`: 101 faults, from the select predictor's side to a chroma upsampling rounding constant; `python checks/mutate.py checks/mutations/webp.json` puts each one in and shows the tests fail.
- `compare-webp` in the oracle decodes with ImageSharp 3.1.12 and SkiaSharp 2.88.9 and compares every frame sample by sample, with delays. The `dotnet-image-oracle` test group runs it on `fixtures/webp` with `--tolerance 2`.

Measured on 2026-12-16 with `compare-webp` on the 68 fixtures and every WebP in the asset archive (86 files: 79 lossless, 7 lossy, 6 with alpha or metadata chunks), 156 files:

| Decoder | Files matching | Not matching |
|---|---|---|
| This reader | 156 read | 0 refused |
| SkiaSharp | 154 | 2, the fixtures `blend_extremes` and `key_frame_rules`, marked `libwebp_only` in `cases.json` because Skia and ImageSharp blend by other rules than libwebp's |
| ImageSharp | 133 | 19 differ and 4 refuse, all on this repository's random-syntax streams and `blend_and_dispose`; libwebp and Skia agree with this reader on every one |

ImageSharp paints the `ANIM` background colour on dispose where libwebp and Skia clear to transparent, and its lossy decoder disagrees with libwebp on the streams `vp8_stream_writer.py` writes. Skia's blended frames differ from libwebp's integer blend by at most 2 steps, which is why the group tolerates 2; this reader equals libwebp's exactly on that file.
