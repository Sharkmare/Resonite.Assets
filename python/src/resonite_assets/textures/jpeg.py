from __future__ import annotations

import enum
import math
import struct
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError, divide_up, to_int16
from .pixel_image import PixelImage, PixelLayout, UnsupportedImageError

MARKER_PREFIX = 0xFF
SOI, EOI, SOS, DQT, DNL, DRI, DHT, DAC = 0xD8, 0xD9, 0xDA, 0xDB, 0xDC, 0xDD, 0xC4, 0xCC
RST0, RST7 = 0xD0, 0xD7
APP0, APP1, APP2, APP14 = 0xE0, 0xE1, 0xE2, 0xEE
BLOCK_SIZE = 64
MAX_SAMPLING_FACTOR = 4
MAX_BLOCKS_IN_MCU = 10
EXIF_ORIENTATION_TAG = 0x0112
FAST_BITS = 9
MAX_DC_SIZE = 11
MASK_64 = (1 << 64) - 1
SCALE_BITS = 16
ONE_HALF = 1 << (SCALE_BITS - 1)

UNSUPPORTED = (
    "arithmetic coding (SOF9 to SOF15, DAC)",
    "12-bit and 16-bit sample precision",
    "lossless JPEG (SOF3, SOF7, SOF11, SOF15)",
    "hierarchical JPEG (SOF5 to SOF7, SOF13 to SOF15, DHP, EXP)",
    "four-component CMYK and YCCK",
    "two-component images",
    "a frame height given later by a DNL marker",
    "sampling factors that do not divide the largest one",
)

# Entry k is the natural (row-major) position of the k-th coefficient in a scan.
ZIGZAG = (
    0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
    35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55,
    62, 63,
)

F32 = np.float32
SQUARE_ROOT_OF_TWO = F32(1.414213562)
ODD_ROTATION = F32(1.847759065)
ODD_ROTATION_LOW = F32(1.082392200)
ODD_ROTATION_HIGH = F32(-2.613125930)
SAMPLE_BIAS = F32(128.5)
AAN_SCALE = np.array([1.0 if frequency == 0 else math.cos(frequency * math.pi / 16) * math.sqrt(2) for frequency in range(8)], dtype=np.float32)


def _fixed(value: float) -> int:
    return int(value * (1 << SCALE_BITS) + 0.5)


def _colour_table(factor: float, rounding: int) -> np.ndarray:
    return np.array([(_fixed(factor) * (value - 128) + rounding) >> SCALE_BITS for value in range(256)], dtype=np.int32)


RED_FROM_CR = _colour_table(1.40200, ONE_HALF)
BLUE_FROM_CB = _colour_table(1.77200, ONE_HALF)
GREEN_FROM_CR = np.array([-_fixed(0.71414) * (value - 128) for value in range(256)], dtype=np.int32)
GREEN_FROM_CB = np.array([-_fixed(0.34414) * (value - 128) + ONE_HALF for value in range(256)], dtype=np.int32)


class JpegColourTransform(enum.Enum):
    NONE = "none"
    YCBCR = "ycbcr"
    RGB = "rgb"


@dataclass
class JpegInfo:
    """What the file said besides its samples, the EXIF orientation and ICC profile kept but never applied."""

    progressive: bool
    components: int
    sampling: str
    colour_transform: JpegColourTransform
    restart_interval: int = 0
    scans: int = 0
    orientation: int | None = None
    icc_profile: bytes | None = None
    skipped_markers: list[str] = field(default_factory=list)


@dataclass
class JpegImage:
    pixels: PixelImage
    info: JpegInfo


def is_jpeg(data: bytes) -> bool:
    return len(data) >= 3 and data[0] == MARKER_PREFIX and data[1] == SOI and data[2] == MARKER_PREFIX


def read_file(path: str | Path) -> JpegImage:
    return read(Path(path).read_bytes())


def read(file: bytes) -> JpegImage:
    """Corrupt or truncated data raises AssetFormatError, unsupported features UnsupportedImageError."""
    decoder = _Decoder(bytes(file))
    decoder.read_markers()
    return decoder.finish()


def _exif_orientation(segment: bytes) -> int | None:
    """Tag 0x0112 of IFD0 in an APP1 Exif segment, either byte order, or None if absent or malformed."""
    if not segment.startswith(b"Exif\x00\x00"):
        return None
    tiff = segment[6:]
    if len(tiff) < 8:
        return None
    little = tiff[0:2] == b"II"
    if not little and tiff[0:2] != b"MM":
        return None
    order = "<" if little else ">"
    ifd = struct.unpack_from(order + "I", tiff, 4)[0]
    if ifd < 8 or ifd + 2 > len(tiff):
        return None
    entries = struct.unpack_from(order + "H", tiff, ifd)[0]
    for entry in range(entries):
        offset = ifd + 2 + entry * 12
        if offset + 12 > len(tiff):
            return None
        if struct.unpack_from(order + "H", tiff, offset)[0] != EXIF_ORIENTATION_TAG:
            continue
        value = struct.unpack_from(order + "H", tiff, offset + 8)[0]
        return value if 1 <= value <= 8 else None
    return None


