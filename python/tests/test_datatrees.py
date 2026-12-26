import math

import pytest
from conftest import fixture_bytes

from resonite_assets import datatrees, jsontext
from resonite_assets.binary import AssetFormatError
from resonite_assets.datatrees import DataTreeCompression, Int32, Timestamp


def golden_tree() -> dict:
    return datatrees.bson_read(fixture_bytes("datatree/every_value_kind.bson"))


def test_typed_json_keeps_integer_width_dates_and_whole_doubles():
    tree = golden_tree()
    text = datatrees.json_dumps(tree, indented=False)
    assert '"Int32":{"$int32":-7}' in text
    assert '"WholeDouble":3.0' in text
    assert '"$date":"2026-06-24T17:26:06.3260000Z"' in text
    assert datatrees.bson_write(datatrees.json_loads(text)) == datatrees.bson_write(tree)


def test_leaf_types_keep_their_width():
    tree = golden_tree()
    assert type(tree["Int32"]) is Int32
    assert type(tree["Int64"]) is int
    assert type(tree["WholeDouble"]) is float
    assert tree["Date"] == Timestamp.parse("2026-06-24T17:26:06.326Z")


def test_headerless_file_needs_its_compression_named():
    written = datatrees.to_bytes(golden_tree(), DataTreeCompression.LZMA)
    without_header = written[9:]
    with pytest.raises(AssetFormatError):
        datatrees.read(without_header)
    assert datatrees.bson_write(datatrees.read(without_header, DataTreeCompression.LZMA)) == fixture_bytes("datatree/every_value_kind.bson")


def test_uncompressed_data_tree_is_refused_like_the_engine_does():
    with pytest.raises(AssetFormatError):
        datatrees.to_bytes({}, DataTreeCompression.NONE)


def test_non_finite_doubles_are_wrapped():
    text = datatrees.json_dumps({"Nan": -math.nan, "Up": math.inf, "Down": -math.inf}, indented=False)
    assert text == '{"Nan":{"$double":"NaN"},"Up":{"$double":"Infinity"},"Down":{"$double":"-Infinity"}}'
    read = datatrees.json_loads(text)
    assert math.isnan(read["Nan"]) and read["Up"] == math.inf and read["Down"] == -math.inf
    with pytest.raises(AssetFormatError, match="7FF8000000000000"):
        datatrees.json_dumps({"Nan": math.nan})


def test_an_object_with_one_unknown_tag_or_two_properties_stays_a_dictionary():
    assert datatrees.json_loads('{"A":{"$other":1}}') == {"A": {"$other": 1}}
    assert datatrees.json_loads('{"A":{"$int32":1,"B":2}}') == {"A": {"$int32": 1, "B": 2}}


def test_repeated_keys_and_out_of_range_int32_are_refused():
    with pytest.raises(AssetFormatError):
        datatrees.json_loads('{"A":1,"A":2}')
    with pytest.raises(AssetFormatError):
        datatrees.json_loads('{"A":{"$int32":2147483648}}')


# DateTime.Parse with RoundtripKind keeps all seven fraction digits and applies an offset.
def test_dates_parse_to_utc_ticks():
    assert Timestamp.parse("2026-06-24T17:26:06.3260001Z").isoformat() == "2026-06-24T17:26:06.3260001Z"
    assert Timestamp.parse("2026-06-24T19:26:06.326+02:00").isoformat() == "2026-06-24T17:26:06.3260000Z"
    assert Timestamp.parse("2026-06-24T17:26:06.326").isoformat() == "2026-06-24T17:26:06.3260000Z"


# (long)TimeSpan.TotalMilliseconds turns ticks into a double, then truncates toward zero.
@pytest.mark.parametrize("written, read", [
    ("2026-06-24T17:26:06.3265000Z", "2026-06-24T17:26:06.3260000Z"),
    ("2026-06-24T17:26:06.3269999Z", "2026-06-24T17:26:06.3270000Z"),
    ("1969-12-31T23:59:59.9995000Z", "1970-01-01T00:00:00.0000000Z"),
])
def test_bson_dates_keep_milliseconds_the_way_dotnet_converts_them(written, read):
    tree = {"Date": Timestamp.parse(written)}
    assert datatrees.bson_read(datatrees.bson_write(tree))["Date"].isoformat() == read


