# Conformance

`run_conformance.py` runs the command line of each language on the golden files in `fixtures/` and on each other's output, and reports every case where they disagree.

## Command line

```
resonite-assets info <file>
resonite-assets convert <input> <output> [--encoding plain|lz4|lzma|brotli]
resonite-assets package tree <package> [<output>]
resonite-assets package extract <package> <folder>
resonite-assets package pack <folder> <package>
resonite-assets check <model> [--import-vertex-colours] [--fixed ID[,ID]] [--blender <blender.exe>]
```

| Exit code | Meaning |
|---|---|
| 0 | Success. |
| 1 | The input could not be read or the output could not be written: malformed or truncated input, wrong JSON types, a changed package asset. One line on stderr says why. |
| 2 | Bad arguments: an unknown command, extension or encoding, two kinds of asset in one `convert`, an `--encoding` the output format has no use for (`.animj`, `.bson`, `.json`), a `package tree` output that is not a data tree, or for `check` an unknown finding id or a `--blender` for a file that is not `.blend`. Checked before the input is opened. |
| 3 | `check` ran, and Resonite would refuse the file or crash on it. |

The file extension sets the format of both input and output:

| Extension | Format | Kind | Written as |
|---|---|---|---|
| `.meshx` | MeshX v8 | mesh | LZ4 unless `--encoding` says otherwise |
| `.animx` | AnimX v1 | animation | LZMA unless `--encoding` says otherwise |
| `.animj` | AnimJ | animation | indented JSON |
| `.bson` | raw BSON | data tree | |
| `.json` | typed JSON (see below) | data tree | indented with 2 spaces |
| `.brson`, `.lz4bson`, `.7zbson` | FrDT data tree file | data tree | Brotli, LZ4 or LZMA by extension, with the FrDT header |
| `.resonitepackage` | package | package | |

- `convert` works within one kind. MeshX and AnimX accept `plain`, `lz4` and `lzma`; data tree files accept `lz4`, `lzma` and `brotli`.
- JSON files use `\n` line endings on every platform.
- Output is written to a temporary file and renamed when complete, so a failed command leaves no output file.
- `info` prints a summary for people to read. The driver does not compare it.

`package extract` writes `R-Main.record` and any other records, `Assets/<signature>`, `Metadata/<signature>.<kind>` and `Variants/<signature>/<identifier>`, plus `R-Main.tree.json` with the main tree as typed JSON.

## Checking a model

`check` reads a `.glb`, `.gltf` or `.blend` file and prints what Resonite's model import does to it, as JSON on stdout:

```json
{
  "imports": false,
  "findings": {
    "skin-without-inverse-bind-matrices": 1,
    "bone-influences-over-4": 1
  }
}
```

- `findings` maps each finding id from [catalog/import_findings.json](../catalog/import_findings.json) to its count, in the order of the catalog's ids. It is `{}` when nothing would be lost or changed.
- `imports` is false when the engine would refuse the file or crash on it, and the exit code is then 3.
- `--import-vertex-colours` checks an import with Import Vertex Colors on. It is off by default, as in the engine's PBS preset.
- `--fixed ID[,ID]` names findings a client's mods fix. They are left out of the report. It may be given more than once.
- A `.blend` report also has `blender`, the Blender that exported it (null when none was found), and `export_exit_code`, its exit code (null when it did not run). `--blender` picks the Blender instead of searching where the engine does.

## Converting to and from other formats

A converter between a Resonite format and a format made elsewhere (glTF, Unity `.anim`, PLY) uses the same `convert` command, chosen by the two extensions. Each one is an entry in `conversions` in [catalog/formats.json](../catalog/formats.json) and follows these rules in every language:

- A conversion carries everything by default. When the output cannot hold something the input has, the command writes nothing, exits 1 and prints one stderr line per loss, with its name and a count (`loss bone-influences-over-4: 312 vertices`).
- `--allow-loss NAME[,NAME]` lets the named losses through. Each one is still printed. A name that the conversion does not define is exit 2.
- The catalog entry lists every loss name the conversion can report. It is an empty list when the conversion carries everything.
- Every implemented conversion that has a reverse is checked as a round trip: A to B to A must give back A, except for the losses the pair lists.

`package pack` reads the same layout back. It writes the assets in the order of the main record's `assetManifest`, then any others by name, and the main tree last, outside the manifest, as a Brotli FrDT file. If `R-Main.tree.json` is present it becomes the main tree. An asset whose bytes no longer match the SHA-256 in its file name stops the pack with exit 1.

## Typed JSON

Dictionaries, lists, strings, booleans and null are plain JSON. Values JSON cannot tell apart are wrapped:

| JSON | Value |
|---|---|
| `{"$int32": -7}` | 32-bit integer |
| `1099511627776` | 64-bit integer (any bare integer) |
| `3.0` | double (always written with a fraction or exponent) |
| `{"$double": "NaN"}` | `NaN`, `Infinity` or `-Infinity` |
| `{"$date": "2026-06-24T17:26:06.3260000Z"}` | UTC date with seven fraction digits; a date without a zone is read as UTC |
| `{"$binary": "AAEC"}` | bytes, base64 |

Key order is kept. Implementations read and write trees at least 256 levels deep; the engine itself has no limit.

## What the driver checks

1. **Decoding.** Each language converts every fixture to plain, and the result has to equal the golden plain file byte for byte. Compressed MeshX and AnimX go to `NAME.plain.*`, AnimJ to `NAME.imported.plain.animx`, data tree files and typed JSON to `NAME.bson`.
2. **Writing.** Each language writes every encoding from the golden plain files, and every language decodes those files back to the golden plain bytes. The compressed bytes and JSON text can differ between languages.
3. **Packages.** Each language packs `fixtures/package/`, and every language reads the result back. The main tree has to equal the golden BSON, assets and variants have to match byte for byte, and records have to match as JSON except the main record's `assetUri`, which changes when the Brotli bytes do.
4. **Import checks.** Each language checks every file in `fixtures/import_checks/`, and the report and exit code have to match `cases.json`, which gives each file's findings and whether it imports. Each also checks `fixtures/blend/not_a_blend.blend` with a `--blender` that writes no glb, which has to give `blend-export-failed`. The real Blender exports are left to each language's own tests.
5. **Bad arguments.** A fixed list of bad commands has to return the exit codes above.

## Running it

```powershell
python conformance/run_conformance.py --build
python conformance/run_conformance.py --languages csharp,python --keep
```

`--build` builds each language first. `--keep` leaves each language's output in `conformance/out/<language>/`. Point the engine tests at it to have Resonite read those files:

```powershell
$env:RESONITE_ASSETS_FOREIGN = "$PWD/conformance/out"; dotnet test dotnet/tests/Resonite.Assets.EngineTests
```

`languages.json` has the build and run commands for each language. `conformance/tests/` checks that the driver reports a language that gets things wrong.
