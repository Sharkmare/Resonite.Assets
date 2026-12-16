import json

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets.binary import AssetFormatError
from resonite_assets.unity import (AssetBytes, GuidMap, UnityFile, UnityPackage, UnityProject, UnityReference,
                                   UnityHumanDescription, UnityMaterial, UnityMesh, UnitySceneGraph, UnityTextureImporter, json_form, yaml)

MANIFEST = json.loads(fixture_path("unity/cases.json").read_text(encoding="utf-8"))


@pytest.mark.parametrize("case", MANIFEST["packages"], ids=lambda case: case["input"])
def test_a_package_lists_every_entry_with_its_path_and_hashes(case):
    expected = json.loads(fixture_path("unity/" + case["outline"]).read_text(encoding="utf-8"))
    package = UnityPackage.read_file(fixture_path("unity/" + case["input"]), AssetBytes.NONE)
    assert json_form.package(package) == expected


@pytest.mark.parametrize("case", MANIFEST["yaml"], ids=lambda case: case["file"])
def test_a_yaml_file_reads_as_the_tree_it_was_written_from(case):
    data = fixture_bytes("unity/" + case["file"])
    if "meta" in case:
        assert json_form.node(UnityFile.read_meta(data)) == case["meta"]
    else:
        assert json_form.documents(UnityFile.read(data)) == case["documents"]


@pytest.mark.parametrize("case", MANIFEST["materials"], ids=lambda case: case["file"])
def test_a_material_reads_as_the_outline_worked_out_by_hand(case):
    assert json_form.material(UnityMaterial.read_file(fixture_path("unity/" + case["file"]))) == case["material"]


@pytest.mark.parametrize("name", MANIFEST["malformed_materials"])
def test_a_malformed_material_is_refused(name):
    with pytest.raises(AssetFormatError):
        UnityMaterial.read_file(fixture_path("unity/" + name))


@pytest.mark.parametrize("case", MANIFEST["meshes"], ids=lambda case: case["file"])
def test_a_mesh_reads_as_the_outline_worked_out_by_hand(case):
    assert json_form.mesh(UnityMesh.read_file(fixture_path("unity/" + case["file"]))) == case["mesh"]


@pytest.mark.parametrize("case", MANIFEST["unity_made_meshes"], ids=lambda case: case["file"])
def test_a_mesh_written_by_unity_reads_as_unity_reported_its_first_texture_coordinate_set(case):
    mesh = UnityMesh.read_file(fixture_path("unity/" + case["file"]))
    channel = next(channel for channel in mesh.channels if channel.name == "uv0")
    assert (channel.format, channel.dimension) == (case["format"], case["dimension"])
    assert list(channel.values) == case["values"]


@pytest.mark.parametrize("case", MANIFEST["unity_made_compressed_meshes"], ids=lambda case: case["file"])
def test_a_compressed_mesh_written_by_unity_reads_as_unity_decoded_it(case):
    mesh = UnityMesh.read_file(fixture_path("unity/" + case["file"]))
    assert mesh.compression == case["compression"]
    assert {channel.name: list(channel.values) for channel in mesh.channels} == case["channels"]
    assert list(mesh.indices) == case["indices"]


@pytest.mark.parametrize("name", MANIFEST["malformed_meshes"])
def test_a_malformed_mesh_is_refused(name):
    with pytest.raises(AssetFormatError):
        UnityMesh.read_file(fixture_path("unity/" + name))


@pytest.mark.parametrize("case", MANIFEST["human_descriptions"], ids=lambda case: case["file"])
def test_a_human_description_reads_as_the_outline_worked_out_by_hand(case):
    description = UnityHumanDescription.read_file(fixture_path("unity/" + case["file"]))
    assert json_form.human_description(description) == case["human_description"]


@pytest.mark.parametrize("name", MANIFEST["malformed_human_descriptions"])
def test_a_malformed_human_description_is_refused(name):
    with pytest.raises(AssetFormatError):
        UnityHumanDescription.read_file(fixture_path("unity/" + name))


@pytest.mark.parametrize("case", MANIFEST["texture_importers"], ids=lambda case: case["file"])
def test_a_texture_importer_reads_as_the_outline_worked_out_by_hand(case):
    importer = UnityTextureImporter.read_file(fixture_path("unity/" + case["file"]))
    assert json_form.texture_importer(importer) == case["texture_importer"]


@pytest.mark.parametrize("name", MANIFEST["malformed_texture_importers"])
def test_a_malformed_texture_importer_is_refused(name):
    with pytest.raises(AssetFormatError):
        UnityTextureImporter.read_file(fixture_path("unity/" + name))


@pytest.mark.parametrize("name", MANIFEST["malformed_packages"])
def test_a_malformed_package_is_refused(name):
    with pytest.raises(AssetFormatError):
        UnityPackage.read_file(fixture_path("unity/" + name))


@pytest.mark.parametrize("name", MANIFEST["malformed_yaml"])
def test_a_malformed_yaml_file_is_refused(name):
    with pytest.raises(AssetFormatError):
        UnityFile.read(fixture_bytes("unity/" + name))


def test_keeping_text_serialized_assets_keeps_the_yaml_and_drops_the_image():
    package = UnityPackage.read_file(fixture_path("unity/fixture_project.unitypackage"), AssetBytes.TEXT_SERIALIZED)
    assert package.entry_at("Assets/Fixture/Prefabs/Box.prefab").asset is not None
    image = package.entry_at("Assets/Fixture/Textures/Checker.png")
    assert image.asset is None and image.asset_length > 0
    assert package.entry_at("Assets/Fixture").is_folder


