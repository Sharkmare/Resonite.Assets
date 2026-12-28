mod common;

use common::{fixture, read_fixture};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::conversion::ConversionLoss;
use resonite_assets::error::Error;
use resonite_assets::gltf::{
    from_mesh, to_mesh, BoneInfluenceTrim, GltfFile, GltfMeshConversion, GltfMeshOptions,
    MeshGltfOptions,
};
use resonite_assets::import_checks::{self, ImportCheckOptions, ImportCheckReport};
use resonite_assets::json::Json;
use resonite_assets::meshes::{meshx, BoneBinding, ColorProfile, Mesh, SubmeshTopology};
use resonite_assets::values::{Float3, Float4, Float4x4};

#[test]
fn threads_converting_from_one_file_get_each_meshs_placement() {
    // Non-bare nodes, first bone and whether skins differ, per mesh of the fixture.
    let placements = [
        (8, None, false),
        (7, Some("first"), true),
        (8, None, false),
        (7, Some("second"), true),
        (9, None, false),
    ];
    for _ in 0..50 {
        let file = GltfFile::read_file(fixture("gltf_placements/placements.gltf")).unwrap();
        std::thread::scope(|scope| {
            for thread in 0..7 {
                let file = &file;
                scope.spawn(move || {
                    let mesh = thread % placements.len();
                    let (nodes, bone, differ) = placements[mesh];
                    let options = GltfMeshOptions {
                        mesh_index: Some(mesh),
                        allowed_losses: to_mesh::LOSS_NAMES.map(str::to_owned).to_vec(),
                        ..Default::default()
                    };
                    let result = to_mesh::convert(file, &options).unwrap();
                    assert_eq!(
                        bone,
                        result.mesh.bones.first().map(|bone| bone.name.as_str())
                    );
                    assert_eq!(if differ { 2 } else { 1 }, result.warnings.len());
                    let listed = format!("4 other meshes, {nodes} nodes with their transforms are");
                    assert!(
                        result.warnings[0].contains(&listed),
                        "{}",
                        result.warnings[0]
                    );
                });
            }
        });
    }
}

#[test]
fn a_negative_skin_refuses_only_the_mesh_its_node_places() {
    let json = br#"{"asset":{"version":"2.0"},"meshes":[{"primitives":[]},{"primitives":[]}],
        "nodes":[{"mesh":1,"skin":-1}]}"#;
    let file = GltfFile::read(json, None).unwrap();
    let convert = |mesh| {
        let options = GltfMeshOptions {
            mesh_index: Some(mesh),
            ..Default::default()
        };
        to_mesh::convert(&file, &options)
    };

    assert!(convert(0).is_ok());
    assert!(convert(1).is_err());
}

// Header, JSON chunk header and JSON, then BIN's own 8-byte header.
#[test]
fn a_buffer_is_the_glb_binary_chunk() {
    let glb = read_fixture("gltf/colours_normalized.glb");
    let word = |at: usize| u32::from_le_bytes(glb[at..at + 4].try_into().unwrap()) as usize;
    let json_length = word(12);
    let binary_length = word(20 + json_length);
    let file = GltfFile::read(&glb, None).unwrap();
    assert_eq!(
        file.buffer(0).unwrap(),
        &glb[28 + json_length..28 + json_length + binary_length]
    );
    assert!(file.buffer(1).is_err());
}

struct Case {
    input: String,
    output: String,
    mesh: Option<String>,
    allow: Vec<String>,
    losses: Vec<ConversionLoss>,
    warnings: usize,
}

fn text(value: &Json) -> String {
    value.as_str().unwrap().to_owned()
}

fn number(value: &Json) -> usize {
    let Json::Number(digits) = value else {
        panic!("not a number")
    };
    digits.parse().unwrap()
}

fn manifest() -> Json {
    Json::parse(&read_fixture("gltf/cases.json")).unwrap()
}

