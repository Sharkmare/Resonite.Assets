# Resonite.Assets

Read, write and convert Resonite asset files from .NET, Python or Rust, and convert them to and from the formats other tools use.

| Format | Contents | Read | Write |
|---|---|---|---|
| [MeshX](docs/formats/meshx.md) | meshes with skinning, blendshapes and multiple UV channels | versions 0 to 8 | 8 |
| [AnimX](docs/formats/animx.md) | binary animations, 40 element types | versions 0 and 1 | 1 |
| [AnimJ](docs/formats/animj.md) | JSON animations for import | yes | yes |
| [Data trees](docs/formats/datatree.md) | saved objects and worlds: BSON, `.brson`, `.lz4bson`, `.7zbson`, typed JSON | yes | yes |
| [ResonitePackage](docs/formats/package.md) | records, assets, metadata and variants | yes | yes |

The formats are specified on the [Resonite wiki](https://wiki.resonite.com/Default_file_formats); each link above leads to this library's notes and from there to the wiki page.

All three implementations handle plain, [LZ4, LZMA and Brotli](docs/formats/compression.md) and have the same command line:

```powershell
dotnet run --project dotnet/src/Resonite.Assets.Cli -- info fixtures/meshx/skinned_blendshapes.lz4.meshx
dotnet run --project dotnet/src/Resonite.Assets.Cli -- convert model.meshx model.plain.meshx --encoding plain
dotnet run --project dotnet/src/Resonite.Assets.Cli -- package extract Object.resonitepackage Object
dotnet run --project dotnet/src/Resonite.Assets.Cli -- package pack Object Object.edited.resonitepackage
```

For Python, set `PYTHONPATH` to `python/src` and run `python -m resonite_assets` with the same arguments. For Rust, build `rust/` and run the `resonite-assets` binary. [conformance/README.md](conformance/README.md) lists every command and exit code.

## Testing against the engine

- `dotnet/tests/Resonite.Assets.EngineTests` loads the installed Resonite assemblies and compares their output with the library's, byte for byte, in both directions. Run against the real files of one workspace, it matched 1349 of 1353 meshes, 36 of 36 animations and 270 of 271 package main trees. The engine refused 2 of the remaining meshes, and 3 files were over the 32 MB limit.
- [fixtures/](fixtures/README.md) holds golden files written by .NET and checked by those tests. The Python and Rust tests compare against them.
- [conformance/](conformance/README.md) runs each language's command line on the output of the others.

## Layout

| Path | Contents |
|---|---|
| `dotnet/` | reference library, command line, tests, engine tests, benchmarks |
| `python/` | package `resonite_assets` ([README](python/README.md)) |
| `rust/` | crate `resonite-assets` ([README](rust/README.md)) |
| `fixtures/` | golden files |
| `conformance/` | command-line contract and cross-language test driver |
| `catalog/` | every format and conversion, with what the installed engine imports |
| `docs/` | [format pages](docs/formats/) and [benchmarks](docs/benchmarks.md) |
| `checks/` | test groups: `python checks/changed_tests.py` runs the tests for what changed |

See [ARCHITECTURE.md](ARCHITECTURE.md) for how the code is layered, [CONTRIBUTING.md](CONTRIBUTING.md) for how to change a format and [AI_POLICY.md](AI_POLICY.md) for using AI tools.

## Requirements

- .NET SDK 11
- Python 3.10 or later, with `numpy`, `lz4` and `brotli`
- Rust, tested with 1.96.0
- For the engine tests, a Resonite install at the Steam default path, or set `RESONITE_DIR`

## Planned

[docs/formats/README.md](docs/formats/README.md) lists every format, Resonite's own and other tools', with its status and the conversions planned between them. [ROADMAP.md](ROADMAP.md) describes the planned work.

## License

MIT, see [LICENSE](LICENSE). Dependencies keep their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
