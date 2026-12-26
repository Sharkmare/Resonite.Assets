# Known asset bugs

Every way a file is known to fail or change on its way into Resonite, who is responsible for it, and the upstream issue that tracks it. A loss that follows only from an import setting the user chose is not listed. This page is generated from `catalog/import_findings.json` by `catalog/check_catalog.py --write-doc`: edit the catalog, never this page. The import checks in all three languages report these findings by id, and a client whose mods fix one can pass its id as a fixed finding. The last two sections are what the check also reports about the file itself, and what it reports when the caller says what the file must hold. Each finding also says what happens on the package route: a `.resonitepackage` or record whose mesh is a MeshX and whose materials are components, which the engine loads without Assimp or the model importer.

## Defects

A bug: the responsible party handles valid input wrongly, or writes invalid output.

### `negative-texcoord`

A material texture names texCoord below 0, in a place the engine's Assimp reads. glTF requires a set index of 0 or more, and Assimp refuses the whole file, so no model arrives and only the log says why. Assimp reads the texture infos of a material that a node of the default scene, a skin joint or an animated node draws, extension textures only when extensionsUsed names the extension, and never the texCoord of KHR_texture_transform.

- Effect: refused. Nothing is imported.
- Formats: gltf. Counted in texture references.
- Responsible: Blender glTF add-on. Writes texCoord -1 when a textured material sits on a mesh with no render-active UV map. The issue was closed as completed on 2026-12-12; files written by earlier add-on versions still carry the value.
- Upstream: [glTF-Blender-IO#2816](https://github.com/KhronosGroup/glTF-Blender-IO/issues/2816) (closed when checked on 2026-12-15)
- Engine source: `Assimp glTF2 reader: Member "texCoord" was not of type "uint"`; `FrooxEngine.ModelImporter.ImportModel: a null scene destroys the target slot`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Give the mesh a UV map and make it active for rendering before export, or remove the texture from the material.
- As a package (avoids): The mesh converts and loads; the material's texture set is a field the package sets, so no reader refuses the file. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `AMeshWhoseMaterialNamesANegativeTexCoordLoads` (`Elements.Assets.MeshX(string): the asset load runs no importer`).

### `texcoord-not-uint`

A material texture writes texCoord as something other than a whole number from 0 to 4294967295 written without a fraction or an exponent: 0.0, 1.5, 1e0, "0", true, null, 4294967296, an array or an object. The engine's Assimp refuses the whole file, so no model arrives and only the log says why, naming the first such material. -0 loads. It reads texCoord in the same places as for negative-texcoord, where -1.0 counts.

- Effect: refused. Nothing is imported.
- Formats: gltf. Counted in texture references.
- Responsible: Assimp. Reads texCoord only as an unsigned integer and fails the import for any other JSON value. glTF types the member as an integer, so a string, a boolean, null or a fraction is invalid, while 0.0 is the same number as 0.
- Upstream: No issue filed yet. [File one](https://github.com/assimp/assimp/issues/new) on the [Assimp tracker](https://github.com/assimp/assimp/issues).
- Engine source: `Assimp glTF2 reader: Member "texCoord" was not of type "uint"`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Write texCoord as a plain whole number (0, not 0.0, 1e0 or "0"), or delete the member, which means set 0. Fix the tool or script that wrote it, then export again.
- As a package (avoids): The mesh converts and loads; the converter does not read the member, and the material's texture set is a field the package sets. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `AMeshWhoseMaterialNamesANonIntegerTexCoordLoads` (`Elements.Assets.MeshX(string): the asset load runs no importer`).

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
- As a package (avoids): The converter gives every joint the identity bind pose glTF prescribes, and the engine loads it. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `ASkinWithoutInverseBindMatricesLoadsWithIdentityBindPoses` (`Elements.Assets.MeshX(string): the asset load runs no importer`; `Elements.Assets.Bone.BindPose`).

### `fbx-in-between-shapes-split`

A blendshape channel holds in-between shapes. The import makes every shape a blendshape of its own named "channel.shape", each a single frame at weight 1, so the channel's weight no longer passes through its in-betweens.

- Effect: loses. The import succeeds and drops data.
- Formats: fbx. Counted in blendshapes.
- Responsible: Resonite. ModelImporter.ImportMesh makes each Assimp anim mesh a blendshape with one frame at weight 1 and does not read the anim mesh's weight.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImporter.ImportMesh: AddDenseBlendShape(name).AddFrame(1f)`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Drive the split shapes from one weight after import, or make each in-between a shape key of its own in the source.
- As a package (avoids): The converter keeps a channel as one blendshape whose in-between shapes are frames at their full weights, and the engine hands every frame with its weight to the renderer. The PerShapeAsImported blendshape layout gives the import's names and split instead. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `In_between_frames_reach_the_renderer_with_their_weights` (`Elements.Assets.MeshBufferGenerator.EnsureValidBlendshapeLayout: a BlendshapeBufferDescriptor per frame with frame.Weight`).

### `fbx-shape-without-normals-dropped`

A blendshape's Shape geometry has no Normals array. The import drops the shape; with a Normals array, even of zeros, it arrives.

- Effect: loses. The import succeeds and drops data.
- Formats: fbx. Counted in blendshapes.
- Responsible: Assimp. The engine's Assimp makes no anim mesh of a Shape geometry that lacks Normals.
- Upstream: No issue filed yet. [File one](https://github.com/assimp/assimp/issues/new) on the [Assimp tracker](https://github.com/assimp/assimp/issues).
- Engine source: `FrooxEngine.ModelImporter.ImportModel: AssimpContext.ImportFile`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Write a Normals array, even of zeros, for every shape.
- As a package (avoids): The converter keeps the shape with position deltas only, and the engine's MeshX loads it as a blendshape without normals. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `A_shape_without_normals_reaches_the_engine_mesh` (`Elements.Assets.BlendShape.HasNormals`).

### `fbx-unnamed-blendshape`

A blendshape channel or shape with an empty name arrives named after its FBX class, so the blendshape is called "SubDeformer::.Geometry::" or one half of that, and "AnimMesh" stands for a name the file does not write at all.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: fbx. Counted in blendshapes.
- Responsible: Assimp. Strips the class prefix from a name only when something follows it.
- Upstream: No issue filed yet. [File one](https://github.com/assimp/assimp/issues/new) on the [Assimp tracker](https://github.com/assimp/assimp/issues).
- Engine source: `Assimp FBX converter: the channel and shape names become the mesh animation name`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Name the blendshape channel and its shape before exporting.
- As a package (avoids): The converter writes the channel's own name, so no class prefix reaches the mesh. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `The_converted_mesh_of_an_unnamed_channel_has_no_class_prefix` (`Elements.Assets.MeshX(string): the asset load runs no importer`).

### `fbx-texture-ignored`

A texture connected to a material property that fills no map never reaches the material: specular (the import builds metallic materials), ShininessExponent (where Blender puts roughness), TransparencyFactor and TransparentColor (where alpha goes), reflection colour, displacement, and names Assimp does not read such as Shininess or BumpFactor.

- Effect: loses. The import succeeds and drops data.
- Formats: fbx. Counted in texture connections.
- Responsible: Resonite. The PBS material mapper places only base colour, normal, height, emissive, occlusion, roughness and metallic textures.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Responsible: Assimp. Reads a fixed list of property names.
- Upstream: No issue filed yet. [File one](https://github.com/assimp/assimp/issues/new) on the [Assimp tracker](https://github.com/assimp/assimp/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate: switch (current.assimp.TextureType)`.
- Proof: Read in the decompiled engine.
- Workaround: Assign the texture to the material by hand after the import.
- As a package (no): The converter writes the mesh only and builds no material from an FBX file. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.

### `fbx-metallic-texture-ignored`

A metallic texture, which Blender connects to ReflectionFactor, never reaches the material: the engine combines it with a roughness texture but never loads the metallic image, because it tests a variable it has just set to null.

- Effect: loses. The import succeeds and drops data.
- Formats: fbx. Counted in texture connections.
- Responsible: Resonite. The PBS material mapper skips the metallic image.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate: the StartTask that combines the roughness and metallic textures, if (metallicTex != null)`.
- Proof: Read in the decompiled engine.
- Workaround: Put the metallic value in the red channel of a Metallic Map by hand.
- As a package (no): The converter writes the mesh only and builds no material from an FBX file. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.

### `fbx-opacity-ignored`

A material with an Opacity below 1, which is where Blender writes a material's alpha, comes in opaque: the material mapper never reads the opacity.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: fbx. Counted in materials.
- Responsible: Resonite. The PBS material mapper reads only the diffuse and emissive colours of a material.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`.
- Proof: Read in the decompiled engine.
- Workaround: Set Blend Mode and the albedo alpha on the material by hand.
- As a package (no): The converter writes the mesh only and builds no material from an FBX file. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.

### `fbx-animation-time-scaled`

An animation stack holds keys on a transform curve (Lcl Translation, Lcl Rotation or Lcl Scaling); a stack with only blendshape keys is not counted, and a live client imports no clip from it. The import reads Assimp's animation times as milliseconds, though Assimp gives seconds for FBX, so every clip plays 1000 times too fast. Measured on engine 2.57.5: a stack 2.0 seconds long arrives as a clip of 0.002 seconds, a key at 1.5 seconds lands at 0.0015 and a key at 1.0 at 0.001, and the track values are unchanged.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: fbx. Counted in animation stacks.
- Responsible: Resonite. ModelImporter scales the tick times of an FBX animation by 0.001 as if they were milliseconds.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImporter.GetDuration: FBX files scale tick times by 0.001`.
- Proof: Imported in a running Resonite client.
- Workaround: Scale the clip's keys by 1000 after import, or import the animation as a package.
- As a package (avoids): The converter keeps the file's seconds, and the engine's AnimX load runs no importer. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `The_converted_animation_keeps_the_seconds_the_import_reads_as_milliseconds` (`Elements.Assets.AnimX(Stream): the asset load runs no importer`).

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
- As a package (avoids): A Resonite.Objects package sets the renderer's blendshape weights from the mesh's weights. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `Morph_target_weights_reach_the_renderer` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.SkinnedMeshRenderer.BlendShapeWeights`).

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
- As a package (avoids): The converter stores glTF colours under the MeshX Linear profile, so the renderer is given the file's values; the vertex colour profile option set to sRGB gives the import's colours instead. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `VertexColoursReachTheRendererAsTheFileHoldsThem` (`Elements.Assets.MeshX.Profile`; `Elements.Assets.MeshBufferGenerator.FillColors: ConvertProfile(mesh.Profile, Linear)`; `FrooxEngine.Mesh: uploads with target profile Linear`).

### `accessor-without-buffer-view`

A mesh reads an accessor with neither bufferView nor sparse. glTF says every element is then zero, and the engine's Assimp refuses the whole file instead. Blender's exporter writes one where a shape key changes nothing in a primitive (one mesh with one material) of 20 exported vertices or fewer: the key moves only a loose vertex, which is not exported, such as a duplicate that was never merged; it does nothing in a small material of the mesh; or it slides vertices within a flat surface, which leaves only the normals without data. Each is named by mesh, material, shape key and attribute.

- Effect: refused. Nothing is imported.
- Formats: gltf. Counted in accessors.
- Responsible: Assimp. Refuses a valid accessor that holds no data, with GLTF2: data is null when extracting data from accessors.
- Upstream: No issue filed yet. [File one](https://github.com/assimp/assimp/issues/new) on the [Assimp tracker](https://github.com/assimp/assimp/issues).
- Responsible: Blender glTF add-on. Leaves a shape key's data out when it is all zero and at most 20 vertices long, although Omitting Sparse Accessor if Data is Empty is off by default. No issue was found in its tracker on 2026-12-25.
- Upstream: No issue filed yet. [File one](https://github.com/KhronosGroup/glTF-Blender-IO/issues/new/choose) on the [Blender glTF add-on tracker](https://github.com/KhronosGroup/glTF-Blender-IO/issues).
- Engine source: `Assimp glTF2 reader: data is null when extracting data from accessors`; `FrooxEngine.ModelImporter.ImportModel: a null scene destroys the target slot`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: In Blender's glTF export settings turn off "Use Sparse Accessor if Better", found under Data > Shape Keys > Optimize Shape Keys. Or change the mesh: merge it by distance when the key moves an unmerged duplicate and check that the key still moves something, or remove a key that does nothing. Turning off Shape Key Normals helps only when the positions are not named. A .blend imported through Resonite's own export cannot be told to change export settings, so change the mesh.
- As a package (avoids): The converter reads the accessor as zeros, as glTF says, and the engine loads the shape. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `AMorphTargetWithoutABufferViewLoads` (`Elements.Assets.MeshX(string): the asset load runs no importer`).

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
- As a package (no): Reading a .blend needs Blender on any route. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.

### `blend-export-failed`

Blender was found but wrote no glb, for example because it could not open the file. The engine logs a warning and hands the .blend to Assimp's .blend reader, which refuses it.

- Effect: refused. Nothing is imported.
- Formats: blend. Counted in files.
- Responsible: Resonite. Ignores Blender's exit code and output, and falls back to Assimp instead of reporting the failed export.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `Elements.Assets.BlenderInterface.ExportToGLTF`; `FrooxEngine.ModelImporter.ImportModel: Preimport returned a file path, but the file doesn't exist`.
- Proof: Read in the decompiled engine.
- Workaround: Open the file in Blender and fix what stops it loading, or export it to glb there and import the glb.
- As a package (no): Reading a .blend needs Blender to load it on any route. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.

### `metallic-roughness-factors-ignored`

A material's metallicFactor and roughnessFactor (1 and 1 when left out) are never read: every material comes in at PBS_Metallic's defaults, metallic 0 and smoothness 0.25. Reported when the file's values are not those, for materials that are not unlit.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper never reads $mat.metallicFactor or $mat.roughnessFactor, which Assimp hands it.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`; `FrooxEngine.PBS_Metallic.OnAwake: Smoothness 0.25, Metallic 0`.
- Proof: Read in the decompiled engine.
- Workaround: Set Metallic and Smoothness on each imported material by hand.
- As a package (avoids): A Resonite.Objects package sets Metallic and Smoothness from the material's factors. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `Metallic_and_roughness_factors_reach_the_material` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.PBS_Metallic.Metallic`; `FrooxEngine.PBS_Metallic.Smoothness`).

### `metallic-roughness-texture-misread`

A metallicRoughnessTexture reaches the engine as both a Metalness and a Roughness slot. The engine builds the metallic map from them, but never loads the metallic image (it tests a variable it has just set to null) and reads roughness from the red channel, where glTF keeps occlusion; glTF's roughness is green and metallic blue. The material comes in with metallic 0 and smoothness from the wrong channel.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper combines Roughness and Metalness slots with the red channel and skips the metallic image.
- Upstream: [Resonite-Issues#453](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/453) (open when checked on 2026-12-15); [Resonite-Issues#803](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/803) (open when checked on 2026-12-15)
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate: the StartTask that combines the roughness and metallic textures, if (metallicTex != null)`.
- Proof: Read in the decompiled engine.
- Workaround: Swizzle the texture by hand to Resonite's layout (metallic in red, smoothness in alpha) and assign it as the Metallic Map.
- As a package (avoids): MetallicMap.FromGltfMetallicRoughness repacks the texture to the layout the engine's PBS mapper builds, metallic (blue times metallicFactor) in RGB and smoothness (1 - green times roughnessFactor) in alpha, for the package's PBS_Metallic.MetallicMap; its import-matching option gives what the import builds instead. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `TheMapHasTheLayoutTheEngineBuildsFromSeparateImages` (`FrooxEngine.ModelImportSettings.PBS: the delegate given to Bitmap2D.ForEachPixelUV`; `FrooxEngine.PBS_Metallic.MetallicMap`).

### `occlusion-texture-ignored`

An occlusionTexture reaches the engine as a Lightmap slot, the type Assimp's glTF reader gives it, and the material mapper has no case for Lightmap, so the material gets no occlusion map.

- Effect: loses. The import succeeds and drops data.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper maps Ambient and AmbientOcclusion slots to the occlusion map, not Lightmap.
- Upstream: [Resonite-Issues#803](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/803) (open when checked on 2026-12-15)
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate: the TextureType switch`; `Assimp glTF2 reader: occlusionTexture as aiTextureType_LIGHTMAP`.
- Proof: Read in the decompiled engine.
- Workaround: Assign the occlusion texture to the material's Occlusion Map by hand.
- As a package (avoids): A Resonite.Objects package sets the occlusion map to the material's occlusion texture. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `An_occlusion_texture_reaches_the_material` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.PBS_Material.OcclusionMap`).

### `alpha-mode-ignored`

A material with alphaMode BLEND or MASK comes in opaque: the engine never reads alphaMode or alphaCutoff. With Texture Alpha on, as in the import dialog's default, a base colour texture that has transparent pixels turns the material to Cutout at 0.5 instead, whatever the file says.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper never reads $mat.gltf.alphaMode or $mat.gltf.alphaCutoff.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`; `FrooxEngine.ModelImportSettings.OnTextureTransparent`.
- Proof: Read in the decompiled engine.
- Workaround: Set Blend Mode and Alpha Cutoff on each imported material by hand.
- As a package (avoids): A Resonite.Objects package sets each material's blend mode, and the cutoff of a masked one. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `Alpha_modes_reach_the_materials` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.PBS_Material.BlendMode`; `FrooxEngine.PBS_Material.AlphaCutoff`).

### `double-sided-ignored`

A material with doubleSided true comes in one-sided: the engine never reads the flag per material.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper never reads $mat.twosided.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`.
- Proof: Read in the decompiled engine.
- Workaround: Import with the PBS DualSided material when every material is double-sided, or set Sidedness on each material by hand.
- As a package (avoids): A Resonite.Objects package gives a double-sided material a dual-sided material with culling off. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `A_double_sided_material_is_dual_sided` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.PBS_DualSidedMetallic`).

### `unlit-ignored`

A material with KHR_materials_unlit comes in as a lit PBS material: the engine never reads the extension per material.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper never reads $mat.gltf.unlit.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`.
- Proof: Read in the decompiled engine.
- Workaround: Import with the Unlit material when every material is unlit, or replace the material by hand.
- As a package (avoids): A Resonite.Objects package gives an unlit material an unlit material. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `An_unlit_material_is_unlit` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.UnlitMaterial`).

### `normal-scale-ignored`

A normalTexture scale other than 1 is never read: the material's Normal Scale stays 1.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper never reads $tex.scale, though PBS materials have Normal Scale.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`.
- Proof: Read in the decompiled engine.
- Workaround: Set Normal Scale on each imported material by hand.
- As a package (avoids): A Resonite.Objects package sets the normal scale from the normal texture's scale. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `The_normal_scale_reaches_the_material` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.PBS_Material.NormalScale`).

### `texture-transform-ignored`

A texture with KHR_texture_transform is placed without its offset, scale and rotation: the engine never reads the transform, though PBS materials have Texture Scale and Texture Offset.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper never reads $tex.uvtrafo.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`.
- Proof: Read in the decompiled engine.
- Workaround: Set Texture Scale and Texture Offset on the material by hand; a rotation has no material field.
- As a package (partly): A Resonite.Objects package sets the material's texture scale and offset; a rotation has no field and is refused. The package can hold part of it; the rest has no field in Resonite. Proof: engine test `A_texture_transform_reaches_the_material` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.PBS_Material.TextureScale`; `FrooxEngine.PBS_Material.TextureOffset`).

### `texture-uv-set-ignored`

A texture that reads a texCoord other than 0 is sampled with the first UV set: the engine never reads the texture's UV set.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. ModelImporter.ImportMaterial and the PBS material mapper never read TextureSlot.UVIndex.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImporter.ImportMaterial`; `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate`.
- Proof: Read in the decompiled engine.
- Workaround: Move the UVs the texture uses into the first UV set before export.
- As a package (avoids): A Resonite.Objects package uses the multi-UV material and picks the UV set per map. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `A_second_uv_set_is_sampled` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.PBS_MultiUV_Material.AlbedoUV`).

### `emissive-strength-ignored`

A KHR_materials_emissive_strength other than 1 is never read: the emissive colour comes in at the factor alone, without the strength that takes it above 1.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper never reads $mat.emissiveIntensity.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`.
- Proof: Read in the decompiled engine.
- Workaround: Multiply the material's Emissive Color by the strength by hand.
- As a package (avoids): A Resonite.Objects package stores the emissive colour times its strength, which the HDR colour holds. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `The_emissive_strength_reaches_the_material` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.PBS_Material.EmissiveColor`).

### `material-extension-ignored`

A material extension other than unlit and emissive strength (clearcoat, transmission, sheen, specular, IOR, volume, specular-glossiness and the rest) is never read.

- Effect: loses. The import succeeds and drops data.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. The PBS material mapper reads no material extension.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImportSettings.PBS: the MaterialMapper delegate reads only HasColorDiffuse, ColorDiffuse, HasColorEmissive and ColorEmissive of the Assimp material`.
- Proof: Read in the decompiled engine.
- Workaround: Rebuild what the extension does by hand, or bake it into the base textures before export.
- As a package (partly): Some extensions map to material fields (emissive strength, texture transform); most have no field. The package can hold part of it; the rest has no field in Resonite. Proof: read in the decompiled engine.

### `sampler-wrap-mode-lost`

A texture whose sampler clamps or mirrors repeats instead: the Assimp Resonite ships writes no wrap mode for a texture that has a sampler, so the engine reads the default, Wrap. Current Assimp writes the sampler's wrap modes.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Assimp. The glTF2 reader in the shipped build drops wrapS and wrapT; current Assimp writes them.
- Upstream: No issue filed yet. [File one](https://github.com/assimp/assimp/issues/new) on the [Assimp tracker](https://github.com/assimp/assimp/issues).
- Responsible: Resonite. Ships the native Assimp that came with AssimpNet 5.0.0-beta1.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImporter.ImportMaterial: TextureSlot.WrapModeU and WrapModeV`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Set the wrap modes on each imported texture by hand.
- As a package (avoids): A Resonite.Objects package sets the texture's wrap modes from the sampler. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `The_sampler_wrap_modes_reach_the_texture` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.StaticTexture2D.WrapModeU`; `FrooxEngine.StaticTexture2D.WrapModeV`).

### `sampler-filter-ignored`

A texture whose sampler asks for nearest filtering is filtered smoothly: the engine reads only the import setting Force Point Filtering, never the file's sampler.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in materials.
- Responsible: Resonite. ModelImporter.ImportMaterial takes the filter from ModelImportSettings.ForcePointFiltering alone.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImporter.ImportMaterial: new TextureId(..., data.settings.ForcePointFiltering)`.
- Proof: Read in the decompiled engine.
- Workaround: Import with Force Point Filtering when every texture is pixel art, or set Filter Mode on each texture by hand.
- As a package (avoids): A Resonite.Objects package sets the texture's filter mode and mip maps from the sampler. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `The_sampler_filter_reaches_the_texture` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects) (`FrooxEngine.StaticTextureProvider.FilterMode`).

### `negative-scale-node`

A node in the imported scene has a transform that mirrors: a negative scale, or a matrix whose 3x3 part has a negative determinant. Assimp and the engine's preprocess keep the mirror, then ModelImporter.ImportNode splits the matrix with float4x4.Decompose, which takes each scale as a column length and rebuilds X from Y and Z, so the slot arrives with its X axis flipped back and everything under it mirrored the wrong way. Two mirrors that make a rotation, such as scale (-1, -1, 1), are not counted.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf, fbx. Counted in nodes.
- Responsible: Resonite. Splits a node's matrix with float4x4.Decompose, which cannot return a negative scale, although Slot.LocalScale holds one.
- Upstream: No issue filed yet. [File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose) on the [Resonite tracker](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues).
- Engine source: `FrooxEngine.ModelImporter.ImportNode: node.Transform.ToEngine().Decompose(out position, out rotation, out scale)`; `Elements.Core.float4x4.Decompose: scale from column lengths, X axis from the cross product of Y and Z`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Apply the scale in the source before exporting, so the reflection is in the vertices, or write the file with this library, whose GLB writer gives every joint a frame that does not mirror.
- As a package (format-can): Slot.LocalScale is a float3 that holds a negative scale, but nothing writes the node hierarchy into a package yet. The package can hold the right value, but nothing in this library or Resonite.Objects writes it yet. Proof: read in the decompiled engine (`FrooxEngine.Slot.LocalScale: Sync<float3>`).

## Exporter output

Valid output of an exporter that imports in a way its author rarely wants.

### `neutral-bone-vertices`

Vertices of a skinned mesh are weighted to a joint named neutral_bone, which Blender's exporter adds at the armature root for vertices with no usable weight. In Resonite they stay where the model was imported while the body moves. A mesh whose node has no skin is not counted, whatever its JOINTS_0 names: the import makes it rigid.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in vertices.
- Responsible: Blender glTF add-on. Binds unweighted vertices to an added neutral_bone joint.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Weight every vertex to a real bone before export.
- As a package (no): The weights are in the source; a package carries them as they are. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.

## Import rules

The engine does this on purpose, or because of an import setting.

### `no-scene`

The file has no scene for the engine to import: no scenes array or an empty one, a scene index past the last scene, or a scene member that is not a whole number written without a fraction or an exponent. The engine's Assimp refuses the whole file, so no model arrives and only the log says why.

- Effect: refused. Nothing is imported.
- Formats: gltf. Counted in files.
- Responsible: Assimp. Imports the one scene the file names, scene 0 when it names none, and refuses a file without it. glTF allows a file with no scenes.
- Engine source: `Assimp glTF2 importer: GLTF: No scene`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Add a scene that lists the root nodes and point scene at it, or export the model from a tool that writes one.
- As a package (avoids): The converter reads the mesh list, so a file without a scene converts and loads. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `AMeshOfAFileWithoutASceneLoads` (`Elements.Assets.MeshX(string): the asset load runs no importer`).

### `bone-influences-over-4`

A vertex has more than four non-zero joint influences. The four strongest are kept and rescaled to sum to one; a joint whose every weight was trimmed is removed from the skin.

- Effect: loses. The import succeeds and drops data.
- Formats: gltf, fbx. Counted in vertices.
- Responsible: Resonite. BoneBinding holds four influences; the importer asks Assimp for LimitBoneWeights.
- Engine source: `Elements.Assets.BoneBinding.AddBone`; `FrooxEngine.ModelImporter.ImportModel: PostProcessSteps.LimitBoneWeights`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Limit every vertex to four influences in the source, choosing which to keep.
- As a package (no): A MeshX vertex holds four bone influences, so the converter trims or refuses as its options say. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine (`Elements.Assets.BoneBinding: boneIndex0..3, weight0..3`).

### `empty-blendshape-stripped`

No position, normal or tangent delta of a morph target reaches 0.001 mesh units in any component, so the import removes it and the indices of later shapes shift.

- Effect: loses. The import succeeds and drops data.
- Formats: gltf, fbx. Counted in blendshapes.
- Responsible: Resonite. ModelImporter.ImportMesh calls MeshX.StripEmptyBlendshapes on every import.
- Engine source: `Elements.Assets.MeshX.StripEmptyBlendshapes`; `Elements.Assets.MeshX.IsValidBlendshapeValue`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Delete the shape, or make it move a vertex at least 0.001 mesh units.
- As a package (avoids): The engine strips no blendshape when it loads a mesh asset, so faint shapes and empty divider keys arrive. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `AFaintBlendshapeSurvivesTheMeshLoad` (`Elements.Assets.MeshX(string): the asset load runs no importer`; `Elements.Assets.MeshX.StripEmptyBlendshapes: called only by ModelImporter, MeshRenderer.PostprocessSplitMesh and the StaticMesh and SkinnedMeshRenderer inspector buttons`).

### `duplicate-blendshape-name`

A mesh has two morph targets of the same name. The import appends an underscore to the later one until the name is free.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf, fbx. Counted in blendshapes.
- Responsible: Resonite. ModelImporter.ImportMesh renames a duplicate blendshape.
- Engine source: `FrooxEngine.ModelImporter.ImportMesh: Duplicate blendshape name`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Give every shape key of a mesh its own name.
- As a package (no): The engine's MeshX refuses two shapes of one name, so the converter renames the later one as the import does. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: engine test `DuplicateBlendshapeNamesArriveRenamedAsTheImportRenamesThem` (`Elements.Assets.MeshX: BlendShape with given key already exists`).

### `fbx-blendshape-renamed`

A blendshape channel holds one shape. The import names the blendshape "channel.shape", so a channel Blender wrote as Smile arrives as Smile.Smile and a driver that names the channel finds nothing. A channel with in-between shapes is counted by fbx-in-between-shapes-split instead.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: fbx. Counted in blendshapes.
- Responsible: Assimp. The engine's Assimp names each anim mesh of an FBX file after its channel and its Shape geometry, joined by a dot.
- Engine source: `FrooxEngine.ModelImporter.ImportMesh: AddDenseBlendShape(baseAnimMesh.Name)`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Name blendshapes "channel.shape" in the drivers that read the imported mesh, or rename them after import.
- As a package (avoids): The converter's PerChannel blendshape layout names each blendshape after its channel, and the engine's MeshX loads the name as written. A package built today gives the right result when the engine loads it, with no Assimp and no model import; its proof names the engine test that shows it. Proof: engine test `The_converted_mesh_keeps_the_channel_names_the_import_renames` (`Elements.Assets.MeshX(string): the asset load runs no importer`).

## File problems

The file lacks something it refers to or the import needs, so no importer could bring it in.

### `texture-without-image`

A material's base colour, metallic-roughness, normal, occlusion or emissive texture refers to a texture with no source image, so the material imports without that map. glTF allows a texture without a source only when an extension supplies the image, and the engine reads no such extension.

- Effect: absent. The data is not in the file, so nothing of it arrives.
- Formats: gltf. Counted in texture references.
- Engine source: `FrooxEngine.ModelImporter.ImportMaterial: a material texture slot comes only from an Assimp TextureSlot with a file path`.
- Proof: Imported through the Assimp Resonite ships, with the importer's flags.
- Workaround: Give the texture its image before exporting, or remove the texture reference.
- As a package (no): The file has no image to carry. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.

### `unnamed-blendshape`

A morph target has no entry, or an empty one, in its mesh's extras.targetNames, so its blendshape imports with an empty name and nothing can find it by name.

- Effect: changes. The import succeeds and the data arrives altered.
- Formats: gltf. Counted in blendshapes.
- Engine source: `FrooxEngine.ModelImporter.ImportMesh: each blendshape is named after its Assimp MeshAnimationAttachment.Name`.
- Proof: Imported through Resonite's Assimp and the engine's own MeshX code.
- Workaround: Name every shape key or morph target before exporting.
- As a package (no): The file has no name to carry; the shape arrives unnamed. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: engine test `AnUnnamedBlendshapeStaysUnnamed` (`Elements.Assets.MeshX(string): the asset load runs no importer`).

## Requested checks

Reported only when the caller asks: the file lacks what the caller's options say it must hold.

### `expected-material-missing`

A material the caller expects, by name, is not in the file, or nothing the import builds uses it: no mesh of a node in the imported scene, or for FBX no polygon. Named only when the check is given expected materials.

- Effect: absent. The data is not in the file, so nothing of it arrives.
- Formats: gltf, fbx. Counted in expected materials.
- Proof: Read in the decompiled engine.
- Workaround: Export the material, or correct the name the caller expects.
- As a package (no): The file lacks what the caller expects; no route adds it. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.

### `expected-texture-missing`

A material the caller expects is in the file without a texture in a slot the caller expects (baseColor, metallicRoughness, normal, occlusion or emissive), such as a map whose link was pruned before export. Named only when the check is given expected materials.

- Effect: absent. The data is not in the file, so nothing of it arrives.
- Formats: gltf, fbx. Counted in expected texture slots.
- Proof: Read in the decompiled engine.
- Workaround: Connect the map in the source material and export again.
- As a package (no): The file lacks what the caller expects; no route adds it. A package arrives with the same problem: the format cannot hold it, or the source data is what is wrong. Proof: read in the decompiled engine.
