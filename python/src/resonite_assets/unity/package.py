from __future__ import annotations

import enum
import hashlib
import io
import os
import re
import shutil
import tarfile
import uuid
import zlib
from dataclasses import dataclass
from pathlib import Path

from ..binary import AssetFormatError
from .documents import is_text_serialized
from .guid_map import GuidMap

_GUID = re.compile(r"^[0-9a-f]{32}$")
_PATHNAME, _ASSET, _META, _PREVIEW = "pathname", "asset", "asset.meta", "preview.png"
_MEMBER_KINDS = (_PATHNAME, _ASSET, _META, _PREVIEW)
_ICON = ".icon.png"
_APPLE_DOUBLE_PREFIX = "._"
_APPLE_DOUBLE_MAGIC = b"\x00\x05\x16\x07"
_GZIP_MAGIC = b"\x1f\x8b"
_CHUNK = 1 << 16
# zlib reads a gzip header and checks the trailer (CRC-32 and length) with this window setting.
_GZIP_WINDOW_BITS = 16 + zlib.MAX_WBITS
_TRAILER_REFUSAL = ("the gzip stream does not end with the trailer of its one m"
                    "ember: it is cut short, its CRC or length is wrong, or more data follows.")
_COPY_CHUNK = 1 << 16
_YAML_MAGIC_PREFIX = len(b"%YAML") + 3


class AssetBytes(enum.Enum):
    ALL = "all"
    # Keeps only what the document reader reads, hashing and measuring the rest.
    TEXT_SERIALIZED = "text-serialized"
    NONE = "none"


@dataclass(frozen=True)
class UnityAppleDouble:
    """A macOS AppleDouble `._<member>` file, which Unity skips, measured and hashed but not kept."""
    member: str
    length: int
    sha256: str


@dataclass(frozen=True)
class UnityPackageIcon:
    """The package icon, `.icon.png` beside the GUID folders, kept as length and hash."""
    length: int
    sha256: str


@dataclass(frozen=True)
class UnityPackageEntry:
    """One GUID folder, where a project folder's entry has a pathname and a .meta but no asset."""
    guid: str
    path: str
    pathname_extra_lines: tuple
    meta: bytes | None
    has_asset: bool
    asset_length: int
    asset_sha256: str | None
    asset: bytes | None
    has_preview: bool
    apple_double: tuple = ()

    @property
    def is_folder(self) -> bool:
        return not self.has_asset

    @property
    def extension(self) -> str:
        return os.path.splitext(self.path)[1].lower()


class _Folder:
    def __init__(self):
        self.pathname: bytes | None = None
        self.meta: bytes | None = None
        self.has_asset = False
        self.has_preview = False
        self.apple_double: list[UnityAppleDouble] = []
        self.asset: bytes | None = None
        self.asset_length = 0
        self.asset_sha256: str | None = None


def _for_each_member(stream, source: str, visit) -> None:
    """Calls visit(guid, kind, file) per file in a GUID folder and visit(guid, None, None) per folder."""
    if stream.seekable():
        start = stream.tell()
        magic = stream.read(2)
        stream.seek(start)
        if magic != _GZIP_MAGIC:
            raise AssetFormatError(f"{source}: not gzip-compressed (a .unitypackage is a gzip-compressed tar).")
    member_stream = _OneGzipMember(stream)
    decompressed = io.BufferedReader(member_stream, _CHUNK)
    try:
        with tarfile.open(fileobj=decompressed, mode="r|") as tar:
            for member in tar:
                name = member.name
                if name.startswith("./"):
                    name = name[2:]
                if name in ("", ".", "./"):
                    continue
                if member.isreg() and name == _ICON:
                    visit("", _ICON, tar.extractfile(member))
                    continue
                parts = name.rstrip("/").split("/")
                guid = parts[0]
                if not _GUID.match(guid):
                    raise AssetFormatError(f"{source}: the member '{member.name}' is not under a folder named by a 32-digit lowercase hex GUID.")
                if member.isdir():
                    if len(parts) != 1:
                        raise AssetFormatError(f"{source}: the member '{member.name}' is a folder inside a GUID folder.")
                    visit(guid, None, None)
                    continue
                if not member.isreg():
                    raise AssetFormatError(f"{source}: the member '{member.name}' is a {_member_type(member)}, not a file.")
                kind = parts[1] if len(parts) == 2 else ""
                apple_double = kind.startswith(_APPLE_DOUBLE_PREFIX) and kind[len(_APPLE_DOUBLE_PREFIX):] in _MEMBER_KINDS
                if not apple_double and kind not in _MEMBER_KINDS:
                    raise AssetFormatError(f"{source}: the member '{member.name}' is not one of pathname, asset, asset.meta or preview.png in a GUID folder, or the AppleDouble file of one.")
                data = tar.extractfile(member)
                if apple_double:
                    data_bytes = data.read()
                    if not data_bytes.startswith(_APPLE_DOUBLE_MAGIC):
                        raise AssetFormatError(f"{source}: the member '{member.name}' is named as macOS AppleDouble metadata but does not begin with its magic number 00051607.")
                    data = io.BytesIO(data_bytes)
                visit(guid, kind, data)
            # tarfile takes input ending at a header as the archive's end, where other readers want the marker.
            if member_stream.cut_short:
                raise AssetFormatError(f"{source}: the archive ends inside a member.")
            # Reading on to the gzip trailer catches a package cut short after its last member.
            while decompressed.read(_CHUNK):
                pass
    except (tarfile.ReadError, EOFError, OSError, zlib.error) as error:
        if isinstance(error, AssetFormatError):
            raise
        if member_stream.cut_short:
            raise AssetFormatError(f"{source}: the archive ends inside a member.") from error
        if member_stream.more_follows:
            raise AssetFormatError(f"{source}: {_TRAILER_REFUSAL}") from error
        raise AssetFormatError(f"{source}: the archive is malformed ({error}).") from error
    if member_stream.cut_short or member_stream.more_follows:
        raise AssetFormatError(f"{source}: {_TRAILER_REFUSAL}")