class _HuffmanTable:
    """A DHT table (T.81 Annex C) where codes up to FAST_BITS long take one lookup, longer ones by length."""

    def __init__(self, counts: bytes, symbols: bytes) -> None:
        self.symbols = bytes(symbols)
        self.fast = [0] * (1 << FAST_BITS)
        self.max_code = [0] * 17
        self.value_offset = [0] * 17
        code = index = 0
        for length in range(1, 17):
            count = counts[length - 1]
            self.value_offset[length] = index - code
            if count == 0:
                self.max_code[length] = -1
            else:
                if code + count > 1 << length:
                    raise AssetFormatError("A Huffman table assigns more codes than its lengths allow.")
                for _ in range(count):
                    if length <= FAST_BITS:
                        shift = FAST_BITS - length
                        for fill in range(1 << shift):
                            self.fast[(code << shift) | fill] = length << 8 | self.symbols[index]
                    code += 1
                    index += 1
                self.max_code[length] = code - 1
            code <<= 1


@dataclass
class _Component:
    id: int
    horizontal: int
    vertical: int
    quant_table: int
    blocks_wide: int = 0
    blocks_high: int = 0
    blocks_per_line: int = 0
    blocks_per_column: int = 0
    sample_width: int = 0
    sample_height: int = 0
    coefficients: list[int] = field(default_factory=list)
    latched_quant: tuple[int, ...] | None = None
    dc_predictor: int = 0
    dc_table: int = 0
    ac_table: int = 0


