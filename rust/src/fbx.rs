// The node tree of an FBX file, binary or ASCII, as Assimp's FBX tokenizers read it (code/AssetLib/FBX/FBXBinaryTokenizer.cpp
// and FBXTokenizer.cpp). Nothing is interpreted: objects, connections and properties are left to the caller.
use std::io::Read;
use std::path::Path;

use flate2::read::ZlibDecoder;

use crate::error::{invalid_data, Result};

const BINARY_MAGIC: &[u8] = b"Kaydara FBX Binary  \0";
const MAGIC_LENGTH: usize = 23;
const HEADER_LENGTH: usize = MAGIC_LENGTH + 4;
const WIDE_RECORDS_FROM: i32 = 7500;
const MAXIMUM_DEPTH: usize = 256;
const RAW_ENCODING: u32 = 0;
const DEFLATE_ENCODING: u32 = 1;
// The most bytes one array may claim, so a hostile count is refused before anything is allocated.
const MAXIMUM_ARRAY_BYTES: u64 = 0x7FFF_FFC7;
// Deflate cannot expand data by more than 1032 to 1, so a count beyond that is refused before its buffer is made.
const MAXIMUM_DEFLATE_RATIO: u64 = 1032;
const DEFLATE_SLACK: u64 = 64;

// Binary documents keep the type each property was written with. ASCII documents carry no types, so an integer is Long,
// any other number Double, quoted or bare text String, and an array LongArray or DoubleArray.
#[derive(Clone, Debug, PartialEq)]
pub enum FbxProperty {
    Short(i16),
    Bool(bool),
    Int(i32),
    Float(f32),
    Double(f64),
    Long(i64),
    String(String),
    Raw(Vec<u8>),
    FloatArray(Vec<f32>),
    DoubleArray(Vec<f64>),
    LongArray(Vec<i64>),
    IntArray(Vec<i32>),
    BoolArray(Vec<bool>),
}

