mod common;

use std::collections::BTreeMap;

use common::{fixture, fixtures, read_fixture};
use resonite_assets::error::Error;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

use resonite_assets::import_checks::{
    self, all_finding_ids, check_blend, check_file, export_script, find_blender, BlendCheckOptions,
    ImportCheckOptions, ImportCheckReport,
};
use resonite_assets::json::Json;

fn report(name: &str, options: &ImportCheckOptions) -> ImportCheckReport {
    check_file(fixture(&format!("import_checks/{name}")), options).unwrap()
}

fn as_counts(checked: &ImportCheckReport) -> BTreeMap<String, usize> {
    checked
        .findings
        .iter()
        .map(|finding| (finding.id.clone(), finding.count))
        .collect()
}

fn array(value: Option<&Json>) -> &[Json] {
    match value {
        Some(Json::Array(items)) => items,
        _ => panic!("not an array"),
    }
}

#[test]
fn reports_the_findings_the_manifest_lists() {
    let manifest = Json::parse(&read_fixture("import_checks/cases.json")).unwrap();
    let cases = array(manifest.get("cases"));
    assert!(!cases.is_empty());
    for case in cases {
        let input = case.get("input").and_then(Json::as_str).unwrap();
        let name = case.get("name").and_then(Json::as_str).unwrap();
        let Some(Json::Object(findings)) = case.get("findings") else {
            panic!("{input}: no findings object");
        };
        let expected: BTreeMap<String, usize> = findings
            .iter()
            .map(|(id, count)| match count {
                Json::Number(digits) => (id.clone(), digits.parse().unwrap()),
                _ => panic!("{input}: count is not a number"),
            })
            .collect();
        let checked = report(input, &manifest_options(case));
        assert_eq!(as_counts(&checked), expected, "{name}");
        let expected_names: BTreeMap<String, Vec<String>> = match case.get("names") {
            Some(Json::Object(names)) => names
                .iter()
                .map(|(id, items)| (id.clone(), strings(Some(items))))
                .collect(),
            _ => BTreeMap::new(),
        };
        let reported_names: BTreeMap<String, Vec<String>> = checked
            .findings
            .iter()
            .filter(|finding| !finding.names.is_empty())
            .map(|finding| (finding.id.clone(), finding.names.clone()))
            .collect();
        assert_eq!(reported_names, expected_names, "{name}");
    }
}

fn strings(value: Option<&Json>) -> Vec<String> {
    value.map_or_else(Vec::new, |items| {
        array(Some(items))
            .iter()
            .map(|item| item.as_str().unwrap().to_owned())
            .collect()
    })
}

fn manifest_options(case: &Json) -> ImportCheckOptions {
    let options = case.get("options").unwrap();
    let below = match options.get("accept_strips_below") {
        Some(Json::Number(digits)) => digits.parse().unwrap(),
        _ => 0.0,
    };
    let expected_materials = options
        .get("expect_materials")
        .and_then(Json::as_str)
        .map(|file| {
            import_checks::read_expected_materials(&fixture(&format!("import_checks/{file}")))
                .unwrap()
        })
        .unwrap_or_default();
    ImportCheckOptions {
        accepted_strips: strings(options.get("accept_strips")),
        accept_strips_below: below,
        expected_materials,
        ..ImportCheckOptions::default()
    }
}

#[test]
fn an_unknown_texture_slot_is_refused() {
    let options = ImportCheckOptions {
        expected_materials: BTreeMap::from([("Material".to_owned(), vec!["albedo".to_owned()])]),
        ..ImportCheckOptions::default()
    };
    assert!(check_file(fixture("import_checks/clean_triangle.glb"), &options).is_err());
}

#[test]
fn a_negative_strip_distance_is_refused() {
    let options = ImportCheckOptions {
        accept_strips_below: -1.0,
        ..ImportCheckOptions::default()
    };
    assert!(check_file(fixture("import_checks/faint_blendshape.glb"), &options).is_err());
}

// Accepting below the shape's own delta keeps it reported: the distance is a bound, not a switch.
#[test]
fn a_strip_distance_under_the_shape_accepts_nothing() {
    let options = ImportCheckOptions {
        accept_strips_below: 0.0008,
        ..ImportCheckOptions::default()
    };
    assert_eq!(
        as_counts(&report("faint_blendshape.glb", &options)),
        BTreeMap::from([(import_checks::EMPTY_BLENDSHAPE_STRIPPED.to_owned(), 1)])
    );
}

#[test]
fn a_fixed_finding_is_not_reported() {
    let options = ImportCheckOptions {
        fixed_findings: vec![import_checks::MORPH_TARGET_WEIGHTS_IGNORED.to_owned()],
        ..ImportCheckOptions::default()
    };
    assert!(report("morph_target_weights.glb", &options)
        .findings
        .is_empty());
}

