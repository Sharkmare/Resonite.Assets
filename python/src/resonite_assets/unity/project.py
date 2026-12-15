from __future__ import annotations

from pathlib import Path

from ..binary import AssetFormatError
from .documents import UnityFile
from .guid_map import GuidMap

_MODEL_EXTENSIONS = {".fbx", ".obj", ".dae", ".blend", ".3ds", ".max", ".ma", ".mb", ".dxf", ".skp"}


def _extension(path: str) -> str:
    """As .NET's Path.GetExtension reads it: from the file name's last dot, a leading one included."""
    name = path.rsplit("/", 1)[-1]
    dot = name.rfind(".")
    return name[dot:].lower() if dot >= 0 else ""


class UnityProject:
    def __init__(self, guid_map: GuidMap):
        self.guid_map = guid_map
        self._asset_bytes = {}
        self._meta_bytes = {}
        self._files = {}
        self._metas = {}

    @staticmethod
    def from_packages(*packages) -> "UnityProject":
        """Packages with their text assets kept, where a GUID two packages ship keeps the first one's."""
        project = UnityProject(GuidMap.merge(package.guid_map() for package in packages))
        for package in packages:
            for entry in package.entries:
                project._asset_bytes.setdefault(entry.guid, lambda entry=entry: entry.asset)
                project._meta_bytes.setdefault(entry.guid, lambda entry=entry: entry.meta)
        return project

    @staticmethod
    def from_folder(project_directory) -> "UnityProject":
        guid_map = GuidMap.from_project(project_directory)
        project = UnityProject(guid_map)
        for guid, path in guid_map.paths.items():
            full = Path(project_directory) / path
            project._asset_bytes[guid] = lambda full=full: full.read_bytes() if full.is_file() else None
            meta = Path(str(full) + ".meta")
            project._meta_bytes[guid] = lambda meta=meta: meta.read_bytes() if meta.is_file() else None
        return project

    def path_of(self, guid: str) -> str | None:
        return self.guid_map.path_of(guid)

    def guid_at(self, path: str) -> str | None:
        return next((guid for guid, asset_path in self.guid_map.paths.items() if asset_path == path), None)

    def is_model(self, guid: str) -> bool:
        path = self.path_of(guid)
        if path is None:
            return False
        if _extension(path) in _MODEL_EXTENSIONS:
            return True
        meta = self.meta(guid)
        return meta is not None and meta.get_first("ModelImporter") is not None

    def asset(self, guid: str) -> bytes | None:
        read = self._asset_bytes.get(guid)
        return read() if read else None

    def meta(self, guid: str):
        """The asset's .meta import settings, or None when the project has none for it."""
        if guid in self._metas:
            return self._metas[guid]
        read = self._meta_bytes.get(guid)
        data = read() if read else None
        meta = None if data is None else UnityFile.read_meta(data, (self.path_of(guid) or guid) + ".meta")
        self._metas[guid] = meta
        return meta

    def read_file(self, guid: str) -> UnityFile:
        """The documents of a text-serialized asset, refused by name when the project does not hold its bytes."""
        if guid in self._files:
            return self._files[guid]
        source = self.path_of(guid) or guid
        data = self.asset(guid)
        if data is None:
            raise AssetFormatError(f"{source}: the project holds no bytes for this asset (a package read without them, or a missing file).")
        unity_file = UnityFile.read(data, source)
        self._files[guid] = unity_file
        return unity_file
