from __future__ import annotations

from dataclasses import dataclass

from ..binary import AssetFormatError


class YamlNode:
    def get(self, key: str) -> "YamlNode | None":
        return self.get_first(key) if isinstance(self, YamlMapping) else None

    def __getitem__(self, key: str) -> "YamlNode | None":
        return self.get(key)

    @property
    def text(self) -> str | None:
        return self.value if isinstance(self, YamlScalar) else None


@dataclass(frozen=True)
class YamlScalar(YamlNode):
    value: str


EMPTY = YamlScalar("")


@dataclass(frozen=True)
class YamlSequence(YamlNode):
    items: tuple


@dataclass(frozen=True)
class YamlMapping(YamlNode):
    entries: tuple  # of (key, YamlNode)

    @property
    def has_repeated_keys(self) -> bool:
        return len({key for key, _ in self.entries}) != len(self.entries)

    def get_all(self, key: str) -> list[YamlNode]:
        """Every value under the key in file order, several only in Unity 5's repeated `data:` maps."""
        return [value for entry_key, value in self.entries if entry_key == key]

    def get_first(self, key: str) -> YamlNode | None:
        for entry_key, value in self.entries:
            if entry_key == key:
                return value
        return None


# Refused deeper so a crafted file cannot exhaust the stack, as Unity nests a few dozen levels.
MAXIMUM_DEPTH = 256


def refuse(source: str, line_number: int, reason: str) -> AssetFormatError:
    return AssetFormatError(f"{source}, line {line_number}: {reason}")


def parse(body: str, source: str = "document", first_line_number: int = 1) -> YamlNode:
    """One document body: the lines after a `--- !u!` header, or a whole .meta file."""
    return _BlockParser(body, source, first_line_number).document()


def _shorten(text: str) -> str:
    return text if len(text) <= 60 else text[:57] + "..."


def _is_empty_or_comment(raw: str) -> bool:
    trimmed = raw.lstrip(" \t")
    return not trimmed or trimmed[0] == "#"


def _is_sequence_entry(text: str) -> bool:
    return text == "-" or text.startswith("- ")


def _closing_position(text: str) -> int:
    """Index of the character closing the quoted scalar or flow collection the text starts with, or -1."""
    depth = 0
    index = 0
    length = len(text)
    while index < length:
        character = text[index]
        if character == "'":
            index += 1
            while index < length and not (text[index] == "'" and (index + 1 >= length or text[index + 1] != "'")):
                index += 2 if text[index] == "'" else 1
            if index >= length:
                return -1
        elif character == '"':
            index += 1
            while index < length and text[index] != '"':
                index += 2 if text[index] == "\\" else 1
            if index >= length:
                return -1
        elif character in "{[":
            depth += 1
        elif character in "}]":
            depth -= 1
        elif character == "#" and depth > 0 and index > 0 and text[index - 1] in " \n":
            line_end = text.find("\n", index)
            if line_end < 0:
                return -1
            index = line_end + 1
            continue
        if depth == 0:
            return index
        index += 1
    return -1


