use std::fmt;
use std::io::{self, Write as _};

use crate::datatrees::{DataTreeDictionary, DataTreeNode, UtcDateTime};
use crate::error::{invalid_data, Error, Result};
use crate::json::{read_document, write_container, write_name, write_string, Build, Chunks, Json};

const INT32_TAG: &str = "$int32";
const DATE_TAG: &str = "$date";
const BINARY_TAG: &str = "$binary";
const DOUBLE_TAG: &str = "$double";

pub fn parse(utf8_json: &[u8]) -> Result<DataTreeNode> {
    read_document(utf8_json, &mut SyntaxCheck)?;
    read_document(utf8_json, &mut Tree).map_err(|error| placed(error, utf8_json))
}

// Names where the refused value sits, read again once the tree has failed.
fn placed(error: Error, utf8_json: &[u8]) -> Error {
    match Json::parse(utf8_json)
        .ok()
        .and_then(|json| failing_path(&json, "$"))
    {
        Some(path) => error.within(path),
        None => error,
    }
}

fn is_tag(name: &str) -> bool {
    matches!(name, INT32_TAG | DATE_TAG | BINARY_TAG | DOUBLE_TAG)
}

fn failing_path(json: &Json, path: &str) -> Option<String> {
    match json {
        Json::Number(text) => Tree.number(text).is_err().then(|| path.to_owned()),
        Json::Array(items) => items
            .iter()
            .enumerate()
            .find_map(|(index, child)| failing_path(child, &format!("{path}[{index}]"))),
        Json::Object(members) => match &members[..] {
            [(tag, content)] if is_tag(tag) => {
                let node = match content {
                    Json::String(text) => Ok(DataTreeNode::String(text.clone())),
                    Json::Number(text) => Tree.number(text),
                    Json::Bool(flag) => Ok(DataTreeNode::Bool(*flag)),
                    Json::Null => Ok(DataTreeNode::Null),
                    Json::Array(_) => Ok(DataTreeNode::List(Vec::new())),
                    Json::Object(_) => Ok(DataTreeNode::Dictionary(DataTreeDictionary::new())),
                };
                node.and_then(|node| from_tag(tag, node))
                    .is_err()
                    .then(|| path.to_owned())
            }
            _ => members
                .iter()
                .find_map(|(key, child)| failing_path(child, &format!("{path}.{key}"))),
        },
        _ => None,
    }
}

// What parse gives, holding a small part of the text at a time.
pub fn read<R: io::Read + io::Seek>(input: R) -> Result<DataTreeNode> {
    read_chunked(input, CHUNK_BYTES)
}

const CHUNK_BYTES: usize = 1 << 16;

// Twice over the input, so a syntax error is reported before a value the tree cannot take.
fn read_chunked<R: io::Read + io::Seek>(mut input: R, chunk: usize) -> Result<DataTreeNode> {
    let start = input.stream_position()?;
    read_document(Chunks::new(&mut input, chunk), &mut SyntaxCheck)?;
    input.seek(io::SeekFrom::Start(start))?;
    let tree = read_document(Chunks::new(&mut input, chunk), &mut Tree);
    let Err(error) = tree else {
        return tree;
    };
    input.seek(io::SeekFrom::Start(start))?;
    let mut text = Vec::new();
    input.read_to_end(&mut text)?;
    Err(placed(error, &text))
}

struct SyntaxCheck;

impl Build for SyntaxCheck {
    type Value = ();
    type Object = ();
    type Array = ();

    fn string(&mut self, _text: String) -> Result<()> {
        Ok(())
    }

    fn number(&mut self, _text: &str) -> Result<()> {
        Ok(())
    }

    fn boolean(&mut self, _flag: bool) -> Result<()> {
        Ok(())
    }

    fn null(&mut self) -> Result<()> {
        Ok(())
    }

    fn property(&mut self, _object: &mut (), _name: String, _value: ()) -> Result<()> {
        Ok(())
    }

    fn item(&mut self, _array: &mut (), _value: ()) -> Result<()> {
        Ok(())
    }

    fn object(&mut self, _object: ()) -> Result<()> {
        Ok(())
    }

    fn array(&mut self, _array: ()) -> Result<()> {
        Ok(())
    }
}

#[derive(Default)]
struct PendingObject {
    dictionary: DataTreeDictionary,
    // A lone tag name's value, a tagged value if the object ends here.
    held: Option<(String, DataTreeNode)>,
    properties: usize,
}

