# Writes the inputs and cases.json. The .dds goldens they name come from the .NET command line.
from __future__ import annotations

import json
import struct
import zlib
from pathlib import Path

FOLDER = Path(__file__).resolve().parent
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
# Delay denominators that share no factor, so their sum passes 64 bits at the fourth frame.
PRIMES = (65521, 65519, 65497, 65479)


def png_chunk(name: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + name + data + struct.pack(">I", zlib.crc32(name + data))


def png(width: int, height: int, bit_depth: int, colour_type: int, rows: bytes, *extra: bytes) -> bytes:
    header = struct.pack(">IIBBBBB", width, height, bit_depth, colour_type, 0, 0, 0)
    return PNG_SIGNATURE + png_chunk(b"IHDR", header) + b"".join(extra) + png_chunk(b"IDAT", zlib.compress(rows)) + png_chunk(b"IEND", b"")


def apng_with_delays() -> bytes:
    pixel = zlib.compress(b"\x00\x80")
    chunks = [png_chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 0, 0, 0, 0)), png_chunk(b"acTL", struct.pack(">II", len(PRIMES), 0))]
    sequence = 0
    for index, denominator in enumerate(PRIMES):
        chunks.append(png_chunk(b"fcTL", struct.pack(">IIIIIHHBB", sequence, 1, 1, 0, 0, 1, denominator, 0, 0)))
        sequence += 1
        if index == 0:
            chunks.append(png_chunk(b"IDAT", pixel))
        else:
            chunks.append(png_chunk(b"fdAT", struct.pack(">I", sequence) + pixel))
            sequence += 1
    return PNG_SIGNATURE + b"".join(chunks) + png_chunk(b"IEND", b"")


def gif_screen(width: int, height: int) -> bytes:
    frame = b"," + struct.pack("<HHHHB", 0, 0, 1, 1, 0) + bytes([2, 2, 0x44, 0x01, 0])
    return b"GIF89a" + struct.pack("<HHBBB", width, height, 0x80, 0, 0) + bytes([0, 0, 0, 255, 255, 255]) + frame + b";"


def riff_chunk(name: bytes, data: bytes) -> bytes:
    return name + struct.pack("<I", len(data)) + data + b"\x00" * (len(data) & 1)


def webp_canvas(width: int, height: int) -> bytes:
    extended = struct.pack("<B3x", 0x02) + (width - 1).to_bytes(3, "little") + (height - 1).to_bytes(3, "little")
    body = b"WEBP" + riff_chunk(b"VP8X", extended) + riff_chunk(b"ANIM", bytes(6))
    return b"RIFF" + struct.pack("<I", len(body)) + body


def jpeg_segment(marker: int, data: bytes) -> bytes:
    return bytes([0xFF, marker]) + struct.pack(">H", len(data) + 2) + data


def entropy(bits: str) -> bytes:
    padded = bits + "1" * (-len(bits) % 8)
    return bytes(int(padded[at:at + 8], 2) for at in range(0, len(padded), 8)).replace(b"\xff", b"\xff\x00")


def huffman(table_class: int, symbol: int) -> bytes:
    return jpeg_segment(0xC4, bytes([table_class << 4, 1]) + bytes(15) + bytes([symbol]))


def gray_jpeg(frame_marker: int, blocks: int, tables: bytes, scans: bytes) -> bytes:
    quant = jpeg_segment(0xDB, bytes([0]) + bytes([1] * 64))
    frame = jpeg_segment(frame_marker, struct.pack(">BHHBBBB", 8, 8, 8 * blocks, 1, 1, 0x11, 0))
    return b"\xff\xd8" + quant + frame + tables + scans + b"\xff\xd9"


def scan(start: int, end: int, approximation: int, bits: str) -> bytes:
    return jpeg_segment(0xDA, bytes([1, 1, 0, start, end, approximation])) + entropy(bits)


def jpeg_dc_sum() -> bytes:
    one_block = "0" + "1" * 11 + "0"
    return gray_jpeg(0xC0, 20, huffman(0, 11) + huffman(1, 0), scan(0, 63, 0, one_block * 20))


def jpeg_ac_shift() -> bytes:
    scans = scan(0, 0, 0, "0") + scan(1, 1, 13, "0" + "111")
    return gray_jpeg(0xC2, 1, huffman(0, 0) + huffman(1, 3), scans)


