# Animation atlas

`AnimationAtlas.Pack` puts every frame of an `AnimatedImage` (from `PngFormat.ReadAnimated` or `GifFormat.Read` or `WebPFormat.Read`) into one texture, with the grid, the frame count and an exact timing table. In world the texture plays through `UVAtlasAnimator`, whose `AtlasInfo` takes the grid and the frame count.

Python has the same packer: `resonite_assets.textures.animation_atlas.AnimationAtlas.pack(animation)`, with `gradient_steps()` and `animx_clip(name, node)`. Rust has it as `resonite_assets::textures::animation_atlas::AnimationAtlas::pack(&animation, max_side)`, with `gradient_steps()` and `anim_x_clip(name, node, property)`. `resonite-assets image atlas FILE` prints the grid and timing as JSON for any animated PNG, GIF or WebP.

```csharp
AnimationAtlas atlas = AnimationAtlas.Pack(PngFormat.ReadAnimated("sparkle.png").Animation);
PngFormat.Write(atlas.Image);                   // the texture
(atlas.Columns, atlas.Rows, atlas.FrameCount);  // AtlasInfo.GridSize and GridFrames
atlas.Timing;                                   // each frame's index, start and delay, and the total
```

## Layout

- Frame `i` sits in column `i % Columns`, row `i / Columns`, row 0 at the top of the image. That is the order `AtlasInfo.GetFrame` counts in: `MathX.AtlasElementUV` puts frame 0 in the top-left cell and runs row by row.
- The grid is the one whose longer side is shortest, then the one with the fewest empty cells. Empty cells are transparent black.
- The atlas keeps the frames' layout and bit depth, so a 16-bit APNG gives a 16-bit atlas.
- Each frame is the whole composited canvas, so a cell never depends on the one before it.

## Size

`Texture2DVariantDescriptor` takes no texture wider or taller than 16384 (`AnimationAtlas.EngineMaxSide`). When the smallest grid is larger, `Pack` throws `AtlasTooLargeException` with the frame count, the frame size, that grid and its pixel size, and the limit. Nothing is scaled down or split into pages. `maxSide` sets a lower limit when a target needs one.

## Timing

Each frame appears once for its own delay. The table holds exact fractions of a second (`FrameDelay`), so a frame of 1/3 s followed by one of 1/7 s starts the third at 10/21 s, and nothing is rounded to a shared tick.

Two ways to play it:

- **Always playing:** a time source in seconds, modulo `Timing.Total`, drives `Progress` of a `ValueGradientDriver<int>` with `Interpolate` off, and the driver drives `UVAtlasAnimator.Frame`. `GradientSteps()` gives its points: one per frame at the frame's start, holding the frame's index. With `Interpolate` off the driver shows the point with the largest position at or below `Progress` (`ValueGradientDriver.OnChanges`).
- **As a clip:** `AnimXClip(name, node)` writes an AnimX animation with one `DiscreteTrack<int>` keyed at each frame's start, for an `Animator` driving `UVAtlasAnimator.Frame`. Its `GlobalDuration` is the total, so the clip loops after the last frame's own delay. `DiscreteAnimationTrack.Sample` holds a key until the next one.

Both carry the start times as `float`, the engine's type for them; each is the nearest float to the exact start in the table.

A frame with a zero delay is never on screen, so it has no point or key. It keeps its cell, so frame indices stay those of the file.

## Tests

`AnimationAtlasTests` (.NET): every sample of every cell against its frame, the empty cells, grid choice for square and wide frames, the refusal message and the exact fit at the limit, the 16384 default, the exact table, gradient steps and the AnimX clip read back through `AnimXFormat`, and a packed APNG fixture.