impl FbxProperty {
    // The FBX type code: Y C I F D L S R, or f d l i b for arrays.
    pub fn type_code(&self) -> char {
        match self {
            FbxProperty::Short(_) => 'Y',
            FbxProperty::Bool(_) => 'C',
            FbxProperty::Int(_) => 'I',
            FbxProperty::Float(_) => 'F',
            FbxProperty::Double(_) => 'D',
            FbxProperty::Long(_) => 'L',
            FbxProperty::String(_) => 'S',
            FbxProperty::Raw(_) => 'R',
            FbxProperty::FloatArray(_) => 'f',
            FbxProperty::DoubleArray(_) => 'd',
            FbxProperty::LongArray(_) => 'l',
            FbxProperty::IntArray(_) => 'i',
            FbxProperty::BoolArray(_) => 'b',
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct FbxNode {
    pub name: String,
    pub properties: Vec<FbxProperty>,
    pub children: Vec<FbxNode>,
}

impl FbxNode {
    pub fn child(&self, name: &str) -> Option<&FbxNode> {
        self.children.iter().find(|child| child.name == name)
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct FbxDocument {
    pub is_binary: bool,
    // The binary header's version; for ASCII, FBXHeaderExtension/FBXVersion, or 0 when the file has none.
    pub version: i32,
    pub nodes: Vec<FbxNode>,
}

impl FbxDocument {
    pub fn node(&self, name: &str) -> Option<&FbxNode> {
        self.nodes.iter().find(|node| node.name == name)
    }

    pub fn read_file(path: impl AsRef<Path>) -> Result<FbxDocument> {
        FbxDocument::read(&std::fs::read(path)?)
    }

    pub fn read(data: &[u8]) -> Result<FbxDocument> {
        if data.starts_with(BINARY_MAGIC) {
            return BinaryTokenizer { data, wide: false }.document();
        }
        if data.starts_with(b"Kaydara") {
            return Err(invalid_data(
                "The file starts like a binary FBX but its header is not 'Kaydara FBX Binary  '.",
            ));
        }
        let text = std::str::from_utf8(data)
            .map_err(|error| invalid_data(format!("An ASCII FBX is not UTF-8: {error}.")))?;
        let nodes = AsciiTokenizer { text, position: 0 }.document()?;
        let version = ascii_version(&nodes);
        Ok(FbxDocument {
            is_binary: false,
            version,
            nodes,
        })
    }
}

fn ascii_version(nodes: &[FbxNode]) -> i32 {
    let version = nodes
        .iter()
        .find(|node| node.name == "FBXHeaderExtension")
        .and_then(|header| header.child("FBXVersion"))
        .and_then(|version| version.properties.first());
    match version {
        Some(FbxProperty::Long(value)) => i32::try_from(*value)
            .ok()
            .filter(|value| *value >= 0)
            .unwrap_or(0),
        _ => 0,
    }
}

fn utf8(bytes: &[u8], what: &str) -> Result<String> {
    String::from_utf8(bytes.to_vec())
        .map_err(|error| invalid_data(format!("{what} is not UTF-8: {error}.")))
}

struct BinaryTokenizer<'data> {
    data: &'data [u8],
    wide: bool,
}

impl BinaryTokenizer<'_> {
    fn document(mut self) -> Result<FbxDocument> {
        let data = self.data;
        if data.len() < HEADER_LENGTH
            || data[MAGIC_LENGTH - 2] != 0x1A
            || data[MAGIC_LENGTH - 1] != 0
        {
            return Err(invalid_data("The binary FBX header is cut short."));
        }
        let version = i32::from_le_bytes(data[MAGIC_LENGTH..HEADER_LENGTH].try_into().unwrap());
        self.wide = version >= WIDE_RECORDS_FROM;
        let mut nodes = Vec::new();
        let mut offset = HEADER_LENGTH as u64;
        while let Some(node) = self.record(&mut offset, data.len() as u64, 0)? {
            nodes.push(node);
        }
        Ok(FbxDocument {
            is_binary: true,
            version,
            nodes,
        })
    }

    fn require(&self, offset: u64, length: u64, limit: u64, what: &str) -> Result<()> {
        match offset.checked_add(length) {
            Some(end) if end <= limit => Ok(()),
            _ => Err(invalid_data(format!(
                "{what} at {offset} needs {length} bytes, past {limit}."
            ))),
        }
    }

    fn slice(&self, offset: u64, length: u64) -> &[u8] {
        &self.data[offset as usize..(offset + length) as usize]
    }

    fn count(&self, at: u64) -> u64 {
        if self.wide {
            u64::from_le_bytes(self.slice(at, 8).try_into().unwrap())
        } else {
            u64::from(u32::from_le_bytes(self.slice(at, 4).try_into().unwrap()))
        }
    }

    // None at the zero record that ends a list, or at the end of the file for the top level of a file with no footer.
    fn record(&self, offset: &mut u64, limit: u64, depth: usize) -> Result<Option<FbxNode>> {
        if depth == 0 && *offset == self.data.len() as u64 {
            return Ok(None);
        }
        if depth > MAXIMUM_DEPTH {
            return Err(invalid_data(format!(
                "Nodes nest deeper than {MAXIMUM_DEPTH}."
            )));
        }
        let count_size = if self.wide { 8 } else { 4 };
        self.require(*offset, 3 * count_size + 1, limit, "a node record")?;
        let end = self.count(*offset);
        let property_count = self.count(*offset + count_size);
        let property_length = self.count(*offset + 2 * count_size);
        let name_length = u64::from(self.data[(*offset + 3 * count_size) as usize]);
        *offset += 3 * count_size + 1;
        if end == 0 && property_count == 0 && property_length == 0 && name_length == 0 {
            return Ok(None);
        }
        if end < *offset || end > limit {
            return Err(invalid_data(format!(
                "A node ends at {end}, outside {offset}..{limit}."
            )));
        }
        self.require(*offset, name_length, end, "a node name")?;
        let name = utf8(self.slice(*offset, name_length), "A node name")?;
        *offset += name_length;
        let properties_end = offset
            .checked_add(property_length)
            .filter(|properties_end| *properties_end <= end)
            .ok_or_else(|| {
                invalid_data(format!(
                    "Node '{name}' has {property_length} bytes of properties, past its end."
                ))
            })?;
        let mut properties = Vec::new();
        for _ in 0..property_count {
            properties.push(self.property(offset, properties_end, &name)?);
        }
        if *offset != properties_end {
            return Err(invalid_data(format!(
                "Node '{name}' says {property_length} bytes of properties but they take a different length."
            )));
        }
        let mut children = Vec::new();
        while *offset < end {
            match self.record(offset, end, depth + 1)? {
                Some(child) => children.push(child),
                None => break,
            }
        }
        if *offset != end {
            return Err(invalid_data(format!(
                "Node '{name}' says it ends at {end} but its children end at {offset}."
            )));
        }
        Ok(Some(FbxNode {
            name,
            properties,
            children,
        }))
    }

    fn scalar<const SIZE: usize>(
        &self,
        offset: &mut u64,
        limit: u64,
        what: &str,
    ) -> Result<[u8; SIZE]> {
        self.require(*offset, SIZE as u64, limit, what)?;
        let bytes = self.slice(*offset, SIZE as u64).try_into().unwrap();
        *offset += SIZE as u64;
        Ok(bytes)
    }

    fn property(&self, offset: &mut u64, limit: u64, node: &str) -> Result<FbxProperty> {
        let [code] = self.scalar::<1>(offset, limit, &format!("a property of '{node}'"))?;
        Ok(match code {
            b'Y' => FbxProperty::Short(i16::from_le_bytes(self.scalar(offset, limit, "a short")?)),
            b'C' => FbxProperty::Bool(self.scalar::<1>(offset, limit, "a bool")?[0] != 0),
            b'I' => FbxProperty::Int(i32::from_le_bytes(self.scalar(offset, limit, "an int")?)),
            b'F' => FbxProperty::Float(f32::from_le_bytes(self.scalar(offset, limit, "a float")?)),
            b'D' => {
                FbxProperty::Double(f64::from_le_bytes(self.scalar(offset, limit, "a double")?))
            }
            b'L' => FbxProperty::Long(i64::from_le_bytes(self.scalar(offset, limit, "a long")?)),
            b'S' | b'R' => {
                let length = u64::from(u32::from_le_bytes(self.scalar(offset, limit, "a length")?));
                self.require(
                    *offset,
                    length,
                    limit,
                    if code == b'S' {
                        "a string"
                    } else {
                        "raw bytes"
                    },
                )?;
                let bytes = self.slice(*offset, length);
                *offset += length;
                if code == b'S' {
                    FbxProperty::String(utf8(bytes, &format!("A string of '{node}'"))?)
                } else {
                    FbxProperty::Raw(bytes.to_vec())
                }
            }
            b'f' => FbxProperty::FloatArray(self.array::<f32, 4>(offset, limit, |chunk| {
                f32::from_le_bytes(chunk.try_into().unwrap())
            })?),
            b'd' => FbxProperty::DoubleArray(self.array::<f64, 8>(offset, limit, |chunk| {
                f64::from_le_bytes(chunk.try_into().unwrap())
            })?),
            b'l' => FbxProperty::LongArray(self.array::<i64, 8>(offset, limit, |chunk| {
                i64::from_le_bytes(chunk.try_into().unwrap())
            })?),
            b'i' => FbxProperty::IntArray(self.array::<i32, 4>(offset, limit, |chunk| {
                i32::from_le_bytes(chunk.try_into().unwrap())
            })?),
            b'b' => {
                FbxProperty::BoolArray(self.array::<bool, 1>(offset, limit, |chunk| chunk[0] != 0)?)
            }
            other => {
                return Err(invalid_data(format!(
                    "Node '{node}' has a property of unknown type '{}' (0x{other:02X}).",
                    char::from(other)
                )))
            }
        })
    }

    fn array<T, const SIZE: usize>(
        &self,
        offset: &mut u64,
        limit: u64,
        convert: impl Fn(&[u8]) -> T,
    ) -> Result<Vec<T>> {
        let header: [u8; 12] = self.scalar(offset, limit, "an array header")?;
        let count = u64::from(u32::from_le_bytes(header[0..4].try_into().unwrap()));
        let encoding = u32::from_le_bytes(header[4..8].try_into().unwrap());
        let stored = u64::from(u32::from_le_bytes(header[8..12].try_into().unwrap()));
        self.require(*offset, stored, limit, "array data")?;
        let expected = count * SIZE as u64;
        if expected > MAXIMUM_ARRAY_BYTES {
            return Err(invalid_data(format!(
                "An array of {count} elements is larger than {MAXIMUM_ARRAY_BYTES} bytes."
            )));
        }
        let payload = self.slice(*offset, stored);
        let raw = match encoding {
            RAW_ENCODING => payload.to_vec(),
            DEFLATE_ENCODING => {
                if expected > stored * MAXIMUM_DEFLATE_RATIO + DEFLATE_SLACK {
                    return Err(invalid_data(format!(
                        "An array claims {count} elements from {stored} compressed bytes, more than deflate can hold."
                    )));
                }
                inflate(payload, expected)?
            }
            other => {
                return Err(invalid_data(format!(
                    "An array has unknown encoding {other}."
                )))
            }
        };
        if raw.len() as u64 != expected {
            return Err(invalid_data(format!(
                "An array says {count} elements ({expected} bytes) but holds {} bytes.",
                raw.len()
            )));
        }
        *offset += stored;
        Ok(raw.chunks_exact(SIZE).map(convert).collect())
    }
}

// At most one byte past what the count promises is read, so a mismatch is seen without inflating a bomb.
fn inflate(payload: &[u8], expected: u64) -> Result<Vec<u8>> {
    let mut output = Vec::new();
    ZlibDecoder::new(payload)
        .take(expected + 1)
        .read_to_end(&mut output)
        .map_err(|error| invalid_data(format!("An array's zlib data is corrupt: {error}.")))?;
    Ok(output)
}

// Assimp's ASCII tokenizer: ';' starts a comment to the end of the line, text in double quotes has no escapes, and
// ',' ':' '{' '}' '*' separate tokens. A property list ends at a line break that does not follow a comma.
struct AsciiTokenizer<'text> {
    text: &'text str,
    position: usize,
}

impl<'text> AsciiTokenizer<'text> {
    fn document(mut self) -> Result<Vec<FbxNode>> {
        let nodes = self.nodes(0)?;
        self.skip_blank(true);
        if let Some(current) = self.peek() {
            return Err(self.error(&format!("unexpected '{current}'")));
        }
        Ok(nodes)
    }

    fn nodes(&mut self, depth: usize) -> Result<Vec<FbxNode>> {
        if depth > MAXIMUM_DEPTH {
            return Err(self.error(&format!("nodes nest deeper than {MAXIMUM_DEPTH}")));
        }
        let mut nodes = Vec::new();
        loop {
            self.skip_blank(true);
            if matches!(self.peek(), None | Some('}')) {
                return Ok(nodes);
            }
            nodes.push(self.node(depth)?);
        }
    }

    fn node(&mut self, depth: usize) -> Result<FbxNode> {
        let name = self.word().to_owned();
        if name.is_empty() {
            return Err(self.error("a node name was expected"));
        }
        self.skip_blank(false);
        self.expect(':')?;
        let mut node = FbxNode {
            name,
            properties: Vec::new(),
            children: Vec::new(),
        };
        self.skip_blank(false);
        if self.peek() == Some('*') {
            node.properties.push(self.array()?);
            return Ok(node);
        }
        while !matches!(self.peek(), None | Some('{' | '\n' | '\r' | '}')) {
            node.properties.push(self.value()?);
            self.skip_blank(false);
            if self.peek() != Some(',') {
                break;
            }
            self.position += 1;
            self.skip_blank(true);
        }
        self.skip_blank(false);
        if self.peek() == Some('{') {
            self.position += 1;
            node.children = self.nodes(depth + 1)?;
            self.skip_blank(true);
            self.expect('}')?;
        }
        Ok(node)
    }

    fn array(&mut self) -> Result<FbxProperty> {
        self.expect('*')?;
        let count_text = self.word();
        if count_text.is_empty() || !count_text.bytes().all(|byte| byte.is_ascii_digit()) {
            return Err(self.error(&format!("'{count_text}' is not an array length")));
        }
        let count: usize = count_text
            .parse()
            .map_err(|_| self.error(&format!("'{count_text}' is not an array length")))?;
        self.skip_blank(true);
        self.expect('{')?;
        self.skip_blank(true);
        let mut numbers = Vec::new();
        if self.peek() != Some('}') {
            if self.word() != "a" {
                return Err(self.error("an array's values start with 'a:'"));
            }
            self.skip_blank(false);
            self.expect(':')?;
            self.skip_blank(true);
            while self.peek() != Some('}') {
                if self.peek().is_none() {
                    return Err(self.error("an array is not closed"));
                }
                numbers.push(self.word());
                self.skip_blank(true);
                if self.peek() == Some(',') {
                    self.position += 1;
                    self.skip_blank(true);
                }
            }
        }
        self.expect('}')?;
        if numbers.len() != count {
            return Err(self.error(&format!(
                "an array says {count} values but holds {}",
                numbers.len()
            )));
        }
        if numbers.iter().all(|number| is_integer(number)) {
            let values = numbers
                .iter()
                .map(|number| self.integer(number))
                .collect::<Result<Vec<i64>>>()?;
            return Ok(FbxProperty::LongArray(values));
        }
        let values = numbers
            .iter()
            .map(|number| self.double(number))
            .collect::<Result<Vec<f64>>>()?;
        Ok(FbxProperty::DoubleArray(values))
    }

    fn value(&mut self) -> Result<FbxProperty> {
        if self.peek() == Some('"') {
            let start = self.position + 1;
            let close = self.text[start..]
                .find('"')
                .ok_or_else(|| self.error("a string is not closed"))?;
            self.position = start + close + 1;
            return Ok(FbxProperty::String(
                self.text[start..start + close].to_owned(),
            ));
        }
        let word = self.word();
        if word.is_empty() {
            return Err(self.error("a property value was expected"));
        }
        if is_integer(word) {
            return Ok(FbxProperty::Long(self.integer(word)?));
        }
        if is_decimal(word) {
            return Ok(FbxProperty::Double(self.double(word)?));
        }
        Ok(FbxProperty::String(word.to_owned()))
    }

    fn integer(&self, word: &str) -> Result<i64> {
        word.parse()
            .map_err(|_| self.error(&format!("'{word}' is out of range")))
    }

    fn double(&self, word: &str) -> Result<f64> {
        if !is_decimal(word) {
            return Err(self.error(&format!("'{word}' is not a number")));
        }
        word.parse()
            .map_err(|_| self.error(&format!("'{word}' is not a number")))
    }

    fn word(&mut self) -> &'text str {
        let start = self.position;
        while let Some(current) = self.peek() {
            if current.is_whitespace() || ",:{}*;\"".contains(current) {
                break;
            }
            self.position += current.len_utf8();
        }
        &self.text[start..self.position]
    }

    fn peek(&self) -> Option<char> {
        self.text[self.position..].chars().next()
    }

    fn expect(&mut self, expected: char) -> Result<()> {
        if self.peek() != Some(expected) {
            return Err(self.error(&format!("'{expected}' was expected")));
        }
        self.position += 1;
        Ok(())
    }

    fn skip_blank(&mut self, cross_lines: bool) {
        while let Some(current) = self.peek() {
            if current == ';' {
                while !matches!(self.peek(), None | Some('\n')) {
                    self.position += self.peek().map_or(1, char::len_utf8);
                }
            } else if current == ' '
                || current == '\t'
                || (cross_lines && (current == '\n' || current == '\r'))
            {
                self.position += 1;
            } else {
                return;
            }
        }
    }

    fn error(&self, message: &str) -> crate::error::Error {
        let line = 1 + self.text[..self.position.min(self.text.len())]
            .matches('\n')
            .count();
        invalid_data(format!("ASCII FBX line {line}: {message}."))
    }
}

fn is_integer(word: &str) -> bool {
    let digits = word.strip_prefix(['-', '+']).unwrap_or(word);
    !digits.is_empty() && digits.bytes().all(|byte| byte.is_ascii_digit())
}

// An optional sign, digits with at most one point, and an optional exponent: no NaN, Infinity or separators.
fn is_decimal(word: &str) -> bool {
    let body = word.strip_prefix(['-', '+']).unwrap_or(word);
    let (mantissa, exponent) = match body.find(['e', 'E']) {
        Some(at) => (&body[..at], Some(&body[at + 1..])),
        None => (body, None),
    };
    let digits: String = match mantissa.find('.') {
        Some(point) => format!("{}{}", &mantissa[..point], &mantissa[point + 1..]),
        None => mantissa.to_owned(),
    };
    if digits.is_empty() || !digits.bytes().all(|byte| byte.is_ascii_digit()) {
        return false;
    }
    match exponent {
        None => true,
        Some(exponent) => {
            let exponent_digits = exponent.strip_prefix(['-', '+']).unwrap_or(exponent);
            !exponent_digits.is_empty() && exponent_digits.bytes().all(|byte| byte.is_ascii_digit())
        }
    }
}
