mod common;

use std::path::Path;
use std::process::{Command, Output};

use common::{fixture, read_fixture, scratch};

const SUCCEEDED: i32 = 0;
const FAILED: i32 = 1;
const MISUSED: i32 = 2;

fn run(arguments: &[&str]) -> Output {
    Command::new(env!("CARGO_BIN_EXE_resonite-assets"))
        .args(arguments)
        .output()
        .expect("the CLI starts")
}

fn path_text(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

fn assert_exit(expected: i32, arguments: &[&str]) {
    let output = run(arguments);
    assert_eq!(
        Some(expected),
        output.status.code(),
        "{arguments:?}: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    if expected != SUCCEEDED {
        assert!(
            !output.stderr.is_empty(),
            "{arguments:?} gave no reason on stderr"
        );
    }
}

#[test]
fn misuse_and_failure_exit_codes_match_the_contract() {
    let out = scratch("cli_misuse");
    let mesh = path_text(&fixture("meshx/triangle.lz4.meshx"));
    let tree = path_text(&fixture("datatree/every_value_kind.brson"));
    let garbage = out.join("garbage.animx");
    std::fs::write(&garbage, [1, 2, 3, 4]).unwrap();
    let target = |name: &str| path_text(&out.join(name));

    assert_exit(MISUSED, &["frobnicate"]);
    assert_exit(MISUSED, &[]);
    assert_exit(MISUSED, &["convert", &mesh, &target("x.animx")]);
    assert_exit(MISUSED, &["convert", &mesh, &target("x.txt")]);
    assert_exit(
        MISUSED,
        &["convert", &mesh, &target("x.meshx"), "--encoding", "zip"],
    );
    assert_exit(
        MISUSED,
        &["convert", &mesh, &target("x.meshx"), "--encoding", "brotli"],
    );
    assert_exit(
        MISUSED,
        &["convert", &mesh, &target("x.meshx"), "--level", "9"],
    );
    assert_exit(
        MISUSED,
        &["convert", &tree, &target("x.brson"), "--encoding", "plain"],
    );
    assert_exit(
        MISUSED,
        &[
            "convert",
            &target("a.resonitepackage"),
            &target("b.resonitepackage"),
        ],
    );
    assert_exit(FAILED, &["info", &path_text(&garbage)]);
    assert_exit(
        FAILED,
        &["convert", &target("missing.meshx"), &target("x.meshx")],
    );
    assert_exit(
        FAILED,
        &["package", "tree", &target("missing.resonitepackage")],
    );

    // Encoding, kind and package-tree target are checked before the input is read.
    assert_exit(
        MISUSED,
        &["convert", &tree, &target("x.json"), "--encoding", "lz4"],
    );
    assert_exit(
        MISUSED,
        &["convert", &tree, &target("x.animj"), "--encoding", "lzma"],
    );
    let missing_tree = target("missing.brson");
    assert_exit(
        MISUSED,
        &[
            "convert",
            &missing_tree,
            &target("x.bson"),
            "--encoding",
            "brotli",
        ],
    );
    assert_exit(
        MISUSED,
        &["convert", &target("missing.meshx"), &target("x.animx")],
    );
    let missing_package = target("missing.resonitepackage");
    assert_exit(
        MISUSED,
        &["package", "tree", &missing_package, &target("x.meshx")],
    );

    let malformed = out.join("malformed.json");
    std::fs::write(&malformed, "{\"Slots\": [1, 2,").unwrap();
    assert_exit(
        FAILED,
        &["convert", &path_text(&malformed), &target("x.bson")],
    );
    let tampered = out.join("tampered");
    copy_folder(&fixture("package"), &tampered);
    let first_asset = first_file_in(&tampered.join("Assets"));
    let mut bytes = std::fs::read(&first_asset).unwrap();
    bytes.push(0);
    std::fs::write(&first_asset, bytes).unwrap();
    assert_exit(
        FAILED,
        &[
            "package",
            "pack",
            &path_text(&tampered),
            &target("x.resonitepackage"),
        ],
    );

    // A failed command leaves no output behind, staged or final.
    let mut left_behind: Vec<String> = std::fs::read_dir(&out)
        .unwrap()
        .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
        .collect();
    left_behind.sort();
    assert_eq!(
        vec!["garbage.animx", "malformed.json", "tampered"],
        left_behind
    );
}

#[test]
fn json_outputs_use_line_feeds_only() {
    let out = scratch("cli_line_endings");
    let animj = out.join("curve.animj");
    let typed = out.join("tree.json");
    let extracted = out.join("extracted");
    let package = out.join("fixture.resonitepackage");
    let source_animation = path_text(&fixture("animx/curve_interpolations.lz4.animx"));
    assert_exit(
        SUCCEEDED,
        &["convert", &source_animation, &path_text(&animj)],
    );
    let source_tree = path_text(&fixture("datatree/every_value_kind.bson"));
    assert_exit(SUCCEEDED, &["convert", &source_tree, &path_text(&typed)]);
    assert_exit(
        SUCCEEDED,
        &[
            "package",
            "pack",
            &path_text(&fixture("package")),
            &path_text(&package),
        ],
    );
    assert_exit(
        SUCCEEDED,
        &[
            "package",
            "extract",
            &path_text(&package),
            &path_text(&extracted),
        ],
    );
    let metadata = first_file_in(&extracted.join("Metadata"));
    let json_files = [
        animj,
        typed,
        extracted.join("R-Main.record"),
        extracted.join("R-Main.tree.json"),
        metadata,
    ];
    for path in json_files {
        let text = std::fs::read(&path).unwrap();
        assert!(
            text.contains(&b'\n'),
            "{} has no line breaks",
            path.display()
        );
        assert!(
            !text.contains(&b'\r'),
            "{} has a carriage return",
            path.display()
        );
    }
}

#[test]
fn a_tree_a_thousand_levels_deep_converts_without_exhausting_the_stack() {
    let out = scratch("cli_deep_tree");
    let levels = 1000;
    let deep = format!(
        "{}{{}}{}",
        "{\"Child\": ".repeat(levels),
        "}".repeat(levels)
    );
    let source = out.join("deep.json");
    std::fs::write(&source, deep).unwrap();
    let bson = out.join("deep.bson");
    let back = out.join("back.json");
    assert_exit(
        SUCCEEDED,
        &["convert", &path_text(&source), &path_text(&bson)],
    );
    assert_exit(
        SUCCEEDED,
        &["convert", &path_text(&bson), &path_text(&back)],
    );
    let again = out.join("again.bson");
    assert_exit(
        SUCCEEDED,
        &["convert", &path_text(&back), &path_text(&again)],
    );
    assert_eq!(
        std::fs::read(&bson).unwrap(),
        std::fs::read(&again).unwrap()
    );
}

fn first_file_in(folder: &Path) -> std::path::PathBuf {
    let mut files: Vec<_> = std::fs::read_dir(folder)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .collect();
    files.sort();
    files.remove(0)
}

fn copy_folder(source: &Path, target: &Path) {
    std::fs::create_dir_all(target).unwrap();
    for entry in std::fs::read_dir(source).unwrap() {
        let entry = entry.unwrap();
        let destination = target.join(entry.file_name());
        if entry.file_type().unwrap().is_dir() {
            copy_folder(&entry.path(), &destination);
        } else {
            std::fs::copy(entry.path(), destination).unwrap();
        }
    }
}

#[test]
fn convert_honours_the_encoding_and_the_target_extension() {
    let out = scratch("cli_convert");
    let plain = out.join("triangle.meshx");
    let source = path_text(&fixture("meshx/triangle.lzma.meshx"));
    assert_exit(
        SUCCEEDED,
        &[
            "convert",
            &source,
            &path_text(&plain),
            "--encoding",
            "PLAIN",
        ],
    );
    assert_eq!(
        read_fixture("meshx/triangle.plain.meshx"),
        std::fs::read(&plain).unwrap()
    );

    let animj = out.join("curve.animj");
    let back = out.join("curve.animx");
    assert_exit(
        SUCCEEDED,
        &[
            "convert",
            &path_text(&fixture("animx/curve_interpolations.lz4.animx")),
            &path_text(&animj),
        ],
    );
    assert_exit(
        SUCCEEDED,
        &[
            "convert",
            &path_text(&animj),
            &path_text(&back),
            "--encoding",
            "plain",
        ],
    );
    assert_eq!(
        read_fixture("animx/curve_interpolations.plain.animx"),
        std::fs::read(&back).unwrap()
    );

    let lz4bson = out.join("tree.lz4bson");
    let bson = out.join("tree.bson");
    assert_exit(
        SUCCEEDED,
        &[
            "convert",
            &path_text(&fixture("datatree/every_value_kind.json")),
            &path_text(&lz4bson),
        ],
    );
    assert!(std::fs::read(&lz4bson).unwrap().starts_with(b"FrDT"));
    assert_exit(
        SUCCEEDED,
        &["convert", &path_text(&lz4bson), &path_text(&bson)],
    );
    assert_eq!(
        read_fixture("datatree/every_value_kind.bson"),
        std::fs::read(&bson).unwrap()
    );
}

#[test]
fn package_commands_pack_extract_and_print_the_tree() {
    let out = scratch("cli_package");
    let package = path_text(&out.join("fixture.resonitepackage"));
    assert_exit(
        SUCCEEDED,
        &["package", "pack", &path_text(&fixture("package")), &package],
    );
    assert_exit(SUCCEEDED, &["info", &package]);

    let tree = out.join("tree.bson");
    assert_exit(SUCCEEDED, &["package", "tree", &package, &path_text(&tree)]);
    assert_eq!(
        read_fixture("datatree/every_value_kind.bson"),
        std::fs::read(&tree).unwrap()
    );

    let printed = run(&["package", "tree", &package]);
    assert_eq!(Some(SUCCEEDED), printed.status.code());
    assert!(String::from_utf8(printed.stdout)
        .unwrap()
        .contains("\"$int32\": -7"));

    let extracted = out.join("extracted");
    assert_exit(
        SUCCEEDED,
        &["package", "extract", &package, &path_text(&extracted)],
    );
    for relative in [
        "R-Main.record",
        "R-Main.tree.json",
        "Variants/ab5a2c726f8878406f9c3d52ed824e96a5f64ffca34201658e1aac6f2ec19f08/lod1",
    ] {
        assert!(
            extracted.join(relative).is_file(),
            "{relative} was not extracted"
        );
    }
}

const REFUSED: i32 = 3;

#[test]
fn check_prints_the_report_and_exits_3_when_the_file_would_not_import() {
    let cases = [
        (
            "clean_triangle.glb",
            SUCCEEDED,
            "{\n  \"imports\": true,\n  \"findings\": {}\n}\n",
        ),
        (
            "negative_texcoord.glb",
            REFUSED,
            "{\n  \"imports\": false,\n  \"findings\": {\n    \"negative-texcoord\": 1\n  }\n}\n",
        ),
    ];
    for (model, exit_code, report) in cases {
        let model = path_text(&fixture(&format!("import_checks/{model}")));
        let output = run(&["check", &model]);
        assert_eq!(Some(exit_code), output.status.code(), "{model}");
        assert_eq!(report, String::from_utf8_lossy(&output.stdout), "{model}");
    }
}

#[test]
fn check_leaves_out_a_finding_a_mod_fixes() {
    let model = path_text(&fixture("import_checks/negative_texcoord.glb"));
    let output = run(&[
        "check",
        &model,
        "--fixed",
        "negative-texcoord,blend-export-failed",
    ]);
    assert_eq!(Some(SUCCEEDED), output.status.code());
    assert!(String::from_utf8_lossy(&output.stdout).contains("\"findings\": {}"));
}

#[test]
fn check_misuse_exits_with_the_usage_code_before_the_model_is_opened() {
    assert_exit(MISUSED, &["check", "a.txt"]);
    assert_exit(MISUSED, &["check", "a.glb", "--fixed", "no-such-finding"]);
    assert_exit(MISUSED, &["check", "a.glb", "--blender", "blender.exe"]);
    assert_exit(MISUSED, &["check", "a.glb", "--fixed"]);
    assert_exit(
        MISUSED,
        &["check", "a.fbx", "--expect-materials", "materials.json"],
    );
}
