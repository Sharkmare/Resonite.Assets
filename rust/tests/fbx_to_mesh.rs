mod common;

use common::{fixture, read_fixture};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::conversion::ConversionLoss;
use resonite_assets::error::Error;
use resonite_assets::fbx::to_mesh::{self, FbxMeshConversion, LOSS_NAMES};
use resonite_assets::fbx::{FbxBlendShapeLayout, FbxDocument, FbxMeshOptions};
use resonite_assets::json::Json;
use resonite_assets::meshes::{meshx, ColorProfile, Mesh};

// The .NET engine tests compare these conversions with Resonite's own import; these hold the converter to its fixtures.
fn text(value: &Json) -> String {
    value.as_str().unwrap().to_owned()
}

fn number(value: &Json) -> usize {
    let Json::Number(digits) = value else {
        panic!("not a number")
    };
    digits.parse().unwrap()
}

fn all_losses() -> Vec<String> {
    LOSS_NAMES.iter().map(|name| (*name).to_owned()).collect()
}

fn converted_with(name: &str, options: FbxMeshOptions) -> Result<FbxMeshConversion, Error> {
    to_mesh::convert_file(fixture(&format!("fbx/{name}.fbx")), &options)
}

fn converted(name: &str) -> Mesh {
    converted_with(
        name,
        FbxMeshOptions {
            allowed_losses: all_losses(),
            ..FbxMeshOptions::default()
        },
    )
    .unwrap()
    .mesh
}

// One geometry: a quad's four corners, the given polygon indices, then the given objects and connections.
fn ascii_document(
    polygon_indices: &str,
    extra_objects: &str,
    extra_connections: &str,
) -> FbxDocument {
    let count = polygon_indices.split(',').count();
    let source = format!(
        r#"
Objects:  {{
    Geometry: 100, "Geometry::Shape", "Mesh" {{
        Vertices: *12 {{ a: 0,0,0,1,0,0,0,1,0,1,1,0 }}
        PolygonVertexIndex: *{count} {{ a: {polygon_indices} }}
    }}
    Model: 200, "Model::Shape", "Mesh" {{
    }}
    {extra_objects}
}}
Connections:  {{
    C: "OO",200,0
    C: "OO",100,200
    {extra_connections}
}}
"#
    );
    FbxDocument::read(source.as_bytes()).unwrap()
}

#[test]
fn every_case_converts_to_its_meshx_with_the_listed_losses() {
    let manifest = Json::parse(&read_fixture("fbx/conversions.json")).unwrap();
    let Some(Json::Array(cases)) = manifest.get("cases") else {
        panic!("no cases")
    };
    assert!(!cases.is_empty());
    for case in cases {
        let input = text(case.get("input").unwrap());
        let Some(Json::Array(allow)) = case.get("allow") else {
            panic!("no allow")
        };
        let Some(Json::Object(losses)) = case.get("losses") else {
            panic!("no losses")
        };
        let conversion = to_mesh::convert_file(
            fixture(&format!("fbx/{input}")),
            &FbxMeshOptions {
                allowed_losses: allow.iter().map(text).collect(),
                ..FbxMeshOptions::default()
            },
        )
        .unwrap();

        assert_eq!(
            read_fixture(&format!("fbx/{}", text(case.get("output").unwrap()))),
            meshx::write(&conversion.mesh, AssetEncoding::Plain).unwrap(),
            "{input}"
        );
        let expected: Vec<ConversionLoss> = losses
            .iter()
            .map(|(name, count)| ConversionLoss::new(name.clone(), number(count)))
            .collect();
        assert_eq!(expected, conversion.losses, "{input}");
        assert_eq!(
            number(case.get("warnings").unwrap()),
            conversion.warnings.len(),
            "{input}"
        );
    }
}

#[test]
fn a_loss_that_was_not_allowed_is_refused() {
    match converted_with("synthetic_mesh", FbxMeshOptions::default()) {
        Err(Error::LossRefused(losses)) => {
            let mut names: Vec<String> = losses.into_iter().map(|loss| loss.name).collect();
            names.sort();
            assert_eq!(
                vec![to_mesh::COLOUR_SETS_BEYOND_FIRST, to_mesh::LINE_POLYGONS],
                names
            );
        }
        other => panic!("not refused: {other:?}"),
    }
}

#[test]
fn colours_are_stored_as_srgb_unless_told_otherwise() {
    assert_eq!(
        ColorProfile::SRgb,
        converted("blender_polygons").color_profile
    );
    let linear = converted_with(
        "blender_polygons",
        FbxMeshOptions {
            vertex_colour_profile: ColorProfile::Linear,
            ..FbxMeshOptions::default()
        },
    )
    .unwrap();
    assert_eq!(ColorProfile::Linear, linear.mesh.color_profile);
    assert!(converted_with(
        "blender_polygons",
        FbxMeshOptions {
            vertex_colour_profile: ColorProfile::SRgbAlpha,
            ..FbxMeshOptions::default()
        },
    )
    .is_err());
}

#[test]
fn each_material_is_a_submesh_and_each_polygon_a_fan() {
    let mesh = converted("blender_polygons");
    // A quad and a triangle use material 0, the pentagon material 1.
    let elements: Vec<usize> = mesh
        .submeshes
        .iter()
        .map(|submesh| submesh.as_ref().unwrap().indices.len() / 3)
        .collect();
    assert_eq!(vec![3, 3], elements);
    assert_eq!(2, mesh.uv_channels.len());
}

