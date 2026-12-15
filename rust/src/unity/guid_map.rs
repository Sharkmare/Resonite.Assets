//! Asset GUID to project path, the table every cross-file reference is resolved through.

use std::io::Read;
use std::path::Path;

use crate::ordered_map::OrderedMap;

use super::package::UnityPackageEntry;
use crate::error::{Error, Result};

const META_SUFFIX: &str = ".meta";
/// A .meta file states its guid in its first lines, so reading more of a large one gains nothing.
const META_HEAD_BYTES: u64 = 512;
const PROJECT_ROOTS: [&str; 2] = ["Assets", "Packages"];

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct GuidMap {
    pub paths: OrderedMap<String, String>,
    /// A GUID met twice while the map was built: (guid, the path kept, the one left out).
    pub duplicates: Vec<(String, String, String)>,
}

impl GuidMap {
    pub fn path_of(&self, guid: &str) -> Option<&str> {
        self.paths.get(guid).map(String::as_str)
    }

    pub fn from_entries(entries: &[UnityPackageEntry]) -> GuidMap {
        GuidMap {
            paths: entries
                .iter()
                .map(|entry| (entry.guid.clone(), entry.path.clone()))
                .collect(),
            duplicates: Vec::new(),
        }
    }

    /// A GUID that two packages ship keeps the first package's path, as in one project.
    pub fn merge<'m>(maps: impl IntoIterator<Item = &'m GuidMap>) -> GuidMap {
        let mut merged = GuidMap::default();
        for map in maps {
            for (guid, path) in map.paths.iter() {
                match merged.paths.get(guid) {
                    None => {
                        merged.paths.insert(guid.clone(), path.clone());
                    }
                    Some(kept) if kept != path => {
                        merged
                            .duplicates
                            .push((guid.clone(), kept.clone(), path.clone()));
                    }
                    Some(_) => {}
                }
            }
        }
        merged
    }

    /// Ordinal order, so a shared GUID keeps the first path.
    pub fn from_project(project_directory: impl AsRef<Path>) -> Result<GuidMap> {
        let project = project_directory.as_ref();
        if !project.join("Assets").is_dir() {
            return Err(Error::Io(std::io::Error::new(
                std::io::ErrorKind::NotFound,
                format!(
                    "{} is not a Unity project: it has no Assets folder.",
                    project.display()
                ),
            )));
        }
        let mut map = GuidMap::default();
        for root in PROJECT_ROOTS {
            if !project.join(root).is_dir() {
                continue;
            }
            let mut metas = Vec::new();
            collect_metas(project, root, &mut metas)?;
            // .NET's ordinal string order: by UTF-16 code unit.
            metas.sort_by_cached_key(|meta| meta.encode_utf16().collect::<Vec<u16>>());
            for meta in metas {
                let Some(guid) = guid_of(&project.join(&meta))? else {
                    continue;
                };
                let asset = meta[..meta.len() - META_SUFFIX.len()].to_owned();
                match map.paths.get(&guid) {
                    Some(kept) => map.duplicates.push((guid, kept.clone(), asset)),
                    None => {
                        map.paths.insert(guid, asset);
                    }
                }
            }
        }
        Ok(map)
    }
}

fn collect_metas(project: &Path, relative: &str, metas: &mut Vec<String>) -> Result<()> {
    for entry in std::fs::read_dir(project.join(relative))? {
        let entry = entry?;
        let name = entry.file_name().to_string_lossy().into_owned();
        let path = format!("{relative}/{name}");
        if entry.file_type()?.is_dir() {
            collect_metas(project, &path, metas)?;
        } else if name.ends_with(META_SUFFIX) {
            metas.push(path);
        }
    }
    Ok(())
}

/// The `guid: <32 lowercase hex>` line in the head of a .meta file.
fn guid_of(meta_file: &Path) -> Result<Option<String>> {
    let mut head = Vec::new();
    std::fs::File::open(meta_file)?
        .take(META_HEAD_BYTES)
        .read_to_end(&mut head)?;
    let text = String::from_utf8_lossy(&head).replace("\r\n", "\n");
    Ok(text.split('\n').find_map(|line| {
        let value = line
            .strip_prefix("guid:")?
            .trim_matches(char::is_whitespace);
        let is_guid = value.len() == 32
            && value
                .bytes()
                .all(|byte| matches!(byte, b'0'..=b'9' | b'a'..=b'f'));
        is_guid.then(|| value.to_owned())
    }))
}
