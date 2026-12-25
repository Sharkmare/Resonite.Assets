"""Writes the JSON input fixtures: the same small document in each JSON format with one input that every reader refuses.

Each refused file differs from its accepted control only in that input, so a reader that refuses the control fails too.
cases.json lists each file with the command that reads it and the exit code every language must give.

    python fixtures/json_input/build_json_input_fixtures.py [--out FOLDER]
"""

import argparse
import json
from pathlib import Path

HERE = Path(__file__).resolve().parent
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


def build(out):
    out.mkdir(parents=True, exist_ok=True)
    cases = []
    for format_name, (extension, template, command) in FORMATS.items():
        for input_name, (text, byte_order_mark, expected_exit) in INPUTS.items():
            name = f"{format_name}_{input_name}.{extension}"
            body = template.format(text="\0").encode("utf-8").replace(b"\0", text)
            (out / name).write_bytes((b"\xef\xbb\xbf" if byte_order_mark else b"") + body)
            cases.append({"file": name, "command": command, "exit": expected_exit})
    (out / "cases.json").write_text(json.dumps({"cases": cases}, indent=2) + "\n", encoding="utf-8", newline="\n")
    return len(cases)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--out", type=Path, default=HERE)
    arguments = parser.parse_args()
    print(f"wrote {build(arguments.out)} cases to {arguments.out}")


if __name__ == "__main__":
    main()
