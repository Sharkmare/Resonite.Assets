from __future__ import annotations

from dataclasses import dataclass

from ..binary import AssetFormatError, divide_up


MASK_32 = 0xFFFF_FFFF

LOSSLESS_SIGNATURE = 0x2F
LOSSLESS_HEADER_BYTES = 5
MAX_PREFIX_BITS = 15
FAST_TABLE_BITS = 8
LITERAL_CODES = 256
LENGTH_CODES = 24
DISTANCE_CODES = 40
MAX_CACHE_BITS = 11
CODE_LENGTH_CODES = 19
MAX_DISTANCE_CODE = 120
CACHE_MULTIPLIER = 0x1E35A7BD
OPAQUE_BLACK = 0xFF000000
CODE_LENGTH_ORDER = (17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15)
TRANSFORM_PREDICTOR, TRANSFORM_CROSS_COLOUR, TRANSFORM_SUBTRACT_GREEN, TRANSFORM_COLOUR_INDEXING = 0, 1, 2, 3
TRANSFORM_NAMES = ("Predictor", "CrossColor", "SubtractGreen", "ColourIndexing")

DISTANCE_MAP = (
    0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2, -1, 2, 2, 1, -2, 1, 2, 2, -2, 2, 0, 3, 3, 0, 1, 3, -1, 3, 3, 1, -3, 1, 2, 3, -2, 3,
    3, 2, -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1, 3, 3, -3, 3, 2, 4, -2, 4, 4, 2, -4, 2, 0, 5, 3, 4, -3, 4, 4, 3, -4, 3, 5, 0,
    1, 5, -1, 5, 5, 1, -5, 1, 2, 5, -2, 5, 5, 2, -5, 2, 4, 4, -4, 4, 3, 5, -3, 5, 5, 3, -5, 3, 0, 6, 6, 0, 1, 6, -1, 6, 6, 1, -6, 1,
    2, 6, -2, 6, 6, 2, -6, 2, 4, 5, -4, 5, 5, 4, -5, 4, 3, 6, -3, 6, 6, 3, -6, 3, 0, 7, 7, 0, 1, 7, -1, 7, 5, 5, -5, 5, 7, 1, -7, 1,
    4, 6, -4, 6, 6, 4, -6, 4, 2, 7, -2, 7, 7, 2, -7, 2, 3, 7, -3, 7, 7, 3, -7, 3, 5, 6, -5, 6, 6, 5, -6, 5, 8, 0, 4, 7, -4, 7, 7, 4,
    -7, 4, 8, 1, 8, 2, 6, 6, -6, 6, 8, 3, 5, 7, -5, 7, 7, 5, -7, 5, 8, 4, 6, 7, -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7, 8, 6, 8, 7,
)


class _LosslessBits:
    def __init__(self, data: bytes, start: int, end: int) -> None:
        self._data = data
        self._end = end
        self._total_bits = (end - start) * 8
        self._buffer = 0
        self._buffered_bits = 0
        self._position = start
        self._consumed_bits = 0

    @property
    def overran(self) -> bool:
        return self._consumed_bits > self._total_bits

    def peek(self, count: int) -> int:
        while self._buffered_bits < count:
            if self._position < self._end:
                self._buffer |= self._data[self._position] << self._buffered_bits
            self._position += 1
            self._buffered_bits += 8
        return self._buffer & ((1 << count) - 1)

    def skip(self, count: int) -> None:
        self._buffer >>= count
        self._buffered_bits -= count
        self._consumed_bits += count

    def read(self, count: int) -> int:
        if count == 0:
            return 0
        value = self.peek(count)
        self.skip(count)
        if self.overran:
            raise AssetFormatError("The lossless WebP data ends early.")
        return value


def _reverse_bits(value: int, count: int) -> int:
    reversed_value = 0
    for bit in range(count):
        reversed_value |= (value >> bit & 1) << (count - 1 - bit)
    return reversed_value


