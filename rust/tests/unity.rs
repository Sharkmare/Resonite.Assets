//! fixtures/unity is written by build_unity_fixtures.py, each outline from the tree it came from.
mod common;

use common::{fixture, manifest, read_fixture, scratch, text};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::json::Json;
use resonite_assets::meshes::{meshx, ColorProfile, Mesh};
use resonite_assets::unity::yaml::{self, YamlNode};
use resonite_assets::unity::{
    bone_paths, json_form, unity_mesh_to_mesh, AssetBytes, GuidMap, UnityFile,
    UnityHumanDescription, UnityMaterial, UnityMesh, UnityMeshOptions, UnityPackage, UnityProject,
    UnityReference, UnitySceneGraph, UnityTextureImporter,
};
use resonite_assets::Error;

fn array(value: &Json) -> &[Json] {
    match value {
        Json::Array(items) => items,
        other => panic!("not an array: {}", other.kind_name()),
    }
}

fn number_text(value: &Json) -> String {
    match value {
        Json::Number(digits) => digits.clone(),
        other => panic!("not a number: {}", other.kind_name()),
    }
}

fn strings(value: &Json) -> Vec<String> {
    array(value).iter().map(text).collect()
}

fn fixture_package() -> String {
    fixture("unity/fixture_project.unitypackage")
        .to_string_lossy()
        .into_owned()
}

#[test]
fn a_package_lists_every_entry_with_its_path_and_hashes() {
    let cases = manifest("unity");
    for case in array(cases.get("packages").unwrap()) {
        let input = text(case.get("input").unwrap());
        let expected = Json::parse(&read_fixture(&format!(
            "unity/{}",
            text(case.get("outline").unwrap())
        )))
        .unwrap();
        let package =
            UnityPackage::read_file(fixture(&format!("unity/{input}")), AssetBytes::None).unwrap();
        assert_eq!(json_form::package(&package), expected, "{input}");
    }
}

#[test]
fn a_yaml_file_reads_as_the_tree_it_was_written_from() {
    let cases = manifest("unity");
    let checked = array(cases.get("yaml").unwrap());
    assert!(!checked.is_empty());
    for case in checked {
        let file = text(case.get("file").unwrap());
        let bytes = read_fixture(&format!("unity/{file}"));
        match case.get("meta") {
            Some(expected) => assert_eq!(
                &json_form::node(&UnityFile::read_meta(&bytes, &file).unwrap()),
                expected,
                "{file}"
            ),
            None => assert_eq!(
                &json_form::documents(&UnityFile::read(&bytes, &file).unwrap()),
                case.get("documents").unwrap(),
                "{file}"
            ),
        }
    }
}

#[test]
fn a_malformed_package_is_refused() {
    let cases = manifest("unity");
    for name in strings(cases.get("malformed_packages").unwrap()) {
        match UnityPackage::read_file(fixture(&format!("unity/{name}")), AssetBytes::All) {
            Err(Error::InvalidData(_)) => {}
            Err(other) => panic!("{name} failed with {other:?}, not as malformed data"),
            Ok(_) => panic!("{name} was read"),
        }
    }
}

#[test]
fn a_material_reads_as_the_outline_worked_out_by_hand() {
    let cases = manifest("unity");
    let checked = array(cases.get("materials").unwrap());
    assert!(!checked.is_empty());
    for case in checked {
        let file = text(case.get("file").unwrap());
        let material = UnityMaterial::read_file(fixture(&format!("unity/{file}"))).unwrap();
        assert_eq!(
            &json_form::material(&material),
            case.get("material").unwrap(),
            "{file}"
        );
    }
}

#[test]
fn a_malformed_material_is_refused() {
    let cases = manifest("unity");
    for name in strings(cases.get("malformed_materials").unwrap()) {
        let outcome = UnityMaterial::read_file(fixture(&format!("unity/{name}")));
        assert!(
            matches!(outcome, Err(Error::InvalidData(_))),
            "{name}: {outcome:?}"
        );
    }
}

#[test]
fn a_mesh_reads_as_the_outline_worked_out_by_hand() {
    let cases = manifest("unity");
    let checked = array(cases.get("meshes").unwrap());
    assert!(!checked.is_empty());
    for case in checked {
        let file = text(case.get("file").unwrap());
        let mesh = UnityMesh::read_file(fixture(&format!("unity/{file}"))).unwrap();
        assert_eq!(
            &json_form::mesh(&mesh).unwrap(),
            case.get("mesh").unwrap(),
            "{file}"
        );
    }
}

