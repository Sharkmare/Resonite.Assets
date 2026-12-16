"""Writes the APNG decoder fixtures.

Two sources, neither sharing code with this repository's .NET reader:

- Pillow writes and decodes the 8-bit cases (its own APNG encoder and compositor).
- The cases Pillow cannot write (16-bit, fractional delays, a zero delay denominator, gray with a colour key, every
  dispose and blend in one file) are written chunk by chunk here, and their expected frames come from an exact
  composite in fractions, rounded half up.

For each case: NAME.png and NAME.expected, every composited frame as RGBA at the file's depth (16-bit big-endian),
frames one after another. cases.json lists them with their delays and the tolerance a decoder is held to.

    python fixtures/apng/build_apng_fixtures.py [--out DIR]
"""

import argparse
import json
import random
import struct
import zlib
from fractions import Fraction
from pathlib import Path

from PIL import Image

HERE = Path(__file__).resolve().parent
SIGNATURE = b"\x89PNG\r\n\x1a\n"
COLOUR_TYPE_GRAY = 0
COLOUR_TYPE_RGBA = 6
DISPOSE_NONE, DISPOSE_BACKGROUND, DISPOSE_PREVIOUS = 0, 1, 2
BLEND_SOURCE, BLEND_OVER = 0, 1
# Pillow's reader blends Over by pasting through the frame's alpha, which mixes alpha too, so its cases blend by Source.


def noise_frame(generator, size, mode, transparent_share):
    width, height = size
    channels = {"RGBA": 4, "RGB": 3, "L": 1}[mode]
    pixels = bytearray()
    for _ in range(width * height):
        sample = [generator.randrange(256) for _ in range(channels)]
        if mode == "RGBA":
            roll = generator.random()
            sample[3] = 0 if roll < transparent_share else 255 if roll < 0.6 else generator.randrange(1, 255)
        pixels.extend(sample)
    return Image.frombytes(mode, size, bytes(pixels))


def pillow_case(name, size, mode, frame_count, durations, disposal, blend, default_image, seed, out):
    generator = random.Random(seed)
    if mode == "P":
        frames = [noise_frame(generator, size, "RGB", 0).quantize(16) for _ in range(frame_count)]
    else:
        frames = [noise_frame(generator, size, mode, 0.25) for _ in range(frame_count)]
    path = out / f"{name}.png"
    options = {"save_all": True, "append_images": frames[1:], "duration": durations, "loop": 0, "disposal": disposal, "blend": blend}
    if default_image:
        options["default_image"] = True
    frames[0].save(path, **options)
    decoded = Image.open(path)
    first_animation_frame = 1 if decoded.info.get("default_image") else 0
    expected = bytearray()
    for index in range(first_animation_frame, decoded.n_frames):
        decoded.seek(index)
        expected.extend(decoded.convert("RGBA").tobytes())
    (out / f"{name}.expected").write_bytes(bytes(expected))
    animation_frames = decoded.n_frames - first_animation_frame
    delays = file_delays(path.read_bytes())
    return {"file": path.name, "expected": f"{name}.expected", "width": size[0], "height": size[1], "bit_depth": 8,
            "frames": animation_frames, "delays": delays, "plays": 0, "default_image_is_frame": not default_image,
            "source": "Pillow", "tolerance": 0}


def file_delays(png):
    """Each fcTL's delay as the file holds it, a zero denominator read as 100."""
    delays, position = [], len(SIGNATURE)
    while position < len(png):
        length, name = struct.unpack(">I4s", png[position:position + 8])
        if name == b"fcTL":
            numerator, denominator = struct.unpack(">HH", png[position + 8 + 20:position + 8 + 24])
            delays.append([numerator, denominator or 100])
        position += 12 + length
    return delays


def chunk(name, data):
    body = name + data
    return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body))


def image_data(width, height, samples, bytes_per_pixel):
    row_bytes = width * bytes_per_pixel
    rows = b"".join(b"\x00" + samples[row * row_bytes:(row + 1) * row_bytes] for row in range(height))
    return zlib.compress(rows, 9)