class _PrefixCode:
    def __init__(self) -> None:
        self.single_symbol = -1
        self.counts = [0] * (MAX_PREFIX_BITS + 1)
        self.symbols: list[int] = []
        self.fast = [0] * (1 << FAST_TABLE_BITS)

    @staticmethod
    def from_lengths(lengths: list[int]) -> _PrefixCode:
        code = _PrefixCode()
        used = last = 0
        for symbol, length in enumerate(lengths):
            if length == 0:
                continue
            code.counts[length] += 1
            used += 1
            last = symbol
        if used == 0:
            raise AssetFormatError("A lossless WebP prefix code has no symbols.")
        if used == 1:
            code.single_symbol = last
            return code
        kraft = sum(code.counts[length] << (MAX_PREFIX_BITS - length) for length in range(1, MAX_PREFIX_BITS + 1))
        if kraft != 1 << MAX_PREFIX_BITS:
            raise AssetFormatError("A lossless WebP prefix code is not complete.")
        offsets = [0] * (MAX_PREFIX_BITS + 2)
        for length in range(1, MAX_PREFIX_BITS + 1):
            offsets[length + 1] = offsets[length] + code.counts[length]
        code.symbols = [0] * used
        following = list(offsets)
        for symbol, length in enumerate(lengths):
            if length != 0:
                code.symbols[following[length]] = symbol
                following[length] += 1
        canonical = index = 0
        for length in range(1, FAST_TABLE_BITS + 1):
            for slot in range(code.counts[length]):
                reversed_code = _reverse_bits(canonical + slot, length)
                for fill in range(reversed_code, 1 << FAST_TABLE_BITS, 1 << length):
                    code.fast[fill] = code.symbols[index + slot] << 4 | length
            index += code.counts[length]
            canonical = (canonical + code.counts[length]) << 1
        return code

    def decode(self, bits: _LosslessBits) -> int:
        if self.single_symbol >= 0:
            return self.single_symbol
        peeked = bits.peek(MAX_PREFIX_BITS)
        entry = self.fast[peeked & ((1 << FAST_TABLE_BITS) - 1)]
        if entry != 0:
            bits.skip(entry & 15)
            return entry >> 4
        code = first = index = 0
        for length in range(1, MAX_PREFIX_BITS + 1):
            code |= (peeked >> (length - 1)) & 1
            count = self.counts[length]
            if code - count < first:
                bits.skip(length)
                return self.symbols[index + code - first]
            index += count
            first = (first + count) << 1
            code <<= 1
        raise AssetFormatError("A lossless WebP prefix code matched no symbol.")


@dataclass
class _PrefixGroup:
    green: _PrefixCode
    red: _PrefixCode
    blue: _PrefixCode
    alpha: _PrefixCode
    distance: _PrefixCode


@dataclass
class _Transform:
    kind: int
    bits: int
    width: int
    height: int
    data: list[int]


def _decode_lossless(file: bytes, start: int, length: int) -> tuple[list[int], int, int, bool]:
    """Decodes a VP8L bitstream to ARGB, from its 5 byte header on."""
    if length < LOSSLESS_HEADER_BYTES or file[start] != LOSSLESS_SIGNATURE:
        raise AssetFormatError("The VP8L chunk does not start with its 0x2F signature.")
    bits = _LosslessBits(file, start + 1, start + length)
    width, height = bits.read(14) + 1, bits.read(14) + 1
    alpha_hint = bits.read(1) != 0
    version = bits.read(3)
    if version != 0:
        raise AssetFormatError(f"The VP8L version is {version}, not 0.")
    return _decode_lossless_image(bits, width, height), width, height, alpha_hint


def _decode_lossless_image(bits: _LosslessBits, width: int, height: int) -> list[int]:
    """Decodes a headerless image stream, as an ALPH chunk holds, with transforms and prefix groups."""
    transforms: list[_Transform] = []
    seen: set[int] = set()
    coded_width = width
    while bits.read(1) != 0:
        kind = bits.read(2)
        if kind in seen:
            raise AssetFormatError(f"The lossless WebP uses the {TRANSFORM_NAMES[kind]} transform twice.")
        seen.add(kind)
        if kind in (TRANSFORM_PREDICTOR, TRANSFORM_CROSS_COLOUR):
            tile_bits = bits.read(3) + 2
            tiles_wide, tiles_high = divide_up(coded_width, 1 << tile_bits), divide_up(height, 1 << tile_bits)
            transforms.append(_Transform(kind, tile_bits, coded_width, height, _decode_entropy_coded(bits, tiles_wide, tiles_high, False)))
        elif kind == TRANSFORM_SUBTRACT_GREEN:
            transforms.append(_Transform(kind, 0, coded_width, height, []))
        else:
            table_size = bits.read(8) + 1
            table = _decode_entropy_coded(bits, table_size, 1, False)
            for index in range(1, len(table)):
                table[index] = _add_pixels(table[index], table[index - 1])
            pack_bits = 3 if table_size <= 2 else 2 if table_size <= 4 else 1 if table_size <= 16 else 0
            transforms.append(_Transform(kind, pack_bits, coded_width, height, table))
            coded_width = divide_up(coded_width, 1 << pack_bits)
    pixels = _decode_entropy_coded(bits, coded_width, height, True)
    for transform in reversed(transforms):
        pixels = _apply_inverse(transform, pixels)
    return pixels


