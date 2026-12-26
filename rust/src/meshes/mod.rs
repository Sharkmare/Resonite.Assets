pub mod meshx;

use crate::error::{invalid_operation, Result};
use crate::values::{Color, Float3, Float4, Float4x4};

// The contents of a MeshX file, where every per-vertex array is either absent or vertex-count long.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct Mesh {
    pub positions: Vec<Float3>,
    pub normals: Option<Vec<Float3>>,
    pub tangents: Option<Vec<Float4>>,
    pub colors: Option<Vec<Color>>,
    pub bone_bindings: Option<Vec<BoneBinding>>,
    pub uv_channels: Vec<UvChannel>,
    pub submeshes: Vec<Option<Submesh>>,
    pub bones: Vec<Bone>,
    pub blend_shapes: Vec<BlendShape>,
    pub color_profile: ColorProfile,
}

impl Mesh {
    pub fn vertex_count(&self) -> usize {
        self.positions.len()
    }

    pub fn validate(&self) -> Result<()> {
        let vertex_count = self.vertex_count();
        require_vertex_length(self.normals.as_deref(), "Normals", vertex_count)?;
        require_vertex_length(self.tangents.as_deref(), "Tangents", vertex_count)?;
        require_vertex_length(self.colors.as_deref(), "Colors", vertex_count)?;
        require_vertex_length(self.bone_bindings.as_deref(), "BoneBindings", vertex_count)?;
        for (index, channel) in self.uv_channels.iter().enumerate() {
            let expected = if channel.stores_data() {
                usize::from(channel.dimension) * vertex_count
            } else {
                0
            };
            if channel.values.len() != expected {
                return Err(invalid_operation(format!(
                    "UV channel {index} holds {} values, expected {expected}.",
                    channel.values.len()
                )));
            }
        }
        for submesh in self.submeshes.iter().flatten() {
            submesh.validate()?;
        }
        for shape in &self.blend_shapes {
            shape.validate(vertex_count)?;
        }
        Ok(())
    }
}

fn require_vertex_length<T>(values: Option<&[T]>, name: &str, vertex_count: usize) -> Result<()> {
    match values {
        Some(values) if values.len() != vertex_count => Err(invalid_operation(format!(
            "{name} holds {} entries for {vertex_count} vertices.",
            values.len()
        ))),
        _ => Ok(()),
    }
}

// Renderite.Shared.ColorProfile, stored by name, where a new engine MeshX starts Linear.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ColorProfile {
    #[default]
    Linear,
    SRgb,
    SRgbAlpha,
}

impl ColorProfile {
    pub const NAMES: [&'static str; 3] = ["Linear", "sRGB", "sRGBAlpha"];
    const ALL: [ColorProfile; 3] = [
        ColorProfile::Linear,
        ColorProfile::SRgb,
        ColorProfile::SRgbAlpha,
    ];

    pub fn name(self) -> &'static str {
        Self::NAMES[self as usize]
    }

