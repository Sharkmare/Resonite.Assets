//! A .unitypackage read in one forward pass, as seeking back would decompress again per asset.

use std::collections::HashMap;
use std::fs::File;
use std::io::{BufRead, BufReader, Read, Seek, SeekFrom};
use std::path::{Component, Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use crate::ordered_map::OrderedMap;
use flate2::bufread::GzDecoder;
use sha2::{Digest, Sha256};

use super::documents::is_text_serialized;
use super::guid_map::GuidMap;
use super::tar::{MemberKind, TarReader};
use crate::error::{invalid_data, Error, Result};

const TRAILER_REFUSAL: &str = "the gzip stream does not end with the trailer of its one member: it is cut short, its CRC or length is wrong, or more data follows.";
const PATHNAME: &str = "pathname";
const ASSET: &str = "asset";
const META: &str = "asset.meta";
const PREVIEW: &str = "preview.png";
const ICON: &str = ".icon.png";
const APPLE_DOUBLE_PREFIX: &str = "._";
const APPLE_DOUBLE_MAGIC: [u8; 4] = [0x00, 0x05, 0x16, 0x07];
const GZIP_MAGIC: [u8; 2] = [0x1F, 0x8B];
const COPY_CHUNK: usize = 1 << 16;
const YAML_MAGIC_PREFIX: usize = b"%YAML".len() + 3;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AssetBytes {
    All,
    /// Keep only what the document reader reads, hashing and measuring models, images and binary assets.
    TextSerialized,
    None,
}

/// A macOS AppleDouble `._<member>` file, which Unity skips on import.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityAppleDouble {
    pub member: String,
    pub length: u64,
    pub sha256: String,
}

/// The package icon Unity stores as `.icon.png` beside the GUID folders.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityPackageIcon {
    pub length: u64,
    pub sha256: String,
}

/// A project folder's entry has a pathname and a .meta and no asset.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityPackageEntry {
    pub guid: String,
    pub path: String,
    pub pathname_extra_lines: Vec<String>,
    pub meta: Option<Vec<u8>>,
    pub has_asset: bool,
    pub asset_length: u64,
    pub asset_sha256: Option<String>,
    pub asset: Option<Vec<u8>>,
    pub has_preview: bool,
    pub apple_double: Vec<UnityAppleDouble>,
}

impl UnityPackageEntry {
    pub fn is_folder(&self) -> bool {
        !self.has_asset
    }
}

#[derive(Default)]
struct Folder {
    pathname: Option<Vec<u8>>,
    meta: Option<Vec<u8>>,
    has_asset: bool,
    has_preview: bool,
    apple_double: Vec<UnityAppleDouble>,
    asset: Option<Vec<u8>>,
    asset_length: u64,
    asset_sha256: Option<String>,
}

fn is_member_kind(kind: &str) -> bool {
    [PATHNAME, ASSET, META, PREVIEW].contains(&kind)
}

pub struct UnityPackage {
    pub entries: Vec<UnityPackageEntry>,
    pub icon: Option<UnityPackageIcon>,
}

