from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

from ..binary import AssetFormatError
from . import yaml
from .documents import UnityDocument, UnityFile, UnityReference

MATERIAL_CLASS_ID = 21
NO_CUSTOM_RENDER_QUEUE = -1
_INT32_MIN, _INT32_MAX = -(2 ** 31), 2 ** 31 - 1


@dataclass(frozen=True)
class UnityMaterialVector:
    """A pair of numbers kept as written, a texture's tiling or offset."""
    x: str
    y: str


@dataclass(frozen=True)
class UnityMaterialTexture:
    """A texture slot: its texture, a null reference when the slot is empty, and its tiling and offset."""
    name: str
    texture: UnityReference
    scale: UnityMaterialVector
    offset: UnityMaterialVector


@dataclass(frozen=True)
class UnityMaterialNumber:
    """A float or int property, its value kept as written."""
    name: str
    value: str


@dataclass(frozen=True)
class UnityMaterialColor:
    """A color or vector property, its four components kept as written."""
    name: str
    r: str
    g: str
    b: str
    a: str


@dataclass(frozen=True)
class UnityMaterial:
    """A Material document (class 21) and its saved properties, none interpreted."""
    name: str
    shader: UnityReference | None
    parent: UnityReference | None
    keywords: tuple
    invalid_keywords: tuple
    custom_render_queue: int
    lightmap_flags: int
    double_sided_gi: bool
    enable_instancing_variants: bool
    disabled_shader_passes: tuple
    string_tags: tuple
    textures: tuple
    floats: tuple
    ints: tuple
    colors: tuple

    @staticmethod
    def read_file(path) -> "UnityMaterial":
        return UnityMaterial.read(UnityFile.read_file(path), Path(path).name)

    @staticmethod
    def read(unity_file: UnityFile, source: str = "file") -> "UnityMaterial":
        """The one Material document of a file, such as a .mat."""
        materials = [document for document in unity_file.documents if document.class_id == MATERIAL_CLASS_ID]
        if not materials:
            raise AssetFormatError(f"{source}: holds no Material document (class 21).")
        if len(materials) > 1:
            raise AssetFormatError(f"{source}: holds {len(materials)} Material documents, expected one.")
        return UnityMaterial.from_document(materials[0], source)

    @staticmethod
    def from_document(document: UnityDocument, source: str = "file") -> "UnityMaterial":
        if document.stripped:
            raise AssetFormatError(f"{source}: the Material document is stripped, a stand-in for an object from a prefab source.")
        fields = document.fields
        saved = fields.get("m_SavedProperties")
        valid_keywords = fields.get("m_ValidKeywords")
        if valid_keywords is not None:
            keywords = _scalars(valid_keywords, "m_ValidKeywords", source)
        else:
            legacy_keywords = fields.get("m_ShaderKeywords")
            if isinstance(legacy_keywords, yaml.YamlSequence):
                keywords = _scalars(legacy_keywords, "m_ShaderKeywords", source)
            else:
                keywords = tuple(word for word in (_text(legacy_keywords, "m_ShaderKeywords", source) or "").split(" ") if word)
        return UnityMaterial(
            name=_text(fields.get("m_Name"), "m_Name", source) or "",
            shader=_reference(fields.get("m_Shader"), "m_Shader", source),
            parent=_reference(fields.get("m_Parent"), "m_Parent", source),
            keywords=keywords,
            invalid_keywords=_scalars(fields.get("m_InvalidKeywords"), "m_InvalidKeywords", source),
            custom_render_queue=_integer(fields.get("m_CustomRenderQueue"), "m_CustomRenderQueue", NO_CUSTOM_RENDER_QUEUE, source),
            lightmap_flags=_integer(fields.get("m_LightmapFlags"), "m_LightmapFlags", 0, source),
            double_sided_gi=_flag(fields.get("m_DoubleSidedGI"), "m_DoubleSidedGI", source),
            enable_instancing_variants=_flag(fields.get("m_EnableInstancingVariants"), "m_EnableInstancingVariants", source),
            disabled_shader_passes=_scalars(fields.get("disabledShaderPasses"), "disabledShaderPasses", source),
            string_tags=_string_tag_map(fields.get("stringTagMap"), source),
            textures=tuple(_texture(name, value, source) for name, value in _section(saved, "m_TexEnvs", source)),
            floats=tuple(_number(name, value, source) for name, value in _section(saved, "m_Floats", source)),
            ints=tuple(_number(name, value, source) for name, value in _section(saved, "m_Ints", source)),
            colors=tuple(_color(name, value, source) for name, value in _section(saved, "m_Colors", source)),
        )


