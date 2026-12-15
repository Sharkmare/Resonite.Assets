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
