# AnimJ

The JSON form of an animation that Resonite imports, documented on the Resonite wiki: [AnimJ](https://wiki.resonite.com/AnimJ). This page lists the importer's behaviour this library reproduces that the wiki does not cover. Source: `Elements.Assets/AnimJImporter.cs`, System.Text.Json.

```json
{
  "name": "Wave",
  "globalDuration": 2.0,
  "tracks": [
    {
      "trackType": "Curve",
      "valueType": "float3",
      "data": {
        "node": "Arm",
        "property": "Rotation",
        "keyframes": [
          {"time": 0, "value": {"x": 0, "y": 0, "z": 0}, "interpolation": "Linear"}
        ]
      }
    }
  ]
}
```

Import rules:

- Each track's properties come in the order `trackType`, `valueType`, `data`; the importer reads them positionally.
- `trackType` is `Raw`, `Discrete` or `Curve`, matched case sensitively.
- `valueType` uses the C# alias names of the [AnimX element table](https://wiki.resonite.com/AnimX#Element_types). Matrices have no JSON constructor, so AnimJ cannot carry them.
- Raw tracks carry `interval` and `keyframes` as a list of bare values (`RawAnimationTrackData<T>`). Discrete keyframes are objects with `time` and `value`. Curve keyframes add `leftTangent`, `rightTangent` and `interpolation` (`Hold`, `Linear`, `Tangent`, `CubicBezier`, case insensitive, default `Hold`).
- A vector is an object of its components (`x`, `y`, `z`, `w`; `r`, `g`, `b`, `a` for colours). A missing alpha is 1 for `color` and 255 for `color32`.
- Keyframes are inserted as the engine inserts them: at the end when the time is at or after the last key, otherwise before the first key with a greater or equal time. On a curve the first key's interpolation becomes the shared one, and the per-key list appears when a later key differs. Tangents are kept when a key's interpolation needs them.
- A `globalDuration` of 0 becomes the longest track, and a raw track counts its interval rather than its length (an engine quirk, kept so imports match).
- AnimJ holds only finite numbers: a NaN or infinity, read or written, is refused naming the track, keyframe and field. A negative keyframe time is refused on read; a negative `globalDuration` reads but cannot be written to AnimX.
