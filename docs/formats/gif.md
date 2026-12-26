# GIF

The namespace `Resonite.Assets.Textures` reads GIF in .NET with no imaging library: `GifFormat.Read` returns every frame composited onto the logical screen as 8-bit RGBA, in the same `AnimatedImage` the APNG reader fills, so `AnimationAtlas.Pack` takes it unchanged. Python reads it with `resonite_assets.textures.gif.read`, and Rust with `resonite_assets::textures::gif::read` (`resonite-assets image decode` prints it as JSON). There is no writer.

```csharp
GifImage gif = GifFormat.Read("sparkle.gif");
foreach (AnimationFrame frame in gif.Animation.Frames)
    Show(frame.Canvas, frame.Delay);            // full screen, RGBA 8-bit, delay in exact hundredths of a second
AnimationAtlas atlas = AnimationAtlas.Pack(gif.Animation);
```

## Reading

GIF87a and GIF89a, with global and local colour tables of 2 to 256 entries, interlaced and plain frames, and LZW with minimum code sizes 2 to 8.

- **Every frame is the whole screen.** The canvas starts transparent black. A pixel of the frame's transparent colour leaves the canvas as it was, any other pixel replaces it with an opaque colour. After a frame is shown its region is kept (dispose 0 and 1), cleared to transparent (2) or put back as it was (3). Values 4 to 7 are undefined and read as 0.
- **The background colour is not painted.** It is kept in `GifInfo.BackgroundIndex`, because decoders that show GIFs on a page ignore it too.
- **Delays are as stored**, in hundredths of a second as exact fractions. A delay of 0 stays 0, and so does 1; a browser would show those at 10, which is a playback choice this reader does not make for you. A frame with no graphic control extension has delay 0, no transparency and dispose 0.
- **Loops:** with no `NETSCAPE2.0` (or `ANIMEXTS1.0`) extension a GIF plays once, so `AnimatedImage.LoopCount` is 1. An extension that says 0 plays forever (`LoopCount` 0), and one that says N repeats plays N + 1 times.
- **Metadata:** `GifInfo` holds the version, the screen size, the global colour table, the pixel aspect byte, the comments, and the loop extension's raw count. `GifFrameControl` holds each frame's position, size, interlace flag, raw delay, raw dispose value, transparent index, user-input flag and whether it had its own table. Plain text extensions and unknown extensions are skipped, and the text of a plain text extension is not rendered.
- A file that ends between blocks without its trailer still reads, which writers that were interrupted leave behind.

A broken file is refused with `InvalidDataException` naming the cause and the numbers: a signature other than `GIF87a` or `GIF89a`, a logical screen of size 0 or one whose RGBA canvas passes 2,147,483,591 bytes, a frame of size 0 or outside the screen, no colour table for a frame, an LZW minimum code size outside 2 to 8, a code the table does not hold yet, image data for fewer pixels than the frame has, a colour index past its table, a file that ends inside a block, a byte that starts no block, and a file with no image. Nothing is guessed to fill in missing pixels.

## Tests

- `GifTests` (.NET): every frame of the 13 files in `fixtures/gif` against its expected canvas exactly, the frame controls, comments and loop counts, and the refusals above on files edited one field at a time.
- `fixtures/gif/build_gif_fixtures.py` writes the fixtures. It has an LZW encoder of its own, so 12 files reach every rule of the format: a table that fills and clears, runs that use the repeat code, interlaced files of 13 and 3 rows, 2 colours, every dispose value with transparency and subframes, local tables, no global table, GIF87a without control blocks, comments and unknown extensions. Their expected frames are the composite of the source indices, never a decode. The 13th is written by Pillow's encoder with its decoder's frames as expected. Pillow's decoder also reads the first frame of every file to the same samples.
- `checks/mutations/gif.json`: thirteen faults, from the interlace pass order to short image data accepted; `python checks/mutate.py checks/mutations/gif.json` puts each one in and shows the tests fail.
- `compare-gif` in the oracle decodes with ImageSharp 3.1.12, SkiaSharp 2.88.9 and StbImageSharp 2.30.16 and compares every frame sample by sample, with delays for ImageSharp and Skia. StbImageSharp is compared on the first frame only: its animated path composites differently and crashed on one archive file. The `dotnet-image-oracle` test group runs it on `fixtures/gif`.

Measured on 2026-12-16 with `compare-gif` on the 13 fixtures and every GIF in the asset archive (24 files, 1,317 frames, 1,340 with the fixtures):

| Decoder | Files matching exactly | Not matching |
|---|---|---|
| This reader | 37 read | 0 refused |
| SkiaSharp | 37 | 0 |
| ImageSharp | 35 | 2 refused: `extensions_are_skipped` and `interlaced_three_rows` |
| StbImageSharp (first frame) | 37 | 0 |

No delay differed from ImageSharp's or Skia's. The two files ImageSharp refuses are valid and read by the other three.
