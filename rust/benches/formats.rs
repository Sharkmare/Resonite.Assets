use std::hint::black_box;
use std::time::{Duration, Instant};

use resonite_assets::animations::{animx, Animation, CurveTrack, KeyframeInterpolation};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::datatrees::file::{self as data_tree_file, DataTreeCompression};
use resonite_assets::datatrees::{bson, DataTreeDictionary, DataTreeNode};
use resonite_assets::meshes::{
    meshx, BlendShape, BlendShapeFrame, Bone, BoneBinding, Mesh, Submesh, SubmeshTopology,
    UvChannel,
};
use resonite_assets::values::{Float3, Float4, Float4x4};

const MESH_SIDE: usize = 256;
const ANIMATION_TRACKS: usize = 64;
const KEYS_PER_TRACK: usize = 1024;
const TREE_SLOTS: usize = 4096;
const BONE_COUNT: usize = 4;
const FRAMES_PER_SECOND: f32 = 30.0;

const WARMUP_RUNS: usize = 3;
const MINIMUM_RUNS: usize = 10;
const TIME_BUDGET: Duration = Duration::from_secs(2);

const ASSET_ENCODINGS: [(AssetEncoding, &str); 3] = [
    (AssetEncoding::Plain, "plain"),
    (AssetEncoding::Lz4, "lz4"),
    (AssetEncoding::Lzma, "lzma"),
];
const TREE_COMPRESSIONS: [(DataTreeCompression, &str); 3] = [
    (DataTreeCompression::Lz4, "lz4"),
    (DataTreeCompression::Lzma, "lzma"),
    (DataTreeCompression::Brotli, "brotli"),
];

fn grid_mesh(side: usize) -> Mesh {
    let vertex_count = side * side;
    let step = 1.0 / (side - 1) as f32;
    let mut positions = Vec::with_capacity(vertex_count);
    let mut uvs = Vec::with_capacity(vertex_count * 2);
    let mut bindings = Vec::with_capacity(vertex_count);
    let mut lift = Vec::with_capacity(vertex_count);
    for row in 0..side {
        for column in 0..side {
            let vertex = row * side + column;
            let (u, v) = (column as f32 * step, row as f32 * step);
            positions.push(Float3::new(u, 0.0, v));
            uvs.extend([u, v]);
            bindings.push(BoneBinding {
                bone_indices: [(vertex % BONE_COUNT) as i32, 0, 0, 0],
                weights: [1.0, 0.0, 0.0, 0.0],
            });
            lift.push(Float3::new(0.0, u * v, 0.0));
        }
    }
    let mut indices = Vec::with_capacity((side - 1) * (side - 1) * 6);
    for row in 0..side - 1 {
        for column in 0..side - 1 {
            let corner = (row * side + column) as i32;
            let next_row = corner + side as i32;
            indices.extend([
                corner,
                next_row,
                corner + 1,
                corner + 1,
                next_row,
                next_row + 1,
            ]);
        }
    }
    Mesh {
        positions,
        normals: Some(vec![Float3::new(0.0, 1.0, 0.0); vertex_count]),
        tangents: Some(vec![Float4::new(1.0, 0.0, 0.0, 1.0); vertex_count]),
        bone_bindings: Some(bindings),
        uv_channels: vec![UvChannel {
            dimension: 2,
            values: uvs,
        }],
        submeshes: vec![Some(Submesh {
            topology: SubmeshTopology::Triangles,
            indices,
        })],
        bones: (0..BONE_COUNT)
            .map(|bone| Bone {
                name: format!("Bone {bone}"),
                bind_pose: Float4x4::IDENTITY,
            })
            .collect(),
        blend_shapes: vec![BlendShape {
            name: "Lift".into(),
            frames: vec![BlendShapeFrame {
                weight: 1.0,
                position_deltas: lift,
                ..BlendShapeFrame::default()
            }],
            ..BlendShape::default()
        }],
        ..Mesh::default()
    }
}

