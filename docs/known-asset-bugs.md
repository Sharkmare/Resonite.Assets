# Known asset bugs

Every way a file is known to fail or change on its way into Resonite, who is responsible for it, and the upstream issue that tracks it. A loss that follows only from an import setting the user chose is not listed. This page is generated from `catalog/import_findings.json` by `catalog/check_catalog.py --write-doc`: edit the catalog, never this page. The import checks in all three languages report these findings by id, and a client whose mods fix one can pass its id as a fixed finding.

## Defects

A bug: the responsible party handles valid input wrongly, or writes invalid output.

### `negative-texcoord`

A material texture names texCoord below 0. glTF requires a set index of 0 or more, and the engine's Assimp refuses the whole file, so no model arrives and only the log says why.

- Effect: refused. Nothing is imported.
- Formats: gltf. Counted in texture references.
- Responsible: Blender glTF add-on. Writes texCoord -1 when a textured material sits on a mesh with no render-active UV map. The issue was closed as completed on 2026-12-12; files written by earlier add-on versions still carry the value.
- Upstream: [glTF-Blender-IO#2816](https://github.com/KhronosGroup/glTF-Blender-IO/issues/2816) (closed when checked on 2026-12-15)
- Engine source: `Assimp glTF2 reader: Member "texCoord" was not of type "uint"`; `FrooxEngine.ModelImporter.ImportModel: a null scene destroys the target slot`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Give the mesh a UV map and make it active for rendering before export, or remove the texture from the material.

### `skin-without-inverse-bind-matrices`

A skin has no inverseBindMatrices. glTF says each matrix is then the identity; the native Assimp Resonite ships dies with an access violation instead, inside the process that imports.

- Effect: crash. The importing process dies.
- Formats: gltf. Counted in skins.
- Responsible: Assimp. Crashed on a valid skin that leaves inverseBindMatrices out. The issue was closed as completed on 2025-04-29.
- Upstream: [assimp#3465](https://github.com/assimp/assimp/issues/3465) (closed when checked on 2026-12-15)
- Responsible: Resonite. Ships a native Assimp that still crashes on this file, and runs the import inside the client process.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `Assimp glTF2 reader (native, run in process by FrooxEngine.ModelImporter.ImportModel)`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Write inverseBindMatrices for every skin, identity matrices where the joint sits at the origin.

### `morph-target-weights-ignored`

A mesh sets a non-zero default morph target weight. Assimp reads it, and the imported renderer starts every blendshape weight at 0.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in blendshapes.
- Responsible: Resonite. SkinnedMeshRenderer.SetupBlendShapes adds every weight as 0 and the importer never copies the file's weights.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.SkinnedMeshRenderer.SetupBlendShapes`.
- Proof: Read in the decompiled engine.
- Fixed by the mod EX0EngineFix (setting `GltfBlendShapeWeights`): pass `morph-target-weights-ignored` as a fixed finding to stop reporting it.
- Workaround: Set the blendshape weights on the SkinnedMeshRenderer after import.

### `vertex-colours-linearised-twice`

glTF COLOR_0 is linear, and the importer reads it as sRGB and converts it to linear again, so colours arrive darker (0.5 becomes about 0.214).

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in vertices.
- Reported when: import vertex colours on.
- Responsible: Resonite. ModelImporter.ImportMesh builds an sRGB colorX from the linear value and takes LinearColor.
- Upstream: [Resonite-Issues#5175](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/5175) (open when checked on 2026-12-15)
- Engine source: `FrooxEngine.ModelImporter.ImportMesh: VertexColorChannels[0][m].ToEngine().LinearColor`; `FrooxEngine.AssimpExtensions.ToEngine(Color4D)`.
- Proof: Read in the decompiled engine.
- Fixed by the mod EX0EngineFix (setting `GltfVertexColourLinear`): pass `vertex-colours-linearised-twice` as a fixed finding to stop reporting it.
- Workaround: Store sRGB-encoded values in COLOR_0 before export, so the second conversion gives the intended colour.

### `accessor-without-buffer-view`

A mesh reads an accessor with neither bufferView nor sparse. glTF says every element is then zero, and the engine's Assimp refuses the whole file instead. Blender's exporter writes one for each shape key whose normals do not change, such as a key that slides vertices within a flat surface.

- Effect: refused. Nothing is imported.
- Formats: gltf. Counted in accessors.
- Responsible: Assimp. Refuses a valid accessor that holds no data, with GLTF2: data is null when extracting data from accessors.
- Upstream: No issue filed yet. [File one](https://github.com/assimp/assimp/issues/new) on the [Assimp tracker](https://github.com/assimp/assimp/issues).
- Engine source: `Assimp glTF2 reader: data is null when extracting data from accessors`; `FrooxEngine.ModelImporter.ImportModel: a null scene destroys the target slot`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Export with Shape Key Normals off in Blender's glTF exporter, or move the key's vertices off the surface by a little; a .blend imported through Resonite's own export cannot be told to do either.

### `blend-without-blender`

No Blender is where the engine looks (Tools\Blender in the client's folder, a Blender Foundation folder under Program Files, Steam's Blender), so the .blend goes to Assimp's own .blend reader. That reader refused every file Blender 4.4 and 5.1 wrote when measured, compressed or not, and the client says nothing about why.

- Effect: refused. Nothing is imported.
- Formats: blend. Counted in files.
- Responsible: Resonite. Falls back to Assimp's .blend reader without telling the user that Blender is missing.
- Upstream: [Resonite-Issues#2211](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/2211) (open when checked on 2026-12-15)
- Responsible: Assimp. Documents its .blend reader as deprecated. It fails on compressed files with BLENDER magic bytes are missing and on an uncompressed Blender 4.4 file with BlenderDNA: Expected TYPE field.
- Upstream: [assimp#5104](https://github.com/assimp/assimp/issues/5104) (closed when checked on 2026-12-15)
- Engine source: `Elements.Assets.ModelPreimporter.Preimport`; `Elements.Assets.BlenderInterface`; `FrooxEngine.ModelImporter.ImportModel`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Install Blender under C:\Program Files\Blender Foundation, or export the file to glb in Blender and import the glb.

### `blend-export-failed`

Blender was found but wrote no glb, for example because it could not open the file. The engine logs a warning and hands the .blend to Assimp's .blend reader, which refuses it.

- Effect: refused. Nothing is imported.
- Formats: blend. Counted in files.
- Responsible: Resonite. Ignores Blender's exit code and output, and falls back to Assimp instead of reporting the failed export.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `Elements.Assets.BlenderInterface.ExportToGLTF`; `FrooxEngine.ModelImporter.ImportModel: Preimport returned a file path, but the file doesn't exist`.
- Proof: Read in the decompiled engine.
- Workaround: Open the file in Blender and fix what stops it loading, or export it to glb there and import the glb.

## Exporter output

Valid output of an exporter that imports in a way its author rarely wants.

### `neutral-bone-vertices`

Vertices are weighted to a joint named neutral_bone, which Blender's exporter adds at the armature root for vertices with no usable weight. In Resonite they stay where the model was imported while the body moves.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in vertices.
- Responsible: Blender glTF add-on. Binds unweighted vertices to an added neutral_bone joint.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Weight every vertex to a real bone before export.

## Import rules

The engine does this on purpose, or because of an import setting.

### `bone-influences-over-4`

A vertex has more than four non-zero joint influences. The four strongest are kept and rescaled to sum to one; a joint whose every weight was trimmed is removed from the skin.

- Effect: loses. The import succeeds and drops data.
- Formats: gltf. Counted in vertices.
- Responsible: Resonite. BoneBinding holds four influences; the importer asks Assimp for LimitBoneWeights.
- Engine source: `Elements.Assets.BoneBinding.AddBone`; `FrooxEngine.ModelImporter.ImportModel: PostProcessSteps.LimitBoneWeights`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Limit every vertex to four influences in the source, choosing which to keep.

### `empty-blendshape-stripped`

No position, normal or tangent delta of a morph target reaches 0.001 mesh units in any component, so the import removes it and the indices of later shapes shift.

- Effect: loses. The import succeeds and drops data.
- Formats: gltf. Counted in blendshapes.
- Responsible: Resonite. ModelImporter.ImportMesh calls MeshX.StripEmptyBlendshapes on every import.
- Engine source: `Elements.Assets.MeshX.StripEmptyBlendshapes`; `Elements.Assets.MeshX.IsValidBlendshapeValue`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Delete the shape, or make it move a vertex at least 0.001 mesh units.

### `duplicate-blendshape-name`

A mesh has two morph targets of the same name. The import appends an underscore to the later one until the name is free.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in blendshapes.
- Responsible: Resonite. ModelImporter.ImportMesh renames a duplicate blendshape.
- Engine source: `FrooxEngine.ModelImporter.ImportMesh: Duplicate blendshape name`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Give every shape key of a mesh its own name.
