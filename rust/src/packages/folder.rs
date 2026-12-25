use std::collections::HashSet;
use std::fs;
use std::io::{Read, Seek, Write};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use crate::datatrees::{typed_json, DataTreeNode};
use crate::error::{invalid_data, Result};
use crate::json::Json;
use crate::packages::{
    extension, file_stem, signature, signature_from_url, ResonitePackage, ResonitePackageWriter,
    ASSETS_FOLDER, MAIN_RECORD_ID, METADATA_FOLDER, RECORD_EXTENSION, VARIANTS_FOLDER,
};

pub const MAIN_TREE_FILE: &str = "R-Main.tree.json";

pub fn extract<R: Read + Seek>(
    package: &mut ResonitePackage<R>,
    folder: impl AsRef<Path>,
) -> Result<()> {
    let target = std::path::absolute(folder.as_ref())?;
    let existed = target.is_dir();
    // Inside an existing target, so the staged files are on its volume.
    let staging_parent = match target.parent() {
        Some(parent) if !existed => parent.to_path_buf(),
        _ => target.clone(),
    };
    fs::create_dir_all(&staging_parent)?;
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|elapsed| elapsed.as_nanos())
        .unwrap_or_default();
    let staging = staging_parent.join(format!(".extract-{}-{stamp}", std::process::id()));
    let outcome = extract_into(package, &staging).and_then(|()| {
        if existed {
            move_files(&staging, &target)
        } else {
            Ok(fs::rename(&staging, &target)?)
        }
    });
    let _ = fs::remove_dir_all(&staging);
    outcome
}

fn move_files(source: &Path, target: &Path) -> Result<()> {
    fs::create_dir_all(target)?;
    for entry in fs::read_dir(source)? {
        let entry = entry?;
        let moved = target.join(entry.file_name());
        if entry.file_type()?.is_dir() {
            move_files(&entry.path(), &moved)?;
        } else {
            fs::rename(entry.path(), moved)?;
        }
    }
    Ok(())
}

fn extract_into<R: Read + Seek>(package: &mut ResonitePackage<R>, folder: &Path) -> Result<()> {
    fs::create_dir(folder)?;
    for record_id in package.record_ids() {
        let record = package.read_record(&record_id)?;
        write_json(
            &folder.join(format!("{record_id}{RECORD_EXTENSION}")),
            &record,
        )?;
    }
    for signature in package.asset_signatures() {
        write_file(
            &folder.join(ASSETS_FOLDER).join(&signature),
            &package.read_asset(&signature)?,
        )?;
    }
    for signature in package.metadata_signatures() {
        if let Some((kind, metadata)) = package.read_metadata(&signature)? {
            write_json(
                &folder
                    .join(METADATA_FOLDER)
                    .join(format!("{signature}.{kind}")),
                &metadata,
            )?;
        }
    }
    for signature in package.variant_signatures() {
        for identifier in package.variants_of(&signature) {
            let bytes = package.read_variant(&signature, &identifier)?;
            write_file(
                &folder
                    .join(VARIANTS_FOLDER)
                    .join(&signature)
                    .join(&identifier),
                &bytes,
            )?;
        }
    }
    if package.has_record(MAIN_RECORD_ID) {
        let tree = DataTreeNode::Dictionary(package.read_main_tree()?);
        fs::write(
            folder.join(MAIN_TREE_FILE),
            typed_json::to_text(&tree, true),
        )?;
    }
    Ok(())
}

