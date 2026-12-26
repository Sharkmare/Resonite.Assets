from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_LANGUAGES_FILE = Path(__file__).resolve().parent / "languages.json"
DEFAULT_FIXTURES = REPOSITORY_ROOT / "fixtures"
DEFAULT_KEEP_FOLDER = Path(__file__).resolve().parent / "out"
COMMAND_TIMEOUT_SECONDS = 120
SUCCEEDED, FAILED, MISUSED, REFUSED = 0, 1, 2, 3

DATA_TREE_CONTAINERS = (".brson", ".lz4bson", ".7zbson", ".frdt")
BINARY_ENCODINGS = ("lz4", "lzma")
MAIN_RECORD = "R-Main.record"
MAIN_TREE_JSON = "R-Main.tree.json"
IMPORT_CHECKS = "import_checks"
IMPORT_CHECK_MANIFEST = "cases.json"
FBX = "fbx"
FBX_CHECK_MANIFEST = "checks.json"
BASE64_MANIFEST = "base64/cases.json"
DATA_URI_PREFIX = "data:application/octet-stream;base64,"
GLB_HEADER = struct.Struct("<4sII")
GLB_CHUNK = struct.Struct("<I4s")
BASE64_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
IMAGE_GOLDEN = "image_decode/golden.json"
TO_DDS_GOLDEN = "image_decode/to_dds.json"
JSON_INPUT_MANIFEST = "json_input/cases.json"
UNITY = "unity"
UNITY_MANIFEST = "cases.json"
# Any program that exits without writing the glb stands in for a Blender whose export failed.
FAILING_BLENDER = sys.executable


@dataclass(frozen=True)
class Language:
    name: str
    command: tuple[str, ...]
    build: tuple[str, ...] | None
    env: dict[str, str]


@dataclass(frozen=True)
class DecodeCase:
    source: str
    output_extension: str
    expected: str


@dataclass(frozen=True)
class WriteCase:
    source: str
    written: str
    encoding: str | None
    readback_extension: str
    expected: str


@dataclass(frozen=True)
class MisuseCase:
    label: str
    arguments: tuple[str, ...]
    expected_exit: int
    absent: str | None = None


@dataclass(frozen=True)
class ImportCheckCase:
    label: str
    arguments: tuple[str, ...]
    expected_exit: int
    expected_report: dict


@dataclass(frozen=True)
class Base64Case:
    label: str
    text: str
    accepted: bool


@dataclass
class Report:
    passed: dict[str, int] = field(default_factory=dict)
    failures: list[str] = field(default_factory=list)

    def record(self, check: str, failure: str | None) -> None:
        if failure is None:
            self.passed[check] = self.passed.get(check, 0) + 1
        else:
            self.failures.append(f"{check}: {failure}")

    def merge(self, other: Report) -> None:
        for check, count in other.passed.items():
            self.passed[check] = self.passed.get(check, 0) + count
        self.failures.extend(other.failures)


def load_languages(config_path: Path, root: Path, selected: list[str] | None) -> list[Language]:
    config = json.loads(config_path.read_text(encoding="utf-8"))
    names = selected or list(config)
    unknown = [name for name in names if name not in config]
    if unknown:
        raise SystemExit(f"Unknown languages {unknown}; {config_path.name} has {list(config)}.")

    def expand(text: str) -> str:
        return text.replace("{root}", root.as_posix())

    return [
        Language(
            name=name,
            command=tuple(expand(part) for part in config[name]["command"]),
            build=tuple(expand(part) for part in config[name]["build"]) if config[name].get("build") else None,
            env={key: expand(value) for key, value in config[name].get("env", {}).items()},
        )
        for name in names
    ]


def fixture_names(fixtures: Path, folder: str, suffix: str) -> list[str]:
    return sorted(path.name[: -len(suffix)] for path in (fixtures / folder).glob(f"*{suffix}"))


def decode_cases(fixtures: Path) -> list[DecodeCase]:
    cases = []
    for folder in ("meshx", "animx"):
        for name in fixture_names(fixtures, folder, f".plain.{folder}"):
            for encoding in ("plain", *BINARY_ENCODINGS):
                cases.append(DecodeCase(f"{folder}/{name}.{encoding}.{folder}", f".{folder}", f"{folder}/{name}.plain.{folder}"))
    for name in fixture_names(fixtures, "animj", ".animj"):
        cases.append(DecodeCase(f"animj/{name}.animj", ".animx", f"animj/{name}.imported.plain.animx"))
    for name in fixture_names(fixtures, "datatree", ".bson"):
        for extension in (".bson", ".json", *DATA_TREE_CONTAINERS):
            cases.append(DecodeCase(f"datatree/{name}{extension}", ".bson", f"datatree/{name}.bson"))
    return cases


def write_cases(fixtures: Path) -> list[WriteCase]:
    cases = []
    for folder in ("meshx", "animx"):
        for name in fixture_names(fixtures, folder, f".plain.{folder}"):
            plain = f"{folder}/{name}.plain.{folder}"
            for encoding in BINARY_ENCODINGS:
                cases.append(WriteCase(plain, f"{folder}/{name}.{encoding}.{folder}", encoding, f".{folder}", plain))
    for name in fixture_names(fixtures, "animj", ".animj"):
        imported = f"animj/{name}.imported.plain.animx"
        cases.append(WriteCase(imported, f"animj/{name}.animj", None, ".animx", imported))
    for name in fixture_names(fixtures, "datatree", ".bson"):
        golden = f"datatree/{name}.bson"
        for extension in (".json", *DATA_TREE_CONTAINERS):
            cases.append(WriteCase(golden, f"datatree/{name}{extension}", None, ".bson", golden))
    return cases


