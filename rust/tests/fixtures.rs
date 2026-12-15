mod common;

use std::io::Cursor;

use common::{fixture, golden_names, read_fixture, scratch, stems_with_extension};
use resonite_assets::animations::{animj, animx};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::datatrees::file::{self as data_tree_file, DataTreeCompression};
use resonite_assets::datatrees::{bson, typed_json};
use resonite_assets::meshes::meshx;
use resonite_assets::packages::{folder, ResonitePackage};

const ENCODINGS: [(AssetEncoding, &str); 3] = [
    (AssetEncoding::Plain, "plain"),
    (AssetEncoding::Lz4, "lz4"),
    (AssetEncoding::Lzma, "lzma"),
];

#[test]
fn every_meshx_fixture_decodes_to_its_plain_golden_file() {
    for name in golden_names("meshx", "meshx") {
        let golden = read_fixture(&format!("meshx/{name}.plain.meshx"));
        for (_, encoding_name) in ENCODINGS {
            let mesh = meshx::read(&read_fixture(&format!(
                "meshx/{name}.{encoding_name}.meshx"
            )))
            .unwrap();
            assert_eq!(
                golden,
                meshx::write(&mesh, AssetEncoding::Plain).unwrap(),
                "{name}.{encoding_name}"
            );
        }
    }
}

#[test]
fn every_animx_fixture_decodes_to_its_plain_golden_file() {
    for name in golden_names("animx", "animx") {
        let golden = read_fixture(&format!("animx/{name}.plain.animx"));
        for (_, encoding_name) in ENCODINGS {
            let animation = animx::read(&read_fixture(&format!(
                "animx/{name}.{encoding_name}.animx"
            )))
            .unwrap();
            assert_eq!(
                golden,
                animx::write(&animation, AssetEncoding::Plain).unwrap(),
                "{name}.{encoding_name}"
            );
        }
    }
}

#[test]
fn compressed_writes_read_back_to_the_plain_golden_file() {
    for name in golden_names("meshx", "meshx") {
        let golden = read_fixture(&format!("meshx/{name}.plain.meshx"));
        let mesh = meshx::read(&golden).unwrap();
        for (encoding, encoding_name) in ENCODINGS {
            let written = meshx::write(&mesh, encoding).unwrap();
            let read_back = meshx::read(&written).unwrap();
            assert_eq!(
                golden,
                meshx::write(&read_back, AssetEncoding::Plain).unwrap(),
                "{name} via {encoding_name}"
            );
        }
    }
    for name in golden_names("animx", "animx") {
        let golden = read_fixture(&format!("animx/{name}.plain.animx"));
        let animation = animx::read(&golden).unwrap();
        for (encoding, encoding_name) in ENCODINGS {
            let read_back = animx::read(&animx::write(&animation, encoding).unwrap()).unwrap();
            assert_eq!(
                golden,
                animx::write(&read_back, AssetEncoding::Plain).unwrap(),
                "{name} via {encoding_name}"
            );
        }
    }
}

#[test]
fn animj_fixtures_import_to_the_animx_beside_them() {
    for name in stems_with_extension("animj", "animj") {
        let animation = animj::read_file(fixture(&format!("animj/{name}.animj"))).unwrap();
        let expected = read_fixture(&format!("animj/{name}.imported.plain.animx"));
        assert_eq!(
            expected,
            animx::write(&animation, AssetEncoding::Plain).unwrap(),
            "{name}"
        );
    }
}

#[test]
fn animj_written_from_a_golden_animx_imports_back_to_it() {
    for name in stems_with_extension("animj", "animj") {
        let golden = read_fixture(&format!("animj/{name}.imported.plain.animx"));
        let written = animj::write(&animx::read(&golden).unwrap(), true).unwrap();
        let reimported = animj::parse(&written).unwrap();
        assert_eq!(
            golden,
            animx::write(&reimported, AssetEncoding::Plain).unwrap(),
            "{name}"
        );
    }
}

#[test]
fn every_data_tree_container_and_the_typed_json_decode_to_the_golden_bson() {
    let golden = read_fixture("datatree/every_value_kind.bson");
    for extension in ["brson", "lz4bson", "7zbson"] {
        let tree =
            data_tree_file::read_file(fixture(&format!("datatree/every_value_kind.{extension}")))
                .unwrap();
        assert_eq!(golden, bson::write(&tree).unwrap(), "{extension}");
    }
    let from_json = typed_json::parse(&read_fixture("datatree/every_value_kind.json"))
        .unwrap()
        .into_dictionary()
        .unwrap();
    assert_eq!(golden, bson::write(&from_json).unwrap(), "json");
    assert_eq!(
        golden,
        bson::write(&bson::read(&golden).unwrap()).unwrap(),
        "bson"
    );
}

