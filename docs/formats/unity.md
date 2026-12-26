# Unity packages and text-serialized assets

The library reads what a Unity project exchanges: a `.unitypackage`, the YAML Unity writes for scenes, prefabs, materials, animator controllers, clips and other assets, the `.meta` file beside each asset, the GUID map that resolves references between files, and the scene graph of a scene or prefab with its prefab instances expanded. It is in .NET (namespace `Resonite.Assets.Unity`), Python (`resonite_assets.unity`) and Rust (`resonite_assets::unity`), and all three give the same result for every fixture. Nothing is written back.

```csharp
UnityPackage package = UnityPackage.Read("Avatar.unitypackage", UnityPackageAssetBytes.TextSerialized);
UnityProject project = UnityProject.FromPackages(package);
UnitySceneGraph graph = UnitySceneGraph.ResolvePath(project, "Assets/Avatar/Avatar.prefab");
```

```python
from resonite_assets.unity import AssetBytes, UnityPackage, UnityProject, UnitySceneGraph

package = UnityPackage.read_file("Avatar.unitypackage", AssetBytes.TEXT_SERIALIZED)
graph = UnitySceneGraph.resolve_path(UnityProject.from_packages(package), "Assets/Avatar/Avatar.prefab")
```

```rust
use resonite_assets::unity::{AssetBytes, UnityPackage, UnityProject, UnitySceneGraph};

let package = UnityPackage::read_file("Avatar.unitypackage", AssetBytes::TextSerialized)?;
let project = UnityProject::from_packages(&[&package]);
let graph = UnitySceneGraph::resolve_path(&project, "Assets/Avatar/Avatar.prefab")?;
```

`UnityProject.FromFolder` (`from_folder`) reads a project as it sits on disk instead of a package.

## Packages

A `.unitypackage` is a gzip-compressed tar. Each asset is a folder named by its GUID, 32 lowercase hex digits, holding:

