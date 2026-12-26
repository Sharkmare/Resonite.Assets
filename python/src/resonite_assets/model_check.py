from __future__ import annotations

import json
import math
import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import TextIO

import numpy as np

from . import import_checks
from .import_checks import BlendCheckOptions, ImportCheckOptions

# The check ran and the engine would refuse the file or crash on it.
REFUSED = 3
# The check ran and reported a finding the caller named with --fail-on.
FLAGGED = 4

GLTF, FBX, BLEND = "gltf", "fbx", "blend"
DECIMAL = re.compile(r"[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][+-]?[0-9]+)?")


class UsageError(Exception):
    pass


@dataclass
class CheckArguments:
    import_vertex_colours: bool = False
    fixed_findings: list[str] = field(default_factory=list)
    blender: str | None = None
    fail_on: list[str] = field(default_factory=list)
    accepted_strips: list[str] = field(default_factory=list)
    accept_strips_below: float = 0.0
    expected_materials: dict[str, list[str]] = field(default_factory=dict)


def run(model: str, arguments: list[str], output: TextIO) -> int:
    """resonite-assets check, which validates arguments before the model opens so a bad one exits 2."""
    kind = _kind(model)
    parsed = parse_arguments(arguments, kind)
    known = {GLTF: import_checks.FINDING_IDS, FBX: import_checks.FBX_CHECK_FINDING_IDS, BLEND: import_checks.ALL_FINDING_IDS}[kind]
    fixed = [finding_id for finding_id in parsed.fixed_findings if finding_id in known]
    import_options = ImportCheckOptions(parsed.import_vertex_colours, fixed, parsed.expected_materials, parsed.accepted_strips,
                                        parsed.accept_strips_below)
    if kind == BLEND:
        blend_report = import_checks.check_blend(model, BlendCheckOptions(import_options, parsed.blender))
        report = blend_report.report
        document = {"imports": report.imports_at_all, "blender": blend_report.blender,
                    "export_exit_code": blend_report.export_exit_code}
    else:
        check = import_checks.check_fbx_file if kind == FBX else import_checks.check_file
        report = check(model, import_options)
        document = {"imports": report.imports_at_all}
    document["findings"] = {finding.id: finding.count for finding in report.findings}
    names = {finding.id: list(finding.names) for finding in report.findings if finding.names}
    if names:
        document["names"] = names
    output.write(json.dumps(document, indent=2) + "\n")
    if not report.imports_at_all:
        return REFUSED
    return FLAGGED if any(finding.id in parsed.fail_on for finding in report.findings) else 0


def _kind(model: str) -> str:
    extension = Path(model).suffix.lower()
    kind = {".glb": GLTF, ".gltf": GLTF, ".fbx": FBX, ".blend": BLEND}.get(extension)
    if kind is None:
        raise UsageError(f"check reads .glb, .gltf, .fbx and .blend files, not {extension}.")
    return kind


def parse_arguments(arguments: list[str], kind: str) -> CheckArguments:
    parsed = CheckArguments()
    index = 0
    while index < len(arguments):
        option = arguments[index]
        has_value = index + 1 < len(arguments)
        if option == "--import-vertex-colours":
            parsed.import_vertex_colours = True
        elif option == "--fixed" and has_value:
            index += 1
            parsed.fixed_findings.extend(finding_id for finding_id in arguments[index].split(",") if finding_id)
        elif option == "--fail-on" and has_value:
            index += 1
            parsed.fail_on.extend(finding_id for finding_id in arguments[index].split(",") if finding_id)
        elif option == "--accept-strip" and has_value:
            index += 1
            parsed.accepted_strips.append(arguments[index])
        elif option == "--accept-strips-below" and has_value:
            index += 1
            parsed.accept_strips_below = _distance(arguments[index])
        elif option == "--expect-materials" and has_value:
            index += 1
            parsed.expected_materials = _expected_materials(arguments[index])
        elif option == "--blender" and has_value:
            if kind != BLEND:
                raise UsageError("--blender is for .blend files.")
            index += 1
            parsed.blender = arguments[index]
        else:
            raise UsageError(f"Unknown options: {' '.join(arguments[index:])}")
        index += 1
    unknown = list(dict.fromkeys(finding_id for finding_id in parsed.fixed_findings + parsed.fail_on
                                 if finding_id not in import_checks.ALL_FINDING_IDS))
    if unknown:
        raise UsageError(f"Unknown finding ids: {', '.join(unknown)}.")
    return parsed


# An ASCII decimal with no spaces or separators, rounded to float32 before any range check.
def parse_decimal(text: str) -> float | None:
    if not DECIMAL.fullmatch(text):
        return None
    with np.errstate(over="ignore"):
        value = float(np.float32(float(text)))
    return value if math.isfinite(value) else None


def _distance(text: str) -> float:
    distance = parse_decimal(text)
    if distance is None or distance < 0:
        raise UsageError(f"--accept-strips-below takes a distance in mesh units, zero or more, not '{text}'.")
    return distance


def _expected_materials(path: str) -> dict[str, list[str]]:
    try:
        expected = import_checks.read_expected_materials(path)
    except (OSError, ValueError) as error:
        raise UsageError(f"--expect-materials: {error}") from error
    unknown = list(dict.fromkeys(slot for slots in expected.values() for slot in slots if slot not in import_checks.TEXTURE_SLOTS))
    if unknown:
        raise UsageError(f"Unknown texture slots: {', '.join(unknown)}; known are {', '.join(import_checks.TEXTURE_SLOTS)}.")
    return expected
