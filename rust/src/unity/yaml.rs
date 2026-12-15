//! Only the YAML Unity writes, scalars kept as text since a GameObject named On is a plain scalar.

use crate::error::{invalid_data, Error, Result};

/// Refused deeper so a crafted file cannot exhaust the stack, as Unity nests a few dozen at most.
pub const MAXIMUM_DEPTH: usize = 256;

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum YamlNode {
    Scalar(String),
    Sequence(Vec<YamlNode>),
    Mapping(Vec<(String, YamlNode)>),
}

impl YamlNode {
    pub fn empty() -> YamlNode {
        YamlNode::Scalar(String::new())
    }

    pub fn is_empty_scalar(&self) -> bool {
        matches!(self, YamlNode::Scalar(text) if text.is_empty())
    }

    /// The first value given under the key, when this is a mapping.
    pub fn get(&self, key: &str) -> Option<&YamlNode> {
        match self {
            YamlNode::Mapping(entries) => entries
                .iter()
                .find(|(entry_key, _)| entry_key == key)
                .map(|(_, value)| value),
            _ => None,
        }
    }

    /// More than one value only in Unity 5's repeated `data:` maps.
    pub fn get_all(&self, key: &str) -> Vec<&YamlNode> {
        match self {
            YamlNode::Mapping(entries) => entries
                .iter()
                .filter(|(entry_key, _)| entry_key == key)
                .map(|(_, value)| value)
                .collect(),
            _ => Vec::new(),
        }
    }

    pub fn has_repeated_keys(&self) -> bool {
        match self {
            YamlNode::Mapping(entries) => {
                let mut seen = std::collections::HashSet::new();
                entries.iter().any(|(key, _)| !seen.insert(key.as_str()))
            }
            _ => false,
        }
    }

    pub fn text(&self) -> Option<&str> {
        match self {
            YamlNode::Scalar(text) => Some(text),
            _ => None,
        }
    }

    pub fn items(&self) -> Option<&[YamlNode]> {
        match self {
            YamlNode::Sequence(items) => Some(items),
            _ => None,
        }
    }
}

pub(crate) fn refuse(source: &str, line_number: usize, reason: &str) -> Error {
    invalid_data(format!("{source}, line {line_number}: {reason}"))
}

/// One document body: the lines after a `--- !u!` header, or a whole .meta file.
pub fn parse(body: &str, source: &str, first_line_number: usize) -> Result<YamlNode> {
    BlockParser {
        lines: body.split('\n').collect(),
        source,
        first_line_number,
        line: 0,
        column: 0,
        depth: 0,
    }
    .document()
}

fn shorten(text: &str) -> String {
    if text.chars().count() <= 60 {
        text.to_owned()
    } else {
        text.chars().take(57).collect::<String>() + "..."
    }
}

fn is_empty_or_comment(raw: &str) -> bool {
    let trimmed = raw.trim_start_matches([' ', '\t']);
    trimmed.is_empty() || trimmed.starts_with('#')
}

fn is_sequence_entry(text: &str) -> bool {
    text == "-" || text.starts_with("- ")
}

fn trim_end_blank(text: &str) -> &str {
    text.trim_end_matches([' ', '\t'])
}

/// The index of the byte that closes the quoted scalar or flow collection the text starts with.
fn closing_position(text: &str) -> Option<usize> {
    let bytes = text.as_bytes();
    let length = bytes.len();
    let mut depth = 0i64;
    let mut index = 0;
    while index < length {
        match bytes[index] {
            b'\'' => {
                index += 1;
                while index < length
                    && !(bytes[index] == b'\''
                        && (index + 1 >= length || bytes[index + 1] != b'\''))
                {
                    index += if bytes[index] == b'\'' { 2 } else { 1 };
                }
                if index >= length {
                    return None;
                }
            }
            b'"' => {
                index += 1;
                while index < length && bytes[index] != b'"' {
                    index += if bytes[index] == b'\\' { 2 } else { 1 };
                }
                if index >= length {
                    return None;
                }
            }
            b'{' | b'[' => depth += 1,
            b'}' | b']' => depth -= 1,
            b'#' if depth > 0 && index > 0 && matches!(bytes[index - 1], b' ' | b'\n') => {
                let line_end = text[index..].find('\n')?;
                index += line_end + 1;
                continue;
            }
            _ => {}
        }
        if depth == 0 {
            return Some(index);
        }
        index += 1;
    }
    None
}

