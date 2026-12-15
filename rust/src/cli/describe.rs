use std::io::{Read, Seek, Write};

use resonite_assets::animations::Animation;
use resonite_assets::datatrees::{DataTreeDictionary, DataTreeNode};
use resonite_assets::json::Json;
use resonite_assets::meshes::{meshx, BlendShapeStorage, Mesh};
use resonite_assets::packages::{ResonitePackage, MAIN_RECORD_ID};

use crate::cli::asset_files::{
    format_of, kind_of, read_animation, read_data_tree, AssetKind, CliError,
};

pub fn file(path: &str, output: &mut dyn Write) -> Result<(), CliError> {
    let text = match kind_of(format_of(path)?) {
        AssetKind::Mesh => mesh(&meshx::read_file(path)?),
        AssetKind::Animation => animation(&read_animation(path)?),
        AssetKind::DataTree => data_tree(&read_data_tree(path)?),
        AssetKind::Package => package(&mut ResonitePackage::open(path)?)?,
    };
    output.write_all(text.as_bytes())?;
    Ok(())
}

fn mesh(mesh: &Mesh) -> String {
    let mut attributes = vec!["positions"];
    for (present, name) in [
        (mesh.normals.is_some(), "normals"),
        (mesh.tangents.is_some(), "tangents"),
        (mesh.colors.is_some(), "colors"),
        (mesh.bone_bindings.is_some(), "bone bindings"),
    ] {
        if present {
            attributes.push(name);
        }
    }
    let uv_channels = if mesh.uv_channels.is_empty() {
        "none".to_owned()
    } else {
        mesh.uv_channels
            .iter()
            .map(|channel| channel.dimension.to_string())
            .collect::<Vec<_>>()
            .join(", ")
    };
    let mut lines = vec![
        format!(
            "mesh: {} vertices, colour profile {}",
            mesh.vertex_count(),
            mesh.color_profile.name()
        ),
        format!("  attributes: {}", attributes.join(", ")),
        format!("  uv channels: {uv_channels}"),
    ];
    for (index, submesh) in mesh.submeshes.iter().enumerate() {
        lines.push(match submesh {
            None => format!("  submesh {index}: empty"),
            Some(submesh) => {
                format!(
                    "  submesh {index}: {} {}",
                    submesh.element_count(),
                    submesh.topology.name().to_lowercase()
                )
            }
        });
    }
    lines.push(format!("  bones: {}", mesh.bones.len()));
    for shape in &mesh.blend_shapes {
        let storage = match shape.storage {
            BlendShapeStorage::DENSE => "dense".to_owned(),
            BlendShapeStorage::SPARSE => "sparse".to_owned(),
            BlendShapeStorage(other) => other.to_string(),
        };
        lines.push(format!(
            "  blendshape {}: {storage}, {} frames",
            shape.name,
            shape.frames.len()
        ));
    }
    lines.iter().map(|line| format!("{line}\n")).collect()
}

fn animation(animation: &Animation) -> String {
    let duration = if animation.global_duration == f32::MAX {
        "unset".to_owned()
    } else {
        format!("{}s", animation.global_duration)
    };
    let mut text = format!(
        "animation '{}': {} tracks, global duration {duration}\n",
        animation.name,
        animation.tracks.len()
    );
    for track in &animation.tracks {
        text += &format!(
            "  {} {} {}.{}: {} frames, {}s\n",
            track.kind().name().to_lowercase(),
            track.element_type().engine_name(),
            track.node(),
            track.property(),
            track.frame_count(),
            track.duration()
        );
    }
    text
}

#[derive(Default)]
struct NodeCounts {
    dictionaries: usize,
    lists: usize,
    values: usize,
    depth: usize,
}

impl NodeCounts {
    fn add(&mut self, node: &DataTreeNode, depth: usize) {
        self.depth = self.depth.max(depth);
        match node {
            DataTreeNode::Dictionary(dictionary) => self.add_dictionary(dictionary, depth),
            DataTreeNode::List(list) => {
                self.lists += 1;
                list.iter().for_each(|child| self.add(child, depth + 1));
            }
            _ => self.values += 1,
        }
    }

    fn add_dictionary(&mut self, dictionary: &DataTreeDictionary, depth: usize) {
        self.depth = self.depth.max(depth);
        self.dictionaries += 1;
        dictionary
            .children
            .values()
            .for_each(|child| self.add(child, depth + 1));
    }
}

fn data_tree(tree: &DataTreeDictionary) -> String {
    let mut counts = NodeCounts::default();
    counts.add_dictionary(tree, 1);
    let top_level: Vec<&str> = tree.children.keys().map(String::as_str).collect();
    format!(
        "data tree: {} dictionaries, {} lists, {} values, depth {}\n  top level: {}\n",
        counts.dictionaries,
        counts.lists,
        counts.values,
        counts.depth,
        top_level.join(", ")
    )
}

fn package<R: Read + Seek>(package: &mut ResonitePackage<R>) -> resonite_assets::Result<String> {
    let mut text = format!(
        "package: {} records, {} assets, {} metadata, {} assets with variants\n",
        package.record_ids().len(),
        package.asset_signatures().len(),
        package.metadata_signatures().len(),
        package.variant_signatures().len()
    );
    for record_id in package.record_ids() {
        let name = match package.read_record(&record_id)?.get("name") {
            None | Some(Json::Null) => String::new(),
            Some(Json::String(name)) => name.clone(),
            Some(other) => other.to_text(false),
        };
        text += &format!("  record {record_id}: {name}\n");
    }
    if package.has_record(MAIN_RECORD_ID) {
        text += &format!("  main tree: asset {}\n", package.main_asset_signature()?);
        text += &data_tree(&package.read_main_tree()?);
    }
    Ok(text)
}
