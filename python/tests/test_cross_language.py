# Skipped unless the .NET command line is built; RESONITE_ASSETS_DOTNET_CLI names another build.
import io
import json
import os
import subprocess
from pathlib import Path

import pytest
from conftest import REPOSITORY_ROOT, fixture_path

from resonite_assets import cli

DEFAULT_DOTNET_CLI = REPOSITORY_ROOT / "dotnet/src/Resonite.Assets.Cli/bin/Release/net11.0/resonite-assets.dll"
DOTNET_CLI = Path(os.environ.get("RESONITE_ASSETS_DOTNET_CLI", DEFAULT_DOTNET_CLI))

pytestmark = pytest.mark.skipif(not DOTNET_CLI.exists(), reason=f"no .NET build at {DOTNET_CLI}")

PROBE_SINGLES = ["0", "-0", "0.1", "1e-4", "1e-5", "1e7", "1e8", "1e9", "123456789", "1234567890", "16777217",
                 "16777217.000000001", "3.4028235e38", "1e-45", "1.17549435e-38", "0.30000001192092896"]
PROBE_DOUBLES = ["0.1", "3.0", "1e15", "1e16", "1e17", "12345678901234567.0", "5e-324", "-0.0", "2.5e-7",
                 "1.7976931348623157e308", "123456.789e3"]
PROBE_TEXT = "<>&+'` é 鍵 \U0001F511 q\" b\\ n\n c\u0001 d\u007f l\u2028 z\u00a0 s\u00ad"
PROBE_DATES = ["2026-06-24T17:26:06.3265000Z", "2026-06-24T17:26:06.3269999Z", "1969-12-31T23:59:59.9995000Z",
               "2026-06-24T19:26:06.326+02:00", "2026-06-24T17:26:06.326"]


def run_dotnet(*args) -> subprocess.CompletedProcess:
    command = ["dotnet", str(DOTNET_CLI)] if DOTNET_CLI.suffix == ".dll" else [str(DOTNET_CLI)]
    return subprocess.run(command + [str(arg) for arg in args], capture_output=True, text=True, encoding="utf-8")


def run_python(*args) -> tuple[int, str]:
    output, errors = io.StringIO(), io.StringIO()
    return cli.run([str(arg) for arg in args], output, errors), output.getvalue()


def both_convert(source: Path, target_name: str, scratch: Path, *options: str) -> tuple[bytes, bytes]:
    dotnet_target, python_target = scratch / f"dotnet_{target_name}", scratch / f"python_{target_name}"
    finished = run_dotnet("convert", source, dotnet_target, *options)
    assert finished.returncode == 0, finished.stderr
    assert run_python("convert", source, python_target, *options)[0] == 0
    return dotnet_target.read_bytes(), python_target.read_bytes()


INFO_FIXTURES = sorted(str(path.relative_to(fixture_path(""))).replace("\\", "/")
                       for folder in ("meshx", "animx", "animj", "datatree") for path in fixture_path(folder).iterdir())


@pytest.mark.parametrize("relative_path", INFO_FIXTURES)
def test_info_text_matches_dotnet(relative_path):
    finished = run_dotnet("info", fixture_path(relative_path))
    assert finished.returncode == 0, finished.stderr
    assert run_python("info", fixture_path(relative_path)) == (0, finished.stdout.replace("\r\n", "\n"))


def test_package_info_and_extract_match_dotnet(scratch):
    package = scratch / "fixture.resonitepackage"
    assert run_dotnet("package", "pack", fixture_path("package"), package).returncode == 0
    finished = run_dotnet("info", package)
    assert run_python("info", package) == (0, finished.stdout.replace("\r\n", "\n"))
    assert run_dotnet("package", "extract", package, scratch / "dotnet").returncode == 0
    assert run_python("package", "extract", package, scratch / "python")[0] == 0
    dotnet_files = {path.relative_to(scratch / "dotnet"): path.read_bytes() for path in (scratch / "dotnet").rglob("*") if path.is_file()}
    python_files = {path.relative_to(scratch / "python"): path.read_bytes() for path in (scratch / "python").rglob("*") if path.is_file()}
    assert python_files == dotnet_files


def test_typed_json_numbers_text_and_dates_match_dotnet(scratch):
    members = [f'"Double {index}": {text}' for index, text in enumerate(PROBE_DOUBLES)]
    members += [f'"Date {index}": {{"$date": "{text}"}}' for index, text in enumerate(PROBE_DATES)]
    members.append(f'"Text {json.dumps(PROBE_TEXT)[1:-1]}": {json.dumps(PROBE_TEXT)}')
    source = scratch / "probe.json"
    source.write_text("{" + ", ".join(members) + "}", encoding="utf-8")
    for target in ("tree.json", "tree.bson"):
        dotnet_bytes, python_bytes = both_convert(source, target, scratch)
        assert python_bytes == dotnet_bytes, target


def keyframes_text(values: list[str]) -> str:
    return "[" + ", ".join(f'{{"time": {index}, "value": {value}}}' for index, value in enumerate(values)) + "]"


# The values go in as written, so both readers round the same decimal text.
def test_animj_numbers_and_escapes_match_dotnet(scratch):
    name = json.dumps(PROBE_TEXT)
    source = scratch / "probe.animj"
    source.write_text(
        f'{{"name": {name}, "globalDuration": 0, "tracks": ['
        f'{{"trackType": "Discrete", "valueType": "float", "data": {{"node": {name}, "property": "Single", '
        f'"keyframes": {keyframes_text(PROBE_SINGLES)}}}}}, '
        f'{{"trackType": "Discrete", "valueType": "double", "data": {{"node": "Node", "property": "Double", '
        f'"keyframes": {keyframes_text(PROBE_DOUBLES)}}}}}]}}', encoding="utf-8")
    for target in ("probe.animj", "probe.animx"):
        options = ("--encoding", "plain") if target.endswith(".animx") else ()
        dotnet_bytes, python_bytes = both_convert(source, target, scratch, *options)
        assert python_bytes == dotnet_bytes, target


# Every BMP code point as a value, through both writers: UnsafeRelaxedJsonEscaping keeps or escapes each the same.
def test_relaxed_escaping_of_every_bmp_code_point_matches_dotnet(scratch):
    values = {f"K{code:04X}": chr(code) for code in range(0x20, 0x10000) if not 0xD800 <= code <= 0xDFFF}
    source = scratch / "every_code_point.json"
    source.write_text(json.dumps(values), encoding="utf-8")
    dotnet_bytes, python_bytes = both_convert(source, "every_code_point.json", scratch)
    assert python_bytes == dotnet_bytes


# A tree 300 levels deep, past System.Text.Json's default limit, through every data tree format of both tools.
def test_a_deep_tree_converts_the_same_in_both_languages(scratch):
    levels = 300
    source = scratch / "deep.json"
    source.write_text('{"Root": ' + '{"Child": ' * levels + '{"$int32": 1}' + "}" * levels + "}", encoding="utf-8")
    for target in ("deep.bson", "deep.json", "deep.lz4bson"):
        dotnet_bytes, python_bytes = both_convert(source, target, scratch)
        if target.endswith(".lz4bson"):
            from resonite_assets import datatrees
            dotnet_bytes, python_bytes = (datatrees.bson_write(datatrees.read(raw)) for raw in (dotnet_bytes, python_bytes))
        assert python_bytes == dotnet_bytes, target