#[test]
fn data_tree_writes_read_back_to_the_golden_bson() {
    let golden = read_fixture("datatree/every_value_kind.bson");
    let tree = bson::read(&golden).unwrap();
    for compression in [
        DataTreeCompression::Lz4,
        DataTreeCompression::Lzma,
        DataTreeCompression::Brotli,
    ] {
        let written = data_tree_file::write(&tree, compression).unwrap();
        assert_eq!(
            golden,
            bson::write(&data_tree_file::read(&written, None).unwrap()).unwrap(),
            "{compression:?}"
        );
    }
    let text = typed_json::to_text(
        &resonite_assets::datatrees::DataTreeNode::Dictionary(tree),
        true,
    );
    let from_text = typed_json::parse(text.as_bytes())
        .unwrap()
        .into_dictionary()
        .unwrap();
    assert_eq!(golden, bson::write(&from_text).unwrap(), "typed json");
}

#[test]
fn the_package_folder_packs_to_the_golden_tree_assets_and_variants() {
    let packed = folder::pack(fixture("package"), Cursor::new(Vec::new()))
        .unwrap()
        .into_inner();
    let mut package = ResonitePackage::from_reader(Cursor::new(packed)).unwrap();
    assert_eq!(
        read_fixture("datatree/every_value_kind.bson"),
        bson::write(&package.read_main_tree().unwrap()).unwrap()
    );

    let main = package.main_asset_signature().unwrap();
    for signature in package.asset_signatures() {
        if signature != main {
            assert_eq!(
                read_fixture(&format!("package/Assets/{signature}")),
                package.read_asset(&signature).unwrap()
            );
        }
    }
    for signature in package.variant_signatures() {
        for identifier in package.variants_of(&signature) {
            let expected = read_fixture(&format!("package/Variants/{signature}/{identifier}"));
            assert_eq!(
                expected,
                package.read_variant(&signature, &identifier).unwrap()
            );
        }
    }
    assert_eq!(1, package.variant_signatures().len());
    assert_eq!(
        Some("mesh".to_owned()),
        package
            .read_metadata(&package.variant_signatures()[0])
            .unwrap()
            .map(|(kind, _)| kind)
    );
}

// The archive bytes the zip crate 2.4.2 wrote for this folder; a change to fixtures/package changes the hash.
#[test]
fn the_package_folder_packs_to_the_golden_archive_bytes() {
    let packed = folder::pack(fixture("package"), Cursor::new(Vec::new()))
        .unwrap()
        .into_inner();
    assert_eq!(
        (
            1802,
            "2897017fd545948caea609ebafd9350b868c5784cb0fa7f9d6c611d8397a8472".to_owned()
        ),
        (packed.len(), resonite_assets::packages::signature(&packed))
    );
}

#[test]
fn an_extracted_package_packs_again_to_the_same_contents() {
    let first = folder::pack(fixture("package"), Cursor::new(Vec::new()))
        .unwrap()
        .into_inner();
    let extracted = scratch("extract_round_trip");
    folder::extract(
        &mut ResonitePackage::from_reader(Cursor::new(first.clone())).unwrap(),
        &extracted,
    )
    .unwrap();
    let second = folder::pack(&extracted, Cursor::new(Vec::new()))
        .unwrap()
        .into_inner();

    let mut before = ResonitePackage::from_reader(Cursor::new(first)).unwrap();
    let mut after = ResonitePackage::from_reader(Cursor::new(second)).unwrap();
    assert_eq!(
        before.read_main_tree().unwrap(),
        after.read_main_tree().unwrap()
    );
    assert_eq!(
        before.read_record("R-Main").unwrap(),
        after.read_record("R-Main").unwrap()
    );
    assert_eq!(before.asset_signatures(), after.asset_signatures());
}

#[test]
fn a_changed_asset_is_refused_when_packing() {
    let tampered = scratch("tampered_package");
    copy_folder(&fixture("package"), &tampered);
    let assets = tampered.join("Assets");
    let mut first = std::fs::read_dir(&assets)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .collect::<Vec<_>>();
    first.sort();
    let mut bytes = std::fs::read(&first[0]).unwrap();
    bytes.push(0);
    std::fs::write(&first[0], bytes).unwrap();
    let error = folder::pack(&tampered, Cursor::new(Vec::new()))
        .expect_err("a changed asset must be refused");
    assert!(error.to_string().contains("was changed"), "{error}");
}

fn copy_folder(source: &std::path::Path, target: &std::path::Path) {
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
