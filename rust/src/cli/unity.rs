//! The `unity` subcommands: the Unity readers as JSON on stdout.

use std::io::Write;

use super::asset_files::{file_name, CliError};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::json::Json;
use resonite_assets::meshes::{meshx, ColorProfile};
use resonite_assets::unity::{
    bone_paths, json_form, unity_mesh_to_mesh, AssetBytes, UnityFile, UnityHumanDescription,
    UnityMaterial, UnityMesh, UnityMeshOptions, UnityPackage, UnityTextureImporter,
};
use resonite_assets::Error;

const USAGE: &str =
    "unity takes: package <file.unitypackage> | documents <file> | meta <file.meta> | material <file.mat> | texture-importer <file.meta> | documents-each <list file> | materials-each <list file> | texture-importers-each <list file> | mesh <file.asset> | mesh-to-meshx <file.asset> <out.meshx> [--bone-names <file> | --bone-paths <file>] [--vertex-colours linear|srgb] | human-description <file.meta> | human-descriptions-each <list file> | meshes-each <list file>";

pub fn run(arguments: &[&str], output: &mut dyn Write) -> Result<(), CliError> {
    match arguments {
        ["package", package] => write(
            output,
            &json_form::package(&UnityPackage::read_file(package, AssetBytes::None)?),
        ),
        ["documents", path] => write(output, &json_form::documents(&UnityFile::read_file(path)?)),
        ["meta", path] => write(output, &meta(path)?),
        ["material", path] => write(
            output,
            &json_form::material(&UnityMaterial::read_file(path)?),
        ),
        ["texture-importer", path] => write(
            output,
            &json_form::texture_importer(&UnityTextureImporter::read_file(path)?),
        ),
        ["documents-each", listing] => documents_each(listing, output),
        ["texture-importers-each", listing] => texture_importers_each(listing, output),
        ["mesh", path] => write(output, &json_form::mesh(&UnityMesh::read_file(path)?)?),
        ["mesh-to-meshx", path, target, options @ ..] => {
            mesh_to_meshx(path, target, options, output)
        }
        ["meshes-each", listing] => meshes_each(listing, output),
        ["human-description", path] => write(
            output,
            &json_form::human_description(&UnityHumanDescription::read_file(path)?),
        ),
        ["human-descriptions-each", listing] => human_descriptions_each(listing, output),
        ["materials-each", listing] => materials_each(listing, output),
        _ => Err(CliError::Usage(USAGE.into())),
    }
}

fn meta(path: &str) -> Result<Json, Error> {
    Ok(json_form::node(&UnityFile::read_meta(
        &std::fs::read(path)?,
        &file_name(path),
    )?))
}

/// Converts one Mesh asset to a .meshx and prints what it holds.
fn mesh_to_meshx(
    path: &str,
    target: &str,
    options: &[&str],
    output: &mut dyn Write,
) -> Result<(), CliError> {
    let mut conversion = UnityMeshOptions::default();
    let mut bone_path_file: Option<&str> = None;
    if options.len() % 2 == 1 {
        return Err(CliError::Usage(format!(
            "{} needs a value.",
            options[options.len() - 1]
        )));
    }
    for pair in options.chunks(2) {
        match pair[0] {
            "--bone-names" => {
                conversion.bone_names = Some(
                    std::fs::read_to_string(pair[1])?
                        .lines()
                        .map(str::to_owned)
                        .collect(),
                )
            }
            "--bone-paths" => bone_path_file = Some(pair[1]),
            "--vertex-colours" => {
                conversion.vertex_colour_profile = match pair[1] {
                    "linear" => ColorProfile::Linear,
                    "srgb" => ColorProfile::SRgb,
                    _ => {
                        return Err(CliError::Usage(
                            "--vertex-colours takes linear or srgb.".into(),
                        ))
                    }
                }
            }
            other => {
                return Err(CliError::Usage(format!(
                    "mesh-to-meshx has no option {other}."
                )))
            }
        }
    }
    let unity_mesh = UnityMesh::read_file(path)?;
    if let Some(file) = bone_path_file {
        if conversion.bone_names.is_some() {
            return Err(CliError::Usage(
                "Give --bone-names or --bone-paths, not both.".into(),
            ));
        }
        let text = std::fs::read_to_string(file)?;
        conversion.bone_names = Some(bone_paths::bone_names(&unity_mesh, text.lines())?);
    }
    let mesh = unity_mesh_to_mesh(&unity_mesh, &conversion)?;
    meshx::write_file(target, &mesh, AssetEncoding::Lz4)?;
    let count = |value: usize| Json::integer(value as i64);
    write(
        output,
        &Json::Object(vec![
            ("vertices".to_owned(), count(mesh.vertex_count())),
            ("submeshes".to_owned(), count(mesh.submeshes.len())),
            ("bones".to_owned(), count(mesh.bones.len())),
            ("blend_shapes".to_owned(), count(mesh.blend_shapes.len())),
            ("uv_channels".to_owned(), count(mesh.uv_channels.len())),
        ]),
    )
}

