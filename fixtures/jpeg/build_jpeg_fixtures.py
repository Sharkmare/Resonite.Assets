"""Writes the JPEG decoder fixtures with Pillow, whose JPEG codec is libjpeg-turbo, so the files and their expected
samples come from code this repository shares nothing with.

For each case: NAME.jpg, encoded by libjpeg-turbo with the case's settings, and NAME.expected, libjpeg-turbo's decode of
it (integer IDCT, fancy upsampling) as raw interleaved 8-bit samples, top row first. cases.json lists them.

    python fixtures/jpeg/build_jpeg_fixtures.py [--out DIR]

The files are kept as committed. A different libjpeg-turbo may encode different bytes; rebuild only to add a case.
"""

import argparse
import json
import random
from pathlib import Path

from PIL import Image, features

HERE = Path(__file__).resolve().parent
EXIF_ORIENTATION_TAG = 0x0112

# name, size, mode, encoder settings (Pillow's JPEG save options), EXIF orientation or None
CASES = [
    ("gray_baseline", (37, 29), "L", {"quality": 90}, None),
    ("gray_progressive", (37, 29), "L", {"quality": 90, "progressive": True}, None),
    ("colour_444", (37, 29), "RGB", {"quality": 90, "subsampling": 0}, None),
    ("colour_422", (37, 29), "RGB", {"quality": 90, "subsampling": 1}, None),
    ("colour_420", (37, 29), "RGB", {"quality": 90, "subsampling": 2}, None),
    ("colour_420_progressive", (37, 29), "RGB", {"quality": 90, "subsampling": 2, "progressive": True}, None),
    ("colour_444_progressive", (37, 29), "RGB", {"quality": 75, "subsampling": 0, "progressive": True}, None),
    ("colour_420_restarts", (37, 29), "RGB", {"quality": 90, "subsampling": 2, "restart_marker_blocks": 1}, None),
    ("colour_422_progressive_restarts", (37, 29), "RGB", {"quality": 80, "subsampling": 1, "progressive": True, "restart_marker_rows": 1}, None),
    ("colour_420_optimized", (64, 48), "RGB", {"quality": 95, "subsampling": 2, "optimize": True}, None),
    ("colour_420_low_quality", (40, 24), "RGB", {"quality": 10, "subsampling": 2}, None),
    ("colour_rgb_adobe", (37, 29), "RGB", {"quality": 90, "subsampling": 0, "keep_rgb": True}, None),
    ("colour_420_one_pixel", (1, 1), "RGB", {"quality": 90, "subsampling": 2}, None),
    ("colour_420_odd", (17, 9), "RGB", {"quality": 90, "subsampling": 2}, None),
    ("colour_420_orientation_6", (16, 16), "RGB", {"quality": 90, "subsampling": 2}, 6),
]


def test_image(size, mode, seed):
    """Smooth ramps, a hard edge and noise, so every frequency and both chroma axes carry data."""
    width, height = size
    generator = random.Random(seed)
    image = Image.new("RGB", size)
    pixels = image.load()
    for y in range(height):
        for x in range(width):
            edge = 80 if x > width // 2 else 0
            red = min(255, x * 255 // max(1, width - 1) // 2 + edge + generator.randrange(-20, 21))
            green = min(255, y * 255 // max(1, height - 1) + generator.randrange(-20, 21))
            blue = min(255, (x + y) * 4 % 256)
            pixels[x, y] = (max(red, 0), max(green, 0), blue)
    return image.convert(mode)


def build(out_dir):
    out_dir.mkdir(parents=True, exist_ok=True)
    entries = []
    for index, (name, size, mode, settings, orientation) in enumerate(CASES):
        image = test_image(size, mode, index)
        options = dict(settings)
        if orientation is not None:
            exif = Image.Exif()
            exif[EXIF_ORIENTATION_TAG] = orientation
            options["exif"] = exif.tobytes()
        path = out_dir / f"{name}.jpg"
        image.save(path, "JPEG", **options)
        with Image.open(path) as decoded:
            decoded.load()
            expected = decoded.tobytes()
            decoded_mode = decoded.mode
        (out_dir / f"{name}.expected").write_bytes(expected)
        entries.append({
            "file": path.name,
            "expected": f"{name}.expected",
            "width": size[0],
            "height": size[1],
            "components": 1 if decoded_mode == "L" else 3,
            "progressive": bool(settings.get("progressive")),
            "restarts": "restart_marker_blocks" in settings or "restart_marker_rows" in settings,
            "rgb": bool(settings.get("keep_rgb")),
            "orientation": orientation,
        })
    manifest = {
        "encoder": f"Pillow with libjpeg-turbo {features.version('jpg')}",
        "cases": entries,
    }
    (out_dir / "cases.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    return len(entries)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", type=Path, default=HERE)
    arguments = parser.parse_args()
    print(f"wrote {build(arguments.out)} cases to {arguments.out}")


if __name__ == "__main__":
    main()
