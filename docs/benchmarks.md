# Benchmarks

All three languages time the same operations on the same inputs, so the numbers can be compared. The inputs are built in code from the definitions below. The .NET version is in `dotnet/benchmarks/Resonite.Assets.Benchmarks/BenchmarkInputs.cs`.

**Grid mesh, side 256.** Vertex `(row, column)` has index `row * 256 + column`, `u = column / 255`, `v = row / 255`, position `(u, 0, v)`, normal `(0, 1, 0)`, tangent `(1, 0, 0, 1)`, one 2D UV channel `(u, v)`, and bone binding `(index % 4, 0, 0, 0)` with weights `(1, 0, 0, 0)`. One triangle submesh: per cell, corner `c = row * 256 + column` gives triangles `(c, c + 256, c + 1)` and `(c + 1, c + 256, c + 257)`. Four bones named `Bone 0` to `Bone 3` with identity bind poses. One dense blendshape `Lift`, one frame of weight 1, position delta `(0, u * v, 0)`.

**Curve animation.** Name `Benchmark`, 64 linear `float3` curve tracks, node `Node <t>`, property `Position`, 1024 keys each; key `k` of track `t` at time `k / 30` with value `(t, k, t + k)`.

**Slot tree.** Root keys `VersionNumber` = `"2026.12.15.39"` and `Slots`, a list of 4096 dictionaries. Slot `s` holds `ID` = `"ID"` followed by `s` as eight upper-case hex digits, `Name` = `"Slot <s>"`, `Persistent` = `s % 2 == 0`, `Order` = `s` as int64, and `Position`, a list of the doubles `s`, `0.5`, `-s / 2`.

| Input | Timed operations |
|---|---|
| grid mesh | MeshX write and read: plain, LZ4, LZMA |
| curve animation | AnimX write and read: plain, LZ4, LZMA |
| slot tree | BSON write and read; data tree file write and read: LZ4, LZMA, Brotli; typed JSON write and read, indented and compact (Python only) |

To run them:

```powershell
dotnet run -c Release --project dotnet/benchmarks/Resonite.Assets.Benchmarks
python python/benchmarks/bench.py
cargo bench --offline --manifest-path rust/Cargo.toml
```

The .NET and Rust runners time a case the same way: three warm-up runs, then runs until there are at least ten and two seconds have passed, one stopwatch reading each. Both print the median and the fastest run; .NET adds the 90th percentile and the bytes allocated per run. An argument such as `lzma` or `meshx` keeps only the cases whose label contains it. `--check` on the .NET runner alternates a spin with twice that spin, and with a mix that is the single spin 1 run in 4, and fails unless the median of each run's time over the single spin beside it reads as 1.6 to 2.4. Dividing within a pair cancels a slow stretch of the machine, which timing the two spins in separate budgets read as work. The check's logic is tested against a fake clock in `dotnet/tests/Resonite.Assets.Benchmarks.Tests`, and the wall-clock check itself runs only locally, since a shared runner's clock is not a measurement.

## Typed JSON writer

The Python writer for typed JSON builds one list of strings from a table that maps each value type to its writer, escapes a string that is all printable ASCII without a quote or backslash in one regular expression match, and looks every other character up once in a per-character table. The slot tree above, written indented to 758408 bytes, takes a median of 33.7 ms where the character loop and the isinstance chain it replaced took 86.0 ms, and the standard library's `json.dumps(indent=2)` on the same tree as plain data takes 16.3 ms. The three were timed in alternating rounds on one machine for 39 rounds after three warm-up rounds, and the output is byte for byte what the old writer produced. The numbers come from `python/benchmarks/bench.py --only "Typed JSON"` and a comparison against `python/tests/json_writer_reference.py`, which keeps the old writer so the tests can hold the new one to its output.

## Image codecs

PNG and JPEG decoding is timed against ImageSharp and SkiaSharp on real files, so it runs from the image oracle rather than this runner, and only in .NET until the ports land. Each decoder decodes every file from memory to interleaved RGBA, one Stopwatch reading per round after one warm-up round, and the median of the rounds is printed:

```powershell
dotnet run -c Release --project dotnet/tests/Resonite.Assets.ImageOracle -- time --format png --rounds 3 FOLDER
dotnet run -c Release --project dotnet/tests/Resonite.Assets.ImageOracle -- time --format jpeg --rounds 3 FOLDER
```

The results and the files they were measured on are in [png.md](formats/png.md#speed) and [jpeg.md](formats/jpeg.md#speed). The comparison libraries are references of the test project only; the library depends on neither.
