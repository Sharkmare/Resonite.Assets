# Data trees

Saved objects, worlds and record assets are data trees: dictionaries, lists and leaf values (`Elements.Core/DataTreeNode.cs`, `DataTreeDictionary.cs`, `DataTreeList.cs`, `DataTreeValue.cs`), stored as BSON by `DataTreeConverter.cs`. The file container, `.brson`, `.lz4bson` and `.7zbson`, is specified on the Resonite wiki: [BRSON](https://wiki.resonite.com/BRSON).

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
| `{"$date": "2026-06-24T17:26:06.3260000Z"}` | UTC date, seven fraction digits |
| `{"$binary": "AAEC"}` | bytes, base64 |

Key order is kept. Converting typed JSON to BSON and back gives the same bytes.