struct Tree;

impl Build for Tree {
    type Value = DataTreeNode;
    type Object = PendingObject;
    type Array = Vec<DataTreeNode>;

    fn string(&mut self, text: String) -> Result<DataTreeNode> {
        Ok(DataTreeNode::String(text))
    }

    fn number(&mut self, text: &str) -> Result<DataTreeNode> {
        Ok(if text.contains(['.', 'e', 'E']) {
            DataTreeNode::Double(parse_finite_double(text)?)
        } else {
            DataTreeNode::Int64(
                text.parse()
                    .map_err(|_| invalid_data(format!("{text} does not fit a 64-bit integer.")))?,
            )
        })
    }

    fn boolean(&mut self, flag: bool) -> Result<DataTreeNode> {
        Ok(DataTreeNode::Bool(flag))
    }

    fn null(&mut self) -> Result<DataTreeNode> {
        Ok(DataTreeNode::Null)
    }

    fn property(
        &mut self,
        object: &mut PendingObject,
        name: String,
        value: DataTreeNode,
    ) -> Result<()> {
        if let Some((tag, first)) = object.held.take() {
            object.dictionary.add(tag, first)?;
        }
        object.properties += 1;
        if is_tag(&name) && object.properties == 1 {
            object.held = Some((name, value));
            return Ok(());
        }
        object.dictionary.add(name, value)
    }

    fn item(&mut self, array: &mut Vec<DataTreeNode>, value: DataTreeNode) -> Result<()> {
        array.push(value);
        Ok(())
    }

    fn object(&mut self, object: PendingObject) -> Result<DataTreeNode> {
        match object.held {
            Some((tag, value)) => from_tag(&tag, value),
            None => Ok(DataTreeNode::Dictionary(object.dictionary)),
        }
    }

    fn array(&mut self, array: Vec<DataTreeNode>) -> Result<DataTreeNode> {
        Ok(DataTreeNode::List(array))
    }
}

pub fn to_json(node: &DataTreeNode) -> Json {
    match node {
        DataTreeNode::Dictionary(dictionary) => dictionary_to_json(dictionary),
        DataTreeNode::List(list) => Json::Array(list.iter().map(to_json).collect()),
        DataTreeNode::Null => Json::Null,
        DataTreeNode::Bool(flag) => Json::Bool(*flag),
        DataTreeNode::Int32(integer) => tagged(INT32_TAG, Json::integer(*integer)),
        DataTreeNode::Int64(integer) => Json::integer(*integer),
        DataTreeNode::Double(number) if number.is_finite() => Json::Number(format!("{number:?}")),
        DataTreeNode::Double(number) => tagged(DOUBLE_TAG, Json::string(non_finite_name(*number))),
        DataTreeNode::String(text) => Json::string(text.as_str()),
        DataTreeNode::DateTime(time) => tagged(DATE_TAG, Json::string(time.to_string())),
        DataTreeNode::Binary(bytes) => {
            tagged(BINARY_TAG, Json::string(crate::base64::encode(bytes)))
        }
    }
}

pub fn dictionary_to_json(dictionary: &DataTreeDictionary) -> Json {
    Json::Object(
        dictionary
            .children
            .iter()
            .map(|(key, child)| (key.clone(), to_json(child)))
            .collect(),
    )
}

pub fn to_text(node: &DataTreeNode, indented: bool) -> String {
    let mut output = String::new();
    write_node(&mut output, node, indented, 0).expect("writing to a String does not fail");
    output
}

// The text to_text gives, written as it is made.
pub fn write<W: io::Write>(output: W, node: &DataTreeNode, indented: bool) -> Result<()> {
    require_canonical_nans(node, "$")?;
    write_through(output, |text| write_node(text, node, indented, 0))
}

pub fn write_dictionary<W: io::Write>(
    output: W,
    dictionary: &DataTreeDictionary,
    indented: bool,
) -> Result<()> {
    for (key, child) in dictionary.children.iter() {
        require_canonical_nans(child, &format!("$.{key}"))?;
    }
    write_through(output, |text| write_members(text, dictionary, indented, 0))
}