class _OneGzipMember(io.RawIOBase):
    """One gzip member, where a cut or a second member ends the bytes early and sets a flag."""

    def __init__(self, compressed):
        self._compressed = compressed
        self._inflater = zlib.decompressobj(_GZIP_WINDOW_BITS)
        self.cut_short = False
        self.more_follows = False

    def readable(self) -> bool:
        return True

    def readinto(self, buffer) -> int:
        while True:
            if self._inflater.eof:
                if self._inflater.unused_data or self._compressed.read(1):
                    self.more_follows = True
                return 0
            pending = self._inflater.unconsumed_tail
            if not pending:
                pending = self._compressed.read(_CHUNK)
                if not pending:
                    self.cut_short = True
                    return 0
            inflated = self._inflater.decompress(pending, len(buffer))
            if inflated:
                buffer[:len(inflated)] = inflated
                return len(inflated)


def _member_type(member: tarfile.TarInfo) -> str:
    if member.issym():
        return "SymbolicLink"
    if member.islnk():
        return "HardLink"
    return f"type {member.type!r}"


def _pathname(data: bytes, guid: str, source: str) -> tuple[str, tuple]:
    """The project path from line one, keeping unread the two-digit flag lines older editors add after it."""
    try:
        text = data.decode("utf-8")
    except UnicodeDecodeError as error:
        raise AssetFormatError(f"{source}: the pathname of {guid} is not UTF-8.") from error
    lines = text.replace("\r\n", "\n").split("\n")
    path = lines[0].strip()
    extra = lines[1:]
    if extra and extra[-1] == "":
        extra = extra[:-1]
    if not path:
        raise AssetFormatError(f"{source}: the pathname of {guid} is empty.")
    if path.startswith("/") or "\\" in path or ":" in path or any(part in ("", ".", "..") for part in path.split("/")):
        raise AssetFormatError(f"{source}: the pathname '{path}' of {guid} is not a relative project path (absolute, a drive, a backslash, an empty, '.' or '..' part).")
    return path, tuple(extra)


def _digest(data, keep: AssetBytes) -> tuple[bytes | None, int, str]:
    digest = hashlib.sha256()
    kept: bytearray | None = None if keep == AssetBytes.NONE else bytearray()
    length = 0
    decided = keep != AssetBytes.TEXT_SERIALIZED
    while chunk := data.read(_COPY_CHUNK):
        digest.update(chunk)
        if kept is not None:
            kept.extend(chunk)
        length += len(chunk)
        if not decided and length >= _YAML_MAGIC_PREFIX:
            decided = True
            if not is_text_serialized(bytes(kept[:_YAML_MAGIC_PREFIX + 3])):
                kept = None
    if not decided and kept is not None and not is_text_serialized(bytes(kept)):
        kept = None
    return (bytes(kept) if kept is not None else None), length, digest.hexdigest()


