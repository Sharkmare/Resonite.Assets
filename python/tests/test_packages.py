import datetime as dt
import io
import shutil
import zipfile

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets import datatrees, jsontext, packages
from resonite_assets.binary import AssetFormatError
from resonite_assets.compression import AssetEncoding

MESH_SIGNATURE = "ab5a2c726f8878406f9c3d52ed824e96a5f64ffca34201658e1aac6f2ec19f08"


def pack(folder) -> bytes:
    output = io.BytesIO()
    packages.pack(folder, output)
    return output.getvalue()


def extracted_fixture(scratch):
    packed = pack(fixture_path("package"))
    folder = scratch / "extracted"
    with packages.ResonitePackage(packed) as package:
        packages.extract(package, folder)
    return packed, folder


def test_fixture_folder_packs_to_the_golden_tree():
    with packages.ResonitePackage(pack(fixture_path("package"))) as package:
        assert datatrees.bson_write(package.read_main_tree()) == fixture_bytes("datatree/every_value_kind.bson")
        assert package.read_asset(MESH_SIGNATURE) == fixture_bytes(f"package/Assets/{MESH_SIGNATURE}")
        assert package.variants_of(MESH_SIGNATURE) == ["lod1"]
        assert package.read_variant(MESH_SIGNATURE, "lod1") == fixture_bytes(f"package/Variants/{MESH_SIGNATURE}/lod1")
        assert package.read_metadata(MESH_SIGNATURE)[0] == "mesh"


def test_extracting_the_packed_fixture_gives_the_fixture_folder_back(scratch):
    _, folder = extracted_fixture(scratch)
    expected = sorted(path.relative_to(fixture_path("package")) for path in fixture_path("package").rglob("*") if path.is_file())
    written = sorted(path.relative_to(folder) for path in folder.rglob("*") if path.is_file())
    assert written == expected
    for relative in expected:
        assert (folder / relative).read_bytes() == (fixture_path("package") / relative).read_bytes(), relative


def test_edited_tree_is_packed_with_the_assets_records_and_manifest_kept(scratch):
    original, folder = extracted_fixture(scratch)
    tree_path = folder / packages.MAIN_TREE_FILE
    tree = datatrees.json_loads(tree_path.read_bytes())
    tree["Edited"] = "yes"
    tree_path.write_text(datatrees.json_dumps(tree), encoding="utf-8", newline="")

    with packages.ResonitePackage(pack(folder)) as repacked, packages.ResonitePackage(original) as before:
        assert datatrees.bson_write(repacked.read_main_tree()) == datatrees.bson_write(tree)
        assert repacked.read_record()["assetManifest"] == before.read_record()["assetManifest"]
        assert repacked.read_record()["creationTime"] == before.read_record()["creationTime"]
        assert repacked.main_asset_signature() != before.main_asset_signature()
        assert len(repacked.asset_signatures) == 2
        assert repacked.variants_of(MESH_SIGNATURE) == ["lod1"]


def test_unedited_folder_without_tree_json_packs_the_same_main_asset(scratch):
    original, folder = extracted_fixture(scratch)
    (folder / packages.MAIN_TREE_FILE).unlink()
    with packages.ResonitePackage(pack(folder)) as repacked, packages.ResonitePackage(original) as before:
        assert repacked.main_asset_signature() == before.main_asset_signature()


def test_changed_asset_bytes_are_refused(scratch):
    _, folder = extracted_fixture(scratch)
    (folder / "Assets" / MESH_SIGNATURE).write_bytes(bytes([9, 9, 9]))
    with pytest.raises(AssetFormatError, match="was changed"):
        pack(folder)