class _BlockParser:
    def __init__(self, body: str, source: str, first_line_number: int):
        self.lines = body.split("\n")
        self.source = source
        self.first_line_number = first_line_number
        self.line = 0
        # Content start after a sequence entry's "- ", parsed as its own line indented to this column.
        self.column = 0
        self.depth = 0

    def nested(self, parse):
        self.depth += 1
        try:
            if self.depth > MAXIMUM_DEPTH:
                raise self.error(f"nodes nest deeper than {MAXIMUM_DEPTH}")
            return parse()
        finally:
            self.depth -= 1

    def document(self) -> YamlNode:
        self.skip_empty_lines()
        if self.at_end:
            return EMPTY
        node = self.block_node(-1)
        self.skip_empty_lines()
        if not self.at_end:
            raise self.error("content after the end of the document's top node")
        return node

    @property
    def at_end(self) -> bool:
        return self.line >= len(self.lines)

    def error(self, reason: str) -> AssetFormatError:
        return refuse(self.source, self.first_line_number + min(self.line, len(self.lines) - 1), reason)

    def current(self) -> tuple[int, str]:
        raw = self.lines[self.line]
        indent = self.column
        while indent < len(raw) and raw[indent] == " ":
            indent += 1
        if indent < len(raw) and raw[indent] == "\t" and raw[self.column:indent].strip() == "":
            raise self.error("a tab in indentation")
        return indent, raw[indent:].rstrip(" \t")

    def next_line(self) -> None:
        self.line += 1
        self.column = 0

    def skip_empty_lines(self) -> None:
        if not self.at_end and self.column > 0:
            if not _is_empty_or_comment(self.lines[self.line][self.column:]):
                return
            self.next_line()
        while not self.at_end and _is_empty_or_comment(self.lines[self.line]):
            self.next_line()

    def block_node(self, owner_indent: int) -> YamlNode:
        """The node that starts at the current line, which must be indented past its owner."""
        # Checked here instead of through nested(), so a level costs three Python frames instead of five.
        self.depth += 1
        try:
            if self.depth > MAXIMUM_DEPTH:
                raise self.error(f"nodes nest deeper than {MAXIMUM_DEPTH}")
            indent, text = self.current()
            if _is_sequence_entry(text):
                return self.sequence(indent)
            if self.split_key(text) is not None:
                return self.mapping(indent)
            return self.inline_value(text, indent, owner_indent)
        finally:
            self.depth -= 1

    def mapping(self, indent: int) -> YamlMapping:
        entries = []
        while True:
            self.skip_empty_lines()
            if self.at_end:
                break
            line_indent, text = self.current()
            if line_indent < indent or (line_indent == indent and _is_sequence_entry(text)):
                break
            if line_indent > indent:
                raise self.error("a line indented deeper than the mapping it is in")
            split = self.split_key(text)
            if split is None:
                raise self.error(f"'{_shorten(text)}' is not a 'key: value' line")
            key, value_offset = split
            entries.append((key, self.value_after_indicator(text, line_indent, value_offset, True)))
        return YamlMapping(tuple(entries))

    def sequence(self, indent: int) -> YamlSequence:
        items = []
        while True:
            self.skip_empty_lines()
            if self.at_end:
                break
            line_indent, text = self.current()
            if line_indent != indent or not _is_sequence_entry(text):
                if line_indent > indent:
                    raise self.error("a line indented deeper than the sequence it is in")
                break
            items.append(self.value_after_indicator(text, line_indent, 1, False))
        return YamlSequence(tuple(items))

    def value_after_indicator(self, text: str, owner_indent: int, offset: int, indentless_sequence_allowed: bool) -> YamlNode:
        """The value after a key's colon or an entry's dash, on the same line or the next."""
        spaces = 0
        while offset + spaces < len(text) and text[offset + spaces] == " ":
            spaces += 1
        rest = text[offset + spaces:]
        if rest and rest[0] != "#":
            if spaces > 0:
                self.column = owner_indent + offset + spaces
                # A mapping value cannot open a block collection on its key's line, though a sequence entry can.
                if indentless_sequence_allowed and (_is_sequence_entry(rest) or self.split_key(rest) is not None):
                    raise self.error(f"a block collection on the same line as its key ('{_shorten(text)}')")
                return self.block_node(owner_indent)
            raise self.error(f"'{_shorten(text)}' needs a space after its indicator")
        self.next_line()
        self.skip_empty_lines()
        if self.at_end:
            return EMPTY
        next_indent, following = self.current()
        if next_indent > owner_indent:
            return self.block_node(owner_indent)
        if indentless_sequence_allowed and next_indent == owner_indent and _is_sequence_entry(following):
            return self.sequence(next_indent)
        return EMPTY

    def inline_value(self, text: str, indent: int, owner_indent: int) -> YamlNode:
        """A scalar or flow collection from the current line, continuing on lines indented past the owner."""
        first = text[0]
        second = text[1] if len(text) > 1 else " "
        if first in "|>":
            raise self.error("a block scalar ('|' or '>'), which Unity does not write")
        if first == "&":
            raise self.error("an anchor ('&'), which Unity writes only in document headers")
        if first == "*":
            raise self.error("an alias ('*'), which Unity does not write")
        if first == "!":
            raise self.error("a tag ('!'), which Unity writes only in document headers")
        if first in "%@`":
            raise self.error(f"a value starting with the reserved indicator '{first}'")
        if first == "?" and second == " ":
            raise self.error("a complex key ('?'), which Unity does not write")
        if first == "-" and second == " ":
            raise self.error("a sequence entry where a value of a mapping key was expected")
        if first in ",]}":
            raise self.error(f"a value starting with the flow indicator '{first}'")
        if first == ":" and second == " ":
            raise self.error("a value starting with ': '")
        if first in "{[\"'":
            return self.quoted_or_flow(indent)
        return self.plain_scalar(text, owner_indent)

    def quoted_or_flow(self, indent: int) -> YamlNode:
        # Line breaks stay in the gathered text, for quoted scalars to fold and flow collections to space.
        parts = [self.lines[self.line][indent:]]
        start_line = self.line
        while True:
            gathered = "\n".join(parts)
            end = _closing_position(gathered)
            if end >= 0:
                trailing = gathered[end + 1:].lstrip(" \t")
                if trailing and trailing[0] != "#":
                    raise self.error(f"text '{_shorten(trailing)}' after a closed value")
                self.next_line()
                return _FlowParser(gathered[:end + 1], self).node()
            if self.line + 1 >= len(self.lines):
                raise refuse(self.source, self.first_line_number + start_line, "a quoted scalar or flow collection that is never closed")
            self.line += 1
            parts.append(self.lines[self.line])

    def plain_scalar(self, first_text: str, owner_indent: int) -> YamlScalar:
        value = [self.plain_line(first_text)]
        self.next_line()
        pending_breaks = 0
        while not self.at_end:
            raw = self.lines[self.line]
            if raw.strip(" \t") == "":
                pending_breaks += 1
                self.line += 1
                continue
            indent = len(raw) - len(raw.lstrip(" "))
            content = raw[indent:].rstrip(" \t")
            if indent <= owner_indent or content[0] == "#":
                break
            value.append(" " if pending_breaks == 0 else "\n" * pending_breaks)
            pending_breaks = 0
            value.append(self.plain_line(content))
            self.line += 1
        # Blank lines after the scalar belong to the layout, so step back to skip them as such.
        self.line -= pending_breaks
        self.column = 0
        return YamlScalar("".join(value))

    def plain_line(self, text: str) -> str:
        comment = text.find(" #")
        value = (text[:comment] if comment >= 0 else text).rstrip(" \t")
        if ": " in value or value.endswith(":"):
            raise self.error(f"a plain scalar holding ': ' ('{_shorten(value)}'), which YAML reads as a nested mapping")
        return value

    def split_key(self, text: str) -> tuple[str, int] | None:
        """The key of a 'key: value' line and the offset of the character after its colon, or None."""
        if not text or _is_sequence_entry(text):
            return None
        if text[0] in "\"'":
            end = _closing_position(text)
            if end < 0 or end + 1 >= len(text) or text[end + 1] != ":" or (end + 2 < len(text) and text[end + 2] != " "):
                return None
            return _FlowParser(text[:end + 1], self).node().value, end + 2
        if text[0] in "{[#&*!|>%@`":
            return None
        if text[0] == "?" and (len(text) == 1 or text[1] == " "):
            return None
        for index, character in enumerate(text):
            if character == "#" and index > 0 and text[index - 1] == " ":
                return None
            if character == ":" and (index + 1 == len(text) or text[index + 1] == " "):
                return text[:index].rstrip(" "), index + 1
        return None


