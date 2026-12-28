import json
import sys

import pytest
from conftest import REPOSITORY_ROOT, fixture_path

from resonite_assets import import_checks
from resonite_assets.import_checks import ImportCheckOptions

MANIFEST = json.loads(fixture_path("import_checks/cases.json").read_text(encoding="utf-8"))
FBX_MANIFEST = json.loads(fixture_path("fbx/checks.json").read_text(encoding="utf-8"))
CATALOG = json.loads((REPOSITORY_ROOT / "catalog" / "import_findings.json").read_text(encoding="utf-8"))


def report(name, options=None):
    return import_checks.check_file(fixture_path(f"import_checks/{name}"), options)


def as_counts(checked):
    return {finding.id: finding.count for finding in checked.findings}


def manifest_options(case, folder="import_checks"):
    options = case["options"]
    expected = options.get("expect_materials")
    return ImportCheckOptions(
        accepted_strips=options.get("accept_strips", []), accept_strips_below=options.get("accept_strips_below", 0.0),
        expected_materials=import_checks.read_expected_materials(fixture_path(f"{folder}/{expected}")) if expected else {})


@pytest.mark.parametrize("case", MANIFEST["cases"], ids=lambda case: case["name"])
def test_reports_the_findings_the_manifest_lists(case):
    checked = report(case["input"], manifest_options(case))
    assert as_counts(checked) == case["findings"]
    assert {finding.id: list(finding.names) for finding in checked.findings if finding.names} == case.get("names", {})


@pytest.mark.parametrize("case", FBX_MANIFEST["cases"], ids=lambda case: case["name"])
def test_the_fbx_check_reports_the_findings_the_manifest_lists(case):
    checked = import_checks.check_fbx_file(fixture_path(f"fbx/{case['input']}"), manifest_options(case, "fbx"))
    assert checked.imports_at_all == case["imports"]
    assert as_counts(checked) == case["findings"]
    assert [finding.id for finding in checked.findings] == [each for each in import_checks.FBX_CHECK_FINDING_IDS if each in case["findings"]]
    assert {finding.id: list(finding.names) for finding in checked.findings if finding.names} == case.get("names", {})


def test_an_unknown_texture_slot_is_refused():
    with pytest.raises(ValueError):
        report("clean_triangle.glb", ImportCheckOptions(expected_materials={"Material": ["albedo"]}))


def test_a_negative_strip_distance_is_refused():
    with pytest.raises(ValueError):
        report("faint_blendshape.glb", ImportCheckOptions(accept_strips_below=-1.0))


# Accepting below the shape's own delta keeps it reported: the distance is a bound, not a switch.
def test_a_strip_distance_under_the_shape_accepts_nothing():
    assert as_counts(report("faint_blendshape.glb", ImportCheckOptions(accept_strips_below=0.0008))) == {
        import_checks.EMPTY_BLENDSHAPE_STRIPPED: 1}


def test_expected_materials_must_be_an_object_of_slot_arrays(tmp_path):
    path = tmp_path / "expected.json"
    path.write_text('{"Material": "baseColor"}', encoding="utf-8")
    with pytest.raises(ValueError):
        import_checks.read_expected_materials(path)


def test_a_fixed_finding_is_not_reported():
    options = ImportCheckOptions(fixed_findings=[import_checks.MORPH_TARGET_WEIGHTS_IGNORED])
    assert report("morph_target_weights.glb", options).findings == []


def test_an_unknown_fixed_finding_is_refused():
    with pytest.raises(ValueError, match="no-such-finding"):
        report("clean_triangle.glb", ImportCheckOptions(fixed_findings=["no-such-finding"]))


def test_importing_colours_reports_the_double_linearisation():
    options = ImportCheckOptions(import_vertex_colours=True)
    assert as_counts(report("vertex_colours.glb", options)) == {import_checks.VERTEX_COLOURS_LINEARISED_TWICE: 4}


def test_blockers_say_the_file_does_not_import():
    assert not report("negative_texcoord.glb").imports_at_all
    assert report("faint_blendshape.glb").imports_at_all


def test_every_finding_is_catalogued():
    assert sorted(finding["id"] for finding in CATALOG["findings"]) == sorted(import_checks.ALL_FINDING_IDS)


def blend(name):
    return fixture_path(f"blend/{name}.blend")


def fake_executable(root, *folders):
    folder = root.joinpath(*folders)
    folder.mkdir(parents=True)
    executable = folder / "blender.exe"
    executable.write_bytes(b"")
    return str(executable)


def no_blender_anywhere(root, import_options=None):
    return import_checks.BlendCheckOptions(import_options=import_options or ImportCheckOptions(),
                                           client_directory=str(root / "client"), search_locations=[])


def test_the_clients_own_tools_folder_comes_first(tmp_path):
    tools = fake_executable(tmp_path, "client", "Tools", "Blender")
    fake_executable(tmp_path, "programs", "Blender Foundation", "Blender 4.4")
    assert import_checks.find_blender(tmp_path / "client", [str(tmp_path / "programs")]) == tools


def test_a_foundation_folder_is_searched_one_level_down(tmp_path):
    installed = fake_executable(tmp_path, "programs", "Blender Foundation", "Blender 4.4")
    assert import_checks.find_blender(tmp_path / "client", [str(tmp_path / "programs")]) == installed


def test_a_location_named_for_blender_is_used_directly(tmp_path):
    steam = fake_executable(tmp_path, "steam", "Blender")
    assert import_checks.find_blender(tmp_path / "client", [str(tmp_path / "missing"), str(tmp_path / "steam" / "Blender")]) == steam


