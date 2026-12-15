import pytest
from conftest import fixture_bytes, fixture_names, fixture_path

from resonite_assets import animj, animx, datatrees, meshes
from resonite_assets.compression import AssetEncoding

ENCODINGS = [AssetEncoding.PLAIN, AssetEncoding.LZ4, AssetEncoding.LZMA]


def plain_name(name: str) -> str:
    parts = name.split(".")
    return f"{parts[0]}.plain.{parts[-1]}"


@pytest.mark.parametrize("name", fixture_names("meshx", "*.meshx"))
def test_every_meshx_encoding_decodes_to_the_plain_fixture(name):
    mesh = meshes.read(fixture_bytes(f"meshx/{name}"))
    assert meshes.to_bytes(mesh, AssetEncoding.PLAIN) == fixture_bytes(f"meshx/{plain_name(name)}")


@pytest.mark.parametrize("name", fixture_names("animx", "*.animx"))
def test_every_animx_encoding_decodes_to_the_plain_fixture(name):
    animation = animx.read(fixture_bytes(f"animx/{name}"))
    assert animx.to_bytes(animation, AssetEncoding.PLAIN) == fixture_bytes(f"animx/{plain_name(name)}")


@pytest.mark.parametrize("name", fixture_names("meshx", "*.plain.meshx"))
@pytest.mark.parametrize("encoding", ENCODINGS)
def test_meshx_written_in_every_encoding_reads_back_to_the_plain_fixture(name, encoding):
    plain = fixture_bytes(f"meshx/{name}")
    written = meshes.to_bytes(meshes.read(plain), encoding)
    assert meshes.to_bytes(meshes.read(written), AssetEncoding.PLAIN) == plain


@pytest.mark.parametrize("name", fixture_names("animx", "*.plain.animx"))
@pytest.mark.parametrize("encoding", ENCODINGS)
def test_animx_written_in_every_encoding_reads_back_to_the_plain_fixture(name, encoding):
    plain = fixture_bytes(f"animx/{name}")
    written = animx.to_bytes(animx.read(plain), encoding)
    assert animx.to_bytes(animx.read(written), AssetEncoding.PLAIN) == plain


# Not part of the contract, which lets compressed bytes differ: python-lz4 at HC level 9 happens to give the same chunks as K4os for these files. A failure here alone means the encoders drifted, not that a file broke.
@pytest.mark.parametrize("name", fixture_names("meshx", "*.lz4.meshx") + fixture_names("animx", "*.lz4.animx"))
def test_lz4_output_matches_the_dotnet_bytes(name):
    folder = "meshx" if name.endswith(".meshx") else "animx"
    module = meshes if folder == "meshx" else animx
    assert module.to_bytes(module.read(fixture_bytes(f"{folder}/{name}")), AssetEncoding.LZ4) == fixture_bytes(f"{folder}/{name}")


@pytest.mark.parametrize("name", fixture_names("animj", "*.animj"))
def test_animj_import_gives_the_imported_animx(name):
    stem = name.removesuffix(".animj")
    animation = animj.read_file(fixture_path(f"animj/{name}"))
    assert animx.to_bytes(animation, AssetEncoding.PLAIN) == fixture_bytes(f"animj/{stem}.imported.plain.animx")


@pytest.mark.parametrize("name", fixture_names("animj", "*.animj"))
def test_animj_written_from_the_import_matches_the_dotnet_text(name):
    stem = name.removesuffix(".animj")
    animation = animx.read(fixture_bytes(f"animj/{stem}.imported.plain.animx"))
    assert animj.dumps(animation).encode("utf-8") == fixture_bytes(f"animj/{name}")


@pytest.mark.parametrize("name", fixture_names("datatree", "*.*"))
def test_every_data_tree_container_decodes_to_the_golden_bson(name):
    stem, extension = name.split(".", 1)
    golden = fixture_bytes(f"datatree/{stem}.bson")
    raw = fixture_bytes(f"datatree/{name}")
    if extension == "bson":
        tree = datatrees.bson_read(raw)
    elif extension == "json":
        tree = datatrees.json_loads(raw)
    else:
        tree = datatrees.read(raw, datatrees.headerless_compression_for(name))
    assert datatrees.bson_write(tree) == golden


@pytest.mark.parametrize("compression", list(datatrees.DataTreeCompression)[1:])
def test_data_tree_files_written_in_every_compression_read_back(compression):
    golden = fixture_bytes("datatree/every_value_kind.bson")
    written = datatrees.to_bytes(datatrees.bson_read(golden), compression)
    assert written[:4] == b"FrDT"
    assert datatrees.bson_write(datatrees.read(written)) == golden


def test_typed_json_text_matches_the_dotnet_text():
    tree = datatrees.bson_read(fixture_bytes("datatree/every_value_kind.bson"))
    assert datatrees.json_dumps(tree).encode("utf-8") == fixture_bytes("datatree/every_value_kind.json")


# Outside the contract as the LZ4 check above is: the brotli module at quality 9 matches .NET's encoder here.
def test_brotli_output_matches_the_dotnet_bytes():
    tree = datatrees.bson_read(fixture_bytes("datatree/every_value_kind.bson"))
    assert datatrees.to_bytes(tree, datatrees.DataTreeCompression.BROTLI) == fixture_bytes("datatree/every_value_kind.brson")