def test_bson_trailing_bytes_and_bad_lengths_are_refused():
    golden = fixture_bytes("datatree/every_value_kind.bson")
    with pytest.raises(AssetFormatError):
        datatrees.bson_read(golden + b"\x00")
    with pytest.raises(AssetFormatError):
        datatrees.bson_read(golden[:-1])


def test_a_key_holding_a_null_character_is_refused():
    with pytest.raises(ValueError):
        datatrees.bson_write({"a\0b": 1})


def test_a_newer_frdt_version_is_refused():
    written = bytearray(datatrees.to_bytes(golden_tree(), DataTreeCompression.LZ4))
    written[4] = 1
    with pytest.raises(AssetFormatError):
        datatrees.read(bytes(written))


# Observed from the .NET tool: Utf8JsonWriter.WriteNumberValue(float) and double.ToString("R").
@pytest.mark.parametrize("value, text", [
    (0.0, "0"), (-0.0, "-0"), (0.5, "0.5"), (1e-4, "0.0001"), (1e-5, "1E-05"), (1.5e-5, "1.5E-05"),
    (1e7, "10000000"), (1e8, "100000000"), (1e9, "1E+09"), (123456789, "123456790"), (1234567890, "1.234568E+09"),
    (1e15, "1E+15"), (3.4028235e38, "3.4028235E+38"), (1e-45, "1E-45"), (1.17549435e-38, "1.1754944E-38"),
])
def test_float_text_matches_dotnet(value, text):
    assert jsontext.single_text(value) == text


@pytest.mark.parametrize("value, text", [
    (0.1, "0.1"), (1e15, "1000000000000000"), (1e16, "10000000000000000"), (1e17, "1E+17"),
    (12345678901234567.0, "12345678901234568"), (5e-324, "5E-324"), (-0.0, "-0"), (2.5e-7, "2.5E-07"),
    (1.7976931348623157e308, "1.7976931348623157E+308"), (12345678901234567890.0, "1.2345678901234567E+19"),
])
def test_double_text_matches_dotnet(value, text):
    assert jsontext.double_text(value) == text


def test_escaping_matches_both_dotnet_encoders():
    text = "<>&+'` é 鍵 \U0001F511 q\" b\\ n\n c\x01 d\x7f l\u2028 z\u00a0"
    assert jsontext.escape_string(text, jsontext.Escaping.DEFAULT) == (
        '"\\u003C\\u003E\\u0026\\u002B\\u0027\\u0060 \\u00E9 \\u9375 \\uD83D\\uDD11 q\\u0022 b\\\\ n\\n c\\u0001 '
        'd\\u007F l\\u2028 z\\u00A0"')
    assert jsontext.escape_string(text, jsontext.Escaping.RELAXED) == (
        '"<>&+\'` é 鍵 \\uD83D\\uDD11 q\\" b\\\\ n\\n c\\u0001 d\\u007F l\\u2028 z\\u00A0"')


def test_json_single_rounds_the_text_once():
    # Rounds up in one step, but read as a double first it becomes 16777217 and ties down.
    assert jsontext.single(jsontext.JsonNumber("16777217.000000001")) == 16777218.0
    assert jsontext.single(jsontext.JsonNumber("16777217")) == 16777216.0


# Measured against the .NET tool: GetSingle reads a value past float.MaxValue as an infinity.
def test_json_single_past_the_float_range_reads_as_infinity():
    assert jsontext.single(jsontext.JsonNumber("1e39")) == math.inf
    assert jsontext.single(jsontext.JsonNumber("-1e39")) == -math.inf


def nested_tree(levels: int) -> dict:
    root = {"Leaf": Int32(1)}
    for level in range(levels - 1):
        root = {"Child": root} if level % 2 else {"List": [root]}
    return root


