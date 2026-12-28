from __future__ import annotations

import json
import math
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from .. import jsontext
from ..meshes import BlendShape, Mesh
from .ids import BLEND_FINDING_IDS, BLOCKING


# The material textures the engine maps, by the name of their texture info in glTF without "Texture".
TEXTURE_SLOTS = ("baseColor", "metallicRoughness", "normal", "occlusion", "emissive")

# MeshX.IsValidBlendshapeValue keeps a shape when some delta component reaches this, in mesh units.
BLENDSHAPE_KEEP_THRESHOLD = np.float32(0.001)


@dataclass
class ImportCheckOptions:
    # Off as in ModelImportSettings.PBS, since only with it on are vertex colours linearised twice.
    import_vertex_colours: bool = False
    # Findings a client no longer has because a mod there fixes them, each a known finding id.
    fixed_findings: tuple[str, ...] | list[str] = ()
    # The caller's own demand on the file: each named material must have a texture in each slot.
    expected_materials: dict[str, list[str]] = field(default_factory=dict)
    # Blendshapes the caller agreed to lose to the import's strip, each a shape name or "mesh/shape".
    accepted_strips: tuple[str, ...] | list[str] = ()
    # A stripped blendshape whose largest delta component is under this is accepted too.
    accept_strips_below: float = 0.0


# A JSON object from material name to the texture slots it must have.
def read_expected_materials(path: str | Path) -> dict[str, list[str]]:
    document = json.loads(jsontext.checked_text(Path(path).read_bytes()))
    if not isinstance(document, dict):
        raise ValueError(f"{path}: expected materials are a JSON object from material name to an array of texture slots.")
    for material, slots in document.items():
        if not isinstance(slots, list) or not all(isinstance(slot, str) for slot in slots):
            raise ValueError(f"{path}: material '{material}' needs an array of texture slot names.")
    return document


# names lists what was counted, for the findings whose items have a name a caller acts on.
@dataclass(frozen=True)
class ImportFinding:
    id: str
    count: int
    names: tuple[str, ...] = ()


@dataclass
class ImportCheckReport:
    findings: list[ImportFinding] = field(default_factory=list)

    @property
    def imports_at_all(self) -> bool:
        return not any(finding.id in BLOCKING or finding.id in BLEND_FINDING_IDS for finding in self.findings)


def _validate(options: ImportCheckOptions, known_ids: tuple[str, ...]) -> None:
    _refuse_unknown_ids(options.fixed_findings, known_ids)
    _refuse_unknown_slots(options)
    if not math.isfinite(options.accept_strips_below) or options.accept_strips_below < 0:
        raise ValueError("accept_strips_below is a distance in mesh units, zero or more.")


def _name(counts: dict[str, int], names: dict[str, list[str]], finding_id: str, name: str) -> None:
    counts[finding_id] += 1
    names[finding_id].append(name)


def _refuse_unknown_ids(finding_ids, known_ids: tuple[str, ...]) -> None:
    unknown = sorted(set(finding_ids) - set(known_ids))
    if unknown:
        raise ValueError(f"Unknown finding ids: {', '.join(unknown)}.")


def unknown_slots_message(unknown_slots: list[str]) -> str:
    return f"Unknown texture slots: {', '.join(unknown_slots)}; known are {', '.join(TEXTURE_SLOTS)}."


def _refuse_unknown_slots(options: ImportCheckOptions) -> None:
    unknown_slots = sorted({slot for slots in options.expected_materials.values() for slot in slots} - set(TEXTURE_SLOTS))
    if unknown_slots:
        raise ValueError(unknown_slots_message(unknown_slots))


# Whether the import strips the shape without the caller having accepted that.
def _strips(mesh: Mesh, shape: BlendShape, name: str, mesh_label: str, options: ImportCheckOptions) -> bool:
    largest = _largest_delta(mesh, shape)
    accepted = (largest < options.accept_strips_below or name in options.accepted_strips
                or f"{mesh_label}/{name}" in options.accepted_strips)
    return largest < BLENDSHAPE_KEEP_THRESHOLD and not accepted


# MeshX.StripEmptyBlendshapes measures ImportMesh's float32 deltas (docs/formats/gltf.md).
def _largest_delta(mesh: Mesh, shape: BlendShape) -> np.float32:
    count = mesh.vertex_count
    base_positions = np.asarray(mesh.positions, np.float32)
    largest = np.float32(0)
    for frame in shape.frames:
        positions = frame.dense(frame.position_deltas, count).astype(np.float32, copy=False)
        largest = max(largest, _largest_component((base_positions + positions) - base_positions))
        normals = frame.dense(frame.normal_deltas, count) if shape.has_normals else None
        if normals is not None and mesh.normals is not None:
            base_normals = np.asarray(mesh.normals, np.float32)
            largest = max(largest, _largest_component(
                _normalized(base_normals + normals.astype(np.float32, copy=False)) - _normalized(base_normals)))
    return largest


# Order matters for a NaN, as in the engine, and a NaN never becomes the largest.
def _largest_component(deltas: np.ndarray) -> np.float32:
    x, y, z = np.abs(deltas).reshape(-1, 3).T
    rows = np.where(y > x, np.where(y > z, y, z), np.where(x > z, x, z))
    return np.float32(np.fmax.reduce(rows, initial=0))


# float3.Normalized keeps zero and scales the rest by 1 / sqrt(x*x + y*y + z*z), left to right.
def _normalized(rows: np.ndarray) -> np.ndarray:
    x, y, z = rows[:, 0], rows[:, 1], rows[:, 2]
    length = np.sqrt((x * x + y * y) + z * z)
    zero = (x == 0) & (y == 0) & (z == 0)
    with np.errstate(divide="ignore"):
        scale = np.where(zero, np.float32(1), np.float32(1) / length).astype(np.float32)
    return rows * scale[:, None]
