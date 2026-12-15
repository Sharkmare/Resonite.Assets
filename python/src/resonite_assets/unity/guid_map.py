from __future__ import annotations

import os
import re
from pathlib import Path

_GUID_LINE = re.compile(r"^guid:\s*([0-9a-f]{32})\s*$", re.M)
_META_SUFFIX = ".meta"
# A .meta file states its guid in its first lines, so reading more of a large one gains nothing.
_META_HEAD_BYTES = 512
_PROJECT_ROOTS = ("Assets", "Packages")


class GuidMap:
    def __init__(self, paths: dict[str, str], duplicates: list | None = None):
        self.paths = dict(paths)
        # A GUID met twice while the map was built: (guid, the path kept, the one left out).
        self.duplicates = list(duplicates or [])

    def path_of(self, guid: str) -> str | None:
        return self.paths.get(guid)

    @staticmethod
    def from_entries(entries) -> "GuidMap":
        return GuidMap({entry.guid: entry.path for entry in entries})

    @staticmethod
    def merge(maps) -> "GuidMap":
        """Several packages in one project, where a GUID two packages ship keeps the first one's path."""
        merged, duplicates = {}, []
        for guid_map in maps:
            for guid, path in guid_map.paths.items():
                if guid not in merged:
                    merged[guid] = path
                elif merged[guid] != path:
                    duplicates.append((guid, merged[guid], path))
        return GuidMap(merged, duplicates)

    @staticmethod
    def from_project(project_directory) -> "GuidMap":
        """Every .meta under Assets and Packages in ordinal order, so a shared GUID keeps the first."""
        project = Path(project_directory).resolve()
        if not (project / "Assets").is_dir():
            raise FileNotFoundError(f"{project_directory} is not a Unity project: it has no Assets folder.")
        paths, duplicates = {}, []
        for root in _PROJECT_ROOTS:
            root_directory = project / root
            if not root_directory.is_dir():
                continue
            metas = []
            for folder, _folders, files in os.walk(root_directory):
                for name in files:
                    if name.endswith(_META_SUFFIX):
                        metas.append(os.path.relpath(os.path.join(folder, name), project).replace("\\", "/"))
            for meta in sorted(metas, key=_ordinal):
                guid = _guid_of(project / meta)
                if guid is None:
                    continue
                asset = meta[:-len(_META_SUFFIX)]
                if guid in paths:
                    duplicates.append((guid, paths[guid], asset))
                else:
                    paths[guid] = asset
        return GuidMap(paths, duplicates)


def _ordinal(text: str) -> list[int]:
    """.NET's ordinal string order: by UTF-16 code unit."""
    encoded = text.encode("utf-16-le")
    return [int.from_bytes(encoded[index:index + 2], "little") for index in range(0, len(encoded), 2)]


def _guid_of(meta_file: Path) -> str | None:
    with open(meta_file, "rb") as stream:
        head = stream.read(_META_HEAD_BYTES)
    found = _GUID_LINE.search(head.decode("utf-8", errors="replace").replace("\r\n", "\n"))
    return found.group(1) if found else None