def misuse_cases(fixtures: Path, scratch: Path) -> list[MisuseCase]:
    mesh = (fixtures / "meshx/triangle.lz4.meshx").as_posix()
    tree = (fixtures / "datatree/every_value_kind.brson").as_posix()
    garbage = scratch / "garbage.animx"
    garbage.write_bytes(bytes([1, 2, 3, 4]))
    garbage_model = scratch / "garbage.glb"
    garbage_model.write_bytes(bytes([1, 2, 3, 4]))
    model = (fixtures / IMPORT_CHECKS / "clean_triangle.glb").as_posix()
    malformed_json = scratch / "malformed.json"
    malformed_json.write_text('{"a": 1, "a": ', encoding="utf-8")
    unknown_slot = scratch / "unknown_slot.json"
    unknown_slot.write_text('{"Material": ["albedo"]}', encoding="utf-8")
    slot_not_listed = scratch / "slot_not_listed.json"
    slot_not_listed.write_text('{"Material": "baseColor"}', encoding="utf-8")
    package = (fixtures / "package").as_posix()
    tampered = scratch / "tampered"
    shutil.copytree(fixtures / "package", tampered)
    # A listed asset, since pack rebuilds the main asset from the tree and never reads its old bytes.
    manifest = json.loads((tampered / "R-Main.record").read_text(encoding="utf-8"))["assetManifest"]
    listed_asset = tampered / "Assets" / manifest[0]["hash"]
    listed_asset.write_bytes(listed_asset.read_bytes() + b"\0")
    out = scratch.as_posix()
    half_readable = scratch / "half_readable.resonitepackage"
    with zipfile.ZipFile(half_readable, "w") as archive:
        archive.writestr("R-Main.record", "{}")
        archive.writestr("R-Zlast.record", "not json")
    return [
        MisuseCase("unknown command", ("frobnicate",), MISUSED),
        MisuseCase("two kinds in one convert", ("convert", mesh, f"{out}/x.animx"), MISUSED),
        MisuseCase("unknown extension", ("convert", mesh, f"{out}/x.txt"), MISUSED),
        MisuseCase("unknown encoding", ("convert", mesh, f"{out}/x.meshx", "--encoding", "zip"), MISUSED),
        MisuseCase("brotli mesh", ("convert", mesh, f"{out}/x.meshx", "--encoding", "brotli"), MISUSED),
        MisuseCase("plain data tree file", ("convert", tree, f"{out}/x.brson", "--encoding", "plain"), MISUSED),
        MisuseCase("encoding for typed JSON", ("convert", tree, f"{out}/x.json", "--encoding", "lz4"), MISUSED),
        MisuseCase("encoding for raw BSON", ("convert", f"{out}/missing.brson", f"{out}/x.bson", "--encoding", "brotli"), MISUSED),
        MisuseCase("package tree to a mesh", ("package", "tree", f"{out}/missing.resonitepackage", f"{out}/x.meshx"), MISUSED),
        MisuseCase("check of a file that is no model", ("check", f"{out}/missing.txt"), MISUSED),
        MisuseCase("unity with no command", ("unity",), MISUSED),
        MisuseCase("image with no command", ("image",), MISUSED),
        MisuseCase("image with an unknown command", ("image", "resize", f"{out}/missing.png"), MISUSED),
        MisuseCase("unity with an unknown command", ("unity", "scene", f"{out}/missing.unity"), MISUSED),
        MisuseCase("check fixing an unknown finding", ("check", f"{out}/missing.glb", "--fixed", "no-such-finding"), MISUSED),
        MisuseCase("check of a glb given a Blender", ("check", model, "--blender", FAILING_BLENDER), MISUSED),
        MisuseCase("check failing on an unknown finding", ("check", model, "--fail-on", "no-such-finding"), MISUSED),
        MisuseCase("check expecting an unknown texture slot", ("check", model, "--expect-materials", unknown_slot.as_posix()), MISUSED),
        MisuseCase("check expecting slots that are not a list", ("check", model, "--expect-materials", slot_not_listed.as_posix()), MISUSED),
        MisuseCase("check expecting from malformed JSON", ("check", model, "--expect-materials", malformed_json.as_posix()), MISUSED),
        MisuseCase("check expecting from a missing file", ("check", model, "--expect-materials", f"{out}/missing.json"), MISUSED),
        MisuseCase("check accepting strips below a negative distance", ("check", model, "--accept-strips-below", "-1"), MISUSED),
        MisuseCase("check accepting strips below a word", ("check", model, "--accept-strips-below", "far"), MISUSED),
        MisuseCase("check of a malformed glb", ("check", garbage_model.as_posix()), FAILED),
        MisuseCase("check of a missing glb", ("check", f"{out}/missing.glb"), FAILED),
        MisuseCase("malformed typed JSON", ("convert", malformed_json.as_posix(), f"{out}/x.bson"), FAILED),
        MisuseCase("unreadable input", ("info", garbage.as_posix()), FAILED),
        MisuseCase("missing input", ("convert", f"{out}/missing.meshx", f"{out}/x.meshx"), FAILED),
        MisuseCase("changed package asset", ("package", "pack", tampered.as_posix(), f"{out}/x.resonitepackage"), FAILED),
        MisuseCase("package extract failing part way", ("package", "extract", half_readable.as_posix(), f"{out}/half_extracted"), FAILED, absent=f"{out}/half_extracted"),
    ]


def import_check_cases(fixtures: Path) -> list[ImportCheckCase]:
    cases = _manifest_cases(fixtures / IMPORT_CHECKS, IMPORT_CHECK_MANIFEST) + _manifest_cases(fixtures / FBX, FBX_CHECK_MANIFEST)
    cases.append(ImportCheckCase(
        "blend/not_a_blend.blend with a Blender that writes nothing",
        ((fixtures / "blend/not_a_blend.blend").as_posix(), "--blender", FAILING_BLENDER),
        REFUSED,
        {"imports": False, "blender": FAILING_BLENDER, "findings": {"blend-export-failed": 1}},
    ))
    return cases


def _manifest_cases(folder: Path, manifest_name: str) -> list[ImportCheckCase]:
    manifest = _json(folder / manifest_name)
    colours = ("--import-vertex-colours",) if manifest["import_vertex_colours"] else ()
    return [
        ImportCheckCase(
            f"{folder.name}/{case['name']}",
            ((folder / case["input"]).as_posix(), *colours, *check_options(folder, case["options"])),
            case["exit"],
            {"imports": case["imports"], "findings": case["findings"], **({"names": case["names"]} if "names" in case else {})},
        )
        for case in manifest["cases"]
    ]


