import io
import json
import os
import subprocess
import sys

import pytest
from conftest import PYTHON_ROOT, fixture_bytes, fixture_path

from resonite_assets import cli


def run(*args: str) -> tuple[int, str, str]:
    output, errors = io.StringIO(), io.StringIO()
    code = cli.run([str(arg) for arg in args], output, errors)
    return code, output.getvalue(), errors.getvalue()


@pytest.mark.parametrize("source, target, expected", [
    ("meshx/full_static.lzma.meshx", "out.meshx", "meshx/full_static.plain.meshx"),
    ("meshx/skinned_blendshapes.lz4.meshx", "out.meshx", "meshx/skinned_blendshapes.plain.meshx"),
    ("animx/curve_all_types.lzma.animx", "out.animx", "animx/curve_all_types.plain.animx"),
    ("animj/curve_interpolations.animj", "out.animx", "animj/curve_interpolations.imported.plain.animx"),
    ("datatree/every_value_kind.7zbson", "out.bson", "datatree/every_value_kind.bson"),
    ("datatree/every_value_kind.json", "out.bson", "datatree/every_value_kind.bson"),
])
def test_convert_to_plain_writes_the_plain_fixture(scratch, source, target, expected):
    options = ("--encoding", "plain") if target.endswith((".meshx", ".animx")) else ()
    code, _, errors = run("convert", fixture_path(source), scratch / target, *options)
    assert code == cli.SUCCEEDED, errors
    assert (scratch / target).read_bytes() == fixture_bytes(expected)


def test_data_tree_file_takes_its_compression_from_the_extension(scratch):
    target = scratch / "out.lz4bson"
    assert run("convert", fixture_path("datatree/every_value_kind.json"), target)[0] == cli.SUCCEEDED
    assert target.read_bytes()[:5] == b"FrDT\x00"
    assert target.read_bytes()[8] == 1


@pytest.mark.parametrize("args", [
    ("convert", "a.meshx", "b.animx"),
    ("convert", "a.meshx", "b.meshx", "--encoding", "zip"),
    ("convert", "a.txt", "b.meshx"),
    ("convert", "a.meshx", "b.meshx", "--level", "9"),
    ("convert", "a.resonitepackage", "b.resonitepackage"),
    ("convert", "missing.json", "b.json", "--encoding", "lz4"),
    ("convert", "missing.brson", "b.bson", "--encoding", "brotli"),
    ("convert", "missing.animx", "b.animj", "--encoding", "lzma"),
    ("convert", "missing.meshx", "b.meshx", "--encoding", "brotli"),
    ("convert", "missing.bson", "b.brson", "--encoding", "plain"),
    ("package", "tree", "missing.resonitepackage", "b.meshx"),
    ("package", "tree", "missing.resonitepackage", "b.txt"),
    ("unknown",),
    (),
])
def test_misuse_exits_with_the_usage_code(args):
    assert run(*args)[0] == cli.MISUSED


@pytest.mark.parametrize("source, target, encoding", [
    ("meshx/triangle.plain.meshx", "out.meshx", "brotli"),
    ("animx/raw_all_types.plain.animx", "out.animx", "brotli"),
    ("datatree/every_value_kind.bson", "out.brson", "plain"),
])
def test_an_encoding_the_target_cannot_store_is_misuse(scratch, source, target, encoding):
    assert run("convert", fixture_path(source), scratch / target, "--encoding", encoding)[0] == cli.MISUSED


def test_unreadable_input_fails_with_a_message(scratch):
    garbage = scratch / "garbage.animx"
    garbage.write_bytes(bytes([1, 2, 3, 4]))
    code, _, errors = run("info", garbage)
    assert code == cli.FAILED
    assert errors.strip()


def test_missing_input_fails(scratch):
    assert run("convert", scratch / "missing.meshx", scratch / "out.meshx")[0] == cli.FAILED


def test_package_round_trip_through_the_command_line(scratch):
    package = scratch / "fixture.resonitepackage"
    assert run("package", "pack", fixture_path("package"), package)[0] == cli.SUCCEEDED
    assert run("package", "tree", package, scratch / "tree.bson")[0] == cli.SUCCEEDED
    assert (scratch / "tree.bson").read_bytes() == fixture_bytes("datatree/every_value_kind.bson")
    code, printed, _ = run("package", "tree", package)
    assert code == cli.SUCCEEDED and '"$int32": -7' in printed
    assert run("package", "extract", package, scratch / "folder")[0] == cli.SUCCEEDED
    assert (scratch / "folder" / "R-Main.tree.json").exists()


@pytest.mark.parametrize("relative_path", [
    "meshx/skinned_blendshapes.lz4.meshx", "animx/curve_interpolations.lzma.animx", "datatree/every_value_kind.brson",
])
def test_info_describes_each_kind(relative_path):
    code, printed, _ = run("info", fixture_path(relative_path))
    assert code == cli.SUCCEEDED
    assert printed.split(":")[0] in ("mesh", "animation 'Curve interpolations'", "data tree")