fn require_canonical_nans(node: &DataTreeNode, path: &str) -> Result<()> {
    match node {
        DataTreeNode::Dictionary(dictionary) => {
            dictionary.children.iter().try_for_each(|(key, child)| {
                require_canonical_nans(child, &format!("{path}.{key}"))
            })
        }
        DataTreeNode::List(list) => list.iter().enumerate().try_for_each(|(index, child)| {
            require_canonical_nans(child, &format!("{path}[{index}]"))
        }),
        DataTreeNode::Double(number) if number.is_nan() && number.to_bits() != DOTNET_NAN => {
            Err(invalid_data(format!(
                "{path}: typed JSON holds no NaN but the engine's FFF8000000000000, and this one has the bits {:016X}.",
                number.to_bits()
            )))
        }
        _ => Ok(()),
    }
}

struct TextSink<W> {
    output: W,
    failure: Option<io::Error>,
}

impl<W: io::Write> fmt::Write for TextSink<W> {
    fn write_str(&mut self, text: &str) -> fmt::Result {
        self.output.write_all(text.as_bytes()).map_err(|error| {
            self.failure = Some(error);
            fmt::Error
        })
    }
}

fn write_through<W: io::Write>(
    output: W,
    write_text: impl FnOnce(&mut TextSink<io::BufWriter<W>>) -> fmt::Result,
) -> Result<()> {
    let mut sink = TextSink {
        output: io::BufWriter::new(output),
        failure: None,
    };
    if write_text(&mut sink).is_err() {
        return Err(sink.failure.expect("only the output can fail").into());
    }
    sink.output.flush()?;
    Ok(())
}

fn write_members<W: fmt::Write>(
    output: &mut W,
    dictionary: &DataTreeDictionary,
    indented: bool,
    depth: usize,
) -> fmt::Result {
    write_container(
        output,
        ('{', '}'),
        dictionary.children.iter(),
        indented,
        depth,
        |output, (key, child)| {
            write_name(output, key, indented)?;
            write_node(output, child, indented, depth + 1)
        },
    )
}

fn write_node<W: fmt::Write>(
    output: &mut W,
    node: &DataTreeNode,
    indented: bool,
    depth: usize,
) -> fmt::Result {
    let tag = |output: &mut W, name: &str, value: &dyn Fn(&mut W) -> fmt::Result| {
        write_container(
            output,
            ('{', '}'),
            std::iter::once(()),
            indented,
            depth,
            |output, ()| {
                write_name(output, name, indented)?;
                value(output)
            },
        )
    };
    match node {
        DataTreeNode::Dictionary(dictionary) => write_members(output, dictionary, indented, depth),
        DataTreeNode::List(list) => write_container(
            output,
            ('[', ']'),
            list.iter(),
            indented,
            depth,
            |output, child| write_node(output, child, indented, depth + 1),
        ),
        DataTreeNode::Null => output.write_str("null"),
        DataTreeNode::Bool(flag) => write!(output, "{flag}"),
        DataTreeNode::Int32(integer) => {
            tag(output, INT32_TAG, &|output| write!(output, "{integer}"))
        }
        DataTreeNode::Int64(integer) => write!(output, "{integer}"),
        DataTreeNode::Double(number) if number.is_finite() => write!(output, "{number:?}"),
        DataTreeNode::Double(number) => tag(output, DOUBLE_TAG, &|output| {
            write_string(output, non_finite_name(*number))
        }),
        DataTreeNode::String(text) => write_string(output, text),
        DataTreeNode::DateTime(time) => tag(output, DATE_TAG, &|output| {
            write_string(output, &time.to_string())
        }),
        DataTreeNode::Binary(bytes) => tag(output, BINARY_TAG, &|output| {
            write_string(output, &crate::base64::encode(bytes))
        }),
    }
}

// double.ToString for the three values JSON has no number for.
fn non_finite_name(number: f64) -> &'static str {
    if number.is_nan() {
        "NaN"
    } else if number > 0.0 {
        "Infinity"
    } else {
        "-Infinity"
    }
}

fn tagged(tag: &str, value: Json) -> Json {
    Json::Object(vec![(tag.to_owned(), value)])
}

fn parse_finite_double(text: &str) -> Result<f64> {
    text.parse::<f64>()
        .ok()
        .filter(|number| number.is_finite())
        .ok_or_else(|| invalid_data(format!("{text} is not a finite double.")))
}

