# resonite-assets (Rust)

Rust version of Resonite.Assets. It reads MeshX versions 0 to 8 and writes 8, reads AnimX 0 and 1 and writes 1, and handles AnimJ, data trees (BSON, FrDT files, typed JSON) and packages. The command line is the one in `conformance/README.md`. Where behaviour is unclear, the .NET code in `dotnet/src/Resonite.Assets` is the reference.

```powershell
cargo run --release --offline --manifest-path rust/Cargo.toml -- info fixtures/meshx/triangle.lz4.meshx
```

## Modules

| Module | Contents |
|---|---|
| `binary` | Little-endian values, 7-bit varints (the signed form truncates like `ReadVarInt32`), strings |
| `compression` | The LZ4 chunk stream, the LZMA envelope and Brotli |
| `values` | The 40 element types with their binary and JSON codecs |
| `meshes` | The mesh model and MeshX |
| `animations` | The animation model with the engine's keyframe insert rules, AnimX and AnimJ |
| `datatrees` | Data trees: BSON, FrDT files, typed JSON and UTC dates |
| `packages` | Package reader and writer, and the extracted folder |
| `cli` | The command line and its `info` output |

## Tests and benchmarks

```powershell
cargo test --offline --manifest-path rust/Cargo.toml
cargo bench --offline --manifest-path rust/Cargo.toml
```

## Differences from .NET

- LZ4 output differs: `lz4_flex` has no high-compression mode. All readers decode it.
- LZMA output can differ by a few bytes: `lzma-rust2` is a different encoder, run with the engine's settings. The engine reads it.
- Enum values must be names or defined numbers, and dates must be ISO 8601.
- Trees deeper than 1024 levels fail with exit 1. The engine has no limit.
