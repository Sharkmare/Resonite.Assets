use std::fmt::{self, Write};

use crate::error::{invalid_data, not_supported, Result};

mod scan;

use scan::ValueStart;

// JSON as System.Text.Json reads it, numbers kept as text so each type parses its own width.
#[derive(Clone, Debug, PartialEq)]
pub enum Json {
    Null,
    Bool(bool),
    Number(String),
    String(String),
    Array(Vec<Json>),
    Object(Vec<(String, Json)>),
}

impl Json {
    pub fn parse(text: &[u8]) -> Result<Json> {
        let mut parser = Parser {
            text,
            position: 0,
            depth: 0,
        };
        parser.skip_whitespace();
        let value = parser.value()?;
        parser.skip_whitespace();
        if parser.position != text.len() {
            return Err(parser.error("content follows the JSON value"));
        }
        Ok(value)
    }

    pub fn get(&self, key: &str) -> Option<&Json> {
        match self {
            Json::Object(properties) => properties
                .iter()
                .rev()
                .find(|(name, _)| name == key)
                .map(|(_, value)| value),
            _ => None,
        }
    }

    // JsonObject's indexer: an existing key keeps its place, a new one goes last.
    pub fn set(&mut self, key: &str, value: Json) {
        if let Json::Object(properties) = self {
            match properties.iter_mut().find(|(name, _)| name == key) {
                Some(existing) => existing.1 = value,
                None => properties.push((key.to_owned(), value)),
            }
        }
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            Json::String(text) => Some(text),
            _ => None,
        }
    }

    pub fn kind_name(&self) -> &'static str {
        match self {
            Json::Null => "Null",
            Json::Bool(_) => "Boolean",
            Json::Number(_) => "Number",
            Json::String(_) => "String",
            Json::Array(_) => "Array",
            Json::Object(_) => "Object",
        }
    }

    pub fn string(text: impl Into<String>) -> Json {
        Json::String(text.into())
    }

    pub fn integer(value: impl Into<i128>) -> Json {
        Json::Number(value.into().to_string())
    }

    // Shortest text that parses back to the same float, as Utf8JsonWriter writes it.
    pub fn float32(value: f32) -> Result<Json> {
        if !value.is_finite() {
            return Err(not_supported(format!(
                "{value} is not a finite number JSON can hold."
            )));
        }
        Ok(Json::Number(format!("{value:?}")))
    }

    pub fn float64(value: f64) -> Result<Json> {
        if !value.is_finite() {
            return Err(not_supported(format!(
                "{value} is not a finite number JSON can hold."
            )));
        }
        Ok(Json::Number(format!("{value:?}")))
    }

    pub fn to_text(&self, indented: bool) -> String {
        let mut output = String::new();
        self.write(&mut output, indented, 0)
            .expect("writing to a String does not fail");
        output
    }

    fn write<W: Write>(&self, output: &mut W, indented: bool, depth: usize) -> fmt::Result {
        match self {
            Json::Null => output.write_str("null"),
            Json::Bool(flag) => output.write_str(if *flag { "true" } else { "false" }),
            Json::Number(text) => output.write_str(text),
            Json::String(text) => write_string(output, text),
            Json::Array(items) => write_container(
                output,
                ('[', ']'),
                items.iter(),
                indented,
                depth,
                |output, item| item.write(output, indented, depth + 1),
            ),
            Json::Object(properties) => write_container(
                output,
                ('{', '}'),
                properties.iter(),
                indented,
                depth,
                |output, (name, value)| {
                    write_name(output, name, indented)?;
                    value.write(output, indented, depth + 1)
                },
            ),
        }
    }
}

pub(crate) fn write_name<W: Write>(output: &mut W, name: &str, indented: bool) -> fmt::Result {
    write_string(output, name)?;
    output.write_str(if indented { ": " } else { ":" })
}

pub(crate) fn write_container<W: Write, T>(
    output: &mut W,
    (open, close): (char, char),
    items: impl Iterator<Item = T>,
    indented: bool,
    depth: usize,
    mut write_item: impl FnMut(&mut W, T) -> fmt::Result,
) -> fmt::Result {
    output.write_char(open)?;
    let mut empty = true;
    for item in items {
        if !empty {
            output.write_char(',')?;
        }
        empty = false;
        if indented {
            output.write_char('\n')?;
            push_indent(output, depth + 1)?;
        }
        write_item(output, item)?;
    }
    if indented && !empty {
        output.write_char('\n')?;
        push_indent(output, depth)?;
    }
    output.write_char(close)
}

fn push_indent<W: Write>(output: &mut W, depth: usize) -> fmt::Result {
    for _ in 0..depth {
        output.write_str("  ")?;
    }
    Ok(())
}

pub(crate) fn write_string<W: Write>(output: &mut W, text: &str) -> fmt::Result {
    output.write_char('"')?;
    for character in text.chars() {
        match character {
            '"' => output.write_str("\\\""),
            '\\' => output.write_str("\\\\"),
            '\n' => output.write_str("\\n"),
            '\r' => output.write_str("\\r"),
            '\t' => output.write_str("\\t"),
            '\u{8}' => output.write_str("\\b"),
            '\u{c}' => output.write_str("\\f"),
            control if (control as u32) < 0x20 => {
                write!(output, "\\u{:04X}", control as u32)
            }
            other => output.write_char(other),
        }?;
    }
    output.write_char('"')
}

