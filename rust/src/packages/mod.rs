pub mod folder;

use std::collections::HashSet;
use std::io::{Cursor, Read, Seek, Write};
use std::path::Path;

use indexmap::IndexMap;
use sha2::{Digest, Sha256};
use zip::write::SimpleFileOptions;
use zip::{CompressionMethod, ZipArchive, ZipWriter};

use crate::datatrees::{file as data_tree_file, DataTreeDictionary, UtcDateTime};
use crate::error::{invalid_data, invalid_operation, Error, Result};
use crate::json::Json;

pub const ASSET_SCHEME: &str = "packdb";
pub const MAIN_RECORD_ID: &str = "R-Main";
pub const ASSETS_FOLDER: &str = "Assets";
pub const VARIANTS_FOLDER: &str = "Variants";
pub const METADATA_FOLDER: &str = "Metadata";
pub const RECORD_EXTENSION: &str = ".record";
pub const METADATA_KINDS: [&str; 6] = [
    "bitmap",
    "cubemap",
    "volume",
    "mesh",
    "shader",
    "gaussianSplat",
];

pub fn asset_url(signature: &str) -> String {
    format!("{ASSET_SCHEME}:///{signature}")
}

// RecordPackage.GetAssetSignature: the first path segment without its extension.
pub fn signature_from_url(url: &str) -> Result<Option<String>> {
    let prefix = format!("{ASSET_SCHEME}:///");
    let tail = url
        .strip_prefix(&prefix)
        .ok_or_else(|| invalid_data(format!("'{url}' is not a package asset url.")))?;
    if tail.is_empty() {
        return Ok(None);
    }
    Ok(Some(
        file_stem(tail.split('/').next().unwrap_or_default()).to_owned(),
    ))
}

// SkyFrost AssetUtil.GenerateHashSignature: lower-case hex SHA-256 of the bytes.
pub fn signature(bytes: &[u8]) -> String {
    Sha256::digest(bytes)
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect()
}

// Path.GetFileNameWithoutExtension: the last path segment up to its last dot.
pub(crate) fn file_stem(name: &str) -> &str {
    let file_name = name.rsplit('/').next().unwrap_or(name);
    file_name
        .rfind('.')
        .map_or(file_name, |dot| &file_name[..dot])
}

// Path.GetExtension without its dot; a trailing dot is no extension.
pub(crate) fn extension(name: &str) -> &str {
    let file_name = name.rsplit('/').next().unwrap_or(name);
    file_name.rfind('.').map_or("", |dot| &file_name[dot + 1..])
}

pub struct ResonitePackage<R> {
    archive: ZipArchive<R>,
    records: IndexMap<String, usize>,
    // Asset names match without case, and keep the spelling they were first seen with.
    assets: IndexMap<String, (String, usize)>,
    metadata: IndexMap<String, (String, usize)>,
    variants: IndexMap<String, IndexMap<String, usize>>,
}

impl ResonitePackage<std::fs::File> {
    pub fn open(path: impl AsRef<Path>) -> Result<Self> {
        Self::from_reader(std::fs::File::open(path)?)
    }
}

impl<R: Read + Seek> ResonitePackage<R> {
    pub fn from_reader(reader: R) -> Result<Self> {
        let archive = ZipArchive::new(reader)?;
        let mut package = Self {
            records: IndexMap::new(),
            assets: IndexMap::new(),
            metadata: IndexMap::new(),
            variants: IndexMap::new(),
            archive,
        };
        for index in 0..package.archive.len() {
            let name = package
                .archive
                .name_for_index(index)
                .unwrap_or_default()
                .to_owned();
            package.index(&name, index);
        }
        Ok(package)
    }

    // RecordPackage.Decode: folders match case-insensitively; anything else in the archive is ignored.
    fn index(&mut self, name: &str, entry: usize) {
        if name.ends_with('/') {
            return;
        }
        if ends_with_ignore_case(name, RECORD_EXTENSION) {
            self.records.insert(file_stem(name).to_owned(), entry);
            return;
        }
        let parts: Vec<&str> = name.split('/').collect();
        match parts.as_slice() {
            [folder, file] if folder.eq_ignore_ascii_case(ASSETS_FOLDER) => {
                let signature = file_stem(file);
                match self.assets.get_mut(&signature.to_lowercase()) {
                    Some(existing) => existing.1 = entry,
                    None => {
                        self.assets
                            .insert(signature.to_lowercase(), (signature.to_owned(), entry));
                    }
                }
            }
            [folder, signature, identifier] if folder.eq_ignore_ascii_case(VARIANTS_FOLDER) => {
                self.variants
                    .entry((*signature).to_owned())
                    .or_default()
                    .insert((*identifier).to_owned(), entry);
            }
            [folder, file] if folder.eq_ignore_ascii_case(METADATA_FOLDER) => {
                self.metadata.insert(
                    file_stem(file).to_owned(),
                    (extension(file).to_owned(), entry),
                );
            }
            _ => {}
        }
    }

