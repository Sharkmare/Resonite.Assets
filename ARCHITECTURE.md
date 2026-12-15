# Architecture

## Layout

| Path | Contents |
|---|---|
| `dotnet/` | The .NET 11 reference implementation: the `Resonite.Assets` library, the `resonite-assets` command line, unit tests, engine tests and benchmarks. |
| `python/` | The Python implementation: package `resonite_assets`, its command line (`python -m resonite_assets`), tests and benchmarks. |
| `rust/` | The Rust implementation: crate `resonite-assets`, its command line, tests and benchmarks. |
| `fixtures/` | Golden files, written by the .NET fixture catalog, or for FBX and Unity by the script in their folder. |
| `conformance/` | The command-line contract and the driver that runs each language against the others. |
| `catalog/` | `formats.json`, the list of every format and conversion; `engine_imports.json`, the import table read out of the installed engine; and the check that keeps the two, the fixtures and the format docs in agreement. |
| `docs/formats/` | Per format, a link to its specification on the Resonite wiki and the engine behaviour this library reproduces that the wiki does not cover; the format table generated from the catalog. |
| `checks/` | Test groups for the Hive change-aware runner, and the changelog generator. |

## Sources

The format rules come from the engine: the decompiled `Elements.Core`, `Elements.Assets`, `FrooxEngine` and `SkyFrost.Base` of the installed build. The format pages and the code comments name the engine type each rule comes from.

`dotnet/tests/Resonite.Assets.EngineTests` loads the installed Resonite assemblies. It has the engine read what the library writes, and compares the engine's output with the library's. Set `RESONITE_ASSETS_CORPUS` to a folder to run the same comparison on every mesh, animation and package main tree in it.

PNG and JPEG are not Resonite's formats, so their reference is other decoders: `dotnet/tests/Resonite.Assets.ImageOracle` decodes the same files with ImageSharp and SkiaSharp (libpng, libjpeg-turbo) and compares, on generated files and on any folder of real ones. Those libraries are references of that test project only. `fixtures/jpeg` was written by libjpeg-turbo, not by .NET.

The golden files in `fixtures/` are written by .NET and pass the engine tests. Python and Rust cannot load the engine, so their tests compare against these files instead.

```
engine (decompile, installed DLLs)
   |  engine tests: same bytes both ways, on fixtures and on real files
.NET implementation
   |  writes
fixtures/
   |  Python and Rust decode and write to the golden bytes
Python, Rust
   |  conformance driver: each language reads what the others wrote
   |  engine tests on their output (RESONITE_ASSETS_FOREIGN)
```

## Layers

Each implementation has the same five layers. Code in one layer only calls the layers below it.

1. **Binary**: varints, enum names, arrays of unmanaged values.
2. **Compression**: the LZ4 chunk stream, the LZMA envelope, Brotli, and the asset payload MeshX and AnimX share.
3. **Values**: the 40 element types of the AnimX table, with their binary and JSON forms.
4. **Formats**: MeshX, AnimX, AnimJ, data trees (BSON, FrDT files, typed JSON) and packages, and the readers of formats made elsewhere: glTF, FBX, DDS, Unity packages and Unity's YAML.
5. **Command line**: argument parsing and the extension table.

Put code that two formats need in the lowest layer both use. Converters to outside formats (Blender, Unity, glTF) go on top of layer 4 and call the format writers rather than writing bytes themselves. They report what the output cannot hold through the loss ledger (`Conversion/` in .NET, `conversion` in Python and Rust), so every converter refuses and counts losses the same way.