struct BlockParser<'a> {
    lines: Vec<&'a str>,
    source: &'a str,
    first_line_number: usize,
    line: usize,
    /// Content column after a sequence entry's "- ", where the entry parses as its own line.
    column: usize,
    depth: usize,
}

impl<'a> BlockParser<'a> {
    fn document(mut self) -> Result<YamlNode> {
        self.skip_empty_lines();
        if self.at_end() {
            return Ok(YamlNode::empty());
        }
        let node = self.block_node(-1)?;
        self.skip_empty_lines();
        if !self.at_end() {
            return Err(self.error("content after the end of the document's top node"));
        }
        Ok(node)
    }

    fn at_end(&self) -> bool {
        self.line >= self.lines.len()
    }

    fn error(&self, reason: &str) -> Error {
        let line = self.line.min(self.lines.len().saturating_sub(1));
        refuse(self.source, self.first_line_number + line, reason)
    }

    fn enter(&mut self) -> Result<()> {
        self.depth += 1;
        if self.depth > MAXIMUM_DEPTH {
            self.depth -= 1;
            return Err(self.error(&format!("nodes nest deeper than {MAXIMUM_DEPTH}")));
        }
        Ok(())
    }

    fn current(&self) -> Result<(usize, &'a str)> {
        let raw = self.lines[self.line];
        let bytes = raw.as_bytes();
        let mut indent = self.column;
        while indent < bytes.len() && bytes[indent] == b' ' {
            indent += 1;
        }
        if indent < bytes.len() && bytes[indent] == b'\t' {
            return Err(self.error("a tab in indentation"));
        }
        Ok((indent, trim_end_blank(&raw[indent..])))
    }

    fn next_line(&mut self) {
        self.line += 1;
        self.column = 0;
    }

    fn skip_empty_lines(&mut self) {
        if !self.at_end() && self.column > 0 {
            if !is_empty_or_comment(&self.lines[self.line][self.column..]) {
                return;
            }
            self.next_line();
        }
        while !self.at_end() && is_empty_or_comment(self.lines[self.line]) {
            self.next_line();
        }
    }

    /// The node that starts at the current line, which must be indented past its owner.
    fn block_node(&mut self, owner_indent: isize) -> Result<YamlNode> {
        self.enter()?;
        let node = self.block_node_inside(owner_indent);
        self.depth -= 1;
        node
    }

    fn block_node_inside(&mut self, owner_indent: isize) -> Result<YamlNode> {
        let (indent, text) = self.current()?;
        if is_sequence_entry(text) {
            return self.sequence(indent);
        }
        if self.split_key(text)?.is_some() {
            return self.mapping(indent);
        }
        self.inline_value(text, indent, owner_indent)
    }

    fn mapping(&mut self, indent: usize) -> Result<YamlNode> {
        let mut entries = Vec::new();
        loop {
            self.skip_empty_lines();
            if self.at_end() {
                break;
            }
            let (line_indent, text) = self.current()?;
            if line_indent < indent || (line_indent == indent && is_sequence_entry(text)) {
                break;
            }
            if line_indent > indent {
                return Err(self.error("a line indented deeper than the mapping it is in"));
            }
            let Some((key, value_offset)) = self.split_key(text)? else {
                return Err(self.error(&format!("'{}' is not a 'key: value' line", shorten(text))));
            };
            let value = self.value_after_indicator(text, line_indent, value_offset, true)?;
            entries.push((key, value));
        }
        Ok(YamlNode::Mapping(entries))
    }

