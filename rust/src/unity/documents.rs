//! Text-serialized Unity files split into documents, and .meta files.

use std::collections::HashSet;
use std::path::Path;

use super::yaml::{self, refuse, YamlNode};
use crate::error::{invalid_data, Result};
use crate::packages::file_name_of;

pub const TAG_DIRECTIVE: &str = "%TAG !u! tag:unity3d.com,2011:";
const BOM: &[u8] = b"\xef\xbb\xbf";

/// `{fileID, guid, type}`: type 2 is a serialized asset, 3 an imported one, 0 built-in.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityReference {
    pub file_id: i64,
    pub guid: Option<String>,
    pub reference_type: Option<i32>,
}

impl UnityReference {
    pub fn is_null(&self) -> bool {
        self.file_id == 0 && self.guid.is_none()
    }

    pub fn is_local(&self) -> bool {
        self.guid.is_none()
    }

    pub fn of(node: Option<&YamlNode>) -> Option<UnityReference> {
        let node = node?;
        if !matches!(node, YamlNode::Mapping(_)) {
            return None;
        }
        let file_id = parse_int64(node.get("fileID")?.text()?)?;
        let guid = node
            .get("guid")
            .and_then(YamlNode::text)
            .filter(|guid| !guid.is_empty())
            .map(str::to_owned);
        let reference_type = node
            .get("type")
            .and_then(YamlNode::text)
            .filter(|text| !text.is_empty() && text.bytes().all(|byte| byte.is_ascii_digit()))
            .and_then(|text| text.parse::<i32>().ok());
        Some(UnityReference {
            file_id,
            guid,
            reference_type,
        })
    }
}

pub(crate) fn parse_int64(text: &str) -> Option<i64> {
    let body = text.strip_prefix(['+', '-']).unwrap_or(text);
    if body.is_empty() || !body.bytes().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    text.parse::<i64>().ok()
}

/// One `--- !u!<class> &<fileID>` document, stripped when it stands in for a prefab source object.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityDocument {
    pub class_id: i32,
    pub file_id: i64,
    pub stripped: bool,
    pub type_name: String,
    pub fields: YamlNode,
    pub line_number: usize,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityFile {
    pub documents: Vec<UnityDocument>,
}

fn strip_bom(bytes: &[u8]) -> &[u8] {
    bytes.strip_prefix(BOM).unwrap_or(bytes)
}

pub fn is_text_serialized(bytes: &[u8]) -> bool {
    strip_bom(bytes).starts_with(b"%YAML")
}

fn text_of(bytes: &[u8], source: &str) -> Result<String> {
    let text = std::str::from_utf8(strip_bom(bytes))
        .map_err(|error| invalid_data(format!("{source} is not UTF-8: {error}")))?;
    Ok(text.replace("\r\n", "\n"))
}

struct Header {
    class_id: i32,
    file_id: i64,
    stripped: bool,
}

/// None when the line is no document header, Some(None) when its numbers are out of range.
fn header_of(line: &str) -> Option<Option<Header>> {
    let rest = line.strip_prefix("--- !u!")?;
    let class_end = rest.bytes().take_while(u8::is_ascii_digit).count();
    if class_end == 0 {
        return None;
    }
    let after_class = rest[class_end..].strip_prefix(" &")?;
    let sign = usize::from(after_class.starts_with('-'));
    let digits = after_class[sign..]
        .bytes()
        .take_while(u8::is_ascii_digit)
        .count();
    if digits == 0 {
        return None;
    }
    let id_end = sign + digits;
    let stripped = match &after_class[id_end..] {
        "" => false,
        " stripped" => true,
        _ => return None,
    };
    let class_id = rest[..class_end].parse::<i32>().ok();
    let file_id = after_class[..id_end].parse::<i64>().ok();
    Some(class_id.zip(file_id).map(|(class_id, file_id)| Header {
        class_id,
        file_id,
        stripped,
    }))
}

impl UnityFile {
    pub fn document(&self, file_id: i64) -> Option<&UnityDocument> {
        self.documents
            .iter()
            .find(|document| document.file_id == file_id)
    }

    pub fn read_file(path: impl AsRef<Path>) -> Result<UnityFile> {
        let path = path.as_ref();
        UnityFile::read(&std::fs::read(path)?, &file_name_of(path))
    }

