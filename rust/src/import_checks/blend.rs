use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use super::*;
use crate::error::{invalid_operation, Result};

pub const BLEND_WITHOUT_BLENDER: &str = "blend-without-blender";
pub const BLEND_EXPORT_FAILED: &str = "blend-export-failed";
pub const BLEND_FINDING_IDS: [&str; 2] = [BLEND_WITHOUT_BLENDER, BLEND_EXPORT_FAILED];

// Where Elements.Assets.BlenderInterface looks for Blender after the client's Tools\Blender.
pub const ENGINE_SEARCH_LOCATIONS: [&str; 3] = [
    r"C:\Program Files",
    r"C:\Program Files (x86)",
    r"C:\Program Files (x86)\Steam\steamapps\common\Blender",
];

const BLENDER_EXECUTABLE: &str = "blender.exe";
const FOUNDATION_FOLDER: &str = "blender foundation";
const DEFAULT_CLIENT_DIRECTORY: &str = r"C:\Program Files (x86)\Steam\steamapps\common\Resonite";
const DEFAULT_EXPORT_TIMEOUT: Duration = Duration::from_secs(600);
const EXPORT_POLL_INTERVAL: Duration = Duration::from_millis(50);

// Finds Blender where BlenderInterface does, in the file system's unsorted directory order.
pub fn find_blender(client_directory: &Path, search_locations: &[PathBuf]) -> Option<PathBuf> {
    let local = client_directory
        .join("Tools")
        .join("Blender")
        .join(BLENDER_EXECUTABLE);
    if local.is_file() {
        return Some(local);
    }
    for location in search_locations {
        if !location.is_dir() {
            continue;
        }
        if !location
            .to_string_lossy()
            .to_lowercase()
            .contains("blender")
        {
            if let Some(found) = in_foundation_folder(location) {
                return Some(found);
            }
        }
        let direct = location.join(BLENDER_EXECUTABLE);
        if direct.is_file() {
            return Some(direct);
        }
    }
    None
}

fn in_foundation_folder(location: &Path) -> Option<PathBuf> {
    for foundation in std::fs::read_dir(location).ok()?.flatten() {
        let is_foundation = foundation
            .file_name()
            .to_string_lossy()
            .to_lowercase()
            .contains(FOUNDATION_FOLDER);
        if !is_foundation || !foundation.path().is_dir() {
            continue;
        }
        for version in std::fs::read_dir(foundation.path()).ok()?.flatten() {
            let candidate = version.path().join(BLENDER_EXECUTABLE);
            if version.path().is_dir() && candidate.is_file() {
                return Some(candidate);
            }
        }
    }
    None
}

pub fn engine_search_locations() -> Vec<PathBuf> {
    ENGINE_SEARCH_LOCATIONS.iter().map(PathBuf::from).collect()
}

#[derive(Clone, Debug)]
pub struct BlendCheckOptions {
    pub import: ImportCheckOptions,
    // The Blender to export with, found the way the engine finds it when left out.
    pub blender: Option<PathBuf>,
    // The folder the client runs from, whose Tools\Blender the engine looks in first.
    pub client_directory: PathBuf,
    pub search_locations: Vec<PathBuf>,
    // The engine waits for Blender without a limit, but a check gives up after this and fails.
    pub export_timeout: Duration,
}

impl Default for BlendCheckOptions {
    fn default() -> Self {
        BlendCheckOptions {
            import: ImportCheckOptions::default(),
            blender: None,
            client_directory: PathBuf::from(
                std::env::var("RESONITE_DIR")
                    .unwrap_or_else(|_| DEFAULT_CLIENT_DIRECTORY.to_owned()),
            ),
            search_locations: engine_search_locations(),
            export_timeout: DEFAULT_EXPORT_TIMEOUT,
        }
    }
}

#[derive(Clone, Debug)]
pub struct BlendImportReport {
    pub blender: Option<PathBuf>,
    pub export_exit_code: Option<i32>,
    pub report: ImportCheckReport,
}