def _decode_entropy_coded(bits: _LosslessBits, width: int, height: int, top_level: bool) -> list[int]:
    cache_bits = 0
    if bits.read(1) != 0:
        cache_bits = bits.read(4)
        if cache_bits < 1 or cache_bits > MAX_CACHE_BITS:
            raise AssetFormatError(f"The lossless WebP colour cache has {cache_bits} bits, not 1 to {MAX_CACHE_BITS}.")
    prefix_bits = 0
    group_count = 1
    entropy_image = None
    if top_level and bits.read(1) != 0:
        prefix_bits = bits.read(3) + 2
        entropy_image = _decode_entropy_coded(bits, divide_up(width, 1 << prefix_bits), divide_up(height, 1 << prefix_bits), False)
        for entry in entropy_image:
            group_count = max(group_count, ((entry >> 8) & 0xFFFF) + 1)
    cache_size = 0 if cache_bits == 0 else 1 << cache_bits
    groups = []
    for _ in range(group_count):
        green = _read_prefix_code(bits, LITERAL_CODES + LENGTH_CODES + cache_size)
        red = _read_prefix_code(bits, LITERAL_CODES)
        blue = _read_prefix_code(bits, LITERAL_CODES)
        alpha = _read_prefix_code(bits, LITERAL_CODES)
        distance = _read_prefix_code(bits, DISTANCE_CODES)
        groups.append(_PrefixGroup(green, red, blue, alpha, distance))
    return _decode_pixels(bits, width, height, groups, entropy_image, prefix_bits, cache_bits)


def _read_prefix_code(bits: _LosslessBits, alphabet_size: int) -> _PrefixCode:
    lengths = [0] * alphabet_size
    if bits.read(1) != 0:
        symbol_count = bits.read(1) + 1
        first_is_eight_bits = bits.read(1) != 0
        first = bits.read(8 if first_is_eight_bits else 1)
        if first >= alphabet_size:
            raise AssetFormatError("A simple lossless WebP prefix code names a symbol past its alphabet.")
        lengths[first] = 1
        if symbol_count == 2:
            second = bits.read(8)
            if second >= alphabet_size:
                raise AssetFormatError("A simple lossless WebP prefix code names a symbol past its alphabet.")
            lengths[second] = 1
        return _PrefixCode.from_lengths(lengths)
    length_code_lengths = [0] * CODE_LENGTH_CODES
    length_code_count = bits.read(4) + 4
    if length_code_count > CODE_LENGTH_CODES:
        raise AssetFormatError("A lossless WebP prefix code gives too many code length codes.")
    for index in range(length_code_count):
        length_code_lengths[CODE_LENGTH_ORDER[index]] = bits.read(3)
    length_code = _PrefixCode.from_lengths(length_code_lengths)
    max_tokens = alphabet_size
    if bits.read(1) != 0:
        length_bits = 2 + 2 * bits.read(3)
        max_tokens = 2 + bits.read(length_bits)
        if max_tokens > alphabet_size:
            raise AssetFormatError("A lossless WebP prefix code reads more symbols than its alphabet holds.")
    symbol = 0
    previous = 8
    while symbol < alphabet_size and max_tokens > 0:
        max_tokens -= 1
        token = length_code.decode(bits)
        if token < 16:
            lengths[symbol] = token
            symbol += 1
            if token != 0:
                previous = token
            continue
        value = 0
        if token == 16:
            repeat = 3 + bits.read(2)
            value = previous
        elif token == 17:
            repeat = 3 + bits.read(3)
        else:
            repeat = 11 + bits.read(7)
        if symbol + repeat > alphabet_size:
            raise AssetFormatError("A lossless WebP prefix code repeats past its alphabet.")
        for _ in range(repeat):
            lengths[symbol] = value
            symbol += 1
    return _PrefixCode.from_lengths(lengths)


