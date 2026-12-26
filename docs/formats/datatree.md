# Data trees

Saved objects, worlds and record assets are data trees: dictionaries, lists and leaf values (`Elements.Core/DataTreeNode.cs`, `DataTreeDictionary.cs`, `DataTreeList.cs`, `DataTreeValue.cs`), stored as BSON by `DataTreeConverter.cs`. The file container, `.brson`, `.lz4bson`, `.7zbson` and `.frdt`, is specified on the Resonite wiki: [BRSON](https://wiki.resonite.com/BRSON).

## Values

A leaf is null, bool, int32, int64, double, string, a UTC date or bytes. The engine reads every BSON integer as int64, so a tree it loads and saves again has no int32 left. This library keeps int32 and int64 apart, so a tree is written back to the same BSON it was read from.

Compression 0 (none) is in the engine's enum, but the engine reads no such file.

## Typed JSON

This library's editable text form, used by `convert` and `package extract`. The engine does not read it. Plain JSON covers dictionaries, lists, strings, booleans and null. Wrapped values:

| JSON | Value |
|---|---|
| `{"$int32": -7}` | int32 |
| `1099511627776` | int64 (any bare integer) |
| `3.0`, `0.1`, `1e300` | double (always with a fraction or exponent) |
| `{"$double": "NaN"}` | a double JSON cannot spell: `NaN`, `Infinity`, `-Infinity` |
| `{"$date": "2026-06-24T17:26:06.3260000Z"}` | UTC date, seven fraction digits when written |
| `{"$binary": "AAEC"}` | bytes, base64 |

Key order is kept. Nothing but white space may follow the document. `"NaN"` reads as `double.NaN` (bits `FFF8000000000000`), so only that NaN can be written: any other is refused with its path and bits. A number too large for a double is refused with its path; only `Infinity`, `-Infinity` and `NaN` spell the values that are not finite.

`$date` takes `YYYY-MM-DD`, optionally followed by `Thh:mm`, seconds, up to seven fraction digits and, after a time, `Z` or `+hh:mm`/`-hh:mm`. A time without a zone is UTC. BSON dates hold milliseconds, so finer digits are dropped on the way into BSON.

Typed JSON is read with a maximum depth of 1024: `DataTreeConverter` reads BSON with no depth limit, and System.Text.Json's default depth of 64 stops at about 30 nested slots. Every implementation reads and writes at least 256 levels.

Numbers are written as .NET's round-trip text, measured against `Utf8JsonWriter.WriteNumberValue` and `double.ToString("R")`: the shortest digits that read back to the same value, in positional notation unless the decimal point would sit more than max(digit count, 9 for float or 17 for double) places right of the first digit or more than three places left of it, and otherwise as `d.dddE+XX` with at least two exponent digits.

Strings are written with .NET's relaxed escaping (`JavaScriptEncoder.UnsafeRelaxedJsonEscaping`), which still escapes controls, separators other than the space, surrogates, private use, U+FEFF and code points the .NET Unicode tables call unassigned, measured over every BMP code point against the .NET 11 tool. Other format characters, such as U+00AD and U+200B, are written raw.

Every JSON file the library reads (typed JSON, AnimJ, glTF, package records) is held to the same input rules in .NET, Python and Rust: a leading byte order mark, bytes that are not UTF-8 and a lone surrogate escape (`\ud800` or `\udc00` not paired) refuse the file with the malformed-input error, and `fixtures/json_input` holds one file per input in each of the three formats plus controls that must read. The rules are explicit because the .NET and Python parsers accept these inputs by default, and a file one language reads and another refuses breaks conformance.

## Engine tests

The corpus engine tests skip an asset stored larger than `RESONITE_ASSETS_CORPUS_MAX_MB` (default 32): a saved world's tree decodes to tens of millions of nodes, and holding the engine's copy beside this library's runs to tens of gigabytes.