    pub fn record_ids(&self) -> Vec<String> {
        self.records.keys().cloned().collect()
    }

    pub fn asset_signatures(&self) -> Vec<String> {
        self.assets
            .values()
            .map(|(signature, _)| signature.clone())
            .collect()
    }

    pub fn metadata_signatures(&self) -> Vec<String> {
        self.metadata.keys().cloned().collect()
    }

    pub fn variant_signatures(&self) -> Vec<String> {
        self.variants.keys().cloned().collect()
    }

    pub fn has_record(&self, record_id: &str) -> bool {
        self.records.contains_key(record_id)
    }

    pub fn has_asset(&self, signature: &str) -> bool {
        self.assets.contains_key(&signature.to_lowercase())
    }

    pub fn read_record(&mut self, record_id: &str) -> Result<Json> {
        let entry = *self.records.get(record_id).ok_or_else(|| {
            invalid_data(format!("The package has no {record_id}{RECORD_EXTENSION}."))
        })?;
        let record = Json::parse(&self.read_entry(entry)?)?;
        match record {
            Json::Object(_) => Ok(record),
            _ => Err(invalid_data(format!("{record_id} is not a JSON object."))),
        }
    }

    pub fn main_asset_signature(&mut self) -> Result<String> {
        let record = self.read_record(MAIN_RECORD_ID)?;
        let url = match record.get("assetUri") {
            Some(Json::String(url)) => url.clone(),
            None | Some(Json::Null) => {
                return Err(invalid_data("The main record has no assetUri."))
            }
            Some(other) => {
                return Err(invalid_data(format!(
                    "The main record's assetUri is a {}.",
                    other.kind_name()
                )))
            }
        };
        signature_from_url(&url)?
            .ok_or_else(|| invalid_data("The main record's assetUri names no asset."))
    }

    pub fn read_main_tree(&mut self) -> Result<DataTreeDictionary> {
        let signature = self.main_asset_signature()?;
        data_tree_file::read(&self.read_asset(&signature)?, None)
    }

    pub fn read_asset(&mut self, signature: &str) -> Result<Vec<u8>> {
        let entry = self
            .assets
            .get(&signature.to_lowercase())
            .map(|(_, entry)| *entry)
            .ok_or_else(|| invalid_data(format!("The package has no asset {signature}.")))?;
        self.read_entry(entry)
    }

    pub fn read_metadata(&mut self, signature: &str) -> Result<Option<(String, Json)>> {
        let Some((kind, entry)) = self.metadata.get(signature).cloned() else {
            return Ok(None);
        };
        Ok(Some((kind, Json::parse(&self.read_entry(entry)?)?)))
    }

    pub fn variants_of(&self, signature: &str) -> Vec<String> {
        self.variants
            .get(signature)
            .map(|variants| variants.keys().cloned().collect())
            .unwrap_or_default()
    }

    pub fn read_variant(&mut self, signature: &str, identifier: &str) -> Result<Vec<u8>> {
        let entry = self
            .variants
            .get(signature)
            .and_then(|variants| variants.get(identifier))
            .copied()
            .ok_or_else(|| {
                invalid_data(format!(
                    "The package has no variant {identifier} of {signature}."
                ))
            })?;
        self.read_entry(entry)
    }

    fn read_entry(&mut self, entry: usize) -> Result<Vec<u8>> {
        let mut file = self.archive.by_index(entry)?;
        let mut bytes = Vec::with_capacity(file.size().min(1 << 30) as usize);
        file.read_to_end(&mut bytes)?;
        Ok(bytes)
    }
}

fn ends_with_ignore_case(text: &str, suffix: &str) -> bool {
    text.len() >= suffix.len()
        && text.is_char_boundary(text.len() - suffix.len())
        && text[text.len() - suffix.len()..].eq_ignore_ascii_case(suffix)
}

