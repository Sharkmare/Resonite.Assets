"""Writes the synthetic FBX fixtures and the outline each reader must give for them.

    python fixtures/fbx/build_fbx_fixtures.py fixtures/fbx

Each document is a node tree written here from a spec, and its outline is written from the same spec, so the expected
reading does not come from any reader under test. An outline lists every node with its properties as tokens:
`Y:`, `I:`, `L:` decimal; `C:0` or `C:1`; `F:` and `D:` the IEEE bits in hex; `S:` the text; `R:` the bytes in hex; an
array as `f[n]:`, `d[n]:`, `l[n]:`, `i[n]:` or `b[n]:` with the SHA-256 of its little-endian elements. ASCII documents
have no typed scalars: an integer reads as `L:`, any other number as `D:`, an array of integers as `l[n]:` and one with
any other number as `d[n]:`.
"""
import hashlib
import json
import struct
import sys
import zlib
from dataclasses import dataclass, field
from pathlib import Path

BINARY_MAGIC = b"Kaydara FBX Binary  \x00\x1a\x00"
WIDE_RECORDS_FROM = 7500
ARRAY_FORMATS = {"f": "<f", "d": "<d", "l": "<q", "i": "<i", "b": "<?"}
SCALAR_FORMATS = {"Y": "<h", "C": "<?", "I": "<i", "F": "<f", "D": "<d", "L": "<q"}
RAW_ENCODING = 0
DEFLATE_ENCODING = 1


@dataclass
class Prop:
    code: str
    value: object
    compressed: bool = False


@dataclass
class Node:
    name: str
    props: list[Prop] = field(default_factory=list)
    children: list["Node"] = field(default_factory=list)


def float_bits(code: str, value: float) -> str:
    return struct.pack(">f" if code == "F" else ">d", value).hex()


def array_digest(code: str, values: list) -> str:
    return hashlib.sha256(b"".join(struct.pack(ARRAY_FORMATS[code], value) for value in values)).hexdigest()


def token(prop: Prop) -> str:
    if prop.code in ARRAY_FORMATS:
        return f"{prop.code}[{len(prop.value)}]:{array_digest(prop.code, prop.value)}"
    if prop.code in ("F", "D"):
        return f"{prop.code}:{float_bits(prop.code, prop.value)}"
    if prop.code == "C":
        return f"C:{int(bool(prop.value))}"
    if prop.code == "S":
        return f"S:{prop.value}"
    if prop.code == "R":
        return f"R:{bytes(prop.value).hex()}"
    return f"{prop.code}:{prop.value}"


def outline(nodes: list[Node]) -> list[dict]:
    return [{"name": node.name, "properties": [token(prop) for prop in node.props], "children": outline(node.children)}
            for node in nodes]


def encode_property(prop: Prop) -> bytes:
    code = prop.code.encode("ascii")
    if prop.code in SCALAR_FORMATS:
        return code + struct.pack(SCALAR_FORMATS[prop.code], prop.value)
    if prop.code in ("S", "R"):
        data = prop.value.encode("utf-8") if prop.code == "S" else bytes(prop.value)
        return code + struct.pack("<I", len(data)) + data
    raw = b"".join(struct.pack(ARRAY_FORMATS[prop.code], value) for value in prop.value)
    payload = zlib.compress(raw) if prop.compressed else raw
    encoding = DEFLATE_ENCODING if prop.compressed else RAW_ENCODING
    return code + struct.pack("<III", len(prop.value), encoding, len(payload)) + payload


def null_record(version: int) -> bytes:
    return bytes(25 if version >= WIDE_RECORDS_FROM else 13)


def encode_node(node: Node, offset: int, version: int) -> bytes:
    wide = version >= WIDE_RECORDS_FROM
    header_size = (24 if wide else 12) + 1 + len(node.name)
    properties = b"".join(encode_property(prop) for prop in node.props)
    body = b""
    if node.children:
        child_offset = offset + header_size + len(properties)
        for child in node.children:
            encoded = encode_node(child, child_offset, version)
            body += encoded
            child_offset += len(encoded)
        body += null_record(version)
    end = offset + header_size + len(properties) + len(body)
    counts = struct.pack("<QQQ" if wide else "<III", end, len(node.props), len(properties))
    return counts + bytes([len(node.name)]) + node.name.encode("ascii") + properties + body


def encode_binary(nodes: list[Node], version: int) -> bytes:
    data = BINARY_MAGIC + struct.pack("<I", version)
    for node in nodes:
        data += encode_node(node, len(data), version)
    return data + null_record(version)


