![Exonite: Resonite.Assets](docs/brand/exonite-banner.png)

# Resonite.Assets

Read, write and convert Resonite asset files from .NET, Python or Rust, and convert them to and from the formats other tools use.

## Related repositories

- [Resonite.Code](https://github.com/Sharkmare/Resonite.Code) is a text language for whole Resonite objects: slots, components and their members, dynamic variables and ProtoFlux graphs in one file. It holds the language specification, a parser and a checker that holds a file to a catalog of the engine's components and nodes.
- [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) authors complete objects in Resonite Code and saves them as ResonitePackages or BRSON records the engine loads. It uses this repository for every file it reads and writes, and Resonite.Code for the text.

This repository stays at the level of single files: a mesh, an animation, a texture, a data tree, a package. Building an object out of them is the work of Resonite.Objects.

| Format | Contents | Read | Write |
|---|---|---|---|
| [MeshX](docs/formats/meshx.md) | meshes with skinning, blendshapes and multiple UV channels | versions 0 to 8 | 8 |
| [AnimX](docs/formats/animx.md) | binary animations, 40 element types | versions 0 and 1 | 1 |
| [AnimJ](docs/formats/animj.md) | JSON animations for import | yes | yes |
| [Data trees](docs/formats/datatree.md) | saved objects and worlds: BSON, `.brson`, `.lz4bson`, `.7zbson`, `.frdt`, typed JSON | yes | yes |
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

## Import checks

`GltfImportCheck` in .NET, `resonite_assets.import_checks` in Python and `import_checks` in Rust read a `.glb` or `.gltf` and report what Resonite's model import will do to it: whether it imports at all, and what it loses or changes whatever import settings are chosen. A loss that follows only from a setting the user picked, such as leaving vertex colours off, is not reported. Materials are checked against the import dialog's default material, PBS, which keeps the base and emissive colours and the base colour, normal and emissive textures, and reads nothing else of a glTF material. Each finding has an id. A client whose mods fix a finding passes that id as a fixed finding and it is no longer reported. All three report the same findings and counts for the files in `fixtures/import_checks/`. [docs/known-asset-bugs.md](docs/known-asset-bugs.md) describes every finding, who is responsible for it, and the upstream issue that tracks it.

`resonite-assets check <model>` prints the report as JSON in every language, exits 3 when the file would not import and 4 when it reports a finding named with `--fail-on`; [conformance/README.md](conformance/README.md) has its options.

A `.blend` is checked the way the engine imports it (`BlendImportCheck`, `check_blend`): Blender is found where the engine looks for it, the file is exported to glb with the engine's own script and command line, and the glb is checked as above. The report names the Blender that was used. With several versions installed, the engine takes the first its folder listing returns, which is not always the newest. With no Blender found, or no glb written, the engine hands the file to Assimp's own `.blend` reader, which refuses what current Blender writes; the check reports that as a finding.

An FBX file is checked from its node tree (`FbxImportCheck`, `check_fbx`): a channel's in-between shapes split into shapes of their own, a shape without normals dropped, a single-shape channel renamed `channel.shape`, duplicate and empty blendshapes, vertices with more than four bone influences, and nodes whose scale mirrors. Its materials are not checked yet.

## Unity packages

`UnityPackage`, `UnityFile` and `UnitySceneGraph` in .NET (`Resonite.Assets.Unity`), `resonite_assets.unity` in Python and `resonite_assets::unity` in Rust read a `.unitypackage`, Unity's text-serialized scenes, prefabs, materials and other assets, their `.meta` files, and the scene graph of a scene or prefab with every prefab instance expanded and its overrides applied. The YAML is read by the library's own reader for the subset Unity writes, and anything else is refused by name. `resonite-assets unity package|documents|meta|documents-each` prints them as JSON, and `unity mesh-to-meshx` converts a Unity mesh to a `.meshx`. [docs/formats/unity.md](docs/formats/unity.md) describes what is read and what is not yet.

## Layout

| Path | Contents |
|---|---|
| `dotnet/` | reference library, command line, tests, engine tests, benchmarks |
| `python/` | package `resonite_assets` ([README](python/README.md)) |
| `rust/` | crate `resonite-assets` ([README](rust/README.md)) |
| `fixtures/` | golden files |
| `conformance/` | command-line contract and cross-language test driver |
| `catalog/` | every format and conversion, with what the installed engine imports, and every import finding |
| `docs/` | [format pages](docs/formats/), [known asset bugs](docs/known-asset-bugs.md) and [benchmarks](docs/benchmarks.md) |
| `checks/` | test groups: `python checks/changed_tests.py` runs the tests for what changed; `python checks/changelog.py --write` writes CHANGELOG.md |

See [ARCHITECTURE.md](ARCHITECTURE.md) for how the code is layered, [CONTRIBUTING.md](CONTRIBUTING.md) for how to change a format and [AI_POLICY.md](AI_POLICY.md) for using AI tools.

## .NET only for now

Some helpers exist in .NET and not yet in Python or Rust, on purpose: the double-precision maths on `Double3`, `DoubleQ` and `Double4x4` (the engine's decomposition and both its inverses, checked against `Elements.Core`), the X mirror of positions and rotations, `Color32.TryParseHex` and `GltfFile.GlbContainer`. None of them is a file format or a conversion, so conformance does not cover them. [ROADMAP.md](ROADMAP.md#maths-and-helpers-in-python-and-rust) holds the other two languages.

## Requirements

- .NET SDK 11
- Python 3.10 or later, with `numpy`, `lz4` and `brotli`
- Rust, tested with 1.96.0
- For the engine tests, a Resonite install at the Steam default path, or set `RESONITE_DIR`

## Planned

[docs/formats/README.md](docs/formats/README.md) lists every format, Resonite's own and other tools', with its status and the conversions planned between them. [ROADMAP.md](ROADMAP.md) describes the planned work.

## License

MIT, see [LICENSE](LICENSE). Dependencies keep their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