fn cases() -> Vec<Case> {
    let Some(Json::Array(cases)) = manifest().get("cases").cloned() else {
        panic!("no cases")
    };
    cases
        .iter()
        .map(|case| {
            let Some(Json::Array(allow)) = case.get("allow") else {
                panic!("no allow")
            };
            let Some(Json::Object(losses)) = case.get("losses") else {
                panic!("no losses")
            };
            Case {
                input: text(case.get("input").unwrap()),
                output: text(case.get("output").unwrap()),
                mesh: case.get("mesh").and_then(Json::as_str).map(str::to_owned),
                allow: allow.iter().map(text).collect(),
                losses: losses
                    .iter()
                    .map(|(name, count)| ConversionLoss::new(name.clone(), number(count)))
                    .collect(),
                warnings: number(case.get("warnings").unwrap()),
            }
        })
        .collect()
}

fn case(name: &str) -> Case {
    cases()
        .into_iter()
        .find(|case| case.input == format!("{name}.glb"))
        .unwrap()
}

fn options(case: &Case, allow: Option<&[&str]>, trim: BoneInfluenceTrim) -> GltfMeshOptions {
    GltfMeshOptions {
        mesh_name: case.mesh.clone(),
        allowed_losses: allow.map_or_else(
            || case.allow.clone(),
            |names| names.iter().map(|name| (*name).to_owned()).collect(),
        ),
        influence_trim: trim,
        ..GltfMeshOptions::default()
    }
}

fn converted_with(
    name: &str,
    allow: Option<&[&str]>,
    trim: BoneInfluenceTrim,
) -> Result<GltfMeshConversion, Error> {
    let file = GltfFile::read(&read_fixture(&format!("gltf/{name}.glb")), None).unwrap();
    to_mesh::convert(&file, &options(&case(name), allow, trim))
}

fn converted(name: &str) -> Mesh {
    converted_with(name, None, BoneInfluenceTrim::Renormalize)
        .unwrap()
        .mesh
}

fn with_mirrored_spine() -> Mesh {
    let mut mesh = converted("skinned");
    let pose = &mut mesh.bones[1].bind_pose;
    pose.m00 = -pose.m00;
    pose.m10 = -pose.m10;
    pose.m20 = -pose.m20;
    pose.m30 = -pose.m30;
    mesh
}

fn written_and_read(mesh: &Mesh, bake_joint_mirrors: bool) -> (ImportCheckReport, Mesh) {
    let options = MeshGltfOptions {
        bake_joint_mirrors,
        ..MeshGltfOptions::default()
    };
    let glb = from_mesh::convert(mesh, &options).unwrap().glb;
    let file = GltfFile::read(&glb, None).unwrap();
    let report = import_checks::check(&file, &ImportCheckOptions::default()).unwrap();
    let read_back = to_mesh::convert(&file, &GltfMeshOptions::default())
        .unwrap()
        .mesh;
    (report, read_back)
}

#[test]
fn a_mirrored_joint_is_written_with_a_frame_that_does_not_mirror() {
    let mesh = with_mirrored_spine();
    let (report, read_back) = written_and_read(&mesh, true);
    let pose = mesh.bones[1].bind_pose;

    assert!(!report
        .findings
        .iter()
        .any(|finding| finding.id == import_checks::NEGATIVE_SCALE_NODE));
    assert_eq!(mesh.bones[0], read_back.bones[0]);
    assert_eq!(mesh.bones[2], read_back.bones[2]);
    assert_eq!(
        Float4x4 {
            m00: -pose.m00,
            m01: -pose.m01,
            m02: -pose.m02,
            m03: -pose.m03,
            ..pose
        },
        read_back.bones[1].bind_pose
    );
}

#[test]
fn without_the_bake_a_mirrored_joint_is_written_as_it_is() {
    let mesh = with_mirrored_spine();
    let (report, read_back) = written_and_read(&mesh, false);

    let finding = report
        .findings
        .iter()
        .find(|finding| finding.id == import_checks::NEGATIVE_SCALE_NODE)
        .unwrap();
    assert_eq!(vec!["Spine".to_owned()], finding.names);
    assert_eq!(mesh.bones, read_back.bones);
}

