import json

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets import animj, datatrees, jsontext
from resonite_assets.binary import AssetFormatError
from resonite_assets.gltf.file import GltfFile

CASES = json.loads(fixture_path("json_input/cases.json").read_text())["cases"]


def read(name: str, file: bytes) -> None:
    if name.startswith("datatree_"):
        datatrees.json_loads(file)
    elif name.startswith("animj_"):
        animj.parse(file)
    else:
        GltfFile.read(file, None)


@pytest.mark.parametrize("case", CASES, ids=[case["file"] for case in CASES])
def test_every_reader_refuses_what_the_others_refuse_and_accepts_the_controls(case):
    file = fixture_bytes(f"json_input/{case['file']}")
    if case["exit"] == 0:
        read(case["file"], file)
    else:
        with pytest.raises(AssetFormatError):
            read(case["file"], file)


def test_a_string_with_a_surrogate_pair_escape_reads_as_one_character():
    assert jsontext.loads(b'"\\ud83d\\udd11"') == "\U0001F511"


def test_text_given_as_a_string_is_held_to_the_same_rules():
    for text in ('"\\ud800"', '"\\udc00"', "\ufeff1"):
        with pytest.raises(AssetFormatError):
            jsontext.loads(text)