def base64_cases(payload: bytes, accepted_whitespace: list[str], refused_whitespace: list[str]) -> list[Base64Case]:
    """Canonical text, each whitespace inside and at the end, and one case with stray trailing bits."""
    canonical = base64.b64encode(payload).decode("ascii")
    cases = [Base64Case("canonical", canonical, True)]
    for whitespace in accepted_whitespace + refused_whitespace:
        accepted = whitespace in accepted_whitespace
        cases.append(Base64Case(f"U+{ord(whitespace):04X} inside", canonical[:4] + whitespace + canonical[4:], accepted))
        cases.append(Base64Case(f"U+{ord(whitespace):04X} at the end", canonical + whitespace, accepted))
    data = canonical.rstrip("=")
    if len(data) < len(canonical):
        last = BASE64_ALPHABET[BASE64_ALPHABET.index(data[-1]) | 1]
        cases.append(Base64Case("stray trailing bits", data[:-1] + last + canonical[len(data):], False))
    return cases


# The binary chunk as a data URI, padded so its text ends in "==" and a trailing-bit case exists.
def gltf_with_data_uri(glb: bytes) -> tuple[dict, bytes]:
    offset = GLB_HEADER.size
    json_length, _ = GLB_CHUNK.unpack_from(glb, offset)
    document = json.loads(glb[offset + GLB_CHUNK.size:offset + GLB_CHUNK.size + json_length])
    offset += GLB_CHUNK.size + json_length
    payload = glb[offset + GLB_CHUNK.size:offset + GLB_CHUNK.size + document["buffers"][0]["byteLength"]]
    payload += bytes((1 - len(payload)) % 3)
    document["buffers"][0] = {"byteLength": len(payload)}
    return document, payload


def check_base64(language: Language, fixtures: Path, scratch: Path) -> Report:
    report = Report()
    manifest = _json(fixtures / BASE64_MANIFEST)
    folder = scratch / "base64"
    folder.mkdir(parents=True, exist_ok=True)
    for payload_index, payload_hex in enumerate(manifest["payloads"]):
        expected = None
        for case_index, case in enumerate(base64_cases(bytes.fromhex(payload_hex), manifest["accepted_whitespace"], manifest["refused_whitespace"])):
            source = folder / f"tree_{payload_index}_{case_index}.json"
            source.write_text(json.dumps({"Payload": {"$binary": case.text}}), encoding="utf-8")
            written = folder / f"tree_{payload_index}_{case_index}.bson"
            completed = run_cli(language, ["convert", source.as_posix(), written.as_posix()])
            label = f"$binary {payload_hex} {case.label}"
            if case.label == "canonical" and completed.returncode == 0:
                expected = written.read_bytes()
                failure = None if bytes.fromhex(payload_hex) in expected else f"{label}: the BSON does not hold the payload"
            else:
                failure = _base64_outcome(label, case, completed, written.read_bytes() if written.exists() else None, expected)
            report.record(f"base64 {language.name}", failure)
    document, payload = gltf_with_data_uri((fixtures / manifest["data_uri_model"]).read_bytes())
    expected = None
    for case_index, case in enumerate(base64_cases(payload, manifest["accepted_whitespace"], manifest["refused_whitespace"])):
        document["buffers"][0]["uri"] = DATA_URI_PREFIX + case.text
        model = folder / f"model_{case_index}.gltf"
        model.write_text(json.dumps(document), encoding="utf-8")
        completed = run_cli(language, ["check", model.as_posix()])
        label = f"data URI {case.label}"
        if case.label == "canonical":
            expected = completed.stdout.encode("utf-8") if completed.returncode == 0 and _reports_an_import(completed.stdout) else None
            failure = None if expected is not None else f"{label}: exit {completed.returncode}, report {completed.stdout.strip()[:200]!r}"
        else:
            failure = _base64_outcome(label, case, completed, completed.stdout.encode("utf-8"), expected)
        report.record(f"base64 {language.name}", failure)
    return report


def _reports_an_import(text: str) -> bool:
    try:
        report = json.loads(text)
    except json.JSONDecodeError:
        return False
    return isinstance(report, dict) and report.get("imports") is True


def _base64_outcome(label: str, case: Base64Case, completed: subprocess.CompletedProcess, produced: bytes | None, expected: bytes | None) -> str | None:
    if not case.accepted:
        return None if completed.returncode == FAILED else f"{label}: exit {completed.returncode}, expected {FAILED} for refused base64"
    if completed.returncode != 0:
        return f"{label}: exit {completed.returncode}: {completed.stderr.strip()[:200]}"
    return None if produced == expected and expected is not None else f"{label}: differs from the canonical text's result"


# A case's options, written as the check command's arguments.
def check_options(folder: Path, options: dict) -> list[str]:
    arguments = [argument for name in options.get("accept_strips", []) for argument in ("--accept-strip", name)]
    if "accept_strips_below" in options:
        arguments += ["--accept-strips-below", repr(options["accept_strips_below"])]
    if "expect_materials" in options:
        arguments += ["--expect-materials", (folder / options["expect_materials"]).as_posix()]
    if options.get("fail_on"):
        arguments += ["--fail-on", ",".join(options["fail_on"])]
    return arguments


def run_cli(language: Language, arguments: list[str] | tuple[str, ...]) -> subprocess.CompletedProcess:
    return subprocess.run(
        [*language.command, *arguments],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        env={**os.environ, **language.env},
        timeout=COMMAND_TIMEOUT_SECONDS,
    )


def convert(language: Language, source: Path, target: Path, encoding: str | None) -> str | None:
    target.parent.mkdir(parents=True, exist_ok=True)
    arguments = ["convert", str(source), str(target), *(["--encoding", encoding] if encoding else [])]
    completed = run_cli(language, arguments)
    if completed.returncode != SUCCEEDED:
        return f"exit {completed.returncode}: {completed.stderr.strip()[:200]}"
    return None


def compare_bytes(produced: Path, expected: Path) -> str | None:
    if not produced.exists():
        return "no output written"
    produced_bytes, expected_bytes = produced.read_bytes(), expected.read_bytes()
    if produced_bytes == expected_bytes:
        return None
    first_difference = next(
        (index for index, (left, right) in enumerate(zip(produced_bytes, expected_bytes)) if left != right),
        min(len(produced_bytes), len(expected_bytes)),
    )
    return f"{len(produced_bytes)} bytes against {len(expected_bytes)}, first difference at byte {first_difference}"