fn refused(name: &str) -> Vec<ConversionLoss> {
    match converted_with(name, Some(&[]), BoneInfluenceTrim::Renormalize) {
        Err(Error::LossRefused(losses)) => losses,
        other => panic!("{name} was not refused: {other:?}"),
    }
}

fn plain(mesh: &Mesh) -> Vec<u8> {
    meshx::write(mesh, AssetEncoding::Plain).unwrap()
}

#[test]
fn every_case_converts_to_its_meshx_with_the_listed_losses() {
    for case in cases() {
        let conversion = to_mesh::convert_file(
            fixture(&format!("gltf/{}", case.input)),
            &options(&case, None, BoneInfluenceTrim::Renormalize),
        )
        .unwrap();

        assert_eq!(
            read_fixture(&format!("gltf/{}", case.output)),
            plain(&conversion.mesh),
            "{}",
            case.input
        );
        assert_eq!(case.losses, conversion.losses, "{}", case.input);
        assert_eq!(case.warnings, conversion.warnings.len(), "{}", case.input);
    }
}

// One mesh whose primitives each name their own accessors over the same three of four vertices.
fn own_accessors_per_primitive(primitives: usize) -> Vec<u8> {
    let mut binary = Vec::new();
    for value in [0f32, 0., 0., 1., 0., 0., 0., 1., 0., 1., 1., 0.] {
        binary.extend(value.to_le_bytes());
    }
    for index in [0u16, 1, 2, 0] {
        binary.extend(index.to_le_bytes());
    }
    let accessors = [
        r#"{"bufferView":0,"componentType":5126,"count":4,"type":"VEC3"}"#,
        r#"{"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}"#,
    ]
    .join(",");
    let primitive = |index: usize| {
        format!(
            r#"{{"attributes":{{"POSITION":{}}},"indices":{}}}"#,
            2 * index,
            2 * index + 1
        )
    };
    let mut text = format!(
        r#"{{"asset":{{"version":"2.0"}},"buffers":[{{"byteLength":{}}}],
        "bufferViews":[{{"buffer":0,"byteLength":48}},{{"buffer":0,"byteOffset":48,"byteLength":6}}],
        "accessors":[{}],"meshes":[{{"primitives":[{}]}}]}}"#,
        binary.len(),
        vec![accessors; primitives].join(","),
        (0..primitives)
            .map(primitive)
            .collect::<Vec<_>>()
            .join(",")
    )
    .into_bytes();
    text.resize(text.len().next_multiple_of(4), b' ');
    let mut glb = b"glTF".to_vec();
    glb.extend(2u32.to_le_bytes());
    glb.extend(((28 + text.len() + binary.len()) as u32).to_le_bytes());
    for (kind, chunk) in [(b"JSON", &text), (b"BIN\0", &binary)] {
        glb.extend((chunk.len() as u32).to_le_bytes());
        glb.extend(kind);
        glb.extend(chunk);
    }
    glb
}

#[test]
fn leaving_out_unused_vertices_is_linear_in_the_number_of_primitives() {
    let fastest = |primitives: usize| {
        let glb = own_accessors_per_primitive(primitives);
        let options = GltfMeshOptions {
            leave_out_unused_vertices: true,
            ..GltfMeshOptions::default()
        };
        (0..3)
            .map(|_| {
                let file = GltfFile::read(&glb, None).unwrap();
                let started = std::time::Instant::now();
                let conversion = to_mesh::convert(&file, &options).unwrap();
                let taken = started.elapsed().as_secs_f64();
                assert_eq!(primitives, conversion.unused_vertices_left_out);
                taken
            })
            .fold(f64::MAX, f64::min)
    };

    let small = fastest(1_000);
    let large = fastest(10_000);

    assert!(
        large < small * 30.0 + 0.2,
        "1,000 primitives took {small:.3} s and 10,000 took {large:.3} s"
    );
}

