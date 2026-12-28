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
- **Animation time.** The import reads Assimp's animation times as milliseconds though Assimp gives seconds, so a 2.0 second stack arrives as a clip of 0.002 seconds on engine 2.57.5 (`fbx-animation-time-scaled`, measured in a live client). The converter keeps the file's seconds, and the engine's AnimX load runs no importer.

### Checking a file

`FbxImportCheck.Check` in .NET, `import_checks.check_fbx_file` in Python and `import_checks::check_fbx_file` in Rust count what the import does to every mesh of a file, and `resonite-assets check` reads `.fbx` with them. The engine tests (`FbxImportCheckEngineTests`) compare each count with the engine's import of the same fixture.

| Finding | Counted when | Named |
|---|---|---|
| `fbx-in-between-shapes-split` | a channel holds more than one shape | `geometry/channel` |
| `fbx-shape-without-normals-dropped` | a shape has no `Normals` array | `geometry/channel.shape` |
| `fbx-blendshape-renamed` | a channel holds one shape, which arrives as `channel.shape` | `geometry/channel` |
| `fbx-animation-time-scaled` | an animation stack holds at least one key on a transform curve (`Lcl Translation`, `Lcl Rotation` or `Lcl Scaling`); the import plays the clip 1000 times too fast | the stack |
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

A geometry without `Vertices` or `PolygonVertexIndex`, a corner that names a missing vertex, a last polygon with no end marker, or a layer that maps fewer values than the geometry needs is refused as invalid data. So is a finite number in a mesh array, a transform property or a transform curve that a 32-bit float would hold as infinity or zero, and an ASCII number too large or too small for a double. A transform whose composed position or scale passes the float range is refused too.

## Reading the scene

`FbxSceneFile.Read` in .NET, `FbxSceneFile.read_file` in Python (`resonite_assets.fbx`) and `FbxSceneFile::read_file` in Rust (`resonite_assets::fbx::scene_file`) give the scene of a file. It holds the Model tree, each model's local transform, the mesh bound to each model, the materials and their texture links, the skins with their bind poses, and the animation stacks. `ConvertMesh` (`convert_mesh` in Python and Rust) runs the mesh conversion above for one model, and `ConvertAnimation` (`convert_animation`) converts one animation stack. All three languages give the values of `fixtures/fbx/scene_reading.json`: doubles within 1e-9 and floats within 1e-6, the same refusals by name and the same losses with their counts.

In Rust a model's parent, children, materials, a skin's mesh and joints, and an animation target's model are indices into the file's `models` and `materials` lists.

```csharp
FbxSceneFile scene = FbxSceneFile.Read("model.fbx");
foreach (FbxModel model in scene.Models)
    Console.WriteLine($"{model.Name} {model.EngineTransform.Position}");
FbxAnimationConversion clip = scene.ConvertAnimation(new FbxAnimationOptions { StackName = "Walk" });
```

### Node transforms

A model's `LocalMatrix` is composed as the FBX SDK documents it: `T * Roff * Rp * Rpre * R * Rpost^-1 * Rp^-1 * Soff * Sp * S * Sp^-1`, in double precision with column vectors. Pre and post rotation are XYZ Euler angles in degrees, `R` takes the model's `RotationOrder` (`XYZ` turns X first, so its matrix is `Rz * Ry * Rx`), and the Spheric order is refused by name. A matrix listed in the file (`Transform`, `TransformLink`, a pose `Matrix`) is written column after column, so entry `i` is row `i mod 4`, column `i div 4`.

A child takes its parent's matrix as one product, as Assimp and the engine compose it, which is the SDK's default inherit type (`RSrs`, 1). A model with `RotationActive` off is refused by name (`fbx-rotation-inactive`). A model with any other `InheritType` is refused by name (`fbx-inherit-type`) because the other two compose a rotated child under a non-uniform parent scale differently.

`EngineTransform` is the matrix after the import's X mirror (`S * M * S` with `S = diag(-1, 1, 1)`), split into the position, rotation and scale a slot takes: position `(-x, y, z)`, rotation `(x, -y, -z, w)`, scale unchanged. `HasShear` is true when the local matrix is not a rotation and a scale, and then `EngineTransform` is the nearest one and not the same matrix.

The geometric transform moves the model's geometry and not its children, and has its own matrix, `GeometricMatrix`. The reader turns the geometric rotation by the model's own rotation order, as Assimp does and the engine imports through Assimp; the SDK's own rule for it is unchecked.

The engine tests (`FbxSceneEngineTests`) compare every model's matrix with Assimp's chain for it, for every Euler order, with each pivot, offset and pre and post rotation alone and together, and for real files named in `RESONITE_ASSETS_FBX_FILES` (none are committed). Assimp's `PreprocessScene` mirror is checked against `EngineTransform` on the same files.

