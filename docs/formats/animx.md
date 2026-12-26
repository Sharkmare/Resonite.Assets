# AnimX

The format is specified on the Resonite wiki: [AnimX](https://wiki.resonite.com/AnimX). This page lists the engine behaviour this library reproduces that the wiki does not cover. Source: `Elements.Assets/AnimX.cs` and the `Raw*`, `Discrete*`, `Curve*` `AnimationTrack.cs` classes.

- An unset global duration is written as `float.MaxValue`.
- Bezier tracks (track type 3) are refused.
- The engine has track classes for `colorX`, `decimal` and `Uri`, but the element table has no index for them, so AnimX cannot store them.
- Strings differ by track type: raw and discrete tracks write each value with `WriteNullable` (a bool, then the string when present), curve tracks write plain strings and cannot hold null.
- `CurveAnimationTrack.InsertKeyFrame` and `EnsureArrays` decide a curve track's interpolations: the first keyframe sets the one shared interpolation, a later keyframe with a different one switches the track to per-keyframe interpolations, and an interpolation that needs tangents adds the tangent arrays.
- NaN keyframe times, values, intervals and global durations are written and read back with their bits. A NaN time orders as it does in the engine: inserted before every key, and keys inserted after a trailing NaN are not sorted past it.
