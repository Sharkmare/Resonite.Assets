"""Writes VP8 key frames from random syntax elements, so every rule of the format can be reached.

libwebp's encoder always writes one token partition, the strong loop filter and a few intra modes. This writer picks
every syntax element at random instead: segments, the simple loop filter, sharpness and filter deltas, 1 to 8 token
partitions, all intra modes, skipped macroblocks, probability updates and coefficients up to the largest token category.
The stream is valid, so a decoder must agree on its pixels; the pixels are whatever the syntax makes of them.

The probability tables are read from the generated C# file beside the library, so there is one copy of them.
"""

import random
import re
from pathlib import Path

TABLES_FILE = Path(__file__).resolve().parents[2] / "dotnet" / "src" / "Resonite.Assets" / "Textures" / "WebPFormat.Lossy.Tables.cs"
MACROBLOCK = 16
INTRA_DC, INTRA_V, INTRA_H, INTRA_TM, INTRA_B = 0, 1, 2, 3, 4
IMPLIED_SUBBLOCK_MODE = {INTRA_DC: 0, INTRA_V: 2, INTRA_H: 3, INTRA_TM: 1}
BLOCK_Y_AFTER_Y2, BLOCK_Y2, BLOCK_CHROMA, BLOCK_Y_WITH_DC = 0, 1, 2, 3


def load_tables():
    text = TABLES_FILE.read_text(encoding="utf-8")
    tables = {}
    for name, body in re.findall(r"static readonly \w+\[\] (\w+) =\s*\[(.*?)\];", text, re.S):
        tables[name] = [int(number) for number in re.findall(r"-?\d+", body)]
    return tables


TABLES = load_tables()


class BoolEncoder:
    def __init__(self):
        self.output = bytearray()
        self.range = 255
        self.bottom = 0
        self.bit_count = 24

    def _carry(self):
        index = len(self.output) - 1
        while index >= 0 and self.output[index] == 255:
            self.output[index] = 0
            index -= 1
        self.output[index] += 1

    def write(self, probability, bit):
        split = 1 + (((self.range - 1) * probability) >> 8)
        if bit:
            self.bottom += split
            self.range -= split
        else:
            self.range = split
        while self.range < 128:
            self.range <<= 1
            if self.bottom & (1 << 31):
                self._carry()
            self.bottom = (self.bottom << 1) & 0xFFFFFFFF
            self.bit_count -= 1
            if self.bit_count == 0:
                self.output.append(self.bottom >> 24)
                self.bottom &= (1 << 24) - 1
                self.bit_count = 8

    def literal(self, value, bits):
        for shift in range(bits - 1, -1, -1):
            self.write(128, (value >> shift) & 1)

    def flag(self, value):
        self.write(128, 1 if value else 0)

    def signed(self, value, bits):
        self.literal(abs(value), bits)
        self.flag(value < 0)

    def optional_signed(self, value, bits):
        self.flag(value != 0)
        if value != 0:
            self.signed(value, bits)

    def tree(self, tree, probabilities, offset, token, start=0):
        path = find_path(tree, token, start)
        for node, bit in path:
            self.write(probabilities[offset + (node >> 1)], bit)

    def finish(self):
        count, value = self.bit_count, self.bottom
        if value & (1 << (32 - count)):
            self._carry()
        value = (value << (count & 7)) & 0xFFFFFFFF
        for _ in range(count >> 3):
            value = (value << 8) & 0xFFFFFFFF
        for _ in range(4):
            self.output.append(value >> 24)
            value = (value << 8) & 0xFFFFFFFF
        return bytes(self.output)


def find_path(tree, token, node):
    for bit in (0, 1):
        target = tree[node + bit]
        if target <= 0:
            if -target == token:
                return [(node, bit)]
        else:
            rest = find_path(tree, token, target)
            if rest:
                return [(node, bit)] + rest
    return None


EXTRA_ROWS = [TABLES["ExtraBitProbabilities"][row * 12:(row + 1) * 12] for row in range(6)]
EXTRA_BASE = TABLES["ExtraBitBase"]


def token_for(magnitude):
    if magnitude <= 4:
        return magnitude
    for category in range(5, -1, -1):
        if magnitude >= EXTRA_BASE[category]:
            return 5 + category
    raise ValueError(magnitude)