_ESCAPES = {"0": "\0", "a": "\a", "b": "\b", "t": "\t", "\t": "\t", "n": "\n", "v": "\v", "f": "\f", "r": "\r",
            "e": "\x1b", " ": " ", '"': '"', "/": "/", "\\": "\\", "N": "\x85", "_": "\xa0", "L": "\u2028",
            "P": "\u2029"}
_HEX_ESCAPES = {"x": 2, "u": 4, "U": 8}


class _FlowParser:
    """Flow collections and quoted scalars, from their gathered text (line breaks included)."""

    def __init__(self, text: str, owner: _BlockParser):
        self.text = text
        self.owner = owner
        self.position = 0

    def node(self) -> YamlNode:
        node = self.value()
        self.skip_space()
        if self.position != len(self.text):
            raise self.owner.error(f"text after the end of a flow value: '{_shorten(self.text[self.position:])}'")
        return node

    def skip_space(self) -> None:
        text = self.text
        while self.position < len(text):
            character = text[self.position]
            if character in " \t\n":
                self.position += 1
            elif character == "#" and (self.position == 0 or text[self.position - 1] in " \n"):
                line_end = text.find("\n", self.position)
                self.position = len(text) if line_end < 0 else line_end
            else:
                break

    def value(self) -> YamlNode:
        self.skip_space()
        if self.position >= len(self.text):
            return EMPTY
        character = self.text[self.position]
        if character == "{":
            return self.owner.nested(self.flow_mapping)
        if character == "[":
            return self.owner.nested(self.flow_sequence)
        if character == "'":
            return YamlScalar(self.single_quoted())
        if character == '"':
            return YamlScalar(self.double_quoted())
        if character == "&":
            raise self.owner.error("an anchor ('&') in a flow collection")
        if character == "*":
            raise self.owner.error("an alias ('*') in a flow collection")
        if character == "!":
            raise self.owner.error("a tag ('!') in a flow collection")
        if character in "|>":
            raise self.owner.error("a block scalar indicator in a flow collection")
        return YamlScalar(self.flow_plain())

    def flow_mapping(self) -> YamlMapping:
        self.position += 1
        entries = []
        text = self.text
        while True:
            self.skip_space()
            if self.position >= len(text):
                raise self.owner.error("a flow mapping that is never closed")
            if text[self.position] == "}":
                self.position += 1
                return YamlMapping(tuple(entries))
            if text[self.position] == "?" and self.position + 1 < len(text) and text[self.position + 1] in " \n":
                raise self.owner.error("a complex key ('?') in a flow mapping")
            character = text[self.position]
            if character == "'":
                key = self.single_quoted()
            elif character == '"':
                key = self.double_quoted()
            elif character in "{[":
                raise self.owner.error("a collection used as a key")
            else:
                key = self.flow_plain()
            self.skip_space()
            value = EMPTY
            if self.position < len(text) and text[self.position] == ":":
                self.position += 1
                self.skip_space()
                if self.position < len(text) and text[self.position] not in ",}":
                    value = self.value()
            entries.append((key, value))
            self.skip_space()
            if self.position < len(text) and text[self.position] == ",":
                self.position += 1
            elif self.position >= len(text) or text[self.position] != "}":
                raise self.owner.error("a flow mapping entry not followed by ',' or '}'")

    def flow_sequence(self) -> YamlSequence:
        self.position += 1
        items = []
        text = self.text
        while True:
            self.skip_space()
            if self.position >= len(text):
                raise self.owner.error("a flow sequence that is never closed")
            if text[self.position] == "]":
                self.position += 1
                return YamlSequence(tuple(items))
            item = self.value()
            self.skip_space()
            if self.position < len(text) and text[self.position] == ":":
                raise self.owner.error("a single-pair mapping inside a flow sequence, which Unity does not write")
            items.append(item)
            if self.position < len(text) and text[self.position] == ",":
                self.position += 1
            elif self.position >= len(text) or text[self.position] != "]":
                raise self.owner.error("a flow sequence entry not followed by ',' or ']'")

    def flow_plain(self) -> str:
        """A plain scalar inside a flow collection ends at a flow indicator, at ': ' and at a comment."""
        text = self.text
        start = self.position
        while self.position < len(text):
            character = text[self.position]
            if character in ",[]{}":
                break
            if character == ":" and (self.position + 1 >= len(text) or text[self.position + 1] in " \n,}]"):
                break
            if character == "#" and self.position > start and text[self.position - 1] in " \n":
                break
            self.position += 1
        return _fold_plain(text[start:self.position])

    def single_quoted(self) -> str:
        self.position += 1
        value: list[str] = []
        # Literal white space is held until something follows it: before a line break it is folded away.
        pending: list[str] = []
        text = self.text
        while True:
            if self.position >= len(text):
                raise self.owner.error("a single-quoted scalar that is never closed")
            character = text[self.position]
            if character == "'":
                value.extend(pending)
                pending.clear()
                if self.position + 1 < len(text) and text[self.position + 1] == "'":
                    value.append("'")
                    self.position += 2
                    continue
                self.position += 1
                return "".join(value)
            if character == "\n":
                pending.clear()
                self.fold_line_break(value)
                continue
            if character in " \t":
                pending.append(character)
            else:
                value.extend(pending)
                pending.clear()
                value.append(character)
            self.position += 1

    def double_quoted(self) -> str:
        self.position += 1
        value: list[str] = []
        pending: list[str] = []
        text = self.text
        while True:
            if self.position >= len(text):
                raise self.owner.error("a double-quoted scalar that is never closed")
            character = text[self.position]
            if character == "\n":
                pending.clear()
                self.fold_line_break(value)
                continue
            if character in " \t":
                pending.append(character)
                self.position += 1
                continue
            value.extend(pending)
            pending.clear()
            if character == '"':
                self.position += 1
                return "".join(value)
            if character != "\\":
                value.append(character)
                self.position += 1
                continue
            self.position += 1
            if self.position >= len(text):
                raise self.owner.error("a double-quoted scalar ending in '\\'")
            escape = text[self.position]
            self.position += 1
            if escape == "\n":
                # An escaped line break joins the lines with nothing between them.
                while self.position < len(text) and text[self.position] in " \t":
                    self.position += 1
            elif escape in _ESCAPES:
                value.append(_ESCAPES[escape])
            elif escape in _HEX_ESCAPES:
                value.append(self.hex_escape(_HEX_ESCAPES[escape]))
            else:
                raise self.owner.error(f"an unknown escape '\\{escape}' in a double-quoted scalar")

    def hex_escape(self, digits: int) -> str:
        chunk = self.text[self.position:self.position + digits]
        try:
            code_point = int(chunk, 16) if len(chunk) == digits and all(c in "0123456789abcdefABCDEF" for c in chunk) else -1
        except ValueError:
            code_point = -1
        if code_point < 0 or code_point > 0x10FFFF or 0xD800 <= code_point <= 0xDFFF:
            raise self.owner.error(f"a '\\x', '\\u' or '\\U' escape without {digits} hex digits naming a character")
        self.position += digits
        return chr(code_point)

    def fold_line_break(self, value: list[str]) -> None:
        """A quoted line break folds to a space, or a line feed per empty line after it."""
        text = self.text
        breaks = 0
        while self.position < len(text) and text[self.position] == "\n":
            self.position += 1
            while self.position < len(text) and text[self.position] in " \t":
                self.position += 1
            breaks += 1
        value.append(" " if breaks == 1 else "\n" * (breaks - 1))


def _fold_plain(raw: str) -> str:
    parts = raw.split("\n")
    folded = [parts[0].strip(" \t")]
    breaks = 0
    for part in parts[1:]:
        part = part.strip(" \t")
        if not part:
            breaks += 1
            continue
        folded.append((" " if breaks == 0 else "\n" * breaks) + part)
        breaks = 0
    return "".join(folded)
