# glTF

Resonite imports `.glb` and `.gltf` files with Assimp, in `FrooxEngine.ModelImporter`. The library converts one glTF mesh to MeshX, one glTF animation to AnimX, and a MeshX to `.glb` the same way, in .NET (`Resonite.Assets.Gltf`), Python (`resonite_assets.gltf`) and Rust (`resonite_assets::gltf`). All three give the same MeshX bytes for every fixture. The `convert` command follows, as [ROADMAP.md](../../ROADMAP.md#gltf-and-meshx) describes.

## Converting a mesh

```csharp
GltfMeshConversion result = GltfToMesh.Convert("model.glb", new GltfMeshOptions { MeshName = "Body" });
MeshXFormat.Write("body.meshx", result.Mesh);
foreach (string warning in result.Warnings)
    Console.Error.WriteLine(warning);
```

```python
from resonite_assets import meshes
from resonite_assets.gltf import GltfMeshOptions, to_mesh

result = to_mesh.convert_file("model.glb", GltfMeshOptions(mesh_name="Body"))
meshes.write_file("body.meshx", result.mesh)
```

```rust
let result = to_mesh::convert_file("model.glb", &GltfMeshOptions { mesh_name: Some("Body".into()), ..Default::default() })?;
meshx::write_file("body.meshx", &result.mesh, AssetEncoding::Lz4)?;
```

Several threads may convert meshes from one loaded `GltfFile` at once. In .NET, dispose it only after the last conversion returns. Do not edit a loaded file after its first conversion: where the nodes place each mesh is read once and kept, so a later edit of Python's `GltfFile.root` is not seen there.

A file with one mesh needs no choice. With several, pass the mesh name or index; otherwise the converter stops and lists them.

A `.gltf` file finds its buffers beside it or in base64 `data:` URIs. A file that requires an extension the reader does not handle, such as Draco compression, is refused by name.

A malformed file is refused before anything is read from its buffers: `InvalidDataException` in .NET, `AssetFormatError` in Python, `Error::InvalidData` in Rust. The reader refuses:

- an accessor of more than 2,147,483,591 components, which is the .NET array limit;
- a buffer view that names a missing buffer, runs past the end of its buffer, or has a stride smaller than one element;
- an accessor whose last element ends past its buffer view;
- a sparse accessor that replaces more elements than it has, names an element past its count, or reads past its views;
- a GLB chunk that runs past the end of the file or the length in the GLB header;
- an index, count, offset or other integer member that is not written as a 32-bit integer (`3.0` is not one);
- JSON that cannot be read, `NaN` and `Infinity` included.

The converter then refuses:

- a vertex attribute or morph target attribute whose count is not the `POSITION` count;
- an attribute with the wrong number of components: `NORMAL` and target attributes 3, `TANGENT` 4, `TEXCOORD_n` 2, `COLOR_0` 3 or 4, `JOINTS_n` and `WEIGHTS_n` 4;
- a weight that is infinite or NaN;
- a joint index the skin does not have, whatever its size;
- kept weights that sum to infinity, so they cannot be renormalised;
- `inverseBindMatrices` that are not `MAT4`, or fewer than the skin's joints.

The `n` of `TEXCOORD_n`, `JOINTS_n` and `WEIGHTS_n` is plain ASCII digits. A name with a sign, a space or another script's digits is a custom attribute.

To write a MeshX as `.glb`:

```csharp
MeshToGltf.Write("body.glb", MeshXFormat.Read("body.meshx"));
```

COLOR_0 is written as linear values, which is what glTF says the attribute holds: a mesh under the Linear profile is written as it is, and one under another profile is converted (`colour-profile-rounding`). A `.glb` written this way and then imported by Resonite's model import with vertex colours on still comes in darker, because the importer converts the values a second time; the import check reports it as `vertex-colours-linearised-twice`. The vertex colour profile option set to sRGB writes values encoded for that importer instead.

## Leaving out unused vertices

Meshes of one file can share large accessors, each using a small part, and the default conversion writes every vertex of the accessor into every such mesh. `LeaveOutUnusedVertices` (.NET), `leave_out_unused_vertices` (Python and Rust) writes only the vertices that a point, line or triangle index names. It is off by default.

What stays keeps its order and values: positions, normals, tangents, colours, UVs, bone bindings and blendshape deltas. Indices are renumbered, so triangles and points are unchanged. The result's `UnusedVerticesLeftOut` (`unused_vertices_left_out`) counts the vertices not written; a vertex that only a line uses is written, although the line is not.

- A primitive with no indices uses every vertex of its accessors.
- Primitives that share their vertices share the set of used ones.
- Loss counts cover the written vertices: a UV value or tangent that would be changed only on an unused vertex no longer refuses the conversion.
- Damage is refused as without the option, on unused vertices too: a weight that is not finite, a joint the skin does not have, a sparse index past the count. For a skinned mesh this reads every joint and weight value of its skin accessors at the first mesh of a loaded file that needs them; other attributes are read only where used.
- A mesh that uses no vertex converts to a MeshX with none. The engine stops reading such a file at its vertex count, so it loads as an empty mesh without its submeshes, bones and blendshapes.

## How a glTF mesh becomes a MeshX

The converter makes what the engine's import makes, read from `ModelImporter.PreprocessScene` and `ModelImporter.ImportMesh`, except for vertex colours, which keep the profile glTF gives them unless the options ask for the import's:

| glTF | MeshX |
|---|---|
| `POSITION`, `NORMAL` | X negated: the importer mirrors the scene into the engine's left-handed space. |
| `TANGENT` | X negated. W is what the importer computes from the mirrored normal, tangent and bitangent, which is the file's W unless the tangent is parallel to the normal. |
| triangles | Each `(a, b, c)` becomes `(c, b, a)`, as Assimp's `FlipWindingOrder` leaves them. Strips and fans become triangle lists. |
| points | A point submesh. |
| primitives | One submesh per primitive, in file order. Primitives that use the same attribute accessors share their vertices. |
| `TEXCOORD_n` | V becomes 1 - V. Normalized byte and short coordinates are scaled to 0..1. |
| `COLOR_0` | The values as stored, under the MeshX colour profile the vertex colour profile option names. Linear, the default, is what glTF says the values are: the renderer is given them unchanged (`MeshBufferGenerator.FillColors`), as the file's author meant. sRGB gives what the import gives: the importer reads the values as sRGB and converts them to linear (`vertex-colours-linearised-twice`), and the renderer converts an sRGB mesh at upload with the same function, so both draw the same. sRGB with alpha is refused. A vertex without a colour is white. FBX colours default to sRGB instead, because FBX names no colour space and Blender writes sRGB ([fbx.md](fbx.md)). |
| skin | One bone per joint, in joint order, named after its node. An unnamed node is `nodes[N]`, the name Assimp gives it. The bind pose is the inverse bind matrix mirrored like the vertices (negate row 0 and column 0, except the corner). A skin without matrices binds with identity. |
| `JOINTS_n`, `WEIGHTS_n` | Every set is read. Influences are taken in joint order with the engine's `BoneBinding.AddBone`, so the four largest are kept, then sorted largest first. A vertex with no influence is bound to bone 0 with weight 1. |
| morph targets | One blendshape each, named from `extras.targetNames`, with a single frame at weight 1. A name the mesh already has gets `_` appended until it is free, as the import does: the engine's MeshX refuses to load two shapes of one name. Position, normal and tangent deltas are mirrored. |

Vertex order and triangle order stay as the file has them. The engine also welds identical vertices and reorders triangles for the GPU cache; neither changes what is drawn.

## Where the converter keeps what the importer changes

- Weights of up to four influences stay as stored. The importer rescales every vertex to sum to one and drops influences under 0.0001.
- Blendshape deltas stay as stored. The importer keeps `(base + delta) - base`, and for normals and tangents the difference of normalized vectors. Both reach the same vertex at full weight.

The engine tests also measured what the engine's Assimp build does with valid glTF:

- A three-component `COLOR_0` gets alpha 0; glTF says 1, and the converter writes 1.
- `TANGENT` morph targets are ignored. The converter keeps them.
- Normalized integer `TEXCOORD_n` values are read as if they were floats, which gives NaN and denormals.
- A skin without `inverseBindMatrices` crashes the import.
- A point primitive after the first lands on the wrong vertices, because `ImportMesh` adds no vertex offset to points.
- `LimitBoneWeights` removes a joint whose every weight it trimmed. The converter keeps every joint of the skin.

## Losses

A conversion refuses to write anything the output cannot hold, as [conformance/README.md](../../conformance/README.md#converting-to-and-from-other-formats) describes. The allowed losses option names the losses to let through; each one is still reported with its count. An unknown name is refused: `ArgumentException` in .NET, `ValueError` in Python, `Error::InvalidArgument` in Rust. A refused conversion raises `LossRefusedException`, `LossRefusedError` or `Error::LossRefused`, listing every loss.

glTF to MeshX:

| Loss | Counted in | When allowed |
|---|---|---|
| `bone-influences-over-4` | vertices | The four largest influences stay, rescaled to sum to one. The influence trim option set to keep weights leaves their weights as they are. |
| `colour-sets-beyond-first` | attributes | `COLOR_1` and later are left out. |
| `custom-attributes` | attributes | Attributes starting with `_`, and sets with gaps, are left out. |
| `line-primitives` | primitives | Lines and line strips are left out. MeshX has no line topology. |
| `morph-target-attributes` | attributes | Morph target attributes other than position, normal and tangent are left out. |
| `tangent-handedness` | vertices | The tangent W the engine computes differs from the file's: a tangent parallel to its normal, or a W other than 1 or -1. |
| `unskinned-joints` | primitives | `JOINTS_0` on a mesh that no node gives a skin. The weights are left out. |
| `uv-flip-rounding` | UV values | 1 - V is stored. Below 0.5 a float has finer steps than near 1, so some V values come back up to 2^-25 away. |

MeshX to `.glb`:

| Loss | Counted in | When allowed |
|---|---|---|
| `blendshape-frames` | blendshapes | A blendshape without exactly one frame at weight 1 is written as its last frame. |
| `colour-profile-rounding` | vertices | Colours stored under another profile than the vertex colour profile option names (Linear by default, or sRGB for a file meant for the importer) are converted with the engine's `ColorProfileHelper` functions. |
| `empty-submesh-slots` | slots | Empty topology slots are left out. |
| `empty-uv-channels` | channels | An unused channel before a used one is written as zeros; a trailing one is left out. |
| `uv-channels-3d-4d` | channels | Only the first two coordinates are written. |
| `uv-flip-rounding` | UV values | As above, in the other direction. |

## Metallic roughness textures

A glTF `metallicRoughnessTexture` keeps roughness in green and metallic in blue (red is often occlusion). `PBS_Metallic.MetallicMap` takes the layout the engine's PBS mapper builds when it combines a metallic and a roughness image (`ModelImportSettings.PBS`): a linear texture with metallic in RGB and smoothness, `1 - roughness`, in alpha. The model import never builds it from a glTF texture (`metallic-roughness-texture-misread`), so a package carries the repacked map instead:

```csharp
RgbaImage map = MetallicMap.FromGltfMetallicRoughness(image, new GltfMetallicMapOptions { MetallicFactor = 1f, RoughnessFactor = 0.5f });
```

```python
from resonite_assets.textures.metallic_map import GltfMetallicMapOptions, from_gltf_metallic_roughness
metallic_map = from_gltf_metallic_roughness(image, GltfMetallicMapOptions(roughness_factor=0.5))
```

```rust
let map = metallic_map::from_gltf_metallic_roughness(&image, &GltfMetallicMapOptions { roughness_factor: 0.5, ..Default::default() })?;
```

Metallic is `blue * metallicFactor` in all three colour channels and alpha is `1 - green * roughnessFactor`, so the factors are in the map. A factor outside 0 to 1 is refused. The image is decoded pixels (`RgbaImage`, or a float32 array of shape `(height, width, 4)` in Python). In .NET, `ImageFile.Read(bytes).Pixels.ToRgbaImage()` gives one from a PNG or JPEG texture ([png.md](png.md), [jpeg.md](jpeg.md)), and `PngFormat.Write(PixelImage.FromRgbaImage(map, bitDepth))` writes the map back as a PNG at the texture's depth. Python and Rust read and write no image file yet. The import-matching option gives what the import makes of the texture instead: no metallic, and smoothness `1 - red`, with the factors ignored. The engine test `MetallicMapEngineTests` runs the engine's own composition delegate on engine bitmaps and compares both.

## Converting an animation

```csharp
GltfAnimationConversion result = GltfToAnimation.Convert("model.glb", new GltfAnimationOptions { AnimationName = "Walk" });
AnimXFormat.Write("walk.animx", result.Animation);
foreach (GltfAnimationTarget target in result.Targets)
    Console.WriteLine($"{target.TrackIndex}: node {target.NodeIndex} '{target.NodeName}' {target.Path}");
```

```python
from resonite_assets import animx
from resonite_assets.gltf import GltfAnimationOptions, to_animation

result = to_animation.convert_file("model.glb", GltfAnimationOptions(animation_name="Walk"))
animx.write_file("walk.animx", result.animation)
```

```rust
let result = to_animation::convert_file("model.glb", &GltfAnimationOptions { animation_name: Some("Walk".into()), ..Default::default() })?;
animx::write_file("walk.animx", &result.animation, AssetEncoding::Lz4)?;
```

One glTF animation becomes one `Animation`. A file with one animation needs no choice. With several, pass the name or index; otherwise the converter stops and lists them. Every key keeps its time and its interpolation, and nothing is resampled.

| glTF | AnimX |
|---|---|
| translation channel | A `float3` track, node as below, property `Position`. X is negated, as for mesh vertices. |
| rotation channel | A `floatQ` track, property `Rotation`. Y and Z are negated, which is the engine's mirror of a rotation about the X flip. |
| scale channel | A `float3` track, property `Scale`, unchanged. |
| weights channel | One `float` track per morph target, property `BlendShape/N` with N the target's index, unchanged. The node's mesh names the target in `extras.targetNames`, which the result's targets carry. |
| `LINEAR` | `Linear`. |
| `STEP` | `Hold`. |
| `CUBICSPLINE` | `CubicBezier`: a key's value is the middle element of its triple, and the in and out tangents become control points. With a step of time T from a key to the next, the key's right control point is its value plus T/3 times its out tangent, and the next key's left control point is its value minus T/3 times that key's in tangent. The engine's Bezier evaluation of those points is glTF's Hermite curve, and the key at each end leaves its unused side at its own value. Tangents are mirrored with their values. |

A track's node is the glTF node's name, or `nodes[N]` for an unnamed node, as the bone names are. Two nodes of one name are two tracks of that name, told apart by the node index in `Targets` (the converter warns). `Targets` lists, for each track in order, the glTF node index and name, the path, and for a morph weight the target index and name, so a caller binds by index and does not depend on the string. The animation's global duration is its longest track, as the engine sets it.

Rotation keys of a `LINEAR` channel keep the short way: a key whose dot product with the key before is negative has its sign flipped, which is the same rotation, and the engine's interpolation then takes the short path (the converter counts these in a warning). The engine blends two rotation keys with a normalized lerp and glTF with a slerp. The two agree at both keys and part in between by at most 0.001 degrees for a 10 degree turn, 0.9 degrees for a 90 degree turn and 6.8 degrees for a 170 degree turn, so a linear rotation segment that parts by more than a millionth of a radian is the loss `rotation-linear-nlerp`. The subdivide linear rotations option (`SubdivideLinearRotations` in .NET, `subdivide_linear_rotations` in Python and Rust) keeps the motion instead: each such segment gets slerp keys at equal steps between its two keys, the fewest that hold every part within half a millionth of a radian, and the keys as written are measured again, so a part float32 rounding pushes over still counts as the loss. The file's own keys keep their times and values; the conversion's added rotation keys count and a warning give how many keys were added. Two fixtures convert with the option, and all three languages write their keys byte for byte: `lossy_subdivided` is the `lossy` file, and `rotation_subdivided` has key times float32 cannot hold exactly and two turns of different size. `CUBICSPLINE` rotations are normalized by the engine as glTF says, so they have no such loss.

An animation channel whose target the library cannot place is refused unless the loss is allowed:

| Loss | Counted in | When allowed |
|---|---|---|
| `animation-pointer-channels` | channels | A channel that targets a property by pointer (`KHR_animation_pointer`) is left out. |
| `channels-without-node` | channels | A channel with no target node is left out. |
| `rotation-linear-nlerp` | segments | A linear rotation segment plays as a normalized lerp, which parts from glTF's slerp. The warning gives the largest difference in degrees. |

A sampler whose input and output counts disagree, a time that is negative, not finite or earlier than the key before it, an interpolation other than the three above, a weights channel whose count does not match the node's mesh, and a cubic spline of one key are refused as invalid data.

The engine's own import (`ModelImporter.ImportAnimations`, through Assimp) keeps less, which the converter does not copy. It reads only the translation, rotation and scale channels, plays every key `Linear` (a `STEP` or `CUBICSPLINE` channel keeps its keys and values and loses its interpolation and tangents), makes no track from a morph weight channel, pads each animated node with a one key track for each property the file does not animate, skips a clip of no length or without node channels, and merges animations that each hold one node channel into one clip named after the file. For a file with only `LINEAR` translation, rotation and scale channels, the converter's keys and the engine's agree, with times within one float step and values within 3e-7. `testing/engine_probes/gltf_animation_live.py` in the Resonite research repository imports a file with the engine on a test client and compares every key: the hand worked fixtures and a real file of four animations and 109 tracks agreed.

## Scene parts

A MeshX holds one mesh. The converter warns about everything else in the file it leaves behind: materials, textures, animations (converted on their own, above), other meshes, cameras, lights, nodes that carry a transform, and default blendshape weights. A working Resonite item that needs them is a saved object (BRSON) or a ResonitePackage.

## MeshX to glb

The writer puts one mesh in the file, with one primitive per submesh, all sharing one set of accessors. Bones become joint nodes placed at the inverse of their bind pose, so the file opens in bind pose. Blendshapes become morph targets, named in `extras.targetNames`. Every mapping above is undone, so a MeshX written to `.glb` and converted back gives the same bytes, except for the losses the writer reported and the joints below.

A joint whose bind pose mirrors (its 3x3 part has a negative determinant) would be a node with a negative scale, and Resonite's model import places such a node with its X axis flipped back (`negative-scale-node`), so the mesh no longer sits on its bones. By default the writer gives that joint the frame J times diag(-1, 1, 1) instead, which does not mirror, and the matching inverse bind matrix, with row 0 negated: J times the inverse bind is unchanged, so every vertex rests where it did and the import places the joint right. Converted back, that bone's bind pose has row 0 negated. The option `BakeJointMirrors` (`bake_joint_mirrors`) set to false writes the joint as it is.

JSON numbers are written as .NET's `float.ToString("R")` writes them: the shortest digits that read back as the same float, with an exact tie broken to the even digit, in fixed notation from `0.0001` up to below `1E+09` and as `1E-05` or `1E+20` outside it. Accessor bounds take the first of equal values, as `Enumerable.Min` and `Max` do, so `-0` and `0` come from the data. JSON has no NaN or infinity, so a mesh that would put one in the file is refused as invalid data, as are a bone index that names no bone and a submesh index that names no vertex. All three languages write the same bytes.

## What the import check measures

- Assimp makes bones only from a node's skin, so a mesh that no skinned node places imports rigid, whatever its `JOINTS_0` names. The `neutral_bone` check looks up its joint index in the skin of each node that places the mesh.
- Empty blendshapes are found the way `MeshX.StripEmptyBlendshapes` finds them, on the deltas `ModelImporter.ImportMesh` computes: the morphed position minus the base position, and the difference of the two normals each normalized. Assimp drops `TANGENT` targets, so tangents never count.
- A JSON number the check reads into a float (a material factor, a sampler mode, a texture coordinate set, a node matrix or scale, a morph target weight) is refused with its path when a 32-bit float would hold it as infinity or zero. `extras` are not read.

## Tests

- `GltfTests` (.NET), `test_gltf.py` (Python) and `tests/gltf.rs` (Rust) check every mapping and loss on the fixtures, and that each converted fixture survives `.glb` and back.
- `GltfAnimationTests` (.NET), `test_gltf_animation.py` (Python) and `tests/gltf_animation.rs` (Rust) check the animation conversion on hand worked keys, and every language gives each `animation_NAME.converted.plain.animx` fixture byte for byte.
- `checks/mutations/gltf_animation.json` holds fourteen faults, from an unmirrored translation to a cubic tangent on the wrong side; `python checks/mutate.py checks/mutations/gltf_animation.json` puts each one in and shows `GltfAnimationTests` fail.
- `GltfEngineTests` imports every fixture with the Assimp library Resonite ships, the importer's flags, the engine's `PreprocessScene` and the steps of `ImportMesh`, and compares the result with the converter's corner by corner. Where the two differ on purpose, the test says which side does what.
- `fixtures/gltf/cases.json` lists each input, the MeshX it gives, and the losses it reports. Each language converts every case to those exact bytes.
- `NAME.written.glb` is the converted fixture mesh as .NET writes it, and every language writes the same bytes. `float_text.json` holds .NET's text for 4,000 floats: edge values, each power of ten and its neighbours, and values spread over every exponent.
- `fixtures/gltf/malformed/` holds one file for each rule above, and every language refuses each one as invalid data. `odd/attribute_names.glb` checks that each language reads the same names as custom attributes.
