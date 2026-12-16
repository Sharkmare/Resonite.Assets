//! Names a Unity mesh's bones by matching its stored hashes against skeleton paths the caller supplies.

use std::collections::HashMap;

use flate2::Crc;

use crate::error::{invalid_data, Result};
use crate::unity::human_description::UnityHumanDescription;
use crate::unity::mesh::UnityMesh;
use crate::unity::scene_graph::UnitySceneGraph;

pub const SEPARATOR: char = '/';
pub const MAXIMUM_DEPTH: usize = 256;

/// Unity's hash of a transform path: the CRC-32 of its bytes, '/'-joined from the avatar root.
pub fn hash_path(path: &str) -> u32 {
    let mut crc = Crc::new();
    crc.update(path.as_bytes());
    crc.sum()
}

pub fn bone_hashes(unity_mesh: &UnityMesh) -> Result<Vec<u32>> {
    let text = unity_mesh.bone_name_hashes.as_bytes();
    if !text.len().is_multiple_of(8) || !text.iter().all(u8::is_ascii_hexdigit) {
        return Err(invalid_data(format!(
            "Unity mesh '{}': m_BoneNameHashes is not a whole number of 32 bit hex values.",
            unity_mesh.name
        )));
    }
    Ok(text
        .as_chunks::<8>()
        .0
        .iter()
        .map(|group| {
            let mut bytes = [0u8; 4];
            for (slot, pair) in group.as_chunks::<2>().0.iter().enumerate() {
                bytes[slot] =
                    u8::from_str_radix(std::str::from_utf8(pair).unwrap_or("0"), 16).unwrap_or(0);
            }
            u32::from_le_bytes(bytes)
        })
        .collect())
}

/// Every path a chain of names gives from some ancestor down, since the avatar root is not known.
pub fn suffix_paths(chain: &[String]) -> Vec<String> {
    (0..chain.len())
        .map(|start| chain[start..].join(&SEPARATOR.to_string()))
        .collect()
}

/// The paths of a model's skeleton transforms, from every ancestor down.
pub fn skeleton_paths(description: &UnityHumanDescription) -> Vec<String> {
    let mut by_name = HashMap::new();
    for bone in &description.skeleton {
        by_name.entry(bone.name.as_str()).or_insert(bone);
    }
    let mut paths = Vec::new();
    for bone in &description.skeleton {
        let mut chain = vec![bone.name.clone()];
        let mut current = bone;
        while let Some(parent) = current
            .parent_name
            .as_deref()
            .and_then(|name| by_name.get(name))
        {
            if chain.len() >= MAXIMUM_DEPTH {
                break;
            }
            current = parent;
            chain.push(current.name.clone());
        }
        chain.reverse();
        paths.extend(suffix_paths(&chain));
    }
    paths
}

/// The paths of a prefab or scene's objects, from every ancestor down.
pub fn scene_paths(graph: &UnitySceneGraph) -> Vec<String> {
    let mut paths = Vec::new();
    for scene_object in graph.objects.values() {
        let mut chain = vec![scene_object.name.clone()];
        let mut current = scene_object;
        while let Some(parent) = current
            .parent
            .and_then(|address| graph.objects.get(&address))
        {
            if chain.len() >= MAXIMUM_DEPTH {
                break;
            }
            current = parent;
            chain.push(current.name.clone());
        }
        chain.reverse();
        paths.extend(suffix_paths(&chain));
    }
    paths
}

/// The path of each bind pose, None where none hashes to it, refusing a shared hash.
pub fn resolve<'a>(
    unity_mesh: &UnityMesh,
    candidate_paths: impl IntoIterator<Item = &'a str>,
) -> Result<Vec<Option<String>>> {
    let mut by_hash: HashMap<u32, Option<&str>> = HashMap::new();
    for path in candidate_paths {
        match by_hash.get(&hash_path(path)) {
            Some(Some(known)) if *known != path => {
                by_hash.insert(hash_path(path), None);
            }
            Some(_) => {}
            None => {
                by_hash.insert(hash_path(path), Some(path));
            }
        }
    }
    let mut resolved = Vec::new();
    for (index, hash) in bone_hashes(unity_mesh)?.into_iter().enumerate() {
        match by_hash.get(&hash) {
            Some(None) => {
                return Err(invalid_data(format!(
                "Unity mesh '{}': bone {index} hash {hash} matches more than one candidate path.",
                unity_mesh.name
            )))
            }
            Some(Some(path)) => resolved.push(Some((*path).to_owned())),
            None => resolved.push(None),
        }
    }
    Ok(resolved)
}

/// The name of each bone, the last element of its resolved path, refusing a bone no candidate resolves.
pub fn bone_names<'a>(
    unity_mesh: &UnityMesh,
    candidate_paths: impl IntoIterator<Item = &'a str>,
) -> Result<Vec<String>> {
    let resolved = resolve(unity_mesh, candidate_paths)?;
    let missing = resolved.iter().filter(|path| path.is_none()).count();
    if let Some(first) = resolved.iter().position(Option::is_none) {
        return Err(invalid_data(format!(
            "Unity mesh '{}': no candidate path hashes to {missing} of {} bones, the first being bone {first}.",
            unity_mesh.name,
            resolved.len()
        )));
    }
    Ok(resolved
        .into_iter()
        .flatten()
        .map(|path| path.rsplit(SEPARATOR).next().unwrap_or("").to_owned())
        .collect())
}