fn from_tag(tag: &str, value: DataTreeNode) -> Result<DataTreeNode> {
    let kind = match value {
        DataTreeNode::Dictionary(_) => "Object",
        DataTreeNode::List(_) => "Array",
        DataTreeNode::Null => "Null",
        DataTreeNode::Bool(_) => "Boolean",
        DataTreeNode::String(_) => "String",
        _ => "Number",
    };
    let text_of = |value: DataTreeNode| match value {
        DataTreeNode::String(text) => Ok(text),
        _ => Err(invalid_data(format!("{tag} holds a {kind}, not a string."))),
    };
    Ok(match tag {
        INT32_TAG => match value {
            DataTreeNode::Int64(integer) => {
                DataTreeNode::Int32(i32::try_from(integer).map_err(|_| {
                    invalid_data(format!("{integer} does not fit a 32-bit integer."))
                })?)
            }
            _ => {
                return Err(invalid_data(format!(
                    "$int32 holds a {kind}, not an integer."
                )))
            }
        },
        DATE_TAG => DataTreeNode::DateTime(UtcDateTime::parse_iso8601(&text_of(value)?)?),
        BINARY_TAG => DataTreeNode::Binary(
            crate::base64::decode(&text_of(value)?)
                .map_err(|error| invalid_data(format!("$binary is not base64: {error}.")))?,
        ),
        _ => DataTreeNode::Double(parse_double_name(&text_of(value)?)?),
    })
}

// .NET's double.NaN, which the engine writes, has the sign bit set.
const DOTNET_NAN: u64 = 0xFFF8_0000_0000_0000;