def test_a_location_whose_path_says_blender_is_not_searched_for_a_foundation(tmp_path):
    fake_executable(tmp_path, "Blender Tools", "programs", "Blender Foundation", "Blender 4.4")
    assert import_checks.find_blender(tmp_path / "client", [str(tmp_path / "Blender Tools" / "programs")]) is None


def test_an_executable_outside_a_foundation_folder_is_not_found(tmp_path):
    fake_executable(tmp_path, "programs", "Tools", "Blender 4.4")
    assert import_checks.find_blender(tmp_path / "client", [str(tmp_path / "programs")]) is None


def test_without_blender_the_file_is_refused(tmp_path):
    checked = import_checks.check_blend(blend("textured_triangle"), no_blender_anywhere(tmp_path))
    assert checked.blender is None
    assert as_counts(checked.report) == {import_checks.BLEND_WITHOUT_BLENDER: 1}
    assert not checked.report.imports_at_all


def test_a_fixed_blend_finding_is_not_reported(tmp_path):
    options = no_blender_anywhere(tmp_path, ImportCheckOptions(fixed_findings=[import_checks.BLEND_WITHOUT_BLENDER]))
    assert import_checks.check_blend(blend("textured_triangle"), options).report.findings == []


def test_an_unknown_fixed_blend_finding_is_refused(tmp_path):
    with pytest.raises(ValueError, match="no-such-finding"):
        import_checks.check_blend(blend("textured_triangle"), no_blender_anywhere(tmp_path, ImportCheckOptions(fixed_findings=["no-such-finding"])))


# Python stands in for a Blender that runs and writes nothing.
def test_an_export_that_writes_nothing_is_reported():
    checked = import_checks.check_blend(blend("textured_triangle"), import_checks.BlendCheckOptions(blender=sys.executable))
    assert checked.export_exit_code != 0
    assert as_counts(checked.report) == {import_checks.BLEND_EXPORT_FAILED: 1}


def test_the_export_script_is_the_engines_two_lines():
    assert import_checks.export_script("C:/Temp\\Gef\u00e4\u00df/model.glb") == \
        'import bpy\nbpy.ops.export_scene.gltf(filepath=u"C:\\\\Temp\\\\Gef\\u00e4\\u00df\\\\model.glb")'


ENGINE_BLENDER = import_checks.find_blender(import_checks.BlendCheckOptions().client_directory)


@pytest.mark.skipif(ENGINE_BLENDER is None, reason="No Blender where the engine looks for one.")
@pytest.mark.parametrize("name, findings", [
    # Blender's default material: roughness 0.5, and backface culling off, which exports as doubleSided.
    ("textured_triangle", {import_checks.METALLIC_ROUGHNESS_FACTORS_IGNORED: 1, import_checks.DOUBLE_SIDED_IGNORED: 1}),
    ("textured_without_uv", {import_checks.METALLIC_ROUGHNESS_FACTORS_IGNORED: 1, import_checks.DOUBLE_SIDED_IGNORED: 1}),
    ("shape_keys", {import_checks.EMPTY_BLENDSHAPE_STRIPPED: 1}),
    ("rigid_shape_key", {import_checks.ACCESSOR_WITHOUT_BUFFER_VIEW: 1}),
    ("not_a_blend", {import_checks.BLEND_EXPORT_FAILED: 1}),
])
def test_the_check_reports_what_the_engines_export_gives(name, findings):
    checked = import_checks.check_blend(blend(name))
    assert checked.blender == ENGINE_BLENDER
    assert as_counts(checked.report) == findings


def test_a_fixed_fbx_finding_is_not_reported():
    fixed = ImportCheckOptions(fixed_findings=[import_checks.FBX_IN_BETWEEN_SHAPES_SPLIT])
    assert import_checks.check_fbx_file(fixture_path("fbx/synthetic_in_between.fbx"), fixed).findings == []


def fbx_summary(name, options=None):
    report = import_checks.check_fbx_file(fixture_path(f"fbx/{name}.fbx"), options)
    return [(finding.id, finding.count, finding.names) for finding in report.findings]


# The manifest accepts the strip as "mesh/shape", and the shape's name alone accepts it too.
def test_an_fbx_strip_is_accepted_by_the_shape_name():
    renamed = (import_checks.FBX_BLENDSHAPE_RENAMED, 4, ("Face/Open", "Face/Smile", "Face/Smile", "Face/Still"))
    assert fbx_summary("synthetic_blendshape_findings", ImportCheckOptions(accepted_strips=["Still.Still"])) == [
        (import_checks.DUPLICATE_BLENDSHAPE_NAME, 1, ()), renamed]


def test_an_fbx_stack_without_transform_keys_or_with_the_finding_fixed_reports_nothing():
    fixed = ImportCheckOptions(fixed_findings=[import_checks.FBX_ANIMATION_TIME_SCALED])
    assert fbx_summary("scene_animation", fixed) == []
    assert fbx_summary("scene_transforms") == []


@pytest.mark.parametrize("options", [
    import_checks.ImportCheckOptions(expected_materials={"Body": ["no-such-slot"]}),
    import_checks.ImportCheckOptions(fixed_findings=["no-such-finding"]),
])
def test_the_fbx_check_refuses_unknown_texture_slots_and_ids(options):
    with pytest.raises(ValueError):
        import_checks.check_fbx_file(fixture_path("fbx/blender_shape_keys.fbx"), options)