def test_written_package_reads_back_tree_assets_metadata_and_variants():
    mesh = fixture_bytes("meshx/triangle.lz4.meshx")
    tree = datatrees.bson_read(fixture_bytes("datatree/every_value_kind.bson"))
    output = io.BytesIO()
    with packages.ResonitePackageWriter(output) as writer:
        signature = writer.write_asset(mesh)
        assert writer.write_asset(mesh) == signature
        writer.write_metadata(signature, "mesh", {"vertexCount": 3})
        writer.write_variant(signature, "lod1", b"variant")
        writer.write_main_object(tree, "Written", dt.datetime(2026, 12, 15, tzinfo=dt.timezone.utc))

    with packages.ResonitePackage(output.getvalue()) as package:
        record = package.read_record()
        assert record["name"] == "Written"
        assert record["creationTime"] == "2026-12-15T00:00:00.0000000Z"
        assert record["assetManifest"] == [{"hash": signature, "bytes": len(mesh)}]
        assert datatrees.bson_write(package.read_main_tree()) == datatrees.bson_write(tree)
        assert package.read_asset(signature) == mesh
        assert package.read_metadata(signature) == ("mesh", {"vertexCount": 3})
        assert package.read_variant(signature, "lod1") == b"variant"


MAIN_SIGNATURE = "cbbb236869893f9a168919a5f13a0902f2deb771cc45ac32e7d022259e38645f"


def test_a_folder_with_neither_tree_json_nor_main_asset_is_refused(scratch):
    folder = scratch / "bare"
    shutil.copytree(fixture_path("package"), folder)
    (folder / packages.MAIN_TREE_FILE).unlink()
    record_path = folder / "R-Main.record"
    record_text = record_path.read_text(encoding="utf-8")
    record_path.write_text(record_text.replace(f'"packdb:///{MAIN_SIGNATURE}"', "null"), encoding="utf-8")
    with pytest.raises(AssetFormatError):
        pack(folder)


def test_a_folder_whose_main_asset_is_missing_cannot_be_read(scratch):
    folder = scratch / "missing"
    shutil.copytree(fixture_path("package"), folder)
    (folder / packages.MAIN_TREE_FILE).unlink()
    (folder / "Assets" / MAIN_SIGNATURE).unlink()
    with pytest.raises(OSError):
        pack(folder)


def test_record_numbers_keep_their_text():
    record = jsontext.loads_nodes('{"rating": 1.50, "visits": 3, "big": 1e3}')
    assert record == {"rating": 1.5, "visits": 3, "big": 1000.0}
    assert jsontext.dumps(record, indented=False) == '{"rating":1.50,"visits":3,"big":1e3}'


@pytest.mark.parametrize("url, signature", [
    ("packdb:///abc", "abc"),
    ("packdb:///abc.meshx", "abc"),
    ("packdb:///", None),
])
def test_asset_url_names_its_signature(url, signature):
    assert packages.signature_from_url(url) == signature


def test_a_url_of_another_scheme_is_refused():
    with pytest.raises(AssetFormatError):
        packages.signature_from_url("resdb:///abc")


def test_mesh_asset_in_the_fixture_is_the_lz4_triangle():
    assert packages.signature(fixture_bytes("meshx/triangle.lz4.meshx")) == MESH_SIGNATURE
    assert AssetEncoding.LZ4 == 1


@pytest.mark.parametrize("target_exists", [False, True])
def test_an_extract_that_fails_part_way_leaves_the_target_as_it_was(scratch, target_exists):
    packed = io.BytesIO()
    with zipfile.ZipFile(packed, "w") as archive:
        archive.writestr("R-Main.record", "{}")
        archive.writestr("R-Zlast.record", "not json")
    extracted = scratch / "extracted"
    if target_exists:
        extracted.mkdir()
        (extracted / "R-Main.record").write_text("old")

    with packages.ResonitePackage(packed.getvalue()) as package, pytest.raises(AssetFormatError):
        packages.extract(package, extracted)

    assert sorted(path.relative_to(scratch).as_posix() for path in scratch.rglob("*")) == (["extracted", "extracted/R-Main.record"] if target_exists else [])
    if target_exists:
        assert (extracted / "R-Main.record").read_text() == "old"