    fn sequence(&mut self, indent: usize) -> Result<YamlNode> {
        let mut items = Vec::new();
        loop {
            self.skip_empty_lines();
            if self.at_end() {
                break;
            }
            let (line_indent, text) = self.current()?;
            if line_indent != indent || !is_sequence_entry(text) {
                if line_indent > indent {
                    return Err(self.error("a line indented deeper than the sequence it is in"));
                }
                break;
            }
            items.push(self.value_after_indicator(text, line_indent, 1, false)?);
        }
        Ok(YamlNode::Sequence(items))
    }

    /// The value after a key's colon or an entry's dash, on the same line or the next.
    fn value_after_indicator(
        &mut self,
        text: &'a str,
        owner_indent: usize,
        offset: usize,
        indentless_sequence_allowed: bool,
    ) -> Result<YamlNode> {
        let bytes = text.as_bytes();
        let mut spaces = 0;
        while offset + spaces < bytes.len() && bytes[offset + spaces] == b' ' {
            spaces += 1;
        }
        let rest = &text[offset + spaces..];
        if !rest.is_empty() && !rest.starts_with('#') {
            if spaces > 0 {
                self.column = owner_indent + offset + spaces;
                // A mapping value cannot open a block collection on its key's line, though a sequence entry can.
                if indentless_sequence_allowed
                    && (is_sequence_entry(rest) || self.split_key(rest)?.is_some())
                {
                    return Err(self.error(&format!(
                        "a block collection on the same line as its key ('{}')",
                        shorten(text)
                    )));
                }
                return self.block_node(owner_indent as isize);
            }
            return Err(self.error(&format!(
                "'{}' needs a space after its indicator",
                shorten(text)
            )));
        }
        self.next_line();
        self.skip_empty_lines();
        if self.at_end() {
            return Ok(YamlNode::empty());
        }
        let (next_indent, following) = self.current()?;
        if next_indent > owner_indent {
            return self.block_node(owner_indent as isize);
        }
        if indentless_sequence_allowed
            && next_indent == owner_indent
            && is_sequence_entry(following)
        {
            return self.sequence(next_indent);
        }
        Ok(YamlNode::empty())
    }

    /// May continue on lines indented past the owner.
    fn inline_value(
        &mut self,
        text: &'a str,
        indent: usize,
        owner_indent: isize,
    ) -> Result<YamlNode> {
        let bytes = text.as_bytes();
        let first = bytes[0];
        let second = bytes.get(1).copied().unwrap_or(b' ');
        let refusal = match first {
            b'|' | b'>' => {
                Some("a block scalar ('|' or '>'), which Unity does not write".to_owned())
            }
            b'&' => Some("an anchor ('&'), which Unity writes only in document headers".to_owned()),
            b'*' => Some("an alias ('*'), which Unity does not write".to_owned()),
            b'!' => Some("a tag ('!'), which Unity writes only in document headers".to_owned()),
            b'%' | b'@' | b'`' => Some(format!(
                "a value starting with the reserved indicator '{}'",
                first as char
            )),
            b'?' if second == b' ' => {
                Some("a complex key ('?'), which Unity does not write".to_owned())
            }
            b'-' if second == b' ' => {
                Some("a sequence entry where a value of a mapping key was expected".to_owned())
            }
            b',' | b']' | b'}' => Some(format!(
                "a value starting with the flow indicator '{}'",
                first as char
            )),
            b':' if second == b' ' => Some("a value starting with ': '".to_owned()),
            _ => None,
        };
        if let Some(reason) = refusal {
            return Err(self.error(&reason));
        }
        if matches!(first, b'{' | b'[' | b'"' | b'\'') {
            return self.quoted_or_flow(indent);
        }
        self.plain_scalar(text, owner_indent)
    }

