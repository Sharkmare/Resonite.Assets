from __future__ import annotations

import json
from dataclasses import dataclass, field
from pathlib import Path
from typing import TextIO

from . import import_checks
from .import_checks import BlendCheckOptions, ImportCheckOptions

# The check ran and the engine would refuse the file or crash on it.
REFUSED = 3


class UsageError(Exception):
    pass


@dataclass
class CheckArguments:
    import_vertex_colours: bool = False
    fixed_findings: list[str] = field(default_factory=list)
    blender: str | None = None


# resonite-assets check: what Resonite's model import does to a glTF, glb or .blend file, written as a JSON report.
# Arguments are checked before the model is opened, so a bad one exits 2 even when the model is missing.
def run(model: str, arguments: list[str], output: TextIO) -> int:
    is_blend = _is_blend(model)
    parsed = parse_arguments(arguments, is_blend)
    fixed = [finding_id for finding_id in parsed.fixed_findings if is_blend or finding_id in import_checks.FINDING_IDS]
    import_options = ImportCheckOptions(parsed.import_vertex_colours, fixed)
    if is_blend:
        blend_report = import_checks.check_blend(model, BlendCheckOptions(import_options, parsed.blender))
        report = blend_report.report
        document = {"imports": report.imports_at_all, "blender": blend_report.blender,
                    "export_exit_code": blend_report.export_exit_code}
    else:
        report = import_checks.check_file(model, import_options)
        document = {"imports": report.imports_at_all}
    document["findings"] = {finding.id: finding.count for finding in report.findings}
    output.write(json.dumps(document, indent=2) + "\n")
    return 0 if report.imports_at_all else REFUSED


def _is_blend(model: str) -> bool:
    extension = Path(model).suffix.lower()
    if extension in (".glb", ".gltf"):
        return False
    if extension == ".blend":
        return True
    raise UsageError(f"check reads .glb, .gltf and .blend files, not {extension}.")


def parse_arguments(arguments: list[str], is_blend: bool) -> CheckArguments:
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
        elif option == "--blender" and has_value:
            if not is_blend:
                raise UsageError("--blender is for .blend files.")
            index += 1
            parsed.blender = arguments[index]
        else:
            raise UsageError(f"Unknown options: {' '.join(arguments[index:])}")
        index += 1
    unknown = [finding_id for finding_id in parsed.fixed_findings if finding_id not in import_checks.ALL_FINDING_IDS]
    if unknown:
        raise UsageError(f"Unknown finding ids: {', '.join(unknown)}.")
    return parsed