#[test]
fn leaving_out_unused_vertices_matches_the_shared_output_and_counts_them() {
    let Some(Json::Array(unused)) = manifest().get("unused_vertices").cloned() else {
        panic!("no unused vertex cases")
    };
    assert!(!unused.is_empty());
    for case in unused {
        let input = text(case.get("input").unwrap());
        let Some(Json::Array(allow)) = case.get("allow") else {
            panic!("no allow")
        };
        let options = GltfMeshOptions {
            allowed_losses: allow.iter().map(text).collect(),
            leave_out_unused_vertices: true,
            ..GltfMeshOptions::default()
        };
        let conversion =
            to_mesh::convert_file(fixture(&format!("gltf/{input}")), &options).unwrap();

        assert_eq!(
            read_fixture(&format!("gltf/{}", text(case.get("output").unwrap()))),
            plain(&conversion.mesh),
            "{input}"
        );
        assert_eq!(
            number(case.get("left_out").unwrap()),
            conversion.unused_vertices_left_out,
            "{input}"
        );
        let Some(Json::Object(losses)) = case.get("losses") else {
            panic!("no losses")
        };
        let losses: Vec<ConversionLoss> = losses
            .iter()
            .map(|(name, count)| ConversionLoss::new(name.clone(), number(count)))
            .collect();
        assert_eq!(losses, conversion.losses, "{input}");
    }
}

#[test]
fn a_mesh_that_uses_every_vertex_is_the_same_with_the_option() {
    for case in cases() {
        let options = GltfMeshOptions {
            leave_out_unused_vertices: true,
            ..options(&case, None, BoneInfluenceTrim::Renormalize)
        };
        let conversion =
            to_mesh::convert_file(fixture(&format!("gltf/{}", case.input)), &options).unwrap();

        assert_eq!(
            read_fixture(&format!("gltf/{}", case.output)),
            plain(&conversion.mesh),
            "{}",
            case.input
        );
        assert_eq!(0, conversion.unused_vertices_left_out, "{}", case.input);
    }
}

#[test]
fn gltf_with_separate_or_embedded_buffers_converts_like_the_glb() {
    let Some(Json::Array(containers)) = manifest().get("containers").cloned() else {
        panic!("no containers")
    };
    assert!(!containers.is_empty());
    for container in containers {
        let input = text(container.get("input").unwrap());
        let from_gltf = to_mesh::convert_file(
            fixture(&format!("gltf/{input}")),
            &GltfMeshOptions::default(),
        )
        .unwrap();
        let from_glb = to_mesh::convert_file(
            fixture(&format!("gltf/{}", text(container.get("same_as").unwrap()))),
            &GltfMeshOptions::default(),
        )
        .unwrap();
        assert_eq!(plain(&from_glb.mesh), plain(&from_gltf.mesh), "{input}");
    }
}

#[test]
fn vertices_are_mirrored_on_x_and_triangles_reversed() {
    let mesh = converted("quad_attributes");

    assert_eq!(
        vec![
            Float3::new(-0.0, 0.0, 0.0),
            Float3::new(-1.0, 0.0, 0.0),
            Float3::new(-1.0, 1.0, 0.25),
            Float3::new(-0.0, 1.0, -0.5)
        ],
        mesh.positions
    );
    assert!(mesh.positions[0].x.is_sign_negative());
    assert_eq!(
        vec![2, 1, 0, 3, 2, 0],
        mesh.submeshes[0].as_ref().unwrap().indices
    );
    assert_eq!(
        Float4::new(-0.0, 0.8, -0.6, -1.0),
        mesh.tangents.unwrap()[1]
    );
}

#[test]
fn v_is_flipped_and_normalized_texcoords_are_scaled() {
    let mesh = converted("normalized_texcoords");

    assert_eq!(
        [0.0, 0.0, 32768.0 / 65535.0, 1.0],
        mesh.uv_channels[0].values[..4]
    );
    assert_eq!(1.0 - 2.0f32 / 65535.0, mesh.uv_channels[0].values[7]);
    assert_eq!(
        [0.0, 0.0, 128.0 / 255.0, 1.0],
        mesh.uv_channels[1].values[..4]
    );
}

