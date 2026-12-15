# Third-party notices

The code in this repository is MIT licensed (see `LICENSE`). It contains no third-party source. `rust/src/json/scan.rs` is taken from ARGUS JSON (SS13 Research), by the same author and also MIT. The packages below are downloaded by each language's package manager and keep their own licenses.

## .NET

| Package | Used by | License |
|---|---|---|
| K4os.Compression.LZ4 | library | MIT |
| LZMA-SDK | library | MIT |
| Newtonsoft.Json.Bson | unit tests | MIT |
| xunit, xunit.runner.visualstudio | tests | Apache-2.0 |
| Microsoft.NET.Test.Sdk | tests | MIT |
| BenchmarkDotNet | benchmarks | MIT |

## Python

| Package | License |
|---|---|
| numpy | BSD-3-Clause |
| lz4 | BSD-3-Clause |
| brotli | MIT |
| pytest (tests) | MIT |

## Rust

| Crate | License |
|---|---|
| base64 | MIT or Apache-2.0 |
| brotli | BSD-3-Clause and MIT |
| flate2 | MIT or Apache-2.0 |
| indexmap | Apache-2.0 or MIT |
| lz4_flex | MIT |
| lzma-rust2 | Apache-2.0 |
| sha2 | MIT or Apache-2.0 |
| thiserror | MIT or Apache-2.0 |
| zip | MIT |

`rust/Cargo.lock` lists the full dependency tree, including crates these pull in.

## Resonite

The engine tests in `dotnet/tests/Resonite.Assets.EngineTests` load the Resonite assemblies from a local install. Those assemblies belong to Yellow Dog Man Studios, are not part of this repository and are not covered by its license.
