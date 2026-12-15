# FBX

Resonite imports `.fbx` through Assimp. `FbxDocument` in .NET (namespace `Resonite.Assets.Fbx`), `resonite_assets.fbx` in Python and `resonite_assets::fbx` in Rust read the node tree of a binary or ASCII FBX file the way Assimp's tokenizers do (`code/AssetLib/FBX/FBXBinaryTokenizer.cpp` and `FBXTokenizer.cpp`), and convert a mesh in it to MeshX ([Converting a mesh](#converting-a-mesh)). All three give the same tree for every fixture.

```csharp
FbxDocument document = FbxDocument.Read("model.fbx");
FbxNode? objects = document.Node("Objects");
```

```python
from resonite_assets.fbx import FbxDocument

document = FbxDocument.read_file("model.fbx")
objects = document.node("Objects")
```

```rust
let document = resonite_assets::fbx::FbxDocument::read_file("model.fbx")?;
let objects = document.node("Objects");
```

## Binary files

| Part | Layout |
|---|---|
| Header | `Kaydara FBX Binary  ` and a zero byte, then `0x1A 0x00`, then the version as a little-endian int32: 27 bytes |
| Node record | end offset, property count, property list length, then a one-byte name length and the name |
| Record fields | 32-bit below version 7500, 64-bit from 7500 |
| End of a child list | a record of all zero bytes (13 bytes, or 25 from 7500), which also ends the top level |

| Code | Property |
|---|---|
| `Y` | int16 |
| `C` | bool, one byte |
| `I` | int32 |
| `F` | float32 |
| `D` | float64 |
| `L` | int64 |
| `S` | string, int32 length then UTF-8 |
| `R` | raw bytes, int32 length |
| `f` `d` `l` `i` `b` | array of float32, float64, int64, int32 or bool: count, encoding (0 raw, 1 zlib) and stored length, each uint32, then the data |

- A property keeps the code it was written with, so a reader can tell an `I` from an `L`.
- A string keeps any zero bytes it holds: FBX writes object names as `Name\0\1Class`, and the reader leaves splitting them to the caller.
- A file is refused as invalid data when a record ends past its parent or the file, when an array's data is not count times the element size, when a zlib array claims more than 1032 times its stored length (the most deflate can expand), when a string is not UTF-8, when a property code is unknown, or when nodes nest deeper than 256.

## ASCII files

Assimp's ASCII tokenizer carries no types, so the reader gives them as Assimp's parser later reads them:

- `;` starts a comment that runs to the end of the line.
- A quoted string runs to the next `"`. There are no escapes.
- A line break ends a property list unless it follows a comma (`FBXTokenizer.cpp`).
- A bare word that is an integer is `L`, any other number is `D`, and anything else is `S`. A number is an optional sign, digits with at most one point, and an optional exponent; `nan` and `inf` are words.
- `*N { a: ... }` is an array: `l` when every value is an integer, `d` otherwise. A count that differs from the values given is refused.
- The version is `FBXHeaderExtension/FBXVersion`, or 0 when the file has none.

## Converting a mesh

`FbxToMesh.Convert` in .NET, `resonite_assets.fbx.to_mesh.convert` in Python and `resonite_assets::fbx::to_mesh::convert` in Rust turn one mesh of the file into a MeshX the way Resonite's model import builds it: Assimp's FBX reader (`FBXMeshGeometry.cpp`, `FBXConverter.cpp`), then the engine's own steps in `ModelImporter`. All three write the same bytes for every fixture.

```csharp
FbxMeshConversion conversion = FbxToMesh.Convert("model.fbx", new FbxMeshOptions { MeshName = "Body" });
```

```python
from resonite_assets.fbx import FbxMeshOptions, to_mesh

conversion = to_mesh.convert_file("model.fbx", FbxMeshOptions(mesh_name="Body"))
```

```rust
use resonite_assets::fbx::{to_mesh, FbxMeshOptions};

let conversion = to_mesh::convert_file("model.fbx", &FbxMeshOptions { mesh_name: Some("Body".into()), ..Default::default() })?;
```

The mesh is chosen by the name of its `Model` node, the name the import gives its slot. A file with one mesh needs no name.

### What the import does, and the converter with it

Each row was measured by importing the fixtures, and patched copies of them, with the engine's Assimp (`Resonite.Assets.EngineTests`, `FbxEngineTests`).

| Step | Effect |
|---|---|
| Materials | Assimp splits a mesh into one mesh per material index, in ascending order; the engine makes each one a submesh. |
| Polygons | No triangulation is asked for. `FlipWindingOrder` reverses each polygon, then `ImportMesh` fans it from its first corner: (v0, v1, v2) for a triangle, `AddQuadAsTriangles` for a quad, `AddTriangleFan` beyond. A one-corner polygon is a point. |
| Vertices | Corners of one material that agree on control point, normal, tangent, binormal, colour and every UV index are one vertex. |
| Mirror | X is negated on positions, normals, tangents, binormals and blendshape deltas. UVs are kept as they are, with no V flip. |
| Tangents | Kept only when the file has normals, tangents and binormals. W is 1 when the binormal agrees with cross(normal, tangent) of the mirrored vectors, and -1 when it does not. |
| Node transform | Stays on the node. Vertices are kept in the mesh's own space. |
| Bones | A skin cluster with weights is a bone, named after the `Model` it links to. Its bind pose is the cluster's `Transform`, read column by column and mirrored as glTF's inverse bind matrices are. `TransformLink` and the mesh node's transform do not enter it. |
| Weights | The four largest influences of a vertex, sorted, as `BoneBinding` keeps them. A vertex with no influence is bound to bone 0. |
| Layers | The first normal, tangent, binormal and material element a `Layer` names, up to 8 UV sets, and the first colour set. |