#[test]
fn uv_flip_rounding_is_refused_unless_allowed() {
    assert_eq!(
        vec![ConversionLoss::new(to_mesh::UV_FLIP_ROUNDING, 2)],
        refused("normalized_texcoords")
    );
}

#[test]
fn colours_keep_their_values_under_the_linear_profile() {
    let mesh = converted("quad_attributes");

    assert_eq!(ColorProfile::Linear, mesh.color_profile);
    let colour = mesh.colors.unwrap()[2];
    assert_eq!(
        [0.0, 0.04, 0.0031, 0.25],
        [colour.r, colour.g, colour.b, colour.a]
    );
}

fn converted_as(name: &str, profile: ColorProfile) -> Result<GltfMeshConversion, Error> {
    let file = GltfFile::read(&read_fixture(&format!("gltf/{name}.glb")), None).unwrap();
    let options = GltfMeshOptions {
        vertex_colour_profile: profile,
        ..options(&case(name), None, BoneInfluenceTrim::Renormalize)
    };
    to_mesh::convert(&file, &options)
}

#[test]
fn the_srgb_option_keeps_the_values_under_the_profile_the_import_reads() {
    let mesh = converted_as("quad_attributes", ColorProfile::SRgb)
        .unwrap()
        .mesh;

    assert_eq!(ColorProfile::SRgb, mesh.color_profile);
    let colour = mesh.colors.unwrap()[2];
    assert_eq!(
        [0.0, 0.04, 0.0031, 0.25],
        [colour.r, colour.g, colour.b, colour.a]
    );
}

#[test]
fn srgb_alpha_is_refused_for_gltf_colours() {
    assert!(converted_as("quad_attributes", ColorProfile::SRgbAlpha).is_err());
    let options = MeshGltfOptions {
        vertex_colour_profile: ColorProfile::SRgbAlpha,
        ..MeshGltfOptions::default()
    };
    assert!(from_mesh::convert(&converted("quad_attributes"), &options).is_err());
}

// Linear colours written for an sRGB file are encoded, with the rounding reported.
#[test]
fn linear_colours_written_for_an_srgb_file_are_encoded() {
    let mesh = converted("quad_attributes");
    let written = from_mesh::convert(
        &mesh,
        &MeshGltfOptions {
            vertex_colour_profile: ColorProfile::SRgb,
            allowed_losses: vec![from_mesh::COLOUR_PROFILE_ROUNDING.into()],
            ..MeshGltfOptions::default()
        },
    )
    .unwrap();
    let back_options = GltfMeshOptions {
        vertex_colour_profile: ColorProfile::SRgb,
        ..GltfMeshOptions::default()
    };
    let read_back = to_mesh::convert(&GltfFile::read(&written.glb, None).unwrap(), &back_options)
        .unwrap()
        .mesh;

    assert_eq!(
        vec![ConversionLoss {
            name: from_mesh::COLOUR_PROFILE_ROUNDING.into(),
            count: mesh.vertex_count(),
        }],
        written.losses
    );
    assert_eq!(ColorProfile::SRgb, read_back.color_profile);
    let colour = read_back.colors.unwrap()[2];
    assert_eq!(from_mesh::linear_to_srgb(0.04), colour.g);
    assert_eq!(0.25, colour.a);
}

#[test]
fn skin_names_bones_mirrors_bind_poses_and_sorts_influences() {
    let mesh = converted("skinned");
    let bindings = mesh.bone_bindings.as_ref().unwrap();

    assert_eq!(
        vec!["Hips", "Spine", "nodes[2]"],
        mesh.bones
            .iter()
            .map(|bone| bone.name.as_str())
            .collect::<Vec<_>>()
    );
    assert_eq!(-1.0, mesh.bones[1].bind_pose.m13);
    assert_eq!(0.25, mesh.bones[2].bind_pose.m03);
    assert!(mesh.bones[2].bind_pose.m02 < 0.0);
    assert_eq!(-mesh.bones[2].bind_pose.m20, mesh.bones[2].bind_pose.m02);
    assert_eq!(
        BoneBinding {
            bone_indices: [0, -1, -1, -1],
            weights: [1.0, 0.0, 0.0, 0.0]
        },
        bindings[0]
    );
    assert_eq!(
        BoneBinding {
            bone_indices: [2, 1, 0, -1],
            weights: [0.5, 0.3, 0.2, 0.0]
        },
        bindings[2]
    );
    assert_eq!(
        BoneBinding {
            bone_indices: [2, 1, -1, -1],
            weights: [0.6, 0.4, 0.0, 0.0]
        },
        bindings[3]
    );
}

