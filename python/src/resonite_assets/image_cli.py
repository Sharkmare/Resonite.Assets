from __future__ import annotations

import hashlib
import json
from pathlib import Path
from typing import Callable, TextIO

from .binary import AssetFormatError
from .model_check import UsageError
from .textures import png
from .textures.animated_image import AnimatedImage, ImageFileFormat
from .textures.animation_atlas import AnimationAtlas
from .textures.image_file import DecodedFrames, decode_frames
from .textures.pixel_image import PixelImage

USAGE = "image takes: decode <file> | to-png <input> <output.png> | atlas <file>"
FORMAT_NAMES = {ImageFileFormat.PNG: "png", ImageFileFormat.JPEG: "jpeg", ImageFileFormat.GIF: "gif", ImageFileFormat.WEBP: "webp"}


def run(arguments: list[str], output: TextIO, write_whole: Callable) -> int:
    match arguments:
        case ["decode", file]:
            output.write(_json(describe_frames(decode_frames(Path(file).read_bytes()))) + "\n")
        case ["to-png", source, target]:
            first = decode_frames(Path(source).read_bytes()).frames[0].canvas
            write_whole(target, lambda staged: png.write_file(staged, first))
        case ["atlas", file]:
            output.write(_json(describe_atlas(file)) + "\n")
        case _:
            raise UsageError(USAGE)
    return 0


def _json(document: dict) -> str:
    return json.dumps(document, separators=(",", ":"))


def _hash(image: PixelImage) -> str:
    return hashlib.sha256(bytes(image.samples)).hexdigest()


def describe_frames(decoded: DecodedFrames) -> dict:
    first = decoded.frames[0].canvas
    return {
        "format": FORMAT_NAMES[decoded.format],
        "width": first.width,
        "height": first.height,
        "layout": first.layout.json_name,
        "bit_depth": first.bit_depth,
        "animated": decoded.animated,
        "loop_count": decoded.loop_count,
        "frames": [
            {"sha256": _hash(frame.canvas), "delay_numerator": frame.delay.numerator, "delay_denominator": frame.delay.denominator}
            for frame in decoded.frames
        ],
    }


def describe_atlas(file: str) -> dict:
    decoded = decode_frames(Path(file).read_bytes())
    if not decoded.animated:
        raise AssetFormatError("The file holds one image, so there is no atlas to pack.")
    atlas = AnimationAtlas.pack(AnimatedImage(decoded.frames, decoded.loop_count, ImageFileFormat.PNG))
    return {
        "columns": atlas.columns,
        "rows": atlas.rows,
        "frame_width": atlas.frame_width,
        "frame_height": atlas.frame_height,
        "frame_count": atlas.frame_count,
        "loop_count": atlas.loop_count,
        "width": atlas.image.width,
        "height": atlas.image.height,
        "sha256": _hash(atlas.image),
        "frames": [
            {
                "index": timing.index,
                "start_numerator": timing.start.numerator,
                "start_denominator": timing.start.denominator,
                "delay_numerator": timing.delay.numerator,
                "delay_denominator": timing.delay.denominator,
            }
            for timing in atlas.timing.frames
        ],
        "total_numerator": atlas.timing.total.numerator,
        "total_denominator": atlas.timing.total.denominator,
    }