#[test]
fn a_mesh_written_by_unity_reads_as_unity_reported_its_first_texture_coordinate_set() {
    let cases = manifest("unity");
    let checked = array(cases.get("unity_made_meshes").unwrap());
    assert!(!checked.is_empty());
    for case in checked {
        let file = text(case.get("file").unwrap());
        let mesh = UnityMesh::read_file(fixture(&format!("unity/{file}"))).unwrap();
        let channel = mesh
            .channels
            .iter()
            .find(|candidate| candidate.name == "uv0")
            .unwrap();
        assert_eq!(
            channel.format.to_string(),
            number_text(case.get("format").unwrap()),
            "{file}"
        );
        assert_eq!(
            channel.dimension.to_string(),
            number_text(case.get("dimension").unwrap()),
            "{file}"
        );
        let expected: Vec<f64> = array(case.get("values").unwrap())
            .iter()
            .map(|value| number_text(value).parse().unwrap())
            .collect();
        assert_eq!(channel.values, expected, "{file}");
    }
}

#[test]
fn a_compressed_mesh_written_by_unity_reads_as_unity_decoded_it() {
    let cases = manifest("unity");
    let checked = array(cases.get("unity_made_compressed_meshes").unwrap());
    assert!(!checked.is_empty());
    for case in checked {
        let file = text(case.get("file").unwrap());
        let mesh = UnityMesh::read_file(fixture(&format!("unity/{file}"))).unwrap();
        assert_eq!(
            mesh.compression,
            text(case.get("compression").unwrap()),
            "{file}"
        );
        let Json::Object(expected_channels) = case.get("channels").unwrap() else {
            panic!("channels is not an object");
        };
        assert_eq!(mesh.channels.len(), expected_channels.len(), "{file}");
        for (name, expected) in expected_channels {
            let channel = mesh
                .channels
                .iter()
                .find(|candidate| candidate.name == name)
                .unwrap();
            let values: Vec<f64> = array(expected)
                .iter()
                .map(|value| number_text(value).parse().unwrap())
                .collect();
            assert_eq!(channel.values, values, "{file} {name}");
        }
        let indices: Vec<u32> = array(case.get("indices").unwrap())
            .iter()
            .map(|value| number_text(value).parse().unwrap())
            .collect();
        assert_eq!(mesh.indices, indices, "{file}");
    }
}

#[test]
fn a_malformed_mesh_is_refused() {
    let cases = manifest("unity");
    for name in strings(cases.get("malformed_meshes").unwrap()) {
        let outcome = UnityMesh::read_file(fixture(&format!("unity/{name}")));
        assert!(
            matches!(outcome, Err(Error::InvalidData(_))),
            "{name}: {outcome:?}"
        );
    }
}

#[test]
fn a_human_description_reads_as_the_outline_worked_out_by_hand() {
    let cases = manifest("unity");
    let checked = array(cases.get("human_descriptions").unwrap());
    assert!(!checked.is_empty());
    for case in checked {
        let file = text(case.get("file").unwrap());
        let description =
            UnityHumanDescription::read_file(fixture(&format!("unity/{file}"))).unwrap();
        assert_eq!(
            &json_form::human_description(&description),
            case.get("human_description").unwrap(),
            "{file}"
        );
    }
}

#[test]
fn a_malformed_human_description_is_refused() {
    let cases = manifest("unity");
    for name in strings(cases.get("malformed_human_descriptions").unwrap()) {
        let outcome = UnityHumanDescription::read_file(fixture(&format!("unity/{name}")));
        assert!(
            matches!(outcome, Err(Error::InvalidData(_))),
            "{name}: {outcome:?}"
        );
    }
}

#[test]
fn a_texture_importer_reads_as_the_outline_worked_out_by_hand() {
    let cases = manifest("unity");
    let checked = array(cases.get("texture_importers").unwrap());
    assert!(!checked.is_empty());
    for case in checked {
        let file = text(case.get("file").unwrap());
        let importer = UnityTextureImporter::read_file(fixture(&format!("unity/{file}"))).unwrap();
        assert_eq!(
            &json_form::texture_importer(&importer),
            case.get("texture_importer").unwrap(),
            "{file}"
        );
    }
}

