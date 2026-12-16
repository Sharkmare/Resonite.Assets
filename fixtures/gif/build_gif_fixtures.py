"""Writes the GIF decoder fixtures.

Most files are written chunk by chunk here with an LZW encoder of this script's own, so they reach every rule of the format
(interlace, local tables, each dispose value, transparency, loop extension, odd code sizes). Their expected frames are the
composite of the source indices, never a decode. One file is written by Pillow's encoder and its expected frames come from
Pillow's decoder.

For each case: NAME.gif and NAME.expected, every composited frame as RGBA 8-bit, one after another. cases.json lists them.

    python fixtures/gif/build_gif_fixtures.py [--out DIR]
"""

import argparse
import json
import random
import struct
from pathlib import Path

from PIL import Image

HERE = Path(__file__).resolve().parent
MAX_CODE_BITS = 12
MAX_CODES = 1 << MAX_CODE_BITS
SUB_BLOCK_BYTES = 255
INTERLACE_PASSES = [(0, 8), (4, 8), (2, 4), (1, 2)]
DISPOSE_NONE, DISPOSE_KEEP, DISPOSE_BACKGROUND, DISPOSE_PREVIOUS = 0, 1, 2, 3


def lzw_encode(indices, minimum_code_size):
    clear_code, end_code = 1 << minimum_code_size, (1 << minimum_code_size) + 1
    bits, bit_count, output = 0, 0, bytearray()

    def emit(code, size):
        nonlocal bits, bit_count
        bits |= code << bit_count
        bit_count += size
        while bit_count >= 8:
            output.append(bits & 0xFF)
            bits >>= 8
            bit_count -= 8

    table, next_code, size = {}, end_code + 1, minimum_code_size + 1
    emit(clear_code, size)
    prefix = indices[0]
    for value in indices[1:]:
        key = (prefix, value)
        if key in table:
            prefix = table[key]
            continue
        emit(prefix, size)
        if next_code < MAX_CODES:
            table[key] = next_code
            next_code += 1
            if next_code - 1 == 1 << size and size < MAX_CODE_BITS:
                size += 1
        else:
            emit(clear_code, size)
            table, next_code, size = {}, end_code + 1, minimum_code_size + 1
        prefix = value
    emit(prefix, size)
    emit(end_code, size)
    if bit_count:
        output.append(bits & 0xFF)
    return bytes(output)


def sub_blocks(data):
    out = bytearray()
    for start in range(0, len(data), SUB_BLOCK_BYTES):
        chunk = data[start:start + SUB_BLOCK_BYTES]
        out += bytes([len(chunk)]) + chunk
    return bytes(out) + b"\x00"


def table_bits(colours):
    bits = 1
    while (1 << bits) < colours:
        bits += 1
    return bits


def colour_table(colours, bits):
    padded = list(colours) + [(0, 0, 0)] * ((1 << bits) - len(colours))
    return b"".join(bytes(entry) for entry in padded)


def stored_row_order(height):
    return [row for start, step in INTERLACE_PASSES for row in range(start, height, step)]


def frame_bytes(frame, minimum_code_size):
    """One image block with its optional graphic control extension."""
    out = bytearray()
    if frame.get("control", True):
        transparent = frame.get("transparent")
        packed = frame.get("dispose", 0) << 2 | (1 if transparent is not None else 0) | (2 if frame.get("user_input") else 0)
        out += b"\x21\xF9\x04" + bytes([packed]) + struct.pack("<H", frame.get("delay", 0)) + bytes([transparent or 0]) + b"\x00"
    indices = frame["indices"]
    if frame.get("interlaced"):
        order = stored_row_order(frame["height"])
        indices = [value for row in order for value in indices[row * frame["width"]:(row + 1) * frame["width"]]]
    local = frame.get("palette")
    local_bits = table_bits(len(local)) if local else 0
    packed = (0x80 | local_bits - 1 if local else 0) | (0x40 if frame.get("interlaced") else 0)
    out += b"\x2C" + struct.pack("<HHHH", frame["x"], frame["y"], frame["width"], frame["height"]) + bytes([packed])
    if local:
        out += colour_table(local, local_bits)
    out += bytes([minimum_code_size]) + sub_blocks(lzw_encode(indices, minimum_code_size))
    return bytes(out)


