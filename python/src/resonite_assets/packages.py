from __future__ import annotations

import copy
import datetime as dt
import hashlib
import io
import os
import shutil
import uuid
import zipfile
import zlib
from pathlib import Path, PurePosixPath

from . import datatrees, jsontext
from .binary import AssetFormatError
from .datatrees import DataTreeCompression

ASSET_SCHEME = "packdb"
MAIN_RECORD_ID = "R-Main"
ASSETS_FOLDER = "Assets"
VARIANTS_FOLDER = "Variants"
METADATA_FOLDER = "Metadata"
RECORD_EXTENSION = ".record"
METADATA_KINDS = ("bitmap", "cubemap", "volume", "mesh", "shader", "gaussianSplat")
MAIN_TREE_FILE = "R-Main.tree.json"


def asset_url(signature: str) -> str:
    return f"{ASSET_SCHEME}:///{signature}"


# RecordPackage.GetAssetSignature: the first path segment without its extension.
def signature_from_url(url: str) -> str | None:
    prefix = ASSET_SCHEME + ":///"
    if not url.startswith(prefix):
        raise AssetFormatError(f"'{url}' is not a package asset url.")
    tail = url[len(prefix):]
    return PurePosixPath(tail.split("/")[0]).stem if tail else None


# SkyFrost AssetUtil.GenerateHashSignature: lower-case hex SHA-256 of the bytes.
def signature(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _stem(name: str) -> str:
    return PurePosixPath(name).stem


# Numbers keep their text, as JsonNode does, so an unpacked record writes back unchanged.
def _parse_json_object(raw: bytes, what: str) -> dict:
    try:
        parsed = jsontext.loads_nodes(raw)
    except AssetFormatError as error:
        raise AssetFormatError(f"{what} is not valid JSON: {error}") from error
    if not isinstance(parsed, dict):
        raise AssetFormatError(f"{what} is not a JSON object.")
    return parsed


class ResonitePackage:
    def __init__(self, source: str | Path | bytes | io.IOBase) -> None:
        if isinstance(source, (bytes, bytearray)):
            source = io.BytesIO(source)
        try:
            self._archive = zipfile.ZipFile(source)
        except zipfile.BadZipFile as error:
            raise AssetFormatError(f"Not a package: {error}") from error
        self._records: dict[str, zipfile.ZipInfo] = {}
        self._assets: dict[str, zipfile.ZipInfo] = {}
        self._metadata: dict[str, tuple[str, zipfile.ZipInfo]] = {}
        self._variants: dict[str, dict[str, zipfile.ZipInfo]] = {}
        for entry in self._archive.infolist():
            self._index(entry)

    def __enter__(self) -> ResonitePackage:
        return self

    def __exit__(self, *exception) -> None:
        self.close()

    def close(self) -> None:
        self._archive.close()

    # zipfile cuts an entry at its declared length, so one byte more is asked for to see an overrun.
    def _read(self, entry: zipfile.ZipInfo) -> bytes:
        refusal = f"Entry {entry.filename} does not hold the {entry.file_size} bytes the central directory says."
        archive_length = self._archive.fp.seek(0, io.SEEK_END)
        if entry.header_offset + entry.compress_size > archive_length:
            raise AssetFormatError(f"Entry {entry.filename} runs past the end of the archive.")
        probe = copy.copy(entry)
        probe.file_size = entry.file_size + 1
        data = bytearray()
        try:
            with self._archive.open(probe) as stream:
                while len(data) <= entry.file_size and (chunk := stream.read(1 << 16)):
                    data += chunk
        except (zipfile.BadZipFile, zlib.error, EOFError) as error:
            raise AssetFormatError(f"{refusal} {error}") from error
        if len(data) != entry.file_size:
            raise AssetFormatError(refusal)
        return bytes(data)

    # RecordPackage.Decode matches folders case-insensitively and ignores anything else in the archive.
    def _index(self, entry: zipfile.ZipInfo) -> None:
        name = entry.filename
        if name.endswith("/"):
            return
        if name.lower().endswith(RECORD_EXTENSION):
            self._records[_stem(PurePosixPath(name).name)] = entry
            return
        parts = name.split("/")
        folder = parts[0].lower()
        if len(parts) == 2 and folder == ASSETS_FOLDER.lower():
            self._assets[_stem(parts[1]).lower()] = entry
        elif len(parts) == 3 and folder == VARIANTS_FOLDER.lower():
            self._variants.setdefault(parts[1], {})[parts[2]] = entry
        elif len(parts) == 2 and folder == METADATA_FOLDER.lower():
            self._metadata[_stem(parts[1])] = (PurePosixPath(parts[1]).suffix.lstrip("."), entry)

    @property
    def record_ids(self) -> list[str]:
        return list(self._records)

    @property
    def asset_signatures(self) -> list[str]:
        return [_stem(PurePosixPath(entry.filename).name) for entry in self._assets.values()]

    @property
    def metadata_signatures(self) -> list[str]:
        return list(self._metadata)

    @property
    def variant_signatures(self) -> list[str]:
        return list(self._variants)

    def read_record(self, record_id: str = MAIN_RECORD_ID) -> dict:
        if record_id not in self._records:
            raise AssetFormatError(f"The package has no {record_id}{RECORD_EXTENSION}.")
        return _parse_json_object(self._read(self._records[record_id]), record_id)

    def main_asset_signature(self) -> str:
        url = self.read_record().get("assetUri")
        if not isinstance(url, str):
            raise AssetFormatError("The main record has no assetUri.")
        found = signature_from_url(url)
        if found is None:
            raise AssetFormatError("The main record's assetUri names no asset.")
        return found

    def read_main_tree(self) -> dict:
        return datatrees.read(self.read_asset(self.main_asset_signature()))

    def has_asset(self, asset_signature: str) -> bool:
        return asset_signature.lower() in self._assets

    def read_asset(self, asset_signature: str) -> bytes:
        if not self.has_asset(asset_signature):
            raise AssetFormatError(f"The package has no asset {asset_signature}.")
        return self._read(self._assets[asset_signature.lower()])

    def read_metadata(self, asset_signature: str) -> tuple[str, dict] | None:
        if asset_signature not in self._metadata:
            return None
        kind, entry = self._metadata[asset_signature]
        return kind, _parse_json_object(self._read(entry), f"Metadata for {asset_signature}")

    def variants_of(self, asset_signature: str) -> list[str]:
        return list(self._variants.get(asset_signature, {}))

    def read_variant(self, asset_signature: str, identifier: str) -> bytes:
        return self._read(self._variants[asset_signature][identifier])


# JsonNode.ToJsonString with the default encoder, which escapes everything outside printable ASCII.
def _compact_json(value) -> bytes:
    return jsontext.dumps(value, indented=False, escaping=jsontext.Escaping.DEFAULT).encode("utf-8")


# Writes like FrooxEngine.PackageCreator: assets stored, records and metadata deflated.
class ResonitePackageWriter:
    def __init__(self, target: str | Path | io.IOBase) -> None:
        self._archive = zipfile.ZipFile(target, "w")
        self._assets: set[str] = set()
        self._metadata: set[str] = set()
        self._records: set[str] = set()
        # Assets written before the main tree, with sizes in write order, for the main record.
        self.asset_manifest: list[tuple[str, int]] = []

    def __enter__(self) -> ResonitePackageWriter:
        return self

    def __exit__(self, *exception) -> None:
        self.close()

    def close(self) -> None:
        self._archive.close()

    def _write_entry(self, name: str, data: bytes, compression: int) -> None:
        self._archive.writestr(zipfile.ZipInfo(name, date_time=_now_for_zip()), data, compress_type=compression)

    def write_asset(self, data: bytes) -> str:
        asset_signature = signature(data)
        if asset_signature not in self._assets:
            self._assets.add(asset_signature)
            self._write_entry(f"{ASSETS_FOLDER}/{asset_signature}", data, zipfile.ZIP_STORED)
            self.asset_manifest.append((asset_signature, len(data)))
        return asset_signature

    def write_metadata(self, asset_signature: str, kind: str, metadata: dict) -> None:
        if kind not in METADATA_KINDS:
            raise ValueError(f"'{kind}' is not a metadata kind.")
        if asset_signature in self._metadata:
            raise ValueError(f"Metadata for asset {asset_signature} has already been added.")
        self._metadata.add(asset_signature)
        self._write_entry(f"{METADATA_FOLDER}/{asset_signature}.{kind}", _compact_json(metadata), zipfile.ZIP_DEFLATED)

    def write_variant(self, asset_signature: str, identifier: str, data: bytes) -> None:
        self._write_entry(f"{VARIANTS_FOLDER}/{asset_signature}/{identifier}", data, zipfile.ZIP_STORED)

    def write_record(self, record: dict) -> None:
        record_id = record.get("id")
        if not isinstance(record_id, str):
            raise ValueError("A record needs an id.")
        if record_id in self._records:
            raise ValueError(f"Record {record_id} has already been written.")
        self._records.add(record_id)
        self._write_entry(record_id + RECORD_EXTENSION, _compact_json(record), zipfile.ZIP_DEFLATED)

    def write_main_object(self, tree: dict, record: dict | str, timestamp: dt.datetime | None = None) -> str:
        if isinstance(record, str):
            record = create_object_record(record, timestamp or dt.datetime.now(dt.timezone.utc))
        # PackageCreator.BuildPackage stores the tree as Brotli FrDT.
        return self.write_main_asset(datatrees.to_bytes(tree, DataTreeCompression.BROTLI), record)

    # PackageCreator.BuildPackage writes the main tree last and leaves it out of the manifest.
    def write_main_asset(self, data: bytes, record: dict) -> str:
        asset_signature = signature(data)
        if asset_signature not in self._assets:
            self._assets.add(asset_signature)
            self._write_entry(f"{ASSETS_FOLDER}/{asset_signature}", data, zipfile.ZIP_STORED)
        record["id"] = MAIN_RECORD_ID
        record["assetUri"] = asset_url(asset_signature)
        record["assetManifest"] = [{"hash": hashed, "bytes": size} for hashed, size in self.asset_manifest]
        self.write_record(record)
        return asset_signature


def _now_for_zip() -> tuple:
    return dt.datetime.now().timetuple()[:6]


# DateTime.ToString("O") of a UTC time, as SkyFrost's Record serializes its timestamps.
def _round_trip_time(moment: dt.datetime) -> str:
    moment = moment.astimezone(dt.timezone.utc)
    return f"{moment:%Y-%m-%dT%H:%M:%S}.{moment.microsecond:06d}0Z"


# The fields SkyFrost's Record serializes, as an engine-written R-Main.record carries them.
def create_object_record(name: str, timestamp: dt.datetime) -> dict:
    time = _round_trip_time(timestamp)
    return {
        "id": MAIN_RECORD_ID,
        "ownerId": None,
        "assetUri": None,
        "version": {"globalVersion": 0, "localVersion": 0, "lastModifyingUserId": None, "lastModifyingMachineId": None},
        "name": name,
        "description": None,
        "recordType": "object",
        "ownerName": None,
        "tags": None,
        "path": None,
        "thumbnailUri": None,
        "lastModificationTime": time,
        "creationTime": time,
        "firstPublishTime": None,
        "isDeleted": False,
        "isPublic": False,
        "isForPatrons": False,
        "isListed": False,
        "isReadOnly": False,
        "visits": 0,
        "rating": 0,
        "randomOrder": 0,
        "submissions": None,
        "assetManifest": [],
        "migrationMetadata": None,
    }


def extract(package: ResonitePackage, folder: str | Path) -> None:
    target = Path(folder).resolve()
    existed = target.is_dir()
    # Inside an existing target, so the staged files are on its volume.
    staging_parent = target if existed else target.parent
    staging_parent.mkdir(parents=True, exist_ok=True)
    staging = staging_parent / f".extract-{uuid.uuid4().hex}"
    try:
        _extract_into(package, staging)
        if existed:
            for file in [path for path in staging.rglob("*") if path.is_file()]:
                moved = target / file.relative_to(staging)
                moved.parent.mkdir(parents=True, exist_ok=True)
                os.replace(file, moved)
        else:
            os.rename(staging, target)
    finally:
        shutil.rmtree(staging, ignore_errors=True)


def _extract_into(package: ResonitePackage, folder: Path) -> None:
    folder.mkdir()
    for record_id in package.record_ids:
        _write_json(folder / (record_id + RECORD_EXTENSION), package.read_record(record_id))
    for asset_signature in package.asset_signatures:
        _write_file(folder / ASSETS_FOLDER / asset_signature, package.read_asset(asset_signature))
    for asset_signature in package.metadata_signatures:
        kind, metadata = package.read_metadata(asset_signature)
        _write_json(folder / METADATA_FOLDER / f"{asset_signature}.{kind}", metadata)
    for asset_signature in package.variant_signatures:
        for identifier in package.variants_of(asset_signature):
            _write_file(folder / VARIANTS_FOLDER / asset_signature / identifier, package.read_variant(asset_signature, identifier))
    if MAIN_RECORD_ID in package.record_ids:
        datatrees.json_write_file(folder / MAIN_TREE_FILE, package.read_main_tree())


def pack(folder: str | Path, target: str | Path | io.IOBase) -> None:
    folder = Path(folder)
    main_record = _read_json(folder / (MAIN_RECORD_ID + RECORD_EXTENSION))
    main_url = main_record.get("assetUri")
    old_main_signature = signature_from_url(main_url) if isinstance(main_url, str) else None
    tree_path = folder / MAIN_TREE_FILE

    with ResonitePackageWriter(target) as writer:
        for asset_path in _assets_in_pack_order(folder, main_record):
            if asset_path.name == old_main_signature:
                continue
            data = asset_path.read_bytes()
            if signature(data) != asset_path.name:
                raise AssetFormatError(f"Asset {asset_path.name} was changed: its bytes hash to {signature(data)}.")
            writer.write_asset(data)
        for metadata_path in _files_in(folder / METADATA_FOLDER):
            writer.write_metadata(metadata_path.stem, metadata_path.suffix.lstrip("."), _read_json(metadata_path))
        for signature_folder in _sorted_ordinal(path for path in (folder / VARIANTS_FOLDER).glob("*") if path.is_dir()):
            for variant_path in _files_in(signature_folder):
                writer.write_variant(signature_folder.name, variant_path.name, variant_path.read_bytes())
        for record_path in _sorted_ordinal(folder.glob("*" + RECORD_EXTENSION)):
            if record_path.stem != MAIN_RECORD_ID:
                writer.write_record(_read_json(record_path))

        if tree_path.exists():
            tree = datatrees.json_read_file(tree_path)
            if not isinstance(tree, dict):
                raise AssetFormatError("The main tree is not a dictionary.")
            writer.write_main_object(tree, main_record)
        elif old_main_signature is not None:
            writer.write_main_asset((folder / ASSETS_FOLDER / old_main_signature).read_bytes(), main_record)
        else:
            raise AssetFormatError(f"The folder has neither {MAIN_TREE_FILE} nor a main asset named by the main record.")


def _assets_in_pack_order(folder: Path, main_record: dict) -> list[Path]:
    assets_folder = folder / ASSETS_FOLDER
    manifest = main_record.get("assetManifest") or []
    listed = [entry.get("hash") for entry in manifest if isinstance(entry, dict)]
    listed = [name for name in listed if isinstance(name, str) and (assets_folder / name).is_file()]
    listed_names = set(listed)
    unlisted = [path.name for path in _files_in(assets_folder) if path.name not in listed_names]
    return [assets_folder / name for name in listed + unlisted]


# StringComparer.Ordinal compares UTF-16 units, which for these names is code point order.
def _sorted_ordinal(paths) -> list[Path]:
    return sorted(paths, key=lambda path: path.name)


def _files_in(folder: Path) -> list[Path]:
    return _sorted_ordinal(path for path in folder.glob("*") if path.is_file()) if folder.is_dir() else []


def _read_json(path: Path) -> dict:
    return _parse_json_object(path.read_bytes(), str(path))


def _write_json(path: Path, value: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(jsontext.dumps(value, indented=True, escaping=jsontext.Escaping.DEFAULT), encoding="utf-8", newline="")


def _write_file(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
