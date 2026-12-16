"""Writes the WebP decoder fixtures with Pillow's libwebp encoder.

Lossless stills are checked against their source pixels, which cannot differ by a decoder's choice. Every other file
(animations, lossy files) is checked against the frames libwebp itself decodes, written to NAME.expected as RGBA 8-bit
canvases one after another. cases.json lists each file with its size, frames, delays and where the expectation came from.

    python fixtures/webp/build_webp_fixtures.py [--out DIR]
"""

import argparse
import io
import json
import random
import struct
from pathlib import Path

from PIL import Image, ImageDraw

import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
import vp8_stream_writer  # noqa: E402

HERE = Path(__file__).resolve().parent
SEED = 20261216
FRAME_COUNT = 5


def gradient(width, height, alpha=False):
    image = Image.new("RGBA" if alpha else "RGB", (width, height))
    pixels = image.load()
    for y in range(height):
        for x in range(width):
            colour = (x * 255 // max(width - 1, 1), y * 255 // max(height - 1, 1), (x + y) * 255 // max(width + height - 2, 1))
            pixels[x, y] = colour + ((x * 255 // max(width - 1, 1),) if alpha else ())
    return image


def noise(width, height, rng, alpha=False):
    channels = 4 if alpha else 3
    return Image.frombytes("RGBA" if alpha else "RGB", (width, height), bytes(rng.randrange(256) for _ in range(width * height * channels)))


def few_colours(width, height, colours, rng):
    palette = [tuple(rng.randrange(256) for _ in range(3)) for _ in range(colours)]
    image = Image.new("RGB", (width, height))
    pixels = image.load()
    for y in range(height):
        for x in range(width):
            pixels[x, y] = palette[(x // 3 + y // 2 + rng.randrange(2)) % colours]
    return image


def random_colours(width, height, colours, rng):
    palette = [tuple(rng.randrange(256) for _ in range(3)) for _ in range(colours)]
    image = Image.new("RGB", (width, height))
    image.putdata([palette[rng.randrange(colours)] for _ in range(width * height)])
    return image


def correlated_channels(width, height, rng):
    luminance = Image.frombytes("L", (8, 8), bytes(rng.randrange(256) for _ in range(64))).resize((width, height), Image.BICUBIC)
    image = Image.new("RGB", (width, height))
    pixels = []
    for level in luminance.tobytes():
        red = min(255, level + rng.randrange(6))
        green = min(255, level * 3 // 5 + 20 + rng.randrange(6))
        blue = max(0, min(255, red * 7 // 10 - green * 4 // 10 + 60 + rng.randrange(4)))
        pixels.append((red, green, blue))
    image.putdata(pixels)
    return image


def tiled(width, height, rng):
    tile = noise(8, 5, rng)
    image = Image.new("RGB", (width, height))
    for y in range(0, height, 5):
        for x in range(0, width, 8):
            image.paste(tile, (x, y))
    return image


def drawing(width, height, rng, alpha=False):
    image = Image.new("RGBA" if alpha else "RGB", (width, height), (20, 30, 40) + ((0,) if alpha else ()))
    canvas = ImageDraw.Draw(image)
    for _ in range(12):
        box = sorted([rng.randrange(width) for _ in range(2)]) + sorted([rng.randrange(height) for _ in range(2)])
        colour = tuple(rng.randrange(256) for _ in range(3)) + ((rng.randrange(256),) if alpha else ())
        canvas.ellipse([box[0], box[2], box[1] + 1, box[3] + 1], fill=colour)
    return image


def animation_frames(width, height, rng, alpha):
    frames = []
    base = drawing(width, height, rng, alpha)
    for index in range(FRAME_COUNT):
        frame = base.copy()
        canvas = ImageDraw.Draw(frame)
        x, y = 4 + index * 7, 3 + index * 5
        canvas.rectangle([x, y, x + 15, y + 11], fill=(255 - index * 40, index * 50, 90) + ((128 + index * 20,) if alpha else ()))
        frames.append(frame)
    return frames


def lossless_still_cases(rng):
    return [
        ("gradient_method_0", gradient(61, 37), dict(method=0)),
        ("gradient_method_6", gradient(61, 37), dict(method=6)),
        ("gradient_with_alpha", gradient(40, 40, alpha=True), dict(method=6)),
        ("noise_rgb", noise(53, 29, rng), dict(method=4)),
        ("noise_with_alpha", noise(24, 24, rng, alpha=True), dict(method=4)),
        ("drawing_method_1", drawing(97, 61, rng), dict(method=1)),
        ("drawing_method_6", drawing(97, 61, rng), dict(method=6)),
        ("drawing_with_alpha", drawing(80, 50, rng, alpha=True), dict(method=6)),
        ("tiled_back_references", tiled(120, 40, rng), dict(method=6)),
        ("two_colours", few_colours(37, 23, 2, rng), dict(method=6)),
        ("four_colours", few_colours(37, 23, 4, rng), dict(method=6)),
        ("sixteen_colours", few_colours(37, 23, 16, rng), dict(method=6)),
        ("two_colours_random", random_colours(41, 17, 2, rng), dict(method=6)),
        ("three_colours_random", random_colours(41, 17, 3, rng), dict(method=6)),
        ("four_colours_random", random_colours(41, 17, 4, rng), dict(method=6)),
        ("sixteen_colours_random", random_colours(41, 17, 16, rng), dict(method=6)),
        ("correlated_channels", correlated_channels(96, 64, rng), dict(method=6)),
        ("two_hundred_colours", few_colours(60, 50, 200, rng), dict(method=6)),
        ("one_by_one", Image.new("RGB", (1, 1), (12, 34, 56)), dict(method=6)),
        ("wide_strip", gradient(300, 3), dict(method=6)),
        ("tall_strip", gradient(3, 300), dict(method=6)),
        ("tile_edge_sizes", drawing(17, 33, rng), dict(method=6)),
        ("metadata", gradient(32, 32), dict(method=6, icc_profile=b"profile bytes", exif=b"Exif\0\0exif bytes", xmp=b"<x:xmpmeta/>")),
    ]


def write_still(out, name, image, options, cases):
    path = out / f"{name}.webp"
    image.save(path, "WEBP", lossless=True, exact=True, quality=100, **options)
    rgba = image.convert("RGBA")
    (out / f"{name}.expected").write_bytes(rgba.tobytes())
    cases.append(
        dict(file=path.name, expected=f"{name}.expected", width=image.width, height=image.height, frames=1, delays=[0], loop_count=0,
             source="the source pixels", alpha=image.mode == "RGBA", lossless=True))


def write_animation(out, name, frames, durations, loop, options, cases):
    path = out / f"{name}.webp"
    frames[0].save(path, "WEBP", save_all=True, append_images=frames[1:], duration=durations, loop=loop, lossless=True, exact=True, quality=100, **options)
    with Image.open(path) as decoded:
        canvases = []
        delays = []
        for index in range(decoded.n_frames):
            decoded.seek(index)
            canvases.append(decoded.convert("RGBA").tobytes())
            delays.append(decoded.info["duration"])
        size = decoded.size
    (out / f"{name}.expected").write_bytes(b"".join(canvases))
    cases.append(
        dict(file=path.name, expected=f"{name}.expected", width=size[0], height=size[1], frames=len(canvases), delays=delays, loop_count=loop,
             source="libwebp's animation decoder through Pillow", alpha=frames[0].mode == "RGBA", lossless=True))


def riff(*chunks):
    body = b"WEBP" + b"".join(chunks)
    return b"RIFF" + struct.pack("<I", len(body)) + body


def chunk(tag, payload):
    return tag + struct.pack("<I", len(payload)) + payload + (b"\0" if len(payload) & 1 else b"")


def decoded_expectation(out, name, path, cases, lossless, alpha):
    with Image.open(path) as decoded:
        canvases, delays = [], []
        for index in range(decoded.n_frames):
            decoded.seek(index)
            canvases.append(decoded.convert("RGBA").tobytes())
            delays.append(decoded.info.get("duration", 0))
        size = decoded.size
        loop = decoded.info.get("loop", 0)
    (out / f"{name}.expected").write_bytes(b"".join(canvases))
    cases.append(
        dict(file=path.name, expected=f"{name}.expected", width=size[0], height=size[1], frames=len(canvases), delays=delays, loop_count=loop,
             source="libwebp's decoder through Pillow", alpha=alpha, lossless=lossless))


def lossy_pillow_cases(out, rng, cases):
    specs = [
        ("lossy_gradient_quality_90", gradient(61, 37), dict(quality=90, method=4)),
        ("lossy_gradient_quality_10", gradient(61, 37), dict(quality=10, method=6)),
        ("lossy_noise_quality_75", noise(53, 29, rng), dict(quality=75, method=4)),
        ("lossy_drawing_method_0", drawing(97, 61, rng), dict(quality=60, method=0)),
        ("lossy_drawing_method_6", drawing(97, 61, rng), dict(quality=60, method=6)),
        ("lossy_one_by_one", Image.new("RGB", (1, 1), (200, 100, 50)), dict(quality=80)),
        ("lossy_two_by_three", gradient(2, 3), dict(quality=80)),
        ("lossy_odd_sizes", drawing(33, 17, rng), dict(quality=70)),
        ("lossy_with_alpha", drawing(70, 40, rng, alpha=True), dict(quality=70, alpha_quality=100)),
        ("lossy_with_reduced_alpha", drawing(70, 40, rng, alpha=True), dict(quality=70, alpha_quality=20)),
    ]
    for name, image, options in specs:
        path = out / f"{name}.webp"
        image.save(path, "WEBP", lossless=False, **options)
        decoded_expectation(out, name, path, cases, False, image.mode == "RGBA")


def alpha_chunk(alpha_values, width, height, filter_method, compress):
    plane = [alpha_values[y * width:(y + 1) * width] for y in range(height)]
    residual = bytearray()
    for y in range(height):
        for x in range(width):
            if y == 0:
                prediction = plane[0][x - 1] if x else 0
            elif x == 0:
                prediction = plane[y - 1][0]
            elif filter_method == 1:
                prediction = plane[y][x - 1]
            elif filter_method == 2:
                prediction = plane[y - 1][x]
            elif filter_method == 3:
                prediction = max(0, min(255, plane[y][x - 1] + plane[y - 1][x] - plane[y - 1][x - 1]))
            else:
                prediction = 0
            residual.append((plane[y][x] - (prediction if filter_method else 0)) & 255)
    header = bytes([(filter_method << 2) | compress])
    if not compress:
        return chunk(b"ALPH", header + bytes(residual))
    green = Image.new("RGB", (width, height))
    green.putdata([(0, value, 0) for value in residual])
    stream = lossless_chunk(green)[8:]
    return chunk(b"ALPH", header + stream[5:])


def synthetic_cases(out, rng, cases):
    shapes = [(16, 16, 1, 0), (17, 9, 2, 1), (33, 47, 4, 0), (64, 48, 8, 1), (1, 1, 1, 0), (2, 3, 1, 1), (100, 20, 2, 0), (48, 48, 1, 1), (31, 65, 4, 1), (80, 16, 8, 0), (64, 64, 1, 0), (64, 64, 2, 0), (96, 32, 1, 0), (48, 80, 4, 0), (72, 40, 1, 1), (40, 40, 2, 0), (56, 56, 1, 0), (88, 24, 1, 0)]
    for index, (width, height, partitions, simple) in enumerate(shapes):
        stream = vp8_stream_writer.write_frame(width, height, 1000 + index, simple_filter=bool(simple), partitions=partitions)
        name = f"synthetic_{width}x{height}_{partitions}_partitions_{'simple' if simple else 'normal'}_filter"
        path = out / f"{name}.webp"
        path.write_bytes(riff(chunk(b"VP8 ", stream)))
        decoded_expectation(out, name, path, cases, False, False)
    for index, (filter_method, compress) in enumerate([(0, 0), (1, 0), (2, 0), (3, 0), (0, 1), (1, 1), (2, 1), (3, 1)]):
        width, height = 37, 23
        alpha_values = [min(255, max(0, (x * 7 + y * 5 + rng.randrange(40)) % 256)) for y in range(height) for x in range(width)]
        stream = vp8_stream_writer.write_frame(width, height, 2000 + index, partitions=1)
        flags = bytes([0x10, 0, 0, 0]) + struct.pack("<I", width - 1)[:3] + struct.pack("<I", height - 1)[:3]
        data = riff(chunk(b"VP8X", flags), alpha_chunk(alpha_values, width, height, filter_method, compress), chunk(b"VP8 ", stream))
        name = f"synthetic_alpha_filter_{filter_method}_{'lossless' if compress else 'raw'}"
        path = out / f"{name}.webp"
        path.write_bytes(data)
        decoded_expectation(out, name, path, cases, False, True)


def gentle_cases(out, cases):
    for level in (15, 17, 19, 40):
        stream = vp8_stream_writer.write_frame(64, 48, 3000 + level, simple_filter=False, partitions=1, filter_level=level, gentle=True)
        name = f"synthetic_gentle_filter_level_{level}"
        path = out / f"{name}.webp"
        path.write_bytes(riff(chunk(b"VP8 ", stream)))
        decoded_expectation(out, name, path, cases, False, False)


def lossy_animation_cases(out, rng, cases):
    for name, alpha in [("animation_lossy", False), ("animation_lossy_with_alpha", True)]:
        frames = animation_frames(64, 48, rng, alpha)
        path = out / f"{name}.webp"
        frames[0].save(path, "WEBP", save_all=True, append_images=frames[1:], duration=[50, 50, 100, 70, 90], loop=2, lossless=False, quality=70, method=4)
        decoded_expectation(out, name, path, cases, False, alpha)


def lossless_chunk(image):
    buffer = io.BytesIO()
    image.save(buffer, "WEBP", lossless=True, exact=True, quality=100, method=4)
    data = buffer.getvalue()
    assert data[12:16] == b"VP8L", data[12:16]
    return data[12:]


def u24(value):
    return struct.pack("<I", value)[:3]


def anmf(x, y, image, duration, blend, dispose_to_background):
    flags = (0 if blend else 2) | (1 if dispose_to_background else 0)
    body = u24(x // 2) + u24(y // 2) + u24(image.width - 1) + u24(image.height - 1) + u24(duration) + bytes([flags]) + lossless_chunk(image)
    return b"ANMF" + struct.pack("<I", len(body)) + body + (b"\0" if len(body) & 1 else b"")


def hand_assembled_animation(width, height, frames, loop, background):
    extended = b"VP8X" + struct.pack("<I", 10) + bytes([0x12, 0, 0, 0]) + u24(width - 1) + u24(height - 1)
    animation = b"ANIM" + struct.pack("<I", 6) + struct.pack("<I", background) + struct.pack("<H", loop)
    body = b"WEBP" + extended + animation + b"".join(frames)
    return b"RIFF" + struct.pack("<I", len(body)) + body


def write_assembled(out, name, width, height, frames, loop, background, durations, cases, libwebp_only=False):
    path = out / f"{name}.webp"
    path.write_bytes(hand_assembled_animation(width, height, frames, loop, background))
    with Image.open(path) as decoded:
        canvases = []
        for index in range(decoded.n_frames):
            decoded.seek(index)
            canvases.append(decoded.convert("RGBA").tobytes())
    (out / f"{name}.expected").write_bytes(b"".join(canvases))
    cases.append(
        dict(file=path.name, expected=f"{name}.expected", width=width, height=height, frames=len(canvases), delays=durations, loop_count=loop,
             source="libwebp's animation decoder through Pillow", alpha=True, lossless=True, **({"libwebp_only": True} if libwebp_only else {})))


def blend_and_dispose_cases(out, rng, cases):
    def translucent(width, height, alpha_levels):
        image = Image.new("RGBA", (width, height))
        image.putdata([tuple(rng.randrange(256) for _ in range(3)) + (alpha_levels[(x + y) % len(alpha_levels)],) for y in range(height) for x in range(width)])
        return image

    opaque = noise(40, 30, rng)
    layers = [
        (0, 0, opaque.convert("RGBA"), 50, True, False),
        (6, 4, translucent(20, 14, [0, 40, 128, 200, 255]), 60, True, False),
        (10, 8, translucent(16, 10, [90, 180]), 70, True, True),
        (2, 2, translucent(12, 12, [10, 255, 0, 128]), 80, False, False),
        (4, 6, translucent(10, 8, [60, 220]), 90, True, False),
    ]
    frames = [anmf(x, y, image, duration, blend, dispose) for x, y, image, duration, blend, dispose in layers]
    durations = [layer[3] for layer in layers]
    write_assembled(out, "blend_and_dispose", 40, 30, frames, 2, 0xFF336699, durations, cases)


def blend_extremes_cases(out, cases):
    """Every source alpha over the extreme destination alphas and colours, where the 24-bit scale could overflow."""
    colours = [0, 1, 127, 128, 254, 255]
    destination_alphas = [1, 2, 64, 128, 200, 254, 255, 0]
    width, height = 64, 32
    destination, source = Image.new("RGBA", (width, height)), Image.new("RGBA", (width, height))
    destination_pixels, source_pixels = [], []
    for index in range(width * height):
        destination_alpha = destination_alphas[index // 256 % len(destination_alphas)]
        source_alpha = index % 256
        destination_colour, source_colour = index // 7, index // 3
        destination_pixels.append((colours[destination_colour % 6], colours[(destination_colour + 1) % 6], colours[(destination_colour + 4) % 6], destination_alpha))
        source_pixels.append((colours[source_colour % 6], colours[(source_colour + 5) % 6], colours[(source_colour + 2) % 6], source_alpha))
    destination.putdata(destination_pixels)
    source.putdata(source_pixels)
    frames = [anmf(0, 0, destination, 50, True, False), anmf(0, 0, source, 50, True, False)]
    write_assembled(out, "blend_extremes", width, height, frames, 0, 0x00000000, [50, 50], cases, libwebp_only=True)


def key_frame_cases(out, cases):
    """Frames libwebp decodes without blending (key frames) and the pixels it copies inside a disposed rectangle."""
    rng = random.Random(SEED + 1)

    def translucent(width, height):
        image = Image.new("RGBA", (width, height))
        image.putdata([tuple(rng.randrange(256) for _ in range(3)) + (rng.choice([0, 1, 60, 128, 200, 254, 255]),) for _ in range(width * height)])
        return image

    layers = [
        (0, 0, translucent(40, 30), 50, True, False),
        (4, 6, translucent(20, 14), 60, True, True),
        (10, 10, translucent(16, 12), 70, True, False),
        (0, 0, translucent(40, 30), 80, True, True),
        (6, 8, translucent(10, 10), 90, True, True),
        (2, 20, translucent(12, 8), 40, True, True),
        (20, 4, translucent(14, 10), 45, True, False),
    ]
    frames = [anmf(x, y, image, duration, blend, dispose) for x, y, image, duration, blend, dispose in layers]
    write_assembled(out, "key_frame_rules", 40, 30, frames, 0, 0x00000000, [layer[3] for layer in layers], cases, libwebp_only=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--out", type=Path, default=HERE)
    arguments = parser.parse_args()
    out = arguments.out
    out.mkdir(parents=True, exist_ok=True)
    rng = random.Random(SEED)
    cases = []
    for name, image, options in lossless_still_cases(rng):
        write_still(out, name, image, options, cases)
    write_animation(out, "animation_opaque", animation_frames(64, 48, rng, False), [40, 80, 120, 40, 200], 0, dict(method=4), cases)
    write_animation(out, "animation_with_alpha", animation_frames(64, 48, rng, True), [30, 30, 60, 90, 120], 3, dict(method=4), cases)
    blend_and_dispose_cases(out, rng, cases)
    blend_extremes_cases(out, cases)
    key_frame_cases(out, cases)
    lossy_pillow_cases(out, rng, cases)
    synthetic_cases(out, rng, cases)
    gentle_cases(out, cases)
    lossy_animation_cases(out, rng, cases)
    (out / "cases.json").write_text(json.dumps(dict(cases=cases), indent=2) + "\n", encoding="utf-8", newline="\n")
    print(f"{len(cases)} cases in {out}")


if __name__ == "__main__":
    main()