def write_gif(version, width, height, global_palette, background, frames, loop=None, extras=b"", trailer=True):
    out = bytearray(b"GIF" + version.encode() + struct.pack("<HH", width, height))
    bits = table_bits(len(global_palette)) if global_palette else 0
    out += bytes([(0x80 | bits - 1) if global_palette else 0, background, 0])
    if global_palette:
        out += colour_table(global_palette, bits)
    if loop is not None:
        out += b"\x21\xFF\x0BNETSCAPE2.0\x03\x01" + struct.pack("<H", loop) + b"\x00"
    out += extras
    for frame in frames:
        palette_size = len(frame.get("palette") or global_palette)
        out += frame_bytes(frame, max(2, table_bits(palette_size)))
    if trailer:
        out += b"\x3B"
    return bytes(out)


def composite(width, height, global_palette, frames):
    canvas = [(0, 0, 0, 0)] * (width * height)
    expected = bytearray()
    for frame in frames:
        palette = frame.get("palette") or global_palette
        region = [(frame["y"] + row) * width + frame["x"] + column for row in range(frame["height"]) for column in range(frame["width"])]
        saved = [canvas[position] for position in region]
        for position, value in zip(region, frame["indices"]):
            if value != frame.get("transparent"):
                canvas[position] = (*palette[value], 255)
        expected += b"".join(bytes(pixel) for pixel in canvas)
        dispose = frame.get("dispose", 0)
        if dispose == DISPOSE_BACKGROUND:
            for position in region:
                canvas[position] = (0, 0, 0, 0)
        elif dispose == DISPOSE_PREVIOUS:
            for position, pixel in zip(region, saved):
                canvas[position] = pixel
    return bytes(expected)


def random_palette(generator, count):
    return [tuple(generator.randrange(256) for _ in range(3)) for _ in range(count)]


def random_frame(generator, x, y, width, height, colours, **options):
    return {"x": x, "y": y, "width": width, "height": height, "indices": [generator.randrange(colours) for _ in range(width * height)], **options}


def hand_case(name, out, seed, width, height, palette_size, frames_of, version="89a", loop=None, extras=b"", background=0):
    generator = random.Random(seed)
    palette = random_palette(generator, palette_size) if palette_size else None
    frames = frames_of(generator, palette_size)
    data = write_gif(version, width, height, palette, background, frames, loop, extras)
    (out / f"{name}.gif").write_bytes(data)
    (out / f"{name}.expected").write_bytes(composite(width, height, palette, frames))
    plays = 1 if loop is None else 0 if loop == 0 else loop + 1
    return {"file": f"{name}.gif", "expected": f"{name}.expected", "width": width, "height": height, "frames": len(frames),
            "delays": [frame.get("delay", 0) for frame in frames], "plays": plays, "version": version, "source": "composite of the source indices"}


def pillow_case(name, out, seed):
    generator = random.Random(seed)
    size = (23, 17)
    frames = [Image.frombytes("RGB", size, bytes(generator.randrange(256) for _ in range(size[0] * size[1] * 3))).quantize(32) for _ in range(4)]
    durations = [20, 50, 70, 100]
    path = out / f"{name}.gif"
    frames[0].save(path, save_all=True, append_images=frames[1:], duration=durations, loop=0, optimize=False)
    decoded = Image.open(path)
    expected = bytearray()
    for index in range(decoded.n_frames):
        decoded.seek(index)
        expected += decoded.convert("RGBA").tobytes()
    (out / f"{name}.expected").write_bytes(bytes(expected))
    delays = []
    data = path.read_bytes()
    position = data.find(b"\x21\xF9\x04")
    while position >= 0:
        delays.append(struct.unpack("<H", data[position + 4:position + 6])[0])
        position = data.find(b"\x21\xF9\x04", position + 1)
    return {"file": path.name, "expected": f"{name}.expected", "width": size[0], "height": size[1], "frames": decoded.n_frames,
            "delays": delays, "plays": 0, "version": "89a", "source": "Pillow"}