#[test]
fn a_malformed_texture_importer_is_refused() {
    let cases = manifest("unity");
    for name in strings(cases.get("malformed_texture_importers").unwrap()) {
        let outcome = UnityTextureImporter::read_file(fixture(&format!("unity/{name}")));
        assert!(
            matches!(outcome, Err(Error::InvalidData(_))),
            "{name}: {outcome:?}"
        );
    }
}

#[test]
fn a_malformed_yaml_file_is_refused() {
    let cases = manifest("unity");
    for name in strings(cases.get("malformed_yaml").unwrap()) {
        let outcome = UnityFile::read(&read_fixture(&format!("unity/{name}")), &name);
        assert!(
            matches!(outcome, Err(Error::InvalidData(_))),
            "{name}: {outcome:?}"
        );
    }
}

#[test]
fn the_deepest_nesting_the_reader_takes_reads_to_its_innermost_value() {
    let cases = manifest("unity");
    let deepest = cases.get("deepest").unwrap();
    let file = UnityFile::read(
        &read_fixture(&format!("unity/{}", text(deepest.get("file").unwrap()))),
        "deep",
    )
    .unwrap();
    let levels: usize = match deepest.get("levels").unwrap() {
        Json::Number(digits) => digits.parse().unwrap(),
        other => panic!("levels is {}", other.kind_name()),
    };
    let mut node = &file.documents[0].fields;
    for _ in 0..levels {
        node = node.get("a").unwrap();
    }
    assert_eq!(node.text(), Some("1"));
}

#[test]
fn keeping_text_serialized_assets_keeps_the_yaml_and_drops_the_image() {
    let package = UnityPackage::read_file(fixture_package(), AssetBytes::TextSerialized).unwrap();
    assert!(package
        .entry_at("Assets/Fixture/Prefabs/Box.prefab")
        .unwrap()
        .asset
        .is_some());
    let image = package
        .entry_at("Assets/Fixture/Textures/Checker.png")
        .unwrap();
    assert!(image.asset.is_none() && image.asset_length > 0);
    assert!(package.entry_at("Assets/Fixture").unwrap().is_folder());
}

#[test]
fn the_assets_kept_are_the_bytes_the_project_holds() {
    let package = UnityPackage::read_file(fixture_package(), AssetBytes::All).unwrap();
    for entry in package.entries.iter().filter(|entry| entry.has_asset) {
        assert_eq!(
            entry.asset.as_deref(),
            Some(&read_fixture(&format!("unity/project/{}", entry.path))[..]),
            "{}",
            entry.path
        );
    }
}

#[test]
fn extracting_lays_the_project_out_and_maps_every_guid() {
    let target = scratch("unity_extract");
    let written = UnityPackage::extract(fixture_package(), &target).unwrap();
    let package = UnityPackage::read_file(fixture_package(), AssetBytes::None).unwrap();
    assert_eq!(written.paths, package.guid_map().paths);
    for entry in package.entries.iter().filter(|entry| entry.has_asset) {
        assert_eq!(
            std::fs::read(target.join(&entry.path)).unwrap(),
            read_fixture(&format!("unity/project/{}", entry.path))
        );
        assert!(target.join(format!("{}.meta", entry.path)).is_file());
    }
    let staging_left = std::fs::read_dir(&target).unwrap().any(|entry| {
        entry
            .unwrap()
            .file_name()
            .to_string_lossy()
            .starts_with(".unitypackage-staging-")
    });
    assert!(!staging_left);
}

#[test]
fn a_project_folder_maps_the_same_guids_as_its_package() {
    let from_project = GuidMap::from_project(fixture("unity/project")).unwrap();
    let from_package = UnityPackage::read_file(fixture_package(), AssetBytes::None)
        .unwrap()
        .guid_map();
    let mut project_paths: Vec<_> = from_project.paths.iter().collect();
    let mut package_paths: Vec<_> = from_package.paths.iter().collect();
    project_paths.sort();
    package_paths.sort();
    assert_eq!(project_paths, package_paths);
    assert!(from_project.duplicates.is_empty());
}

