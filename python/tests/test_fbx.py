"""fixtures/fbx is written by build_fbx_fixtures.py, which writes each outline from the same spec as the file."""
import hashlib
import json
import struct

import numpy as np
import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets.binary import AssetFormatError
from resonite_assets.fbx import FbxDocument

MANIFEST = json.loads(fixture_path("fbx/cases.json").read_text(encoding="utf-8"))
ARRAY_ELEMENT_FORMATS = {"f": "<f4", "d": "<f8", "l": "<i8", "i": "<i4", "b": "u1"}


def token(prop) -> str:
    if prop.type in ARRAY_ELEMENT_FORMATS:
        data = np.asarray(prop.value).astype(ARRAY_ELEMENT_FORMATS[prop.type]).tobytes()
        return f"{prop.type}[{len(prop.value)}]:{hashlib.sha256(data).hexdigest()}"
    if prop.type == "F":
        return f"F:{struct.pack('>f', prop.value).hex()}"
    if prop.type == "D":
        return f"D:{struct.pack('>d', prop.value).hex()}"
    if prop.type == "C":
        return f"C:{int(prop.value)}"
    if prop.type == "S":
        return f"S:{prop.value}"
    if prop.type == "R":
        return f"R:{prop.value.hex()}"
    return f"{prop.type}:{prop.value}"


def outline(nodes) -> list:
    return [{"name": node.name, "properties": [token(prop) for prop in node.properties], "children": outline(node.children)}
            for node in nodes]


@pytest.mark.parametrize("case", MANIFEST["cases"], ids=lambda case: case["input"])
def test_the_node_tree_matches_the_outline_it_was_written_from(case):
    document = FbxDocument.read(fixture_bytes(f"fbx/{case['input']}"))
    expected = json.loads(fixture_path(f"fbx/{case['outline']}").read_text(encoding="utf-8"))

    assert document.is_binary == case["binary"]
    assert document.version == case["version"]
    assert outline(document.nodes) == expected


@pytest.mark.parametrize("name", MANIFEST["malformed"])
def test_a_malformed_file_is_refused(name):
    with pytest.raises(AssetFormatError):
        FbxDocument.read(fixture_bytes(f"fbx/{name}"))


def test_a_compressed_array_that_claims_more_than_deflate_can_hold_is_refused():
    data = bytearray(fixture_bytes("fbx/binary_7400.fbx"))
    count_at = data.index(b"Vertices") + len("Vertices") + 1
    struct.pack_into("<I", data, count_at, 400_000_000)
    with pytest.raises(AssetFormatError):
        FbxDocument.read(bytes(data))


@pytest.mark.parametrize("text", ["Node: 1 {", "Node: *3 {\n a: 1,2\n}", 'Node: "open', "Node 1"])
def test_malformed_ascii_is_refused(text):
    with pytest.raises(AssetFormatError):
        FbxDocument.read(text.encode("utf-8"))


@pytest.mark.parametrize("word,expected", [("NaN", "S:NaN"), ("Infinity", "S:Infinity"), ("1.", "D:3ff0000000000000"),
                                           ("-", "S:-"), ("1.2.3", "S:1.2.3"), ("2e", "S:2e"), ("+5", "L:5")])
def test_ascii_numbers_follow_one_grammar(word, expected):
    document = FbxDocument.read(f"Node: {word}\n".encode("utf-8"))
    assert token(document.nodes[0].properties[0]) == expected