// Writes a package the way FrooxEngine.PackageCreator does: assets stored, records and metadata deflated.
pub struct ResonitePackageWriter<W: Write + Seek> {
    archive: ZipWriter<W>,
    assets: HashSet<String>,
    metadata: HashSet<String>,
    records: HashSet<String>,
    manifest: Vec<(String, u64)>,
}

impl ResonitePackageWriter<std::fs::File> {
    pub fn create(path: impl AsRef<Path>) -> Result<Self> {
        Ok(Self::new(std::fs::File::create(path)?))
    }
}

impl ResonitePackageWriter<Cursor<Vec<u8>>> {
    pub fn in_memory() -> Self {
        Self::new(Cursor::new(Vec::new()))
    }
}

impl<W: Write + Seek> ResonitePackageWriter<W> {
    pub fn new(output: W) -> Self {
        Self {
            archive: ZipWriter::new(output),
            assets: HashSet::new(),
            metadata: HashSet::new(),
            records: HashSet::new(),
            manifest: Vec::new(),
        }
    }

    pub fn asset_manifest(&self) -> &[(String, u64)] {
        &self.manifest
    }

    pub fn write_asset(&mut self, bytes: &[u8]) -> Result<String> {
        let signature = signature(bytes);
        if self.assets.insert(signature.clone()) {
            self.write_entry(
                &format!("{ASSETS_FOLDER}/{signature}"),
                bytes,
                CompressionMethod::Stored,
            )?;
            self.manifest.push((signature.clone(), bytes.len() as u64));
        }
        Ok(signature)
    }

    pub fn write_metadata(&mut self, signature: &str, kind: &str, metadata: &Json) -> Result<()> {
        if !METADATA_KINDS.contains(&kind) {
            return Err(invalid_data(format!("'{kind}' is not a metadata kind.")));
        }
        if !self.metadata.insert(signature.to_owned()) {
            return Err(invalid_operation(format!(
                "Metadata for asset {signature} has already been added."
            )));
        }
        let text = metadata.to_text(false);
        self.write_entry(
            &format!("{METADATA_FOLDER}/{signature}.{kind}"),
            text.as_bytes(),
            CompressionMethod::Deflated,
        )
    }

    pub fn write_variant(&mut self, signature: &str, identifier: &str, bytes: &[u8]) -> Result<()> {
        self.write_entry(
            &format!("{VARIANTS_FOLDER}/{signature}/{identifier}"),
            bytes,
            CompressionMethod::Stored,
        )
    }

    pub fn write_record(&mut self, record: &Json) -> Result<()> {
        let id = match record.get("id") {
            Some(Json::String(id)) => id.clone(),
            _ => return Err(invalid_data("A record needs an id.")),
        };
        if !self.records.insert(id.clone()) {
            return Err(invalid_operation(format!(
                "Record {id} has already been written."
            )));
        }
        let text = record.to_text(false);
        self.write_entry(
            &format!("{id}{RECORD_EXTENSION}"),
            text.as_bytes(),
            CompressionMethod::Deflated,
        )
    }

    pub fn write_main_object_named(
        &mut self,
        tree: &DataTreeDictionary,
        name: &str,
        timestamp: UtcDateTime,
    ) -> Result<String> {
        self.write_main_object(tree, create_object_record(name, timestamp))
    }

    pub fn write_main_object(&mut self, tree: &DataTreeDictionary, record: Json) -> Result<String> {
        let bytes = data_tree_file::write(tree, data_tree_file::DataTreeCompression::Brotli)?;
        self.write_main_asset(&bytes, record)
    }

    // PackageCreator.BuildPackage writes the main tree last and leaves it out of the manifest.
    pub fn write_main_asset(&mut self, bytes: &[u8], mut record: Json) -> Result<String> {
        let signature = signature(bytes);
        if self.assets.insert(signature.clone()) {
            self.write_entry(
                &format!("{ASSETS_FOLDER}/{signature}"),
                bytes,
                CompressionMethod::Stored,
            )?;
        }
        if !matches!(record, Json::Object(_)) {
            return Err(invalid_data("A record is a JSON object."));
        }
        let manifest = self
            .manifest
            .iter()
            .map(|(hash, length)| {
                Json::Object(vec![
                    ("hash".into(), Json::string(hash.as_str())),
                    ("bytes".into(), Json::integer(*length)),
                ])
            })
            .collect();
        record.set("id", Json::string(MAIN_RECORD_ID));
        record.set("assetUri", Json::string(asset_url(&signature)));
        record.set("assetManifest", Json::Array(manifest));
        self.write_record(&record)?;
        Ok(signature)
    }

