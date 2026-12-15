# Roadmap

Work that is planned but not done. Each section says what is finished when it lands. Formats and conversions in [catalog/formats.json](catalog/formats.json) with status `planned` point at a section here, and `python catalog/check_catalog.py` fails if the section is missing.

## glTF and MeshX

The library converts a glTF mesh to MeshX and a MeshX to `.glb` in .NET, Python and Rust, checked against the engine's own import; [docs/formats/gltf.md](docs/formats/gltf.md) describes it. Left to do:

- Add `convert` between `.glb`, `.gltf` and `.meshx` to the command line in all three languages at once, with `--allow-loss`, `--mesh` and the influence option, and let conformance check it.
- Convert a whole glTF scene to a saved object (BRSON) or a ResonitePackage, carrying the meshes, materials, textures, node transforms and skeleton that a MeshX leaves out. It builds on [authoring saved objects](#authoring-saved-objects).

## DDS textures

The library reads and writes the uncompressed DDS layouts the engine decodes without loss and builds their mip chains, in .NET, Python and Rust; [docs/formats/dds.md](docs/formats/dds.md) describes it. Left to do:

- Add `.dds` to the command line in all three languages and let conformance check it.

## Unity animation clips

Convert Unity `.anim` clips (YAML) to AnimX and back: float, vector and quaternion curves with their tangents, mapped to AnimX tracks by binding path.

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
