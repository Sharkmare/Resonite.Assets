# Compression

The LZ4 chunks and the LZMA envelope are specified on the Resonite wiki under [MeshX compression](https://wiki.resonite.com/MeshX#Compression); data tree files use the same ones and Brotli ([BRSON](https://wiki.resonite.com/BRSON)). This page lists what the wiki does not cover.

- LZ4 chunk flags above bit 1 ask for multiple passes. This library refuses them.
- The engine encodes LZMA with a 2 MB dictionary, pb 2, lc 3, lp 0, algorithm 2, 32 fast bytes and the bt4 match finder (`Elements.Core/LZMAHelper.cs`). The .NET implementation uses the same 7-Zip SDK coder and matches the engine byte for byte. Python and Rust use other LZMA encoders, so their bytes can differ, but the engine reads them.
- Brotli is .NET's `BrotliStream` at quality 9 with the default window (`DataTreeConverter.ToBRSON`).
