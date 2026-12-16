from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

from ..binary import AssetFormatError
from . import yaml
from .documents import UnityFile

SECTION_NAME = "TextureImporter"
_SETTING_FIELDS = (
    ("texture_type", ("textureType",)), ("texture_shape", ("textureShape",)), ("alpha_usage", ("alphaUsage",)),
    ("alpha_is_transparency", ("alphaIsTransparency",)), ("is_readable", ("isReadable",)), ("npot_scale", ("nPOTScale",)),
    ("streaming_mipmaps", ("streamingMipmaps",)), ("single_channel_component", ("singleChannelComponent",)),
    ("gray_scale_to_alpha", ("grayScaleToAlpha",)), ("generate_cubemap", ("generateCubemap",)),
    ("max_texture_size", ("maxTextureSize",)), ("texture_format", ("textureFormat",)),
    ("compression_quality", ("compressionQuality",)),
)
_MIPMAP_FIELDS = (
    ("enable", ("mipmaps", "enableMipMap")), ("mode", ("mipmaps", "mipMapMode")), ("srgb", ("mipmaps", "sRGBTexture")),
    ("linear", ("mipmaps", "linearTexture")), ("preserve_coverage", ("mipmaps", "mipMapsPreserveCoverage")),
    ("alpha_test_reference_value", ("mipmaps", "alphaTestReferenceValue")), ("fade_out", ("mipmaps", "fadeOut")),
    ("border", ("mipmaps", "borderMipMap")),
)
_SAMPLER_FIELDS = (
    ("filter_mode", ("textureSettings", "filterMode")), ("aniso", ("textureSettings", "aniso")),
    ("mip_bias", ("textureSettings", "mipBias")), ("wrap_mode", ("textureSettings", "wrapMode")),
    ("wrap_u", ("textureSettings", "wrapU")), ("wrap_v", ("textureSettings", "wrapV")),
    ("wrap_w", ("textureSettings", "wrapW")),
)
_NORMAL_MAP_FIELDS = (
    ("convert_to_normal_map", ("bumpmap", "convertToNormalMap")), ("height_scale", ("bumpmap", "heightScale")),
    ("normal_map_filter", ("bumpmap", "normalMapFilter")), ("flip_green_channel", ("bumpmap", "flipGreenChannel")),
)
_SPRITE_FIELDS = (
    ("mode", ("spriteMode",)), ("pixels_to_units", ("spritePixelsToUnits",)), ("mesh_type", ("spriteMeshType",)),
    ("extrude", ("spriteExtrude",)), ("generate_fallback_physics_shape", ("spriteGenerateFallbackPhysicsShape",)),
    ("pivot_x", ("spritePivot", "x")), ("pivot_y", ("spritePivot", "y")),
    ("border_x", ("spriteBorder", "x")), ("border_y", ("spriteBorder", "y")),
    ("border_z", ("spriteBorder", "z")), ("border_w", ("spriteBorder", "w")),
)
_PLATFORM_FIELDS = (
    ("build_target", ("buildTarget",)), ("max_texture_size", ("maxTextureSize",)), ("texture_format", ("textureFormat",)),
    ("texture_compression", ("textureCompression",)), ("compression_quality", ("compressionQuality",)),
    ("crunched_compression", ("crunchedCompression",)), ("overridden", ("overridden",)),
    ("resize_algorithm", ("resizeAlgorithm",)),
)


@dataclass(frozen=True)
class UnityTextureImporter:
    """The TextureImporter settings of a .meta as written, None where its Unity version lacks one."""
    guid: str
    serialized_version: str | None
    settings: tuple
    mipmaps: tuple
    sampler: tuple
    normal_map: tuple
    sprite: tuple
    platforms: tuple

    @staticmethod
    def read_file(path) -> "UnityTextureImporter":
        name = Path(path).name
        return UnityTextureImporter.read(UnityFile.read_meta(Path(path).read_bytes(), name), name)

    @staticmethod
    def read(meta: yaml.YamlNode, source: str = "meta") -> "UnityTextureImporter":
        """The importer of a .meta tree as `UnityFile.read_meta` returns it."""
        importer = meta.get(SECTION_NAME)
        if not isinstance(importer, yaml.YamlMapping):
            raise AssetFormatError(f"{source}: holds no {SECTION_NAME} section.")
        guid = meta.get("guid")
        if not isinstance(guid, yaml.YamlScalar) or not guid.value:
            raise AssetFormatError(f"{source}: holds no guid.")
        return UnityTextureImporter(
            guid=guid.value,
            serialized_version=_value(importer, ("serializedVersion",), source),
            settings=_fields(importer, _SETTING_FIELDS, source),
            mipmaps=_fields(importer, _MIPMAP_FIELDS, source),
            sampler=_fields(importer, _SAMPLER_FIELDS, source),
            normal_map=_fields(importer, _NORMAL_MAP_FIELDS, source),
            sprite=_fields(importer, _SPRITE_FIELDS, source),
            platforms=_platforms(importer.get("platformSettings"), source),
        )


def _fields(scope, schema, source: str) -> tuple:
    return tuple((name, _value(scope, path, source)) for name, path in schema)


def _value(scope, path: tuple, source: str) -> str | None:
    node = scope
    for index, key in enumerate(path):
        node = node.get(key)
        if node is None:
            return None
        if index < len(path) - 1 and not isinstance(node, yaml.YamlMapping):
            raise AssetFormatError(f"{source}: {SECTION_NAME}.{'.'.join(path[:index + 1])} is not a mapping.")
    if not isinstance(node, yaml.YamlScalar):
        raise AssetFormatError(f"{source}: {SECTION_NAME}.{'.'.join(path)} is not a scalar.")
    return node.value


def _platforms(node, source: str) -> tuple:
    if node is None or (isinstance(node, yaml.YamlScalar) and node.value == ""):
        return ()
    if isinstance(node, yaml.YamlSequence) and all(isinstance(item, yaml.YamlMapping) for item in node.items):
        return tuple(_fields(item, _PLATFORM_FIELDS, source) for item in node.items)
    raise AssetFormatError(f"{source}: {SECTION_NAME}.platformSettings is not a list of mappings.")
