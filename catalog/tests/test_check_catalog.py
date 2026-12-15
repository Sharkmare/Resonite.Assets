import copy
import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import check_catalog  # noqa: E402

CATALOG = check_catalog.load_json(check_catalog.CATALOG)
ENGINE_TABLE = check_catalog.load_json(check_catalog.ENGINE_TABLE)
SECTIONS = check_catalog.roadmap_sections(check_catalog.ROADMAP.read_text(encoding="utf-8"))


def entry(catalog, format_id):
    return next(candidate for candidate in catalog["formats"] if candidate["id"] == format_id)


def all_problems(catalog):
    return check_catalog.format_problems(catalog, ENGINE_TABLE, check_catalog.ROOT, SECTIONS) + check_catalog.conversion_problems(catalog, SECTIONS)


def test_the_catalog_and_its_doc_pass():
    assert check_catalog.main([]) == 0


@pytest.mark.parametrize(
    "break_it, expected",
    [
        (lambda catalog: entry(catalog, "glb").update(engine_class="Texture"), "the engine files .glb under Model"),
        (lambda catalog: entry(catalog, "glb").pop("engine_secondary_class"), "the engine files .glb under GaussianSplat"),
        (lambda catalog: entry(catalog, "unity-anim").update(engine_class="Animation"), "the engine files .anim under None"),
        (lambda catalog: entry(catalog, "frsplt").pop("roadmap"), "frsplt: planned without a ROADMAP.md section"),
        (lambda catalog: entry(catalog, "frsplt").update(roadmap="splats"), "frsplt: planned without a ROADMAP.md section"),
        (lambda catalog: entry(catalog, "meshx").update(fixtures="fixtures/none"), "meshx: implemented, but its fixtures"),
        (lambda catalog: entry(catalog, "obj").update(extensions=["obj", "meshx"]), "extension .meshx belongs to another format"),
        (lambda catalog: entry(catalog, "png").update(origin="unity"), "png: origin 'unity'"),
        (lambda catalog: entry(catalog, "meshx").update(wiki="https://example.com/MeshX"), "meshx: wiki link"),
        (lambda catalog: catalog["conversions"].append({"from": "glb", "to": "nowhere", "status": "planned", "roadmap": "gltf-and-meshx"}), "names a format the catalog does not have"),
        (lambda catalog: catalog["conversions"].append({"from": "glb", "to": "meshx", "status": "implemented"}), "implemented between formats that are not both implemented"),
        (lambda catalog: catalog["conversions"].append({"from": "animx", "to": "animj", "status": "implemented"}), "implemented without a losses list"),
    ],
)
def test_a_broken_catalog_is_refused(break_it, expected):
    broken = copy.deepcopy(CATALOG)
    break_it(broken)
    assert any(expected in problem for problem in all_problems(broken)), all_problems(broken)


def test_a_stale_doc_is_refused(tmp_path, monkeypatch):
    stale = tmp_path / "README.md"
    stale.write_text(check_catalog.FORMATS_DOC.read_text(encoding="utf-8").replace("| .meshx |", "| .mesh |"), encoding="utf-8")
    monkeypatch.setattr(check_catalog, "FORMATS_DOC", stale)
    monkeypatch.setattr(check_catalog, "ROOT", tmp_path)
    assert check_catalog.main([]) == 1


def test_every_engine_class_in_the_catalog_exists():
    measured = set(ENGINE_TABLE["classes"])
    named = {candidate.get(field) for candidate in CATALOG["formats"] for field in ("engine_class", "engine_secondary_class")} - {None}
    assert named <= measured