    fn quoted_or_flow(&mut self, indent: usize) -> Result<YamlNode> {
        // Line breaks are kept: quoted scalars fold them, flow collections read them as spaces.
        let mut gathered = self.lines[self.line][indent..].to_owned();
        let start_line = self.line;
        loop {
            if let Some(end) = closing_position(&gathered) {
                let trailing = gathered[end + 1..].trim_start_matches([' ', '\t']);
                if !trailing.is_empty() && !trailing.starts_with('#') {
                    return Err(self.error(&format!(
                        "text '{}' after a closed value",
                        shorten(trailing)
                    )));
                }
                self.next_line();
                gathered.truncate(end + 1);
                return FlowParser {
                    text: &gathered,
                    owner: self,
                    position: 0,
                }
                .node();
            }
            if self.line + 1 >= self.lines.len() {
                return Err(refuse(
                    self.source,
                    self.first_line_number + start_line,
                    "a quoted scalar or flow collection that is never closed",
                ));
            }
            self.line += 1;
            gathered.push('\n');
            gathered.push_str(self.lines[self.line]);
        }
    }

    fn plain_scalar(&mut self, first_text: &str, owner_indent: isize) -> Result<YamlNode> {
        let mut value = self.plain_line(first_text)?;
        self.next_line();
        let mut pending_breaks = 0;
        while !self.at_end() {
            let raw = self.lines[self.line];
            if raw.trim_matches([' ', '\t']).is_empty() {
                pending_breaks += 1;
                self.line += 1;
                continue;
            }
            let indent = raw.len() - raw.trim_start_matches(' ').len();
            let content = trim_end_blank(&raw[indent..]);
            if indent as isize <= owner_indent || content.starts_with('#') {
                break;
            }
            if pending_breaks == 0 {
                value.push(' ');
            } else {
                value.push_str(&"\n".repeat(pending_breaks));
            }
            pending_breaks = 0;
            value.push_str(&self.plain_line(content)?);
            self.line += 1;
        }
        // Blank lines after the scalar belong to the layout, so step back to skip them as such.
        self.line -= pending_breaks;
        self.column = 0;
        Ok(YamlNode::Scalar(value))
    }

    fn plain_line(&self, text: &str) -> Result<String> {
        let value = trim_end_blank(match text.find(" #") {
            Some(comment) => &text[..comment],
            None => text,
        });
        if value.contains(": ") || value.ends_with(':') {
            return Err(self.error(&format!(
                "a plain scalar holding ': ' ('{}'), which YAML reads as a nested mapping",
                shorten(value)
            )));
        }
        Ok(value.to_owned())
    }

    /// The key of a 'key: value' line and the offset of the byte after its colon.
    fn split_key(&mut self, text: &str) -> Result<Option<(String, usize)>> {
        let bytes = text.as_bytes();
        if bytes.is_empty() || is_sequence_entry(text) {
            return Ok(None);
        }
        if matches!(bytes[0], b'"' | b'\'') {
            let Some(end) = closing_position(text) else {
                return Ok(None);
            };
            if end + 1 >= bytes.len()
                || bytes[end + 1] != b':'
                || (end + 2 < bytes.len() && bytes[end + 2] != b' ')
            {
                return Ok(None);
            }
            let key = FlowParser {
                text: &text[..end + 1],
                owner: self,
                position: 0,
            }
            .node()?;
            return Ok(Some((key.text().unwrap_or_default().to_owned(), end + 2)));
        }
        if b"{[#&*!|>%@`".contains(&bytes[0]) {
            return Ok(None);
        }
        if bytes[0] == b'?' && (bytes.len() == 1 || bytes[1] == b' ') {
            return Ok(None);
        }
        for (index, &character) in bytes.iter().enumerate() {
            if character == b'#' && index > 0 && bytes[index - 1] == b' ' {
                return Ok(None);
            }
            if character == b':' && (index + 1 == bytes.len() || bytes[index + 1] == b' ') {
                return Ok(Some((
                    text[..index].trim_end_matches(' ').to_owned(),
                    index + 1,
                )));
            }
        }
        Ok(None)
    }
}