pub fn pack<W: Write + Seek>(folder: impl AsRef<Path>, output: W) -> Result<W> {
    let folder = folder.as_ref();
    let main_record =
        read_json_object(&folder.join(format!("{MAIN_RECORD_ID}{RECORD_EXTENSION}")))?;
    let old_main_signature = match main_record.get("assetUri") {
        Some(Json::String(url)) => signature_from_url(url)?,
        None | Some(Json::Null) => None,
        Some(other) => {
            return Err(invalid_data(format!(
                "The main record's assetUri is a {}.",
                other.kind_name()
            )))
        }
    };
    let tree_path = folder.join(MAIN_TREE_FILE);

    let mut writer = ResonitePackageWriter::new(output);
    for asset_name in assets_in_pack_order(folder, &main_record)? {
        if Some(&asset_name) == old_main_signature.as_ref() {
            continue;
        }
        let bytes = fs::read(folder.join(ASSETS_FOLDER).join(&asset_name))?;
        let actual = signature(&bytes);
        if actual != asset_name {
            return Err(invalid_data(format!(
                "Asset {asset_name} was changed: its bytes hash to {actual}."
            )));
        }
        writer.write_asset(&bytes)?;
    }
    for metadata_path in files_in(&folder.join(METADATA_FOLDER))? {
        let file_name = file_name_of(&metadata_path);
        writer.write_metadata(
            file_stem(&file_name),
            extension(&file_name),
            &read_json_object(&metadata_path)?,
        )?;
    }
    for signature_folder in folders_in(&folder.join(VARIANTS_FOLDER))? {
        let signature_name = file_name_of(&signature_folder);
        for variant_path in files_in(&signature_folder)? {
            writer.write_variant(
                &signature_name,
                &file_name_of(&variant_path),
                &fs::read(&variant_path)?,
            )?;
        }
    }
    for record_path in files_in(folder)? {
        let file_name = file_name_of(&record_path);
        let is_record = extension(&file_name).eq_ignore_ascii_case(&RECORD_EXTENSION[1..]);
        if is_record && file_stem(&file_name) != MAIN_RECORD_ID {
            writer.write_record(&read_json_object(&record_path)?)?;
        }
    }

    if tree_path.is_file() {
        let tree = typed_json::parse(&fs::read(&tree_path)?)?.into_dictionary()?;
        writer.write_main_object(&tree, main_record)?;
    } else if let Some(old_main) = &old_main_signature {
        writer.write_main_asset(
            &fs::read(folder.join(ASSETS_FOLDER).join(old_main))?,
            main_record,
        )?;
    } else {
        return Err(invalid_data(format!(
            "The folder has neither {MAIN_TREE_FILE} nor a main asset named by the main record."
        )));
    }
    writer.finish()
}

// Packs in memory first, so a refused folder leaves no half-written package behind.
pub fn pack_file(folder: impl AsRef<Path>, package: impl AsRef<Path>) -> Result<()> {
    let packed = pack(folder, std::io::Cursor::new(Vec::new()))?;
    fs::write(package, packed.into_inner())?;
    Ok(())
}

fn assets_in_pack_order(folder: &Path, main_record: &Json) -> Result<Vec<String>> {
    let assets_folder = folder.join(ASSETS_FOLDER);
    let mut listed = Vec::new();
    if let Some(Json::Array(manifest)) = main_record.get("assetManifest") {
        for entry in manifest {
            match entry.get("hash") {
                Some(Json::String(hash)) if assets_folder.join(hash).is_file() => {
                    listed.push(hash.clone())
                }
                None | Some(Json::Null) | Some(Json::String(_)) => {}
                Some(other) => {
                    return Err(invalid_data(format!(
                        "A manifest hash is a {}, not a string.",
                        other.kind_name()
                    )))
                }
            }
        }
    }
    let listed_set: HashSet<String> = listed.iter().cloned().collect();
    let unlisted = files_in(&assets_folder)?
        .into_iter()
        .map(|path| file_name_of(&path))
        .filter(|name| !listed_set.contains(name));
    Ok(listed
        .into_iter()
        .chain(unlisted.collect::<Vec<_>>())
        .collect())
}

fn sorted_entries(path: &Path, want_directories: bool) -> Result<Vec<PathBuf>> {
    if !path.is_dir() {
        return Ok(Vec::new());
    }
    let mut entries = Vec::new();
    for entry in fs::read_dir(path)? {
        let entry = entry?;
        if entry.file_type()?.is_dir() == want_directories {
            entries.push(entry.path());
        }
    }
    entries.sort();
    Ok(entries)
}

fn files_in(path: &Path) -> Result<Vec<PathBuf>> {
    sorted_entries(path, false)
}

fn folders_in(path: &Path) -> Result<Vec<PathBuf>> {
    sorted_entries(path, true)
}

pub(crate) fn file_name_of(path: &Path) -> String {
    path.file_name()
        .map(|name| name.to_string_lossy().into_owned())
        .unwrap_or_default()
}

fn read_json_object(path: &Path) -> Result<Json> {
    match Json::parse(&fs::read(path)?)? {
        object @ Json::Object(_) => Ok(object),
        _ => Err(invalid_data(format!(
            "{} is not a JSON object.",
            path.display()
        ))),
    }
}

fn write_json(path: &Path, json: &Json) -> Result<()> {
    write_file(path, json.to_text(true).as_bytes())
}

fn write_file(path: &Path, bytes: &[u8]) -> Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::write(path, bytes)?;
    Ok(())
}
