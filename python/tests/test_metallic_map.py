import math

import numpy as np
import pytest

from resonite_assets.textures.metallic_map import GltfMetallicMapOptions, from_gltf_metallic_roughness

f32 = np.float32


def packed():
    """Occlusion, roughness, metallic as glTF packs them; the second texel is fully rough and not metal."""
    return np.array([[[0.3, 0.6, 0.8, 1], [0.9, 1, 0, 1]]], np.float32)


def test_metallic_goes_to_rgb_and_smoothness_to_alpha():
    metallic_map = from_gltf_metallic_roughness(packed())

    assert metallic_map.reshape(-1).tolist() == [f32(0.8), f32(0.8), f32(0.8), f32(1) - f32(0.6), 0, 0, 0, 0]


def test_factors_scale_the_channels_before_smoothness_is_taken():
    metallic_map = from_gltf_metallic_roughness(packed(), GltfMetallicMapOptions(metallic_factor=0.5, roughness_factor=0.25))

    metallic = f32(0.8) * f32(0.5)
    assert metallic_map.reshape(-1).tolist() == [metallic, metallic, metallic, f32(1) - f32(0.6) * f32(0.25),
                                                 0, 0, 0, f32(1) - f32(0.25)]


def test_matching_the_import_reads_smoothness_from_red_and_drops_metallic():
    metallic_map = from_gltf_metallic_roughness(packed(), GltfMetallicMapOptions(metallic_factor=0.5, match_import=True))

    assert metallic_map.reshape(-1).tolist() == [0, 0, 0, f32(1) - f32(0.3), 0, 0, 0, f32(1) - f32(0.9)]


@pytest.mark.parametrize("factor", [1.5, -0.1, math.nan])
def test_a_factor_outside_zero_to_one_is_refused(factor):
    with pytest.raises(ValueError):
        from_gltf_metallic_roughness(packed(), GltfMetallicMapOptions(metallic_factor=factor))
    with pytest.raises(ValueError):
        from_gltf_metallic_roughness(packed(), GltfMetallicMapOptions(roughness_factor=factor))
