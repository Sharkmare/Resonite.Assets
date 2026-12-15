use std::collections::BTreeMap;
use std::io::Write;
use std::path::{Path, PathBuf};

use resonite_assets::import_checks::{
    self, BlendCheckOptions, ImportCheckOptions, ImportCheckReport,
};
use resonite_assets::json::Json;

use super::asset_files::CliError;
use super::SUCCEEDED;

// The check ran and the engine would refuse the file or crash on it.
pub const REFUSED: i32 = 3;
// The check ran and reported a finding the caller named with --fail-on.
pub const FLAGGED: i32 = 4;

#[derive(Clone, Copy, PartialEq, Eq)]
enum ModelKind {
    Gltf,
    Fbx,
    Blend,
}

#[derive(Default)]
struct CheckArguments {
    import_vertex_colours: bool,
    fixed_findings: Vec<String>,
    blender: Option<PathBuf>,
    fail_on: Vec<String>,
    accepted_strips: Vec<String>,
    accept_strips_below: f32,
    expected_materials: BTreeMap<String, Vec<String>>,
}

/// resonite-assets check; arguments are validated before the model opens, so a bad one exits 2.
pub fn run(model: &str, arguments: &[&str], output: &mut dyn Write) -> Result<i32, CliError> {
    let kind = kind_of(model)?;
    let parsed = parse_arguments(arguments, kind)?;
    let import = ImportCheckOptions {
        import_vertex_colours: parsed.import_vertex_colours,
        fixed_findings: parsed
            .fixed_findings
            .into_iter()
            .filter(|id| match kind {
                ModelKind::Gltf => import_checks::FINDING_IDS.contains(&id.as_str()),
                ModelKind::Fbx => import_checks::FBX_CHECK_FINDING_IDS.contains(&id.as_str()),
                ModelKind::Blend => true,
            })
            .collect(),
        expected_materials: parsed.expected_materials,
        accepted_strips: parsed.accepted_strips,
        accept_strips_below: parsed.accept_strips_below,
    };
    let (report, mut document) = if kind == ModelKind::Blend {
        let options = BlendCheckOptions {
            import,
            blender: parsed.blender,
            ..BlendCheckOptions::default()
        };
        let blend_report = import_checks::check_blend(Path::new(model), &options)?;
        let blender = blend_report.blender.map_or(Json::Null, |path| {
            Json::String(path.to_string_lossy().into_owned())
        });
        let exit_code = blend_report
            .export_exit_code
            .map_or(Json::Null, |code| Json::Number(code.to_string()));
        let document = vec![
            ("imports".to_owned(), imports(&blend_report.report)),
            ("blender".to_owned(), blender),
            ("export_exit_code".to_owned(), exit_code),
        ];
        (blend_report.report, document)
    } else {
        let report = if kind == ModelKind::Fbx {
            import_checks::check_fbx_file(model, &import)?
        } else {
            import_checks::check_file(model, &import)?
        };
        let document = vec![("imports".to_owned(), imports(&report))];
        (report, document)
    };
    let findings = report
        .findings
        .iter()
        .map(|finding| (finding.id.clone(), Json::Number(finding.count.to_string())))
        .collect();
    document.push(("findings".to_owned(), Json::Object(findings)));
    let names: Vec<(String, Json)> = report
        .findings
        .iter()
        .filter(|finding| !finding.names.is_empty())
        .map(|finding| {
            let items = finding.names.iter().cloned().map(Json::String).collect();
            (finding.id.clone(), Json::Array(items))
        })
        .collect();
    if !names.is_empty() {
        document.push(("names".to_owned(), Json::Object(names)));
    }
    writeln!(output, "{}", Json::Object(document).to_text(true))
        .map_err(resonite_assets::Error::from)?;
    Ok(if !report.imports_at_all() {
        REFUSED
    } else if report
        .findings
        .iter()
        .any(|finding| parsed.fail_on.contains(&finding.id))
    {
        FLAGGED
    } else {
        SUCCEEDED
    })
}

