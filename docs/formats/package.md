# ResonitePackage

The format is specified on the Resonite wiki: [ResonitePackage](https://wiki.resonite.com/ResonitePackage). Source: `Elements.Assets/RecordPackage.cs`, written by `FrooxEngine/PackageCreator.cs`.

Folder names inside the archive match case insensitively, and anything outside them is ignored. An entry that does not hold the number of bytes the central directory gives it is refused.

## Editing a package

`package extract` lays the archive out as a folder, plus `R-Main.tree.json`, the main tree as [typed JSON](datatree.md#typed-json). `package pack` rebuilds the archive from that folder: an edited `R-Main.tree.json` becomes the new main tree, the record keeps every other field, and an asset whose bytes no longer match the SHA-256 in its file name stops the pack, since references to it would point at nothing. If the new Brotli bytes differ from the original's, the main tree gets a new signature.