def check_decoding(language: Language, fixtures: Path, scratch: Path) -> Report:
    report = Report()
    for index, case in enumerate(decode_cases(fixtures)):
        produced = scratch / f"decode{index}{case.output_extension}"
        failure = convert(language, fixtures / case.source, produced, "plain" if case.output_extension != ".bson" else None)
        report.record(f"decode {language.name}", _ran_then_compared(case.source, failure, produced, fixtures / case.expected))
    return report


# Every language ports the engine's LZ4 encoder, so these writes must equal the fixture byte for byte.
def writes_engine_bytes(case: WriteCase) -> bool:
    return case.encoding == "lz4" or case.written.endswith(".lz4bson")


def check_writing(writer: Language, readers: list[Language], fixtures: Path, written_root: Path, scratch: Path) -> Report:
    report = Report()
    for case in write_cases(fixtures):
        written = written_root / case.written
        failure = convert(writer, fixtures / case.source, written, case.encoding)
        if failure:
            report.record(f"write {writer.name}", f"{case.written}: {failure}")
            continue
        report.record(f"write {writer.name}", None)
        if writes_engine_bytes(case):
            report.record(f"{writer.name} writes the engine's LZ4", _compared(case.written, written, fixtures / case.written))
        for reader in readers:
            readback = scratch / f"{reader.name}{case.readback_extension}"
            read_failure = convert(reader, written, readback, "plain" if case.readback_extension != ".bson" else None)
            check = f"{writer.name} writes, {reader.name} reads"
            report.record(check, _ran_then_compared(case.written, read_failure, readback, fixtures / case.expected))
    return report


def check_packages(writer: Language, readers: list[Language], fixtures: Path, written_root: Path, scratch: Path) -> Report:
    report = Report()
    package = written_root / "package/fixture.resonitepackage"
    package.parent.mkdir(parents=True, exist_ok=True)
    completed = run_cli(writer, ["package", "pack", str(fixtures / "package"), str(package)])
    if completed.returncode != SUCCEEDED:
        report.record(f"pack {writer.name}", f"exit {completed.returncode}: {completed.stderr.strip()[:200]}")
        return report
    report.record(f"pack {writer.name}", None)
    golden_tree = fixtures / "datatree/every_value_kind.bson"
    for reader in readers:
        check = f"{writer.name} packs, {reader.name} reads"
        tree = scratch / f"{reader.name}.tree.bson"
        completed = run_cli(reader, ["package", "tree", str(package), str(tree)])
        report.record(check, f"package tree exit {completed.returncode}: {completed.stderr.strip()[:200]}" if completed.returncode else _compared("main tree", tree, golden_tree))
        extracted = scratch / f"{reader.name}.extracted"
        shutil.rmtree(extracted, ignore_errors=True)
        completed = run_cli(reader, ["package", "extract", str(package), str(extracted)])
        if completed.returncode:
            report.record(check, f"package extract exit {completed.returncode}: {completed.stderr.strip()[:200]}")
            continue
        for failure in compare_extracted(extracted, fixtures / "package") or [None]:
            report.record(check, failure)
    return report


def compare_extracted(extracted: Path, golden: Path) -> list[str]:
    failures = []
    golden_files = {path.relative_to(golden).as_posix() for path in golden.rglob("*") if path.is_file()}
    extracted_files = {path.relative_to(extracted).as_posix() for path in extracted.rglob("*") if path.is_file()}
    blobs = {name for name in golden_files if name.startswith(("Assets/", "Variants/"))}
    main_signature = _main_signature(golden / MAIN_RECORD)
    expected_files = {name for name in golden_files if name != f"Assets/{main_signature}"}
    extracted_without_main = {name for name in extracted_files if name != f"Assets/{_main_signature(extracted / MAIN_RECORD)}"}
    if expected_files != extracted_without_main:
        failures.append(f"files differ: missing {sorted(expected_files - extracted_without_main)}, extra {sorted(extracted_without_main - expected_files)}")
    for name in sorted((blobs & expected_files) & extracted_files):
        if (extracted / name).read_bytes() != (golden / name).read_bytes():
            failures.append(f"{name} bytes differ")
    for name in sorted((expected_files & extracted_files) - blobs):
        produced, expected = _json(extracted / name), _json(golden / name)
        if name == MAIN_RECORD:
            produced.pop("assetUri", None)
            expected.pop("assetUri", None)
        if produced != expected:
            failures.append(f"{name} differs as JSON")
    return failures


def check_import_checks(language: Language, fixtures: Path) -> Report:
    report = Report()
    for case in import_check_cases(fixtures):
        completed = run_cli(language, ["check", *case.arguments])
        report.record(f"import check {language.name}", _import_check_failure(case, completed))
    return report


def _import_check_failure(case: ImportCheckCase, completed: subprocess.CompletedProcess) -> str | None:
    if completed.returncode != case.expected_exit:
        return f"{case.label}: exit {completed.returncode}, expected {case.expected_exit}: {completed.stderr.strip()[:200]}"
    try:
        produced = json.loads(completed.stdout)
    except json.JSONDecodeError:
        return f"{case.label}: the report is not JSON"
    if not isinstance(produced, dict):
        return f"{case.label}: the report is not a JSON object"
    if "blender" in case.expected_report:
        exit_code = produced.pop("export_exit_code", None)
        if not isinstance(exit_code, int) or isinstance(exit_code, bool) or exit_code == 0:
            return f"{case.label}: export_exit_code {exit_code!r}, expected the failing Blender's nonzero exit"
    if produced != case.expected_report:
        return f"{case.label}: reported {json.dumps(produced, sort_keys=True)}, expected {json.dumps(case.expected_report, sort_keys=True)}"
    return None


def check_images(language: Language, fixtures: Path, scratch: Path) -> Report:
    """Every image fixture decoded to the golden hashes, delays and atlas, and the refused ones refused."""
    report = Report()
    check = f"image {language.name}"
    for name, entry in _json(fixtures / IMAGE_GOLDEN).items():
        completed = run_cli(language, ["image", "decode", str(fixtures / name)])
        report.record(check, _image_failure(name, "decode", completed, entry, "decode"))
        if "atlas" in entry:
            completed = run_cli(language, ["image", "atlas", str(fixtures / name)])
            report.record(check, _image_failure(name, "atlas", completed, entry, "atlas"))
    return report