def coefficient_probability(probabilities, block_type, band, context):
    return ((block_type * 8 + band) * 3 + context) * 11


def write_block(encoder, probabilities, block_type, context, first, coefficients):
    bands = TABLES["CoefficientBands"]
    last = max([position for position in range(first, 16) if coefficients[position] != 0], default=first - 1)
    position, skip_end, current = first, False, context
    while position < 16:
        base = coefficient_probability(probabilities, block_type, bands[position], current)
        if position > last:
            encoder.write(probabilities[base], 0)
            return position
        if not skip_end:
            encoder.write(probabilities[base], 1)
        value = coefficients[position]
        if value == 0:
            encoder.write(probabilities[base + 1], 0)
            current, skip_end = 0, True
            position += 1
            continue
        encoder.write(probabilities[base + 1], 1)
        magnitude = abs(value)
        if magnitude == 1:
            encoder.write(probabilities[base + 2], 0)
            current = 1
        else:
            encoder.write(probabilities[base + 2], 1)
            token = token_for(magnitude)
            encoder.tree(TABLES["TokenTree"], probabilities, base, token, 6)
            if token >= 5:
                row = EXTRA_ROWS[token - 5]
                extra = magnitude - EXTRA_BASE[token - 5]
                bits = [probability for probability in row if probability != 0]
                for index, probability in enumerate(bits):
                    encoder.write(probability, (extra >> (len(bits) - 1 - index)) & 1)
            current = 2
        encoder.write(128, 1 if value < 0 else 0)
        skip_end = False
        position += 1
    return 16


def random_coefficients(rng, first, large, gentle=False):
    coefficients = [0] * 16
    if gentle:
        coefficients[first] = rng.choice([-2, -1, 0, 1, 2])
        return coefficients
    for position in range(first, 16):
        if rng.random() < max(0.05, 0.5 - position * 0.04):
            magnitude = rng.choice([1, 1, 1, 2, 3, 4, 5, 6, 8, 12, 20])
            if large and rng.random() < 0.1:
                magnitude = rng.choice([30, 45, 70, 120, 200])
            coefficients[position] = magnitude * rng.choice([-1, 1])
    if rng.random() < 0.3:
        return [0] * 16
    return coefficients