fn is_guid(text: &str) -> bool {
    text.len() == 32
        && text
            .bytes()
            .all(|byte| matches!(byte, b'0'..=b'9' | b'a'..=b'f'))
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn read_all(data: &mut dyn Read) -> Result<Vec<u8>> {
    let mut bytes = Vec::new();
    data.read_to_end(&mut bytes)?;
    Ok(bytes)
}

/// Visits each file of a GUID folder with its kind, and the folder itself with None.
fn for_each_member(
    stream: impl Read,
    source: &str,
    mut visit: impl FnMut(&str, Option<&str>, &mut dyn Read) -> Result<()>,
) -> Result<()> {
    // One gzip member: a second one is refused, as more data after the trailer.
    let mut tar = TarReader::new(GzDecoder::new(BufReader::new(stream)));
    let outcome = (|| -> Result<()> {
        while let Some(member) = tar.next_member()? {
            let mut name = member.name.as_str();
            if let Some(rest) = name.strip_prefix("./") {
                name = rest;
            }
            if name.is_empty() || name == "." || name == "./" {
                continue;
            }
            if matches!(member.kind, MemberKind::RegularFile) && name == ICON {
                visit("", Some(ICON), &mut tar.data(&member))?;
                continue;
            }
            let parts: Vec<&str> = name.trim_end_matches('/').split('/').collect();
            let guid = parts[0];
            if !is_guid(guid) {
                return Err(invalid_data(format!(
                    "{source}: the member '{}' is not under a folder named by a 32-digit lowercase hex GUID.",
                    member.name
                )));
            }
            match member.kind {
                MemberKind::Directory => {
                    if parts.len() != 1 {
                        return Err(invalid_data(format!(
                            "{source}: the member '{}' is a folder inside a GUID folder.",
                            member.name
                        )));
                    }
                    visit(guid, None, &mut std::io::empty())?;
                    continue;
                }
                MemberKind::Other(kind) => {
                    return Err(invalid_data(format!(
                        "{source}: the member '{}' is a {kind}, not a file.",
                        member.name
                    )))
                }
                MemberKind::RegularFile => {}
            }
            let kind = if parts.len() == 2 { parts[1] } else { "" };
            let apple_double = kind
                .strip_prefix(APPLE_DOUBLE_PREFIX)
                .is_some_and(is_member_kind);
            if !apple_double && !is_member_kind(kind) {
                return Err(invalid_data(format!(
                    "{source}: the member '{}' is not one of pathname, asset, asset.meta or preview.png in a GUID folder, or the AppleDouble file of one.",
                    member.name
                )));
            }
            let (guid, kind) = (guid.to_owned(), kind.to_owned());
            if apple_double {
                let bytes = read_all(&mut tar.data(&member))?;
                if !bytes.starts_with(&APPLE_DOUBLE_MAGIC) {
                    return Err(invalid_data(format!(
                        "{source}: the member '{}' is named as macOS AppleDouble metadata but does not begin with its magic number 00051607.",
                        member.name
                    )));
                }
                visit(&guid, Some(&kind), &mut bytes.as_slice())?;
                continue;
            }
            visit(&guid, Some(&kind), &mut tar.data(&member))?;
        }
        // Reads on to the gzip trailer, so a package cut short after its last member is caught.
        let decoder = tar.source_mut();
        match std::io::copy(decoder, &mut std::io::sink()) {
            Err(error) if error.kind() == std::io::ErrorKind::UnexpectedEof => {
                return Err(invalid_data(format!("{source}: {TRAILER_REFUSAL}")))
            }
            copied => copied?,
        };
        if !decoder.get_mut().fill_buf()?.is_empty() {
            return Err(invalid_data(format!("{source}: {TRAILER_REFUSAL}")));
        }
        Ok(())
    })();
    outcome.map_err(|error| match error {
        Error::InvalidData(message) if message.starts_with(&format!("{source}:")) => {
            Error::InvalidData(message)
        }
        Error::InvalidData(message) => invalid_data(format!("{source}: {message}")),
        Error::EndOfStream => invalid_data(format!("{source}: the archive ends inside a member.")),
        Error::Io(io) if io.kind() == std::io::ErrorKind::UnexpectedEof => {
            invalid_data(format!("{source}: the archive ends inside a member."))
        }
        Error::Io(io)
            if io.kind() == std::io::ErrorKind::InvalidInput
                || io.kind() == std::io::ErrorKind::InvalidData =>
        {
            invalid_data(format!("{source}: the gzip stream is malformed: {io}"))
        }
        other => other,
    })
}

fn check_gzip_magic(stream: &mut (impl Read + Seek), source: &str) -> Result<()> {
    let start = stream.stream_position()?;
    let mut magic = [0u8; 2];
    let mut read = 0;
    while read < magic.len() {
        let count = stream.read(&mut magic[read..])?;
        if count == 0 {
            break;
        }
        read += count;
    }
    stream.seek(SeekFrom::Start(start))?;
    if read < magic.len() || magic != GZIP_MAGIC {
        return Err(invalid_data(format!(
            "{source}: not gzip-compressed (a .unitypackage is a gzip-compressed tar)."
        )));
    }
    Ok(())
}

/// Older editors add lines (a two-digit flag) after the project path, which are kept unread.
fn pathname(bytes: &[u8], guid: &str, source: &str) -> Result<(String, Vec<String>)> {
    let text = std::str::from_utf8(bytes)
        .map_err(|_| invalid_data(format!("{source}: the pathname of {guid} is not UTF-8.")))?
        .replace("\r\n", "\n");
    let mut lines = text.split('\n');
    let path = lines.next().unwrap_or_default().trim().to_owned();
    let mut extra: Vec<String> = lines.map(str::to_owned).collect();
    if extra.last().is_some_and(String::is_empty) {
        extra.pop();
    }
    if path.is_empty() {
        return Err(invalid_data(format!(
            "{source}: the pathname of {guid} is empty."
        )));
    }
    if path.starts_with('/')
        || path.contains('\\')
        || path.contains(':')
        || path
            .split('/')
            .any(|part| part.is_empty() || part == "." || part == "..")
    {
        return Err(invalid_data(format!(
            "{source}: the pathname '{path}' of {guid} is not a relative project path (absolute, a drive, a backslash, an empty, '.' or '..' part)."
        )));
    }
    Ok((path, extra))
}

fn digest(data: &mut dyn Read, keep: AssetBytes) -> Result<(Option<Vec<u8>>, u64, String)> {
    let mut hash = Sha256::new();
    let mut kept: Option<Vec<u8>> = (keep != AssetBytes::None).then(Vec::new);
    let mut buffer = vec![0u8; COPY_CHUNK];
    let mut length: u64 = 0;
    let mut decided = keep != AssetBytes::TextSerialized;
    loop {
        let read = data.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hash.update(&buffer[..read]);
        if let Some(kept) = kept.as_mut() {
            kept.extend_from_slice(&buffer[..read]);
        }
        length += read as u64;
        if !decided && length >= YAML_MAGIC_PREFIX as u64 {
            decided = true;
            if !kept.as_deref().is_some_and(is_text_serialized) {
                kept = None;
            }
        }
    }
    if !decided && !kept.as_deref().is_some_and(is_text_serialized) {
        kept = None;
    }
    Ok((kept, length, hex(&hash.finalize())))
}

fn once(existing: &Option<Vec<u8>>, guid: &str, kind: &str, source: &str) -> Result<()> {
    if existing.is_some() {
        return Err(invalid_data(format!(
            "{source}: the folder {guid} holds two {kind} files."
        )));
    }
    Ok(())
}

fn source_name(path: &Path) -> String {
    path.file_name()
        .map(|name| name.to_string_lossy().into_owned())
        .unwrap_or_default()
}

impl UnityPackage {
    pub fn entry(&self, guid: &str) -> Option<&UnityPackageEntry> {
        self.entries.iter().find(|entry| entry.guid == guid)
    }

    pub fn entry_at(&self, path: &str) -> Option<&UnityPackageEntry> {
        self.entries.iter().find(|entry| entry.path == path)
    }

    pub fn guid_map(&self) -> GuidMap {
        GuidMap::from_entries(&self.entries)
    }

    pub fn read_file(path: impl AsRef<Path>, keep: AssetBytes) -> Result<UnityPackage> {
        let path = path.as_ref();
        let mut stream = BufReader::new(File::open(path)?);
        let source = source_name(path);
        check_gzip_magic(&mut stream, &source)?;
        UnityPackage::read(stream, keep, &source)
    }

    pub fn read(stream: impl Read, keep: AssetBytes, source: &str) -> Result<UnityPackage> {
        let mut folders: OrderedMap<String, Folder> = OrderedMap::new();
        let mut icon: Option<UnityPackageIcon> = None;
        for_each_member(stream, source, |guid, kind, data| {
            if kind == Some(ICON) {
                if icon.is_some() {
                    return Err(invalid_data(format!(
                        "{source}: the package holds two {ICON} files."
                    )));
                }
                let (_, length, sha256) = digest(data, AssetBytes::None)?;
                icon = Some(UnityPackageIcon { length, sha256 });
                return Ok(());
            }
            let folder = folders.get_or_insert_with(guid.to_owned(), Folder::default);
            match kind {
                None => {}
                Some(PATHNAME) => {
                    once(&folder.pathname, guid, PATHNAME, source)?;
                    folder.pathname = Some(read_all(data)?);
                }
                Some(META) => {
                    once(&folder.meta, guid, META, source)?;
                    folder.meta = Some(read_all(data)?);
                }
                Some(PREVIEW) => {
                    if folder.has_preview {
                        return Err(invalid_data(format!(
                            "{source}: the folder {guid} holds two {PREVIEW} files."
                        )));
                    }
                    folder.has_preview = true;
                }
                Some(kind) if kind.starts_with(APPLE_DOUBLE_PREFIX) => {
                    let member = &kind[APPLE_DOUBLE_PREFIX.len()..];
                    if folder.apple_double.iter().any(|item| item.member == member) {
                        return Err(invalid_data(format!(
                            "{source}: the folder {guid} holds two {kind} files."
                        )));
                    }
                    let (_, length, sha256) = digest(data, AssetBytes::None)?;
                    folder.apple_double.push(UnityAppleDouble {
                        member: member.to_owned(),
                        length,
                        sha256,
                    });
                }
                Some(_) => {
                    if folder.has_asset {
                        return Err(invalid_data(format!(
                            "{source}: the folder {guid} holds two {ASSET} files."
                        )));
                    }
                    let (asset, length, sha256) = digest(data, keep)?;
                    folder.asset = asset;
                    folder.asset_length = length;
                    folder.asset_sha256 = Some(sha256);
                    folder.has_asset = true;
                }
            }
            Ok(())
        })?;
        let mut entries = Vec::new();
        let mut guid_of_path: HashMap<String, String> = HashMap::new();
        for (guid, folder) in folders {
            let Some(pathname_bytes) = folder.pathname else {
                if folder.has_asset
                    || folder.meta.is_some()
                    || folder.has_preview
                    || !folder.apple_double.is_empty()
                {
                    return Err(invalid_data(format!(
                        "{source}: the folder {guid} has files but no pathname, so its asset has no place in the project."
                    )));
                }
                continue;
            };
            let (path, extra) = pathname(&pathname_bytes, &guid, source)?;
            if let Some(other) = guid_of_path.get(&path) {
                return Err(invalid_data(format!(
                    "{source}: the folders {other} and {guid} both name the path '{path}'."
                )));
            }
            guid_of_path.insert(path.clone(), guid.clone());
            entries.push(UnityPackageEntry {
                guid,
                path,
                pathname_extra_lines: extra,
                meta: folder.meta,
                has_asset: folder.has_asset,
                asset_length: folder.asset_length,
                asset_sha256: folder.asset_sha256,
                asset: folder.asset,
                has_preview: folder.has_preview,
                apple_double: folder.apple_double,
            });
        }
        Ok(UnityPackage { entries, icon })
    }

    /// Lays every asset and its .meta out as the editor would and returns their GUID map.
    pub fn extract(package_path: impl AsRef<Path>, directory: impl AsRef<Path>) -> Result<GuidMap> {
        let package_path = package_path.as_ref();
        std::fs::create_dir_all(directory.as_ref())?;
        let root = directory.as_ref().canonicalize()?;
        let stamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|elapsed| elapsed.as_nanos())
            .unwrap_or_default();
        let staging = root.join(format!(
            ".unitypackage-staging-{}-{stamp}",
            std::process::id()
        ));
        std::fs::create_dir_all(&staging)?;
        let outcome = extract_into(package_path, &root, &staging);
        let _ = std::fs::remove_dir_all(&staging);
        outcome
    }
}