#[test]
fn a_reference_reads_its_file_id_guid_and_type() {
    let cases: [(&str, i64, Option<&str>, Option<i32>); 3] = [
        ("{fileID: 0}", 0, None, None),
        (
            "{fileID: -4400000000000000001}",
            -4400000000000000001,
            None,
            None,
        ),
        (
            "{fileID: 2100000, guid: 0f000000000000000000000000000006, type: 2}",
            2100000,
            Some("0f000000000000000000000000000006"),
            Some(2),
        ),
    ];
    for (flow, file_id, guid, reference_type) in cases {
        let root = yaml::parse(&format!("value: {flow}"), "test", 1).unwrap();
        assert_eq!(
            UnityReference::of(root.get("value")),
            Some(UnityReference {
                file_id,
                guid: guid.map(str::to_owned),
                reference_type
            })
        );
    }
}

fn path_of(graph: &UnitySceneGraph, address: i64) -> String {
    let item = graph.objects.get(&address).unwrap();
    match item.parent {
        Some(parent) => format!("{}/{}", path_of(graph, parent), item.name),
        None => item.name.clone(),
    }
}

fn scene_objects(graph: &UnitySceneGraph) -> Json {
    fn visit(graph: &UnitySceneGraph, address: i64, prefix: &str, objects: &mut Vec<Json>) {
        let item = graph.objects.get(&address).unwrap();
        let path = if prefix.is_empty() {
            item.name.clone()
        } else {
            format!("{prefix}/{}", item.name)
        };
        let materials = item
            .components
            .iter()
            .find(|component| component.type_name == "MeshRenderer")
            .and_then(|renderer| renderer.fields.get("m_Materials"))
            .and_then(YamlNode::items)
            .map(|items| {
                items
                    .iter()
                    .map(|material| {
                        Json::String(UnityReference::of(Some(material)).unwrap().guid.unwrap())
                    })
                    .collect()
            })
            .unwrap_or_default();
        objects.push(Json::Object(vec![
            ("path".into(), Json::string(path.clone())),
            ("active".into(), Json::Bool(item.active)),
            (
                "components".into(),
                Json::Array(
                    item.components
                        .iter()
                        .map(|component| Json::string(component.type_name.clone()))
                        .collect(),
                ),
            ),
            (
                "position".into(),
                json_form::node(
                    item.transform
                        .as_ref()
                        .unwrap()
                        .fields
                        .get("m_LocalPosition")
                        .unwrap(),
                ),
            ),
            ("materials".into(), Json::Array(materials)),
        ]));
        for &child in &item.children {
            visit(graph, child, &path, objects);
        }
    }
    let mut objects = Vec::new();
    for &root in &graph.roots {
        visit(graph, root, "", &mut objects);
    }
    Json::Array(objects)
}

fn optional_text(value: Option<String>) -> Json {
    value.map_or(Json::Null, Json::String)
}

#[test]
fn a_scene_graph_matches_the_outline_worked_out_by_hand() {
    let cases = manifest("unity");
    for case in array(cases.get("scenes").unwrap()) {
        let asset = text(case.get("asset").unwrap());
        let package = UnityPackage::read_file(
            fixture(&format!("unity/{}", text(case.get("package").unwrap()))),
            AssetBytes::TextSerialized,
        )
        .unwrap();
        let project = UnityProject::from_packages(&[&package]);
        let graph = UnitySceneGraph::resolve_path(&project, &asset).unwrap();
        let roots: Vec<String> = graph
            .roots
            .iter()
            .map(|root| graph.objects.get(root).unwrap().name.clone())
            .collect();
        assert_eq!(roots, strings(case.get("roots").unwrap()), "{asset}");
        assert_eq!(
            &scene_objects(&graph),
            case.get("objects").unwrap(),
            "{asset}"
        );

        let path_of_transform = |address: i64| {
            graph
                .objects
                .values()
                .find(|item| {
                    item.transform
                        .as_ref()
                        .is_some_and(|transform| transform.address == address)
                })
                .map(|item| path_of(&graph, item.address))
        };
        let spinner_target = graph
            .objects
            .values()
            .flat_map(|item| &item.components)
            .find(|component| component.type_name == "MonoBehaviour")
            .map(|spinner| {
                path_of_transform(
                    UnityReference::of(spinner.fields.get("target"))
                        .unwrap()
                        .file_id,
                )
                .unwrap()
            });
        assert_eq!(
            optional_text(spinner_target),
            *case.get("spinner_target").unwrap(),
            "{asset}"
        );

        let models = Json::Array(
            graph
                .model_instances
                .iter()
                .map(|model| {
                    Json::Object(vec![
                        ("model".into(), optional_text(model.model_path.clone())),
                        (
                            "parent".into(),
                            optional_text(model.parent.and_then(&path_of_transform)),
                        ),
                        (
                            "overrides".into(),
                            Json::integer(model.overrides.len() as i64),
                        ),
                    ])
                })
                .collect(),
        );
        assert_eq!(&models, case.get("model_instances").unwrap(), "{asset}");

        let attached = Json::Array(
            graph
                .objects
                .values()
                .filter_map(|item| {
                    let reference = item.parent_in_model.as_ref()?;
                    Some(Json::Object(vec![
                        ("path".into(), Json::string(item.name.clone())),
                        (
                            "model".into(),
                            optional_text(
                                project.path_of(&reference.model_guid).map(str::to_owned),
                            ),
                        ),
                        (
                            "file_id".into(),
                            Json::string(reference.file_id.to_string()),
                        ),
                    ]))
                })
                .collect(),
        );
        assert_eq!(
            &attached,
            case.get("attached_to_models").unwrap(),
            "{asset}"
        );

        let stale = Json::Array(
            graph
                .stale_overrides
                .iter()
                .map(|entry| {
                    Json::Object(vec![
                        (
                            "property".into(),
                            Json::string(entry.change.property_path.clone()),
                        ),
                        (
                            "target_file_id".into(),
                            Json::string(entry.change.target.file_id.to_string()),
                        ),
                        ("reason".into(), Json::string(entry.reason.clone())),
                    ])
                })
                .collect(),
        );
        assert_eq!(&stale, case.get("stale_overrides").unwrap(), "{asset}");
        assert!(
            graph.unresolved.is_empty(),
            "{asset}: {:?}",
            graph.unresolved
        );
    }
}