def check_to_dds(language: Language, fixtures: Path, scratch: Path) -> Report:
    report = Report()
    check = f"to-dds {language.name}"
    for case in _json(fixtures / TO_DDS_GOLDEN):
        target = scratch / "to_dds.dds"
        target.unlink(missing_ok=True)
        completed = run_cli(language, ["image", "to-dds", str(fixtures / case["input"]), str(target), *case["options"]])
        report.record(check, _to_dds_failure(language, case, completed, target))
    return report


def _to_dds_failure(language: Language, case: dict, completed: subprocess.CompletedProcess, target: Path) -> str | None:
    name = case["name"]
    if completed.returncode != case["exit"]:
        return f"{name}: exit {completed.returncode}, expected {case['exit']}: {completed.stderr.strip()[:200]}"
    if case["exit"] != SUCCEEDED:
        return None if not target.exists() else f"{name}: a failed command left an output file"
    if not target.exists():
        return f"{name}: the command succeeded and wrote no file"
    if hashlib.sha256(target.read_bytes()).hexdigest() != case["sha256"]:
        return f"{name}: the file written differs from the golden file"
    decoded = run_cli(language, ["image", "decode", str(target)])
    if decoded.returncode != SUCCEEDED or json.loads(decoded.stdout) != case["decode"]:
        return f"{name}: the file written decodes differently from the golden description"
    return None


def _image_failure(name: str, command: str, completed: subprocess.CompletedProcess, entry: dict, key: str) -> str | None:
    if entry.get("refused"):
        return None if completed.returncode == FAILED else f"{name}: exit {completed.returncode}, expected the refusal"
    if completed.returncode != SUCCEEDED:
        return f"{name} {command}: exit {completed.returncode}: {completed.stderr.strip()[:200]}"
    try:
        produced = json.loads(completed.stdout)
    except json.JSONDecodeError:
        return f"{name} {command}: the output is not JSON"
    if produced != entry[key]:
        differing = sorted(field for field in set(produced) | set(entry[key]) if produced.get(field) != entry[key].get(field))
        return f"{name} {command}: differs in {differing}"
    return None


def check_json_input(language: Language, fixtures: Path, scratch: Path) -> Report:
    """Every JSON reader refuses the inputs the fixtures list and accepts their controls."""
    report = Report()
    check = f"json input {language.name}"
    for case in _json(fixtures / JSON_INPUT_MANIFEST)["cases"]:
        file = fixtures / "json_input" / case["file"]
        arguments = [part.format(file=file, scratch=scratch) for part in case["command"]]
        produced = scratch / "out.bson"
        produced.unlink(missing_ok=True)
        completed = run_cli(language, arguments)
        failure = None if completed.returncode == case["exit"] else f"{case['file']}: exit {completed.returncode}, expected {case['exit']}: {completed.stderr.strip()[:160]}"
        if failure is None and "bson" in case:
            failure = compare_bytes(produced, fixtures / "json_input" / case["bson"])
        report.record(check, failure)
    return report


def check_unity(language: Language, fixtures: Path, scratch: Path) -> Report:
    """Every Unity reader's JSON against the fixture outlines, and every malformed fixture refused."""
    report = Report()
    folder = fixtures / UNITY
    manifest = _json(folder / UNITY_MANIFEST)
    check = f"unity {language.name}"
    for case in manifest["packages"]:
        completed = run_cli(language, ["unity", "package", str(folder / case["input"])])
        report.record(check, _unity_json_failure(case["input"], completed, _json(folder / case["outline"])))
    for name in manifest["malformed_packages"]:
        completed = run_cli(language, ["unity", "package", str(folder / name)])
        report.record(check, None if completed.returncode == FAILED else f"{name}: exit {completed.returncode}, expected {FAILED}")
    first_documents = next(case for case in manifest["yaml"] if "documents" in case)
    first_meta = next(case for case in manifest["yaml"] if "meta" in case)
    for command, case, expected_key in (("documents", first_documents, "documents"), ("meta", first_meta, "meta")):
        completed = run_cli(language, ["unity", command, str(folder / case["file"])])
        report.record(check, _unity_json_failure(case["file"], completed, case[expected_key]))
    malformed_one = manifest["malformed_yaml"][0]
    completed = run_cli(language, ["unity", "documents", str(folder / malformed_one)])
    report.record(check, None if completed.returncode == FAILED else f"{malformed_one}: exit {completed.returncode}, expected {FAILED}")
    # documents-each reads the rest in one run: one line per file, its tree or its refusal.
    listing = scratch / "unity_files.txt"
    names = [case["file"] for case in manifest["yaml"]] + manifest["malformed_yaml"]
    listing.write_text("".join(str(folder / name) + "\n" for name in names), encoding="utf-8")
    completed = run_cli(language, ["unity", "documents-each", str(listing)])
    if completed.returncode != SUCCEEDED:
        report.record(check, f"documents-each: exit {completed.returncode}: {completed.stderr.strip()[:200]}")
        return report
    # str.splitlines also breaks at U+2028, U+2029 and U+0085, which JSON may carry raw.
    lines = [json.loads(line) for line in completed.stdout.split("\n") if line]
    if len(lines) != len(names):
        report.record(check, f"documents-each: {len(lines)} lines for {len(names)} files")
        return report
    expected_trees = {case["file"]: case for case in manifest["yaml"]}
    for name, line in zip(names, lines):
        case = expected_trees.get(name)
        if case is None:
            failure = None if "refused" in line else f"{name}: read, expected a refusal"
        else:
            key = "meta" if "meta" in case else "documents"
            failure = None if line.get(key) == case[key] else f"{name}: {key} differ from the outline"
        report.record(check, failure)
    return report


