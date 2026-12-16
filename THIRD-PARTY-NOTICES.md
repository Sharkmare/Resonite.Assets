# Third-party notices

The code in this repository is MIT licensed (see `LICENSE`). It contains one piece of third-party source, the ported LZ4 encoder below, the VP8 tables of image-webp, and one third-party image set, PngSuite. `rust/src/json/scan.rs` is taken from ARGUS JSON (SS13 Research), by the same author and also MIT. The packages below are downloaded by each language's package manager and keep their own licenses.

## Ported source

The LZ4 high compression encoder in `dotnet/src/Resonite.Assets/Compression/Lz4HighCompression.cs`, `python/src/resonite_assets/lz4_high_compression.py` and `rust/src/compression/lz4_high_compression.rs` is ported from `LZ4ps.LZ4Codec.Encode32HC` in lz4net 1.0.15.93, the `LZ4.dll` Resonite ships. lz4net is itself a port of Yann Collet's LZ4 HC. Its license:

```
Copyright (c) 2013-2017, Milosz Krajewski
All rights reserved.

Redistribution and use in source and binary forms, with or without modification, are permitted provided that the
following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following
   disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following
   disclaimer in the documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY,
WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Tables

The VP8 constant tables in `dotnet/src/Resonite.Assets/Textures/WebPFormat.Lossy.Tables.cs` (probabilities, trees, quantizer steps, zigzag and band order) are numbers the VP8 format fixes. They are read out of `src/lossy/common.rs` of image-webp 0.2.5, https://github.com/image-rs/image-webp, which is MIT OR Apache-2.0 and taken here under the MIT license, by `fixtures/webp/extract_vp8_tables.py`. Only the tables are taken; the decoder is this repository's own. The license text of image-webp, which carries no copyright line:

```
MIT License

Permission is hereby granted, free of charge, to any
person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the
Software without restriction, including without
limitation the rights to use, copy, modify, merge,
publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software
is furnished to do so, subject to the following
conditions:

The above copyright notice and this permission notice
shall be included in all copies or substantial portions
of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF
ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED
TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A
PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT
SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY
CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR
IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
DEALINGS IN THE SOFTWARE.
```

## .NET

| Package | Used by | License |
|---|---|---|
| K4os.Compression.LZ4 | library (LZ4 decoding) | MIT |
| LZMA-SDK | library | MIT |
| Newtonsoft.Json.Bson | unit tests | MIT |
| xunit, xunit.runner.visualstudio | tests | Apache-2.0 |
| Microsoft.NET.Test.Sdk | tests | MIT |
| SixLabors.ImageSharp | image oracle (tests only) | Six Labors Split License 1.0 |
| SkiaSharp, SkiaSharp.NativeAssets.Win32 | image oracle (tests only) | MIT |
| StbImageSharp | image oracle (tests only) | Unlicense or MIT |

## Test images

`fixtures/pngsuite` is Willem van Schaik's PngSuite (2017-07-19), from http://www.schaik.com/pngsuite/, unchanged. Its license, in `fixtures/pngsuite/PngSuite.LICENSE`:

```
Permission to use, copy, modify and distribute these images for any
purpose and without fee is hereby granted.

(c) Willem van Schaik, 1996, 2011
```

## Python

| Package | License |
|---|---|
| numpy | BSD-3-Clause |
| lz4 (decoding, and the `lz4_not_engine_identical` writer) | BSD-3-Clause |
| brotli | MIT |
| pytest (tests) | MIT |

## Rust

| Crate | License |
|---|---|
| brotli | BSD-3-Clause and MIT |
| flate2 | MIT or Apache-2.0 |
| lz4_flex (decoding) | MIT |
| lzma-rust2 | Apache-2.0 |
| sha2 | MIT or Apache-2.0 |

`rust/Cargo.lock` lists the full dependency tree, including crates these pull in.

## Resonite

The engine tests in `dotnet/tests/Resonite.Assets.EngineTests` load the Resonite assemblies from a local install. Those assemblies belong to Yellow Dog Man Studios, are not part of this repository and are not covered by its license.