fn simple_escape(escape: char) -> Option<char> {
    Some(match escape {
        '0' => '\0',
        'a' => '\u{7}',
        'b' => '\u{8}',
        't' | '\t' => '\t',
        'n' => '\n',
        'v' => '\u{b}',
        'f' => '\u{c}',
        'r' => '\r',
        'e' => '\u{1b}',
        ' ' => ' ',
        '"' => '"',
        '/' => '/',
        '\\' => '\\',
        'N' => '\u{85}',
        '_' => '\u{a0}',
        'L' => '\u{2028}',
        'P' => '\u{2029}',
        _ => return None,
    })
}

fn hex_escape_digits(escape: char) -> Option<usize> {
    match escape {
        'x' => Some(2),
        'u' => Some(4),
        'U' => Some(8),
        _ => None,
    }
}

/// Flow collections and quoted scalars, from their gathered text (line breaks included).
struct FlowParser<'p, 'a> {
    text: &'p str,
    owner: &'p mut BlockParser<'a>,
    position: usize,
}

impl FlowParser<'_, '_> {
    fn node(mut self) -> Result<YamlNode> {
        let node = self.value()?;
        self.skip_space();
        if self.position != self.text.len() {
            return Err(self.owner.error(&format!(
                "text after the end of a flow value: '{}'",
                shorten(&self.text[self.position..])
            )));
        }
        Ok(node)
    }

    fn byte(&self) -> Option<u8> {
        self.text.as_bytes().get(self.position).copied()
    }

    fn byte_at(&self, position: usize) -> Option<u8> {
        self.text.as_bytes().get(position).copied()
    }

    fn character(&self) -> Option<char> {
        self.text[self.position..].chars().next()
    }

    fn skip_space(&mut self) {
        while let Some(byte) = self.byte() {
            match byte {
                b' ' | b'\t' | b'\n' => self.position += 1,
                b'#' if self.position == 0
                    || matches!(self.byte_at(self.position - 1), Some(b' ' | b'\n')) =>
                {
                    self.position = match self.text[self.position..].find('\n') {
                        Some(offset) => self.position + offset,
                        None => self.text.len(),
                    };
                }
                _ => break,
            }
        }
    }

    fn value(&mut self) -> Result<YamlNode> {
        self.skip_space();
        let Some(byte) = self.byte() else {
            return Ok(YamlNode::empty());
        };
        match byte {
            b'{' | b'[' => {
                self.owner.enter()?;
                let node = if byte == b'{' {
                    self.flow_mapping()
                } else {
                    self.flow_sequence()
                };
                self.owner.depth -= 1;
                node
            }
            b'\'' => Ok(YamlNode::Scalar(self.single_quoted()?)),
            b'"' => Ok(YamlNode::Scalar(self.double_quoted()?)),
            b'&' => Err(self.owner.error("an anchor ('&') in a flow collection")),
            b'*' => Err(self.owner.error("an alias ('*') in a flow collection")),
            b'!' => Err(self.owner.error("a tag ('!') in a flow collection")),
            b'|' | b'>' => Err(self
                .owner
                .error("a block scalar indicator in a flow collection")),
            _ => Ok(YamlNode::Scalar(self.flow_plain())),
        }
    }