    pub fn from_index(index: i64) -> Option<Self> {
        usize::try_from(index)
            .ok()
            .and_then(|index| Self::ALL.get(index).copied())
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SubmeshTopology {
    Points,
    Triangles,
}

impl SubmeshTopology {
    pub const NAMES: [&'static str; 2] = ["Points", "Triangles"];

    pub fn name(self) -> &'static str {
        Self::NAMES[self as usize]
    }

    pub fn indices_per_element(self) -> usize {
        match self {
            SubmeshTopology::Points => 1,
            SubmeshTopology::Triangles => 3,
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Submesh {
    pub topology: SubmeshTopology,
    pub indices: Vec<i32>,
}

impl Submesh {
    pub fn element_count(&self) -> usize {
        self.indices.len() / self.topology.indices_per_element()
    }

    fn validate(&self) -> Result<()> {
        let per_element = self.topology.indices_per_element();
        if !self.indices.len().is_multiple_of(per_element) {
            return Err(invalid_operation(format!(
                "{} submesh has {} indices, not a multiple of {per_element}.",
                self.topology.name(),
                self.indices.len()
            )));
        }
        Ok(())
    }
}

// A dimension other than 2, 3 or 4 is a slot the engine reads no data for, 0 an unused channel.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct UvChannel {
    pub dimension: u8,
    pub values: Vec<f32>,
}

impl UvChannel {
    pub fn stores_data(&self) -> bool {
        (2..=4).contains(&self.dimension)
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Bone {
    pub name: String,
    pub bind_pose: Float4x4,
}

// An unused influence slot holds bone index -1.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct BoneBinding {
    pub bone_indices: [i32; 4],
    pub weights: [f32; 4],
}

impl BoneBinding {
    // Elements.Assets.BoneBinding.Normalize multiplies by the reciprocal, which rounds unlike dividing.
    pub fn normalized(self) -> Self {
        let total = self.weights[0] + self.weights[1] + self.weights[2] + self.weights[3];
        if total.is_nan() || total <= 0.0 {
            return self;
        }
        let scale = 1.0 / total;
        Self {
            weights: self.weights.map(|weight| weight * scale),
            ..self
        }
    }
}

// The engine casts the stored varint to its byte enum, so a value past Sparse round-trips as dense.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct BlendShapeStorage(pub u8);

impl BlendShapeStorage {
    pub const DENSE: Self = Self(0);
    pub const SPARSE: Self = Self(1);
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct BlendShape {
    pub name: String,
    pub storage: BlendShapeStorage,
    pub has_normals: bool,
    pub has_tangents: bool,
    pub frames: Vec<BlendShapeFrame>,
}

impl BlendShape {
    fn validate(&self, vertex_count: usize) -> Result<()> {
        self.frames
            .iter()
            .enumerate()
            .try_for_each(|(index, frame)| frame.validate(self, index, vertex_count))
    }
}

// A dense frame holds one entry per vertex, a sparse one packed entries placed by ranges.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct BlendShapeFrame {
    pub weight: f32,
    pub position_deltas: Vec<Float3>,
    pub normal_deltas: Option<Vec<Float3>>,
    pub tangent_deltas: Option<Vec<Float3>>,
    pub ranges: Option<Vec<SparseRange>>,
}

impl BlendShapeFrame {
    pub fn dense_positions(&self, vertex_count: usize) -> Vec<Float3> {
        self.expand(&self.position_deltas, vertex_count)
    }

    pub fn dense_normals(&self, vertex_count: usize) -> Option<Vec<Float3>> {
        self.normal_deltas
            .as_ref()
            .map(|deltas| self.expand(deltas, vertex_count))
    }

    pub fn dense_tangents(&self, vertex_count: usize) -> Option<Vec<Float3>> {
        self.tangent_deltas
            .as_ref()
            .map(|deltas| self.expand(deltas, vertex_count))
    }

    fn expand(&self, packed: &[Float3], vertex_count: usize) -> Vec<Float3> {
        let Some(ranges) = &self.ranges else {
            return packed.to_vec();
        };
        let mut dense = vec![Float3::default(); vertex_count];
        for range in ranges {
            dense[range.start_vertex..range.start_vertex + range.length]
                .copy_from_slice(&packed[range.data_index..range.data_index + range.length]);
        }
        dense
    }

    fn validate(&self, shape: &BlendShape, frame: usize, vertex_count: usize) -> Result<()> {
        let expected = if self.ranges.is_none() {
            vertex_count
        } else {
            self.position_deltas.len()
        };
        let fails = |message: String| {
            Err(invalid_operation(format!(
                "Blendshape '{}' {message}",
                shape.name
            )))
        };
        if self.position_deltas.len() != expected {
            return fails(format!(
                "frame holds {} positions, expected {expected}.",
                self.position_deltas.len()
            ));
        }
        if shape.has_normals != self.normal_deltas.is_some()
            || self
                .normal_deltas
                .as_ref()
                .is_some_and(|deltas| deltas.len() != expected)
        {
            return fails("frame normals do not match the shape.".into());
        }
        if shape.has_tangents != self.tangent_deltas.is_some()
            || self
                .tangent_deltas
                .as_ref()
                .is_some_and(|deltas| deltas.len() != expected)
        {
            return fails("frame tangents do not match the shape.".into());
        }
        if (shape.storage == BlendShapeStorage::SPARSE) != self.ranges.is_some() {
            let held = if self.ranges.is_none() {
                "has no"
            } else {
                "has"
            };
            return fails(format!(
                "storage is {} but its frame {held} ranges.",
                shape.storage.0
            ));
        }
        for (index, range) in self.ranges.iter().flatten().enumerate() {
            let outside = |start: usize, held: usize| {
                start.checked_add(range.length).is_none_or(|end| end > held)
            };
            if outside(range.data_index, self.position_deltas.len())
                || outside(range.start_vertex, vertex_count)
            {
                return fails(format!(
                    "has a range outside its data or the mesh: frame {frame}, range {index}, data {}, vertex {}, length {}.",
                    range.data_index, range.start_vertex, range.length
                ));
            }
        }
        Ok(())
    }
}

// IntegerRangeList<int>.RangeItem: `length` vertices from `start_vertex` read from `data_index` on.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct SparseRange {
    pub data_index: usize,
    pub start_vertex: usize,
    pub length: usize,
}
