"""A glTF metallicRoughnessTexture (roughness in green, metallic in blue) as the metallic map PBS_Metallic reads: the layout
ModelImportSettings.PBS builds when it combines metallic and roughness images, a linear bitmap with metallic in RGB and
smoothness, 1 - roughness, in alpha. Images are float32 arrays of shape (height, width, 4), top row first."""
from __future__ import annotations

from dataclasses import dataclass

import numpy as np

_RED, _GREEN, _BLUE, _ALPHA = 0, 1, 2, 3


@dataclass
class GltfMetallicMapOptions:
    # glTF's factors scale the texture's channels; 1 and 1 when the material leaves them out.
    metallic_factor: float = 1.0
    roughness_factor: float = 1.0
    # What Resonite's model import makes of the texture instead (metallic-roughness-texture-misread): no metallic, and
    # smoothness from the red channel, where glTF keeps occlusion. The factors are ignored, as the import ignores them.
    match_import: bool = False


def _require_factor(factor: float, name: str) -> np.float32:
    if not 0.0 <= factor <= 1.0:
        raise ValueError(f"{name} is {factor}; glTF factors are between 0 and 1.")
    return np.float32(factor)


def from_gltf_metallic_roughness(metallic_roughness: np.ndarray, options: GltfMetallicMapOptions | None = None) -> np.ndarray:
    options = options or GltfMetallicMapOptions()
    metallic_factor = _require_factor(options.metallic_factor, "metallic_factor")
    roughness_factor = _require_factor(options.roughness_factor, "roughness_factor")
    source = np.asarray(metallic_roughness, dtype=np.float32)
    if source.ndim != 3 or source.shape[2] != 4 or source.shape[0] < 1 or source.shape[1] < 1:
        raise ValueError(f"Expected an RGBA image of shape (height, width, 4), got {source.shape}.")
    if options.match_import:
        metallic = np.zeros(source.shape[:2], np.float32)
        roughness = source[..., _RED]
    else:
        metallic = source[..., _BLUE] * metallic_factor
        roughness = source[..., _GREEN] * roughness_factor
    metallic_map = np.empty_like(source)
    metallic_map[..., _RED] = metallic
    metallic_map[..., _GREEN] = metallic
    metallic_map[..., _BLUE] = metallic
    metallic_map[..., _ALPHA] = np.float32(1) - roughness
    return metallic_map