def check_unity_materials(language: Language, fixtures: Path, scratch: Path) -> Report:
    """Each reader's Material JSON against the hand-worked outlines, malformed ones refused."""
    report = Report()
    folder = fixtures / UNITY
    manifest = _json(folder / UNITY_MANIFEST)
    check = f"unity-material {language.name}"
    for case in manifest["materials"]:
        completed = run_cli(language, ["unity", "material", str(folder / case["file"])])
        report.record(check, _unity_json_failure(case["file"], completed, case["material"]))
    for name in manifest["malformed_materials"]:
        completed = run_cli(language, ["unity", "material", str(folder / name)])
        report.record(check, None if completed.returncode == FAILED else f"{name}: exit {completed.returncode}, expected {FAILED}")
    listing = scratch / "unity_materials.txt"
    names = [case["file"] for case in manifest["materials"]] + manifest["malformed_materials"]
    listing.write_text("".join(str(folder / name) + "\n" for name in names), encoding="utf-8")
    completed = run_cli(language, ["unity", "materials-each", str(listing)])
    if completed.returncode != SUCCEEDED:
        report.record(check, f"materials-each: exit {completed.returncode}: {completed.stderr.strip()[:200]}")
        return report
    lines = [json.loads(line) for line in completed.stdout.split("\n") if line]
    if len(lines) != len(names):
        report.record(check, f"materials-each: {len(lines)} lines for {len(names)} files")
        return report
    expected = {case["file"]: case["material"] for case in manifest["materials"]}
    for name, line in zip(names, lines):
        if name in expected:
            failure = None if line.get("material") == expected[name] else f"{name}: material differs from the outline"
        else:
            failure = None if "refused" in line else f"{name}: read, expected a refusal"
        report.record(check, failure)
    return report


def check_unity_texture_importers(language: Language, fixtures: Path, scratch: Path) -> Report:
    """Each reader's TextureImporter JSON against the hand-worked outlines, malformed ones refused."""
    report = Report()
    folder = fixtures / UNITY
    manifest = _json(folder / UNITY_MANIFEST)
    check = f"unity-texture-importer {language.name}"
    for case in manifest["texture_importers"]:
        completed = run_cli(language, ["unity", "texture-importer", str(folder / case["file"])])
        report.record(check, _unity_json_failure(case["file"], completed, case["texture_importer"]))
    for name in manifest["malformed_texture_importers"]:
        completed = run_cli(language, ["unity", "texture-importer", str(folder / name)])
        report.record(check, None if completed.returncode == FAILED else f"{name}: exit {completed.returncode}, expected {FAILED}")
    listing = scratch / "unity_texture_importers.txt"
    names = [case["file"] for case in manifest["texture_importers"]] + manifest["malformed_texture_importers"]
    listing.write_text("".join(str(folder / name) + "\n" for name in names), encoding="utf-8")
    completed = run_cli(language, ["unity", "texture-importers-each", str(listing)])
    if completed.returncode != SUCCEEDED:
        report.record(check, f"texture-importers-each: exit {completed.returncode}: {completed.stderr.strip()[:200]}")
        return report
    lines = [json.loads(line) for line in completed.stdout.split("\n") if line]
    if len(lines) != len(names):
        report.record(check, f"texture-importers-each: {len(lines)} lines for {len(names)} files")
        return report
    expected = {case["file"]: case["texture_importer"] for case in manifest["texture_importers"]}
    for name, line in zip(names, lines):
        if name in expected:
            failure = None if line.get("texture_importer") == expected[name] else f"{name}: importer differs from the outline"
        else:
            failure = None if "refused" in line else f"{name}: read, expected a refusal"
        report.record(check, failure)
    return report


def check_unity_human_descriptions(language: Language, fixtures: Path, scratch: Path) -> Report:
    """Each reader's humanDescription JSON against the hand-worked outlines, malformed ones refused."""
    report = Report()
    folder = fixtures / UNITY
    manifest = _json(folder / UNITY_MANIFEST)
    check = f"unity-human-description {language.name}"
    for case in manifest["human_descriptions"]:
        completed = run_cli(language, ["unity", "human-description", str(folder / case["file"])])
        report.record(check, _unity_json_failure(case["file"], completed, case["human_description"]))
    for name in manifest["malformed_human_descriptions"]:
        completed = run_cli(language, ["unity", "human-description", str(folder / name)])
        report.record(check, None if completed.returncode == FAILED else f"{name}: exit {completed.returncode}, expected {FAILED}")
    listing = scratch / "unity_human_descriptions.txt"
    names = [case["file"] for case in manifest["human_descriptions"]] + manifest["malformed_human_descriptions"]
    listing.write_text("".join(str(folder / name) + "\n" for name in names), encoding="utf-8")
    completed = run_cli(language, ["unity", "human-descriptions-each", str(listing)])
    if completed.returncode != SUCCEEDED:
        report.record(check, f"human-descriptions-each: exit {completed.returncode}: {completed.stderr.strip()[:200]}")
        return report
    lines = [json.loads(line) for line in completed.stdout.split("\n") if line]
    if len(lines) != len(names):
        report.record(check, f"human-descriptions-each: {len(lines)} lines for {len(names)} files")
        return report
    expected = {case["file"]: case["human_description"] for case in manifest["human_descriptions"]}
    for name, line in zip(names, lines):
        if name in expected:
            failure = None if line.get("human_description") == expected[name] else f"{name}: description differs from the outline"
        else:
            failure = None if "refused" in line else f"{name}: read, expected a refusal"
        report.record(check, failure)
    return report


def check_unity_meshes(language: Language, fixtures: Path, scratch: Path) -> Report:
    """Each reader's Mesh JSON against the hand-worked outlines, malformed ones refused."""
    report = Report()
    folder = fixtures / UNITY
    manifest = _json(folder / UNITY_MANIFEST)
    check = f"unity-mesh {language.name}"
    for case in manifest["meshes"]:
        completed = run_cli(language, ["unity", "mesh", str(folder / case["file"])])
        report.record(check, _unity_json_failure(case["file"], completed, case["mesh"]))
    for name in manifest["malformed_meshes"]:
        completed = run_cli(language, ["unity", "mesh", str(folder / name)])
        report.record(check, None if completed.returncode == FAILED else f"{name}: exit {completed.returncode}, expected {FAILED}")
    for case in manifest["unity_made_meshes"]:
        completed = run_cli(language, ["unity", "mesh", str(folder / case["file"])])
        report.record(check, _unity_made_mesh_failure(case, completed))
    for case in manifest["unity_made_compressed_meshes"]:
        completed = run_cli(language, ["unity", "mesh", str(folder / case["file"])])
        report.record(check, _unity_made_compressed_mesh_failure(case, completed))
    listing = scratch / "unity_meshes.txt"
    names = [case["file"] for case in manifest["meshes"]] + manifest["malformed_meshes"]
    listing.write_text("".join(str(folder / name) + "\n" for name in names), encoding="utf-8")
    completed = run_cli(language, ["unity", "meshes-each", str(listing)])
    if completed.returncode != SUCCEEDED:
        report.record(check, f"meshes-each: exit {completed.returncode}: {completed.stderr.strip()[:200]}")
        return report
    lines = [json.loads(line) for line in completed.stdout.split("\n") if line]
    if len(lines) != len(names):
        report.record(check, f"meshes-each: {len(lines)} lines for {len(names)} files")
        return report
    expected = {case["file"]: case["mesh"] for case in manifest["meshes"]}
    for name, line in zip(names, lines):
        if name in expected:
            failure = None if line.get("mesh") == expected[name] else f"{name}: mesh differs from the outline"
        else:
            failure = None if "refused" in line else f"{name}: read, expected a refusal"
        report.record(check, failure)
    return report