fn extract_into(package_path: &Path, root: &Path, staging: &Path) -> Result<GuidMap> {
    let source = source_name(package_path);
    let mut stream = BufReader::new(File::open(package_path)?);
    check_gzip_magic(&mut stream, &source)?;
    let mut pathnames: OrderedMap<String, String> = OrderedMap::new();
    for_each_member(stream, &source, |guid, kind, data| {
        match kind {
            Some(PATHNAME) => {
                let (path, _) = pathname(&read_all(data)?, guid, &source)?;
                pathnames.insert(guid.to_owned(), path);
            }
            Some(kind @ (ASSET | META)) => {
                let mut staged = File::create(staging.join(format!("{guid}.{kind}")))?;
                std::io::copy(data, &mut staged)?;
            }
            _ => {}
        }
        Ok(())
    })?;
    let mut written = GuidMap::default();
    for (guid, path) in pathnames {
        let target: PathBuf = root.join(&path);
        let stays_inside = target.starts_with(root)
            && Path::new(&path)
                .components()
                .all(|component| matches!(component, Component::Normal(_)));
        if !stays_inside {
            return Err(invalid_data(format!(
                "{source}: the path '{path}' of {guid} leads outside the target directory."
            )));
        }
        written.paths.insert(guid.clone(), path);
        let staged_asset = staging.join(format!("{guid}.{ASSET}"));
        if !staged_asset.exists() {
            continue;
        }
        if let Some(parent) = target.parent() {
            std::fs::create_dir_all(parent)?;
        }
        std::fs::rename(&staged_asset, &target)?;
        let staged_meta = staging.join(format!("{guid}.{META}"));
        if staged_meta.exists() {
            let mut meta_target = target.into_os_string();
            meta_target.push(".meta");
            std::fs::rename(&staged_meta, meta_target)?;
        }
    }
    Ok(written)
}
