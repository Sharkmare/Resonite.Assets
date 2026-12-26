import shutil
import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import run_conformance as conformance  # noqa: E402

FIXTURES = conformance.DEFAULT_FIXTURES
COPYING_LANGUAGE = conformance.Language(
    name="copying",
    command=(sys.executable, str(Path(__file__).resolve().parent / "copying_cli.py")),
    build=None,
    env={},
)


def test_every_case_names_files_that_exist():
    for case in conformance.decode_cases(FIXTURES):
        assert (FIXTURES / case.source).is_file() and (FIXTURES / case.expected).is_file(), case
    for case in conformance.write_cases(FIXTURES):
        assert (FIXTURES / case.source).is_file() and (FIXTURES / case.expected).is_file(), case


def test_cases_cover_every_fixture_folder():
    sources = {case.source.split("/")[0] for case in conformance.decode_cases(FIXTURES)}
    assert sources == {"meshx", "animx", "animj", "datatree"}


def test_copying_language_fails_decoding_of_every_compressed_input(tmp_path):
    report = conformance.check_decoding(COPYING_LANGUAGE, FIXTURES, tmp_path)
    compressed = [case for case in conformance.decode_cases(FIXTURES) if case.source != case.expected]
    assert len(report.failures) == len(compressed)


def test_copying_language_fails_misuse_checks(tmp_path):
    (tmp_path / "checked").mkdir()
    (tmp_path / "counted").mkdir()
    report = conformance.check_misuse(COPYING_LANGUAGE, FIXTURES, tmp_path / "checked")
    assert len(report.failures) == len(conformance.misuse_cases(FIXTURES, tmp_path / "counted"))


def test_copying_language_fails_every_engine_lz4_write(tmp_path):
    report = conformance.check_writing(COPYING_LANGUAGE, [], FIXTURES, tmp_path / "written", tmp_path)
    lz4_writes = [case for case in conformance.write_cases(FIXTURES) if conformance.writes_engine_bytes(case)]
    assert lz4_writes
    assert len([failure for failure in report.failures if "writes the engine's LZ4" in failure]) == len(lz4_writes)


def test_image_golden_names_files_that_exist_and_covers_every_image_folder():
    golden = conformance._json(FIXTURES / conformance.IMAGE_GOLDEN)
    assert all((FIXTURES / name).is_file() for name in golden)
    assert {name.split("/")[0] for name in golden} == {"apng", "dds", "gif", "jpeg", "pngsuite", "webp"}


def test_copying_language_fails_every_image_case(tmp_path):
    golden = conformance._json(FIXTURES / conformance.IMAGE_GOLDEN)
    report = conformance.check_images(COPYING_LANGUAGE, FIXTURES, tmp_path)
    assert len(report.failures) == len(golden) + sum("atlas" in entry for entry in golden.values())


def test_to_dds_golden_names_inputs_that_exist_and_covers_success_and_refusal():
    cases = conformance._json(FIXTURES / conformance.TO_DDS_GOLDEN)
    assert all((FIXTURES / case["input"]).is_file() for case in cases)
    assert {case["exit"] for case in cases} == {0, 1, 2}


def test_copying_language_fails_every_to_dds_case(tmp_path):
    cases = conformance._json(FIXTURES / conformance.TO_DDS_GOLDEN)
    report = conformance.check_to_dds(COPYING_LANGUAGE, FIXTURES, tmp_path)
    assert len(report.failures) == len(cases)


def test_base64_cases_cover_each_whitespace_and_trailing_bits():
    cases = conformance.base64_cases(b"A", [" ", "\t", "\r", "\n"], ["\v"])
    assert [(case.text, case.accepted) for case in cases] == [
        ("QQ==", True), ("QQ== ", True), ("QQ== ", True), ("QQ==\t", True), ("QQ==\t", True), ("QQ==\r", True), ("QQ==\r", True),
        ("QQ==\n", True), ("QQ==\n", True), ("QQ==\v", False), ("QQ==\v", False), ("QR==", False)]


def test_copying_language_fails_every_base64_case(tmp_path):
    report = conformance.check_base64(COPYING_LANGUAGE, FIXTURES, tmp_path)
    assert report.failures
    assert not report.passed


