"""Writes the JSON input fixtures: the same small document in each JSON format with one input that every reader refuses.

Each refused file differs from its accepted control only in that input, so a reader that refuses the control fails too.
cases.json lists each file with the command that reads it and the exit code every language must give.
The typed JSON cases also name the BSON every language must write, made from the values they stand for.

    python fixtures/json_input/build_json_input_fixtures.py [--out FOLDER]
"""

import argparse
import json
import math
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1] / "python" / "src"))

from resonite_assets import datatrees  # noqa: E402
from resonite_assets.datatrees import Int32  # noqa: E402

ACCEPTED, REFUSED = 0, 1

FORMATS = {
    "datatree": ("json", '{{"Text": "{text}"}}', ["convert", "{file}", "{scratch}/out.bson"]),
    "animj": ("animj", '{{"name": "{text}", "globalDuration": 1, "tracks": []}}', ["convert", "{file}", "{scratch}/out.animx"]),
    "gltf": ("gltf", '{{"asset": {{"version": "2.0", "generator": "{text}"}}, "scenes": [{{}}]}}', ["check", "{file}"]),
}

# name: (bytes inside the string, whether to put a byte order mark first, expected exit code)
INPUTS = {
    "lone_high_surrogate_escape": (b"a\\ud800b", False, REFUSED),
    "lone_low_surrogate_escape": (b"a\\udc00b", False, REFUSED),
    "high_surrogate_without_its_pair": (b"a\\ud83d\\u0041", False, REFUSED),
    "high_surrogate_followed_by_hex_digits": (b"a\\ud83dxxdc00b", False, REFUSED),
    "high_and_low_surrogate_escapes_apart": (b"a\\ud83dx\\udd11b", False, REFUSED),
    "invalid_utf8_byte": (b"a\xffb", False, REFUSED),
    "utf8_encoded_surrogate": (b"a\xed\xa0\x80b", False, REFUSED),
    "leading_byte_order_mark": (b"abc", True, REFUSED),
    "surrogate_pair_escape": (b"a\\ud83d\\udd11b", False, ACCEPTED),
    "escaped_backslash_before_surrogate_text": (b"a\\\\ud800b", False, ACCEPTED),
    "multibyte_utf8": ("Schl\u00fcssel \u9375 \U0001F511".encode("utf-8"), False, ACCEPTED),
}


def _nested(levels):
    """A dictionary holding lists until `levels` containers are open, the dictionary counted."""
    value = []
    for _ in range(levels - 2):
        value = [value]
    return '{"a": ' + "[" * (levels - 1) + "]" * (levels - 1) + "}", {"a": value}


def _long_tree():
    """Past every reader's buffer, with escapes, multibyte text and tagged values falling on its edges."""
    text = '{"Schl\u00fcssel \u9375": ["' + "\u9375\\ud83d\\udd11\\n x" * 6000 + '"' + ', {"$int32": -7}, -7, 0.5, "\u00fc"' * 3000 + "]}"
    return text, {"Schl\u00fcssel \u9375": ["\u9375\U0001F511\n x" * 6000, *[Int32(-7), -7, 0.5, "\u00fc"] * 3000]}


# name: (document, the tree it stands for, or None where every reader refuses it)
TYPED = {
    "duplicate_key": ('{"a": 1, "a": 2}', None),
    "duplicate_key_in_a_list": ('{"l": [{"a": 1, "a": 2}]}', None),
    "int32_out_of_range": ('{"a": {"$int32": 3000000000}}', None),
    "int32_with_a_fraction": ('{"a": {"$int32": 5.0}}', None),
    "int32_as_text": ('{"a": {"$int32": "5"}}', None),
    "int64_out_of_range": ('{"a": 9223372036854775808}', None),
    "binary_not_base64": ('{"a": {"$binary": "!"}}', None),
    "trailing_comma": ('{"a": 1,}', None),
    "tag_name_beside_another_property": ('{"a": {"$int32": "x", "b": 1}, "c": {"b": 1, "$date": 2}}', {"a": {"$int32": "x", "b": 1}, "c": {"b": 1, "$date": 2}}),
    "number_forms": ('{"a": [-0, -0.0, 1e2, 9223372036854775807, -9223372036854775808, {"$double": "-Infinity"}]}', {"a": [0, -0.0, 100.0, 9223372036854775807, -9223372036854775808, float("-inf")]}),
    "double_spellings": ('{"a": [{"$double": "NaN"}, {"$double": "-nan"}, {"$double": " +NaN "}, {"$double": "infinity"}, {"$double": "1,000.5"}]}', {"a": [-math.nan, -math.nan, -math.nan, float("inf"), 1000.5]}),
    "double_short_infinity": ('{"a": {"$double": "inf"}}', None),
    "double_with_underscore": ('{"a": {"$double": "1_000"}}', None),
    "text_after_the_document": ('{"a": 1} x', None),
    "second_document": ('{"a": 1}{"a": 1}', None),
    "space_after_the_document": ('{"a": 1} \r\n\t ', {"a": 1}),
    "nested_to_the_bound": _nested(1024),
    "nested_past_the_bound": (_nested(1025)[0], None),
    "longer_than_a_buffer": _long_tree(),
}


def _typed_cases(out):
    cases = []
    for input_name, (document, tree) in TYPED.items():
        name = f"datatree_{input_name}.json"
        (out / name).write_bytes(document.encode("utf-8"))
        case = {"file": name, "command": FORMATS["datatree"][2], "exit": REFUSED if tree is None else ACCEPTED}
        if tree is not None:
            case["bson"] = f"datatree_{input_name}.bson"
            (out / case["bson"]).write_bytes(datatrees.bson_write(tree))
        cases.append(case)
    return cases


def build(out):
    out.mkdir(parents=True, exist_ok=True)
    cases = []
    for format_name, (extension, template, command) in FORMATS.items():
        for input_name, (text, byte_order_mark, expected_exit) in INPUTS.items():
            name = f"{format_name}_{input_name}.{extension}"
            body = template.format(text="\0").encode("utf-8").replace(b"\0", text)
            (out / name).write_bytes((b"\xef\xbb\xbf" if byte_order_mark else b"") + body)
            cases.append({"file": name, "command": command, "exit": expected_exit})
    cases += _typed_cases(out)
    (out / "cases.json").write_text(json.dumps({"cases": cases}, indent=2) + "\n", encoding="utf-8", newline="\n")
    return len(cases)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--out", type=Path, default=HERE)
    arguments = parser.parse_args()
    print(f"wrote {build(arguments.out)} cases to {arguments.out}")


if __name__ == "__main__":
    main()