def _section(saved, section: str, source: str) -> list:
    """One-key mappings, first and second pairs, or Unity 4 data entries."""
    node = saved.get(section) if saved is not None else None
    refusal = AssetFormatError(f"{source}: m_SavedProperties.{section} is neither a list of one-key mappings or first and second pairs, nor Unity 4's repeated data entries.")
    entries = []
    if node is None or (isinstance(node, yaml.YamlScalar) and node.value == ""):
        return entries
    if isinstance(node, yaml.YamlSequence):
        for item in node.items:
            if isinstance(item, yaml.YamlMapping) and len(item.entries) == 1:
                entries.append(item.entries[0])
                continue
            first = item.get("first") if isinstance(item, yaml.YamlMapping) and len(item.entries) == 2 else None
            name = first.get("name") if first is not None else None
            second = item.get("second") if first is not None else None
            if not isinstance(name, yaml.YamlScalar) or second is None:
                raise refusal
            entries.append((name.value, second))
        return entries
    if isinstance(node, yaml.YamlMapping):
        for key, value in node.entries:
            first = value.get("first")
            name = first.get("name") if first is not None else None
            second = value.get("second")
            if key != "data" or not isinstance(name, yaml.YamlScalar) or second is None:
                raise refusal
            entries.append((name.value, second))
        return entries
    raise refusal


def _texture(name: str, value, source: str) -> UnityMaterialTexture:
    refusal = AssetFormatError(f"{source}: the texture slot '{name}' lacks m_Texture as a reference, or m_Scale or m_Offset as two numbers.")
    texture = UnityReference.of(value.get("m_Texture"))
    if texture is None:
        raise refusal
    return UnityMaterialTexture(name, texture, _vector(value.get("m_Scale"), refusal), _vector(value.get("m_Offset"), refusal))


def _vector(node, refusal: AssetFormatError) -> UnityMaterialVector:
    x = node.get("x") if node is not None else None
    y = node.get("y") if node is not None else None
    if not isinstance(x, yaml.YamlScalar) or not isinstance(y, yaml.YamlScalar):
        raise refusal
    return UnityMaterialVector(x.value, y.value)


def _number(name: str, value, source: str) -> UnityMaterialNumber:
    if not isinstance(value, yaml.YamlScalar):
        raise AssetFormatError(f"{source}: the value of '{name}' is not a scalar.")
    return UnityMaterialNumber(name, value.value)


def _color(name: str, value, source: str) -> UnityMaterialColor:
    parts = [value.get(channel) for channel in "rgba"]
    if not all(isinstance(part, yaml.YamlScalar) for part in parts):
        raise AssetFormatError(f"{source}: the color '{name}' lacks r, g, b or a.")
    return UnityMaterialColor(name, *(part.value for part in parts))


def _text(node, field: str, source: str) -> str | None:
    if node is None:
        return None
    if not isinstance(node, yaml.YamlScalar):
        raise AssetFormatError(f"{source}: {field} is not text.")
    return node.value


def _reference(node, field: str, source: str) -> UnityReference | None:
    if node is None:
        return None
    reference = UnityReference.of(node)
    if reference is None:
        raise AssetFormatError(f"{source}: {field} is not a reference.")
    return reference


def _integer(node, field: str, absent: int, source: str) -> int:
    if node is None:
        return absent
    text = node.value if isinstance(node, yaml.YamlScalar) else None
    digits = text[1:] if text and text[0] in "+-" else text
    if not digits or not digits.isascii() or not digits.isdigit() or not _INT32_MIN <= int(text) <= _INT32_MAX:
        raise AssetFormatError(f"{source}: {field} is not an integer.")
    return int(text)


def _flag(node, field: str, source: str) -> bool:
    value = _integer(node, field, 0, source)
    if value not in (0, 1):
        raise AssetFormatError(f"{source}: {field} is not 0 or 1.")
    return value == 1


def _scalars(node, field: str, source: str) -> tuple:
    if node is None or (isinstance(node, yaml.YamlScalar) and node.value == ""):
        return ()
    if isinstance(node, yaml.YamlSequence) and all(isinstance(item, yaml.YamlScalar) for item in node.items):
        return tuple(item.value for item in node.items)
    raise AssetFormatError(f"{source}: {field} is not a list of text.")


def _string_tag_map(node, source: str) -> tuple:
    if node is None or (isinstance(node, yaml.YamlScalar) and node.value == ""):
        return ()
    if isinstance(node, yaml.YamlMapping) and all(isinstance(value, yaml.YamlScalar) for _, value in node.entries):
        return tuple((key, value.value) for key, value in node.entries)
    raise AssetFormatError(f"{source}: stringTagMap is not a mapping of text.")
