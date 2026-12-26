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
            "{\n  \"imports\": false,\n  \"findings\": {\n    \"negative-texcoord\": 1\n  },\n  \"names\": {\n    \"negative-texcoord\": [\n      \"Textured/baseColor\"\n    ]\n  }\n}\n",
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
}

fn image_json(arguments: &[&str]) -> resonite_assets::json::Json {
    let output = run(arguments);
    assert_eq!(
        Some(SUCCEEDED),
        output.status.code(),
        "{arguments:?}: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    resonite_assets::json::Json::parse(&output.stdout).unwrap()
}

fn sha256_hex(bytes: &[u8]) -> String {
    use sha2::{Digest, Sha256};
    Sha256::digest(bytes)
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect()
}

fn json_text(value: &resonite_assets::json::Json, key: &str) -> String {
    match value.get(key) {
        Some(resonite_assets::json::Json::String(text)) => text.clone(),
        Some(resonite_assets::json::Json::Number(text)) => text.clone(),
        Some(resonite_assets::json::Json::Bool(flag)) => flag.to_string(),
        other => panic!("{key}: {other:?}"),
    }
}

fn frame_hashes(value: &resonite_assets::json::Json) -> Vec<String> {
    match value.get("frames") {
        Some(resonite_assets::json::Json::Array(frames)) => frames
            .iter()
            .map(|frame| json_text(frame, "sha256"))
            .collect(),
        other => panic!("frames: {other:?}"),
    }
}

#[test]
fn image_decode_describes_each_format_by_its_pixels() {
    use resonite_assets::textures::{gif, jpeg, png, webp};
    let png_path = path_text(&fixture("pngsuite/basn6a16.png"));
    let described = image_json(&["image", "decode", &png_path]);
    let expected = png::read_file(fixture("pngsuite/basn6a16.png"))
        .unwrap()
        .pixels;
    assert_eq!("png", json_text(&described, "format"));
    assert_eq!("rgba", json_text(&described, "layout"));
    assert_eq!("16", json_text(&described, "bit_depth"));
    assert_eq!("false", json_text(&described, "animated"));
    assert_eq!(
        vec![sha256_hex(&expected.samples)],
        frame_hashes(&described)
    );

    let jpeg_path = path_text(&fixture("jpeg/colour_420.jpg"));
    let described = image_json(&["image", "decode", &jpeg_path]);
    let expected = jpeg::read_file(fixture("jpeg/colour_420.jpg"))
        .unwrap()
        .pixels;
    assert_eq!("jpeg", json_text(&described, "format"));
    assert_eq!("rgb", json_text(&described, "layout"));
    assert_eq!(
        vec![sha256_hex(&expected.samples)],
        frame_hashes(&described)
    );

    let gif_path = path_text(&fixture("gif/pillow_four_frames.gif"));
    let described = image_json(&["image", "decode", &gif_path]);
    let expected = gif::read_file(fixture("gif/pillow_four_frames.gif")).unwrap();
    assert_eq!("gif", json_text(&described, "format"));
    assert_eq!("true", json_text(&described, "animated"));
    let hashes: Vec<String> = expected
        .animation
        .frames
        .iter()
        .map(|frame| sha256_hex(&frame.canvas.samples))
        .collect();
    assert_eq!(hashes, frame_hashes(&described));

    let still_gif = path_text(&fixture("gif/single_global_palette.gif"));
    assert_eq!(
        "false",
        json_text(&image_json(&["image", "decode", &still_gif]), "animated")
    );

    let webp_path = path_text(&fixture("webp/lossy_with_alpha.webp"));
    let described = image_json(&["image", "decode", &webp_path]);
    let expected = webp::read_file(fixture("webp/lossy_with_alpha.webp")).unwrap();
    assert_eq!("webp", json_text(&described, "format"));
    assert_eq!("rgba", json_text(&described, "layout"));
    assert_eq!(
        vec![sha256_hex(&expected.still.unwrap().samples)],
        frame_hashes(&described)
    );
}

#[test]
fn image_decode_reports_an_apng_as_animated_with_its_delays() {
    let path = path_text(&fixture("apng/rgba16_every_operation.png"));
    let described = image_json(&["image", "decode", &path]);
    assert_eq!("png", json_text(&described, "format"));
    assert_eq!("true", json_text(&described, "animated"));
    assert_eq!(5, frame_hashes(&described).len());
    let first = match described.get("frames") {
        Some(resonite_assets::json::Json::Array(frames)) => frames[0].clone(),
        other => panic!("{other:?}"),
    };
    assert_ne!("0", json_text(&first, "delay_numerator"));
}

#[test]
fn image_atlas_packs_an_animation_and_refuses_a_still() {
    let animated = path_text(&fixture("gif/pillow_four_frames.gif"));
    let atlas = image_json(&["image", "atlas", &animated]);
    assert_eq!("4", json_text(&atlas, "frame_count"));
    assert_eq!("2", json_text(&atlas, "columns"));
    assert_eq!("2", json_text(&atlas, "rows"));
    assert_eq!("6", json_text(&atlas, "total_numerator"));
    assert_eq!("25", json_text(&atlas, "total_denominator"));
    let still = path_text(&fixture("jpeg/colour_420.jpg"));
    assert_exit(FAILED, &["image", "atlas", &still]);
}

#[test]
fn image_to_png_writes_the_first_frame_and_leaves_nothing_on_failure() {
    let out = scratch("cli_image_to_png");
    let target = path_text(&out.join("first.png"));
    let source = path_text(&fixture("gif/pillow_four_frames.gif"));
    assert_exit(SUCCEEDED, &["image", "to-png", &source, &target]);
    let described = image_json(&["image", "decode", &target]);
    let original = image_json(&["image", "decode", &source]);
    assert_eq!("png", json_text(&described, "format"));
    assert_eq!(
        vec![frame_hashes(&original)[0].clone()],
        frame_hashes(&described)
    );

    let missing = path_text(&out.join("missing.png"));
    let garbage = out.join("garbage.png");
    std::fs::write(&garbage, [1, 2, 3, 4]).unwrap();
    assert_exit(FAILED, &["image", "to-png", &path_text(&garbage), &missing]);
    assert!(!Path::new(&missing).exists());
}

#[test]
fn image_misuse_and_failure_exit_codes_match_the_contract() {
    let out = scratch("cli_image_misuse");
    let garbage = out.join("garbage.bin");
    std::fs::write(&garbage, [0u8; 16]).unwrap();
    assert_exit(MISUSED, &["image"]);
    assert_exit(MISUSED, &["image", "decode"]);
    assert_exit(MISUSED, &["image", "frobnicate", "file"]);
    assert_exit(MISUSED, &["image", "to-png", "only-one-argument"]);
    assert_exit(
        FAILED,
        &["image", "decode", &path_text(&out.join("absent.png"))],
    );
    assert_exit(FAILED, &["image", "decode", &path_text(&garbage)]);
    let corrupt = path_text(&fixture("pngsuite/xcsn0g01.png"));
    assert_exit(FAILED, &["image", "decode", &corrupt]);
}

#[test]
fn image_to_png_applies_the_transparent_colour() {
    let out = scratch("cli_image_to_png_keyed");
    for (name, layout) in [("trns_rgb.png", "rgba"), ("trns_gray4.png", "gray-alpha")] {
        let target = path_text(&out.join(name));
        let source = path_text(&fixture(&format!("number_edges/images/{name}")));
        assert_exit(SUCCEEDED, &["image", "to-png", &source, &target]);
        let described = image_json(&["image", "decode", &target]);
        assert_eq!(layout, json_text(&described, "layout"));
    }
}
