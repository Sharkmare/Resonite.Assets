# resonite_assets (Python)

Python version of Resonite.Assets. It reads MeshX versions 0 to 8 and writes 8, reads AnimX 0 and 1 and writes 1, and handles AnimJ, data trees (BSON, FrDT files, typed JSON) and packages. The command line is the one in `conformance/README.md`. Where behaviour is unclear, the .NET code in `dotnet/src/Resonite.Assets` is the reference.

Requires Python 3.10 or later with `numpy`, `lz4` and `brotli`. There is nothing to build; add `python/src` to `PYTHONPATH`:

```powershell
$env:PYTHONPATH = "python/src"; python -m resonite_assets info fixtures/meshx/triangle.lz4.meshx
```

## Modules

| Module | Contents |
|---|---|
| `binary.py` | `Reader` and `Writer`: little-endian values, 7-bit varints (the signed form truncates like `ReadVarInt32`), length-prefixed strings, numpy arrays |
| `compression.py` | The LZ4 chunk stream and LZMA envelope used by MeshX, AnimX and data tree files |
| `lz4_high_compression.py` | The engine's LZ4 encoder, ported, so LZ4 writes equal the engine's bytes. Where that is not needed, `lz4_not_engine_identical=True` on the writers uses liblz4: 0.11 s instead of 13 s for a 12 MB data tree, at the same size |
| `jsontext.py` | JSON read and written like System.Text.Json: number text, escaping, layout |
| `values.py` | The 40 element types with their binary and JSON codecs |
| `meshes.py` | The mesh model and MeshX |
| `animations.py`, `animx.py`, `animj.py` | The animation model with the engine's keyframe insert rules, AnimX and AnimJ |
| `datatrees.py` | Data trees: BSON, FrDT files and typed JSON |
| `packages.py` | Package reader and writer, and the extracted folder (`extract`, `pack`) |
| `cli.py`, `describe.py` | The command line and its `info` output |

## Tests

```powershell
$env:PYTEST_DISABLE_PLUGIN_AUTOLOAD = "1"; python -m pytest python/tests
```

`PYTEST_DISABLE_PLUGIN_AUTOLOAD` stops unrelated pytest plugins on the machine from loading.

- `test_fixtures.py` compares against the golden files. Set `RESONITE_ASSETS_FIXTURES` to test against another copy of them.
- `test_cross_language.py` runs the .NET command line beside this one and compares what the conformance driver does not: `info` text, JSON text, number formatting, escaping and date rounding. It needs a Release build at `dotnet/src/Resonite.Assets.Cli/bin/Release/net11.0/resonite-assets.dll`, or `RESONITE_ASSETS_DOTNET_CLI` set to another build, and is skipped otherwise.

## Benchmarks

```powershell
python python/benchmarks/bench.py --repeat 5
```

Prints the median read and write time per format and encoding for the inputs in `docs/benchmarks.md`. `--only <text>` selects cases and `--json <file>` saves the results.

## Differences from .NET

- Python cannot encode a string with a lone surrogate to UTF-8, so such a string fails. .NET writes U+FFFD instead.
- LZMA output differs: liblzma writes an end marker and the engine coder does not. Both readers accept both.
- The JSON escaper gets assigned code points from Python's `unicodedata`. Code points that .NET 11 knows and this Python does not are listed in `jsontext.py`.
