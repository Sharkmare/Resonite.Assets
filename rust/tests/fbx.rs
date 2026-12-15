// fixtures/fbx is written by build_fbx_fixtures.py, which writes each outline from the same spec as the file.
mod common;

use common::read_fixture;
use resonite_assets::fbx::{FbxDocument, FbxNode, FbxProperty};
use resonite_assets::json::Json;
use sha2::{Digest, Sha256};

fn manifest() -> Json {
    Json::parse(&read_fixture("fbx/cases.json")).unwrap()
}

fn text(value: &Json) -> String {
    value.as_str().unwrap().to_owned()
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn array_token(code: char, length: usize, little_endian: Vec<u8>) -> String {
    format!("{code}[{length}]:{}", hex(&Sha256::digest(&little_endian)))
}

fn token(property: &FbxProperty) -> String {
    let code = property.type_code();
    match property {
        FbxProperty::Short(value) => format!("Y:{value}"),
        FbxProperty::Bool(value) => format!("C:{}", u8::from(*value)),
        FbxProperty::Int(value) => format!("I:{value}"),
        FbxProperty::Long(value) => format!("L:{value}"),
        FbxProperty::Float(value) => format!("F:{:08x}", value.to_bits()),
        FbxProperty::Double(value) => format!("D:{:016x}", value.to_bits()),
        FbxProperty::String(value) => format!("S:{value}"),
        FbxProperty::Raw(value) => format!("R:{}", hex(value)),
        FbxProperty::FloatArray(values) => array_token(
            code,
            values.len(),
            values
                .iter()
                .flat_map(|value| value.to_le_bytes())
                .collect(),
        ),
        FbxProperty::DoubleArray(values) => array_token(
            code,
            values.len(),
            values
                .iter()
                .flat_map(|value| value.to_le_bytes())
                .collect(),
        ),
        FbxProperty::LongArray(values) => array_token(
            code,
            values.len(),
            values
                .iter()
                .flat_map(|value| value.to_le_bytes())
                .collect(),
        ),
        FbxProperty::IntArray(values) => array_token(
            code,
            values.len(),
            values
                .iter()
                .flat_map(|value| value.to_le_bytes())
                .collect(),
        ),
        FbxProperty::BoolArray(values) => array_token(
            code,
            values.len(),
            values.iter().map(|value| u8::from(*value)).collect(),
        ),
    }
}

// The outline as text, compared with the expected file after both are parsed, so formatting does not matter.
fn outline(nodes: &[FbxNode]) -> Json {
    Json::Array(
        nodes
            .iter()
            .map(|node| {
                Json::Object(vec![
                    ("name".to_owned(), Json::String(node.name.clone())),
                    (
                        "properties".to_owned(),
                        Json::Array(
                            node.properties
                                .iter()
                                .map(|property| Json::String(token(property)))
                                .collect(),
                        ),
                    ),
                    ("children".to_owned(), outline(&node.children)),
                ])
            })
            .collect(),
    )
}

#[test]
fn the_node_tree_matches_the_outline_it_was_written_from() {
    let Some(Json::Array(cases)) = manifest().get("cases").cloned() else {
        panic!("no cases")
    };
    assert!(!cases.is_empty());
    for case in cases {
        let input = text(case.get("input").unwrap());
        let document = FbxDocument::read(&read_fixture(&format!("fbx/{input}"))).unwrap();
        let expected = Json::parse(&read_fixture(&format!(
            "fbx/{}",
            text(case.get("outline").unwrap())
        )))
        .unwrap();
        assert_eq!(
            Some(&Json::Bool(document.is_binary)),
            case.get("binary"),
            "{input}"
        );
        assert_eq!(
            Some(document.version.to_string().as_str()),
            case.get("version").and_then(number_text),
            "{input}"
        );
        assert_eq!(expected, outline(&document.nodes), "{input}");
    }
}

fn number_text(value: &Json) -> Option<&str> {
    match value {
        Json::Number(digits) => Some(digits.as_str()),
        _ => None,
    }
}

#[test]
fn a_malformed_file_is_refused() {
    let Some(Json::Array(names)) = manifest().get("malformed").cloned() else {
        panic!("no malformed files")
    };
    assert!(!names.is_empty());
    for name in names {
        let name = text(&name);
        assert!(
            FbxDocument::read(&read_fixture(&format!("fbx/{name}"))).is_err(),
            "{name}"
        );
    }
}

#[test]
fn a_compressed_array_that_claims_more_than_deflate_can_hold_is_refused() {
    let mut data = read_fixture("fbx/binary_7400.fbx");
    let count_at = data
        .windows(8)
        .position(|window| window == b"Vertices")
        .unwrap()
        + "Vertices".len()
        + 1;
    data[count_at..count_at + 4].copy_from_slice(&400_000_000u32.to_le_bytes());
    assert!(FbxDocument::read(&data).is_err());
}

#[test]
fn malformed_ascii_is_refused() {
    for text in [
        "Node: 1 {",
        "Node: *3 {\n a: 1,2\n}",
        "Node: \"open",
        "Node 1",
    ] {
        assert!(FbxDocument::read(text.as_bytes()).is_err(), "{text}");
    }
}

#[test]
fn ascii_numbers_follow_one_grammar() {
    for (word, expected) in [
        ("NaN", "S:NaN"),
        ("Infinity", "S:Infinity"),
        ("1.", "D:3ff0000000000000"),
        ("-", "S:-"),
        ("1.2.3", "S:1.2.3"),
        ("2e", "S:2e"),
        ("+5", "L:5"),
    ] {
        let document = FbxDocument::read(format!("Node: {word}\n").as_bytes()).unwrap();
        assert_eq!(expected, token(&document.nodes[0].properties[0]), "{word}");
    }
}
