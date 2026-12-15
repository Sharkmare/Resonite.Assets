from __future__ import annotations

import re
from dataclasses import dataclass

from ..binary import AssetFormatError
from . import yaml

TAG_DIRECTIVE = "%TAG !u! tag:unity3d.com,2011:"
_DOCUMENT_HEADER = re.compile(r"^--- !u!([0-9]+) &(-?[0-9]+)( stripped)?$")
_BOM = b"\xef\xbb\xbf"
_INT64_MIN, _INT64_MAX = -(1 << 63), (1 << 63) - 1
_INT32_MAX = (1 << 31) - 1


@dataclass(frozen=True)
class UnityReference:
    """`{fileID: N}` here or `{fileID, guid, type}` elsewhere, type 2 serialized, 3 imported, 0 built-in."""
    file_id: int
    guid: str | None
    type: int | None

    @property
    def is_null(self) -> bool:
        return self.file_id == 0 and self.guid is None

    @property
    def is_local(self) -> bool:
        return self.guid is None

    @staticmethod
    def of(node: yaml.YamlNode | None) -> "UnityReference | None":
        if not isinstance(node, yaml.YamlMapping):
            return None
        file_id = node.get_first("fileID")
        if file_id is None or file_id.text is None:
            return None
        parsed = _parse_int64(file_id.text)
        if parsed is None:
            return None
        guid = node.get_first("guid")
        guid_text = guid.text if guid is not None else None
        type_node = node.get_first("type")
        type_text = type_node.text if type_node is not None else None
        parsed_type = int(type_text) if type_text and type_text.isascii() and type_text.isdigit() and int(type_text) <= _INT32_MAX else None
        return UnityReference(parsed, guid_text or None, parsed_type)


def _parse_int64(text: str) -> int | None:
    body = text[1:] if text[:1] in "+-" else text
    if not body or not body.isascii() or not body.isdigit():
        return None
    value = int(text)
    return value if _INT64_MIN <= value <= _INT64_MAX else None


@dataclass(frozen=True)
class UnityDocument:
    """One `--- !u!<class> &<fileID>` document, stripped when it stands in for a prefab source's object."""
    class_id: int
    file_id: int
    stripped: bool
    type_name: str
    fields: yaml.YamlNode
    line_number: int

    def __getitem__(self, key: str) -> yaml.YamlNode | None:
        return self.fields[key]


def _strip_bom(data: bytes) -> bytes:
    return data[3:] if data.startswith(_BOM) else data


def is_text_serialized(data: bytes) -> bool:
    return _strip_bom(data).startswith(b"%YAML")


def _text(data: bytes, source: str) -> str:
    try:
        return _strip_bom(data).decode("utf-8").replace("\r\n", "\n")
    except UnicodeDecodeError as error:
        raise AssetFormatError(f"{source} is not UTF-8: {error}") from error


class UnityFile:
    def __init__(self, documents: list[UnityDocument]):
        self.documents = documents

    def document(self, file_id: int) -> UnityDocument | None:
        return next((document for document in self.documents if document.file_id == file_id), None)

    @staticmethod
    def read_file(path) -> "UnityFile":
        from pathlib import Path
        path = Path(path)
        return UnityFile.read(path.read_bytes(), path.name)

    @staticmethod
    def read(data: bytes, source: str = "file") -> "UnityFile":
        if not is_text_serialized(data):
            raise AssetFormatError(f"{source} is not a text-serialized Unity file (it does not start with %YAML); a binary SerializedFile is not read.")
        lines = _text(data, source).split("\n")
        index = 0
        saw_tag = False
        while index < len(lines) and not lines[index].startswith("---"):
            directive = lines[index].rstrip(" ")
            if not directive or directive.startswith("#") or directive.startswith("%YAML 1."):
                index += 1
                continue
            if directive == TAG_DIRECTIVE:
                saw_tag = True
                index += 1
                continue
            raise yaml.refuse(source, index + 1, f"the directive '{directive}', where Unity writes only %YAML and its %TAG !u!")
        if not saw_tag and index < len(lines):
            raise yaml.refuse(source, index + 1, f"a document before the '{TAG_DIRECTIVE}' directive")

        documents: list[UnityDocument] = []
        file_ids: set[int] = set()
        while index < len(lines):
            header_line = index
            header = _DOCUMENT_HEADER.match(lines[index].rstrip(" "))
            if header is None:
                raise yaml.refuse(source, index + 1, f"'{lines[index]}' is not a '--- !u!<class> &<fileID>' document header")
            index += 1
            body_start = index
            while index < len(lines) and not lines[index].startswith("---"):
                if lines[index].startswith("..."):
                    raise yaml.refuse(source, index + 1, "a document end marker ('...'), which Unity does not write")
                index += 1
            class_id = int(header.group(1))
            file_id = _parse_int64(header.group(2))
            if class_id > _INT32_MAX or file_id is None:
                raise yaml.refuse(source, header_line + 1, "a class id or fileID out of range")
            if file_id in file_ids:
                raise yaml.refuse(source, header_line + 1, f"the fileID {file_id} is given to two documents")
            file_ids.add(file_id)
            node = yaml.parse("\n".join(lines[body_start:index]), source, body_start + 1)
            if isinstance(node, yaml.YamlMapping) and len(node.entries) == 1:
                type_name, fields = node.entries[0]
            elif isinstance(node, yaml.YamlScalar) and node.value == "":
                type_name, fields = "", yaml.YamlMapping(())
            else:
                raise yaml.refuse(source, body_start + 1, "a document whose body is not one 'TypeName:' mapping")
            if isinstance(fields, yaml.YamlScalar) and fields.value == "":
                fields = yaml.YamlMapping(())
            documents.append(UnityDocument(class_id, file_id, header.group(3) is not None, type_name, fields, header_line + 1))
        return UnityFile(documents)

    @staticmethod
    def read_meta(data: bytes, source: str = "meta") -> yaml.YamlMapping:
        """A .meta file: one mapping with no document header."""
        node = yaml.parse(_text(data, source), source)
        if not isinstance(node, yaml.YamlMapping):
            raise AssetFormatError(f"{source} is not a mapping of import settings.")
        return node