| Member | Contents |
|---|---|
| `pathname` | The asset's project path on its first line, such as `Assets/Models/Body.fbx`. Older editors add more lines (a two-digit flag); they are kept as `pathname_extra_lines` and not read. |
| `asset` | The asset's bytes. A folder of the project has no `asset`. |
| `asset.meta` | The `.meta` file, the asset's import settings. |
| `preview.png` | The thumbnail. Its presence is recorded; its bytes are not kept. |
| `.icon.png` | Outside the GUID folders, the package icon chosen in the export dialog. It is recorded as `icon` on the package (length and SHA-256), its bytes are not kept, and a second one is refused. |
| `._asset`, `._asset.meta`, ... | A package packed on macOS (Unity's own TextMeshPro packages among them) can carry an AppleDouble file beside a member: the file's extended attributes, beginning with the magic number `00051607`. Unity skips them. Each is recorded on its entry by member, length and SHA-256; its bytes are not kept. A `._` member that is not named after one of the four members above, or does not begin with the magic number, is refused. |

Members may be written with a leading `./`. The tar may be ustar, GNU (long names) or PAX (`path` and `size` records). The library reads tar with a reader of its own in every language, since .NET's System.Formats.Tar decodes a PAX header as UTF-8 text before splitting its records and so refuses the binary extended attributes macOS tar writes (`SCHILY.xattr.*`); each record's length delimits it, and records other than `path` and `size` are skipped. A header number that is not octal, is negative or is too large is refused naming the member and the byte offset of its header.

The package is read in one forward pass, since seeking back into a compressed tar decompresses it again. Every entry gets its asset's length and SHA-256. Which asset bytes are kept is the caller's choice: all of them, only those Unity serialized as text (what the document reader reads), or none.

`Extract` writes every asset to `<folder>/<pathname>` with its `.meta` beside it, as the editor lays out a project, and returns the GUID map of what it wrote. It stages members first, so a refused package leaves no partial project.

The gzip stream is read through to its trailer once the tar's end marker is read, and the package is refused unless it is exactly one gzip member whose trailer (the CRC-32 and length of what it decompresses to) is whole and correct, with nothing after it. A package cut short just after its last member has a whole tar, and only the trailer shows that it is incomplete. .NET's GZipStream reads such a stream as complete, so the .NET reader computes the CRC-32 and checks the trailer itself.

A package is refused, with the reason, when it is not gzip-compressed or its tar is malformed or truncated; when a member is not under a GUID folder, is a folder inside one, is not a regular file (a symbolic or hard link, a device), or is not one of the four members above; when a folder holds a member twice, or has files and no `pathname`; when two folders name the same path; and when a pathname is empty, absolute, holds a drive, a backslash, or an empty, `.` or `..` part.

## Unity YAML

Unity writes a subset of YAML 1.1, and the library reads that subset with its own reader rather than a general YAML library:

- `%YAML 1.1` and `%TAG !u! tag:unity3d.com,2011:`, then documents headed `--- !u!<class id> &<fileID>`, with ` stripped` after the fileID for a stand-in of a prefab instance's object. Each document body is one mapping from the type name (`GameObject`, `MonoBehaviour`) to its fields.
- Block mappings, block sequences (Unity writes a sequence at its key's indentation), flow mappings and sequences (`{fileID: 0}`, `{x: 0, y: 1, z: 0}`), plain scalars over several lines, and single- and double-quoted scalars with their escapes and line folding.
- Every scalar stays text, as YAML's base schema leaves it. Unity writes a GameObject named `On` or `Null` as a plain scalar, and only the field that reads it knows whether it is a name, a number or a flag.
- A key given twice is kept twice, in order. Unity 5 wrote a material's property maps as repeated `data:` keys, and a reader that keeps only the last value loses every other property. `Get` returns the first value, `GetAll` every one.
- An empty key written bare, `: Any` in a plugin's `.meta`, is read as the key `""`.
- A `.meta` file is one mapping with no document header.

Refused, with the file and line: block scalars (`|`, `>`), anchors and aliases outside headers, tags outside headers, complex keys (`?`), tab indentation, a plain scalar holding `: `, a block collection on its key's line, unclosed quotes and flow collections, unknown escapes, directives other than `%YAML` and Unity's `%TAG`, a document before the `%TAG`, a document end marker (`...`), a header that is not `--- !u!<class> &<fileID>`, a fileID given to two documents, a body that is not one type mapping, text that is not UTF-8, and nesting deeper than 256 levels (each mapping, sequence, flow collection and scalar is one level). A binary SerializedFile is refused by name; it needs Unity's type trees, which the library does not read.

A reference is read as `UnityReference`: `{fileID: N}` inside the file, `{fileID: N, guid: G, type: T}` into another asset, where type 2 is an asset Unity serialized, 3 one an importer made (a model, a texture) and 0 a built-in.

Every MonoBehaviour document is exposed as it is written: its script reference in `m_Script` (the script's GUID, and the fileID of its class, 11500000 for a script asset or a hash for a class in a DLL) and all its other fields as the YAML tree, in the document reader and on each scene graph component, with overrides applied. The library does not interpret any script: what a PhysBone, a VRChat avatar descriptor, a VRCFury feature or a lilToon or Poiyomi material means is left to the caller.

## GUID map

`GuidMap` maps each GUID to its project path. A package gives it from its pathnames. Several packages imported into one project merge, and a GUID two packages ship keeps the first package's path; the others are listed as duplicates. A project folder gives it from every `.meta` under `Assets` and `Packages`, in ordinal path order (by UTF-16 code unit), reading the `guid:` line from the first 512 bytes of each.

## Scene graph

`UnitySceneGraph` resolves a scene or prefab into the hierarchy the editor shows: objects with their name, active flag, layer, tag, parent, children and components in the order the GameObject lists them, and the roots in the order of the scene's `SceneRoots` document (Unity 2022.2 and later) or the file's order. Values stay in Unity's units and space.

Prefab instances (class 1001) are expanded, nested prefabs and the base of a variant included:

- An object of a prefab instance has the address `(instance fileID XOR source fileID) & 0x7FFFFFFFFFFFFFFF` in the file that holds the instance, and so on through every level of nesting. A stripped stand-in in a prefab file carries that address; a scene gives the stand-in an id of its own, and every reference to it is read as a reference to the object at that address.
- Local references in adopted objects are rewritten to the resolved addresses. References into other assets stay as written.
- The instance's root transforms hang from the transform `m_TransformParent` names.
- Overrides are applied in order as property-path writes: a field name per `.` step, `Array.data[n]` for an element, `Array.size` to resize, and `managedReferences[rid].path` into a `[SerializeReference]` entry. A path through an empty field creates what it leaves out. The value written is a reference when the field holds one, or holds nothing and the override carries a reference, and the override's text otherwise.
- `m_RemovedComponents` takes components out; `m_RemovedGameObjects` takes an object, its components and every object under its transform.
- Unity before 2018.3 named the prefab fields `m_PrefabParentObject`, `m_PrefabInternal` and `m_ParentPrefab`; they are read as `m_CorrespondingSourceObject`, `m_PrefabInstance` and `m_SourcePrefab`, as the editor renames them on upgrade. The class 1001 document those files hold for the prefab itself (`m_IsPrefabParent: 1`) is not an instance.

What cannot be applied is listed, not dropped:

- A stale override, with its reason: its target is in another asset than the instance's source; the source has no object with the target's fileID; the target is an object of a model; its property path leads nowhere in the target's fields; or it indexes or sizes an array past 16,777,216 items, a bound that keeps a crafted file from making the reader allocate billions of items.
- An unresolved instance, with its reason: it names no source, its source's GUID is not in the project, or the source could not be read. A prefab that instantiates itself, directly or through others, is refused.

An instance of a model (`.fbx`, `.obj`, `.dae`, `.blend`, `.3ds`, `.max`, `.ma`, `.mb`, `.dxf`, `.skp`, or any asset whose `.meta` holds a `ModelImporter`) stays a reference with its overrides and removed objects, since the library does not read a model's objects yet. An object parented under an object of a model records that object, and a component added onto one is listed apart.

## Materials

`UnityMaterial.Read` (`read`) takes the one Material document (class 21) of a file such as a `.mat`, `FromDocument` (`from_document`) takes a document of any file, and `ReadFile` (`read_file`) opens a path. Nothing is interpreted: the values are the file's, in the file's order.

- `Shader` and `Parent` are references, null when the field is absent. A built-in shader is a reference with the all-zero `0000000000000000f000000000000000` GUID, and the library does not resolve the parent chain, so a variant's inherited values stay with its parent.
- `Textures` holds each `m_TexEnvs` slot with its texture reference (a null reference for an empty slot), tiling and offset. `Floats`, `Ints` and `Colors` hold each saved property with its name and its numbers kept as the text the file wrote, since a number's spelling is part of the file, and a color is its four components `r`, `g`, `b`, `a`. Properties repeat in file order and a repeated name is kept.
- A property section is a list of one-key mappings (the form Unity writes now), a list of `first.name` and `second` pairs (Unity 5), or Unity 4's repeated `data` entries of those pairs. An absent or empty section is empty, and any other shape is refused.
- `Keywords` is `m_ValidKeywords`, or the words of `m_ShaderKeywords` (a string or a list) in files that predate it, with `InvalidKeywords` from `m_InvalidKeywords`. `CustomRenderQueue` is -1 and `LightmapFlags` 0 when absent, and `DoubleSidedGi` and `EnableInstancingVariants` are false.
- A file with no Material document or several, a stripped Material, a section that is none of the forms above, a slot without a texture reference, tiling or offset, a color without all four components, a render queue or flag that is not an integer (a flag must be 0 or 1), or a keyword list, tag map, shader or parent of the wrong kind is refused by name.

## Texture import settings

`UnityTextureImporter.Read` (`read`) takes the tree of a `.meta` file, as `UnityFile.ReadMeta` returns it, and `ReadFile` (`read_file`) opens a path. It holds the `guid`, the importer's `serializedVersion` and the settings of its `TextureImporter` section in five groups, each a name and the value as the file wrote it, or null where the importer's Unity version has no such setting. Nothing is interpreted: `textureType: 8` stays `"8"`.

- `Settings` holds the texture type and shape, alpha usage, readability, NPOT scale, streaming mipmaps, grayscale-to-alpha, cubemap generation, maximum size, format and compression quality. `Mipmaps` (`mipmaps`), `Sampler` (`textureSettings`, with Unity 4's single `wrapMode` beside `wrapU`, `wrapV` and `wrapW`), `NormalMap` (`bumpmap`) and `Sprite` (the `sprite*` settings, with the pivot and border split into their components) follow.
- `Platforms` holds every `platformSettings` entry in file order with its build target, maximum size, format, compression, quality, crunch, override flag and resize algorithm. An absent or empty list is empty.
- A `.meta` with no `TextureImporter` or no `guid`, a group that is not a mapping, a setting that is not a scalar, and a `platformSettings` that is not a list of mappings is refused by name.

## Humanoid avatar description

`UnityHumanDescription.Read` (`read`) takes the tree of a model's `.meta` file, as `UnityFile.ReadMeta` returns it, and `ReadFile` (`read_file`) opens a path. It holds the `humanDescription` of the `ModelImporter` section: the `guid`, the description's `serializedVersion`, and the importer's `animationType`, `avatarSetup` and `copyAvatar` (`Importer`), which say whether the description is used. Nothing is interpreted: every number stays the text the file wrote.

- `Human` holds each mapped bone in file order: the model's `BoneName`, the humanoid slot it fills (`HumanName`), and its `Limit`, the `min`, `max` and `value` vectors with `length` and `modified`.
- `Skeleton` holds each transform of the model's T-pose in file order: `Name`, `ParentName` (null when the file does not name one, as Unity 5.0 wrote it), `Position`, `Rotation` (with `w`), `Scale` and `TransformModified`.
- `Settings` holds the twist, stretch and spacing values, `GlobalScale`, the root motion bone and the `hasTranslationDoF`, `hasExtraRoot` and `skeletonHasParents` flags, null where the Unity version lacks one. `RootMotionBoneRotation` is the vector some files carry, else null.
- A `.meta` with no `ModelImporter`, no `humanDescription` or no `guid`, a list that is not a list of mappings, a bone without its names or limit, a limit or transform missing a vector or one of its components, and a setting that is not a scalar is refused by name. An absent `human` or `skeleton` is empty.

## Meshes

`UnityMesh.Read` (`read`) takes the one Mesh document (class 43) of a file such as a `.asset`, `FromDocument` (`from_document`) takes a document of any file, and `ReadFile` (`read_file`) opens a path. The vertex data and the index buffer are decoded and everything else stays as the file wrote it.

- `Indices` is the whole `m_IndexBuffer`, 16-bit when `m_IndexFormat` is 0 and 32-bit when it is 1. Each submesh's `FirstByte` and `IndexCount` must stay inside it.
- `Layout` is the 14 channel slots in Unity's order: position, normal, tangent, color, `uv0` to `uv7`, blend weight and blend indices, each with its stream, offset, format and dimension as written. A slot with dimension 0 is unused. `Channels` holds each used slot decoded to numbers, vertex by vertex, in Unity's 12 formats numbered 0 to 11: float32, float16 and the normalized formats as float32 values (unorm8 as the byte over 255, snorm8 as the signed byte over 127, unorm16 over 65535, snorm16 over 32767, so the most negative code reads a little below -1), and uint8, sint8, uint16, sint16, uint32 and sint32 as integers. Unity itself wrote one mesh per format and its own read-back is the expected value in `fixtures/unity/unity_made`.
- A stream's stride is its largest channel offset plus that channel's size, the streams follow each other in order with each starting on a 16-byte boundary, and the streams must fill `_typelessdata` exactly and `_typelessdata` must be `m_DataSize` bytes. The corpus holds 24 such meshes, each laid out this way, and in each the positions sit inside the bounds and the normals are unit length.
- `Bounds`, `SubMeshes`, `ShapeVertices` (the blend shape deltas and the vertex each moves), `Shapes`, `ShapeChannels` (names and frames), `FullWeights`, `BindPoses` (16 numbers each, row by row), `BonesBounds` and the bone name hashes are values kept as written.
- `Compression` is `m_MeshCompression` as written, 0 to 3. A compressed mesh holds its vertices in `m_CompressedMesh` as packed bit vectors, and its `m_VertexData` and `m_IndexBuffer` are not read. A vector's items are `m_BitSize` bits each, least significant bit first, and a ranged item reads as `m_Start + item / (2^bits - 1) * m_Range`, worked in double and stored as float32. Positions are triples, `uv0` pairs (`m_UVInfo` 5), colors four items each rounded to the nearest byte and divided by 255. A normal or tangent stores two axes and the third is `sqrt((1 - x * x) - y * y)` in float32 steps, negative when its sign item is 0, and a tangent's w is -1 when its second sign item is 0. Indices are `m_Triangles` as stored. Unity wrote one mesh at each of the three levels and a fresh editor session's own decode of each is the expected value in `fixtures/unity/unity_made/compressed.json`; the two compressed meshes in the corpus read the same in all three languages and decode to unit normals inside their bounds.
- Refused by name: a file with no Mesh document or several, a stripped one, `m_MeshCompression` outside 0 to 3, a compressed mesh with skin weights, bone indices or the byte-packed `m_Colors` or a `m_UVInfo` other than 5 or 0, vertex data held in an external stream, an index format other than 0 or 1, a vertex format outside 0 to 11, a dimension outside 1 to 4, a channel list that is not 14 slots, vertex data that is not hexadecimal or does not match `m_DataSize` or the streams, and any list or vector of the wrong shape.
- Numbers in a Mesh document are plain ASCII: a whole number in its member's range, or a decimal with an optional exponent, `Infinity` or `NaN`. A finite value past the float range, a negative vertex count, stream or offset, a submesh that reaches past its index buffer and a vertex colour that is not finite are refused with the member's path.

## Converting a mesh

`UnityToMesh.Convert` (`unity_mesh_to_mesh` in Python and Rust) turns a `UnityMesh` into the library `Mesh`, which `MeshXFormat` writes as a `.meshx`. Every number is kept: positions, normals, tangents, colors and the UV sets are copied as float32 with the same dimensions, a UV set that a mesh skips stays an empty slot, and the blend shapes keep every delta as a sparse shape of consecutive runs.

- Coordinates, triangle winding and UV orientation are copied as stored. Unity and Resonite are both left-handed with Y up, and this was checked by rendering the same asymmetric mesh in a Unity 2022.3.22f1 editor and in the engine from a `.meshx`: the front faces show from the side Unity shows them, the back shows nothing, the L is not mirrored, a texture's four quadrants land on the same bars, and the two silhouettes overlap by 0.9975.
- A blend shape frame's weight is Unity's `fullWeight` over 100, since Unity counts percent and the engine counts one for the whole shape. The Lean shape at weight 100 in Unity and at 1 in the engine drew the same silhouette (overlap 0.9945).
- Vertex colors are written with the `Linear` profile unless the caller asks for `sRGB` (`UnityMeshOptions.VertexColourProfile`). A grey vertex color of 0.5 renders as 188 of 255 in a Unity project whose colour space is Linear, which is the profile the corpus projects use, and the engine drew 188 from the `Linear` mesh and 128 from the `sRGB` one. The numbers are the same either way, only the tag differs.
- Submeshes of topology 0 (triangles) and 5 (points) convert, with `m_BaseVertex` added to every index, the numbers Unity wrote for a triangle mesh and a point mesh it saved. Topologies 1 (triangle strip), 2 (quads), 3 (lines) and 4 (line strip) are refused by name, and so are a mesh with only one of the blend weight and blend index channels, a bone index at or past the bind pose count, a blend shape whose vertex indices are not ascending or whose frames disagree on normals and tangents, and a UV set of dimension 1.
- A Unity mesh keeps only hashes of its bone names, so the bone names come from the caller, one per bind pose in order. A mesh with bind poses and no names, a different count, or names for a mesh with no bind poses is refused. The bind pose matrices are copied row by row as written, and no posed skinned render has been compared with Unity's yet.

### Bone names from paths

A bone's hash in `m_BoneNameHashes` is the CRC-32 of its transform path, joined with `/` and counted from the avatar's root object, stored little-endian (`Armature/Hips` is 3561920168). `UnityBonePaths` (`bone_paths`) matches a mesh's hashes against candidate paths and names each bone by the last element of the path that hashes to it. `SkeletonPaths` gives the candidates of a model's humanDescription skeleton, `ScenePaths` those of a prefab or scene, each from every ancestor down because the avatar root is not stored. A bone no candidate hashes to is refused by name with its index, so no name is invented, and two different candidates that share a hash are refused. Against the corpus, where the candidates were the skeletons and prefabs of each mesh's own project, 9 of the 22 skinned meshes resolved every bone and converted to identical `.meshx` bytes in all three languages, with 4 more meshes that carry no bones, and the other 13 were refused with the first unresolved bone named, since their bones belong to objects that no file of the project holds.

## Command line

```
resonite-assets unity package <file.unitypackage>
resonite-assets unity documents <file>
resonite-assets unity meta <file.meta>
resonite-assets unity material <file.mat>
resonite-assets unity documents-each <list file>
resonite-assets unity materials-each <list file>
resonite-assets unity texture-importer <file.meta>
resonite-assets unity texture-importers-each <list file>
resonite-assets unity human-description <file.meta>
resonite-assets unity human-descriptions-each <list file>
resonite-assets unity mesh <file.asset>
resonite-assets unity meshes-each <list file>
resonite-assets unity mesh-to-meshx <file.asset> <out.meshx> [--bone-names <file> | --bone-paths <file>] [--vertex-colours linear|srgb]
```

`package` prints the package `icon` (length, SHA-256, or null) and every entry with its GUID, path, extra pathname lines, `.meta` SHA-256, asset length and SHA-256, whether it has a preview, and its AppleDouble members (`apple_double`: member, length, SHA-256). `documents` prints a file's documents with their class id, fileID (as a string, since it is a 64-bit integer), stripped flag, type name and fields; `meta` prints a `.meta` file's tree. A scalar is a JSON string, a mapping an object in the file's key order, a sequence an array, and a mapping that repeats a key is `{"$entries": [[key, value], ...]}`, since a JSON object cannot hold a key twice. `material` prints a material's fields as above, with each reference as `file_id` (a string), `guid` and `type`. `texture-importer` prints the importer as above, with each group an object keyed by the snake case setting name. `human-description` prints the description as above in snake case, with each vector an object of `x`, `y`, `z` and, for a rotation, `w`. `mesh` prints the mesh as above in snake case, the decoded channels as arrays of numbers. `mesh-to-meshx` converts one mesh as above and prints its vertex, submesh, bone, blend shape and UV set counts. `--bone-names` is a file with one bone name per line in bind pose order, `--bone-paths` a file with one candidate transform path per line, and the two do not combine. `documents-each` reads a list of paths, one per line, and prints one JSON line per file holding its documents or tree, or why it was refused; it exits 0 when every file was attempted. A refused file exits 1 from the other commands.

## Not read yet

- A model's objects, so a model instance's overrides are not applied.
- What a document means: a material's variant chain is a field in the tree, not interpreted.
- Compressed meshes with skin weights, bone indices, byte-packed colors or more than one UV set, and vertex data in an external stream.
- Submesh topologies 1 to 4 (triangle strip, quads, lines, line strip) in a conversion.
- Binary SerializedFiles, and writing any of these formats.