#[test]
fn trimmed_influences_are_refused_renormalized_or_kept() {
    let kept = converted_with("six_influences", None, BoneInfluenceTrim::KeepWeights)
        .unwrap()
        .mesh;
    let renormalized = converted("six_influences");
    let expected = BoneBinding {
        bone_indices: [0, 1, 2, 3],
        weights: [0.3, 0.25, 0.2, 0.1],
    };

    assert_eq!(
        vec![ConversionLoss::new(to_mesh::BONE_INFLUENCES_OVER_4, 1)],
        refused("six_influences")
    );
    assert_eq!(expected, kept.bone_bindings.unwrap()[0]);
    assert_eq!(
        expected.normalized(),
        renormalized.bone_bindings.as_ref().unwrap()[0]
    );
    assert_eq!(
        BoneBinding {
            bone_indices: [4, 6, -1, -1],
            weights: [0.7, 0.3, 0.0, 0.0]
        },
        renormalized.bone_bindings.unwrap()[2]
    );
}

#[test]
fn a_skin_without_inverse_bind_matrices_binds_with_identity() {
    let mesh = converted("skin_without_inverse_bind_matrices");

    assert_eq!(7, mesh.bones.len());
    assert!(mesh
        .bones
        .iter()
        .all(|bone| bone.bind_pose == Float4x4::IDENTITY));
}

#[test]
fn morph_targets_become_named_blendshapes_with_mirrored_deltas() {
    let mesh = converted("morph_targets");
    let (smile, blink) = (&mesh.blend_shapes[0], &mesh.blend_shapes[1]);

    assert_eq!(
        ("Smile", "Blink"),
        (smile.name.as_str(), blink.name.as_str())
    );
    assert!(smile.has_normals && !smile.has_tangents);
    assert_eq!(
        Float3::new(-0.2, 0.0, 0.05),
        smile.frames[0].position_deltas[1]
    );
    assert_eq!(1.0, blink.frames[0].weight);
    assert_eq!(
        vec![
            Float3::new(-0.0, 0.0, 0.0),
            Float3::new(-0.0, -0.25, 0.0),
            Float3::new(-0.0, 0.0, 0.0),
            Float3::new(-0.5, 0.0, -0.75)
        ],
        blink.frames[0].position_deltas
    );
    assert_eq!(
        Float3::new(0.1, 0.0, 0.0),
        blink.frames[0].tangent_deltas.as_ref().unwrap()[3]
    );
}

#[test]
fn primitives_become_submeshes_and_shared_attributes_share_vertices() {
    let mesh = converted("primitives");
    let indices: Vec<Vec<i32>> = mesh
        .submeshes
        .iter()
        .map(|submesh| submesh.as_ref().unwrap().indices.clone())
        .collect();

    assert_eq!(20, mesh.vertex_count());
    assert_eq!(
        vec![
            vec![2, 1, 0],
            vec![6, 5, 4, 6, 7, 5, 8, 7, 6],
            vec![3, 2, 0],
            vec![9, 11, 10, 9, 12, 11, 9, 13, 12],
            vec![16, 14, 15, 14],
            vec![19, 18, 17]
        ],
        indices
    );
    assert_eq!(
        SubmeshTopology::Points,
        mesh.submeshes[4].as_ref().unwrap().topology
    );
}