const CONVERSION_TOLERANCE: f64 = 1e-6;

fn floats(values: &[f32]) -> Json {
    Json::Array(
        values
            .iter()
            .map(|value| Json::float32(*value).unwrap())
            .collect(),
    )
}

fn rows<T>(items: &Option<Vec<T>>, parts: impl Fn(&T) -> Vec<f32>) -> Json {
    match items {
        None => Json::Null,
        Some(items) => Json::Array(items.iter().map(|item| floats(&parts(item))).collect()),
    }
}

fn object(pairs: Vec<(&str, Json)>) -> Json {
    Json::Object(
        pairs
            .into_iter()
            .map(|(key, value)| (key.to_owned(), value))
            .collect(),
    )
}

fn whole_numbers(values: &[i64]) -> Json {
    Json::Array(values.iter().map(|value| Json::integer(*value)).collect())
}

fn summary(mesh: &Mesh) -> Json {
    let some = |items: &Vec<resonite_assets::values::Float3>| Some(items.clone());
    let positions = rows(&some(&mesh.positions), |p| vec![p.x, p.y, p.z]);
    let bindings = match &mesh.bone_bindings {
        None => Json::Null,
        Some(bindings) => Json::Array(
            bindings
                .iter()
                .map(|binding| {
                    object(vec![
                        (
                            "bone_indices",
                            whole_numbers(&binding.bone_indices.map(i64::from)),
                        ),
                        ("weights", floats(&binding.weights)),
                    ])
                })
                .collect(),
        ),
    };
    object(vec![
        ("positions", positions),
        ("normals", rows(&mesh.normals, |p| vec![p.x, p.y, p.z])),
        (
            "tangents",
            rows(&mesh.tangents, |p| vec![p.x, p.y, p.z, p.w]),
        ),
        ("colors", rows(&mesh.colors, |c| vec![c.r, c.g, c.b, c.a])),
        ("color_profile", Json::string(mesh.color_profile.name())),
        (
            "uv_channels",
            Json::Array(
                mesh.uv_channels
                    .iter()
                    .map(|channel| {
                        object(vec![
                            ("dimension", Json::integer(channel.dimension)),
                            ("values", floats(&channel.values)),
                        ])
                    })
                    .collect(),
            ),
        ),
        ("bone_bindings", bindings),
        (
            "submeshes",
            Json::Array(
                mesh.submeshes
                    .iter()
                    .map(|submesh| {
                        let submesh = submesh.as_ref().unwrap();
                        let indices: Vec<i64> = submesh
                            .indices
                            .iter()
                            .map(|index| i64::from(*index))
                            .collect();
                        object(vec![
                            ("topology", Json::string(submesh.topology.name())),
                            ("indices", whole_numbers(&indices)),
                        ])
                    })
                    .collect(),
            ),
        ),
        (
            "bones",
            Json::Array(
                mesh.bones
                    .iter()
                    .map(|bone| {
                        let pose = bone.bind_pose;
                        object(vec![
                            ("name", Json::string(bone.name.clone())),
                            (
                                "bind_pose",
                                floats(&[
                                    pose.m00, pose.m01, pose.m02, pose.m03, pose.m10, pose.m11,
                                    pose.m12, pose.m13, pose.m20, pose.m21, pose.m22, pose.m23,
                                    pose.m30, pose.m31, pose.m32, pose.m33,
                                ]),
                            ),
                        ])
                    })
                    .collect(),
            ),
        ),
        (
            "blend_shapes",
            Json::Array(
                mesh.blend_shapes
                    .iter()
                    .map(|shape| {
                        object(vec![
                            ("name", Json::string(shape.name.clone())),
                            (
                                "storage",
                                Json::string(if shape.storage.0 == 1 {
                                    "Sparse"
                                } else {
                                    "Dense"
                                }),
                            ),
                            ("has_normals", Json::Bool(shape.has_normals)),
                            ("has_tangents", Json::Bool(shape.has_tangents)),
                            (
                                "frames",
                                Json::Array(
                                    shape
                                        .frames
                                        .iter()
                                        .map(|frame| {
                                            let ranges: Vec<Json> = frame
                                                .ranges
                                                .as_ref()
                                                .unwrap()
                                                .iter()
                                                .map(|range| {
                                                    whole_numbers(&[
                                                        range.data_index as i64,
                                                        range.start_vertex as i64,
                                                        range.length as i64,
                                                    ])
                                                })
                                                .collect();
                                            object(vec![
                                                ("weight", Json::float32(frame.weight).unwrap()),
                                                ("ranges", Json::Array(ranges)),
                                                (
                                                    "position_deltas",
                                                    rows(
                                                        &Some(frame.position_deltas.clone()),
                                                        |p| vec![p.x, p.y, p.z],
                                                    ),
                                                ),
                                            ])
                                        })
                                        .collect(),
                                ),
                            ),
                        ])
                    })
                    .collect(),
            ),
        ),
    ])
}

