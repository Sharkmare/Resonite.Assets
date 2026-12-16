"""Writes the VP8 constant tables as a C# file, read from the image-webp crate's lossy/common.rs.

The tables (probabilities, trees, quantizer steps, zigzag and band order) are numbers the VP8 format fixes; image-webp
0.2.5 is MIT OR Apache-2.0, taken here under the MIT licence (see THIRD-PARTY-NOTICES). Only the tables are read; the
decoder is this repository's own.

    python fixtures/webp/extract_vp8_tables.py CRATE_DIR/src/lossy/common.rs OUTPUT.cs
"""

import argparse
import re
from pathlib import Path

TOKEN_SYMBOLS = {
    "DC_PRED": 0, "V_PRED": 1, "H_PRED": 2, "TM_PRED": 3, "B_PRED": 4,
    "B_DC_PRED": 0, "B_TM_PRED": 1, "B_VE_PRED": 2, "B_HE_PRED": 3, "B_LD_PRED": 4,
    "B_RD_PRED": 5, "B_VR_PRED": 6, "B_VL_PRED": 7, "B_HD_PRED": 8, "B_HU_PRED": 9,
    "DCT_0": 0, "DCT_1": 1, "DCT_2": 2, "DCT_3": 3, "DCT_4": 4, "DCT_CAT1": 5, "DCT_CAT2": 6,
    "DCT_CAT3": 7, "DCT_CAT4": 8, "DCT_CAT5": 9, "DCT_CAT6": 10, "DCT_EOB": 11,
}

TABLES = [
    # rust name, C# name, C# element type, expected element count
    ("KEYFRAME_YMODE_TREE", "KeyframeLumaModeTree", "sbyte", 8),
    ("KEYFRAME_YMODE_PROBS", "KeyframeLumaModeProbabilities", "byte", 4),
    ("KEYFRAME_BPRED_MODE_TREE", "KeyframeSubblockModeTree", "sbyte", 18),
    ("KEYFRAME_BPRED_MODE_PROBS", "KeyframeSubblockModeProbabilities", "byte", 900),
    ("KEYFRAME_UV_MODE_TREE", "KeyframeChromaModeTree", "sbyte", 6),
    ("KEYFRAME_UV_MODE_PROBS", "KeyframeChromaModeProbabilities", "byte", 3),
    ("SEGMENT_ID_TREE", "SegmentTree", "sbyte", 6),
    ("COEFF_UPDATE_PROBS", "CoefficientUpdateProbabilities", "byte", 1056),
    ("COEFF_PROBS", "DefaultCoefficientProbabilities", "byte", 1056),
    ("DCT_TOKEN_TREE", "TokenTree", "sbyte", 22),
    ("PROB_DCT_CAT", "ExtraBitProbabilities", "byte", 72),
    ("DCT_CAT_BASE", "ExtraBitBase", "byte", 6),
    ("COEFF_BANDS", "CoefficientBands", "byte", 16),
    ("DC_QUANT", "DcQuantizerSteps", "short", 128),
    ("AC_QUANT", "AcQuantizerSteps", "short", 128),
    ("ZIGZAG", "ZigzagOrder", "byte", 16),
]


def table_body(source, rust_name):
    match = re.search(rf"const {rust_name}\b[^=]*=\s*(.*?);\s*\n", source, re.S)
    if not match:
        raise SystemExit(f"{rust_name} not found")
    return match.group(1)


def table_values(body):
    values = []
    for token in re.findall(r"-?[A-Z_][A-Z_0-9]*|-?\d+", body):
        negative = token.startswith("-")
        name = token.lstrip("-")
        number = TOKEN_SYMBOLS[name] if name in TOKEN_SYMBOLS else int(name)
        values.append(-number if negative else number)
    return values


def csharp_array(name, element, values):
    lines = [f"    private static readonly {element}[] {name} ="]
    lines.append("    [")
    for start in range(0, len(values), 16):
        lines.append("        " + ", ".join(str(value) for value in values[start:start + 16]) + ",")
    lines.append("    ];")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("common_rs", type=Path)
    parser.add_argument("output", type=Path)
    arguments = parser.parse_args()
    source = arguments.common_rs.read_text(encoding="utf-8")
    blocks = []
    for rust_name, csharp_name, element, expected in TABLES:
        body = table_body(source, rust_name)
        values = table_values(re.sub(r"\[[A-Za-z0-9_ ;\-:<>*+]*\]\s*(?==)", "", body))
        if len(values) != expected:
            raise SystemExit(f"{rust_name} has {len(values)} values, expected {expected}")
        blocks.append(csharp_array(csharp_name, element, values))
    text = "namespace Resonite.Assets.Textures;\n\npublic static partial class WebPFormat\n{\n" + "\n\n".join(blocks) + "\n}\n"
    arguments.output.write_text(text, encoding="utf-8", newline="\n")
    print(f"{len(blocks)} tables, {sum(e[3] for e in TABLES)} values")


if __name__ == "__main__":
    main()
