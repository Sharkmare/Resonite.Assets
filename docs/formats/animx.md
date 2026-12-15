# AnimX

The format is specified on the Resonite wiki: [AnimX](https://wiki.resonite.com/AnimX). This page lists the engine behaviour this library reproduces that the wiki does not cover. Source: `Elements.Assets/AnimX.cs` and the `Raw*`, `Discrete*`, `Curve*` `AnimationTrack.cs` classes.

- An unset global duration is written as `float.MaxValue`.
- Bezier tracks (track type 3) are refused.
- The engine has track classes for `colorX`, `decimal` and `Uri`, but the element table has no index for them, so AnimX cannot store them.
- Strings differ by track type: raw and discrete tracks write each value with `WriteNullable` (a bool, then the string when present), curve tracks write plain strings and cannot hold null.
