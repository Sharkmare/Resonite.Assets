use std::path::Path;

use resonite_assets::animations::{animj, animx, Animation};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::datatrees::file::{self as data_tree_file, DataTreeCompression};
use resonite_assets::datatrees::{bson, typed_json, DataTreeDictionary, DataTreeNode};
use resonite_assets::meshes::{meshx, Mesh};

pub enum CliError {
    Usage(String),
    Failed(resonite_assets::Error),
}

impl From<resonite_assets::Error> for CliError {
    fn from(error: resonite_assets::Error) -> Self {
        CliError::Failed(error)
    }
}

impl From<std::io::Error> for CliError {
    fn from(error: std::io::Error) -> Self {
        CliError::Failed(error.into())
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum FileFormat {
    MeshX,
    AnimX,
    AnimJ,
    Bson,
    DataTreeJson,
    DataTreeFile,
    Package,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum AssetKind {
    Mesh,
    Animation,
    DataTree,
    Package,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Encoding {
    Plain,
    Lz4,
    Lzma,
    Brotli,
}

pub fn format_of(path: &str) -> Result<FileFormat, CliError> {
    let extension = Path::new(path)
        .extension()
        .map(|extension| format!(".{}", extension.to_string_lossy().to_lowercase()));
    let extension = extension.unwrap_or_default();
    Ok(match extension.as_str() {
        ".meshx" => FileFormat::MeshX,
        ".animx" => FileFormat::AnimX,
        ".animj" => FileFormat::AnimJ,
        ".bson" => FileFormat::Bson,
        ".json" => FileFormat::DataTreeJson,
        ".brson" | ".lz4bson" | ".7zbson" | ".frdt" => FileFormat::DataTreeFile,
        ".resonitepackage" => FileFormat::Package,
        _ => {
            return Err(CliError::Usage(format!(
                "No asset format uses the extension '{extension}'."
            )))
        }
    })
}

pub fn kind_of(format: FileFormat) -> AssetKind {
    match format {
        FileFormat::MeshX => AssetKind::Mesh,
        FileFormat::AnimX | FileFormat::AnimJ => AssetKind::Animation,
        FileFormat::Bson | FileFormat::DataTreeJson | FileFormat::DataTreeFile => {
            AssetKind::DataTree
        }
        FileFormat::Package => AssetKind::Package,
    }
}

pub fn file_name(path: &str) -> String {
    Path::new(path)
        .file_name()
        .map(|name| name.to_string_lossy().into_owned())
        .unwrap_or_default()
}

pub fn parse_encoding(name: &str) -> Result<Encoding, CliError> {
    match name.to_lowercase().as_str() {
        "plain" => Ok(Encoding::Plain),
        "lz4" => Ok(Encoding::Lz4),
        "lzma" => Ok(Encoding::Lzma),
        "brotli" => Ok(Encoding::Brotli),
        _ => Err(CliError::Usage(format!(
            "'{name}' is not an encoding: use plain, lz4, lzma or brotli."
        ))),
    }
}

pub fn read_animation(path: &str) -> Result<Animation, CliError> {
    Ok(if format_of(path)? == FileFormat::AnimJ {
        animj::read_file(path)?
    } else {
        animx::read_file(path)?
    })
}

pub fn write_animation(
    path: &str,
    animation: &Animation,
    encoding: Option<Encoding>,
) -> Result<(), CliError> {
    if format_of(path)? == FileFormat::AnimJ {
        animj::write_file(path, animation)?;
    } else {
        animx::write_file(
            path,
            animation,
            to_asset_encoding(encoding, AssetEncoding::Lzma)?,
        )?;
    }
    Ok(())
}

pub fn write_mesh(path: &str, mesh: &Mesh, encoding: Option<Encoding>) -> Result<(), CliError> {
    meshx::write_file(path, mesh, to_asset_encoding(encoding, AssetEncoding::Lz4)?)?;
    Ok(())
}

pub fn read_data_tree(path: &str) -> Result<DataTreeDictionary, CliError> {
    Ok(match format_of(path)? {
        FileFormat::Bson => bson::read(&std::fs::read(path)?)?,
        FileFormat::DataTreeJson => typed_json::parse(&std::fs::read(path)?)?.into_dictionary()?,
        _ => data_tree_file::read_file(path)?,
    })
}

pub fn write_data_tree(
    path: &str,
    tree: &DataTreeDictionary,
    encoding: Option<Encoding>,
) -> Result<(), CliError> {
    match format_of(path)? {
        FileFormat::Bson => std::fs::write(path, bson::write(tree)?)?,
        FileFormat::DataTreeJson => std::fs::write(
            path,
            typed_json::to_text(&DataTreeNode::Dictionary(tree.clone()), true),
        )?,
        FileFormat::DataTreeFile => {
            let compression = match encoding {
                Some(chosen) => to_data_tree_compression(chosen)?,
                None => data_tree_file::headerless_compression_for(path)
                    .unwrap_or(DataTreeCompression::Brotli),
            };
            data_tree_file::write_file(path, tree, compression)?;
        }
        _ => {
            return Err(CliError::Usage(format!(
                "{} does not hold a data tree.",
                file_name(path)
            )))
        }
    }
    Ok(())
}

pub fn check_encoding_fits(path: &str, encoding: Option<Encoding>) -> Result<(), CliError> {
    let Some(chosen) = encoding else {
        return Ok(());
    };
    match format_of(path)? {
        FileFormat::MeshX | FileFormat::AnimX => {
            to_asset_encoding(Some(chosen), AssetEncoding::Plain).map(drop)
        }
        FileFormat::DataTreeFile => to_data_tree_compression(chosen).map(drop),
        _ => Err(CliError::Usage(format!(
            "{} has no encoding to choose.",
            extension_of(path)
        ))),
    }
}

fn extension_of(path: &str) -> String {
    Path::new(path)
        .extension()
        .map(|extension| format!(".{}", extension.to_string_lossy()))
        .unwrap_or_default()
}

fn to_asset_encoding(
    encoding: Option<Encoding>,
    default: AssetEncoding,
) -> Result<AssetEncoding, CliError> {
    match encoding {
        None => Ok(default),
        Some(Encoding::Plain) => Ok(AssetEncoding::Plain),
        Some(Encoding::Lz4) => Ok(AssetEncoding::Lz4),
        Some(Encoding::Lzma) => Ok(AssetEncoding::Lzma),
        Some(Encoding::Brotli) => Err(CliError::Usage(
            "MeshX and AnimX are stored plain, lz4 or lzma.".into(),
        )),
    }
}

fn to_data_tree_compression(encoding: Encoding) -> Result<DataTreeCompression, CliError> {
    match encoding {
        Encoding::Lz4 => Ok(DataTreeCompression::Lz4),
        Encoding::Lzma => Ok(DataTreeCompression::Lzma),
        Encoding::Brotli => Ok(DataTreeCompression::Brotli),
        Encoding::Plain => Err(CliError::Usage(
            "A data tree file is stored lz4, lzma or brotli; write .bson for the plain tree."
                .into(),
        )),
    }
}