def tree_depth(node) -> int:
    depth, pending = 0, [(node, 1)]
    while pending:
        current, level = pending.pop()
        depth = max(depth, level)
        children = current.values() if isinstance(current, dict) else current if isinstance(current, list) else ()
        pending.extend((child, level + 1) for child in children)
    return depth


@pytest.mark.parametrize("levels", [256, 600])
def test_deep_trees_round_trip_through_typed_json_and_bson(levels):
    tree = nested_tree(levels)
    bson = datatrees.bson_write(tree)
    assert datatrees.bson_write(datatrees.bson_read(bson)) == bson
    assert datatrees.bson_write(datatrees.json_loads(datatrees.json_dumps(tree))) == bson
    assert datatrees.bson_write(datatrees.read(datatrees.to_bytes(tree, DataTreeCompression.BROTLI))) == bson


def test_typed_json_deeper_than_its_limit_is_refused():
    too_deep = "[" * (datatrees.JSON_MAX_DEPTH + 1) + "]" * (datatrees.JSON_MAX_DEPTH + 1)
    with pytest.raises(AssetFormatError):
        datatrees.json_loads('{"A": ' + too_deep + "}")
    deepest = "[" * (datatrees.JSON_MAX_DEPTH - 1) + "]" * (datatrees.JSON_MAX_DEPTH - 1)
    assert tree_depth(datatrees.json_loads('{"A": ' + deepest + "}")) == datatrees.JSON_MAX_DEPTH


def test_typed_json_is_written_in_pieces_with_the_same_text():
    tree = {"List": [datatrees.Int32(index) for index in range(40000)]}
    pieces = []
    datatrees.json_write(tree, pieces.append)
    assert "".join(pieces) == datatrees.json_dumps(tree)
    assert max(map(len, pieces)) < 200


@pytest.mark.parametrize("through_json", [False, True])
def test_equal_leaves_of_one_read_are_one_object_and_different_bits_stay_apart(through_json):
    values = [Int32(1000), 1000, 1000.0, True, 0.0, -0.0, False, None, "text", b"\x01"]
    tree = {"List": values + values}
    written = datatrees.bson_write(tree)

    read = datatrees.json_loads(datatrees.json_dumps(tree)) if through_json else datatrees.bson_read(written)

    leaves = read["List"]
    assert datatrees.bson_write(read) == written
    assert all(leaves[index] is leaves[len(values) + index] for index in range(8))
    assert [type(leaf) for leaf in leaves[:4]] == [Int32, int, float, bool]
    assert not hasattr(leaves[0], "__dict__")


@pytest.mark.parametrize("value", [object(), "too deep"])
def test_a_json_file_write_that_fails_keeps_the_old_file(tmp_path, value):
    if value == "too deep":
        value = []
        for _ in range(2000):
            value = [value]
    target = tmp_path / "tree.json"
    target.write_bytes(b"old")

    with pytest.raises(Exception):
        datatrees.json_write_file(target, {"List": [0] * 100000, "Value": value})

    assert target.read_bytes() == b"old"
    assert list(tmp_path.iterdir()) == [target]


@pytest.mark.parametrize("escape", ["\\ud83d\\udd11", "\\u00e9", "\\u2192"])
def test_non_ascii_text_and_escapes_read_the_same_from_bytes_and_from_str(escape):
    text = '{"Schlüssel →":["é",["→ %s",{"ü":"%s ü"}]],"Top":"%s"}' % (escape, escape, escape)

    assert datatrees.json_loads(text.encode()) == datatrees.json_loads(text)


@pytest.mark.parametrize("levels", [1024, 1025])
def test_the_depth_bound_counts_tagged_values_as_objects(levels, tmp_path):
    path = tmp_path / "deep.json"
    path.write_text("[" * (levels - 1) + '{"$int32":1}' + "]" * (levels - 1), encoding="utf-8")

    if levels == 1024:
        datatrees.json_read_file(path)
    else:
        with pytest.raises(AssetFormatError):
            datatrees.json_read_file(path)
