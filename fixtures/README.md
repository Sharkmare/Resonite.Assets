# Fixtures

Golden files for the tests in every language. They are written by `dotnet/tests/Resonite.Assets.Tests/Fixtures/FixtureCatalog.cs` and checked against the installed Resonite assemblies by the engine tests.

| Folder | Files | Expected result |
|---|---|---|
| `meshx/` | `NAME.plain.meshx`, `NAME.lz4.meshx`, `NAME.lzma.meshx` | Each file, read and written as plain, gives `NAME.plain.meshx` exactly. |
| `animx/` | `NAME.plain.animx`, `NAME.lz4.animx`, `NAME.lzma.animx` | Same, with `NAME.plain.animx`. |
| `animj/` | `NAME.animj`, `NAME.imported.plain.animx` | The AnimJ file, imported and written as plain AnimX, gives the `.animx` beside it exactly. |
| `datatree/` | `NAME.bson`, `NAME.json`, `NAME.brson`, `NAME.lz4bson`, `NAME.7zbson` | Each file, read and written as BSON, gives `NAME.bson` exactly. |
| `package/` | an extracted package: `R-Main.record`, `R-Main.tree.json`, `Assets/`, `Metadata/`, `Variants/` | Packed, its main tree is `datatree/every_value_kind.bson` and its assets and variants are these bytes. |
| `dds/` | `NAME.dds`, `cases.json` | Level 0 of each file and the levels `cases.json` lists as supplied, built again with the case's filter and settings, give the file exactly. The engine tests load each file with the engine's `Bitmap2D` and compare every level's bytes. |
| `gltf/` | `NAME.glb`, `NAME.converted.plain.meshx`, `cases.json`; `quad_attributes.gltf` with `.bin`, and `.embedded.gltf` | `GltfToMesh`, with the losses `cases.json` allows, turns each input into its `.converted.plain.meshx` exactly. The `.gltf` forms give the same MeshX as the `.glb` of that name. The engine tests import each `.glb` with the engine's Assimp and compare. `NAME.written.glb` is the converted mesh written back by `MeshToGltf`, which every language must match byte for byte, and `float_text.json` pairs float bits with the text glb JSON gives them. `malformed/NAME.glb` breaks one reader rule each and must be refused as invalid data; `odd/attribute_names.glb` gives the custom attribute count `cases.json` lists. |
| `fbx/` | `NAME.fbx`, `NAME.outline.json`, `cases.json`, `build_fbx_fixtures.py` | Written by the script beside them, which also writes each outline from the same tree: every value as text and every array as its count and SHA-256. Each reader gives the outline exactly. `malformed/NAME.fbx` breaks one reader rule each and must be refused as invalid data. |
| `fbx/` | `blender_*.fbx`, `export_blender_fixtures.py`, `synthetic_*.fbx`, `NAME.converted.plain.meshx`, `conversions.json`, `checks.json` | The Blender files are exported by the script beside them in Blender 4.4; the `synthetic_` files are written by hand. The .NET tests write each MeshX, every converter must give it byte for byte, and the engine tests compare it with the engine's import. `checks.json` is written by hand from the engine's import and gives the `check` report of each mesh file. |
| `unity/` | `fixture_project.unitypackage`, `dotted_members.unitypackage`, `pax_paths.unitypackage`, `pax_sizes.unitypackage`, `apple_double.unitypackage`, `NAME.outline.json`, `project/`, `legacy/`, `cases.json`, `build_unity_fixtures.py` | Written by the script beside them from Python trees, which it also writes as the outlines: each package's entries with their hashes, each YAML and `.meta` file's tree, and the scene graph of `Main.unity` and `BoxVariant.prefab` worked out by hand. The packages hold the same project: as Unity writes it; with `./` names and a second pathname line; with PAX path records beside a binary extended attribute; named and sized by PAX records alone, the ustar size field 0; and with macOS AppleDouble members beside two of its files. `project/` is that project on disk. `legacy/` holds forms older editors wrote (repeated keys, a bare empty key) and the deepest nesting the readers take. Each reader gives the outlines exactly. `malformed/` breaks one reader rule per file and must be refused as invalid data. |
| `blend/` | `NAME.blend`, `build_blend_fixtures.py` | Written by Blender 4.4 with the script beside them, and kept as committed: Blender stores timestamps in a `.blend`. Assimp's own reader refuses each one. Exported with the engine's script, each gives the findings the import check tests list. `not_a_blend.blend` is not a Blender file, so its export writes nothing. |
| `lz4/` | `NAME.lz4` | LZ4 chunk streams. Every language decodes each file and writes it again byte for byte; the engine tests show `LZ4Stream` writes the same bytes. |
| `base64/` | `cases.json` | Payloads and whitespace for the conformance base64 check: each payload's text is read as a typed JSON `$binary` and as a `.gltf` data URI, canonical, with whitespace and with stray trailing bits. |
| `import_checks/` | `NAME.glb`, `cases.json` | The import check in every language, with vertex colours off, reports for each file exactly the findings `cases.json` lists, by id and count. The engine tests import each file with the engine's Assimp and show the engine does what each finding says. |

Every language reproduces the LZ4 files byte for byte. Only .NET reproduces the LZMA and Brotli files, since it uses the engine's LZMA coder and .NET's Brotli; Python and Rust compare those after decoding.

To regenerate the files after changing a format:

```powershell
$env:RESONITE_ASSETS_WRITE_FIXTURES = "1"; dotnet test dotnet/tests/Resonite.Assets.Tests; Remove-Item Env:RESONITE_ASSETS_WRITE_FIXTURES
```