def write_apng(width, height, bit_depth, colour_type, frames, default_is_frame, plays, transparent=None, fallback=None):
    """frames: list of dicts with x, y, width, height, num, den, dispose, blend, samples (file layout)."""
    bytes_per_pixel = {COLOUR_TYPE_GRAY: 1, COLOUR_TYPE_RGBA: 4}[colour_type] * bit_depth // 8
    out = bytearray(SIGNATURE)
    out += chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, bit_depth, colour_type, 0, 0, 0))
    if transparent is not None:
        out += chunk(b"tRNS", struct.pack(">H", transparent))
    out += chunk(b"acTL", struct.pack(">II", len(frames), plays))
    sequence = 0

    def frame_control(frame):
        nonlocal sequence
        data = struct.pack(">IIIIIHHBB", sequence, frame["width"], frame["height"], frame["x"], frame["y"],
                           frame["num"], frame["den"], frame["dispose"], frame["blend"])
        sequence += 1
        return chunk(b"fcTL", data)

    if default_is_frame:
        out += frame_control(frames[0])
        out += chunk(b"IDAT", image_data(width, height, frames[0]["samples"], bytes_per_pixel))
        rest = frames[1:]
    else:
        out += chunk(b"IDAT", image_data(width, height, fallback, bytes_per_pixel))
        rest = frames
    for frame in rest:
        out += frame_control(frame)
        compressed = image_data(frame["width"], frame["height"], frame["samples"], bytes_per_pixel)
        half = len(compressed) // 2
        for part in (compressed[:half], compressed[half:]):
            out += chunk(b"fdAT", struct.pack(">I", sequence) + part)
            sequence += 1
    out += chunk(b"IEND", b"")
    return bytes(out)


def samples_of(raw, bit_depth):
    if bit_depth == 8:
        return list(raw)
    return [raw[index] << 8 | raw[index + 1] for index in range(0, len(raw), 2)]


def raw_of(samples, bit_depth):
    if bit_depth == 8:
        return bytes(samples)
    return b"".join(struct.pack(">H", sample) for sample in samples)


def to_rgba(samples, colour_type, maximum, transparent):
    if colour_type == COLOUR_TYPE_RGBA:
        return [samples[index:index + 4] for index in range(0, len(samples), 4)]
    return [[value, value, value, 0 if value == transparent else maximum] for value in samples]


def round_half_up(value):
    return int(value + Fraction(1, 2)) if value >= 0 else -int(-value + Fraction(1, 2))


def over(source, target, maximum):
    source_alpha, target_alpha = Fraction(source[3], maximum), Fraction(target[3], maximum)
    if source[3] == 0:
        return target
    if source[3] == maximum:
        return source
    alpha = source_alpha + target_alpha * (1 - source_alpha)
    colour = [(source[channel] * source_alpha + target[channel] * target_alpha * (1 - source_alpha)) / alpha for channel in range(3)]
    return [round_half_up(value) for value in colour] + [round_half_up(alpha * maximum)]


def composite(width, height, bit_depth, colour_type, frames, transparent):
    """The APNG specification's output buffer, exactly: returns every frame's canvas as RGBA samples."""
    maximum = (1 << bit_depth) - 1
    canvas = [[0, 0, 0, 0] for _ in range(width * height)]
    outputs = []
    for index, frame in enumerate(frames):
        dispose = DISPOSE_BACKGROUND if index == 0 and frame["dispose"] == DISPOSE_PREVIOUS else frame["dispose"]
        pixels = to_rgba(samples_of(frame["samples"], bit_depth), colour_type, maximum, transparent)
        region = [(frame["y"] + row) * width + frame["x"] + column for row in range(frame["height"]) for column in range(frame["width"])]
        saved = [list(canvas[position]) for position in region]
        for position, pixel in zip(region, pixels):
            canvas[position] = list(pixel) if frame["blend"] == BLEND_SOURCE else over(pixel, canvas[position], maximum)
        outputs.append(raw_of([sample for pixel in canvas for sample in pixel], bit_depth))
        if dispose == DISPOSE_BACKGROUND:
            for position in region:
                canvas[position] = [0, 0, 0, 0]
        elif dispose == DISPOSE_PREVIOUS:
            for position, pixel in zip(region, saved):
                canvas[position] = pixel
    return b"".join(outputs)