    pub(crate) fn only_document(
        &self,
        class_id: i32,
        kind: &str,
        source: &str,
    ) -> Result<&UnityDocument> {
        let mut found = self
            .documents
            .iter()
            .filter(|document| document.class_id == class_id);
        let Some(first) = found.next() else {
            return Err(invalid_data(format!(
                "{source}: holds no {kind} document (class {class_id})."
            )));
        };
        let others = found.count();
        if others > 0 {
            return Err(invalid_data(format!(
                "{source}: holds {} {kind} documents, expected one.",
                others + 1
            )));
        }
        Ok(first)
    }

    pub fn read(bytes: &[u8], source: &str) -> Result<UnityFile> {
        if !is_text_serialized(bytes) {
            return Err(invalid_data(format!(
                "{source} is not a text-serialized Unity file (it does not start with %YAML); a binary SerializedFile is not read."
            )));
        }
        let text = text_of(bytes, source)?;
        let lines: Vec<&str> = text.split('\n').collect();
        let mut index = 0;
        let mut saw_tag = false;
        while index < lines.len() && !lines[index].starts_with("---") {
            let directive = lines[index].trim_end_matches(' ');
            if directive.is_empty()
                || directive.starts_with('#')
                || directive.starts_with("%YAML 1.")
            {
                index += 1;
                continue;
            }
            if directive == TAG_DIRECTIVE {
                saw_tag = true;
                index += 1;
                continue;
            }
            return Err(refuse(
                source,
                index + 1,
                &format!(
                    "the directive '{directive}', where Unity writes only %YAML and its %TAG !u!"
                ),
            ));
        }
        if !saw_tag && index < lines.len() {
            return Err(refuse(
                source,
                index + 1,
                &format!("a document before the '{TAG_DIRECTIVE}' directive"),
            ));
        }

        let mut documents = Vec::new();
        let mut file_ids = HashSet::new();
        while index < lines.len() {
            let header_line = index;
            let Some(header) = header_of(lines[index].trim_end_matches(' ')) else {
                return Err(refuse(
                    source,
                    index + 1,
                    &format!(
                        "'{}' is not a '--- !u!<class> &<fileID>' document header",
                        lines[index]
                    ),
                ));
            };
            index += 1;
            let body_start = index;
            while index < lines.len() && !lines[index].starts_with("---") {
                if lines[index].starts_with("...") {
                    return Err(refuse(
                        source,
                        index + 1,
                        "a document end marker ('...'), which Unity does not write",
                    ));
                }
                index += 1;
            }
            let Some(header) = header else {
                return Err(refuse(
                    source,
                    header_line + 1,
                    "a class id or fileID out of range",
                ));
            };
            if !file_ids.insert(header.file_id) {
                return Err(refuse(
                    source,
                    header_line + 1,
                    &format!("the fileID {} is given to two documents", header.file_id),
                ));
            }
            let node = yaml::parse(&lines[body_start..index].join("\n"), source, body_start + 1)?;
            let (type_name, fields) = match node {
                YamlNode::Mapping(mut entries) if entries.len() == 1 => entries.remove(0),
                YamlNode::Scalar(text) if text.is_empty() => {
                    (String::new(), YamlNode::Mapping(Vec::new()))
                }
                _ => {
                    return Err(refuse(
                        source,
                        body_start + 1,
                        "a document whose body is not one 'TypeName:' mapping",
                    ))
                }
            };
            let fields = if fields.is_empty_scalar() {
                YamlNode::Mapping(Vec::new())
            } else {
                fields
            };
            documents.push(UnityDocument {
                class_id: header.class_id,
                file_id: header.file_id,
                stripped: header.stripped,
                type_name,
                fields,
                line_number: header_line + 1,
            });
        }
        Ok(UnityFile { documents })
    }

    /// A .meta file: one mapping with no document header.
    pub fn read_meta(bytes: &[u8], source: &str) -> Result<YamlNode> {
        let node = yaml::parse(&text_of(bytes, source)?, source, 1)?;
        if !matches!(node, YamlNode::Mapping(_)) {
            return Err(invalid_data(format!(
                "{source} is not a mapping of import settings."
            )));
        }
        Ok(node)
    }
}
