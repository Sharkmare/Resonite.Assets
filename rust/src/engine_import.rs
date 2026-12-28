//! What FrooxEngine.ModelImporter does to every imported mesh, shared by the converters that match it.
use std::collections::HashSet;

use crate::conversion::LossLedger;
use crate::error::{invalid_data, Result};
use crate::gltf::to_mesh::{BoneInfluenceTrim, BONE_INFLUENCES_OVER_4};
use crate::meshes::BoneBinding;
use crate::values::Float4x4;

pub(crate) const SLOT_COUNT: usize = 4;

// ModelImporter.ImportMesh appends "_" until the name is free, as MeshX refuses duplicate shapes.
pub(crate) fn unique_name(mut name: String, taken: &mut HashSet<String>) -> String {
    while !taken.insert(name.clone()) {
        name.push('_');
    }
    name
}

// One vertex's binding, counting it as a loss when it holds more influences than the engine keeps.
pub(crate) fn vertex_binding(
    influences: &[(usize, f32)],
    vertex: usize,
    trim: BoneInfluenceTrim,
    ledger: &mut LossLedger,
) -> Result<BoneBinding> {
    let trimmed = influences.len() > SLOT_COUNT;
    if trimmed {
        ledger.add(BONE_INFLUENCES_OVER_4, 1)?;
    }
    engine_binding(
        influences,
        trimmed && trim == BoneInfluenceTrim::Renormalize,
        vertex,
    )
}

/// BoneBinding.AddBone, Sort and FillInEmpty(0) as ImportMesh does, rescaling only a trimmed vertex.
pub(crate) fn engine_binding(
    influences: &[(usize, f32)],
    normalize: bool,
    vertex: usize,
) -> Result<BoneBinding> {
    let mut bones = [-1i32; SLOT_COUNT];
    let mut weights = [0f32; SLOT_COUNT];
    for &(joint, weight) in influences {
        let mut smallest = 0;
        let mut smallest_weight = f32::MAX;
        for (slot, &slot_weight) in weights.iter().enumerate() {
            if slot_weight < smallest_weight {
                smallest_weight = slot_weight;
                smallest = slot;
            }
        }
        if weight > smallest_weight {
            bones[smallest] = joint as i32;
            weights[smallest] = weight;
        }
    }
    let mut swapped = true;
    while swapped {
        swapped = false;
        for slot in 0..SLOT_COUNT - 1 {
            if weights[slot] < weights[slot + 1] {
                bones.swap(slot, slot + 1);
                weights.swap(slot, slot + 1);
                swapped = true;
            }
        }
    }
    let mut binding = BoneBinding {
        bone_indices: bones,
        weights,
    };
    if normalize {
        if binding.weights.iter().sum::<f32>() == f32::INFINITY {
            return Err(invalid_data(format!(
                "Vertex {vertex} has kept weights summing to infinity, so they cannot be renormalised."
            )));
        }
        binding = binding.normalized();
    }
    if bones.iter().all(|&bone| bone < 0) {
        binding.bone_indices[0] = 0;
        binding.weights[0] = 1.0;
    }
    Ok(binding)
}

/// The engine's X mirror: diag(-1, 1, 1, 1) negates row 0 and column 0, not the corner.
#[rustfmt::skip]
pub(crate) fn mirrored_column_major(column_major: &[f32], index: usize) -> Float4x4 {
    let element = |row: usize, column: usize| {
        let value = column_major[index * 16 + column * 4 + row];
        if (row == 0) != (column == 0) { -value } else { value }
    };
    Float4x4::new(
        element(0, 0), element(0, 1), element(0, 2), element(0, 3),
        element(1, 0), element(1, 1), element(1, 2), element(1, 3),
        element(2, 0), element(2, 1), element(2, 2), element(2, 3),
        element(3, 0), element(3, 1), element(3, 2), element(3, 3),
    )
}