// double.Parse, invariant culture: named values in any case, commas before the point.
fn parse_double_name(text: &str) -> Result<f64> {
    let nan = f64::from_bits(DOTNET_NAN);
    let named = [
        ("NaN", nan),
        ("+NaN", nan),
        ("-NaN", nan),
        ("Infinity", f64::INFINITY),
        ("+Infinity", f64::INFINITY),
        ("-Infinity", f64::NEG_INFINITY),
    ];
    if let Some((_, value)) = named
        .iter()
        .find(|(name, _)| name.eq_ignore_ascii_case(text.trim()))
    {
        return Ok(*value);
    }
    let number = text.trim_matches([' ', '\t', '\n', '\x0B', '\x0C', '\r']);
    let unsigned = number.strip_prefix(['+', '-']).unwrap_or(number);
    let integer_end = unsigned.find(['.', 'e', 'E']).unwrap_or(unsigned.len());
    let allowed = |character: char| character.is_ascii_digit() || ".eE+-".contains(character);
    if unsigned.starts_with(',')
        || !unsigned[integer_end..].chars().all(allowed)
        || !unsigned[..integer_end]
            .chars()
            .all(|character| character.is_ascii_digit() || character == ',')
    {
        return Err(invalid_data(format!("'{text}' is not a double.")));
    }
    let parsed: f64 = number
        .replace(',', "")
        .parse()
        .map_err(|_| invalid_data(format!("'{text}' is not a double.")))?;
    if !parsed.is_finite() {
        return Err(invalid_data(format!("'{text}' is not a finite double.")));
    }
    Ok(parsed)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn binary_is_standard_base64() {
        let node = DataTreeNode::Binary(vec![0, 1, 2, 0xfb, 0xff]);
        assert_eq!(r#"{"$binary":"AAEC+/8="}"#, to_text(&node, false));
        assert_eq!(node, parse(br#"{"$binary": "AAEC+/8="}"#).unwrap());
        match parse(br#"{"$binary": "AAEC-_8="}"#) {
            Err(crate::error::Error::InvalidData(message)) => assert_eq!(
                "$: $binary is not base64: symbol '-' at position 4 is not in the base64 alphabet.",
                message
            ),
            other => panic!("expected InvalidData, got {other:?}"),
        }
    }

    #[test]
    fn wrappers_round_trip_and_whole_doubles_stay_doubles() {
        let mut root = DataTreeDictionary::new();
        root.set("Whole", DataTreeNode::Double(3.0));
        root.set("Nan", DataTreeNode::Double(f64::NAN));
        root.set("Small", DataTreeNode::Int32(-7));
        root.set("Large", DataTreeNode::Int64(1 << 40));
        root.set("Bytes", DataTreeNode::Binary(vec![0, 255]));
        let text = to_text(&DataTreeNode::Dictionary(root.clone()), true);
        assert!(text.contains("\"Whole\": 3.0"), "{text}");
        let parsed = parse(text.as_bytes()).unwrap().into_dictionary().unwrap();
        assert!(matches!(parsed.get("Nan"), Some(DataTreeNode::Double(number)) if number.is_nan()));
        assert_eq!(root.get("Small"), parsed.get("Small"));
        assert_eq!(root.get("Large"), parsed.get("Large"));
        assert_eq!(root.get("Whole"), parsed.get("Whole"));
        assert_eq!(root.get("Bytes"), parsed.get("Bytes"));
    }

    struct Pieces {
        text: Vec<u8>,
        largest: usize,
    }

    impl std::io::Write for Pieces {
        fn write(&mut self, piece: &[u8]) -> std::io::Result<usize> {
            self.largest = self.largest.max(piece.len());
            self.text.extend_from_slice(piece);
            Ok(piece.len())
        }

        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }

    #[test]
    fn a_large_tree_is_written_in_pieces_with_the_same_text() {
        let mut root = DataTreeDictionary::new();
        let entries = (0..40_000).map(DataTreeNode::Int32).collect();
        root.set("List", DataTreeNode::List(entries));
        let mut pieces = Pieces {
            text: Vec::new(),
            largest: 0,
        };
        write_dictionary(&mut pieces, &root, true).unwrap();
        let expected = to_text(&DataTreeNode::Dictionary(root.clone()), true);
        assert_eq!(expected.as_bytes(), pieces.text);
        assert!(pieces.largest <= 1 << 16, "{}", pieces.largest);

        let mut full = [0u8; 16];
        let refused = write_dictionary(&mut full[..], &root, true);
        assert!(matches!(refused, Err(crate::error::Error::Io(_))));
    }

    #[test]
    fn a_stream_read_in_small_pieces_gives_what_the_whole_text_gives() {
        let long = format!(
            "{{\"a\":\"{}\\ud83d\\udd11\\n\",\"b\":[-12.5e+3,true,null,{{\"$int32\":7}}]}}",
            "Schl\u{fc}ssel ".repeat(40)
        );
        let cases = [
            long.as_str(),
            "{} x",
            "{\"a\":1,}",
            "[01]",
            "",
            "{\"a\":1,\"a\":2}",
            "{\"$int32\":5,\"b\":1}",
            "{\"$int32\":3000000000}",
            "{\"x\":1,\"x\":2,",
            "[123456789012,0.25,fals]",
            "\"open",
        ];
        for text in cases {
            let whole = parse(text.as_bytes()).map_err(|error| error.to_string());
            for chunk in [1, 2, 7, 64] {
                let pieces = read_chunked(io::Cursor::new(text), chunk);
                assert_eq!(
                    whole,
                    pieces.map_err(|error| error.to_string()),
                    "{chunk} {text}"
                );
            }
        }
    }

    // The minimum depth in `conformance/README.md`, on the default test-thread stack.
    #[test]
    fn a_tree_256_levels_deep_round_trips_through_typed_json_and_bson() {
        let mut deepest = DataTreeDictionary::new();
        deepest.set("Leaf", DataTreeNode::Int32(256));
        let mut root = deepest;
        for _ in 0..256 {
            let mut parent = DataTreeDictionary::new();
            parent.set("Child", DataTreeNode::Dictionary(root));
            root = parent;
        }
        let expected = crate::datatrees::bson::write(&root).unwrap();
        let text = to_text(&DataTreeNode::Dictionary(root), true);
        let parsed = parse(text.as_bytes()).unwrap().into_dictionary().unwrap();
        let written = crate::datatrees::bson::write(&parsed).unwrap();
        assert_eq!(expected, written);
        assert_eq!(parsed, crate::datatrees::bson::read(&written).unwrap());
    }

    #[test]
    fn an_object_with_more_than_a_tag_is_a_dictionary_and_duplicates_fail() {
        let parsed = parse(br#"{"$int32": 1, "Other": 2}"#)
            .unwrap()
            .into_dictionary()
            .unwrap();
        assert_eq!(Some(&DataTreeNode::Int64(1)), parsed.get("$int32"));
        assert!(parse(br#"{"A": 1, "A": 2}"#).is_err());
        assert!(parse(br#"{"A": 1e400}"#).is_err());
    }
}
