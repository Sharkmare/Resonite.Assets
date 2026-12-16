//! JSON forms of the readers, a repeated key written as `{"$entries": [[key, value], ...]}`.

use sha2::{Digest, Sha256};

use super::documents::UnityFile;
use super::package::UnityPackage;
use super::yaml::YamlNode;
use crate::json::Json;

pub const REPEATED_KEYS_FORM: &str = "$entries";

pub fn node(value: &YamlNode) -> Json {
    match value {
        YamlNode::Scalar(text) => Json::string(text.clone()),
        YamlNode::Sequence(items) => Json::Array(items.iter().map(node).collect()),
        YamlNode::Mapping(entries) if value.has_repeated_keys() => Json::Object(vec![(
            REPEATED_KEYS_FORM.to_owned(),
            Json::Array(
                entries
                    .iter()
                    .map(|(key, item)| Json::Array(vec![Json::string(key.clone()), node(item)]))
                    .collect(),
            ),
        )]),
        YamlNode::Mapping(entries) => Json::Object(
            entries
                .iter()
                .map(|(key, item)| (key.clone(), node(item)))
                .collect(),
        ),
    }
}

pub fn documents(file: &UnityFile) -> Json {
    Json::Array(
        file.documents
            .iter()
            .map(|document| {
                Json::Object(vec![
                    ("class_id".into(), Json::integer(document.class_id)),
                    ("file_id".into(), Json::string(document.file_id.to_string())),
                    ("stripped".into(), Json::Bool(document.stripped)),
                    ("type".into(), Json::string(document.type_name.clone())),
                    ("fields".into(), node(&document.fields)),
                ])
            })
            .collect(),
    )
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn optional_string(value: Option<String>) -> Json {
    value.map_or(Json::Null, Json::String)
}

pub fn package(unity_package: &UnityPackage) -> Json {
    let entries = unity_package
        .entries
        .iter()
        .map(|entry| {
            Json::Object(vec![
                ("guid".into(), Json::string(entry.guid.clone())),
                ("path".into(), Json::string(entry.path.clone())),
                (
                    "pathname_extra_lines".into(),
                    Json::Array(
                        entry
                            .pathname_extra_lines
                            .iter()
                            .cloned()
                            .map(Json::String)
                            .collect(),
                    ),
                ),
                (
                    "meta_sha256".into(),
                    optional_string(entry.meta.as_deref().map(|meta| hex(&Sha256::digest(meta)))),
                ),
                (
                    "asset_length".into(),
                    if entry.has_asset {
                        Json::integer(entry.asset_length)
                    } else {
                        Json::Null
                    },
                ),
                (
                    "asset_sha256".into(),
                    optional_string(entry.asset_sha256.clone()),
                ),
                ("preview".into(), Json::Bool(entry.has_preview)),
                (
                    "apple_double".into(),
                    Json::Array(
                        entry
                            .apple_double
                            .iter()
                            .map(|item| {
                                Json::Object(vec![
                                    ("member".into(), Json::string(item.member.clone())),
                                    ("length".into(), Json::integer(item.length)),
                                    ("sha256".into(), Json::string(item.sha256.clone())),
                                ])
                            })
                            .collect(),
                    ),
                ),
            ])
        })
        .collect();
    let icon = unity_package.icon.as_ref().map_or(Json::Null, |icon| {
        Json::Object(vec![
            ("length".into(), Json::integer(icon.length)),
            ("sha256".into(), Json::string(icon.sha256.clone())),
        ])
    });
    Json::Object(vec![
        ("icon".into(), icon),
        ("entries".into(), Json::Array(entries)),
    ])
}
