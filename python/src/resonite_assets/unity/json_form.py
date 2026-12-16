from __future__ import annotations

import hashlib

from . import yaml

REPEATED_KEYS_FORM = "$entries"


def node(value: yaml.YamlNode):
    if isinstance(value, yaml.YamlScalar):
        return value.value
    if isinstance(value, yaml.YamlSequence):
        return [node(item) for item in value.items]
    if value.has_repeated_keys:
        return {REPEATED_KEYS_FORM: [[key, node(item)] for key, item in value.entries]}
    return {key: node(item) for key, item in value.entries}


def documents(unity_file) -> list:
    return [{"class_id": document.class_id, "file_id": str(document.file_id), "stripped": document.stripped,
             "type": document.type_name, "fields": node(document.fields)} for document in unity_file.documents]


def package(unity_package) -> dict:
    icon = unity_package.icon
    return {"icon": None if icon is None else {"length": icon.length, "sha256": icon.sha256}, "entries": [{
        "guid": entry.guid,
        "path": entry.path,
        "pathname_extra_lines": list(entry.pathname_extra_lines),
        "meta_sha256": hashlib.sha256(entry.meta).hexdigest() if entry.meta is not None else None,
        "asset_length": entry.asset_length if entry.has_asset else None,
        "asset_sha256": entry.asset_sha256,
        "preview": entry.has_preview,
        "apple_double": [{"member": item.member, "length": item.length, "sha256": item.sha256}
                         for item in entry.apple_double],
    } for entry in unity_package.entries]}