def write_frame(width, height, seed, simple_filter=None, partitions=None, filter_level=None, gentle=False):
    rng = random.Random(seed)
    macroblocks_wide, macroblocks_high = -(-width // MACROBLOCK), -(-height // MACROBLOCK)
    first = BoolEncoder()
    first.flag(0)
    first.flag(0)
    segmentation = rng.random() < 0.7 and not gentle
    update_map = segmentation and rng.random() < 0.8
    first.flag(segmentation)
    segment_probabilities = [255, 255, 255]
    if segmentation:
        first.flag(update_map)
        first.flag(1)
        first.flag(rng.random() < 0.5)
        for _ in range(4):
            first.optional_signed(rng.randint(-20, 20), 7)
        for _ in range(4):
            first.optional_signed(rng.randint(-10, 10), 6)
        if update_map:
            for node in range(3):
                use = rng.random() < 0.7
                first.flag(use)
                if use:
                    segment_probabilities[node] = rng.randint(20, 235)
                    first.literal(segment_probabilities[node], 8)
    first.flag(rng.random() < 0.5 if simple_filter is None else simple_filter)
    first.literal(filter_level if filter_level is not None else 0 if rng.random() < 0.15 else rng.randint(1, 63), 6)
    first.literal(rng.randint(0, 7), 3)
    adjustments = rng.random() < 0.6 and not gentle
    first.flag(adjustments)
    if adjustments:
        first.flag(1)
        for _ in range(8):
            changed = rng.random() < 0.6
            first.flag(changed)
            if changed:
                first.signed(rng.randint(-20, 20), 6)
    partition_log = rng.randint(0, 3) if partitions is None else {1: 0, 2: 1, 4: 2, 8: 3}[partitions]
    first.literal(partition_log, 2)
    high_quantizer = rng.random() < 0.3
    base_quantizer = rng.randint(90, 127) if high_quantizer else rng.randint(0, 40)
    first.literal(base_quantizer, 7)
    for _ in range(5):
        first.optional_signed(rng.randint(-8, 7) if not high_quantizer else rng.choice([0, 7, 7, -8]), 4)
    first.flag(0)
    probabilities = list(TABLES["DefaultCoefficientProbabilities"])
    update = TABLES["CoefficientUpdateProbabilities"]
    for index in range(len(probabilities)):
        changed = rng.random() < 0.02
        first.write(update[index], 1 if changed else 0)
        if changed:
            probabilities[index] = rng.randint(1, 254)
            first.literal(probabilities[index], 8)
    use_skip = rng.random() < 0.7
    first.flag(use_skip)
    skip_probability = rng.randint(30, 220)
    if use_skip:
        first.literal(skip_probability, 8)

    tokens = [BoolEncoder() for _ in range(1 << partition_log)]
    above_modes = [[0] * 4 for _ in range(macroblocks_wide)]
    above_nonzero = [[0] * 9 for _ in range(macroblocks_wide)]
    for row in range(macroblocks_high):
        left_modes, left_nonzero = [0] * 4, [0] * 9
        encoder = tokens[row % len(tokens)]
        for column in range(macroblocks_wide):
            if update_map:
                first.tree([2, 4, 0, -1, -2, -3], segment_probabilities, 0, rng.randint(0, 3))
            skip = use_skip and rng.random() < 0.25
            if use_skip:
                first.write(skip_probability, 1 if skip else 0)
            luma_mode = rng.choice([INTRA_DC, INTRA_V, INTRA_H, INTRA_TM, INTRA_B, INTRA_B])
            first.tree(TABLES["KeyframeLumaModeTree"], TABLES["KeyframeLumaModeProbabilities"], 0, luma_mode)
            modes = [IMPLIED_SUBBLOCK_MODE.get(luma_mode, 0)] * 16
            if luma_mode == INTRA_B:
                for index in range(16):
                    above = above_modes[column][index] if index < 4 else modes[index - 4]
                    left = left_modes[index >> 2] if index % 4 == 0 else modes[index - 1]
                    modes[index] = rng.randint(0, 9)
                    first.tree(TABLES["KeyframeSubblockModeTree"], TABLES["KeyframeSubblockModeProbabilities"], (above * 10 + left) * 9, modes[index])
            for index in range(4):
                above_modes[column][index] = modes[12 + index]
                left_modes[index] = modes[index * 4 + 3]
            first.tree(TABLES["KeyframeChromaModeTree"], TABLES["KeyframeChromaModeProbabilities"], 0, rng.randint(0, 3))
            above, has_y2 = above_nonzero[column], luma_mode != INTRA_B
            if skip:
                for index in range(8):
                    above[index] = left_nonzero[index] = 0
                if has_y2:
                    above[8] = left_nonzero[8] = 0
                continue
            first_position, luma_type = 0, BLOCK_Y_WITH_DC
            if has_y2:
                end = write_block(encoder, probabilities, BLOCK_Y2, above[8] + left_nonzero[8], 0, random_coefficients(rng, 0, False))
                above[8] = left_nonzero[8] = 1 if end > 0 else 0
                first_position, luma_type = 1, BLOCK_Y_AFTER_Y2
            for block_y in range(4):
                for block_x in range(4):
                    end = write_block(encoder, probabilities, luma_type, above[block_x] + left_nonzero[block_y], first_position, random_coefficients(rng, first_position, not high_quantizer, gentle))
                    above[block_x] = left_nonzero[block_y] = 1 if end > first_position else 0
            for plane in range(2):
                start = 4 + plane * 2
                for block_y in range(2):
                    for block_x in range(2):
                        end = write_block(encoder, probabilities, BLOCK_CHROMA, above[start + block_x] + left_nonzero[start + block_y], 0, random_coefficients(rng, 0, False))
                        above[start + block_x] = left_nonzero[start + block_y] = 1 if end > 0 else 0
    first_bytes = first.finish()
    partition_bytes = [encoder.finish() for encoder in tokens]
    sizes = b"".join(len(part).to_bytes(3, "little") for part in partition_bytes[:-1])
    tag = (0 | (0 << 1) | (1 << 4) | (len(first_bytes) << 5)).to_bytes(3, "little")
    header = tag + b"\x9d\x01\x2a" + width.to_bytes(2, "little") + height.to_bytes(2, "little")
    return header + first_bytes + sizes + b"".join(partition_bytes)