class UnityPackage:
    def __init__(self, entries: list[UnityPackageEntry], icon: UnityPackageIcon | None = None):
        self.entries = entries
        self.icon = icon

    def entry(self, guid: str) -> UnityPackageEntry | None:
        return next((entry for entry in self.entries if entry.guid == guid), None)

    def entry_at(self, path: str) -> UnityPackageEntry | None:
        return next((entry for entry in self.entries if entry.path == path), None)

    def guid_map(self) -> GuidMap:
        return GuidMap.from_entries(self.entries)

    @staticmethod
    def read_file(path, keep: AssetBytes = AssetBytes.ALL) -> "UnityPackage":
        path = Path(path)
        with open(path, "rb") as stream:
            return UnityPackage.read(stream, keep, path.name)

    @staticmethod
    def read(stream, keep: AssetBytes = AssetBytes.ALL, source: str = "package") -> "UnityPackage":
        folders: dict[str, _Folder] = {}
        icons: list[UnityPackageIcon] = []

        def visit(guid, kind, data):
            if kind == _ICON:
                if icons:
                    raise AssetFormatError(f"{source}: the package holds two {_ICON} files.")
                _, length, sha256 = _digest(data, AssetBytes.NONE)
                icons.append(UnityPackageIcon(length, sha256))
                return
            folder = folders.setdefault(guid, _Folder())
            if kind is None:
                return
            if kind == _PATHNAME:
                folder.pathname = _once(folder.pathname, data.read(), guid, kind, source)
            elif kind == _META:
                folder.meta = _once(folder.meta, data.read(), guid, kind, source)
            elif kind == _PREVIEW:
                if folder.has_preview:
                    raise AssetFormatError(f"{source}: the folder {guid} holds two {kind} files.")
                folder.has_preview = True
            elif kind.startswith(_APPLE_DOUBLE_PREFIX):
                member = kind[len(_APPLE_DOUBLE_PREFIX):]
                if any(item.member == member for item in folder.apple_double):
                    raise AssetFormatError(f"{source}: the folder {guid} holds two {kind} files.")
                _, length, sha256 = _digest(data, AssetBytes.NONE)
                folder.apple_double.append(UnityAppleDouble(member, length, sha256))
            else:
                if folder.has_asset:
                    raise AssetFormatError(f"{source}: the folder {guid} holds two {kind} files.")
                folder.asset, folder.asset_length, folder.asset_sha256 = _digest(data, keep)
                folder.has_asset = True

        _for_each_member(stream, source, visit)
        entries = []
        guid_of_path: dict[str, str] = {}
        for guid, folder in folders.items():
            if folder.pathname is None:
                if folder.has_asset or folder.meta is not None or folder.has_preview or folder.apple_double:
                    raise AssetFormatError(f"{source}: the folder {guid} has files but no pathname, so its asset has no place in the project.")
                continue
            path, extra = _pathname(folder.pathname, guid, source)
            if path in guid_of_path:
                raise AssetFormatError(f"{source}: the folders {guid_of_path[path]} and {guid} both name the path '{path}'.")
            guid_of_path[path] = guid
            entries.append(UnityPackageEntry(guid, path, extra, folder.meta, folder.has_asset, folder.asset_length,
                                             folder.asset_sha256, folder.asset, folder.has_preview,
                                             tuple(folder.apple_double)))
        return UnityPackage(entries, icons[0] if icons else None)

    @staticmethod
    def extract(package_path, directory) -> GuidMap:
        """Writes each asset and .meta at its pathname under directory and returns their GUID map."""
        root = Path(directory).resolve()
        staging = root / (".unitypackage-staging-" + uuid.uuid4().hex)
        staging.mkdir(parents=True)
        source = Path(package_path).name
        try:
            pathnames: dict[str, str] = {}

            def visit(guid, kind, data):
                if kind == _PATHNAME:
                    pathnames[guid] = _pathname(data.read(), guid, source)[0]
                elif kind in (_ASSET, _META):
                    with open(staging / f"{guid}.{kind}", "wb") as staged:
                        shutil.copyfileobj(data, staged)

            with open(package_path, "rb") as stream:
                _for_each_member(stream, source, visit)
            written = {}
            for guid, path in pathnames.items():
                target = (root / path).resolve()
                if root not in target.parents:
                    raise AssetFormatError(f"{source}: the path '{path}' of {guid} leads outside the target directory.")
                written[guid] = path
                staged_asset = staging / f"{guid}.{_ASSET}"
                if not staged_asset.exists():
                    continue
                target.parent.mkdir(parents=True, exist_ok=True)
                os.replace(staged_asset, target)
                staged_meta = staging / f"{guid}.{_META}"
                if staged_meta.exists():
                    os.replace(staged_meta, str(target) + ".meta")
            return GuidMap(written)
        finally:
            shutil.rmtree(staging, ignore_errors=True)


def _once(existing: bytes | None, value: bytes, guid: str, kind: str, source: str) -> bytes:
    if existing is not None:
        raise AssetFormatError(f"{source}: the folder {guid} holds two {kind} files.")
    return value
