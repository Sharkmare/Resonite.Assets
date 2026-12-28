from __future__ import annotations

import os
import subprocess
import tempfile
import dataclasses
from dataclasses import dataclass, field
from pathlib import Path

from .ids import ALL_FINDING_IDS, BLEND_EXPORT_FAILED, BLEND_WITHOUT_BLENDER, FINDING_IDS
from .gltf import check_file
from .report import ImportCheckOptions, ImportCheckReport, ImportFinding, _refuse_unknown_ids


# Where Elements.Assets.BlenderInterface looks after Tools\Blender in the client's folder.
ENGINE_SEARCH_LOCATIONS = (r"C:\Program Files", r"C:\Program Files (x86)", r"C:\Program Files (x86)\Steam\steamapps\common\Blender")
BLENDER_EXECUTABLE = "blender.exe"
FOUNDATION_FOLDER = "blender foundation"
DEFAULT_CLIENT_DIRECTORY = r"C:\Program Files (x86)\Steam\steamapps\common\Resonite"
DEFAULT_EXPORT_TIMEOUT_SECONDS = 600


# Searches as BlenderInterface does, in the unsorted directory order the engine sees.
def find_blender(client_directory: str | Path, search_locations=None) -> str | None:
    local = Path(client_directory) / "Tools" / "Blender" / BLENDER_EXECUTABLE
    if local.is_file():
        return str(local)
    for location in ENGINE_SEARCH_LOCATIONS if search_locations is None else search_locations:
        if not os.path.isdir(location):
            continue
        if "blender" not in str(location).lower():
            for foundation in os.scandir(location):
                if not foundation.is_dir() or FOUNDATION_FOLDER not in foundation.name.lower():
                    continue
                for version in os.scandir(foundation.path):
                    candidate = Path(version.path) / BLENDER_EXECUTABLE
                    if version.is_dir() and candidate.is_file():
                        return str(candidate)
        direct = Path(location) / BLENDER_EXECUTABLE
        if direct.is_file():
            return str(direct)
    return None


@dataclass
class BlendCheckOptions:
    import_options: ImportCheckOptions = field(default_factory=ImportCheckOptions)
    # The Blender to export with, found the way the engine finds it when left out.
    blender: str | None = None
    # The folder the client runs from, whose Tools\Blender the engine looks in first.
    client_directory: str = field(default_factory=lambda: os.environ.get("RESONITE_DIR", DEFAULT_CLIENT_DIRECTORY))
    search_locations: tuple[str, ...] | list[str] | None = None
    # The engine waits for Blender without a limit, but a check gives up after this and raises.
    export_timeout_seconds: float = DEFAULT_EXPORT_TIMEOUT_SECONDS


@dataclass
class BlendImportReport:
    blender: str | None
    export_exit_code: int | None
    report: ImportCheckReport


# BlenderInterface.ExportToGLTF's script, escaping above U+007F per UTF-16 unit as .NET does.
def export_script(output: str) -> str:
    escaped = output.replace("/", "\\").replace("\\", "\\\\")
    units = escaped.encode("utf-16-le")
    text = "".join(chr(unit) if unit <= 0x7F else f"\\u{unit:04x}"
                   for unit in (int.from_bytes(units[index:index + 2], "little") for index in range(0, len(units), 2)))
    return 'import bpy\nbpy.ops.export_scene.gltf(filepath=u"' + text + '")'


# Returns Blender's exit code, and the glb exists only if the export worked.
def export_to_glb(blender: str, blend_path: str | Path, glb_path: str | Path, timeout_seconds: float) -> int:
    source, output = Path(blend_path).resolve(), Path(glb_path).resolve()
    script = output.with_suffix(".export.py")
    script.write_text(export_script(str(output)), encoding="utf-8", newline="\n")
    try:
        completed = subprocess.run([blender, "--disable-autoexec", str(source), "--background", "--python", str(script)],
                                   capture_output=True, timeout=timeout_seconds, check=False)
        return completed.returncode
    finally:
        script.unlink(missing_ok=True)


def check_blend(blend_path: str | Path, options: BlendCheckOptions | None = None) -> BlendImportReport:
    options = options or BlendCheckOptions()
    if not Path(blend_path).is_file():
        raise FileNotFoundError(blend_path)
    fixed = options.import_options.fixed_findings
    _refuse_unknown_ids(fixed, ALL_FINDING_IDS)
    gltf_options = dataclasses.replace(options.import_options,
                                       fixed_findings=[finding_id for finding_id in fixed if finding_id in FINDING_IDS])

    blender = options.blender or find_blender(options.client_directory, options.search_locations)
    if blender is None:
        return BlendImportReport(None, None, _only(BLEND_WITHOUT_BLENDER, fixed))
    with tempfile.TemporaryDirectory(prefix="resonite-assets-blend-") as folder:
        glb = Path(folder) / "export.glb"
        exit_code = export_to_glb(blender, blend_path, glb, options.export_timeout_seconds)
        report = check_file(glb, gltf_options) if glb.is_file() else _only(BLEND_EXPORT_FAILED, fixed)
    return BlendImportReport(blender, exit_code, report)


def _only(finding_id: str, fixed) -> ImportCheckReport:
    return ImportCheckReport([] if finding_id in fixed else [ImportFinding(finding_id, 1)])