#[test]
fn a_cluster_is_a_bone_bound_by_its_transform() {
    let mesh = converted("blender_skinned");
    let names: Vec<&str> = mesh.bones.iter().map(|bone| bone.name.as_str()).collect();
    assert_eq!(vec!["Lower", "Upper"], names);
    assert_eq!(-1.0, mesh.bones[1].bind_pose.m13);
    for binding in mesh.bone_bindings.as_ref().unwrap() {
        assert!((binding.weights.iter().sum::<f32>() - 1.0).abs() < 1e-6);
    }
}

#[test]
fn a_channel_is_one_blendshape_named_as_the_author_named_it() {
    let mesh = converted("blender_shape_keys");
    let names: Vec<&str> = mesh
        .blend_shapes
        .iter()
        .map(|shape| shape.name.as_str())
        .collect();
    assert_eq!(vec!["Raise", "Widen"], names);
    for shape in &mesh.blend_shapes {
        let weights: Vec<f32> = shape.frames.iter().map(|frame| frame.weight).collect();
        assert_eq!(vec![1.0], weights);
    }
}

#[test]
fn the_shapes_of_one_channel_are_its_frames_at_their_full_weights() {
    let document = ascii_document(
        "0,1,-3",
        r#"
        Deformer: 300, "Deformer::Shape", "BlendShape" {
        }
        Deformer: 301, "SubDeformer::Smile", "BlendShapeChannel" {
            FullWeights: *2 { a: 40,100 }
        }
        Geometry: 302, "Geometry::Half", "Shape" {
            Indexes: *1 { a: 1 }
            Vertices: *3 { a: 0,0,1 }
        }
        Geometry: 303, "Geometry::Full", "Shape" {
            Indexes: *1 { a: 1 }
            Vertices: *3 { a: 0,0,2 }
        }
        "#,
        r#"
        C: "OO",300,100
        C: "OO",301,300
        C: "OO",302,301
        C: "OO",303,301
        "#,
    );
    let mesh = to_mesh::convert(&document, &FbxMeshOptions::default())
        .unwrap()
        .mesh;
    assert_eq!(1, mesh.blend_shapes.len());
    let shape = &mesh.blend_shapes[0];
    assert_eq!("Smile", shape.name);
    let weights: Vec<f32> = shape.frames.iter().map(|frame| frame.weight).collect();
    assert_eq!(vec![0.4, 1.0], weights);
    let lifts: Vec<f32> = shape
        .frames
        .iter()
        .map(|frame| {
            frame
                .position_deltas
                .iter()
                .map(|delta| delta.z)
                .fold(0.0, f32::max)
        })
        .collect();
    assert_eq!(vec![1.0, 2.0], lifts);
}

#[test]
fn shapes_can_be_split_and_named_as_the_import_names_them() {
    let mesh = converted_with(
        "synthetic_in_between",
        FbxMeshOptions {
            blend_shape_layout: FbxBlendShapeLayout::PerShapeAsImported,
            ..FbxMeshOptions::default()
        },
    )
    .unwrap()
    .mesh;
    let names: Vec<&str> = mesh
        .blend_shapes
        .iter()
        .map(|shape| shape.name.as_str())
        .collect();
    assert_eq!(vec!["Smile.Half", "Smile.Full"], names);
    for shape in &mesh.blend_shapes {
        let weights: Vec<f32> = shape.frames.iter().map(|frame| frame.weight).collect();
        assert_eq!(vec![1.0], weights);
    }
    let lifts: Vec<f32> = mesh
        .blend_shapes
        .iter()
        .map(|shape| {
            shape.frames[0]
                .position_deltas
                .iter()
                .map(|delta| delta.y)
                .fold(0.0, f32::max)
        })
        .collect();
    assert_eq!(vec![0.25, 0.5], lifts);
}

#[test]
fn a_polygon_outside_the_vertices_or_without_an_end_is_refused() {
    for indices in ["0,1,-5", "0,1,2"] {
        let refused =
            to_mesh::convert(&ascii_document(indices, "", ""), &FbxMeshOptions::default());
        assert!(matches!(refused, Err(Error::InvalidData(_))), "{indices}");
    }
}

#[test]
fn a_geometry_without_its_polygons_is_refused() {
    let source = r#"
Objects:  {
    Geometry: 100, "Geometry::Shape", "Mesh" {
        Vertices: *3 { a: 0,0,0 }
    }
    Model: 200, "Model::Shape", "Mesh" {
    }
}
Connections:  {
    C: "OO",200,0
    C: "OO",100,200
}
"#;
    let document = FbxDocument::read(source.as_bytes()).unwrap();
    assert!(matches!(
        to_mesh::convert(&document, &FbxMeshOptions::default()),
        Err(Error::InvalidData(_))
    ));
}

#[test]
fn a_mesh_is_chosen_by_name() {
    let named = |name: &str| FbxMeshOptions {
        mesh_name: Some(name.to_owned()),
        ..FbxMeshOptions::default()
    };
    let document = ascii_document("0,1,-3", "", "");
    assert_eq!(
        3,
        to_mesh::convert(&document, &named("Shape"))
            .unwrap()
            .mesh
            .positions
            .len()
    );
    assert!(to_mesh::convert(&document, &named("Other")).is_err());
}