def _unity_made_mesh_failure(case: dict, completed: subprocess.CompletedProcess) -> str | None:
    if completed.returncode != SUCCEEDED:
        return f"{case['file']}: exit {completed.returncode}: {completed.stderr.strip()[:200]}"
    channel = next(channel for channel in json.loads(completed.stdout)["channels"] if channel["name"] == "uv0")
    matches = (channel["format"], channel["dimension"], channel["values"]) == (case["format"], case["dimension"], case["values"])
    return None if matches else f"{case['file']}: uv0 differs from what Unity reported"


def _unity_made_compressed_mesh_failure(case: dict, completed: subprocess.CompletedProcess) -> str | None:
    if completed.returncode != SUCCEEDED:
        return f"{case['file']}: exit {completed.returncode}: {completed.stderr.strip()[:200]}"
    produced = json.loads(completed.stdout)
    channels = {channel["name"]: channel["values"] for channel in produced["channels"]}
    matches = (produced["compression"], channels, produced["indices"]) == (case["compression"], case["channels"], case["indices"])
    return None if matches else f"{case['file']}: differs from what Unity decoded"


def _unity_json_failure(label: str, completed: subprocess.CompletedProcess, expected) -> str | None:
    if completed.returncode != SUCCEEDED:
        return f"{label}: exit {completed.returncode}: {completed.stderr.strip()[:200]}"
    try:
        produced = json.loads(completed.stdout)
    except json.JSONDecodeError:
        return f"{label}: the output is not JSON"
    return None if produced == expected else f"{label}: differs from the outline"


def _mesh_conversion_arguments(folder: Path, case: dict, target: Path) -> list[str]:
    options = case["options"]
    arguments = ["unity", "mesh-to-meshx", str(folder / case["file"]), str(target)]
    if "vertex_colour_profile" in options:
        arguments += ["--vertex-colours", options["vertex_colour_profile"].lower()]
    return arguments


def check_unity_mesh_conversion(language: Language, fixtures: Path, scratch: Path, written: Path) -> Report:
    """Each Unity-made mesh converted to a .meshx, and the meshes the library cannot hold refused by name."""
    report = Report()
    folder = fixtures / UNITY
    manifest = _json(folder / UNITY_MANIFEST)
    check = f"unity-mesh-conversion {language.name}"
    written.mkdir(parents=True, exist_ok=True)
    for position, case in enumerate(manifest["mesh_conversions"]):
        arguments = _mesh_conversion_arguments(folder, case, written / f"conversion_{position}.meshx")
        names = case["options"].get("bone_names")
        if names:
            names_file = scratch / f"conversion_{position}_bone_names.txt"
            names_file.write_text("".join(name + "\n" for name in names), encoding="utf-8")
            arguments += ["--bone-names", str(names_file)]
        completed = run_cli(language, arguments)
        counts = json.loads(completed.stdout) if completed.returncode == SUCCEEDED else None
        expected = {"vertices": len(case["mesh"]["positions"]), "submeshes": len(case["mesh"]["submeshes"]), "bones": len(case["mesh"]["bones"]),
                    "blend_shapes": len(case["mesh"]["blend_shapes"]), "uv_channels": len(case["mesh"]["uv_channels"])}
        failure = None if counts == expected else f"{case['file']}: exit {completed.returncode}, {completed.stderr.strip()[:200]}, counts {counts}, expected {expected}"
        report.record(check, failure)
    for case in manifest["mesh_conversion_refusals"]:
        arguments = _mesh_conversion_arguments(folder, case, scratch / "refused.meshx")
        names = case["options"].get("bone_names")
        if names:
            names_file = scratch / "refused_bone_names.txt"
            names_file.write_text("".join(name + "\n" for name in names), encoding="utf-8")
            arguments += ["--bone-names", str(names_file)]
        completed = run_cli(language, arguments)
        refused = completed.returncode == FAILED and case["message"] in completed.stderr
        report.record(check, None if refused else f"{case['file']}: exit {completed.returncode}, expected a refusal naming '{case['message']}', got '{completed.stderr.strip()[:200]}'")
    return report


def compare_unity_mesh_conversions(languages: list[Language], fixtures: Path, written_root: Path) -> Report:
    """The .meshx every language wrote for a case is the same bytes as the first language's."""
    report = Report()
    manifest = _json(fixtures / UNITY / UNITY_MANIFEST)
    first, others = languages[0], languages[1:]
    for position, case in enumerate(manifest["mesh_conversions"]):
        reference = (written_root / first.name / "unity_mesh_conversion" / f"conversion_{position}.meshx").read_bytes()
        for other in others:
            produced = (written_root / other.name / "unity_mesh_conversion" / f"conversion_{position}.meshx").read_bytes()
            failure = None if produced == reference else f"{case['file']}: {other.name} wrote different bytes than {first.name}"
            report.record("unity-mesh-conversion bytes", failure)
    return report


def check_misuse(language: Language, fixtures: Path, scratch: Path) -> Report:
    report = Report()
    for case in misuse_cases(fixtures, scratch):
        completed = run_cli(language, case.arguments)
        failure = None if completed.returncode == case.expected_exit else f"{case.label}: exit {completed.returncode}, expected {case.expected_exit}"
        if failure is None and case.absent and Path(case.absent).exists():
            failure = f"{case.label}: left {case.absent} behind"
        report.record(f"misuse {language.name}", failure)
    return report