fn curve_animation(tracks: usize, keys_per_track: usize) -> Animation {
    let mut animation = Animation {
        name: "Benchmark".into(),
        ..Animation::default()
    };
    for track in 0..tracks {
        let mut curve = CurveTrack::<Float3> {
            node: format!("Node {track}"),
            property: "Position".into(),
            ..CurveTrack::default()
        };
        for key in 0..keys_per_track {
            let value = Float3::new(track as f32, key as f32, (track + key) as f32);
            let zero = Float3::default();
            curve
                .insert(
                    key as f32 / FRAMES_PER_SECOND,
                    value,
                    KeyframeInterpolation::LINEAR,
                    zero,
                    zero,
                )
                .unwrap();
        }
        animation.tracks.push(Box::new(curve));
    }
    animation
}

fn slot_tree(slots: usize) -> DataTreeDictionary {
    let list = (0..slots)
        .map(|slot| {
            let mut dictionary = DataTreeDictionary::new();
            dictionary.set("ID", DataTreeNode::String(format!("ID{slot:08X}")));
            dictionary.set("Name", DataTreeNode::String(format!("Slot {slot}")));
            dictionary.set("Persistent", DataTreeNode::Bool(slot % 2 == 0));
            dictionary.set("Order", DataTreeNode::Int64(slot as i64));
            let position = [slot as f64, 0.5, -(slot as f64) / 2.0]
                .map(DataTreeNode::Double)
                .to_vec();
            dictionary.set("Position", DataTreeNode::List(position));
            DataTreeNode::Dictionary(dictionary)
        })
        .collect();
    let mut root = DataTreeDictionary::new();
    root.set(
        "VersionNumber",
        DataTreeNode::String("2026.12.15.39".into()),
    );
    root.set("Slots", DataTreeNode::List(list));
    root
}

fn measure<T>(label: &str, bytes: usize, mut case: impl FnMut() -> T) {
    for _ in 0..WARMUP_RUNS {
        black_box(case());
    }
    let mut samples = Vec::new();
    let started = Instant::now();
    while samples.len() < MINIMUM_RUNS || started.elapsed() < TIME_BUDGET {
        let run_started = Instant::now();
        black_box(case());
        samples.push(run_started.elapsed());
    }
    samples.sort();
    let milliseconds = |duration: Duration| duration.as_secs_f64() * 1000.0;
    println!(
        "{label:<28} {:>10.3} ms median {:>10.3} ms min {:>6} runs {bytes:>10} bytes",
        milliseconds(samples[samples.len() / 2]),
        milliseconds(samples[0]),
        samples.len()
    );
}

fn main() {
    // A filter argument narrows the cases by label, skipping the --bench flag cargo bench passes.
    let filter = std::env::args()
        .skip(1)
        .find(|argument| !argument.starts_with("--"))
        .unwrap_or_default();
    let selected = |label: &str| label.contains(&filter);

    let mesh = grid_mesh(MESH_SIDE);
    for (encoding, name) in ASSET_ENCODINGS {
        let stored = meshx::write(&mesh, encoding).unwrap();
        if selected(&format!("meshx {name}")) {
            measure(&format!("meshx write {name}"), stored.len(), || {
                meshx::write(&mesh, encoding).unwrap()
            });
            measure(&format!("meshx read {name}"), stored.len(), || {
                meshx::read(&stored).unwrap()
            });
        }
    }

    let animation = curve_animation(ANIMATION_TRACKS, KEYS_PER_TRACK);
    for (encoding, name) in ASSET_ENCODINGS {
        let stored = animx::write(&animation, encoding).unwrap();
        if selected(&format!("animx {name}")) {
            measure(&format!("animx write {name}"), stored.len(), || {
                animx::write(&animation, encoding).unwrap()
            });
            measure(&format!("animx read {name}"), stored.len(), || {
                animx::read(&stored).unwrap()
            });
        }
    }

    let tree = slot_tree(TREE_SLOTS);
    let tree_bson = bson::write(&tree).unwrap();
    if selected("bson") {
        measure("bson write", tree_bson.len(), || {
            bson::write(&tree).unwrap()
        });
        measure("bson read", tree_bson.len(), || {
            bson::read(&tree_bson).unwrap()
        });
    }
    for (compression, name) in TREE_COMPRESSIONS {
        let stored = data_tree_file::write(&tree, compression).unwrap();
        if selected(&format!("datatree {name}")) {
            measure(&format!("datatree write {name}"), stored.len(), || {
                data_tree_file::write(&tree, compression).unwrap()
            });
            measure(&format!("datatree read {name}"), stored.len(), || {
                data_tree_file::read(&stored, None).unwrap()
            });
        }
    }
}