    pub fn finish(self) -> Result<W> {
        Ok(self.archive.finish()?)
    }

    fn write_entry(&mut self, name: &str, bytes: &[u8], method: CompressionMethod) -> Result<()> {
        let options = SimpleFileOptions::default()
            .compression_method(method)
            .large_file(bytes.len() as u64 >= u64::from(u32::MAX));
        self.archive.start_file(name, options)?;
        self.archive.write_all(bytes).map_err(Error::from)
    }
}

// The fields SkyFrost's Record serializes, as an engine-written R-Main.record carries them.
pub fn create_object_record(name: &str, timestamp: UtcDateTime) -> Json {
    let time = timestamp.to_string();
    let field = |key: &str, value: Json| (key.to_owned(), value);
    Json::Object(vec![
        field("id", Json::string(MAIN_RECORD_ID)),
        field("ownerId", Json::Null),
        field("assetUri", Json::Null),
        field(
            "version",
            Json::Object(vec![
                field("globalVersion", Json::integer(0)),
                field("localVersion", Json::integer(0)),
                field("lastModifyingUserId", Json::Null),
                field("lastModifyingMachineId", Json::Null),
            ]),
        ),
        field("name", Json::string(name)),
        field("description", Json::Null),
        field("recordType", Json::string("object")),
        field("ownerName", Json::Null),
        field("tags", Json::Null),
        field("path", Json::Null),
        field("thumbnailUri", Json::Null),
        field("lastModificationTime", Json::string(time.as_str())),
        field("creationTime", Json::string(time.as_str())),
        field("firstPublishTime", Json::Null),
        field("isDeleted", Json::Bool(false)),
        field("isPublic", Json::Bool(false)),
        field("isForPatrons", Json::Bool(false)),
        field("isListed", Json::Bool(false)),
        field("isReadOnly", Json::Bool(false)),
        field("visits", Json::integer(0)),
        field("rating", Json::integer(0)),
        field("randomOrder", Json::integer(0)),
        field("submissions", Json::Null),
        field("assetManifest", Json::Array(Vec::new())),
        field("migrationMetadata", Json::Null),
    ])
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::datatrees::DataTreeNode;

    #[test]
    fn signatures_come_from_urls() {
        assert_eq!(
            Some("abc".to_owned()),
            signature_from_url("packdb:///abc.bin/extra").unwrap()
        );
        assert_eq!(None, signature_from_url("packdb:///").unwrap());
        assert!(signature_from_url("resdb:///abc").is_err());
        assert_eq!(
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            signature(&[])
        );
    }

    #[test]
    fn a_written_package_reads_back() {
        let mut tree = DataTreeDictionary::new();
        tree.set("Object", DataTreeNode::String("Crate".into()));
        let mut writer = ResonitePackageWriter::in_memory();
        let asset = writer.write_asset(b"mesh bytes").unwrap();
        writer.write_variant(&asset, "lod1", b"smaller").unwrap();
        writer
            .write_metadata(
                &asset,
                "mesh",
                &Json::Object(vec![("vertexCount".into(), Json::integer(3))]),
            )
            .unwrap();
        let timestamp = UtcDateTime::parse_iso8601("2026-12-15T00:00:00Z").unwrap();
        let main = writer
            .write_main_object_named(&tree, "Crate", timestamp)
            .unwrap();
        let bytes = writer.finish().unwrap().into_inner();

        let mut package = ResonitePackage::from_reader(Cursor::new(bytes)).unwrap();
        assert_eq!(tree, package.read_main_tree().unwrap());
        assert_eq!(main, package.main_asset_signature().unwrap());
        assert_eq!(
            b"mesh bytes".to_vec(),
            package.read_asset(&asset.to_uppercase()).unwrap()
        );
        assert_eq!(
            b"smaller".to_vec(),
            package.read_variant(&asset, "lod1").unwrap()
        );
        assert_eq!("mesh", package.read_metadata(&asset).unwrap().unwrap().0);
        let record = package.read_record(MAIN_RECORD_ID).unwrap();
        let Some(Json::Array(manifest)) = record.get("assetManifest") else {
            panic!("no manifest")
        };
        assert_eq!(1, manifest.len());
    }
}