#[test]
fn every_unsupported_part_is_counted() {
    let expected: Vec<ConversionLoss> = [
        to_mesh::COLOUR_SETS_BEYOND_FIRST,
        to_mesh::CUSTOM_ATTRIBUTES,
        to_mesh::LINE_PRIMITIVES,
        to_mesh::MORPH_TARGET_ATTRIBUTES,
        to_mesh::UNSKINNED_JOINTS,
    ]
    .iter()
    .map(|name| ConversionLoss::new(*name, 1))
    .collect();

    assert_eq!(expected, refused("lossy"));
}

#[test]
fn scene_parts_are_warned_about_and_a_mesh_is_chosen() {
    let conversion = converted_with("scene_parts", None, BoneInfluenceTrim::Renormalize).unwrap();
    let file = GltfFile::read(&read_fixture("gltf/scene_parts.glb"), None).unwrap();

    assert_eq!(4, conversion.mesh.vertex_count());
    assert_eq!(1, conversion.warnings.len());
    assert!(
        conversion.warnings[0].contains("2 materials")
            && conversion.warnings[0].contains("ResonitePackage")
    );
    assert!(matches!(
        to_mesh::convert(&file, &GltfMeshOptions::default()),
        Err(Error::InvalidArgument(_))
    ));
    let first = GltfMeshOptions {
        mesh_index: Some(0),
        ..GltfMeshOptions::default()
    };
    assert_eq!(
        3,
        to_mesh::convert(&file, &first).unwrap().mesh.vertex_count()
    );
}

#[test]
fn an_unknown_loss_name_is_refused() {
    assert!(matches!(
        converted_with("skinned", Some(&["no-such-loss"]), BoneInfluenceTrim::Renormalize),
        Err(Error::InvalidArgument(message)) if message.contains("no-such-loss")
    ));
}

// MeshX to glb and back gives the same MeshX bytes, except for UV rounding the writer reports.
#[test]
fn converted_meshes_survive_glb_and_back() {
    for case in cases() {
        let original = to_mesh::convert_file(
            fixture(&format!("gltf/{}", case.input)),
            &options(&case, None, BoneInfluenceTrim::Renormalize),
        )
        .unwrap()
        .mesh;
        let written = from_mesh::convert(
            &original,
            &MeshGltfOptions {
                allowed_losses: vec![from_mesh::UV_FLIP_ROUNDING.into()],
                ..MeshGltfOptions::default()
            },
        )
        .unwrap();
        let back_options = GltfMeshOptions {
            allowed_losses: vec![to_mesh::UV_FLIP_ROUNDING.into()],
            ..GltfMeshOptions::default()
        };
        let read_back =
            to_mesh::convert(&GltfFile::read(&written.glb, None).unwrap(), &back_options)
                .unwrap()
                .mesh;

        if written.losses.is_empty() {
            assert_eq!(plain(&original), plain(&read_back), "{}", case.input);
            continue;
        }
        assert_eq!(
            vec![from_mesh::UV_FLIP_ROUNDING],
            written
                .losses
                .iter()
                .map(|loss| loss.name.as_str())
                .collect::<Vec<_>>()
        );
        assert_eq!(original.positions, read_back.positions, "{}", case.input);
        for (before, after) in original.uv_channels.iter().zip(&read_back.uv_channels) {
            assert!(
                before
                    .values
                    .iter()
                    .zip(&after.values)
                    .all(|(a, b)| (a - b).abs() <= 1.0 / (1 << 24) as f32),
                "{}",
                case.input
            );
        }
    }
}

#[test]
fn a_plain_meshx_survives_glb_and_back_exactly() {
    let golden = read_fixture("meshx/triangle.plain.meshx");
    let glb = from_mesh::convert(&meshx::read(&golden).unwrap(), &MeshGltfOptions::default())
        .unwrap()
        .glb;

    assert_eq!(
        golden,
        plain(
            &to_mesh::convert(
                &GltfFile::read(&glb, None).unwrap(),
                &GltfMeshOptions::default()
            )
            .unwrap()
            .mesh
        )
    );
}

