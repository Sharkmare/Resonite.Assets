# glTF

Resonite imports `.glb` and `.gltf` files with Assimp, in `FrooxEngine.ModelImporter`. The library converts one glTF mesh to MeshX and a MeshX to `.glb` the same way, in .NET (`Resonite.Assets.Gltf`), Python (`resonite_assets.gltf`) and Rust (`resonite_assets::gltf`). All three give the same MeshX bytes for every fixture. The `convert` command follows, as [ROADMAP.md](../../ROADMAP.md#gltf-and-meshx) describes.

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

A file with one mesh needs no choice. With several, pass the mesh name or index; otherwise the converter stops and lists them.

A `.gltf` file finds its buffers beside it or in base64 `data:` URIs. A file that requires an extension the reader does not handle, such as Draco compression, is refused by name.

A malformed file is refused before anything is read from its buffers: `InvalidDataException` in .NET, `AssetFormatError` in Python, `Error::InvalidData` in Rust. The reader refuses:

- an accessor of more than 2,147,483,591 components, which is the .NET array limit;
- a buffer view that names a missing buffer, runs past the end of its buffer, or has a stride smaller than one element;
- an accessor whose last element ends past its buffer view;
- a sparse accessor that replaces more elements than it has, names an element past its count, or reads past its views;
- a GLB chunk that runs past the end of the file.

The converter then refuses:

- a vertex attribute or morph target attribute whose count is not the `POSITION` count;
- an attribute with the wrong number of components: `NORMAL` and target attributes 3, `TANGENT` 4, `TEXCOORD_n` 2, `COLOR_0` 3 or 4, `JOINTS_n` and `WEIGHTS_n` 4;
- a weight that is infinite or NaN;
- a joint index the skin does not have, counting a value past 2,147,483,647 as one;
- `inverseBindMatrices` that are not `MAT4`, or fewer than the skin's joints.

The `n` of `TEXCOORD_n`, `JOINTS_n` and `WEIGHTS_n` is plain ASCII digits. A name with a sign, a space or another script's digits is a custom attribute.

To write a MeshX as `.glb`:

```csharp
MeshToGltf.Write("body.glb", MeshXFormat.Read("body.meshx"));
```

COLOR_0 is written as linear values, which is what glTF says the attribute holds: a mesh under the Linear profile is written as it is, and one under another profile is converted (`colour-profile-rounding`). A `.glb` written this way and then imported by Resonite's model import with vertex colours on still comes in darker, because the importer converts the values a second time; the import check reports it as `vertex-colours-linearised-twice`. The vertex colour profile option set to sRGB writes values encoded for that importer instead.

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

## Scene parts

A MeshX holds one mesh. The converter warns about everything else in the file it leaves behind: materials, textures, animations, other meshes, cameras, lights, nodes that carry a transform, and default blendshape weights. A working Resonite item that needs them is a saved object (BRSON) or a ResonitePackage.

## MeshX to glb

The writer puts one mesh in the file, with one primitive per submesh, all sharing one set of accessors. Bones become joint nodes placed at the inverse of their bind pose, so the file opens in bind pose. Blendshapes become morph targets, named in `extras.targetNames`. Every mapping above is undone, so a MeshX written to `.glb` and converted back gives the same bytes, except for the losses the writer reported and the joints below.

A joint whose bind pose mirrors (its 3x3 part has a negative determinant) would be a node with a negative scale, and Resonite's model import places such a node with its X axis flipped back (`negative-scale-node`), so the mesh no longer sits on its bones. By default the writer gives that joint the frame J times diag(-1, 1, 1) instead, which does not mirror, and the matching inverse bind matrix, with row 0 negated: J times the inverse bind is unchanged, so every vertex rests where it did and the import places the joint right. Converted back, that bone's bind pose has row 0 negated. The option `BakeJointMirrors` (`bake_joint_mirrors`) set to false writes the joint as it is.

JSON numbers are written as .NET's `float.ToString("R")` writes them: the shortest digits that read back as the same float, with an exact tie broken to the even digit, in fixed notation from `0.0001` up to below `1E+09` and as `1E-05` or `1E+20` outside it. Accessor bounds take the first of equal values, as `Enumerable.Min` and `Max` do, so `-0` and `0` come from the data. JSON has no NaN or infinity, so a mesh that would put one in the file is refused as invalid data. All three languages write the same bytes.

## What the import check measures

- Assimp makes bones only from a node's skin, so a mesh that no skinned node places imports rigid, whatever its `JOINTS_0` names. The `neutral_bone` check looks up its joint index in the skin of each node that places the mesh.
- Empty blendshapes are found the way `MeshX.StripEmptyBlendshapes` finds them, on the deltas `ModelImporter.ImportMesh` computes: the morphed position minus the base position, and the difference of the two normals each normalized. Assimp drops `TANGENT` targets, so tangents never count.

## Tests

- `GltfTests` (.NET), `test_gltf.py` (Python) and `tests/gltf.rs` (Rust) check every mapping and loss on the fixtures, and that each converted fixture survives `.glb` and back.
- `GltfEngineTests` imports every fixture with the Assimp library Resonite ships, the importer's flags, the engine's `PreprocessScene` and the steps of `ImportMesh`, and compares the result with the converter's corner by corner. Where the two differ on purpose, the test says which side does what.
- `fixtures/gltf/cases.json` lists each input, the MeshX it gives, and the losses it reports. Each language converts every case to those exact bytes.
- `NAME.written.glb` is the converted fixture mesh as .NET writes it, and every language writes the same bytes. `float_text.json` holds .NET's text for 4,000 floats: edge values, each power of ten and its neighbours, and values spread over every exponent.
- `fixtures/gltf/malformed/` holds one file for each rule above, and every language refuses each one as invalid data. `odd/attribute_names.glb` checks that each language reads the same names as custom attributes.
