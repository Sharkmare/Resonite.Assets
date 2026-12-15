# Compression

The LZ4 chunks and the LZMA envelope are specified on the Resonite wiki under [MeshX compression](https://wiki.resonite.com/MeshX#Compression); data tree files use the same ones and Brotli ([BRSON](https://wiki.resonite.com/BRSON)). This page lists what the wiki does not cover.

- LZ4 chunk flags above bit 1 ask for multiple passes. This library refuses them.
- Every LZ4 writer in the engine (MeshX, AnimX, data tree files) is lz4net's `LZ4Stream` with `HighCompression`, in 1 MiB chunks. Its encoder is the managed `LZ4ps.LZ4Codec.Encode32HC` (256 hash chain attempts), which writes other bytes than liblz4 or K4os at any level on some inputs. All three languages port it, so their LZ4 bytes equal the engine's and an asset hashes the same as when the engine writes it. The engine tests compare the chunks of every fixture with `LZ4Stream`.
- LZ4Stream gives the encoder an output exactly as long as the chunk. When a sequence would pass that length the chunk is stored raw, so a chunk can be stored raw even though its compressed form would have been slightly shorter. The raw chunk still carries the `HighCompression` flag.
- Python runs the port in pure Python. Measured per 1 MiB chunk: 0.60 s for structured data, 1.89 s for mesh floats, 4.52 s for text. `lz4_not_engine_identical=True` on the writers (`meshes.to_bytes`, `animx.to_bytes`, `datatrees.to_bytes`, their `write_file`, `compression.lz4_compress`) uses liblz4 at level 9 instead, about 50 times faster, and gives up engine-identical bytes. The engine reads either.
- The engine encodes LZMA with a 2 MB dictionary, pb 2, lc 3, lp 0, algorithm 2, 32 fast bytes and the bt4 match finder (`Elements.Core/LZMAHelper.cs`). The .NET implementation uses the same 7-Zip SDK coder and matches the engine byte for byte. Python and Rust use other LZMA encoders, so their bytes can differ, but the engine reads them.
- Brotli is .NET's `BrotliStream` at quality 9 with the default window (`DataTreeConverter.ToBRSON`).