    fn flow_mapping(&mut self) -> Result<YamlNode> {
        self.position += 1;
        let mut entries = Vec::new();
        loop {
            self.skip_space();
            let Some(byte) = self.byte() else {
                return Err(self.owner.error("a flow mapping that is never closed"));
            };
            if byte == b'}' {
                self.position += 1;
                return Ok(YamlNode::Mapping(entries));
            }
            if byte == b'?' && matches!(self.byte_at(self.position + 1), Some(b' ' | b'\n')) {
                return Err(self.owner.error("a complex key ('?') in a flow mapping"));
            }
            let key = match byte {
                b'\'' => self.single_quoted()?,
                b'"' => self.double_quoted()?,
                b'{' | b'[' => return Err(self.owner.error("a collection used as a key")),
                _ => self.flow_plain(),
            };
            self.skip_space();
            let mut value = YamlNode::empty();
            if self.byte() == Some(b':') {
                self.position += 1;
                self.skip_space();
                if matches!(self.byte(), Some(next) if next != b',' && next != b'}') {
                    value = self.value()?;
                }
            }
            entries.push((key, value));
            self.skip_space();
            match self.byte() {
                Some(b',') => self.position += 1,
                Some(b'}') => {}
                _ => {
                    return Err(self
                        .owner
                        .error("a flow mapping entry not followed by ',' or '}'"))
                }
            }
        }
    }

    fn flow_sequence(&mut self) -> Result<YamlNode> {
        self.position += 1;
        let mut items = Vec::new();
        loop {
            self.skip_space();
            let Some(byte) = self.byte() else {
                return Err(self.owner.error("a flow sequence that is never closed"));
            };
            if byte == b']' {
                self.position += 1;
                return Ok(YamlNode::Sequence(items));
            }
            let item = self.value()?;
            self.skip_space();
            if self.byte() == Some(b':') {
                return Err(self.owner.error(
                    "a single-pair mapping inside a flow sequence, which Unity does not write",
                ));
            }
            items.push(item);
            match self.byte() {
                Some(b',') => self.position += 1,
                Some(b']') => {}
                _ => {
                    return Err(self
                        .owner
                        .error("a flow sequence entry not followed by ',' or ']'"))
                }
            }
        }
    }

    /// A plain scalar inside a flow collection ends at a flow indicator, at ': ' and at a comment.
    fn flow_plain(&mut self) -> String {
        let start = self.position;
        while let Some(byte) = self.byte() {
            if matches!(byte, b',' | b'[' | b']' | b'{' | b'}') {
                break;
            }
            if byte == b':'
                && matches!(
                    self.byte_at(self.position + 1),
                    None | Some(b' ' | b'\n' | b',' | b'}' | b']')
                )
            {
                break;
            }
            if byte == b'#'
                && self.position > start
                && matches!(self.byte_at(self.position - 1), Some(b' ' | b'\n'))
            {
                break;
            }
            self.position += 1;
        }
        fold_plain(&self.text[start..self.position])
    }

    fn single_quoted(&mut self) -> Result<String> {
        self.position += 1;
        let mut value = String::new();
        // Literal white space is held until something follows it: before a line break it is folded away.
        let mut pending = String::new();
        loop {
            let Some(character) = self.character() else {
                return Err(self
                    .owner
                    .error("a single-quoted scalar that is never closed"));
            };
            match character {
                '\'' => {
                    value.push_str(&pending);
                    pending.clear();
                    if self.byte_at(self.position + 1) == Some(b'\'') {
                        value.push('\'');
                        self.position += 2;
                        continue;
                    }
                    self.position += 1;
                    return Ok(value);
                }
                '\n' => {
                    pending.clear();
                    self.fold_line_break(&mut value);
                    continue;
                }
                ' ' | '\t' => pending.push(character),
                _ => {
                    value.push_str(&pending);
                    pending.clear();
                    value.push(character);
                }
            }
            self.position += character.len_utf8();
        }
    }