def test_import_check_cases_cover_every_import_fixture():
    inputs = {case.arguments[0].rsplit("/", 1)[-1] for case in conformance.import_check_cases(FIXTURES)}
    assert {path.name for path in (FIXTURES / "import_checks").glob("*.glb")} <= inputs
    assert {path.name for pattern in ("blender_*.fbx", "synthetic_*.fbx") for path in (FIXTURES / "fbx").glob(pattern)} <= inputs


def test_copying_language_fails_every_import_check():
    report = conformance.check_import_checks(COPYING_LANGUAGE, FIXTURES)
    assert len(report.failures) == len(conformance.import_check_cases(FIXTURES))


def test_a_language_that_reports_every_file_clean_fails_each_file_with_findings():
    clean_language = conformance.Language(
        name="clean", command=(sys.executable, str(Path(__file__).resolve().parent / "clean_report_cli.py")), build=None, env={})
    report = conformance.check_import_checks(clean_language, FIXTURES)
    cases_with_findings = [case for case in conformance.import_check_cases(FIXTURES) if case.expected_report["findings"]]
    assert len(report.failures) == len(cases_with_findings) > 0


def test_copying_language_fails_packing(tmp_path):
    report = conformance.check_packages(COPYING_LANGUAGE, [COPYING_LANGUAGE], FIXTURES, tmp_path / "written", tmp_path)
    assert report.failures


def test_extracted_folder_with_a_changed_variant_is_caught(tmp_path):
    extracted = tmp_path / "extracted"
    shutil.copytree(FIXTURES / "package", extracted)
    variant = next((extracted / "Variants").rglob("*"))
    variant = variant if variant.is_file() else next(variant.iterdir())
    variant.write_bytes(variant.read_bytes() + b"\0")

    assert any("bytes differ" in failure for failure in conformance.compare_extracted(extracted, FIXTURES / "package"))


def test_untouched_extracted_folder_passes(tmp_path):
    extracted = tmp_path / "extracted"
    shutil.copytree(FIXTURES / "package", extracted)

    assert conformance.compare_extracted(extracted, FIXTURES / "package") == []


@pytest.mark.parametrize("change", ["truncated", "last byte flipped"])
def test_compare_bytes_reports_any_difference(tmp_path, change):
    expected = FIXTURES / "meshx/triangle.plain.meshx"
    original = expected.read_bytes()
    produced = tmp_path / "produced.meshx"
    produced.write_bytes(original[:-1] if change == "truncated" else original[:-1] + bytes([original[-1] ^ 0xFF]))

    assert conformance.compare_bytes(produced, expected) is not None


# The planted fault: a language that copies its input accepts every refusal and writes wrong bytes.
def test_copying_language_fails_every_number_edge(tmp_path):
    fixtures = tmp_path / "fixtures"
    folder = fixtures / "number_edges" / "planted"
    folder.mkdir(parents=True)
    (folder / "in.bin").write_bytes(b"in")
    (folder / "golden.bin").write_bytes(b"out")
    (folder / "cases.json").write_text('''{"cases": [
        {"name": "refused", "args": ["convert", "{case}/in.bin", "{out}/a.bin"], "exit": 1, "stderr": ["byte 0"]},
        {"name": "written", "args": ["convert", "{case}/in.bin", "{out}/a.bin"], "exit": 0, "outputs": {"a.bin": "golden.bin"}}]}''', encoding="utf-8")

    report = conformance.check_number_edges(COPYING_LANGUAGE, fixtures, tmp_path / "scratch")

    assert len(report.failures) == 2 and not report.passed


def test_number_edge_cases_name_files_that_exist():
    for folder, case in conformance.number_edge_cases(FIXTURES):
        named = [argument.replace("{case}/", "") for argument in case["args"] if argument.startswith("{case}/")]
        assert all((folder / name).is_file() for name in [*named, *case.get("outputs", {}).values()]), case["name"]
        assert case["exit"] == 0 or case.get("stderr") or case["exit"] == 2, f"{case['name']}: a refusal names what it refuses"
