use std::fmt;
use std::io::{self, Write as _};

use crate::datatrees::{DataTreeDictionary, DataTreeNode, UtcDateTime};
use crate::error::{invalid_data, Result};
use crate::json::{write_container, write_name, write_string, Json};

const INT32_TAG: &str = "$int32";
const DATE_TAG: &str = "$date";
const BINARY_TAG: &str = "$binary";
const DOUBLE_TAG: &str = "$double";

pub fn parse(utf8_json: &[u8]) -> Result<DataTreeNode> {
    read_node(&Json::parse(utf8_json)?)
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
    write_through(output, |text| write_node(text, node, indented, 0))
}

pub fn write_dictionary<W: io::Write>(
    output: W,
    dictionary: &DataTreeDictionary,
    indented: bool,
) -> Result<()> {
    write_through(output, |text| write_members(text, dictionary, indented, 0))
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

fn read_node(json: &Json) -> Result<DataTreeNode> {
    Ok(match json {
        Json::Object(properties) => {
            if let Some(value) = read_tagged(properties)? {
                return Ok(value);
            }
            let mut dictionary = DataTreeDictionary::new();
            for (key, child) in properties {
                dictionary.add(key.clone(), read_node(child)?)?;
            }
            DataTreeNode::Dictionary(dictionary)
        }
        Json::Array(items) => {
            DataTreeNode::List(items.iter().map(read_node).collect::<Result<_>>()?)
        }
        Json::String(text) => DataTreeNode::String(text.clone()),
        Json::Bool(flag) => DataTreeNode::Bool(*flag),
        Json::Null => DataTreeNode::Null,
        Json::Number(text) if text.contains(['.', 'e', 'E']) => {
            DataTreeNode::Double(parse_finite_double(text)?)
        }
        Json::Number(text) => DataTreeNode::Int64(
            text.parse()
                .map_err(|_| invalid_data(format!("{text} does not fit a 64-bit integer.")))?,
        ),
    })
}

fn parse_finite_double(text: &str) -> Result<f64> {
    text.parse::<f64>()
        .ok()
        .filter(|number| number.is_finite())
        .ok_or_else(|| invalid_data(format!("{text} is not a finite double.")))
}

fn read_tagged(properties: &[(String, Json)]) -> Result<Option<DataTreeNode>> {
    let [(tag, value)] = properties else {
        return Ok(None);
    };
    let text_of = |value: &Json| -> Result<String> {
        value.as_str().map(str::to_owned).ok_or_else(|| {
            invalid_data(format!(
                "{tag} holds a {}, not a string.",
                value.kind_name()
            ))
        })
    };
    Ok(Some(match tag.as_str() {
        INT32_TAG => match value {
            Json::Number(text) if !text.contains(['.', 'e', 'E']) => DataTreeNode::Int32(
                text.parse()
                    .map_err(|_| invalid_data(format!("{text} does not fit a 32-bit integer.")))?,
            ),
            other => {
                return Err(invalid_data(format!(
                    "$int32 holds a {}, not an integer.",
                    other.kind_name()
                )))
            }
        },
        DATE_TAG => DataTreeNode::DateTime(UtcDateTime::parse_iso8601(&text_of(value)?)?),
        BINARY_TAG => DataTreeNode::Binary(
            crate::base64::decode(&text_of(value)?)
                .map_err(|error| invalid_data(format!("$binary is not base64: {error}.")))?,
        ),
        DOUBLE_TAG => DataTreeNode::Double(parse_double_name(&text_of(value)?)?),
        _ => return Ok(None),
    }))
}

// double.Parse with the invariant culture: a number, or NaN and the infinities in any case.
fn parse_double_name(text: &str) -> Result<f64> {
    let trimmed = text.trim();
    let named = [
        ("NaN", f64::NAN),
        ("Infinity", f64::INFINITY),
        ("-Infinity", f64::NEG_INFINITY),
        ("+Infinity", f64::INFINITY),
    ];
    if let Some((_, value)) = named
        .iter()
        .find(|(name, _)| name.eq_ignore_ascii_case(trimmed))
    {
        return Ok(*value);
    }
    if trimmed
        .chars()
        .any(|character| character.is_ascii_alphabetic() && !matches!(character, 'e' | 'E'))
    {
        return Err(invalid_data(format!("'{text}' is not a double.")));
    }
    trimmed
        .parse()
        .map_err(|_| invalid_data(format!("'{text}' is not a double.")))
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
                "$binary is not base64: symbol '-' at position 4 is not in the base64 alphabet.",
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