class _Decoder:
    def __init__(self, file: bytes) -> None:
        self._file = file
        self._quant_tables: list[tuple[int, ...] | None] = [None] * 4
        self._dc_tables: list[_HuffmanTable | None] = [None] * 4
        self._ac_tables: list[_HuffmanTable | None] = [None] * 4
        self._skipped: list[str] = []
        self._icc_chunks: dict[int, bytes] = {}
        self._components: list[_Component] = []
        self._width = self._height = self._max_horizontal = self._max_vertical = self._mcus_wide = self._mcus_high = 0
        self._frame_seen = self._progressive = self._adobe_seen = self._jfif_seen = False
        self._adobe_transform = -1
        self._restart_interval = 0
        self._scans = 0
        self._orientation: int | None = None
        self._position = 0
        self._bits = 0
        self._bit_count = 0
        self._padded_bytes = 0
        self._at_marker = False
        self._end_of_band_run = 0
        self._scan_start = 0
        self._block = (0, 0)

    def read_markers(self) -> None:
        file = self._file
        if not is_jpeg(file):
            raise AssetFormatError("Not a JPEG file: it does not start with an SOI marker.")
        self._position = 2
        while True:
            marker = self._next_marker()
            if marker == 0 or marker == EOI:
                break
            if marker in (0xC0, 0xC1):
                self._read_frame(self._segment(), False)
            elif marker == 0xC2:
                self._read_frame(self._segment(), True)
            elif marker == 0xC3:
                raise UnsupportedImageError("The file is lossless JPEG (SOF3), which this reader does not decode.")
            elif marker in (0xC5, 0xC6, 0xC7, 0xDE, 0xDF):
                raise UnsupportedImageError(f"The file is hierarchical JPEG (marker {marker:02X}), which this reader does not decode.")
            elif 0xC9 <= marker <= 0xCB or 0xCD <= marker <= 0xCF or marker == DAC:
                raise UnsupportedImageError(f"The file uses arithmetic coding (marker {marker:02X}), which this reader does not decode.")
            elif marker == DHT:
                self._read_huffman_tables(self._segment())
            elif marker == DQT:
                self._read_quant_tables(self._segment())
            elif marker == DRI:
                restart = self._segment()
                if len(restart) != 2:
                    raise AssetFormatError(f"DRI holds {len(restart)} bytes, not 2.")
                self._restart_interval = struct.unpack(">H", restart)[0]
            elif marker == SOS:
                self._read_scan(self._segment())
            elif marker == DNL:
                raise UnsupportedImageError("The file sets its height with a DNL marker, which this reader does not support.")
            elif RST0 <= marker <= RST7:
                self._skipped.append(f"{marker:02X}")
            else:
                self._read_other_segment(marker, self._segment())
        if not self._frame_seen:
            raise AssetFormatError("The file has no frame header (SOF).")
        if self._scans == 0:
            raise AssetFormatError("The file has no scan.")

    def _read_other_segment(self, marker: int, segment: bytes) -> None:
        if marker == APP0 and segment.startswith(b"JFIF\x00"):
            self._jfif_seen = True
        elif marker == APP1 and segment.startswith(b"Exif\x00\x00"):
            if self._orientation is None:
                self._orientation = _exif_orientation(segment)
        elif marker == APP2 and segment.startswith(b"ICC_PROFILE\x00") and len(segment) >= 14:
            self._icc_chunks.setdefault(segment[12], segment[14:])
        elif marker == APP14 and segment.startswith(b"Adobe") and len(segment) >= 12:
            self._adobe_seen = True
            self._adobe_transform = segment[11]
        else:
            self._skipped.append(f"{marker:02X}")

    def _next_marker(self) -> int:
        """The next marker's code past any fill bytes, or 0 at the end of the file."""
        file = self._file
        while self._position < len(file) and file[self._position] != MARKER_PREFIX:
            self._position += 1
        while self._position < len(file) and file[self._position] == MARKER_PREFIX:
            self._position += 1
        if self._position >= len(file):
            return 0
        marker = file[self._position]
        self._position += 1
        return marker

    def _segment(self) -> bytes:
        file = self._file
        if self._position + 2 > len(file):
            raise AssetFormatError(f"The file ends at byte {len(file)} inside a marker segment.")
        length = struct.unpack_from(">H", file, self._position)[0]
        if length < 2 or self._position + length > len(file):
            raise AssetFormatError(f"A marker segment at byte {self._position} claims {length} bytes, past the end of the file.")
        segment = file[self._position + 2:self._position + length]
        self._position += length
        return segment

    def _read_frame(self, segment: bytes, progressive: bool) -> None:
        if self._frame_seen:
            raise AssetFormatError("The file has a second frame header.")
        if len(segment) < 6:
            raise AssetFormatError(f"The frame header holds {len(segment)} bytes.")
        precision = segment[0]
        if precision != 8:
            raise UnsupportedImageError(f"The file stores {precision}-bit samples; this reader decodes 8-bit JPEG only.")
        self._height, self._width = struct.unpack_from(">HH", segment, 1)
        count = segment[5]
        if self._height == 0:
            raise UnsupportedImageError("The frame height is 0, to be given by a DNL marker, which this reader does not support.")
        if self._width == 0:
            raise AssetFormatError("The frame width is 0.")
        if count == 4:
            raise UnsupportedImageError("The file has four components (CMYK or YCCK), which this reader does not decode.")
        if count not in (1, 3):
            raise UnsupportedImageError(f"The file has {count} components; this reader decodes gray (1) and colour (3).")
        if len(segment) != 6 + count * 3:
            raise AssetFormatError(f"The frame header holds {len(segment)} bytes for {count} components.")
        components: list[_Component] = []
        for index in range(count):
            offset = 6 + index * 3
            horizontal, vertical, table = segment[offset + 1] >> 4, segment[offset + 1] & 15, segment[offset + 2]
            if not 1 <= horizontal <= MAX_SAMPLING_FACTOR or not 1 <= vertical <= MAX_SAMPLING_FACTOR:
                raise AssetFormatError(f"Component {segment[offset]} has sampling factors {horizontal}x{vertical}; each is 1 to 4.")
            if table > 3:
                raise AssetFormatError(f"Component {segment[offset]} uses quantisation table {table}; there are 4.")
            if any(earlier.id == segment[offset] for earlier in components):
                raise AssetFormatError(f"Two components have the id {segment[offset]}.")
            components.append(_Component(segment[offset], horizontal, vertical, table))
        self._components = components
        self._max_horizontal = max(component.horizontal for component in components)
        self._max_vertical = max(component.vertical for component in components)
        self._mcus_wide = divide_up(self._width, 8 * self._max_horizontal)
        self._mcus_high = divide_up(self._height, 8 * self._max_vertical)
        for component in components:
            if self._max_horizontal % component.horizontal != 0 or self._max_vertical % component.vertical != 0:
                raise UnsupportedImageError(
                    f"Component {component.id} has sampling factors {component.horizontal}x{component.vertical}, "
                    f"which do not divide the largest ({self._max_horizontal}x{self._max_vertical}).")
            component.sample_width = divide_up(self._width * component.horizontal, self._max_horizontal)
            component.sample_height = divide_up(self._height * component.vertical, self._max_vertical)
            component.blocks_wide = divide_up(component.sample_width, 8)
            component.blocks_high = divide_up(component.sample_height, 8)
            component.blocks_per_line = self._mcus_wide * component.horizontal
            component.blocks_per_column = self._mcus_high * component.vertical
            coefficients = component.blocks_per_line * component.blocks_per_column * BLOCK_SIZE
            if coefficients > 0x7FFF_FFC7:
                raise AssetFormatError(f"A {self._width}x{self._height} image does not fit in one array.")
            component.coefficients = [0] * coefficients
        self._progressive = progressive
        self._frame_seen = True

    def _read_quant_tables(self, segment: bytes) -> None:
        offset = 0
        while offset < len(segment):
            precision, index = segment[offset] >> 4, segment[offset] & 15
            if index > 3:
                raise AssetFormatError(f"DQT defines table {index}; there are 4.")
            if precision > 1:
                raise AssetFormatError(f"DQT gives precision {precision}; it is 0 or 1.")
            size = BLOCK_SIZE if precision == 0 else BLOCK_SIZE * 2
            if offset + 1 + size > len(segment):
                raise AssetFormatError("DQT ends inside a table.")
            table = [0] * BLOCK_SIZE
            for position in range(BLOCK_SIZE):
                if precision == 0:
                    value = segment[offset + 1 + position]
                else:
                    value = struct.unpack_from(">H", segment, offset + 1 + position * 2)[0]
                if value == 0:
                    raise AssetFormatError(f"Quantisation table {index} has a zero entry.")
                table[ZIGZAG[position]] = value
            self._quant_tables[index] = tuple(table)
            offset += 1 + size

    def _read_huffman_tables(self, segment: bytes) -> None:
        offset = 0
        while offset < len(segment):
            if offset + 17 > len(segment):
                raise AssetFormatError("DHT ends inside a table header.")
            table_class, index = segment[offset] >> 4, segment[offset] & 15
            if table_class > 1 or index > 3:
                raise AssetFormatError(f"DHT defines class {table_class} table {index}.")
            counts = segment[offset + 1:offset + 17]
            total = sum(counts)
            if total > 256 or offset + 17 + total > len(segment):
                raise AssetFormatError(f"DHT table {table_class}/{index} claims {total} symbols.")
            table = _HuffmanTable(counts, segment[offset + 17:offset + 17 + total])
            (self._dc_tables if table_class == 0 else self._ac_tables)[index] = table
            offset += 17 + total

    def finish(self) -> JpegImage:
        transform = JpegColourTransform.NONE if len(self._components) == 1 else self._choose_transform()
        pixels = self._reconstruct(transform)
        icc = b"".join(self._icc_chunks[key] for key in sorted(self._icc_chunks)) if self._icc_chunks else None
        info = JpegInfo(
            progressive=self._progressive, components=len(self._components),
            sampling=",".join(f"{component.horizontal}x{component.vertical}" for component in self._components),
            colour_transform=transform, restart_interval=self._restart_interval, scans=self._scans,
            orientation=self._orientation, icc_profile=icc, skipped_markers=self._skipped)
        return JpegImage(pixels, info)

    def _choose_transform(self) -> JpegColourTransform:
        """libjpeg's order: the Adobe flag, then JFIF means YCbCr, then ids R, G, B mean RGB, else YCbCr."""
        if self._adobe_seen:
            return JpegColourTransform.RGB if self._adobe_transform == 0 else JpegColourTransform.YCBCR
        if self._jfif_seen:
            return JpegColourTransform.YCBCR
        named_rgb = [component.id for component in self._components[:3]] == [ord("R"), ord("G"), ord("B")]
        return JpegColourTransform.RGB if named_rgb else JpegColourTransform.YCBCR

    def _reset_bits(self) -> None:
        self._bits = 0
        self._bit_count = 0
        self._padded_bytes = 0
        self._at_marker = False

    def _fill(self) -> None:
        """At a marker or the file's end, zero bytes are fed and counted so a read past the data is caught."""
        file = self._file
        bits = self._bits & ((1 << self._bit_count) - 1)
        bit_count = self._bit_count
        position = self._position
        while bit_count <= 56:
            value = 0
            if not self._at_marker and position < len(file):
                value = file[position]
                if value == MARKER_PREFIX and position + 1 < len(file) and file[position + 1] == 0:
                    position += 2
                elif value == MARKER_PREFIX:
                    self._at_marker = True
                    value = 0
                    self._padded_bytes += 1
                else:
                    position += 1
            else:
                self._at_marker = True
                self._padded_bytes += 1
            bits = bits << 8 | value
            bit_count += 8
        self._position = position
        self._bits = bits
        self._bit_count = bit_count

    def _check_not_past_data(self) -> None:
        if self._padded_bytes * 8 > self._bit_count:
            raise AssetFormatError(f"The entropy-coded data ends before the scan does (at byte {self._position}).")

    def _read_bits(self, count: int) -> int:
        if count == 0:
            return 0
        if self._bit_count < count:
            self._fill()
        self._bit_count -= count
        return (self._bits >> self._bit_count) & ((1 << count) - 1)

    def _decode(self, table: _HuffmanTable) -> int:
        if self._bit_count < 16:
            self._fill()
        entry = table.fast[(self._bits >> (self._bit_count - FAST_BITS)) & ((1 << FAST_BITS) - 1)]
        if entry:
            self._bit_count -= entry >> 8
            return entry & 0xFF
        peek = (self._bits >> (self._bit_count - 16)) & 0xFFFF
        for length in range(FAST_BITS + 1, 17):
            code = peek >> (16 - length)
            if code <= table.max_code[length]:
                self._bit_count -= length
                return table.symbols[code + table.value_offset[length]]
        raise AssetFormatError(f"The entropy-coded data holds a code its Huffman table does not have (near byte {self._position}).")

    def _read_signed(self, count: int) -> int:
        """RECEIVE then EXTEND (T.81 F.2.2.1): count bits read as a signed magnitude."""
        if count == 0:
            return 0
        value = self._read_bits(count)
        return value - (1 << count) + 1 if value < 1 << (count - 1) else value

    def _read_scan(self, segment: bytes) -> None:
        if not self._frame_seen:
            raise AssetFormatError("A scan comes before the frame header.")
        if len(segment) < 1:
            raise AssetFormatError("SOS is empty.")
        count = segment[0]
        if count < 1 or count > 4 or len(segment) != 4 + count * 2:
            raise AssetFormatError(f"SOS holds {len(segment)} bytes for {count} components.")
        scan_components: list[_Component] = []
        for index in range(count):
            identifier, tables = segment[1 + index * 2], segment[2 + index * 2]
            component = next((candidate for candidate in self._components if candidate.id == identifier), None)
            if component is None:
                raise AssetFormatError(f"A scan names component {identifier}, which the frame does not have.")
            if any(earlier is component for earlier in scan_components):
                raise AssetFormatError(f"A scan names component {identifier} twice.")
            component.dc_table = tables >> 4
            component.ac_table = tables & 15
            if component.dc_table > 3 or component.ac_table > 3:
                raise AssetFormatError(f"A scan gives component {identifier} Huffman table {tables:02X}.")
            scan_components.append(component)
        start, end = segment[1 + count * 2], segment[2 + count * 2]
        high, low = segment[3 + count * 2] >> 4, segment[3 + count * 2] & 15
        if self._progressive:
            dc_scan = start == 0
            if ((dc_scan and end != 0) or (not dc_scan and (end < start or end > 63)) or (not dc_scan and count != 1)
                    or low > 13 or (high != 0 and high != low + 1)):
                raise AssetFormatError(f"A progressive scan has spectral selection {start} to {end} and successive approximation {high}/{low}.")
        elif start != 0 or end != 63 or high != 0 or low != 0:
            raise AssetFormatError(f"A sequential scan has spectral selection {start} to {end} and successive approximation {high}/{low}.")
        blocks_in_mcu = 1 if count == 1 else sum(component.horizontal * component.vertical for component in scan_components)
        if blocks_in_mcu > MAX_BLOCKS_IN_MCU:
            raise AssetFormatError(f"An MCU holds {blocks_in_mcu} blocks; the limit is 10.")

        for component in scan_components:
            quant = self._quant_tables[component.quant_table]
            if quant is None:
                raise AssetFormatError(f"Component {component.id} uses quantisation table {component.quant_table}, which is not defined.")
            if component.latched_quant is None:
                component.latched_quant = quant
            needs_dc = not self._progressive or (start == 0 and high == 0)
            needs_ac = not self._progressive or start > 0
            if needs_dc and self._dc_tables[component.dc_table] is None:
                raise AssetFormatError(f"Component {component.id} uses DC Huffman table {component.dc_table}, which is not defined.")
            if needs_ac and self._ac_tables[component.ac_table] is None:
                raise AssetFormatError(f"Component {component.id} uses AC Huffman table {component.ac_table}, which is not defined.")
            component.dc_predictor = 0

        self._decode_scan(scan_components, start, end, high, low)
        self._scans += 1

    def _decode_scan(self, scan_components: list[_Component], start: int, end: int, high: int, low: int) -> None:
        self._scan_start = self._position
        self._reset_bits()
        self._end_of_band_run = 0
        single = len(scan_components) == 1
        first = scan_components[0]
        mcus_wide = first.blocks_wide if single else self._mcus_wide
        mcus_high = first.blocks_high if single else self._mcus_high
        restarts_seen = 0
        for mcu in range(mcus_wide * mcus_high):
            if self._restart_interval > 0 and mcu > 0 and mcu % self._restart_interval == 0:
                self._expect_restart(restarts_seen)
                restarts_seen += 1
                for component in scan_components:
                    component.dc_predictor = 0
                self._end_of_band_run = 0
            mcu_x, mcu_y = mcu % mcus_wide, mcu // mcus_wide
            if single:
                self._decode_block(first, mcu_y * first.blocks_per_line + mcu_x, start, end, high, low)
                continue
            for component in scan_components:
                for row in range(component.vertical):
                    for column in range(component.horizontal):
                        block_x = mcu_x * component.horizontal + column
                        block_y = mcu_y * component.vertical + row
                        self._decode_block(component, block_y * component.blocks_per_line + block_x, start, end, high, low)
        self._check_not_past_data()
        if not self._at_marker:
            self._skip_to_marker()

    def _expect_restart(self, restarts_seen: int) -> None:
        self._check_not_past_data()
        if not self._at_marker:
            self._skip_to_marker()
        at = self._position
        expected = RST0 + restarts_seen % 8
        found = self._next_marker()
        if found != expected:
            what = "the end of the file" if found == 0 else f"marker {found:02X}"
            raise AssetFormatError(f"Expected restart marker {expected:02X} at byte {at}, found {what}.")
        self._reset_bits()

    def _skip_to_marker(self) -> None:
        """After a scan or interval's last MCU, leaves the position on the next marker's first 0xFF."""
        file = self._file
        while self._position < len(file):
            if file[self._position] == MARKER_PREFIX and self._position + 1 < len(file) and file[self._position + 1] != 0:
                return
            self._position += 1

    def _decode_block(self, component: _Component, block_index: int, start: int, end: int, high: int, low: int) -> None:
        base = block_index * BLOCK_SIZE
        self._block = (component.id, block_index)
        if not self._progressive:
            self._decode_sequential(component, base)
        elif start == 0:
            if high == 0:
                self._decode_dc_first(component, base, low)
            elif self._read_bits(1) != 0:
                component.coefficients[base] = to_int16(component.coefficients[base] | (1 << low))
        elif high == 0:
            self._decode_ac_first(component, base, start, end, low)
        else:
            self._decode_ac_refine(component, base, start, end, low)

    def _decode_sequential(self, component: _Component, base: int) -> None:
        dc_table = self._dc_tables[component.dc_table]
        ac_table = self._ac_tables[component.ac_table]
        coefficients = component.coefficients
        size = self._decode(dc_table)
        if size > MAX_DC_SIZE:
            raise AssetFormatError(f"A DC difference of {size} bits is too large for 8-bit samples.")
        component.dc_predictor += self._read_signed(size)
        coefficients[base] = self._coefficient(component.dc_predictor)
        index = 1
        while index < BLOCK_SIZE:
            symbol = self._decode(ac_table)
            run, magnitude = symbol >> 4, symbol & 15
            if magnitude == 0:
                if run != 15:
                    break
                index += 16
                continue
            index += run
            if index >= BLOCK_SIZE:
                raise AssetFormatError("An AC coefficient runs past the end of its block.")
            coefficients[base + ZIGZAG[index]] = to_int16(self._read_signed(magnitude))
            index += 1

    def _decode_dc_first(self, component: _Component, base: int, low: int) -> None:
        size = self._decode(self._dc_tables[component.dc_table])
        if size > MAX_DC_SIZE:
            raise AssetFormatError(f"A DC difference of {size} bits is too large for 8-bit samples.")
        component.dc_predictor += self._read_signed(size)
        component.coefficients[base] = self._coefficient(component.dc_predictor * (1 << low))

    def _decode_ac_first(self, component: _Component, base: int, start: int, end: int, low: int) -> None:
        if self._end_of_band_run > 0:
            self._end_of_band_run -= 1
            return
        table = self._ac_tables[component.ac_table]
        index = start
        while index <= end:
            symbol = self._decode(table)
            run, magnitude = symbol >> 4, symbol & 15
            if magnitude == 0:
                if run < 15:
                    self._end_of_band_run = (1 << run) - 1 + self._read_bits(run)
                    break
                index += 16
                continue
            index += run
            if index > end:
                raise AssetFormatError("An AC coefficient runs past the end of its spectral band.")
            component.coefficients[base + ZIGZAG[index]] = self._coefficient(self._read_signed(magnitude) * (1 << low))
            index += 1

    def _decode_ac_refine(self, component: _Component, base: int, start: int, end: int, low: int) -> None:
        """T.81 G.1.2.3: one more bit per coefficient already non-zero, and new ones of magnitude 1 << low."""
        coefficients = component.coefficients
        table = self._ac_tables[component.ac_table]
        plus, minus = 1 << low, -(1 << low)
        index = start
        if self._end_of_band_run == 0:
            while index <= end:
                symbol = self._decode(table)
                run, magnitude = symbol >> 4, symbol & 15
                new_value = 0
                if magnitude != 0:
                    if magnitude != 1:
                        raise AssetFormatError("A refinement scan gives a new coefficient a magnitude other than 1.")
                    new_value = plus if self._read_bits(1) != 0 else minus
                elif run != 15:
                    self._end_of_band_run = (1 << run) + self._read_bits(run)
                    break
                while index <= end:
                    position = base + ZIGZAG[index]
                    if coefficients[position] != 0:
                        self._refine(coefficients, position, plus, minus)
                    else:
                        if run == 0:
                            break
                        run -= 1
                    index += 1
                if new_value != 0:
                    if index > end:
                        raise AssetFormatError("A refinement scan places a coefficient past the end of its spectral band.")
                    coefficients[base + ZIGZAG[index]] = new_value
                index += 1
        if self._end_of_band_run > 0:
            while index <= end:
                position = base + ZIGZAG[index]
                if coefficients[position] != 0:
                    self._refine(coefficients, position, plus, minus)
                index += 1
            self._end_of_band_run -= 1

    def _refine(self, coefficients: list[int], position: int, plus: int, minus: int) -> None:
        if self._read_bits(1) == 0 or (coefficients[position] & plus) != 0:
            return
        value = coefficients[position]
        coefficients[position] = self._coefficient(value + plus if value >= 0 else value + minus)

    def _coefficient(self, value: int) -> int:
        if -0x8000 <= value <= 0x7FFF:
            return value
        component_id, block_index = self._block
        raise AssetFormatError(f"The scan at byte {self._scan_start} gives component {component_id} block {block_index} "
                               f"the coefficient {value}, which does not fit 16 bits.")

    def _reconstruct(self, transform: JpegColourTransform) -> PixelImage:
        planes = [self._inverse_transform(component) for component in self._components]
        if len(self._components) == 1:
            return PixelImage(self._width, self._height, PixelLayout.GRAY, 8, planes[0][:self._height, :self._width].tobytes())
        first, second, third = (self._upsample(component, plane) for component, plane in zip(self._components, planes))
        if transform == JpegColourTransform.RGB:
            rgb = np.stack([first, second, third], axis=-1)
        else:
            rgb = np.stack(ycbcr_to_rgb_arrays(first, second, third), axis=-1)
        return PixelImage(self._width, self._height, PixelLayout.RGB, 8, rgb.astype(np.uint8).tobytes())

    def _inverse_transform(self, component: _Component) -> np.ndarray:
        blocks = np.array(component.coefficients, dtype=np.int32).reshape(component.blocks_per_column, component.blocks_per_line, 8, 8)
        blocks = blocks[:component.blocks_high, :component.blocks_wide]
        quant = np.array(component.latched_quant or (0,) * BLOCK_SIZE, dtype=np.uint16)
        pixels = inverse_dct_blocks(blocks.reshape(-1, 8, 8), scaled_quant(quant)).reshape(component.blocks_high, component.blocks_wide, 8, 8)
        return pixels.transpose(0, 2, 1, 3).reshape(component.blocks_high * 8, component.blocks_wide * 8)

    def _upsample(self, component: _Component, plane: np.ndarray) -> np.ndarray:
        """libjpeg's fancy upsampling for 2x1, 1x2 and 2x2, with other ratios and the edges repeating samples."""
        width, height = self._width, self._height
        ratio_x, ratio_y = self._max_horizontal // component.horizontal, self._max_vertical // component.vertical
        last_column, last_row = component.sample_width - 1, component.sample_height - 1
        wide = plane.astype(np.int32)
        rows = np.arange(height)
        columns = np.arange(width)
        source_rows = rows // ratio_y
        if ratio_x == 1 and ratio_y == 1:
            return wide[:height, :width]
        if ratio_x == 2 and ratio_y == 1:
            column = columns >> 1
            here = wide[source_rows][:, column] * 3
            left = wide[source_rows][:, np.maximum(column - 1, 0)]
            right = wide[source_rows][:, np.minimum(column + 1, last_column)]
            return np.where(columns & 1, (here + right + 2) >> 2, (here + left + 1) >> 2)
        upper = (rows & 1) == 0
        neighbour_rows = np.where(upper, np.maximum(source_rows - 1, 0), np.minimum(source_rows + 1, last_row))
        if ratio_x == 1 and ratio_y == 2:
            bias = np.where(upper, 1, 2)[:, None]
            return (wide[source_rows][:, :width] * 3 + wide[neighbour_rows][:, :width] + bias) >> 2
        if ratio_x == 2 and ratio_y == 2:
            column = columns >> 1
            here = wide[source_rows][:, column] * 3 + wide[neighbour_rows][:, column]
            left_column, right_column = np.maximum(column - 1, 0), np.minimum(column + 1, last_column)
            left = wide[source_rows][:, left_column] * 3 + wide[neighbour_rows][:, left_column]
            right = wide[source_rows][:, right_column] * 3 + wide[neighbour_rows][:, right_column]
            return np.where(columns & 1, (here * 3 + right + 7) >> 4, (here * 3 + left + 8) >> 4)
        return wide[source_rows][:, columns // ratio_x]


def ycbcr_to_rgb_arrays(luma: np.ndarray, blue: np.ndarray, red: np.ndarray) -> list[np.ndarray]:
    """One colour conversion of the decoder, on arrays of 0 to 255 values in libjpeg's fixed point."""
    luma, blue, red = luma.astype(np.int32), blue.astype(np.int32), red.astype(np.int32)
    channels = [
        luma + RED_FROM_CR[red],
        luma + ((GREEN_FROM_CB[blue] + GREEN_FROM_CR[red]) >> SCALE_BITS),
        luma + BLUE_FROM_CB[blue],
    ]
    return [np.clip(channel, 0, 255).astype(np.uint8) for channel in channels]


def ycbcr_to_rgb(luma: int, blue: int, red: int) -> tuple[int, int, int]:
    channels = ycbcr_to_rgb_arrays(np.array([luma]), np.array([blue]), np.array([red]))
    return int(channels[0][0]), int(channels[1][0]), int(channels[2][0])


def scaled_quant(quant: np.ndarray) -> np.ndarray:
    """The quantisation table with the AAN scale and the 1/8 folded in, as float32 shaped 8 by 8."""
    table = quant.astype(np.float32).reshape(8, 8)
    return table * AAN_SCALE[:, None] * AAN_SCALE[None, :] / F32(8)


def butterfly(in0, in1, in2, in3, in4, in5, in6, in7):
    """One 8-point inverse DCT on inputs already scaled by the AAN factors, over whole arrays at once."""
    even10, even11 = in0 + in4, in0 - in4
    even13 = in2 + in6
    even12 = (in2 - in6) * SQUARE_ROOT_OF_TWO - even13
    even0, even3 = even10 + even13, even10 - even13
    even1, even2 = even11 + even12, even11 - even12

    z13, z10, z11, z12 = in5 + in3, in5 - in3, in1 + in7, in1 - in7
    odd7 = z11 + z13
    odd11 = (z11 - z13) * SQUARE_ROOT_OF_TWO
    z5 = (z10 + z12) * ODD_ROTATION
    odd10 = ODD_ROTATION_LOW * z12 - z5
    odd12 = ODD_ROTATION_HIGH * z10 + z5
    odd6 = odd12 - odd7
    odd5 = odd11 - odd6
    odd4 = odd10 + odd5
    return [even0 + odd7, even1 + odd6, even2 + odd5, even3 - odd4, even3 + odd4, even2 - odd5, even1 - odd6, even0 - odd7]


def inverse_dct_blocks(coefficients: np.ndarray, scaled: np.ndarray) -> np.ndarray:
    """libjpeg's jidctflt over every block at once, blocks shaped (n, 8, 8)."""
    dequantised = coefficients.astype(np.float32) * scaled
    columns = butterfly(*(dequantised[:, row, :] for row in range(8)))
    workspace = np.stack(columns, axis=1)
    rows = butterfly(*(workspace[:, :, column] for column in range(8)))
    values = np.stack(rows, axis=2) + SAMPLE_BIAS
    return np.clip(values, 0, 255).astype(np.uint8)


def transform_block(coefficients: list[int], quant: list[int]) -> bytes:
    """One block through dequantisation and the inverse DCT, as 64 bytes in row-major order."""
    block = np.array(coefficients, dtype=np.int32).reshape(1, 8, 8)
    return inverse_dct_blocks(block, scaled_quant(np.array(quant, dtype=np.uint16))).tobytes()