fn distance(text: &str) -> Result<f32, CliError> {
    match text.parse::<f32>() {
        Ok(distance) if distance.is_finite() && distance >= 0.0 => Ok(distance),
        _ => Err(CliError::Usage(format!(
            "--accept-strips-below takes a distance in mesh units, zero or more, not '{text}'."
        ))),
    }
}

fn expected_materials(path: &str) -> Result<BTreeMap<String, Vec<String>>, CliError> {
    let expected = import_checks::read_expected_materials(Path::new(path))
        .map_err(|error| CliError::Usage(format!("--expect-materials: {error}")))?;
    let mut unknown: Vec<&str> = Vec::new();
    for slot in expected.values().flatten() {
        if !import_checks::TEXTURE_SLOTS.contains(&slot.as_str())
            && !unknown.contains(&slot.as_str())
        {
            unknown.push(slot);
        }
    }
    if !unknown.is_empty() {
        return Err(CliError::Usage(format!(
            "Unknown texture slots: {}; known are {}.",
            unknown.join(", "),
            import_checks::TEXTURE_SLOTS.join(", ")
        )));
    }
    Ok(expected)
}

fn imports(report: &ImportCheckReport) -> Json {
    Json::Bool(report.imports_at_all())
}

fn kind_of(model: &str) -> Result<ModelKind, CliError> {
    let extension = Path::new(model)
        .extension()
        .map(|extension| format!(".{}", extension.to_string_lossy().to_lowercase()))
        .unwrap_or_default();
    match extension.as_str() {
        ".glb" | ".gltf" => Ok(ModelKind::Gltf),
        ".fbx" => Ok(ModelKind::Fbx),
        ".blend" => Ok(ModelKind::Blend),
        _ => Err(CliError::Usage(format!(
            "check reads .glb, .gltf, .fbx and .blend files, not {extension}."
        ))),
    }
}

fn parse_arguments(arguments: &[&str], kind: ModelKind) -> Result<CheckArguments, CliError> {
    let mut parsed = CheckArguments::default();
    let mut index = 0;
    while index < arguments.len() {
        let has_value = index + 1 < arguments.len();
        match arguments[index] {
            "--import-vertex-colours" => parsed.import_vertex_colours = true,
            "--fixed" if has_value => {
                index += 1;
                parsed.fixed_findings.extend(
                    arguments[index]
                        .split(',')
                        .filter(|id| !id.is_empty())
                        .map(str::to_owned),
                );
            }
            "--fail-on" if has_value => {
                index += 1;
                parsed.fail_on.extend(
                    arguments[index]
                        .split(',')
                        .filter(|id| !id.is_empty())
                        .map(str::to_owned),
                );
            }
            "--accept-strip" if has_value => {
                index += 1;
                parsed.accepted_strips.push(arguments[index].to_owned());
            }
            "--accept-strips-below" if has_value => {
                index += 1;
                parsed.accept_strips_below = distance(arguments[index])?;
            }
            "--expect-materials" if has_value => {
                if kind == ModelKind::Fbx {
                    return Err(CliError::Usage(
                        "--expect-materials is for glTF and .blend files; the FBX check reads no materials.".into(),
                    ));
                }
                index += 1;
                parsed.expected_materials = expected_materials(arguments[index])?;
            }
            "--blender" if has_value => {
                if kind != ModelKind::Blend {
                    return Err(CliError::Usage("--blender is for .blend files.".into()));
                }
                index += 1;
                parsed.blender = Some(PathBuf::from(arguments[index]));
            }
            _ => {
                return Err(CliError::Usage(format!(
                    "Unknown options: {}",
                    arguments[index..].join(" ")
                )))
            }
        }
        index += 1;
    }
    let known = import_checks::all_finding_ids();
    let mut unknown: Vec<&str> = Vec::new();
    for id in parsed.fixed_findings.iter().chain(&parsed.fail_on) {
        if !known.contains(&id.as_str()) && !unknown.contains(&id.as_str()) {
            unknown.push(id);
        }
    }
    if !unknown.is_empty() {
        return Err(CliError::Usage(format!(
            "Unknown finding ids: {}.",
            unknown.join(", ")
        )));
    }
    Ok(parsed)
}
