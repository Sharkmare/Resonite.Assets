mod common;

use common::{golden_names, read_fixture, stems_with_extension};
use resonite_assets::animations::animx;
use resonite_assets::compression::{lz4_chunks, AssetEncoding};
use resonite_assets::datatrees::file::{self as data_tree_file, DataTreeCompression};
use resonite_assets::meshes::meshx;

#[test]
fn lz4_writes_the_engine_chunks_of_every_fixture() {
    let names = stems_with_extension("lz4", "lz4");
    assert!(!names.is_empty());
    for name in names {
        let packed = read_fixture(&format!("lz4/{name}.lz4"));
        let mut written = Vec::new();
        lz4_chunks::compress(&lz4_chunks::decompress(&packed).unwrap(), &mut written);
        assert!(written == packed, "lz4/{name}.lz4");
    }
}

#[test]
fn lz4_writes_the_engine_body_of_every_asset_fixture() {
    for name in golden_names("meshx", "meshx") {
        let packed = read_fixture(&format!("meshx/{name}.lz4.meshx"));
        let written = meshx::write(&meshx::read(&packed).unwrap(), AssetEncoding::Lz4).unwrap();
        assert!(written == packed, "meshx/{name}.lz4.meshx");
    }
    for name in golden_names("animx", "animx") {
        let packed = read_fixture(&format!("animx/{name}.lz4.animx"));
        let written = animx::write(&animx::read(&packed).unwrap(), AssetEncoding::Lz4).unwrap();
        assert!(written == packed, "animx/{name}.lz4.animx");
    }
}

#[test]
fn lz4_writes_the_engine_bytes_of_every_data_tree_fixture() {
    let names = stems_with_extension("datatree", "lz4bson");
    assert!(!names.is_empty());
    for name in names {
        let packed = read_fixture(&format!("datatree/{name}.lz4bson"));
        let (bson, _) = data_tree_file::read_bson(&packed, None).unwrap();
        let written = data_tree_file::write_bson(&bson, DataTreeCompression::Lz4).unwrap();
        assert!(written == packed, "datatree/{name}.lz4bson");
    }
}
