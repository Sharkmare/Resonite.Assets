mod asset_files;
mod describe;
mod image;
mod model_check;
mod unity;

use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use asset_files::{
    check_encoding_fits, format_of, kind_of, parse_encoding, AssetKind, CliError, Encoding,
};
use resonite_assets::datatrees::{typed_json, DataTreeNode};
use resonite_assets::meshes::meshx;
use resonite_assets::packages::{folder, ResonitePackage};

pub const SUCCEEDED: i32 = 0;
pub const FAILED: i32 = 1;
pub const MISUSED: i32 = 2;

const USAGE: &str = "usage:
  resonite-assets info <file>
  resonite-assets convert <input> <output> [--encoding plain|lz4|lzma|brotli]
  resonite-assets package tree <package> [<output>]
  resonite-assets package extract <package> <folder>
  resonite-assets package pack <folder> <package>
  resonite-assets unity package <file.unitypackage>
  resonite-assets unity documents <file> | unity meta <file.meta> | unity documents-each <list file>
  resonite-assets image decode <file> | image to-png <input> <output.png> | image to-dds <input> <output.dds> [--storage bgra8|rgba16f|rgba32f] [--filter NAME] [--edge wrap|clamp] [--colour-space srgb|linear] [--normal-map] [--alpha-cutoff N] | image atlas <file>
  resonite-assets check <model> [--import-vertex-colours] [--fixed ID[,ID]] [--fail-on ID[,ID]] [--expect-materials <file.json>] [--accept-strip NAME] [--accept-strips-below UNITS] [--blender <blender.exe>]

The extension names the format: .meshx, .animx, .animj, .bson, .json (data tree as typed JSON),
.brson, .lz4bson, .7zbson, .frdt (data tree files) and .resonitepackage.
convert stays within one kind: mesh to mesh, animation to animation, data tree to data tree.
check reads .glb, .gltf, .fbx or .blend and prints what Resonite's model import does to it; exit 3 means it would not import.
";

pub fn run(arguments: &[String], output: &mut dyn Write, errors: &mut dyn Write) -> i32 {
    let arguments: Vec<&str> = arguments.iter().map(String::as_str).collect();
    let outcome = match arguments.as_slice() {
        ["check", model, options @ ..] => match model_check::run(model, options, output) {
            Ok(code) => return code,
            Err(error) => Err(error),
        },
        ["info", path] => describe::file(path, output),
        ["unity", unity_arguments @ ..] => unity::run(unity_arguments, output),
        ["image", image_arguments @ ..] => image::run(image_arguments, output),
        ["convert", input, target, options @ ..] => encoding_option(options).and_then(|encoding| {
            check_convertible(input, target, encoding)?;
            write_whole(target, |staged| convert(input, staged, encoding))
        }),
        ["package", "tree", package] => print_main_tree(package, output),
        ["package", "tree", package, target] => write_main_tree(package, target),
        ["package", "extract", package, target_folder] => ResonitePackage::open(package)
            .and_then(|mut opened| folder::extract(&mut opened, target_folder))
            .map_err(CliError::from),
        ["package", "pack", source_folder, package] => write_whole(package, |staged| {
            folder::pack_file(source_folder, staged).map_err(CliError::from)
        }),
        _ => {
            let _ = errors.write_all(USAGE.as_bytes());
            return MISUSED;
        }
    };
    match outcome {
        Ok(()) => SUCCEEDED,
        Err(CliError::Usage(message)) => {
            let _ = writeln!(errors, "{message}");
            MISUSED
        }
        Err(CliError::Failed(error)) => {
            let _ = writeln!(errors, "{error}");
            FAILED
        }
    }
}

fn print_main_tree(package: &str, output: &mut dyn Write) -> Result<(), CliError> {
    let tree = ResonitePackage::open(package)?.read_main_tree()?;
    writeln!(
        output,
        "{}",
        typed_json::to_text(&DataTreeNode::Dictionary(tree), true)
    )
    .map_err(resonite_assets::Error::from)?;
    Ok(())
}

fn write_main_tree(package: &str, target: &str) -> Result<(), CliError> {
    if kind_of(format_of(target)?) != AssetKind::DataTree {
        return Err(CliError::Usage(format!(
            "{} is not a data tree format.",
            asset_files::file_name(target)
        )));
    }
    let tree = ResonitePackage::open(package)?.read_main_tree()?;
    write_whole(target, |staged| {
        asset_files::write_data_tree(staged, &tree, None)
    })
}

// Checked before the input is opened, so a bad argument exits 2 even when the input is broken.
fn check_convertible(
    input: &str,
    target: &str,
    encoding: Option<Encoding>,
) -> Result<(), CliError> {
    let kind = kind_of(format_of(input)?);
    if kind != kind_of(format_of(target)?) {
        return Err(CliError::Usage(format!(
            "{} and {} hold different kinds of asset.",
            asset_files::file_name(input),
            asset_files::file_name(target)
        )));
    }
    if kind == AssetKind::Package {
        return Err(CliError::Usage(
            "Packages are rebuilt with 'package extract' and 'package pack'.".into(),
        ));
    }
    check_encoding_fits(target, encoding)
}

// A failed write leaves no file behind.
fn write_whole(
    target: &str,
    write: impl FnOnce(&str) -> Result<(), CliError>,
) -> Result<(), CliError> {
    let staged = staged_path(Path::new(target));
    let staged_text = staged.to_string_lossy().into_owned();
    let outcome =
        write(&staged_text).and_then(|()| std::fs::rename(&staged, target).map_err(CliError::from));
    let _ = std::fs::remove_file(&staged);
    outcome
}

fn staged_path(target: &Path) -> PathBuf {
    let folder = target
        .parent()
        .filter(|parent| !parent.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    let extension = target
        .extension()
        .map(|extension| format!(".{}", extension.to_string_lossy()))
        .unwrap_or_default();
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|elapsed| elapsed.as_nanos())
        .unwrap_or_default();
    folder.join(format!(".staged-{}-{stamp}{extension}", std::process::id()))
}

fn convert(input: &str, target: &str, encoding: Option<Encoding>) -> Result<(), CliError> {
    match kind_of(format_of(input)?) {
        AssetKind::Mesh => asset_files::write_mesh(target, &meshx::read_file(input)?, encoding),
        AssetKind::Animation => {
            asset_files::write_animation(target, &asset_files::read_animation(input)?, encoding)
        }
        AssetKind::DataTree => {
            asset_files::write_data_tree(target, &asset_files::read_data_tree(input)?, encoding)
        }
        AssetKind::Package => unreachable!("check_convertible refuses packages"),
    }
}

fn encoding_option(options: &[&str]) -> Result<Option<Encoding>, CliError> {
    match options {
        [] => Ok(None),
        ["--encoding", name] => parse_encoding(name).map(Some),
        _ => Err(CliError::Usage(format!(
            "Unknown options: {}",
            options.join(" ")
        ))),
    }
}