fn assert_close(actual: &Json, expected: &Json, place: &str) {
    match (actual, expected) {
        (Json::Number(a), Json::Number(b)) => {
            let (a, b): (f64, f64) = (a.parse().unwrap(), b.parse().unwrap());
            assert!(
                (a - b).abs() <= CONVERSION_TOLERANCE,
                "{place}: {a}, expected {b}"
            );
        }
        (Json::Array(a), Json::Array(b)) => {
            assert_eq!(a.len(), b.len(), "{place}: entry count");
            for (index, (item, wanted)) in a.iter().zip(b).enumerate() {
                assert_close(item, wanted, &format!("{place}[{index}]"));
            }
        }
        (Json::Object(a), Json::Object(b)) => {
            assert_eq!(a.len(), b.len(), "{place}: keys");
            for (key, wanted) in b {
                assert_close(
                    actual
                        .get(key)
                        .unwrap_or_else(|| panic!("{place}: no {key}")),
                    wanted,
                    &format!("{place}.{key}"),
                );
            }
        }
        _ => assert_eq!(actual, expected, "{place}"),
    }
}

fn options_of(options: &Json) -> UnityMeshOptions {
    UnityMeshOptions {
        bone_names: options.get("bone_names").map(strings),
        vertex_colour_profile: match options.get("vertex_colour_profile").and_then(Json::as_str) {
            Some("sRGB") => ColorProfile::SRgb,
            _ => ColorProfile::Linear,
        },
    }
}

fn convert_case(case: &Json) -> Result<Mesh, Error> {
    let unity_mesh = UnityMesh::read_file(fixture(&format!(
        "unity/{}",
        text(case.get("file").unwrap())
    )))?;
    unity_mesh_to_mesh(&unity_mesh, &options_of(case.get("options").unwrap()))
}

#[test]
fn a_unity_mesh_converts_to_the_library_mesh_worked_out_by_hand() {
    let cases = manifest("unity");
    for case in array(cases.get("mesh_conversions").unwrap()) {
        let mesh = convert_case(case).unwrap();
        assert_close(
            &summary(&mesh),
            case.get("mesh").unwrap(),
            &text(case.get("file").unwrap()),
        );
    }
}

