# FBX

Resonite imports `.fbx` through Assimp. `FbxDocument` in .NET (namespace `Resonite.Assets.Fbx`), `resonite_assets.fbx` in Python and `resonite_assets::fbx` in Rust read the node tree of a binary or ASCII FBX file the way Assimp's tokenizers do (`code/AssetLib/FBX/FBXBinaryTokenizer.cpp` and `FBXTokenizer.cpp`). Nothing is interpreted yet: objects, connections and properties are left to the caller. All three give the same tree for every fixture.

```csharp
FbxDocument document = FbxDocument.Read("model.fbx");
FbxNode? objects = document.Node("Objects");
```

```python
from resonite_assets.fbx import FbxDocument

document = FbxDocument.read_file("model.fbx")
objects = document.node("Objects")
```

```rust
let document = resonite_assets::fbx::FbxDocument::read_file("model.fbx")?;
let objects = document.node("Objects");
```

## Binary files

| Part | Layout |
|---|---|
| Header | `Kaydara FBX Binary  ` and a zero byte, then `0x1A 0x00`, then the version as a little-endian int32: 27 bytes |
| Node record | end offset, property count, property list length, then a one-byte name length and the name |
| Record fields | 32-bit below version 7500, 64-bit from 7500 |
| End of a child list | a record of all zero bytes (13 bytes, or 25 from 7500), which also ends the top level |

| Code | Property |
|---|---|
| `Y` | int16 |
| `C` | bool, one byte |
| `I` | int32 |
| `F` | float32 |
| `D` | float64 |
| `L` | int64 |
| `S` | string, int32 length then UTF-8 |
| `R` | raw bytes, int32 length |
| `f` `d` `l` `i` `b` | array of float32, float64, int64, int32 or bool: count, encoding (0 raw, 1 zlib) and stored length, each uint32, then the data |

- A property keeps the code it was written with, so a reader can tell an `I` from an `L`.
- A string keeps any zero bytes it holds: FBX writes object names as `Name\0\1Class`, and the reader leaves splitting them to the caller.
- A file is refused as invalid data when a record ends past its parent or the file, when an array's data is not count times the element size, when a zlib array claims more than 1032 times its stored length (the most deflate can expand), when a string is not UTF-8, when a property code is unknown, or when nodes nest deeper than 256.

## ASCII files

Assimp's ASCII tokenizer carries no types, so the reader gives them as Assimp's parser later reads them:

- `;` starts a comment that runs to the end of the line.
- A quoted string runs to the next `"`. There are no escapes.
- A bare word that is an integer is `L`, any other number is `D`, and anything else is `S`. A number is an optional sign, digits with at most one point, and an optional exponent; `nan` and `inf` are words.
- `*N { a: ... }` is an array: `l` when every value is an integer, `d` otherwise. A count that differs from the values given is refused.
- The version is `FBXHeaderExtension/FBXVersion`, or 0 when the file has none.

## Fixtures

`fixtures/fbx/build_fbx_fixtures.py` writes a binary file at versions 7400 and 7500 and an ASCII file, each with an outline of the tree it was written from. The outline holds every value as text and every array as its count and SHA-256, so it is independent of the readers. Each language reads each file and must give its outline exactly, and refuses every file in `fixtures/fbx/malformed/`.