def build(out):
    out.mkdir(parents=True, exist_ok=True)
    cases = [
        hand_case("single_global_palette", out, 1, 13, 9, 16, lambda g, n: [random_frame(g, 0, 0, 13, 9, n)]),
        hand_case("noise_fills_the_code_table", out, 2, 90, 70, 256, lambda g, n: [random_frame(g, 0, 0, 90, 70, n)]),
        hand_case("runs_use_the_repeat_code", out, 3, 64, 64, 4, lambda g, n: [{"x": 0, "y": 0, "width": 64, "height": 64, "indices": [(i // 70) % 4 for i in range(4096)]}]),
        hand_case("interlaced_thirteen_rows", out, 4, 7, 13, 8, lambda g, n: [random_frame(g, 0, 0, 7, 13, n, interlaced=True)]),
        hand_case("interlaced_three_rows", out, 5, 5, 3, 4, lambda g, n: [random_frame(g, 0, 0, 5, 3, n, interlaced=True)]),
        hand_case("two_colours", out, 6, 11, 11, 2, lambda g, n: [random_frame(g, 0, 0, 11, 11, n)]),
        hand_case("all_dispose_and_transparency", out, 7, 20, 14, 8, lambda g, n: [
            random_frame(g, 0, 0, 20, 14, n, delay=1, dispose=DISPOSE_NONE),
            random_frame(g, 3, 2, 9, 7, n, delay=0, dispose=DISPOSE_PREVIOUS, transparent=3),
            random_frame(g, 6, 5, 10, 6, n, delay=7, dispose=DISPOSE_BACKGROUND, transparent=0),
            random_frame(g, 1, 1, 12, 9, n, delay=65535, dispose=DISPOSE_KEEP, transparent=7),
            random_frame(g, 0, 0, 20, 14, n, delay=100, dispose=5, transparent=1),
        ], loop=3),
        hand_case("local_palettes", out, 8, 12, 10, 4, lambda g, n: [
            random_frame(g, 0, 0, 12, 10, 4, delay=5),
            {**random_frame(g, 2, 2, 6, 5, 16, delay=5, dispose=DISPOSE_BACKGROUND), "palette": random_palette(g, 16)},
            {**random_frame(g, 0, 0, 12, 10, 32, delay=5, transparent=31), "palette": random_palette(g, 32)},
        ], loop=0),
        hand_case("no_global_table", out, 9, 6, 6, 0, lambda g, n: [
            {**random_frame(g, 0, 0, 6, 6, 4, delay=3), "palette": random_palette(g, 4)}]),
        hand_case("gif87a_no_control_block", out, 10, 9, 9, 8, lambda g, n: [
            random_frame(g, 0, 0, 9, 9, n, control=False), random_frame(g, 2, 2, 4, 4, n, control=False)], version="87a"),
        hand_case("extensions_are_skipped", out, 11, 8, 8, 4, lambda g, n: [random_frame(g, 0, 0, 8, 8, n, delay=9)],
                  loop=1, extras=b"\x21\xFE\x05hello\x00" + b"\x21\x01\x0C" + bytes(12) + b"\x03abc\x00" + b"\x21\x99\x02hi\x00" + b"\x21\xFF\x0BXMP DataXMP\x02ab\x00"),
        hand_case("one_by_one", out, 12, 1, 1, 2, lambda g, n: [random_frame(g, 0, 0, 1, 1, n, delay=2)]),
        pillow_case("pillow_four_frames", out, 13),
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