def random_samples(generator, count, bit_depth, channels, alpha_mix):
    maximum = (1 << bit_depth) - 1
    values = []
    for _ in range(count):
        pixel = [generator.randrange(maximum + 1) for _ in range(channels)]
        if channels == 4:
            roll = generator.random()
            pixel[3] = 0 if roll < alpha_mix else maximum if roll < 0.5 else generator.randrange(1, maximum)
        values.extend(pixel)
    return raw_of(values, bit_depth)


def hand_frames(generator, width, height, bit_depth, channels, plan):
    frames = []
    for x, y, frame_width, frame_height, numerator, denominator, dispose, blend in plan:
        frames.append({"x": x, "y": y, "width": frame_width, "height": frame_height, "num": numerator, "den": denominator,
                       "dispose": dispose, "blend": blend,
                       "samples": random_samples(generator, frame_width * frame_height, bit_depth, channels, 0.2)})
    return frames


def hand_case(name, width, height, bit_depth, colour_type, plan, default_is_frame, plays, seed, out, transparent=None):
    generator = random.Random(seed)
    channels = 4 if colour_type == COLOUR_TYPE_RGBA else 1
    frames = hand_frames(generator, width, height, bit_depth, channels, plan)
    if transparent is not None:
        key_bytes = raw_of([transparent], bit_depth)
        for frame in frames:
            frame["samples"] = key_bytes * 3 + frame["samples"][len(key_bytes) * 3:]
    fallback = None if default_is_frame else random_samples(generator, width * height, bit_depth, channels, 0)
    path = out / f"{name}.png"
    path.write_bytes(write_apng(width, height, bit_depth, colour_type, frames, default_is_frame, plays, transparent, fallback))
    (out / f"{name}.expected").write_bytes(composite(width, height, bit_depth, colour_type, frames, transparent))
    return {"file": path.name, "expected": f"{name}.expected", "width": width, "height": height, "bit_depth": bit_depth,
            "frames": len(frames), "delays": [[step[4], step[5] or 100] for step in plan], "plays": plays,
            "default_image_is_frame": default_is_frame, "source": "exact composite in fractions", "tolerance": 0}


def extreme_levels(bit_depth):
    maximum = (1 << bit_depth) - 1
    alphas = sorted({1, 2, maximum >> 1, (maximum >> 1) + 1, maximum - 1})
    colours = sorted({0, 1, (maximum >> 1) + 1, maximum - 1, maximum})
    return alphas, colours