# Each area's cases.json: the arguments ({case} is its folder, {out} a scratch one), the exit code, what stderr
# has to name for a refusal, and for a success the golden bytes of each file written.
def number_edge_cases(fixtures: Path) -> list[tuple[Path, dict]]:
    return [(manifest.parent, case) for manifest in sorted((fixtures / "number_edges").glob("*/cases.json")) for case in _json(manifest)["cases"]]


def check_number_edges(language: Language, fixtures: Path, scratch: Path) -> Report:
    report = Report()
    for index, (folder, case) in enumerate(number_edge_cases(fixtures)):
        out = scratch / f"number_edges{index}"
        out.mkdir(parents=True, exist_ok=True)
        completed = run_cli(language, [argument.replace("{case}", folder.as_posix()).replace("{out}", out.as_posix()) for argument in case["args"]])
        report.record(f"number edges {language.name}", _number_edge_failure(folder, case, out, completed))
    return report


def _number_edge_failure(folder: Path, case: dict, out: Path, completed: subprocess.CompletedProcess) -> str | None:
    label = f"{folder.name}/{case['name']}"
    if completed.returncode != case["exit"]:
        return f"{label}: exit {completed.returncode}, expected {case['exit']}: {completed.stderr.strip()[:200]}"
    missing = [text for text in case.get("stderr", []) if text not in completed.stderr]
    if missing:
        return f"{label}: the message does not name {missing}: {completed.stderr.strip()[:200]}"
    if case["exit"] == 0:
        if "stdout" in case and completed.stdout.strip() != (folder / case["stdout"]).read_text(encoding="utf-8").strip():
            return f"{label}: printed {completed.stdout.strip()[:200]!r}"
        return next((failure for name, golden in case.get("outputs", {}).items()
                     if (failure := _compared(f"{label}/{name}", out / name, folder / golden))), None)
    return f"{label}: the refusal left {left.name} behind" if (left := next(out.iterdir(), None)) else None


def _ran_then_compared(label: str, run_failure: str | None, produced: Path, expected: Path) -> str | None:
    if run_failure:
        return f"{label}: {run_failure}"
    return _compared(label, produced, expected)


def _compared(label: str, produced: Path, expected: Path) -> str | None:
    difference = compare_bytes(produced, expected)
    return difference and f"{label}: {difference}"


def _main_signature(record_path: Path) -> str | None:
    uri = _json(record_path).get("assetUri") if record_path.exists() else None
    return uri.rsplit("/", 1)[-1] if uri else None


def _json(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def build(languages: list[Language]) -> None:
    for language in languages:
        if language.build:
            print(f"building {language.name}", flush=True)
            subprocess.run(language.build, check=True, env={**os.environ, **language.env})


def run_all(languages: list[Language], fixtures: Path, keep_folder: Path | None) -> Report:
    with tempfile.TemporaryDirectory(prefix="resonite-assets-conformance-") as temporary:
        scratch_root = Path(temporary)
        written_root = keep_folder or scratch_root / "written"

        def run_language(language: Language) -> Report:
            scratch = scratch_root / language.name
            scratch.mkdir(parents=True, exist_ok=True)
            written = written_root / language.name
            shutil.rmtree(written, ignore_errors=True)
            report = check_decoding(language, fixtures, scratch)
            report.merge(check_writing(language, languages, fixtures, written, scratch))
            report.merge(check_packages(language, languages, fixtures, written, scratch))
            report.merge(check_import_checks(language, fixtures))
            report.merge(check_images(language, fixtures, scratch))
            report.merge(check_to_dds(language, fixtures, scratch))
            report.merge(check_json_input(language, fixtures, scratch))
            report.merge(check_unity(language, fixtures, scratch))
            report.merge(check_unity_materials(language, fixtures, scratch))
            report.merge(check_unity_texture_importers(language, fixtures, scratch))
            report.merge(check_unity_human_descriptions(language, fixtures, scratch))
            report.merge(check_unity_meshes(language, fixtures, scratch))
            report.merge(check_unity_mesh_conversion(language, fixtures, scratch, written / "unity_mesh_conversion"))
            report.merge(check_misuse(language, fixtures, scratch))
            report.merge(check_base64(language, fixtures, scratch))
            report.merge(check_number_edges(language, fixtures, scratch))
            return report

        report = Report()
        with ThreadPoolExecutor(max_workers=len(languages)) as pool:
            for language_report in pool.map(run_language, languages):
                report.merge(language_report)
        if len(languages) > 1:
            report.merge(compare_unity_mesh_conversions(languages, fixtures, written_root))
        return report


def print_report(report: Report) -> None:
    failed_checks: dict[str, int] = {}
    for failure in report.failures:
        check = failure.split(": ", 1)[0]
        failed_checks[check] = failed_checks.get(check, 0) + 1
    for check in sorted(set(report.passed) | set(failed_checks)):
        print(f"{check:40} {report.passed.get(check, 0):4} passed {failed_checks.get(check, 0):4} failed")
    for failure in report.failures:
        print(f"  FAIL {failure}")
    print(f"total: {sum(report.passed.values())} passed, {len(report.failures)} failed")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--languages", help="comma-separated names from the languages file; default all")
    parser.add_argument("--languages-file", type=Path, default=DEFAULT_LANGUAGES_FILE)
    parser.add_argument("--fixtures", type=Path, default=DEFAULT_FIXTURES)
    parser.add_argument("--build", action="store_true", help="build each language before checking it")
    parser.add_argument("--keep", nargs="?", const=DEFAULT_KEEP_FOLDER, type=Path, help="keep written files, by default under conformance/out")
    options = parser.parse_args(argv)

    languages = load_languages(options.languages_file, REPOSITORY_ROOT, options.languages.split(",") if options.languages else None)
    if options.build:
        build(languages)
    report = run_all(languages, options.fixtures.resolve(), options.keep.resolve() if options.keep else None)
    print_report(report)
    return 0 if not report.failures else 1


if __name__ == "__main__":
    sys.exit(main())