// MeshX drops a trailing empty UV channel on write, so this one sits between used ones.
#[test]
fn meshx_parts_glb_cannot_hold_are_counted() {
    let refused_losses = |name: &str| match from_mesh::convert(
        &meshx::read(&read_fixture(&format!("meshx/{name}.plain.meshx"))).unwrap(),
        &MeshGltfOptions::default(),
    ) {
        Err(Error::LossRefused(losses)) => losses,
        other => panic!("{name} was not refused: {other:?}"),
    };

    assert_eq!(
        vec![
            ConversionLoss::new(from_mesh::COLOUR_PROFILE_ROUNDING, 5),
            ConversionLoss::new(from_mesh::EMPTY_SUBMESH_SLOTS, 1),
            ConversionLoss::new(from_mesh::EMPTY_UV_CHANNELS, 1),
            ConversionLoss::new(from_mesh::UV_CHANNELS_3D_4D, 2),
        ],
        refused_losses("full_static")
    );
    assert!(refused_losses("skinned_blendshapes")
        .contains(&ConversionLoss::new(from_mesh::BLENDSHAPE_FRAMES, 2)));
}

fn manifest_entries(key: &str) -> Vec<Json> {
    let Some(Json::Array(entries)) = manifest().get(key).cloned() else {
        panic!("no {key}")
    };
    entries
}

#[test]
fn a_malformed_file_is_refused_as_invalid_data() {
    let all_losses = GltfMeshOptions {
        allowed_losses: to_mesh::LOSS_NAMES
            .iter()
            .map(|name| (*name).to_owned())
            .collect(),
        ..GltfMeshOptions::default()
    };
    for entry in manifest_entries("malformed") {
        let input = text(entry.get("input").unwrap());
        for leave_out_unused_vertices in [false, true] {
            let options = GltfMeshOptions {
                leave_out_unused_vertices,
                ..all_losses.clone()
            };
            let outcome = GltfFile::read(&read_fixture(&format!("gltf/{input}")), None)
                .and_then(|file| to_mesh::convert(&file, &options));
            assert!(
                matches!(outcome, Err(Error::InvalidData(_))),
                "{input}, leaving out {leave_out_unused_vertices}: {outcome:?}"
            );
        }
    }
}

#[test]
fn attribute_numbers_are_plain_ascii_digits() {
    for entry in manifest_entries("attribute_names") {
        let input = text(entry.get("input").unwrap());
        let Some(Json::Array(allow)) = entry.get("allow") else {
            panic!("no allow")
        };
        let Some(Json::Object(losses)) = entry.get("losses") else {
            panic!("no losses")
        };
        let options = GltfMeshOptions {
            allowed_losses: allow.iter().map(text).collect(),
            ..GltfMeshOptions::default()
        };
        let file = GltfFile::read(&read_fixture(&format!("gltf/{input}")), None).unwrap();
        let conversion = to_mesh::convert(&file, &options).unwrap();
        let expected: Vec<ConversionLoss> = losses
            .iter()
            .map(|(name, count)| ConversionLoss::new(name.clone(), number(count)))
            .collect();
        assert_eq!(conversion.losses, expected, "{input}");
    }
}

#[test]
fn each_converted_mesh_is_written_as_the_dotnet_glb() {
    let every_loss = MeshGltfOptions {
        allowed_losses: from_mesh::LOSS_NAMES
            .iter()
            .map(|name| (*name).to_owned())
            .collect(),
        ..MeshGltfOptions::default()
    };
    for case in cases() {
        let mesh = meshx::read(&read_fixture(&format!("gltf/{}", case.output))).unwrap();
        let written = from_mesh::convert(&mesh, &every_loss).unwrap();
        let stem = case.input.trim_end_matches(".glb");
        assert!(
            written.glb == read_fixture(&format!("gltf/{stem}.written.glb")),
            "{stem}"
        );
    }
}

#[test]
fn a_non_finite_number_in_the_glb_json_is_refused() {
    let mut triangle = meshx::read(&read_fixture("meshx/triangle.plain.meshx")).unwrap();
    triangle.positions[0] = Float3::new(f32::NAN, 0.0, 0.0);
    assert!(matches!(
        from_mesh::convert(&triangle, &MeshGltfOptions::default()),
        Err(Error::InvalidData(_))
    ));
}
