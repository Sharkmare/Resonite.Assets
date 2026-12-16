import math
import random
import struct

import pytest
from conftest import fixture_bytes, fixture_names
from json_writer_reference import reference_double_text, reference_dumps, reference_escape_string

from resonite_assets import datatrees, jsontext
from resonite_assets.binary import AssetFormatError
from resonite_assets.jsontext import Escaping, JsonDecimal, JsonNumber, JsonObject, JsonRaw

SEED = 20261216
ASTRAL_SAMPLE = 20000


def random_text(generator: random.Random) -> str:
    pools = ["abc XYZ 019 _-.,:;!?#$%()*/=@[]^{|}~", '"\\\n\r\t\b\f\x00\x1f\x7f', "&'+<>`", "\u00e9\u00fc\u00df\u4e2d\u9375\u0301\u00ad\u200b\ufeff\u2028\u0085\u00a0",
             "\ud800\udfff", "\U0001F511\U00010000\U0010FFFF"]
    return "".join(generator.choice(generator.choice(pools)) for _ in range(generator.randrange(0, 24)))


def random_value(generator: random.Random, depth: int = 0):
    kind = generator.randrange(14 if depth < 6 else 10)
    if kind == 0:
        return None
    if kind == 1:
        return generator.choice([True, False])
    if kind == 2:
        return generator.randrange(-2**63, 2**63)
    if kind == 3:
        return struct.unpack("<d", struct.pack("<Q", generator.getrandbits(64)))[0] if generator.random() < 0.3 else generator.uniform(-1e6, 1e6)
    if kind in (4, 5):
        return random_text(generator)
    if kind == 6:
        return JsonNumber(generator.choice(["1", "-0", "2.50", "1e5", "123456789012345678901234567890"]))
    if kind == 7:
        return JsonRaw(generator.choice(["0.5", "1E+20"]))
    if kind == 8:
        return JsonDecimal(generator.choice(["1.5", "3.14159", "2E10"]))
    if kind == 9:
        return generator.choice([0.0, -0.0, 1.0, 5e-324, 1.7976931348623157e308, 1e21, 1e-7])
    if kind == 10:
        return {random_text(generator): random_value(generator, depth + 1) for _ in range(generator.randrange(0, 5))}
    if kind == 11:
        return [random_value(generator, depth + 1) for _ in range(generator.randrange(0, 5))]
    if kind == 12:
        return JsonObject([(random_text(generator), random_value(generator, depth + 1)) for _ in range(generator.randrange(0, 5))])
    return tuple(random_value(generator, depth + 1) for _ in range(generator.randrange(0, 4)))


def finite(value):
    return not (isinstance(value, float) and not math.isfinite(value))


@pytest.mark.parametrize("escaping", list(Escaping))
def test_every_code_point_of_the_basic_plane_and_a_sample_of_the_rest_escapes_as_before(escaping):
    generator = random.Random(SEED)
    code_points = list(range(0x10000)) + [generator.randrange(0x10000, 0x110000) for _ in range(ASTRAL_SAMPLE)]
    for code in code_points:
        text = "a" + chr(code) + "b"
        assert jsontext.escape_string(text, escaping) == reference_escape_string(text, escaping), hex(code)


@pytest.mark.parametrize("escaping", list(Escaping))
def test_random_strings_escape_as_before(escaping):
    generator = random.Random(SEED)
    for _ in range(3000):
        text = random_text(generator)
        assert jsontext.escape_string(text, escaping) == reference_escape_string(text, escaping), repr(text)


@pytest.mark.parametrize("indented", [True, False])
@pytest.mark.parametrize("escaping", list(Escaping))
def test_random_values_are_written_as_before(indented, escaping):
    generator = random.Random(SEED)
    for _ in range(600):
        value = random_value(generator)
        try:
            expected = reference_dumps(value, indented, escaping)
        except (ValueError, OverflowError) as error:
            with pytest.raises(type(error)):
                jsontext.dumps(value, indented, escaping)
            continue
        assert jsontext.dumps(value, indented, escaping) == expected


def test_a_value_with_no_json_form_is_refused():
    with pytest.raises(TypeError):
        jsontext.dumps({"set": {1, 2}})


def test_a_subclass_of_a_basic_type_is_written_as_its_base():
    class Name(str):
        pass

    class Count(int):
        pass

    class Table(dict):
        pass

    value = {"name": Name("x"), "count": Count(7), "table": Table(a=1)}
    assert jsontext.dumps(value, False) == reference_dumps(value, False)


def test_a_subclass_of_the_pair_list_is_written_as_an_object():
    class Pairs(JsonObject):
        pass

    value = Pairs([("a", 1), ("b", [2])])
    assert jsontext.dumps(value) == reference_dumps(value)
    assert jsontext.dumps(value).startswith("{")


def test_nesting_deeper_than_the_prepared_indents_is_written_as_before():
    value = current = []
    for _ in range(40):
        current.append([])
        current = current[0]
    assert jsontext.dumps(value) == reference_dumps(value)


def test_the_double_text_equals_the_text_it_replaced_across_the_whole_range():
    generator = random.Random(SEED)
    values = [0.0, -0.0, 1.0, 100.0, 0.001, 1e-5, 1e16, 1e17, 1e21, 1e22, 5e-324, 1.7976931348623157e308, 12345.678, 2.5e-7]
    values += [struct.unpack("<d", struct.pack("<Q", generator.getrandbits(64)))[0] for _ in range(20000)]
    values += [generator.uniform(-1e6, 1e6) for _ in range(5000)] + [10.0 ** generator.randint(-30, 30) for _ in range(500)]
    for value in values:
        if math.isfinite(value):
            assert jsontext.double_text(value) == reference_double_text(value), repr(value)
    for value in (math.nan, math.inf, -math.inf):
        with pytest.raises(ValueError):
            jsontext.double_text(value)


@pytest.mark.parametrize("name", fixture_names("datatree", "*.json"))
def test_every_data_tree_fixture_is_written_to_the_same_bytes(name):
    expected = fixture_bytes(f"datatree/{name}")
    tree = datatrees.json_loads(expected)
    assert datatrees.json_dumps(tree).encode("utf-8") == expected


@pytest.mark.parametrize("make", [lambda inner: {"k": inner}, lambda inner: [inner]], ids=["dictionaries", "lists"])
def test_a_data_tree_nested_past_the_depth_limit_is_refused_when_written(make):
    def nested(levels: int):
        value = 1
        for _ in range(levels):
            value = make(value)
        return value

    datatrees.json_dumps(nested(datatrees.JSON_MAX_DEPTH))
    with pytest.raises(AssetFormatError):
        datatrees.json_dumps(nested(datatrees.JSON_MAX_DEPTH + 1))