def extreme_blend_case(name, bit_depth, out):
    """Every pair of extreme alphas and colours blended Over, so a narrow integer in a blend overflows or rounds wrongly."""
    alphas, colours = extreme_levels(bit_depth)
    pairs = [(target_alpha, source_alpha, target_colour, source_colour)
             for target_alpha in alphas for source_alpha in alphas for target_colour in range(len(colours)) for source_colour in range(len(colours))]
    width = len(alphas) * len(alphas)
    height = len(colours) * len(colours)
    target_samples, source_samples = [], []
    for target_alpha, source_alpha, target_colour, source_colour in pairs:
        target_samples += [colours[target_colour], colours[(target_colour + 1) % len(colours)], colours[(target_colour + 2) % len(colours)], target_alpha]
        source_samples += [colours[source_colour], colours[(source_colour + 2) % len(colours)], colours[(source_colour + 1) % len(colours)], source_alpha]
    frames = [
        {"x": 0, "y": 0, "width": width, "height": height, "num": 1, "den": 10, "dispose": DISPOSE_NONE, "blend": BLEND_SOURCE,
         "samples": raw_of(target_samples, bit_depth)},
        {"x": 0, "y": 0, "width": width, "height": height, "num": 1, "den": 10, "dispose": DISPOSE_NONE, "blend": BLEND_OVER,
         "samples": raw_of(source_samples, bit_depth)},
    ]
    path = out / f"{name}.png"
    path.write_bytes(write_apng(width, height, bit_depth, COLOUR_TYPE_RGBA, frames, True, 0, None, None))
    (out / f"{name}.expected").write_bytes(composite(width, height, bit_depth, COLOUR_TYPE_RGBA, frames, None))
    return {"file": path.name, "expected": f"{name}.expected", "width": width, "height": height, "bit_depth": bit_depth,
            "frames": 2, "delays": [[1, 10], [1, 10]], "plays": 0, "default_image_is_frame": True,
            "source": "exact composite in fractions", "tolerance": 0}


def build(out):
    out.mkdir(parents=True, exist_ok=True)
    every_operation = [
        (0, 0, 12, 10, 1, 3, DISPOSE_NONE, BLEND_SOURCE),
        (2, 1, 7, 6, 1, 0, DISPOSE_PREVIOUS, BLEND_OVER),
        (4, 3, 8, 7, 7, 100, DISPOSE_BACKGROUND, BLEND_OVER),
        (1, 2, 9, 5, 0, 1, DISPOSE_NONE, BLEND_OVER),
        (0, 0, 12, 10, 250, 1000, DISPOSE_PREVIOUS, BLEND_OVER),
    ]
    cases = [
        pillow_case("rgba_disposal_blend", (16, 12), "RGBA", 5, [100, 40, 1000, 30, 70],
                    [DISPOSE_NONE, DISPOSE_BACKGROUND, DISPOSE_PREVIOUS, DISPOSE_NONE, DISPOSE_BACKGROUND],
                    BLEND_SOURCE, False, 1, out),
        pillow_case("rgba_default_image_apart", (10, 9), "RGBA", 4, [50, 60, 70, 80],
                    [DISPOSE_PREVIOUS, DISPOSE_BACKGROUND, DISPOSE_NONE, DISPOSE_NONE], BLEND_SOURCE, True, 2, out),
        pillow_case("rgb_three_frames", (13, 7), "RGB", 3, [20, 40, 60], DISPOSE_NONE, BLEND_SOURCE, False, 3, out),
        pillow_case("palette_frames", (11, 8), "P", 3, [100, 100, 200], DISPOSE_NONE, BLEND_SOURCE, False, 4, out),
        hand_case("rgba16_every_operation", 12, 10, 16, COLOUR_TYPE_RGBA, every_operation, True, 3, 5, out),
        hand_case("rgba8_every_operation_fallback", 12, 10, 8, COLOUR_TYPE_RGBA, every_operation, False, 0, 6, out),
        hand_case("gray16_colour_key", 9, 7, 16, COLOUR_TYPE_GRAY,
                  [(0, 0, 9, 7, 1, 30, DISPOSE_NONE, BLEND_SOURCE), (3, 2, 4, 4, 1, 30, DISPOSE_NONE, BLEND_OVER),
                   (1, 1, 5, 3, 2, 30, DISPOSE_PREVIOUS, BLEND_SOURCE)], True, 0, 7, out, transparent=4660),
        extreme_blend_case("rgba16_blend_extremes", 16, out),
        extreme_blend_case("rgba8_blend_extremes", 8, out),
    ]
    (out / "cases.json").write_text(json.dumps({"cases": cases}, indent=2) + "\n", encoding="utf-8")
    return len(cases)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--out", type=Path, default=HERE)
    arguments = parser.parse_args()
    print(f"wrote {build(arguments.out)} cases to {arguments.out}")


if __name__ == "__main__":
    main()