def dds(width: int, height: int, mip_count: int = 1, flags: int = 0x100F, depth: int = 0, caps2: int = 0) -> bytes:
    header = bytearray(128)
    header[:4] = b"DDS "
    for offset, value in ((4, 124), (8, flags), (12, height), (16, width), (24, depth), (28, mip_count), (76, 32), (80, 0x41),
                          (88, 32), (92, 0xFF0000), (96, 0xFF00), (100, 0xFF), (104, 0xFF000000), (108, 0x1000), (112, caps2)):
        struct.pack_into("<I", header, offset, value)
    texels, side_x, side_y = 0, width, height
    for _ in range(min(mip_count, max(width, height).bit_length())):
        texels += side_x * side_y
        side_x, side_y = max(side_x // 2, 1), max(side_y // 2, 1)
    return bytes(header) + bytes(range(256)) * (texels * 4 // 256) + bytes(texels * 4 % 256)


INPUTS = {
    "gif_screen.gif": gif_screen(32768, 32768),
    "webp_canvas.webp": webp_canvas(32768, 32768),
    "jpeg_dc_sum.jpg": jpeg_dc_sum(),
    "jpeg_ac_shift.jpg": jpeg_ac_shift(),
    "png_short_data.png": png(40000, 40000, 8, 0, bytes(16)),
    "png_one_wide_row.png": png(2147483647, 1, 8, 0, bytes(16)),
    "trns_rgb.png": png(2, 1, 8, 2, bytes([0, 10, 20, 30, 40, 50, 60]), png_chunk(b"tRNS", struct.pack(">HHH", 10, 20, 30))),
    "trns_gray4.png": png(2, 1, 4, 0, bytes([0, 0x5A]), png_chunk(b"tRNS", struct.pack(">H", 5))),
    "apng_delays.png": apng_with_delays(),
    "dds_mip_count.dds": dds(8, 8, mip_count=200),
    "dds_cubemap.dds": dds(4, 4, caps2=0xFE00),
    "dds_volume.dds": dds(4, 4, flags=0x80100F, depth=4),
    "empty.glb": b"",
}


def refused(name: str, arguments: list[str], *named: str, exit_code: int = 1) -> dict:
    return {"name": name, "args": arguments, "exit": exit_code, "stderr": list(named)}


def decode_refused(name: str, file: str, *named: str) -> dict:
    return refused(name, ["image", "decode", "{case}/" + file], *named)


def to_dds(source: str, *options: str) -> list[str]:
    return ["image", "to-dds", "{case}/" + source, "{out}/out.dds", *options]


def cases() -> list[dict]:
    listed = [
        decode_refused("gif screen past one array", "gif_screen.gif", "byte 6", "32768x32768"),
        decode_refused("webp canvas past one array", "webp_canvas.webp", "byte 24", "32768x32768"),
        decode_refused("jpeg dc past 16 bits", "jpeg_dc_sum.jpg", "component 1", "block 16", "coefficient 34799"),
        decode_refused("jpeg shifted ac past 16 bits", "jpeg_ac_shift.jpg", "component 1", "block 0", "coefficient 57344"),
        decode_refused("png data too short for its size", "png_short_data.png", "IDAT", "40000x40000"),
        decode_refused("png past one array", "png_one_wide_row.png", "2147483647x1"),
        refused("apng delays past 64 bits", ["image", "atlas", "{case}/apng_delays.png"], "frame 3", "1/65479"),
        decode_refused("dds mip count past the chain", "dds_mip_count.dds", "byte 28", "200"),
        decode_refused("dds cubemap", "dds_cubemap.dds", "byte 112", "0xfe00"),
        decode_refused("dds volume", "dds_volume.dds", "byte 24", "volume"),
    ]
    for source in ("trns_rgb", "trns_gray4"):
        listed.append({"name": f"to-dds applies the key of {source}", "args": to_dds(f"{source}.png"), "exit": 0,
                       "outputs": {"out.dds": f"{source}.dds"}})
    listed.append({"name": "alpha cutoff with an exponent", "args": to_dds("trns_rgb.png", "--alpha-cutoff", "+5E-1"), "exit": 0,
                   "outputs": {"out.dds": "trns_cutoff.dds"}})
    for label, text in (("one", "1"), ("rounding to one", "1.0000000001"), ("rounding to zero", "1e-50"), ("with a space", " 0.5"),
                        ("with a newline", "0.5\n"), ("with an underscore", "0.000_5"), ("infinite", "1e39"), ("nan", "nan"),
                        ("in other digits", "0.\u0665")):
        listed.append(refused(f"alpha cutoff {label}", to_dds("trns_rgb.png", "--alpha-cutoff", text), "--alpha-cutoff", exit_code=2))
    for label, text in (("with spaces", " 0.5 "), ("with a tab", "0.5\t"), ("with an underscore", "1_0"), ("in other digits", "\u0661"),
                        ("with a hard space", "0.5\u00a0"), ("past float", "1e39"), ("negative", "-1")):
        listed.append(refused(f"strip distance {label}", ["check", "{case}/empty.glb", "--accept-strips-below", text],
                              "--accept-strips-below", exit_code=2))
    return listed


def main() -> None:
    for name, content in INPUTS.items():
        (FOLDER / name).write_bytes(content)
    (FOLDER / "cases.json").write_text(json.dumps({"cases": cases()}, indent=1) + "\n", encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
