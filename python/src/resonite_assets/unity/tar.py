# A forward-only ustar, GNU and PAX tar reader: tarfile takes a damaged header for the archive's end.
from __future__ import annotations

from dataclasses import dataclass

from ..binary import AssetFormatError

_BLOCK = 512
_CHUNK = 1 << 16
_POSIX_MAGIC = b"ustar\0"
_DECIMAL = b"0123456789"
_OCTAL = b"01234567"
# The largest size whose padding to whole blocks still fits a signed 64-bit offset.
_MAX_SIZE = 0x7FFF_FFFF_FFFF_FFFF - (_BLOCK - 1)
_MAX_ARRAY_LENGTH = 0x7FFF_FFC7
_KINDS = {
    b"7": "ContiguousFile", b"1": "HardLink", b"2": "SymbolicLink", b"3": "CharacterDevice", b"4": "BlockDevice",
    b"6": "Fifo", b"g": "GlobalExtendedAttributes", b"D": "DirectoryList", b"M": "MultiVolume", b"S": "SparseFile",
    b"V": "TapeVolume",
}
FILE, DIRECTORY = "RegularFile", "Directory"


@dataclass(frozen=True)
class TarMember:
    name: str
    kind: str
    size: int


def _field_text(field: bytes) -> bytes:
    return field.split(b"\0", 1)[0]


def _shown(text: bytes) -> str:
    return "".join(chr(byte) if 0x20 <= byte <= 0x7E else f"\\x{byte:02x}" for byte in text)


def _number(block: bytes, start: int, length: int, what: str, offset: int) -> int:
    field = block[start:start + length]

    def refuse(problem: str) -> AssetFormatError:
        name, text = _shown(_field_text(block[:100])), _shown(_field_text(field))
        return AssetFormatError(f"the tar header of '{name}' at byte {offset} has a {what} field '{text}' that {problem}")

    if field and field[0] & 0x80:
        # Base-256, for a value too large for its octal field.
        if field[0] & 0x40:
            raise refuse("is negative")
        value = int.from_bytes(bytes([field[0] & 0x3F]) + field[1:], "big")
        if value > _MAX_SIZE:
            raise refuse("is too large")
        return value
    digits = _field_text(field).lstrip(b" ").split(b" ", 1)[0]
    if any(digit not in _OCTAL for digit in digits):
        raise refuse("is not an octal number")
    value = int(digits, 8) if digits else 0
    if value > _MAX_SIZE:
        raise refuse("is too large")
    return value


def _utf8(data: bytes, what: str) -> str:
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError as error:
        raise AssetFormatError(f"the tar {what} is not UTF-8") from error


def _decimal(digits: bytes) -> int | None:
    if not digits or len(digits) > 19 or any(digit not in _DECIMAL for digit in digits):
        return None
    value = int(digits)
    return value if value <= _MAX_SIZE else None


def _pax_records(records: bytes, offset: int) -> tuple[str | None, int | None]:
    """The `path` and `size` records of a PAX header, each record prefixed by its whole length."""
    path = size = None
    position = 0
    while position < len(records):
        space = records.find(b" ", position)
        if space < 0:
            raise AssetFormatError("a PAX record has no length")
        length = _decimal(records[position:space])
        if length is None or not space - position + 1 < length <= len(records) - position:
            raise AssetFormatError("a PAX record's length is malformed")
        record = records[space + 1:position + length].removesuffix(b"\n")
        if record.startswith(b"path="):
            path = _utf8(record[len(b"path="):], "PAX path")
        elif record.startswith(b"size="):
            size = _decimal(record[len(b"size="):])
            if size is None:
                raise AssetFormatError(f"the PAX header at byte {offset} has a size record '{_shown(record[len(b'size='):])}' that is not a decimal number")
        position += length
    return path, size


def _header_name(block: bytes) -> str:
    name = _utf8(_field_text(block[:100]), "member name")
    # POSIX ustar splits a long name into prefix and name, while GNU uses those bytes for other fields.
    if block[257:263] != _POSIX_MAGIC:
        return name
    prefix = _field_text(block[345:500])
    return _utf8(prefix, "member name prefix") + "/" + name if prefix else name


class TarReader:
    def __init__(self, source) -> None:
        self._source = source
        self._position = 0
        # Bytes of the current member's data and padding that the caller left unread.
        self._remaining = 0
        self._left = 0
        self._finished = False

    def __iter__(self):
        while (member := self.next_member()) is not None:
            yield member

    def _pull(self, count: int) -> bytes:
        data = self._source.read(count)
        self._position += len(data)
        return data

    def _skip_remaining(self) -> None:
        while self._remaining > 0:
            data = self._pull(min(_CHUNK, self._remaining))
            if not data:
                raise EOFError()
            self._remaining -= len(data)

    def _exactly(self, count: int) -> bytes:
        data = bytearray()
        while len(data) < count:
            chunk = self._pull(min(_CHUNK, count - len(data)))
            if not chunk:
                raise EOFError()
            data += chunk
        return bytes(data)

    def _extended(self, size: int) -> bytes:
        if size > _MAX_ARRAY_LENGTH:
            raise AssetFormatError("a tar extended header is too large")
        data = self._exactly(size)
        self._remaining = -size % _BLOCK
        self._skip_remaining()
        return data

    # A short block is a header cut short, and no byte at all is an archive with no end marker.
    def _block(self) -> bytes | None:
        block = self._pull(_BLOCK)
        if not block:
            return None
        return block if len(block) == _BLOCK else block + self._exactly(_BLOCK - len(block))

    def next_member(self) -> TarMember | None:
        if self._finished:
            return None
        self._skip_remaining()
        long_name = pax_size = None
        while True:
            offset = self._position
            block = self._block()
            if block is None or not any(block):
                self._finished = True
                return None
            stored = _number(block, 148, 8, "checksum", offset)
            unsigned = sum(block[:148]) + sum(block[156:]) + 8 * ord(" ")
            signed = unsigned - 256 * sum(byte >= 0x80 for byte in block[:148] + block[156:])
            if stored not in (unsigned, signed):
                raise AssetFormatError("a tar header's checksum does not match its bytes")
            size = _number(block, 124, 12, "size", offset)
            flag = block[156:157]
            if flag == b"L":
                long_name = _utf8(_field_text(self._extended(size)), "long name")
                continue
            if flag == b"K":
                self._extended(size)
                continue
            if flag == b"x":
                path, record_size = _pax_records(self._extended(size), offset)
                long_name = path if path is not None else long_name
                pax_size = record_size if record_size is not None else pax_size
                continue
            name = long_name if long_name is not None else _header_name(block)
            kind = FILE if flag in (b"0", b"\0") else DIRECTORY if flag == b"5" else _KINDS.get(flag, "unknown entry type")
            # A directory's size is not data that follows it.
            data_size = 0 if kind == DIRECTORY else size if pax_size is None else pax_size
            self._remaining = data_size + -data_size % _BLOCK
            self._left = data_size
            return TarMember(name, kind, data_size)

    def read(self, count: int = -1) -> bytes:
        """Reads the current member's data."""
        if count < 0:
            data = self._exactly(self._left)
        else:
            data = self._pull(min(count, self._left)) if count and self._left else b""
            if not data and count and self._left:
                raise EOFError()
        self._left -= len(data)
        self._remaining -= len(data)
        return data