#[test]
fn an_unknown_fixed_finding_is_refused() {
    let options = ImportCheckOptions {
        fixed_findings: vec!["no-such-finding".to_owned()],
        ..ImportCheckOptions::default()
    };
    let refusal = check_file(fixture("import_checks/clean_triangle.glb"), &options).unwrap_err();
    assert!(
        matches!(refusal, Error::InvalidArgument(message) if message.contains("no-such-finding"))
    );
}

#[test]
fn importing_colours_reports_the_double_linearisation() {
    let options = ImportCheckOptions {
        import_vertex_colours: true,
        ..ImportCheckOptions::default()
    };
    let expected = BTreeMap::from([(import_checks::VERTEX_COLOURS_LINEARISED_TWICE.to_owned(), 4)]);
    assert_eq!(as_counts(&report("vertex_colours.glb", &options)), expected);
}

#[test]
fn blockers_say_the_file_does_not_import() {
    assert!(!report("negative_texcoord.glb", &ImportCheckOptions::default()).imports_at_all());
    assert!(report("faint_blendshape.glb", &ImportCheckOptions::default()).imports_at_all());
}

#[test]
fn every_finding_is_catalogued() {
    let catalog_path = fixtures()
        .join("..")
        .join("catalog")
        .join("import_findings.json");
    let catalog = Json::parse(&std::fs::read(catalog_path).unwrap()).unwrap();
    let mut catalogued: Vec<&str> = array(catalog.get("findings"))
        .iter()
        .map(|finding| finding.get("id").and_then(Json::as_str).unwrap())
        .collect();
    let mut known = all_finding_ids();
    catalogued.sort_unstable();
    known.sort_unstable();
    assert_eq!(catalogued, known);
}

struct Scratch(PathBuf);