def _decode_pixels(
        bits: _LosslessBits, width: int, height: int, groups: list[_PrefixGroup], entropy_image: list[int] | None,
        prefix_bits: int, cache_bits: int) -> list[int]:
    total = width * height
    pixels = [0] * total
    cache = None if cache_bits == 0 else [0] * (1 << cache_bits)
    cache_shift = 32 - cache_bits
    tiles_wide = 0 if entropy_image is None else divide_up(width, 1 << prefix_bits)
    tile_mask = (1 << prefix_bits) - 1
    position = x = y = 0
    group = groups[0]
    while position < total:
        if entropy_image is not None and (x & tile_mask) == 0:
            group = groups[(entropy_image[(y >> prefix_bits) * tiles_wide + (x >> prefix_bits)] >> 8) & 0xFFFF]
        symbol = group.green.decode(bits)
        if symbol < LITERAL_CODES:
            red = group.red.decode(bits)
            blue = group.blue.decode(bits)
            alpha = group.alpha.decode(bits)
            argb = alpha << 24 | red << 16 | symbol << 8 | blue
            pixels[position] = argb
            position += 1
            if cache is not None:
                cache[(argb * CACHE_MULTIPLIER & MASK_32) >> cache_shift] = argb
            x += 1
            if x == width:
                x = 0
                y += 1
        elif symbol < LITERAL_CODES + LENGTH_CODES:
            length = _read_prefix_value(bits, symbol - LITERAL_CODES)
            distance_symbol = group.distance.decode(bits)
            distance_code = _read_prefix_value(bits, distance_symbol)
            distance = _distance_from_code(distance_code, width)
            if distance > position or position + length > total:
                raise AssetFormatError(
                    f"A lossless WebP back reference of {length} pixels at distance {distance} leaves the image at pixel {position}.")
            for _ in range(length):
                argb = pixels[position - distance]
                pixels[position] = argb
                position += 1
                if cache is not None:
                    cache[(argb * CACHE_MULTIPLIER & MASK_32) >> cache_shift] = argb
            x += length
            while x >= width:
                x -= width
                y += 1
            if position < total and entropy_image is not None:
                group = groups[(entropy_image[(y >> prefix_bits) * tiles_wide + (x >> prefix_bits)] >> 8) & 0xFFFF]
        else:
            cache_index = symbol - LITERAL_CODES - LENGTH_CODES
            if cache is None or cache_index >= len(cache):
                raise AssetFormatError(f"A lossless WebP colour cache index {cache_index} has no cache behind it.")
            argb = cache[cache_index]
            pixels[position] = argb
            position += 1
            cache[(argb * CACHE_MULTIPLIER & MASK_32) >> cache_shift] = argb
            x += 1
            if x == width:
                x = 0
                y += 1
    if bits.overran:
        raise AssetFormatError("The lossless WebP data ends early.")
    return pixels


def _read_prefix_value(bits: _LosslessBits, prefix: int) -> int:
    if prefix < 4:
        return prefix + 1
    extra_bits = (prefix - 2) >> 1
    offset = (2 + (prefix & 1)) << extra_bits
    return offset + bits.read(extra_bits) + 1


def _distance_from_code(code: int, width: int) -> int:
    if code > MAX_DISTANCE_CODE:
        return code - MAX_DISTANCE_CODE
    distance = DISTANCE_MAP[(code - 1) * 2] + DISTANCE_MAP[(code - 1) * 2 + 1] * width
    return max(distance, 1)


def _add_pixels(left: int, right: int) -> int:
    alpha_green = (left & 0xFF00FF00) + (right & 0xFF00FF00)
    red_blue = (left & 0x00FF00FF) + (right & 0x00FF00FF)
    return alpha_green & 0xFF00FF00 | red_blue & 0x00FF00FF


def _apply_inverse(transform: _Transform, pixels: list[int]) -> list[int]:
    if transform.kind == TRANSFORM_SUBTRACT_GREEN:
        for index, pixel in enumerate(pixels):
            green = (pixel >> 8) & 0xFF
            pixels[index] = (pixel & 0xFF00FF00 | (((pixel >> 16 & 0xFF) + green) << 16) & 0xFF0000 | ((pixel & 0xFF) + green) & 0xFF)
        return pixels
    if transform.kind == TRANSFORM_CROSS_COLOUR:
        _inverse_cross_colour(transform, pixels)
        return pixels
    if transform.kind == TRANSFORM_PREDICTOR:
        _inverse_predictor(transform, pixels)
        return pixels
    return _inverse_colour_indexing(transform, pixels)


def _signed_byte(value: int) -> int:
    return value - 256 if value >= 128 else value