def test_the_module_runs_as_a_program():
    environment = dict(os.environ, PYTHONPATH=str(PYTHON_ROOT / "src"), PYTHONUTF8="1")
    finished = subprocess.run([sys.executable, "-m", "resonite_assets", "bogus"], capture_output=True, text=True, env=environment)
    assert finished.returncode == cli.MISUSED
    assert finished.stderr.startswith("usage:")


def test_malformed_typed_json_fails(scratch):
    source = scratch / "malformed.json"
    source.write_text('{"A": [1, 2', encoding="utf-8")
    code, _, errors = run("convert", source, scratch / "out.bson")
    assert code == cli.FAILED and errors.strip()
    assert not (scratch / "out.bson").exists()


def files_in(folder):
    return sorted(path.name for path in folder.iterdir())


def test_a_failed_write_leaves_nothing_behind(scratch):
    garbage = scratch / "garbage.animx"
    garbage.write_bytes(bytes([1, 2, 3, 4]))
    target = scratch / "out.animj"
    assert run("convert", garbage, target)[0] == cli.FAILED
    assert files_in(scratch) == ["garbage.animx"]
    target.write_text("previous", encoding="utf-8")
    assert run("convert", garbage, target)[0] == cli.FAILED
    assert target.read_text(encoding="utf-8") == "previous"
    assert files_in(scratch) == ["garbage.animx", "out.animj"]


def listed_asset(folder):
    """An asset the main tree references, named by the main record's manifest."""
    manifest = json.loads((folder / "R-Main.record").read_text(encoding="utf-8"))["assetManifest"]
    return folder / "Assets" / manifest[0]["hash"]


def main_asset(folder):
    """The packed main tree the record names, which pack rebuilds from R-Main.tree.json."""
    record = json.loads((folder / "R-Main.record").read_text(encoding="utf-8"))
    return folder / "Assets" / record["assetUri"].rsplit("/", 1)[1]


def test_a_pack_refused_part_way_leaves_no_package(scratch):
    import shutil
    folder = scratch / "folder"
    shutil.copytree(fixture_path("package"), folder)
    listed_asset(folder).write_bytes(b"changed")
    assert run("package", "pack", folder, scratch / "out.resonitepackage")[0] == cli.FAILED
    assert files_in(scratch) == ["folder"]


def test_a_changed_old_main_asset_is_left_out_when_the_tree_rebuilds_it(scratch):
    import shutil
    import zipfile
    packed = {}
    for name, change in (("untouched", False), ("changed", True)):
        folder = scratch / name
        shutil.copytree(fixture_path("package"), folder)
        if change:
            main_asset(folder).write_bytes(b"changed")
        target = scratch / f"{name}.resonitepackage"
        assert run("package", "pack", folder, target)[0] == cli.SUCCEEDED
        with zipfile.ZipFile(target) as archive:
            packed[name] = {entry: archive.read(entry) for entry in archive.namelist()}
    assert packed["changed"] == packed["untouched"]


def test_a_successful_write_leaves_only_the_target(scratch):
    target = scratch / "out.meshx"
    assert run("convert", fixture_path("meshx/triangle.plain.meshx"), target)[0] == cli.SUCCEEDED
    assert files_in(scratch) == ["out.meshx"]


def test_an_unexpected_error_after_checking_is_exit_1_not_a_crash(scratch):
    source = scratch / "wrong_types.animj"
    source.write_text('{"tracks":[{"trackType":"Raw","valueType":"float","data":{"keyframes":"nope"}}]}', encoding="utf-8")
    code, _, errors = run("convert", source, scratch / "out.animx")
    assert code == cli.FAILED and errors.strip()


@pytest.mark.parametrize("model, exit_code, findings, names", [
    ("clean_triangle.glb", cli.SUCCEEDED, {}, {}),
    ("negative_texcoord.glb", 3, {"negative-texcoord": 1}, {"negative-texcoord": ["Textured/baseColor"]}),
])
def test_check_prints_the_report_and_exits_3_when_the_file_would_not_import(model, exit_code, findings, names):
    code, output, _ = run("check", fixture_path(f"import_checks/{model}"))
    assert code == exit_code
    assert json.loads(output) == {"imports": exit_code == cli.SUCCEEDED, "findings": findings, **({"names": names} if names else {})}
    assert output.startswith('{\n  "imports": ') and output.endswith("}\n")


def test_check_leaves_out_a_finding_a_mod_fixes():
    code, output, _ = run("check", fixture_path("import_checks/negative_texcoord.glb"), "--fixed", "negative-texcoord,blend-export-failed")
    assert code == cli.SUCCEEDED
    assert json.loads(output) == {"imports": True, "findings": {}}


@pytest.mark.parametrize("args", [
    ("check", "a.txt"),
    ("check", "a.glb", "--fixed", "no-such-finding"),
    ("check", "a.glb", "--blender", "blender.exe"),
    ("check", "a.glb", "--fixed"),
    ("check", "a.fbx", "--expect-materials", "materials.json"),
])
def test_check_misuse_exits_with_the_usage_code_before_the_model_is_opened(args):
    assert run(*args)[0] == cli.MISUSED