### Skins and materials

`Skins` lists each mesh's clusters: the joint model, the cluster `Transform` and `TransformLink` matrices, and the control points with their weights. `BindPoses` lists the `BindPose` entries that name the mesh or one of its joints. A material keeps every property of its `Properties70` block and a list of texture links, each naming the slot (`DiffuseColor`, `NormalMap`) and holding the texture's file names, its UV properties and the bytes of its video clip when the file embeds them.

### Animation

`ConvertAnimation` reads one stack, chosen by `StackIndex` or `StackName` (a file with several stacks needs one), and refuses a stack with more than one layer (`fbx-animation-layers`). Each model with an animated translation, rotation or scale gets position, rotation and scale tracks named for the model, holding the model's whole local transform at every key time of any of its curves, in the mirrored space and as the slot holds it. Times are seconds (`KTime / 46186158000`). The interpolation of a key follows its `KeyAttrFlags` entry: constant is Hold, linear is Linear. A blendshape channel's `DeformPercent` becomes a track named `BlendShape/<index>` on the mesh model, at one hundredth.

| Loss | When |
|---|---|
| `fbx-between-key-motion-differs` | a segment where the engine's blend of the two keys (lerp for positions and scales, nlerp for rotations) parts from the file's curves, such as Euler angle curves or a pivot turning a rotation into a translation; counted per segment |
| `fbx-cubic-tangents` | a key with cubic interpolation, which plays as linear; counted per key |
| `fbx-mixed-interpolation-in-one-track` | the curves of one model change interpolation at the same key and the keys of the tracks cannot say both |
| `fbx-negative-key-times-shifted` | a key before time zero, so every time moves later by the earliest, as the engine's import does |
| `fbx-sheared-keys` | a key whose local matrix is not a rotation and a scale |
| `fbx-unsupported-animated-properties` | a curve node that animates anything but a model's translation, rotation or scale or a blendshape weight |

What the engine does with the same file, measured on engine 2026.12.15.39 by importing it with animation on in a running client and comparing each model's slot chain and each animation key with this reader's output:

- **Node transforms.** A model with pivots, offsets or pre and post rotation becomes a chain of slots named `Model_$AssimpFbx$_Part` ending in the slot named `Model`. The product of the chain equals `LocalMatrix` after the mirror, within 2.4e-6, for every Euler order.
- **Animation time.** The engine reads every FBX animation time as milliseconds, although Assimp gives seconds, so a clip plays 1000 times too fast (a key at 1 second lands at 0.001). This reader keeps seconds.
- **Pivoted models.** The engine puts the keys of a pivoted model on its end slot and leaves the chain slots at their file values, so the pose is the chain stacked under the keys. The keys here hold the whole local transform of the model, so a consumer sets them on the model's own slot and nothing is stacked.
- **Key count.** Assimp adds a key just before a constant key, so the engine's clip can hold one more key than the file.
- **Tracks.** The engine makes position, rotation and scale tracks for every animated model, and this reader makes the tracks that animate.

## Fixtures

`fixtures/fbx/build_fbx_fixtures.py` writes a binary file at versions 7400 and 7500 and an ASCII file, each with an outline of the tree it was written from. The outline holds every value as text and every array as its count and SHA-256, so it is independent of the readers. Each language reads each file and must give its outline exactly, and refuses every file in `fixtures/fbx/malformed/`.

`fixtures/fbx/build_scene_fixtures.py` writes the scene fixtures (`scene_*.fbx`): models in every Euler order with pivots, offsets and pre and post rotation, and animation stacks with linear, constant, cubic and negative keys; the values are tabled in the script and are independent of the reader.

`fixtures/fbx/export_blender_fixtures.py`, run in Blender 4.4, exports the mesh cases: polygons with two materials and two UV maps, a skinned strip, shape keys, and a mesh with tangents. Six files are written by hand for what Blender does not export: `synthetic_mesh.fbx` (a line, a point, a second colour set and indexed UVs), `synthetic_in_between.fbx` (a channel with an in-between shape), `synthetic_shape_without_normals.fbx`, `synthetic_blendshape_findings.fbx` (a duplicate channel name and a shape that moves nothing), `synthetic_five_influences.fbx` (a vertex in five clusters) and `synthetic_mirrored_nodes.fbx` (a mirror, a mirror in depth, and a turn of two mirrors). `checks.json` gives each file's `check` report, which the conformance runner holds every language to. `conversions.json` lists each case with its MeshX, the losses it allows and the losses it reports. The .NET tests write the MeshX files (`RESONITE_ASSETS_WRITE_FIXTURES=1`) and the engine tests compare each one with the engine's import of the same file.