def _inverse_cross_colour(transform: _Transform, pixels: list[int]) -> None:
    tiles_wide = divide_up(transform.width, 1 << transform.bits)
    for y in range(transform.height):
        for x in range(transform.width):
            element = transform.data[(y >> transform.bits) * tiles_wide + (x >> transform.bits)]
            green_to_red = _signed_byte(element & 0xFF)
            green_to_blue = _signed_byte((element >> 8) & 0xFF)
            red_to_blue = _signed_byte((element >> 16) & 0xFF)
            pixel = pixels[y * transform.width + x]
            green = _signed_byte((pixel >> 8) & 0xFF)
            red = ((pixel >> 16 & 0xFF) + (green_to_red * green >> 5)) & 0xFF
            blue = ((pixel & 0xFF) + (green_to_blue * green >> 5) + (red_to_blue * _signed_byte(red) >> 5)) & 0xFF
            pixels[y * transform.width + x] = pixel & 0xFF00FF00 | red << 16 | blue


def _inverse_colour_indexing(transform: _Transform, packed: list[int]) -> list[int]:
    width, height, pack_bits = transform.width, transform.height, transform.bits
    output = [0] * (width * height)
    packed_width = divide_up(width, 1 << pack_bits)
    bits_per_pixel = 8 >> pack_bits
    mask = (1 << bits_per_pixel) - 1
    table_size = len(transform.data)
    for y in range(height):
        for x in range(width):
            green = (packed[y * packed_width + (x >> pack_bits)] >> 8) & 0xFF
            index = (green >> (bits_per_pixel * (x & ((1 << pack_bits) - 1)))) & mask
            output[y * width + x] = transform.data[index] if index < table_size else 0
    return output


def _inverse_predictor(transform: _Transform, pixels: list[int]) -> None:
    width, height, bits = transform.width, transform.height, transform.bits
    tiles_wide = divide_up(width, 1 << bits)
    pixels[0] = _add_pixels(pixels[0], OPAQUE_BLACK)
    for x in range(1, width):
        pixels[x] = _add_pixels(pixels[x], pixels[x - 1])
    for y in range(1, height):
        row = y * width
        pixels[row] = _add_pixels(pixels[row], pixels[row - width])
        for x in range(1, width):
            mode = (transform.data[(y >> bits) * tiles_wide + (x >> bits)] >> 8) & 0xF
            left, top = pixels[row + x - 1], pixels[row + x - width]
            top_right, top_left = pixels[row + x - width + 1], pixels[row + x - width - 1]
            pixels[row + x] = _add_pixels(pixels[row + x], _predict(mode, left, top, top_right, top_left))


def _predict(mode: int, left: int, top: int, top_right: int, top_left: int) -> int:
    if mode == 1:
        return left
    if mode == 2:
        return top
    if mode == 3:
        return top_right
    if mode == 4:
        return top_left
    if mode == 5:
        return _average(_average(left, top_right), top)
    if mode == 6:
        return _average(left, top_left)
    if mode == 7:
        return _average(left, top)
    if mode == 8:
        return _average(top_left, top)
    if mode == 9:
        return _average(top, top_right)
    if mode == 10:
        return _average(_average(left, top_left), _average(top, top_right))
    if mode == 11:
        return _select(left, top, top_left)
    if mode == 12:
        return _clamp_add_subtract_full(left, top, top_left)
    if mode == 13:
        return _clamp_add_subtract_half(_average(left, top), top_left)
    return OPAQUE_BLACK


def _average(first: int, second: int) -> int:
    return ((first & 0xFEFEFEFE) >> 1) + ((second & 0xFEFEFEFE) >> 1) + (first & second & 0x01010101)


def _select(left: int, top: int, top_left: int) -> int:
    left_distance = top_distance = 0
    for shift in (0, 8, 16, 24):
        left_value, top_value, top_left_value = (left >> shift) & 0xFF, (top >> shift) & 0xFF, (top_left >> shift) & 0xFF
        left_distance += abs(top_value - top_left_value)
        top_distance += abs(left_value - top_left_value)
    return left if left_distance < top_distance else top


def _clamp_add_subtract_full(first: int, second: int, third: int) -> int:
    result = 0
    for shift in (0, 8, 16, 24):
        value = ((first >> shift) & 0xFF) + ((second >> shift) & 0xFF) - ((third >> shift) & 0xFF)
        result |= min(max(value, 0), 255) << shift
    return result


def _clamp_add_subtract_half(first_pixel: int, second_pixel: int) -> int:
    result = 0
    for shift in (0, 8, 16, 24):
        first, second = (first_pixel >> shift) & 0xFF, (second_pixel >> shift) & 0xFF
        difference = first - second
        half = -((-difference) // 2) if difference < 0 else difference // 2
        result |= min(max(first + half, 0), 255) << shift
    return result