#[test]
fn a_converted_mesh_survives_a_meshx_round_trip() {
    let cases = manifest("unity");
    for case in array(cases.get("mesh_conversions").unwrap()) {
        let mesh = convert_case(case).unwrap();
        let read = meshx::read(&meshx::write(&mesh, AssetEncoding::Lz4).unwrap()).unwrap();
        assert_close(&summary(&read), &summary(&mesh), "round trip");
    }
}

#[test]
fn a_unity_mesh_the_library_cannot_hold_is_refused_by_name() {
    let cases = manifest("unity");
    for case in array(cases.get("mesh_conversion_refusals").unwrap()) {
        let message = text(case.get("message").unwrap());
        match convert_case(case) {
            Err(Error::InvalidData(found)) => {
                assert!(found.contains(&message), "{found} lacks {message}")
            }
            other => panic!(
                "{}: expected a refusal naming {message}, got {:?}",
                text(case.get("file").unwrap()),
                other.map(|_| ())
            ),
        }
    }
}

#[test]
fn a_path_hashes_to_the_number_unity_wrote() {
    let cases = manifest("unity");
    let Json::Object(pairs) = cases.get("unity_written_path_hashes").unwrap() else {
        panic!("not an object")
    };
    for (path, hash) in pairs {
        assert_eq!(
            u64::from(bone_paths::hash_path(path)).to_string(),
            number_text(hash),
            "{path}"
        );
    }
}

#[test]
fn bone_names_come_from_the_candidate_paths_that_hash_to_the_stored_hashes() {
    let cases = manifest("unity");
    for case in array(cases.get("bone_path_cases").unwrap()) {
        let mesh = UnityMesh::read_file(fixture(&format!(
            "unity/{}",
            text(case.get("file").unwrap())
        )))
        .unwrap();
        let candidates = strings(case.get("candidates").unwrap());
        let candidate_refs = || candidates.iter().map(String::as_str);
        if let Some(paths) = case.get("paths") {
            let expected: Vec<Option<String>> = array(paths)
                .iter()
                .map(|path| path.as_str().map(str::to_owned))
                .collect();
            assert_eq!(
                bone_paths::resolve(&mesh, candidate_refs()).unwrap(),
                expected
            );
        }
        match case.get("refusal") {
            Some(refusal) => match bone_paths::bone_names(&mesh, candidate_refs()) {
                Err(Error::InvalidData(found)) => {
                    assert!(found.contains(&text(refusal)), "{found}")
                }
                other => panic!("expected a refusal, got {:?}", other),
            },
            None => assert_eq!(
                bone_paths::bone_names(&mesh, candidate_refs()).unwrap(),
                strings(case.get("names").unwrap())
            ),
        }
    }
}

#[test]
fn a_skeleton_gives_its_paths_from_every_ancestor_down() {
    let description =
        UnityHumanDescription::read_file(fixture("unity/legacy/Human.fbx.meta")).unwrap();
    let mut paths = bone_paths::skeleton_paths(&description);
    paths.sort();
    assert_eq!(paths, ["Character", "Character/Hips", "Hips"]);
}

#[test]
fn a_scene_gives_the_paths_of_its_objects_from_every_ancestor_down() {
    let cases = manifest("unity");
    let scene = array(cases.get("scenes").unwrap())
        .iter()
        .find(|case| text(case.get("asset").unwrap()).ends_with("Main.unity"))
        .unwrap();
    let package = UnityPackage::read_file(
        fixture(&format!("unity/{}", text(scene.get("package").unwrap()))),
        AssetBytes::TextSerialized,
    )
    .unwrap();
    let project = UnityProject::from_packages(&[&package]);
    let graph =
        UnitySceneGraph::resolve_path(&project, &text(scene.get("asset").unwrap())).unwrap();
    let mut expected: Vec<String> = array(scene.get("objects").unwrap())
        .iter()
        .chain(array(scene.get("attached_to_models").unwrap()))
        .flat_map(|entry| {
            let chain: Vec<String> = text(entry.get("path").unwrap())
                .split('/')
                .map(str::to_owned)
                .collect();
            bone_paths::suffix_paths(&chain)
        })
        .collect();
    expected.sort();
    let mut actual = bone_paths::scene_paths(&graph);
    actual.sort();
    assert_eq!(actual, expected);
}
