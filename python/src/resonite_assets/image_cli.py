from __future__ import annotations

import hashlib
import json
from pathlib import Path
from typing import Callable, TextIO

from .binary import AssetFormatError
from .model_check import UsageError, parse_decimal
from .textures import dds, mip_chain, png
from .textures.animated_image import AnimatedImage, ImageFileFormat
from .textures.animation_atlas import AnimationAtlas
from .textures.image_file import DecodedFrames, decode_frames
from .textures.mip_chain import ChainSettings, ColourSpace, EdgeMode, MipFilter
from .textures.pixel_image import PixelImage

USAGE = ("image takes: decode <file> | to-png <input> <output.png> | to-dds <input> <output.dds> [--storage S] [--filter F] "
         "[--edge E] [--colour-space C] [--normal-map] [--alpha-cutoff N] | atlas <file>")
FORMAT_NAMES = {ImageFileFormat.PNG: "png", ImageFileFormat.JPEG: "jpeg", ImageFileFormat.GIF: "gif", ImageFileFormat.WEBP: "webp"}


def run(arguments: list[str], output: TextIO, write_whole: Callable) -> int:
    match arguments:
        case ["decode", file]:
            content = Path(file).read_bytes()
            description = describe_dds(content) if dds.is_dds(content) else describe_frames(decode_frames(content))
            output.write(_json(description) + "\n")
        case ["to-png", source, target]:
            first = _first_picture(source)
            write_whole(target, lambda staged: png.write_file(staged, first))
        case ["to-dds", source, target, *options]:
            storage, settings = _parse_to_dds(options)
            level_zero = _first_picture(source).to_rgba_image()
            image = mip_chain.build_dds(level_zero.pixels.reshape(level_zero.height, level_zero.width, dds.CHANNELS), settings, storage)
            write_whole(target, lambda staged: dds.write_file(staged, image.storage, image.levels))
        case ["atlas", file]:
            output.write(_json(describe_atlas(file)) + "\n")
        case _:
            raise UsageError(USAGE)
    return 0


# A still PNG keeps its tRNS colour apart from the pixels, so a converted picture has to apply it.
def _first_picture(source: str) -> PixelImage:
    content = Path(source).read_bytes()
    if png.is_png(content) and not png.is_animated(content):
        return png.read(content).with_transparent_colour_as_alpha()
    return decode_frames(content).frames[0].canvas


def _parse_to_dds(options: list[str]) -> tuple[dds.DdsStorage | None, ChainSettings]:
    storage = None
    settings = ChainSettings()
    position = 0
    while position < len(options):
        option = options[position]
        if option == "--normal-map":
            settings.normal_map = True
            position += 1
        elif option in ("--storage", "--filter", "--edge", "--colour-space", "--alpha-cutoff") and position + 1 < len(options):
            text = options[position + 1]
            position += 2
            if option == "--storage":
                storage = _choose(text, option, {each.value: each for each in dds.DdsStorage})
            elif option == "--filter":
                settings.filter = _choose(text, option, {each.value: each for each in MipFilter})
            elif option == "--edge":
                settings.edge = _choose(text, option, {each.value: each for each in EdgeMode})
            elif option == "--colour-space":
                settings.colour_space = _choose(text, option, {each.value: each for each in ColourSpace})
            else:
                settings.alpha_cutoff = _alpha_cutoff(text)
        else:
            raise UsageError("Unknown options: " + " ".join(options[position:]))
    return storage, settings


def _choose(text: str, option: str, choices: dict):
    if text not in choices:
        raise UsageError(f"{option} takes one of {', '.join(choices)}, not '{text}'.")
    return choices[text]


def _alpha_cutoff(text: str) -> float:
    cutoff = parse_decimal(text)
    if cutoff is None or not 0 < cutoff < 1:
        raise UsageError(f"--alpha-cutoff takes a number above 0 and below 1, not '{text}'.")
    return cutoff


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


def describe_dds(content: bytes) -> dict:
    payloads = dds.level_payloads(content)
    first = payloads.levels[0]
    return {
        "format": "dds",
        "width": first.width,
        "height": first.height,
        "storage": payloads.storage.value,
        "engine_format": payloads.storage.engine_format,
        "levels": [{"width": level.width, "height": level.height, "sha256": hashlib.sha256(level.data).hexdigest()} for level in payloads.levels],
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