    fn double_quoted(&mut self) -> Result<String> {
        self.position += 1;
        let mut value = String::new();
        let mut pending = String::new();
        loop {
            let Some(character) = self.character() else {
                return Err(self
                    .owner
                    .error("a double-quoted scalar that is never closed"));
            };
            if character == '\n' {
                pending.clear();
                self.fold_line_break(&mut value);
                continue;
            }
            if character == ' ' || character == '\t' {
                pending.push(character);
                self.position += 1;
                continue;
            }
            value.push_str(&pending);
            pending.clear();
            self.position += character.len_utf8();
            if character == '"' {
                return Ok(value);
            }
            if character != '\\' {
                value.push(character);
                continue;
            }
            let Some(escape) = self.character() else {
                return Err(self.owner.error("a double-quoted scalar ending in '\\'"));
            };
            self.position += escape.len_utf8();
            if escape == '\n' {
                // An escaped line break joins the lines with nothing between them.
                while matches!(self.byte(), Some(b' ' | b'\t')) {
                    self.position += 1;
                }
            } else if let Some(escaped) = simple_escape(escape) {
                value.push(escaped);
            } else if let Some(digits) = hex_escape_digits(escape) {
                value.push(self.hex_escape(digits)?);
            } else {
                return Err(self.owner.error(&format!(
                    "an unknown escape '\\{escape}' in a double-quoted scalar"
                )));
            }
        }
    }

    fn hex_escape(&mut self, digits: usize) -> Result<char> {
        let chunk = self
            .text
            .as_bytes()
            .get(self.position..self.position + digits)
            .filter(|chunk| chunk.iter().all(u8::is_ascii_hexdigit));
        let character = chunk
            .and_then(|chunk| u32::from_str_radix(std::str::from_utf8(chunk).ok()?, 16).ok())
            .and_then(char::from_u32);
        let Some(character) = character else {
            return Err(self.owner.error(&format!(
                "a '\\x', '\\u' or '\\U' escape without {digits} hex digits naming a character"
            )));
        };
        self.position += digits;
        Ok(character)
    }

    /// Folds to one space, or a line feed per following empty line.
    fn fold_line_break(&mut self, value: &mut String) {
        let mut breaks = 0;
        while self.byte() == Some(b'\n') {
            self.position += 1;
            while matches!(self.byte(), Some(b' ' | b'\t')) {
                self.position += 1;
            }
            breaks += 1;
        }
        if breaks == 1 {
            value.push(' ');
        } else {
            value.push_str(&"\n".repeat(breaks - 1));
        }
    }
}

fn fold_plain(raw: &str) -> String {
    let mut parts = raw.split('\n');
    let mut folded = parts
        .next()
        .unwrap_or_default()
        .trim_matches([' ', '\t'])
        .to_owned();
    let mut breaks = 0;
    for part in parts {
        let part = part.trim_matches([' ', '\t']);
        if part.is_empty() {
            breaks += 1;
            continue;
        }
        if breaks == 0 {
            folded.push(' ');
        } else {
            folded.push_str(&"\n".repeat(breaks));
        }
        folded.push_str(part);
        breaks = 0;
    }
    folded
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_repeated_key_keeps_every_value_in_order() {
        let root = parse("m:\n  data: 1\n  data: 2\n  other: 3", "test", 1).unwrap();
        let mapping = root.get("m").unwrap();
        let values: Vec<_> = mapping
            .get_all("data")
            .iter()
            .map(|node| node.text().unwrap())
            .collect();
        assert_eq!(values, ["1", "2"]);
        assert_eq!(mapping.get("data").unwrap().text(), Some("1"));
        assert!(mapping.has_repeated_keys());
    }

    #[test]
    fn yaml_outside_what_unity_writes_is_refused() {
        for text in [
            "a: 1\n  b: 2",
            "a: - b",
            "a: b: c",
            "a: [1, 2",
            "a: \"\\q\"",
            "- a\nb: 1",
        ] {
            assert!(parse(text, "test", 1).is_err(), "{text:?} was read");
        }
    }

    #[test]
    fn escapes_and_folds_read_as_unity_wrote_them() {
        let root = parse(
            "a: \"x\\u00e9\\ty\"\nb: 'it''s'\nc: \"one\n  two\"",
            "test",
            1,
        )
        .unwrap();
        assert_eq!(root.get("a").unwrap().text(), Some("x\u{e9}\ty"));
        assert_eq!(root.get("b").unwrap().text(), Some("it's"));
        assert_eq!(root.get("c").unwrap().text(), Some("one two"));
    }
}
