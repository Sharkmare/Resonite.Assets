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


import known_bugs  # noqa: E402

FINDINGS = check_catalog.load_json(known_bugs.FINDINGS)


def finding(findings, finding_id):
    return next(candidate for candidate in findings["findings"] if candidate["id"] == finding_id)


def test_the_findings_catalog_passes():
    assert known_bugs.finding_problems(FINDINGS) == []


@pytest.mark.parametrize(
    "break_it, expected",
    [
        (lambda findings: finding(findings, "negative-texcoord").update(effect="explodes"), "effect 'explodes'"),
        (lambda findings: finding(findings, "negative-texcoord").update(kind="feature"), "kind 'feature'"),
        (lambda findings: finding(findings, "negative-texcoord").update(proof="hunch"), "proof 'hunch'"),
        (lambda findings: finding(findings, "negative-texcoord").update(id="Negative_Texcoord"), "not kebab-case"),
        (lambda findings: finding(findings, "negative-texcoord").pop("workaround"), "missing workaround"),
        (lambda findings: finding(findings, "negative-texcoord").update(responsible=[]), "names nobody responsible"),
        (lambda findings: finding(findings, "negative-texcoord")["responsible"][0].update(party="unity"), "party 'unity' has no tracker"),
        (lambda findings: finding(findings, "negative-texcoord")["responsible"][0]["issues"][0].update(url="https://github.com/assimp/assimp/issues/1"), "is not on"),
        (lambda findings: finding(findings, "negative-texcoord")["responsible"][0]["issues"][0].update(state="maybe"), "has state 'maybe'"),
        (lambda findings: finding(findings, "negative-texcoord")["responsible"][0]["issues"][0].pop("checked"), "has no checked date"),
        (lambda findings: finding(findings, "morph-target-weights-ignored")["fixed_by"].pop("setting"), "fixed_by needs a mod and a setting"),
        (lambda findings: findings["findings"].append(copy.deepcopy(finding(findings, "negative-texcoord"))), "id appears twice"),
        (lambda findings: finding(findings, "negative-texcoord").pop("package"), "missing package"),
        (lambda findings: finding(findings, "negative-texcoord")["package"].update(route="maybe"), "package route 'maybe'"),
        (lambda findings: finding(findings, "negative-texcoord")["package"].update(proof="hunch"), "package proof 'hunch'"),
        (lambda findings: finding(findings, "negative-texcoord")["package"].update(how=""), "says nothing of how"),
        (lambda findings: finding(findings, "negative-texcoord")["package"].pop("test"), "needs an engine-oracle test"),
        (lambda findings: finding(findings, "neutral-bone-vertices")["package"].update(route="avoids"), "needs an engine-oracle test"),
        (lambda findings: finding(findings, "negative-texcoord")["package"].update(test="NoSuchTest"), "'NoSuchTest' is not an engine test"),
        (lambda findings: finding(findings, "negative-texcoord")["package"].update(repository="Resonite.Nowhere"), "repository 'Resonite.Nowhere' is not one of"),
        (lambda findings: finding(findings, "negative-texcoord")["package"].update(repository="Resonite.Objects", test="Not a name"), "'Not a name' is not a test name"),
        (lambda findings: finding(findings, "neutral-bone-vertices")["package"].update(repository="Resonite.Objects"), "names no test"),
    ],
)
def test_a_broken_finding_is_reported(break_it, expected):
    findings = copy.deepcopy(FINDINGS)
    break_it(findings)
    assert any(expected in problem for problem in known_bugs.finding_problems(findings))


def test_a_test_in_another_repository_is_not_looked_up_here():
    findings = copy.deepcopy(FINDINGS)
    finding(findings, "negative-texcoord")["package"].update(repository="Resonite.Objects", test="An_unlit_material_is_unlit")
    assert known_bugs.finding_problems(findings) == []
    document = known_bugs.render_known_bugs(findings)
    assert "engine test `An_unlit_material_is_unlit` in [Resonite.Objects](https://github.com/Sharkmare/Resonite.Objects)" in document


def test_every_package_test_is_found_in_the_engine_tests():
    named = {item["package"]["test"] for item in FINDINGS["findings"] if "test" in item["package"] and "repository" not in item["package"]}
    assert named and named <= known_bugs.engine_test_names()


def test_the_package_route_is_on_the_page():
    document = known_bugs.render_known_bugs(FINDINGS)
    assert "- As a package (avoids): The engine strips no blendshape when it loads a mesh asset" in document
    assert "Proof: engine test `AFaintBlendshapeSurvivesTheMeshLoad`" in document


def test_a_finding_without_an_issue_links_to_the_new_issue_page():
    document = known_bugs.render_known_bugs(FINDINGS)
    assert "[File one](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/new/choose)" in document
    assert "[Resonite-Issues#5175](https://github.com/Yellow-Dog-Man/Resonite-Issues/issues/5175)" in document


def test_the_fixed_by_mod_is_named_with_its_finding_id():
    document = known_bugs.render_known_bugs(FINDINGS)
    assert "Fixed by the mod EX0EngineFix (setting `GltfBlendShapeWeights`): pass `morph-target-weights-ignored`" in document


def checkout_with(folder, *names):
    folder.mkdir(parents=True)
    (folder / "Tests.cs").write_text("".join(f"    public void {name}() {{ }}\n" for name in names), encoding="utf-8")
    return folder


def test_a_cited_test_missing_from_the_checkout_is_reported(tmp_path):
    findings = copy.deepcopy(FINDINGS)
    finding(findings, "negative-texcoord")["package"].update(repository="Resonite.Objects", test="Not_in_the_checkout")
    cited = {item["package"]["test"] for item in findings["findings"] if item["package"].get("repository") == "Resonite.Objects"}
    checkout = checkout_with(tmp_path / "Resonite.Objects", *(cited - {"Not_in_the_checkout"}))

    problems, notices = known_bugs.cross_repository_problems(findings, {"Resonite.Objects": checkout})

    assert problems == [f"negative-texcoord: package test 'Not_in_the_checkout' is not in Resonite.Objects at {checkout} (working tree)"]
    assert notices == [f"Resonite.Objects: {len(cited) - 1} of {len(cited)} test names found in {checkout} (working tree)"]


def test_without_a_checkout_the_lookup_is_skipped_with_a_notice():
    problems, notices = known_bugs.cross_repository_problems(FINDINGS, {"Resonite.Objects": None})
    assert problems == []
    assert notices[0].startswith("Resonite.Objects: no checkout found")


def test_a_checkout_is_found_by_flag_then_environment_then_sibling(tmp_path):
    sibling = (tmp_path / "Resonite.Objects")
    sibling.mkdir()
    variable = {known_bugs.checkout_variable("Resonite.Objects"): str(tmp_path / "from-environment")}
    assert known_bugs.checkout_variable("Resonite.Objects") == "CHECKOUT_RESONITE_OBJECTS"
    assert known_bugs.find_checkout("Resonite.Objects", "given", variable, tmp_path) == Path("given")
    assert known_bugs.find_checkout("Resonite.Objects", None, variable, tmp_path) == tmp_path / "from-environment"
    assert known_bugs.find_checkout("Resonite.Objects", None, {}, tmp_path) == sibling
    assert known_bugs.find_checkout("Resonite.Nowhere", None, {}, tmp_path) is None
    with pytest.raises(SystemExit):
        check_catalog.checkouts(FINDINGS, ["Resonite.Objects"])