// DataTreeJson.MaxDepth, and deeper input is refused so it cannot exhaust the stack.
pub const MAX_NESTING_DEPTH: usize = 1024;

struct Parser<'a> {
    text: &'a [u8],
    position: usize,
    depth: usize,
}

impl Parser<'_> {
    fn error(&self, reason: &str) -> crate::error::Error {
        invalid_data(format!("Invalid JSON at byte {}: {reason}.", self.position))
    }

    fn peek(&self) -> Option<u8> {
        self.text.get(self.position).copied()
    }

    fn peek_at(&self, offset: usize) -> Option<u8> {
        self.text.get(self.position + offset).copied()
    }

    fn skip_whitespace(&mut self) {
        while self.peek().is_some_and(scan::is_whitespace) {
            self.position += 1;
        }
    }

    fn expect_literal(&mut self, literal: &[u8], value: Json) -> Result<Json> {
        if self.text[self.position..].starts_with(literal) {
            self.position += literal.len();
            Ok(value)
        } else {
            Err(self.error("unknown literal"))
        }
    }

    fn nested(&mut self, container: fn(&mut Self) -> Result<Json>) -> Result<Json> {
        if self.depth == MAX_NESTING_DEPTH {
            return Err(self.error(&format!("nesting is deeper than {MAX_NESTING_DEPTH}")));
        }
        self.depth += 1;
        let parsed = container(self);
        self.depth -= 1;
        parsed
    }

    fn value(&mut self) -> Result<Json> {
        let Some(first) = self.peek() else {
            return Err(self.error("unexpected end"));
        };
        match scan::value_start(first) {
            ValueStart::Object => self.nested(Self::object),
            ValueStart::Array => self.nested(Self::array),
            ValueStart::String => Ok(Json::String(self.string()?)),
            ValueStart::True => self.expect_literal(b"true", Json::Bool(true)),
            ValueStart::False => self.expect_literal(b"false", Json::Bool(false)),
            ValueStart::Null => self.expect_literal(b"null", Json::Null),
            ValueStart::Number => self.number(),
            ValueStart::Invalid => Err(self.error("unexpected character")),
        }
    }

    fn object(&mut self) -> Result<Json> {
        self.position += 1;
        let mut properties = Vec::new();
        self.skip_whitespace();
        if self.peek() == Some(b'}') {
            self.position += 1;
            return Ok(Json::Object(properties));
        }
        loop {
            self.skip_whitespace();
            if self.peek() != Some(b'"') {
                return Err(self.error("expected a property name"));
            }
            let name = self.string()?;
            self.skip_whitespace();
            if self.peek() != Some(b':') {
                return Err(self.error("expected ':'"));
            }
            self.position += 1;
            self.skip_whitespace();
            properties.push((name, self.value()?));
            self.skip_whitespace();
            match self.peek() {
                Some(b',') => self.position += 1,
                Some(b'}') => {
                    self.position += 1;
                    return Ok(Json::Object(properties));
                }
                _ => return Err(self.error("expected ',' or '}'")),
            }
        }
    }

    fn array(&mut self) -> Result<Json> {
        self.position += 1;
        let mut items = Vec::new();
        self.skip_whitespace();
        if self.peek() == Some(b']') {
            self.position += 1;
            return Ok(Json::Array(items));
        }
        loop {
            self.skip_whitespace();
            items.push(self.value()?);
            self.skip_whitespace();
            match self.peek() {
                Some(b',') => self.position += 1,
                Some(b']') => {
                    self.position += 1;
                    return Ok(Json::Array(items));
                }
                _ => return Err(self.error("expected ',' or ']'")),
            }
        }
    }

    fn number(&mut self) -> Result<Json> {
        let start = self.position;
        if self.peek() == Some(b'-') {
            self.position += 1;
        }
        match self.peek() {
            Some(b'0') => self.position += 1,
            Some(b'1'..=b'9') => self.digits(),
            _ => return Err(self.error("expected a digit")),
        }
        if self.peek() == Some(b'.') {
            self.position += 1;
            self.require_digits()?;
        }
        if matches!(self.peek(), Some(b'e' | b'E')) {
            self.position += 1;
            if matches!(self.peek(), Some(b'+' | b'-')) {
                self.position += 1;
            }
            self.require_digits()?;
        }
        let text =
            std::str::from_utf8(&self.text[start..self.position]).expect("number text is ASCII");
        Ok(Json::Number(text.to_owned()))
    }

    fn digits(&mut self) {
        while self.peek().is_some_and(scan::is_digit) {
            self.position += 1;
        }
    }

    fn require_digits(&mut self) -> Result<()> {
        if !self.peek().is_some_and(scan::is_digit) {
            return Err(self.error("expected a digit"));
        }
        self.digits();
        Ok(())
    }

    fn string(&mut self) -> Result<String> {
        self.position += 1;
        let run = scan::plain_string_run(&self.text[self.position..]);
        if self.peek_at(run) == Some(b'"') {
            let plain = &self.text[self.position..self.position + run];
            self.position += run + 1;
            return std::str::from_utf8(plain)
                .map(str::to_owned)
                .map_err(|_| self.error("string is not valid UTF-8"));
        }
        let mut bytes = Vec::with_capacity(run + 16);
        loop {
            let run = scan::plain_string_run(&self.text[self.position..]);
            bytes.extend_from_slice(&self.text[self.position..self.position + run]);
            self.position += run;
            let Some(current) = self.peek() else {
                return Err(self.error("unterminated string"));
            };
            self.position += 1;
            match current {
                b'"' => break,
                b'\\' => self.escape(&mut bytes)?,
                control if control < 0x20 => {
                    return Err(self.error("control character in a string"))
                }
                other => bytes.push(other),
            }
        }
        String::from_utf8(bytes).map_err(|_| self.error("string is not valid UTF-8"))
    }

    fn escape(&mut self, bytes: &mut Vec<u8>) -> Result<()> {
        let Some(kind) = self.peek() else {
            return Err(self.error("unterminated escape"));
        };
        self.position += 1;
        if kind == b'u' {
            let character = self.unicode_escape()?;
            let mut buffer = [0u8; 4];
            bytes.extend_from_slice(character.encode_utf8(&mut buffer).as_bytes());
            return Ok(());
        }
        bytes.push(scan::escaped_byte(kind).ok_or_else(|| self.error("unknown escape"))?);
        Ok(())
    }

    fn unicode_escape(&mut self) -> Result<char> {
        let first = self.hex4()?;
        if (0xD800..0xDC00).contains(&first) {
            if self.text[self.position..].starts_with(b"\\u") {
                self.position += 2;
                let second = self.hex4()?;
                if (0xDC00..0xE000).contains(&second) {
                    let combined = 0x10000 + ((first - 0xD800) << 10) + (second - 0xDC00);
                    return char::from_u32(combined)
                        .ok_or_else(|| self.error("invalid surrogate pair"));
                }
            }
            return Err(self.error("lone surrogate"));
        }
        char::from_u32(first).ok_or_else(|| self.error("lone surrogate"))
    }

    fn hex4(&mut self) -> Result<u32> {
        let digits = self
            .text
            .get(self.position..self.position + 4)
            .ok_or_else(|| self.error("short \\u escape"))?;
        let value = digits.iter().try_fold(0u32, |value, &digit| {
            scan::hex_digit_value(digit).map(|nibble| value << 4 | nibble)
        });
        let value = value.ok_or_else(|| self.error("bad \\u escape"))?;
        self.position += 4;
        Ok(value)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keeps_order_number_text_and_takes_the_last_duplicate() {
        let parsed = Json::parse(
            br#"{"b": 18446744073709551615, "a": [1.50, "x\u00fc\ud83d\udd11"], "b": 2}"#,
        )
        .unwrap();
        assert_eq!(Some(&Json::Number("2".into())), parsed.get("b"));
        let Json::Object(properties) = &parsed else {
            panic!()
        };
        assert_eq!(
            vec!["b", "a", "b"],
            properties
                .iter()
                .map(|(name, _)| name.as_str())
                .collect::<Vec<_>>()
        );
        assert_eq!(
            Json::Array(vec![
                Json::Number("1.50".into()),
                Json::string("x\u{fc}\u{1F511}")
            ]),
            properties[1].1
        );
    }

    #[test]
    fn refuses_what_system_text_json_refuses() {
        for bad in [
            &b"{\"a\":1,}"[..],
            b"[01]",
            b"[1.]",
            b"{'a':1}",
            b"[1] x",
            b"\"\\ud800\"",
            b"\xEF\xBB\xBF{}",
        ] {
            assert!(
                Json::parse(bad).is_err(),
                "{}",
                String::from_utf8_lossy(bad)
            );
        }
    }

    #[test]
    fn refuses_nesting_past_the_depth_bound() {
        crate::testing::with_deep_stack(|| {
            let nested = |levels: usize| format!("{}{}", "[".repeat(levels), "]".repeat(levels));
            assert!(Json::parse(nested(MAX_NESTING_DEPTH).as_bytes()).is_ok());
            assert!(Json::parse(nested(MAX_NESTING_DEPTH + 1).as_bytes()).is_err());
            assert!(Json::parse(nested(1_000_000).as_bytes()).is_err());
        });
    }

    #[test]
    fn written_text_parses_back() {
        let value = Json::Object(vec![
            ("text".into(), Json::string("tab\t\"quote\"\u{1}")),
            ("empty".into(), Json::Array(vec![])),
            ("float".into(), Json::float32(0.1).unwrap()),
        ]);
        assert_eq!(value, Json::parse(value.to_text(true).as_bytes()).unwrap());
        assert_eq!(
            r#"{"text":"tab\t\"quote\"\u0001","empty":[],"float":0.1}"#,
            value.to_text(false)
        );
    }
}