// The two-line script of BlenderInterface.ExportToGLTF, with its path escaping.
pub fn export_script(output: &str) -> String {
    let escaped = output.replace('/', "\\").replace('\\', "\\\\");
    let text: String = escaped
        .encode_utf16()
        .map(|unit| match char::from_u32(u32::from(unit)) {
            Some(character) if unit <= 0x7F => character.to_string(),
            _ => format!("\\u{unit:04x}"),
        })
        .collect();
    format!("import bpy\nbpy.ops.export_scene.gltf(filepath=u\"{text}\")")
}

// Returns Blender's exit code, and the glb exists only if the export worked.
pub fn export_to_glb(
    blender: &Path,
    blend_path: &Path,
    glb_path: &Path,
    timeout: Duration,
) -> Result<i32> {
    let input = std::path::absolute(blend_path)?;
    let output = std::path::absolute(glb_path)?;
    let script = output.with_extension("export.py");
    std::fs::write(&script, export_script(&output.to_string_lossy()))?;
    let exit_code = run_blender(blender, &input, &script, timeout);
    let _ = std::fs::remove_file(&script);
    exit_code
}

fn run_blender(blender: &Path, input: &Path, script: &Path, timeout: Duration) -> Result<i32> {
    let mut child = Command::new(blender)
        .arg("--disable-autoexec")
        .arg(input)
        .arg("--background")
        .arg("--python")
        .arg(script)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()?;
    let started = Instant::now();
    loop {
        if let Some(status) = child.try_wait()? {
            return Ok(status.code().unwrap_or(-1));
        }
        if started.elapsed() > timeout {
            let _ = child.kill();
            let _ = child.wait();
            return Err(invalid_operation(format!(
                "Blender did not finish exporting {} within {timeout:?}.",
                input.display()
            )));
        }
        std::thread::sleep(EXPORT_POLL_INTERVAL);
    }
}

pub fn check_blend(blend_path: &Path, options: &BlendCheckOptions) -> Result<BlendImportReport> {
    if !blend_path.is_file() {
        return Err(std::io::Error::new(
            std::io::ErrorKind::NotFound,
            format!("No such .blend file: {}", blend_path.display()),
        )
        .into());
    }
    let fixed = &options.import.fixed_findings;
    refuse_unknown_findings(&unknown_findings(fixed, &all_finding_ids()))?;
    let gltf_options = ImportCheckOptions {
        fixed_findings: fixed
            .iter()
            .filter(|id| FINDING_IDS.contains(&id.as_str()))
            .cloned()
            .collect(),
        ..options.import.clone()
    };

    let blender = options
        .blender
        .clone()
        .or_else(|| find_blender(&options.client_directory, &options.search_locations));
    let Some(blender) = blender else {
        return Ok(BlendImportReport {
            blender: None,
            export_exit_code: None,
            report: only(BLEND_WITHOUT_BLENDER, fixed),
        });
    };
    let folder = scratch_folder()?;
    let glb = folder.join("export.glb");
    let outcome =
        export_to_glb(&blender, blend_path, &glb, options.export_timeout).and_then(|exit_code| {
            let report = if glb.is_file() {
                check_file(&glb, &gltf_options)?
            } else {
                only(BLEND_EXPORT_FAILED, fixed)
            };
            Ok((exit_code, report))
        });
    let _ = std::fs::remove_dir_all(&folder);
    let (exit_code, report) = outcome?;
    Ok(BlendImportReport {
        blender: Some(blender),
        export_exit_code: Some(exit_code),
        report,
    })
}

fn only(id: &str, fixed: &[String]) -> ImportCheckReport {
    ImportCheckReport {
        findings: if fixed.iter().any(|fixed_id| fixed_id == id) {
            Vec::new()
        } else {
            vec![ImportFinding {
                id: id.to_owned(),
                count: 1,
                names: Vec::new(),
            }]
        },
    }
}

fn scratch_folder() -> Result<PathBuf> {
    static NEXT: AtomicU64 = AtomicU64::new(0);
    let folder = std::env::temp_dir().join(format!(
        "resonite-assets-blend-{}-{}",
        std::process::id(),
        NEXT.fetch_add(1, Ordering::Relaxed)
    ));
    std::fs::create_dir_all(&folder)?;
    Ok(folder)
}