def sample_tree() -> list[Node]:
    return [
        Node("FBXHeaderExtension", children=[Node("FBXVersion", [Prop("I", 7400)])]),
        Node("Scalars", [Prop("Y", -2), Prop("C", True), Prop("C", False), Prop("I", -70000), Prop("F", 0.1),
                         Prop("D", -2.5e-300), Prop("L", -(2 ** 40)), Prop("S", "Model\x00\x01Cube"), Prop("R", [0, 255, 7])]),
        Node("Objects", children=[
            Node("Geometry", [Prop("L", 123456789), Prop("S", "Geometry\x00\x01Mesh"), Prop("S", "Mesh")], [
                Node("Vertices", [Prop("d", [0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0], compressed=True)]),
                Node("PolygonVertexIndex", [Prop("i", [0, 1, -3])]),
                Node("Weights", [Prop("f", [0.25, 0.75])]),
                Node("Ids", [Prop("l", [1, -1, 2 ** 50], compressed=True)]),
                Node("Flags", [Prop("b", [True, False, True])]),
                Node("Empty", [Prop("i", [])]),
            ]),
        ]),
        Node("NoProperties"),
    ]


def ascii_document() -> tuple[str, list[dict]]:
    text = """; FBX 7.4.0 project file
; a comment line
FBXHeaderExtension:  {
\tFBXVersion: 7400
}
Objects:  {
\tGeometry: 123456789, "Geometry::Mesh", "Mesh" {
\t\tVertices: *6 {
\t\t\ta: 0,0,0,1.5,-2,3e-1
\t\t}
\t\tPolygonVertexIndex: *3 {
\t\t\ta: 0,1,-3
\t\t}
\t\tShading: T
\t\tCulling: "CullingOff"
\t\tName: "a,b {c}: ;d"
\t}
}
Empty:  {
}
"""
    expected = [
        {"name": "FBXHeaderExtension", "properties": [], "children": [
            {"name": "FBXVersion", "properties": ["L:7400"], "children": []}]},
        {"name": "Objects", "properties": [], "children": [
            {"name": "Geometry", "properties": ["L:123456789", "S:Geometry::Mesh", "S:Mesh"], "children": [
                {"name": "Vertices", "properties": [f"d[6]:{array_digest('d', [0.0, 0.0, 0.0, 1.5, -2.0, 0.3])}"], "children": []},
                {"name": "PolygonVertexIndex", "properties": [f"l[3]:{array_digest('l', [0, 1, -3])}"], "children": []},
                {"name": "Shading", "properties": ["S:T"], "children": []},
                {"name": "Culling", "properties": ["S:CullingOff"], "children": []},
                {"name": "Name", "properties": ["S:a,b {c}: ;d"], "children": []},
            ]},
        ]},
        {"name": "Empty", "properties": [], "children": []},
    ]
    return text, expected


def malformed(version: int) -> dict[str, bytes]:
    good = encode_binary(sample_tree(), version)
    bad_magic = b"Kaydara FBX Binary! \x00\x1a\x00" + good[len(BINARY_MAGIC):]
    truncated = good[: len(good) // 2]
    wrong_count = encode_binary([Node("Arr", [Prop("d", [1.0, 2.0])])], version)
    count_at = wrong_count.index(b"d", len(BINARY_MAGIC) + 4 + 1) + 1
    wrong_count = wrong_count[:count_at] + struct.pack("<I", 3) + wrong_count[count_at + 4:]
    bad_end = bytearray(encode_binary([Node("Bad", [Prop("I", 1)])], version))
    struct.pack_into("<I", bad_end, len(BINARY_MAGIC) + 4, len(bad_end) + 100)
    unknown_type = bytearray(encode_binary([Node("Bad", [Prop("I", 1)])], version))
    unknown_type[unknown_type.index(b"I", len(BINARY_MAGIC) + 4 + 13)] = ord("Q")
    return {"bad_magic": bad_magic, "truncated": truncated, "array_count_mismatch": wrong_count,
            "end_offset_past_file": bytes(bad_end), "unknown_property_type": bytes(unknown_type)}


def main(argv: list[str]) -> int:
    out = Path(argv[1])
    (out / "malformed").mkdir(parents=True, exist_ok=True)
    cases = []
    for version in (7400, 7500):
        name = f"binary_{version}"
        (out / f"{name}.fbx").write_bytes(encode_binary(sample_tree(), version))
        (out / f"{name}.outline.json").write_text(json.dumps(outline(sample_tree()), indent=1) + "\n", encoding="utf-8")
        cases.append({"input": f"{name}.fbx", "outline": f"{name}.outline.json", "binary": True, "version": version})
    text, expected = ascii_document()
    (out / "ascii_7400.fbx").write_bytes(text.encode("utf-8"))
    (out / "ascii_7400.outline.json").write_text(json.dumps(expected, indent=1) + "\n", encoding="utf-8")
    cases.append({"input": "ascii_7400.fbx", "outline": "ascii_7400.outline.json", "binary": False, "version": 7400})
    malformed_names = []
    for name, data in malformed(7400).items():
        (out / "malformed" / f"{name}.fbx").write_bytes(data)
        malformed_names.append(f"malformed/{name}.fbx")
    manifest = {"cases": cases, "malformed": malformed_names}
    (out / "cases.json").write_text(json.dumps(manifest, indent=1) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
