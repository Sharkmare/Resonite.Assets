# DDS

Resonite imports `.dds` textures in `Elements.Assets.TextureDecoder.FromDDS`, which reads them with Pfim. The namespace `Resonite.Assets.Textures` (Python `resonite_assets.textures`, Rust `resonite_assets::textures`) writes the uncompressed layouts that decoder copies without conversion, and builds the mip chain to put in them. All three languages write the same bytes for every fixture.

## Layouts

| Storage | Header | Engine format | Holds |
|---|---|---|---|
| `bgra8` | `DDPF_RGB` with alpha, 32 bits, BGRA masks | `BGRA32` | 8 bits a channel |
| `rgba16f` | fourCC 113 (`D3DFMT_A16B16G16R16F`) | `RGBAHalf` | half floats |
| `rgba32f` | fourCC 116 (`D3DFMT_A32B32G32R32F`) | `RGBAFloat` | 32-bit floats |

- Every file uses the legacy header. The engine's Pfim refuses the DX10 header for half floats.
- Reading a block-compressed (BCn) or DX10 file raises `NotSupportedException` (`NotImplementedError` in Python, `Error::NotSupported` in Rust).
- A file holds the whole chain. Each level halves both sides with floor, never below 1, down to 1x1, as `Bitmap2DBase.MipmapLevels` does. The writer refuses anything shorter: a partial chain fails in `FromDDS` and the engine falls back to FreeImage, which keeps only the first level.
- When no storage is given, the smallest one that holds level 0 and every supplied level exactly is used. A requested storage may be larger, never smaller.
- A storage holds a value when it reads back with the same bits. `bgra8` writes a NaN as 0 and -0 as +0, so it holds neither. Half floats convert as .NET's `Half` does: a NaN keeps its sign and top payload bits and is made quiet each way, so a signalling NaN needs `rgba32f`.
- A header whose level sizes would overflow is refused as invalid data, the same as a file that ends inside its mip chain. So is a mipmap count longer than the full chain.
- A cubemap or volume texture is refused as not supported.

## In Resonite

Set `KeepOriginalMipMaps` to true on the `StaticTexture2D` after import. It defaults to false (`StaticTexture2D.OnAwake`), and while it is false the engine rebuilds every level from the first one.

## Building a mip chain

```csharp
DdsImage image = MipChain.BuildDds(levelZero, new ChainSettings { Filter = MipFilter.Kaiser, AlphaCutoff = 0.5f });
DdsFormat.Write("foliage.dds", image.Storage, image.Levels);
```

```python
from resonite_assets.textures import ChainSettings, MipFilter, dds, mip_chain

image = mip_chain.build_dds(level_zero, ChainSettings(filter=MipFilter.KAISER, alpha_cutoff=0.5))
dds.write_file("foliage.dds", image.storage, image.levels)
```

Each generated level is resampled from level 0, never from the level above, so a supplied level changes only itself.

| Setting | Effect |
|---|---|
| filter | `box` (exact area average), `linear`, `catmull-rom`, `mitchell`, `b-spline`, `gaussian`, `kaiser`, `lanczos` or `nearest`. Every kernel but box and nearest widens with the downsampling ratio. |
| level filters | A different filter for named levels. |
| edge | `wrap` reaches across the opposite edge; `clamp` repeats the edge texel. |
| colour space | `srgb` averages RGB in linear light; `linear` averages the stored values (masks, roughness, HDR). |
| normal map | RGB is decoded to a vector, averaged and renormalised. |
| alpha cutoff | Each level's alpha is scaled so the share of texels at or above the cutoff matches level 0. Foliage and fences keep their coverage at a distance. |
| supplied levels | Images placed at the named levels unchanged. |

- Kernels with negative lobes are clamped to level 0's range per channel. A renormalised normal is not clamped.
- `nearest` copies source texels, so it averages nothing and skips the colour space conversion.
- Level 0 values the chain would change without saying so are refused, naming the texel, channel and value: negative colour when a filter averages in sRGB, and infinity with `catmull-rom`, `mitchell`, `kaiser` or `lanczos`. NaN passes through.

## Command line

```
resonite-assets image decode <file.dds>
resonite-assets image to-dds <input> <output.dds> [--storage bgra8|rgba16f|rgba32f] [--filter NAME] [--edge wrap|clamp] [--colour-space srgb|linear] [--normal-map] [--alpha-cutoff N]
```

- `image decode` prints the file's storage, engine format, size and, for every level, its size and the SHA-256 of its bytes. A block-compressed or DX10 file exits 1.
- `image to-dds` reads a PNG, JPEG, GIF or WebP (the first frame of an animation) and writes its level 0 and a built chain. A still PNG's colour key becomes alpha, as in `image to-png`. The options are the settings above; `--filter` takes the filter names in the table. Without `--storage` the smallest holding level 0 exactly is used, so an 8-bit image gives `bgra8` and a 16-bit image `rgba32f`.
- A storage too small for the image, or an input that is no image, exits 1 and writes no file. An unknown option or option value exits 2. `--alpha-cutoff` is a plain ASCII decimal strictly between 0 and 1 once rounded to a 32-bit float.
- Conformance runs both commands in every language on `fixtures/image_decode/`, and each must write the same bytes.

## Tests

- `DdsTests` (.NET), `test_dds.py` (Python) and `tests/dds.rs` (Rust) rebuild every fixture from its level 0 and supplied levels and compare the bytes, and check the storage choice, the refusals and the filters.
- Python's colour curves and kernels call numpy `power` and `sin` on whole arrays, where .NET and Rust call the C library one value at a time. On Windows with numpy 2.2 on an AVX-512 CPU the two agreed on every one of 200,000 samples, and every fixture matches. Unverified: Linux builds of numpy can route these functions through Intel's SVML, which may round differently, so a Linux machine with AVX-512 could fail the byte comparison. `test_dds.py` is the check that would show it.
- `DdsEngineTests` loads every fixture with the engine's `Bitmap2D.Load` and compares each level's bytes and the engine format. It also checks that a cut-short chain loses its levels there.
- `fixtures/dds/cases.json` lists each file with the settings that built it. The float cases run every filter at full precision, where 8-bit rounding would hide a small error.