impl Scratch {
    fn new() -> Scratch {
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let folder = std::env::temp_dir().join(format!(
            "resonite-assets-locator-test-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        std::fs::create_dir_all(&folder).unwrap();
        Scratch(folder)
    }

    fn path(&self, folders: &[&str]) -> PathBuf {
        folders
            .iter()
            .fold(self.0.clone(), |path, folder| path.join(folder))
    }

    fn fake_executable(&self, folders: &[&str]) -> PathBuf {
        let folder = self.path(folders);
        std::fs::create_dir_all(&folder).unwrap();
        let executable = folder.join("blender.exe");
        std::fs::write(&executable, b"").unwrap();
        executable
    }

    fn no_blender_anywhere(&self, import: ImportCheckOptions) -> BlendCheckOptions {
        BlendCheckOptions {
            import,
            client_directory: self.path(&["client"]),
            search_locations: Vec::new(),
            ..BlendCheckOptions::default()
        }
    }
}

impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn blend(name: &str) -> PathBuf {
    fixture(&format!("blend/{name}.blend"))
}

#[test]
fn the_clients_own_tools_folder_comes_first() {
    let scratch = Scratch::new();
    let tools = scratch.fake_executable(&["client", "Tools", "Blender"]);
    scratch.fake_executable(&["programs", "Blender Foundation", "Blender 4.4"]);
    let found = find_blender(&scratch.path(&["client"]), &[scratch.path(&["programs"])]);
    assert_eq!(found, Some(tools));
}

#[test]
fn a_foundation_folder_is_searched_one_level_down() {
    let scratch = Scratch::new();
    let installed = scratch.fake_executable(&["programs", "Blender Foundation", "Blender 4.4"]);
    let found = find_blender(&scratch.path(&["client"]), &[scratch.path(&["programs"])]);
    assert_eq!(found, Some(installed));
}

#[test]
fn a_location_named_for_blender_is_used_directly() {
    let scratch = Scratch::new();
    let steam = scratch.fake_executable(&["steam", "Blender"]);
    let locations = [
        scratch.path(&["missing"]),
        scratch.path(&["steam", "Blender"]),
    ];
    assert_eq!(
        find_blender(&scratch.path(&["client"]), &locations),
        Some(steam)
    );
}

#[test]
fn a_location_whose_path_says_blender_is_not_searched_for_a_foundation() {
    let scratch = Scratch::new();
    scratch.fake_executable(&[
        "Blender Tools",
        "programs",
        "Blender Foundation",
        "Blender 4.4",
    ]);
    let locations = [scratch.path(&["Blender Tools", "programs"])];
    assert_eq!(find_blender(&scratch.path(&["client"]), &locations), None);
}

#[test]
fn an_executable_outside_a_foundation_folder_is_not_found() {
    let scratch = Scratch::new();
    scratch.fake_executable(&["programs", "Tools", "Blender 4.4"]);
    let locations = [scratch.path(&["programs"])];
    assert_eq!(find_blender(&scratch.path(&["client"]), &locations), None);
}

#[test]
fn without_blender_the_file_is_refused() {
    let scratch = Scratch::new();
    let options = scratch.no_blender_anywhere(ImportCheckOptions::default());
    let checked = check_blend(&blend("textured_triangle"), &options).unwrap();
    assert_eq!(checked.blender, None);
    let expected = BTreeMap::from([(import_checks::BLEND_WITHOUT_BLENDER.to_owned(), 1)]);
    assert_eq!(as_counts(&checked.report), expected);
    assert!(!checked.report.imports_at_all());
}

#[test]
fn a_fixed_blend_finding_is_not_reported() {
    let scratch = Scratch::new();
    let options = scratch.no_blender_anywhere(ImportCheckOptions {
        fixed_findings: vec![import_checks::BLEND_WITHOUT_BLENDER.to_owned()],
        ..ImportCheckOptions::default()
    });
    assert!(check_blend(&blend("textured_triangle"), &options)
        .unwrap()
        .report
        .findings
        .is_empty());
}

#[test]
fn an_unknown_fixed_blend_finding_is_refused() {
    let scratch = Scratch::new();
    let options = scratch.no_blender_anywhere(ImportCheckOptions {
        fixed_findings: vec!["no-such-finding".to_owned()],
        ..ImportCheckOptions::default()
    });
    let refusal = check_blend(&blend("textured_triangle"), &options).unwrap_err();
    assert!(
        matches!(refusal, Error::InvalidArgument(message) if message.contains("no-such-finding"))
    );
}

// cargo stands in for a Blender that runs and writes nothing.
#[test]
fn an_export_that_writes_nothing_is_reported() {
    let options = BlendCheckOptions {
        blender: Some(PathBuf::from(env!("CARGO"))),
        ..BlendCheckOptions::default()
    };
    let checked = check_blend(&blend("textured_triangle"), &options).unwrap();
    assert_ne!(checked.export_exit_code, Some(0));
    let expected = BTreeMap::from([(import_checks::BLEND_EXPORT_FAILED.to_owned(), 1)]);
    assert_eq!(as_counts(&checked.report), expected);
}

#[test]
fn the_export_script_is_the_engines_two_lines() {
    assert_eq!(
        export_script("C:/Temp\\Gef\u{e4}\u{df}/model.glb"),
        "import bpy\nbpy.ops.export_scene.gltf(filepath=u\"C:\\\\Temp\\\\Gef\\u00e4\\u00df\\\\model.glb\")"
    );
}

#[test]
fn the_check_reports_what_the_engines_export_gives() {
    let options = BlendCheckOptions::default();
    let Some(engine_blender) = find_blender(&options.client_directory, &options.search_locations)
    else {
        eprintln!("No Blender where the engine looks for one; the export cases did not run.");
        return;
    };
    // Blender's default material: roughness 0.5, and backface culling off, which exports as doubleSided.
    let blender_material: &[&str] = &[
        import_checks::METALLIC_ROUGHNESS_FACTORS_IGNORED,
        import_checks::DOUBLE_SIDED_IGNORED,
    ];
    let cases: [(&str, &[&str]); 5] = [
        ("textured_triangle", blender_material),
        ("textured_without_uv", blender_material),
        ("shape_keys", &[import_checks::EMPTY_BLENDSHAPE_STRIPPED]),
        (
            "rigid_shape_key",
            &[import_checks::ACCESSOR_WITHOUT_BUFFER_VIEW],
        ),
        ("not_a_blend", &[import_checks::BLEND_EXPORT_FAILED]),
    ];
    for (name, findings) in cases {
        let checked = check_blend(Path::new(&blend(name)), &options).unwrap();
        assert_eq!(checked.blender.as_ref(), Some(&engine_blender), "{name}");
        let expected: BTreeMap<String, usize> =
            findings.iter().map(|id| ((*id).to_owned(), 1)).collect();
        assert_eq!(as_counts(&checked.report), expected, "{name}");
    }
}

#[test]
fn an_fbx_channel_with_in_betweens_and_a_shape_without_normals_are_counted() {
    let options = ImportCheckOptions::default();
    let summary = |name: &str, options: &ImportCheckOptions| -> Vec<(String, usize, Vec<String>)> {
        import_checks::check_fbx_file(fixture(&format!("fbx/{name}.fbx")), options)
            .unwrap()
            .findings
            .into_iter()
            .map(|finding| (finding.id, finding.count, finding.names))
            .collect()
    };
    assert_eq!(
        vec![(
            import_checks::FBX_IN_BETWEEN_SHAPES_SPLIT.to_owned(),
            1,
            vec!["Face/Smile".to_owned()]
        )],
        summary("synthetic_in_between", &options)
    );
    assert_eq!(
        vec![(
            import_checks::FBX_SHAPE_WITHOUT_NORMALS_DROPPED.to_owned(),
            1,
            vec!["Face/Blink.Blink".to_owned()]
        )],
        summary("synthetic_shape_without_normals", &options)
    );
    let fixed = ImportCheckOptions {
        fixed_findings: vec![import_checks::FBX_IN_BETWEEN_SHAPES_SPLIT.to_owned()],
        ..ImportCheckOptions::default()
    };
    assert!(summary("synthetic_in_between", &fixed).is_empty());
}

fn fbx_summary(name: &str, options: &ImportCheckOptions) -> Vec<(String, usize, String)> {
    import_checks::check_fbx_file(fixture(&format!("fbx/{name}.fbx")), options)
        .unwrap()
        .findings
        .into_iter()
        .map(|finding| (finding.id, finding.count, finding.names.join(",")))
        .collect()
}

fn finding(id: &str, count: usize, names: &str) -> (String, usize, String) {
    (id.to_owned(), count, names.to_owned())
}

#[test]
fn an_fbx_file_reports_renamed_duplicate_and_empty_shapes_under_their_imported_names() {
    let renamed = finding(
        import_checks::FBX_BLENDSHAPE_RENAMED,
        4,
        "Face/Open,Face/Smile,Face/Smile,Face/Still",
    );
    assert_eq!(
        vec![finding(
            import_checks::FBX_BLENDSHAPE_RENAMED,
            2,
            "Shapes/Raise,Shapes/Widen"
        )],
        fbx_summary("blender_shape_keys", &ImportCheckOptions::default())
    );
    assert_eq!(
        vec![
            finding(
                import_checks::EMPTY_BLENDSHAPE_STRIPPED,
                1,
                "Face/Still.Still"
            ),
            finding(import_checks::DUPLICATE_BLENDSHAPE_NAME, 1, ""),
            renamed.clone(),
        ],
        fbx_summary(
            "synthetic_blendshape_findings",
            &ImportCheckOptions::default()
        )
    );
    let accepted = vec![
        finding(import_checks::DUPLICATE_BLENDSHAPE_NAME, 1, ""),
        renamed,
    ];
    let by_name = ImportCheckOptions {
        accepted_strips: vec!["Still.Still".to_owned()],
        ..ImportCheckOptions::default()
    };
    let by_size = ImportCheckOptions {
        accept_strips_below: 0.0005,
        ..ImportCheckOptions::default()
    };
    assert_eq!(
        accepted,
        fbx_summary("synthetic_blendshape_findings", &by_name)
    );
    assert_eq!(
        accepted,
        fbx_summary("synthetic_blendshape_findings", &by_size)
    );
}

#[test]
fn an_fbx_file_reports_five_influences_and_mirrored_nodes() {
    let options = ImportCheckOptions::default();
    assert_eq!(
        vec![finding(import_checks::BONE_INFLUENCES_OVER_4, 1, "")],
        fbx_summary("synthetic_five_influences", &options)
    );
    assert_eq!(
        vec![finding(
            import_checks::NEGATIVE_SCALE_NODE,
            2,
            "Mirror,Depth Mirror"
        )],
        fbx_summary("synthetic_mirrored_nodes", &options)
    );
    assert!(fbx_summary("blender_skinned", &options).is_empty());
}

#[test]
fn an_fbx_file_reports_each_animation_stack_that_holds_transform_keys_by_its_name() {
    let options = ImportCheckOptions::default();
    assert_eq!(
        vec![finding(import_checks::FBX_ANIMATION_TIME_SCALED, 1, "Wave")],
        fbx_summary("scene_animation", &options)
    );
    assert_eq!(
        vec![finding(
            import_checks::FBX_ANIMATION_TIME_SCALED,
            2,
            "First,Second"
        )],
        fbx_summary("scene_two_stacks", &options)
    );
    assert!(fbx_summary("scene_blendshape", &options).is_empty());
    let fixed = ImportCheckOptions {
        fixed_findings: vec![import_checks::FBX_ANIMATION_TIME_SCALED.to_owned()],
        ..ImportCheckOptions::default()
    };
    assert!(fbx_summary("scene_animation", &fixed).is_empty());
    assert!(fbx_summary("scene_transforms", &options).is_empty());
}

#[test]
fn the_fbx_check_refuses_unknown_texture_slots_and_ids() {
    let path = fixture("fbx/blender_shape_keys.fbx");
    let materials = ImportCheckOptions {
        expected_materials: [("Body".to_owned(), vec!["no-such-slot".to_owned()])]
            .into_iter()
            .collect(),
        ..ImportCheckOptions::default()
    };
    let unknown = ImportCheckOptions {
        fixed_findings: vec!["no-such-finding".to_owned()],
        ..ImportCheckOptions::default()
    };
    assert!(import_checks::check_fbx_file(&path, &materials).is_err());
    assert!(import_checks::check_fbx_file(&path, &unknown).is_err());
}
