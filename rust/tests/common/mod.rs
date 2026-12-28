#![allow(dead_code)]

use std::path::{Path, PathBuf};

pub fn fixtures() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("..")
        .join("fixtures")
}

pub fn fixture(relative: &str) -> PathBuf {
    fixtures().join(relative)
}

pub fn read_fixture(relative: &str) -> Vec<u8> {
    std::fs::read(fixture(relative)).unwrap_or_else(|error| panic!("{relative}: {error}"))
}

pub fn golden_names(folder: &str, extension: &str) -> Vec<String> {
    let suffix = format!(".plain.{extension}");
    let mut names: Vec<String> = std::fs::read_dir(fixture(folder))
        .unwrap()
        .filter_map(|entry| entry.unwrap().file_name().into_string().ok())
        .filter_map(|name| name.strip_suffix(&suffix).map(str::to_owned))
        .collect();
    names.sort();
    assert!(!names.is_empty(), "no golden files in {folder}");
    names
}

pub fn stems_with_extension(folder: &str, extension: &str) -> Vec<String> {
    let suffix = format!(".{extension}");
    let mut names: Vec<String> = std::fs::read_dir(fixture(folder))
        .unwrap()
        .filter_map(|entry| entry.unwrap().file_name().into_string().ok())
        .filter_map(|name| name.strip_suffix(&suffix).map(str::to_owned))
        .collect();
    names.sort();
    assert!(!names.is_empty(), "no .{extension} files in {folder}");
    names
}

pub fn scratch(name: &str) -> PathBuf {
    let path = Path::new(env!("CARGO_TARGET_TMPDIR")).join(name);
    let _ = std::fs::remove_dir_all(&path);
    std::fs::create_dir_all(&path).unwrap();
    path
}

pub fn manifest(folder: &str) -> resonite_assets::json::Json {
    resonite_assets::json::Json::parse(&read_fixture(&format!("{folder}/cases.json"))).unwrap()
}

pub fn fixture_cases(folder: &str) -> Vec<resonite_assets::json::Json> {
    use resonite_assets::json::Json;
    match Json::parse(&read_fixture(&format!("{folder}/cases.json"))).unwrap() {
        Json::Object(properties) => {
            match properties.into_iter().find(|(name, _)| name == "cases") {
                Some((_, Json::Array(cases))) => cases,
                _ => panic!("{folder}/cases.json has no cases array"),
            }
        }
        _ => panic!("{folder}/cases.json is not an object"),
    }
}

pub fn case_number(case: &resonite_assets::json::Json, key: &str) -> i64 {
    match case.get(key) {
        Some(resonite_assets::json::Json::Number(text)) => text.parse().unwrap(),
        other => panic!("{key} is not a number: {other:?}"),
    }
}

pub fn case_text<'a>(case: &'a resonite_assets::json::Json, key: &str) -> &'a str {
    case.get(key)
        .and_then(|value| value.as_str())
        .unwrap_or_else(|| panic!("{key} is not a string"))
}

pub fn case_flag(case: &resonite_assets::json::Json, key: &str) -> bool {
    match case.get(key) {
        Some(resonite_assets::json::Json::Bool(flag)) => *flag,
        other => panic!("{key} is not a boolean: {other:?}"),
    }
}

pub fn case_list<'a>(
    case: &'a resonite_assets::json::Json,
    key: &str,
) -> &'a [resonite_assets::json::Json] {
    match case.get(key) {
        Some(resonite_assets::json::Json::Array(items)) => items,
        other => panic!("{key} is not an array: {other:?}"),
    }
}

pub fn json_integer(value: &resonite_assets::json::Json) -> i64 {
    match value {
        resonite_assets::json::Json::Number(text) => text.parse().unwrap(),
        other => panic!("not a number: {other:?}"),
    }
}

pub fn text(value: &resonite_assets::json::Json) -> String {
    value.as_str().unwrap().to_owned()
}

pub fn number(value: &resonite_assets::json::Json) -> usize {
    json_integer(value).try_into().unwrap()
}

pub fn copy_folder(source: &Path, target: &Path) {
    std::fs::create_dir_all(target).unwrap();
    for entry in std::fs::read_dir(source).unwrap() {
        let entry = entry.unwrap();
        let destination = target.join(entry.file_name());
        if entry.file_type().unwrap().is_dir() {
            copy_folder(&entry.path(), &destination);
        } else {
            std::fs::copy(entry.path(), destination).unwrap();
        }
    }
}
