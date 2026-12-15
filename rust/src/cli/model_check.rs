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

#[derive(Default)]
struct CheckArguments {
    import_vertex_colours: bool,
    fixed_findings: Vec<String>,
    blender: Option<PathBuf>,
}

// resonite-assets check: what Resonite's model import does to a glTF, glb or .blend file, written as a JSON report.
// Arguments are checked before the model is opened, so a bad one exits 2 even when the model is missing.
pub fn run(model: &str, arguments: &[&str], output: &mut dyn Write) -> Result<i32, CliError> {
    let is_blend = is_blend(model)?;
    let parsed = parse_arguments(arguments, is_blend)?;
    let import = ImportCheckOptions {
        import_vertex_colours: parsed.import_vertex_colours,
        fixed_findings: parsed
            .fixed_findings
            .into_iter()
            .filter(|id| is_blend || import_checks::FINDING_IDS.contains(&id.as_str()))
            .collect(),
    };
    let (report, mut document) = if is_blend {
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
        let report = import_checks::check_file(model, &import)?;
        let document = vec![("imports".to_owned(), imports(&report))];
        (report, document)
    };
    let findings = report
        .findings
        .iter()
        .map(|finding| (finding.id.clone(), Json::Number(finding.count.to_string())))
        .collect();
    document.push(("findings".to_owned(), Json::Object(findings)));
    writeln!(output, "{}", Json::Object(document).to_text(true))
        .map_err(resonite_assets::Error::from)?;
    Ok(if report.imports_at_all() {
        SUCCEEDED
    } else {
        REFUSED
    })
}

fn imports(report: &ImportCheckReport) -> Json {
    Json::Bool(report.imports_at_all())
}

fn is_blend(model: &str) -> Result<bool, CliError> {
    let extension = Path::new(model)
        .extension()
        .map(|extension| format!(".{}", extension.to_string_lossy().to_lowercase()))
        .unwrap_or_default();
    match extension.as_str() {
        ".glb" | ".gltf" => Ok(false),
        ".blend" => Ok(true),
        _ => Err(CliError::Usage(format!(
            "check reads .glb, .gltf and .blend files, not {extension}."
        ))),
    }
}

fn parse_arguments(arguments: &[&str], is_blend: bool) -> Result<CheckArguments, CliError> {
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
            "--blender" if has_value => {
                if !is_blend {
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
    let unknown: Vec<&str> = parsed
        .fixed_findings
        .iter()
        .map(String::as_str)
        .filter(|id| !known.contains(id))
        .collect();
    if !unknown.is_empty() {
        return Err(CliError::Usage(format!(
            "Unknown finding ids: {}.",
            unknown.join(", ")
        )));
    }
    Ok(parsed)
}
