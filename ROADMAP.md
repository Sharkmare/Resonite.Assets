# Roadmap

Work that is planned but not done. Each section says what is finished when it lands. Formats and conversions in [catalog/formats.json](catalog/formats.json) with status `planned` point at a section here, and `python catalog/check_catalog.py` fails if the section is missing.

## glTF and MeshX

The library converts a glTF mesh to MeshX and a MeshX to `.glb` in .NET, Python and Rust, checked against the engine's own import; [docs/formats/gltf.md](docs/formats/gltf.md) describes it. Left to do:

- Add `convert` between `.glb`, `.gltf` and `.meshx` to the command line in all three languages at once, with `--allow-loss`, `--mesh` and the influence option, and let conformance check it.
- Convert a whole glTF scene to a saved object (BRSON) or a ResonitePackage, carrying the meshes, materials, textures, node transforms and skeleton that a MeshX leaves out. It builds on [authoring saved objects](#authoring-saved-objects).

## FBX files

The library reads the node tree of a binary or ASCII FBX file as Assimp's tokenizers do, and converts a mesh with its skin and blend shapes to MeshX, checked against the engine's Assimp import, in .NET, Python and Rust; [docs/formats/fbx.md](docs/formats/fbx.md) describes it. Left to do:

- Check FBX files for import findings as glTF files are checked: the library counts the blendshape findings; the rest of what the import does (materials, node transforms, skins) and `.fbx` in the `check` command are left.

## Import checks

The library reports what Resonite's import does to a glTF or `.blend` file, and to the blendshapes of an FBX file, in .NET, Python and Rust; [docs/known-asset-bugs.md](docs/known-asset-bugs.md) lists its findings. Left to do:

- Check the rest of an FBX file, and read `.fbx` in the `check` command ([FBX files](#fbx-files)).

## Streamed readers and writers

Read and write large files without holding them whole in memory. Today an asset body is decompressed into one byte array before it is parsed, a written file is built in a memory stream and copied out, and a glTF document is parsed whole. Peak memory is then a multiple of the file. Finished when:

- MeshX, AnimX and data tree readers parse from the decompressing stream, and writers write through the compressor to the output, for plain, LZ4, LZMA and Brotli, in .NET, Python and Rust.
- Packages read and write one entry at a time, so extracting or packing never holds the archive in memory.
- Large meshes and buffers can be visited without building the whole object model, for tools that only report or check a file.
- A benchmark records peak memory against file size before and after, and the output stays byte for byte the same as the fixtures.

## DDS textures

The library reads and writes the uncompressed DDS layouts the engine decodes without loss and builds their mip chains, in .NET, Python and Rust; [docs/formats/dds.md](docs/formats/dds.md) describes it. Left to do:

- Add `.dds` to the command line in all three languages and let conformance check it.

## Image codecs

The library reads PNG, APNG, GIF, lossless WebP and JPEG and writes PNG in .NET, with no imaging library, for glTF and package textures; [docs/formats/png.md](docs/formats/png.md) and [docs/formats/jpeg.md](docs/formats/jpeg.md) and [docs/formats/gif.md](docs/formats/gif.md) and [docs/formats/webp.md](docs/formats/webp.md) describe them. Animated images pack into one atlas texture with an exact timing table ([docs/animation-atlas.md](docs/animation-atlas.md)). Left to do:

- Read lossy WebP (VP8), with the alpha plane, into the same `AnimatedImage`.
- Port the PNG, APNG, GIF and WebP readers, the PNG writer, the JPEG reader, the atlas packer and `PixelImage` with its float conversions to Python and Rust, and let conformance compare the three languages' pixels on the fixtures: PNG exactly, JPEG exactly between the languages, since they share the transform.
- Read the image a glTF material's `metallicRoughnessTexture` names out of the file, so the repack needs no caller to find its bytes. In .NET the pixels already go from `PngFormat.Read` or `JpegFormat` through `ToRgbaImage`, the repack and `PixelImage.FromRgbaImage` to `PngFormat.Write`.

## Unity animation clips

Convert Unity `.anim` clips (YAML) to AnimX and back: float, vector and quaternion curves with their tangents, mapped to AnimX tracks by binding path.

## Unity packages

The library reads a `.unitypackage`, Unity's text-serialized YAML, `.meta` files, the GUID map and the scene graph with prefab instances expanded, in .NET, Python and Rust; [docs/formats/unity.md](docs/formats/unity.md) describes it. Left to do:

- Read what the documents mean: a material variant's values through its `m_Parent` chain, a Unity mesh's conversion into a MeshX mesh.
- Read a model's objects through [FBX files](#fbx-files), so a model instance's overrides and the objects parented under it resolve.
- Add a real exported package to the fixtures beside the built ones.

## Blender add-on

Import and export MeshX from Blender, on top of the Python package, with skinning and shape keys.

## .frdt data tree files

Accept `.frdt` in `convert` and `info` in every language. It is the same FrDT file as `.brson`, `.lz4bson` and `.7zbson`, under the extension the engine writes today.

## Gaussian splats

Read and write FrSplt (`.frsplt`) and convert it to and from PLY splats, held to the engine's `GaussianSplatHelper`.

## Volumes and cubemaps

Read and write the engine's 3D textures (`.3dtex`, `Bitmap3D`) and cubemaps (`.bmpcube`, `BitmapCube`), and convert Cube LUTs to `.3dtex` as the engine's importer does.

## Authoring saved objects

An object model for building package trees (slots, components and their members) instead of editing raw data trees.

## Smaller data trees in memory

Load very large data trees with less memory per value. A tree with 73.8 million leaves costs 5.4 GB in .NET today.

## Remaining engine formats

Survey the extensions the engine imports that the catalog does not list yet, and add the ones this repository should read or write.

## Package extract leaves no partial folder

A failed `package extract` currently leaves the folder it was writing. It should leave nothing behind, as `convert` does.
