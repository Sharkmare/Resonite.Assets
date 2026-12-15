# MeshX

The format is specified on the Resonite wiki: [MeshX](https://wiki.resonite.com/MeshX). This page lists the engine behaviour this library reproduces that the wiki does not cover. Source: `Elements.Assets/MeshX.cs` (`Encode`, `Decode`), `Submesh.cs`, `BoneBinding.cs`, `DenseBlendShape*.cs`, `SparseBlendShape*.cs`.

- A bone index is a signed int written as `(ulong)index`: an unused slot holds -1, which is a ten-byte varint, and the reader truncates it back with `(int)`.
- Versions below 5 normalise bone weights by multiplying with the reciprocal of their sum. Dividing rounds differently.
- Writing drops trailing UV channels of dimension 0 (`MeshX.TrimUVChannels`). A UV channel of a dimension other than 2, 3 or 4 stores nothing.
- A submesh with topology name `""` is an empty slot.
- A freshly built engine `MeshX` has the colour profile `Linear`, the enum's zero value.