/// The run succeeds once every file was attempted, so a corpus compares file by file.
fn documents_each(listing: &str, output: &mut dyn Write) -> Result<(), CliError> {
    let text = std::fs::read_to_string(listing)?;
    for path in text.split('\n').map(|line| line.trim_end_matches('\r')) {
        if path.is_empty() {
            continue;
        }
        let is_meta = path.to_ascii_lowercase().ends_with(".meta");
        let read = if is_meta {
            meta(path).map(|tree| ("meta", tree))
        } else {
            UnityFile::read_file(path).map(|file| ("documents", json_form::documents(&file)))
        };
        let mut line = vec![("file".to_owned(), Json::string(path))];
        match read {
            Ok((key, tree)) => line.push((key.to_owned(), tree)),
            Err(Error::InvalidData(message)) => {
                line.push(("refused".to_owned(), Json::String(message)))
            }
            Err(error) => return Err(error.into()),
        }
        writeln!(output, "{}", Json::Object(line).to_text(false))?;
    }
    Ok(())
}

/// One JSON line per listed file: its Mesh, or why it was refused.
fn meshes_each(listing: &str, output: &mut dyn Write) -> Result<(), CliError> {
    let text = std::fs::read_to_string(listing)?;
    for path in text.split('\n').map(|line| line.trim_end_matches('\r')) {
        if path.is_empty() {
            continue;
        }
        let mut line = vec![("file".to_owned(), Json::string(path))];
        match UnityMesh::read_file(path).and_then(|mesh| json_form::mesh(&mesh)) {
            Ok(mesh) => line.push(("mesh".to_owned(), mesh)),
            Err(Error::InvalidData(message)) => {
                line.push(("refused".to_owned(), Json::String(message)))
            }
            Err(error) => return Err(error.into()),
        }
        writeln!(output, "{}", Json::Object(line).to_text(false))?;
    }
    Ok(())
}

/// One JSON line per listed .meta: its humanDescription, or why it was refused.
fn human_descriptions_each(listing: &str, output: &mut dyn Write) -> Result<(), CliError> {
    let text = std::fs::read_to_string(listing)?;
    for path in text.split('\n').map(|line| line.trim_end_matches('\r')) {
        if path.is_empty() {
            continue;
        }
        let mut line = vec![("file".to_owned(), Json::string(path))];
        match UnityHumanDescription::read_file(path) {
            Ok(description) => line.push((
                "human_description".to_owned(),
                json_form::human_description(&description),
            )),
            Err(Error::InvalidData(message)) => {
                line.push(("refused".to_owned(), Json::String(message)))
            }
            Err(error) => return Err(error.into()),
        }
        writeln!(output, "{}", Json::Object(line).to_text(false))?;
    }
    Ok(())
}

/// One JSON line per listed .meta: its TextureImporter, or why it was refused.
fn texture_importers_each(listing: &str, output: &mut dyn Write) -> Result<(), CliError> {
    let text = std::fs::read_to_string(listing)?;
    for path in text.split('\n').map(|line| line.trim_end_matches('\r')) {
        if path.is_empty() {
            continue;
        }
        let mut line = vec![("file".to_owned(), Json::string(path))];
        match UnityTextureImporter::read_file(path) {
            Ok(importer) => line.push((
                "texture_importer".to_owned(),
                json_form::texture_importer(&importer),
            )),
            Err(Error::InvalidData(message)) => {
                line.push(("refused".to_owned(), Json::String(message)))
            }
            Err(error) => return Err(error.into()),
        }
        writeln!(output, "{}", Json::Object(line).to_text(false))?;
    }
    Ok(())
}

/// One JSON line per listed file: its Material, or why it was refused.
fn materials_each(listing: &str, output: &mut dyn Write) -> Result<(), CliError> {
    let text = std::fs::read_to_string(listing)?;
    for path in text.split('\n').map(|line| line.trim_end_matches('\r')) {
        if path.is_empty() {
            continue;
        }
        let mut line = vec![("file".to_owned(), Json::string(path))];
        match UnityMaterial::read_file(path) {
            Ok(material) => line.push(("material".to_owned(), json_form::material(&material))),
            Err(Error::InvalidData(message)) => {
                line.push(("refused".to_owned(), Json::String(message)))
            }
            Err(error) => return Err(error.into()),
        }
        writeln!(output, "{}", Json::Object(line).to_text(false))?;
    }
    Ok(())
}

fn write(output: &mut dyn Write, tree: &Json) -> Result<(), CliError> {
    writeln!(output, "{}", tree.to_text(true))?;
    Ok(())
}