### Where the converter keeps what the author made

- **Blendshapes.** The import makes a blendshape of every shape in a channel, names it `channel.shape` and gives it a single frame at weight 1, so a channel's in-between shapes become shapes of their own (`fbx-in-between-shapes-split`). The default blendshape layout, `PerChannel`, makes one blendshape per channel, named after the channel, and each shape in it becomes a frame at its `FullWeights` value over 100; the engine hands every frame with its weight to the renderer. A channel with one shape has one frame at weight 1. The `PerShapeAsImported` layout splits and names the shapes as the import does, for matching the drivers of a model that was imported; it loses the in-between weighting as the import does.
- **Shapes without normals.** The engine's Assimp drops a shape whose geometry has no `Normals` array (`fbx-shape-without-normals-dropped`). The converter keeps it, with position deltas only.

- **Blendshape names.** The import names the blendshape of a single-shape channel `channel.shape` as well, so a channel Blender wrote as `Smile` arrives as `Smile.Smile` (`fbx-blendshape-renamed`). The `PerChannel` layout keeps the channel's name.

### Checking a file

`FbxImportCheck.Check` in .NET, `import_checks.check_fbx_file` in Python and `import_checks::check_fbx_file` in Rust count what the import does to every mesh of a file, and `resonite-assets check` reads `.fbx` with them. The engine tests (`FbxImportCheckEngineTests`) compare each count with the engine's import of the same fixture.

| Finding | Counted when | Named |
|---|---|---|
| `fbx-in-between-shapes-split` | a channel holds more than one shape | `geometry/channel` |
| `fbx-shape-without-normals-dropped` | a shape has no `Normals` array | `geometry/channel.shape` |
| `fbx-blendshape-renamed` | a channel holds one shape, which arrives as `channel.shape` | `geometry/channel` |
| `duplicate-blendshape-name` | an arriving shape takes a name already taken, and the import appends `_` | |
| `empty-blendshape-stripped` | no delta of an arriving shape reaches 0.001 mesh units | `geometry/channel.shape`, under its imported name |
| `bone-influences-over-4` | a control point has more than four cluster weights | |
| `negative-scale-node` | a model under the scene root has an `Lcl Scaling` whose product is negative; a scale such as (-1, -1, 1) is a rotation and is not counted | the node |

`--accept-strip` and `--accept-strips-below` work as for glTF. The check reads no materials yet, so `--expect-materials` is refused for `.fbx`.
- **Colours.** An FBX file says nothing about the colour space of its vertex colours, and Blender's exporter writes them as sRGB unless told otherwise. The converter therefore stores them under the sRGB profile by default, so the renderer converts them to linear at upload. The import reads them as sRGB as well, so both draw the same colours. glTF differs because its specification says `COLOR_0` holds linear values, so the glTF converter's default is Linear ([gltf.md](gltf.md)). `VertexColourProfile` `Linear` stores the same values as Linear; `sRGBAlpha` is refused.

### Losses

A loss is refused unless it is allowed by name, as for glTF.

| Loss | What is dropped |
|---|---|
| `bone-influences-over-4` | influences past a vertex's four largest; the kept weights are scaled to sum to one unless the trim option says to keep them |
| `colour-sets-beyond-first` | every colour set after the first |
| `line-polygons` | two-corner polygons, which the engine makes no element of |

A geometry without `Vertices` or `PolygonVertexIndex`, a corner that names a missing vertex, a last polygon with no end marker, or a layer that maps fewer values than the geometry needs is refused as invalid data.

## Fixtures

`fixtures/fbx/build_fbx_fixtures.py` writes a binary file at versions 7400 and 7500 and an ASCII file, each with an outline of the tree it was written from. The outline holds every value as text and every array as its count and SHA-256, so it is independent of the readers. Each language reads each file and must give its outline exactly, and refuses every file in `fixtures/fbx/malformed/`.

`fixtures/fbx/export_blender_fixtures.py`, run in Blender 4.4, exports the mesh cases: polygons with two materials and two UV maps, a skinned strip, shape keys, and a mesh with tangents. Six files are written by hand for what Blender does not export: `synthetic_mesh.fbx` (a line, a point, a second colour set and indexed UVs), `synthetic_in_between.fbx` (a channel with an in-between shape), `synthetic_shape_without_normals.fbx`, `synthetic_blendshape_findings.fbx` (a duplicate channel name and a shape that moves nothing), `synthetic_five_influences.fbx` (a vertex in five clusters) and `synthetic_mirrored_nodes.fbx` (a mirror, a mirror in depth, and a turn of two mirrors). `checks.json` gives each file's `check` report, which the conformance runner holds every language to. `conversions.json` lists each case with its MeshX, the losses it allows and the losses it reports. The .NET tests write the MeshX files (`RESONITE_ASSETS_WRITE_FIXTURES=1`) and the engine tests compare each one with the engine's import of the same file.
