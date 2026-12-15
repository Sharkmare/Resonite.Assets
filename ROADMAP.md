# Roadmap

Work that is planned but not done. Each section says what is finished when it lands. Formats and conversions in [catalog/formats.json](catalog/formats.json) with status `planned` point at a section here, and `python catalog/check_catalog.py` fails if the section is missing.

## glTF and MeshX

Convert `.glb` and `.gltf` to MeshX and MeshX to `.glb`, in every language: positions, normals, tangents, colours, every UV channel, all bone influences (glTF stores more than four in extra `JOINTS_n` sets), blendshapes and submeshes. Losses are named and counted as [conformance/README.md](conformance/README.md) describes, and a round trip gives back the input.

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