def test_the_assets_kept_are_the_bytes_the_project_holds():
    package = UnityPackage.read_file(fixture_path("unity/fixture_project.unitypackage"))
    for entry in package.entries:
        if entry.has_asset:
            assert entry.asset == fixture_bytes("unity/project/" + entry.path)


def test_extracting_lays_the_project_out_and_maps_every_guid(scratch):
    written = UnityPackage.extract(fixture_path("unity/fixture_project.unitypackage"), scratch)
    package = UnityPackage.read_file(fixture_path("unity/fixture_project.unitypackage"), AssetBytes.NONE)
    assert written.paths == package.guid_map().paths
    for entry in package.entries:
        if entry.has_asset:
            assert (scratch / entry.path).read_bytes() == fixture_bytes("unity/project/" + entry.path)
            assert (scratch / (entry.path + ".meta")).is_file()
    assert not list(scratch.glob(".unitypackage-staging-*"))


def test_a_project_folder_maps_the_same_guids_as_its_package():
    from_project = GuidMap.from_project(fixture_path("unity/project"))
    from_package = UnityPackage.read_file(fixture_path("unity/fixture_project.unitypackage"), AssetBytes.NONE).guid_map()
    assert from_project.paths == from_package.paths
    assert from_project.duplicates == []


@pytest.mark.parametrize("flow, file_id, guid, type_", [
    ("{fileID: 0}", 0, None, None),
    ("{fileID: -4400000000000000001}", -4400000000000000001, None, None),
    ("{fileID: 2100000, guid: 0f000000000000000000000000000006, type: 2}", 2100000, "0f000000000000000000000000000006", 2),
])
def test_a_reference_reads_its_file_id_guid_and_type(flow, file_id, guid, type_):
    assert UnityReference.of(yaml.parse("value: " + flow)["value"]) == UnityReference(file_id, guid, type_)


def test_the_deepest_nesting_the_reader_takes_reads_to_its_innermost_value():
    deepest = MANIFEST["deepest"]
    node = UnityFile.read(fixture_bytes("unity/" + deepest["file"])).documents[0].fields
    for _ in range(deepest["levels"]):
        node = node["a"]
    assert node.text == "1"


@pytest.mark.parametrize("text", ["a: 1\n  b: 2", "a: - b", "a: b: c", "a: [1, 2", 'a: "\\q"', "- a\nb: 1"])
def test_yaml_outside_what_unity_writes_is_refused(text):
    with pytest.raises(AssetFormatError):
        yaml.parse(text)


def test_a_repeated_key_keeps_every_value_in_order():
    mapping = yaml.parse("m:\n  data: 1\n  data: 2\n  other: 3")["m"]
    assert [node.text for node in mapping.get_all("data")] == ["1", "2"]
    assert mapping.get_first("data").text == "1"
    assert mapping.has_repeated_keys


def _path_of(graph, address):
    item = graph.objects[address]
    return _path_of(graph, item.parent) + "/" + item.name if item.parent is not None else item.name


def _scene_objects(graph):
    objects = []

    def visit(address, prefix):
        item = graph.objects[address]
        path = item.name if not prefix else prefix + "/" + item.name
        renderer = next((component for component in item.components if component.type_name == "MeshRenderer"), None)
        materials = renderer.fields["m_Materials"] if renderer is not None else None
        objects.append({
            "path": path, "active": item.active, "components": [component.type_name for component in item.components],
            "position": json_form.node(item.transform.fields["m_LocalPosition"]),
            "materials": [UnityReference.of(material).guid for material in materials.items] if materials is not None else [],
        })
        for child in item.children:
            visit(child, path)

    for root in graph.roots:
        visit(root, "")
    return objects


@pytest.mark.parametrize("case", MANIFEST["scenes"], ids=lambda case: case["asset"])
def test_a_scene_graph_matches_the_outline_worked_out_by_hand(case):
    package = UnityPackage.read_file(fixture_path("unity/" + case["package"]), AssetBytes.TEXT_SERIALIZED)
    project = UnityProject.from_packages(package)
    graph = UnitySceneGraph.resolve_path(project, case["asset"])
    assert [graph.objects[root].name for root in graph.roots] == case["roots"]
    assert _scene_objects(graph) == case["objects"]
    path_of_transform = {item.transform.address: _path_of(graph, item.address) for item in graph.objects.values() if item.transform}
    spinner = next((component for item in graph.objects.values() for component in item.components
                    if component.type_name == "MonoBehaviour"), None)
    spinner_target = path_of_transform[UnityReference.of(spinner.fields["target"]).file_id] if spinner else None
    assert spinner_target == case["spinner_target"]
    models = [{"model": model.model_path, "parent": path_of_transform[model.parent] if model.parent is not None else None,
               "overrides": len(model.overrides)} for model in graph.model_instances]
    assert models == case["model_instances"]
    attached = [{"path": item.name, "model": project.path_of(item.parent_in_model.model_guid), "file_id": str(item.parent_in_model.file_id)}
                for item in graph.objects.values() if item.parent_in_model is not None]
    assert attached == case["attached_to_models"]
    stale = [{"property": entry.override.property_path, "target_file_id": str(entry.override.target.file_id),
              "reason": entry.reason} for entry in graph.stale_overrides]
    assert stale == case["stale_overrides"]
    assert graph.unresolved == []
