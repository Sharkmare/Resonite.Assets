//! The inverse of to_mesh, so a MeshX round trip through .glb is lossless but for baked joint mirrors.
use std::path::Path;

use crate::conversion::{ConversionLoss, LossLedger};
use crate::error::{invalid_argument, invalid_data, number_words, Result};
use crate::gltf::file::{component_type, BINARY_CHUNK, GLB_MAGIC, JSON_CHUNK};
use crate::gltf::to_mesh::flip_reverses;
use crate::json::Json;
use crate::meshes::{Bone, ColorProfile, Mesh, SubmeshTopology};
use crate::values::{Color, Float3, Float4x4};

pub const BLENDSHAPE_FRAMES: &str = "blendshape-frames";
pub const COLOUR_PROFILE_ROUNDING: &str = "colour-profile-rounding";
pub const EMPTY_SUBMESH_SLOTS: &str = "empty-submesh-slots";
pub const EMPTY_UV_CHANNELS: &str = "empty-uv-channels";
pub const UV_CHANNELS_3D_4D: &str = "uv-channels-3d-4d";
pub const UV_FLIP_ROUNDING: &str = "uv-flip-rounding";
pub const LOSS_NAMES: [&str; 6] = [
    BLENDSHAPE_FRAMES,
    COLOUR_PROFILE_ROUNDING,
    EMPTY_SUBMESH_SLOTS,
    EMPTY_UV_CHANNELS,
    UV_CHANNELS_3D_4D,
    UV_FLIP_ROUNDING,
];

const ARRAY_BUFFER_TARGET: u32 = 34962;
const ELEMENT_ARRAY_BUFFER_TARGET: u32 = 34963;
const MAX_JOINTS_IN_UNSIGNED_SHORT: usize = 65536;

#[derive(Clone, Debug)]
pub struct MeshGltfOptions {
    pub allowed_losses: Vec<String>,
    pub mesh_name: String,
    /// sRGB comes out right through the import's second conversion, while glTF defines COLOR_0 as linear.
    pub vertex_colour_profile: ColorProfile,
    /// Mirrors a joint's bind pose frame so the import places it right (negative-scale-node).
    pub bake_joint_mirrors: bool,
}

impl Default for MeshGltfOptions {
    fn default() -> Self {
        Self {
            allowed_losses: Vec::new(),
            mesh_name: "Mesh".to_owned(),
            vertex_colour_profile: ColorProfile::Linear,
            bake_joint_mirrors: true,
        }
    }
}

#[derive(Clone, Debug)]
pub struct MeshGltfConversion {
    pub glb: Vec<u8>,
    pub losses: Vec<ConversionLoss>,
}

// Attribute names in the order they are written.
type Attributes = Vec<(String, usize)>;

pub fn convert(mesh: &Mesh, options: &MeshGltfOptions) -> Result<MeshGltfConversion> {
    mesh.validate()?;
    if !matches!(
        options.vertex_colour_profile,
        ColorProfile::Linear | ColorProfile::SRgb
    ) {
        return Err(invalid_argument(format!(
            "Vertex colours are stored as Linear or sRGB, not {}.",
            options.vertex_colour_profile.name()
        )));
    }
    let mut ledger = LossLedger::new(&LOSS_NAMES, &options.allowed_losses)?;
    let mut writer = GlbWriter::default();
    let mut attributes: Attributes = Vec::new();
    let vertex_count = mesh.vertex_count();

    let positions = mirrored(&mesh.positions);
    attributes.push(("POSITION".into(), writer.floats(&positions, 3, true)?));
    if let Some(normals) = &mesh.normals {
        attributes.push((
            "NORMAL".into(),
            writer.floats(&mirrored(normals), 3, false)?,
        ));
    }
    if let Some(tangents) = &mesh.tangents {
        let values: Vec<f32> = tangents
            .iter()
            .flat_map(|tangent| [-tangent.x, tangent.y, tangent.z, tangent.w])
            .collect();
        attributes.push(("TANGENT".into(), writer.floats(&values, 4, false)?));
    }
    add_uv_channels(mesh, &mut writer, &mut attributes, &mut ledger)?;
    if let Some(colors) = &mesh.colors {
        let values = colors
            .iter()
            .flat_map(|&color| {
                gltf_colour(color, mesh.color_profile, options.vertex_colour_profile)
            })
            .collect::<Vec<f32>>();
        attributes.push(("COLOR_0".into(), writer.floats(&values, 4, false)?));
        if mesh.color_profile != options.vertex_colour_profile {
            ledger.add(COLOUR_PROFILE_ROUNDING, vertex_count)?;
        }
    }
    if let (Some(bindings), false) = (&mesh.bone_bindings, mesh.bones.is_empty()) {
        if mesh.bones.len() > MAX_JOINTS_IN_UNSIGNED_SHORT {
            return Err(invalid_data(format!(
                "{} bones; glTF joint indices stop at {MAX_JOINTS_IN_UNSIGNED_SHORT}.",
                mesh.bones.len()
            )));
        }
        for (vertex, binding) in bindings.iter().enumerate() {
            for bone in binding.bone_indices {
                if bone < -1 || bone >= 0 && bone as usize >= mesh.bones.len() {
                    return Err(invalid_data(format!(
                        "Vertex {vertex} names bone {bone}; the mesh has {} bones.",
                        mesh.bones.len()
                    )));
                }
            }
        }
        let joints: Vec<u16> = bindings
            .iter()
            .flat_map(|binding| binding.bone_indices.map(|bone| bone.max(0) as u16))
            .collect();
        attributes.push(("JOINTS_0".into(), writer.unsigned_shorts(&joints)));
        let weights: Vec<f32> = bindings
            .iter()
            .flat_map(|binding| binding.weights)
            .collect();
        attributes.push(("WEIGHTS_0".into(), writer.floats(&weights, 4, false)?));
    }
    let targets = add_targets(mesh, &mut writer, &mut ledger)?;

    let mut primitives = Vec::new();
    for (slot, submesh) in mesh.submeshes.iter().enumerate() {
        let Some(submesh) = submesh else {
            ledger.add(EMPTY_SUBMESH_SLOTS, 1)?;
            continue;
        };
        for (at, &index) in submesh.indices.iter().enumerate() {
            if usize::try_from(index).map_or(true, |index| index >= vertex_count) {
                return Err(invalid_data(format!(
                    "Submesh {slot} index {at} is {index}; the mesh has {vertex_count} vertices."
                )));
            }
        }
        primitives.push(match submesh.topology {
            SubmeshTopology::Points => (0, writer.indices(&submesh.indices)),
            // to_mesh reverses (a, b, c) to (c, b, a), so reversing again restores the file's order.
            SubmeshTopology::Triangles => {
                let reversed: Vec<i32> = submesh
                    .indices
                    .as_chunks::<3>()
                    .0
                    .iter()
                    .flat_map(|corner| [corner[2], corner[1], corner[0]])
                    .collect();
                (4, writer.indices(&reversed))
            }
        });
    }
    let losses = ledger.require_allowed()?;
    Ok(MeshGltfConversion {
        glb: writer.finish(
            mesh,
            &options.mesh_name,
            &attributes,
            &targets,
            &primitives,
            options.bake_joint_mirrors,
        )?,
        losses,
    })
}

pub fn write_file(
    path: impl AsRef<Path>,
    mesh: &Mesh,
    options: &MeshGltfOptions,
) -> Result<Vec<ConversionLoss>> {
    let conversion = convert(mesh, options)?;
    std::fs::write(path, &conversion.glb)?;
    Ok(conversion.losses)
}

fn mirrored(values: &[Float3]) -> Vec<f32> {
    values
        .iter()
        .flat_map(|value| [-value.x, value.y, value.z])
        .collect()
}

fn add_uv_channels(
    mesh: &Mesh,
    writer: &mut GlbWriter,
    attributes: &mut Attributes,
    ledger: &mut LossLedger,
) -> Result<()> {
    let last_stored = mesh
        .uv_channels
        .iter()
        .rposition(|channel| channel.stores_data());
    for (index, channel) in mesh.uv_channels.iter().enumerate() {
        if !channel.stores_data() {
            ledger.add(EMPTY_UV_CHANNELS, 1)?;
            if last_stored.is_some_and(|last| index < last) {
                let zeros = vec![0.0; mesh.vertex_count() * 2];
                attributes.push((
                    format!("TEXCOORD_{index}"),
                    writer.floats(&zeros, 2, false)?,
                ));
            }
            continue;
        }
        if channel.dimension > 2 {
            ledger.add(UV_CHANNELS_3D_4D, 1)?;
        }
        let dimension = usize::from(channel.dimension);
        let mut values = Vec::with_capacity(mesh.vertex_count() * 2);
        for vertex in 0..mesh.vertex_count() {
            let v = channel.values[vertex * dimension + 1];
            let flipped = 1.0 - v;
            if !flip_reverses(v, flipped) {
                ledger.add(UV_FLIP_ROUNDING, 1)?;
            }
            values.extend([channel.values[vertex * dimension], flipped]);
        }
        attributes.push((
            format!("TEXCOORD_{index}"),
            writer.floats(&values, 2, false)?,
        ));
    }
    Ok(())
}

fn add_targets(
    mesh: &Mesh,
    writer: &mut GlbWriter,
    ledger: &mut LossLedger,
) -> Result<Vec<Attributes>> {
    let vertex_count = mesh.vertex_count();
    let mut targets = Vec::new();
    for shape in &mesh.blend_shapes {
        if shape.frames.len() != 1 || shape.frames[0].weight != 1.0 {
            ledger.add(BLENDSHAPE_FRAMES, 1)?;
        }
        let mut target: Attributes = Vec::new();
        match shape.frames.last() {
            Some(frame) => {
                target.push((
                    "POSITION".into(),
                    writer.floats(&mirrored(&frame.dense_positions(vertex_count)), 3, true)?,
                ));
                if let Some(normals) = frame.dense_normals(vertex_count) {
                    target.push((
                        "NORMAL".into(),
                        writer.floats(&mirrored(&normals), 3, false)?,
                    ));
                }
                if let Some(tangents) = frame.dense_tangents(vertex_count) {
                    target.push((
                        "TANGENT".into(),
                        writer.floats(&mirrored(&tangents), 3, false)?,
                    ));
                }
            }
            None => target.push((
                "POSITION".into(),
                writer.floats(&vec![0.0; vertex_count * 3], 3, true)?,
            )),
        }
        targets.push(target);
    }
    Ok(targets)
}

// Converted with the engine's own ColorProfileHelper.ConvertProfile and ToLinear.
fn gltf_colour(color: Color, profile: ColorProfile, file_profile: ColorProfile) -> [f32; 4] {
    match (file_profile, profile) {
        _ if profile == file_profile => [color.r, color.g, color.b, color.a],
        (ColorProfile::SRgb, ColorProfile::Linear) => [
            linear_to_srgb(color.r),
            linear_to_srgb(color.g),
            linear_to_srgb(color.b),
            color.a,
        ],
        (ColorProfile::SRgb, _) => [
            color.r,
            color.g,
            color.b,
            linear_to_srgb(srgb_to_linear(color.a)),
        ],
        (_, ColorProfile::SRgb) => [
            srgb_to_linear(color.r),
            srgb_to_linear(color.g),
            srgb_to_linear(color.b),
            color.a,
        ],
        _ => [
            srgb_to_linear(color.r),
            srgb_to_linear(color.g),
            srgb_to_linear(color.b),
            srgb_to_linear(color.a),
        ],
    }
}

pub fn linear_to_srgb(value: f32) -> f32 {
    let (magnitude, sign) = if value < 0.0 {
        (-value, -1.0)
    } else {
        (value, 1.0)
    };
    if magnitude >= 1.0 {
        return magnitude * sign;
    }
    let converted = if magnitude <= 0.003_130_8 {
        12.92 * magnitude
    } else {
        magnitude.powf(5.0 / 12.0) * 1.055 - 0.055
    };
    converted * sign
}

pub fn srgb_to_linear(value: f32) -> f32 {
    let (magnitude, sign) = if value < 0.0 {
        (-value, -1.0)
    } else {
        (value, 1.0)
    };
    let converted = if magnitude >= 1.0 {
        magnitude
    } else if magnitude <= 0.040_45 {
        magnitude / 12.92
    } else {
        ((magnitude + 0.055) / 1.055).powf(2.4)
    };
    converted * sign
}

fn json_string(value: &str) -> String {
    Json::string(value).to_text(false)
}

fn json_floats(values: &[f32]) -> Result<String> {
    let texts: Vec<String> = values
        .iter()
        .map(|value| json_float(*value))
        .collect::<Result<_>>()?;
    Ok(format!("[{}]", texts.join(",")))
}

// The decimal exponents float.ToString("R") writes without an E.
const FIXED_EXPONENTS: std::ops::RangeInclusive<i32> = -4..=8;

// float.ToString("R"): the shortest round-trip digits, fixed from 1E-04 up to below 1E+09.
pub(crate) fn json_float(value: f32) -> Result<String> {
    if !value.is_finite() {
        return Err(invalid_data(format!(
            "A glTF JSON number cannot be {value}."
        )));
    }
    let sign = if value.is_sign_negative() { "-" } else { "" };
    if value == 0.0 {
        return Ok(format!("{sign}0"));
    }
    // {:e} gives only the digit count, since it breaks an exact tie upward where .NET breaks it to even.
    let shortest = format!("{:e}", value.abs());
    let digit_count = shortest
        .split_once('e')
        .expect("{:e} writes an e")
        .0
        .replace('.', "")
        .len();
    let scientific = format!("{:.*e}", digit_count - 1, value.abs());
    let (mantissa, exponent) = scientific.split_once('e').expect("{:e} writes an e");
    let digits = mantissa.replace('.', "");
    let exponent: i32 = exponent.parse().expect("{:e} writes an integer exponent");
    if FIXED_EXPONENTS.contains(&exponent) {
        let (whole, fraction) = if exponent >= 0 {
            let width = exponent as usize + 1;
            let whole = format!("{:0<width$}", &digits[..digits.len().min(width)]);
            (whole, digits.get(width..).unwrap_or("").to_owned())
        } else {
            (
                "0".to_owned(),
                "0".repeat((-exponent - 1) as usize) + &digits,
            )
        };
        let point = if fraction.is_empty() { "" } else { "." };
        return Ok(format!("{sign}{whole}{point}{fraction}"));
    }
    let point = if digits.len() > 1 { "." } else { "" };
    let exponent_sign = if exponent >= 0 { '+' } else { '-' };
    Ok(format!(
        "{sign}{}{point}{}E{exponent_sign}{:02}",
        &digits[..1],
        &digits[1..],
        exponent.abs()
    ))
}

// Enumerable.Min and Max keep the first of equal values, so a zero's sign comes from the data.
fn bounds(column: impl Iterator<Item = f32>) -> Result<(f32, f32)> {
    let mut extremes: Option<(f32, f32)> = None;
    for value in column {
        extremes = Some(match extremes {
            None => (value, value),
            Some((low, high)) => (
                if value < low { value } else { low },
                if value > high { value } else { high },
            ),
        });
    }
    Ok(extremes.expect("bounds are written only for a non-empty accessor"))
}

fn json_range(count: usize) -> String {
    let texts: Vec<String> = (0..count).map(|index| index.to_string()).collect();
    format!("[{}]", texts.join(","))
}

fn json_object(entries: &Attributes) -> String {
    let texts: Vec<String> = entries
        .iter()
        .map(|(name, value)| format!("{}:{value}", json_string(name)))
        .collect();
    format!("{{{}}}", texts.join(","))
}

#[rustfmt::skip]
fn rows(matrix: &Float4x4) -> [f32; 16] {
    [
        matrix.m00, matrix.m01, matrix.m02, matrix.m03,
        matrix.m10, matrix.m11, matrix.m12, matrix.m13,
        matrix.m20, matrix.m21, matrix.m22, matrix.m23,
        matrix.m30, matrix.m31, matrix.m32, matrix.m33,
    ]
}

fn mirrored_matrix(matrix: &Float4x4) -> [f32; 16] {
    let mut elements = rows(matrix);
    for (index, element) in elements.iter_mut().enumerate() {
        if (index / 4 == 0) != (index % 4 == 0) {
            *element = -*element;
        }
    }
    elements
}

// Negating the joint's own X gives a frame of J times diag(-1, 1, 1), which does not mirror.
fn written_inverse_bind(bone: &Bone, bake_joint_mirrors: bool) -> [f32; 16] {
    let mut inverse_bind = mirrored_matrix(&bone.bind_pose);
    if bake_joint_mirrors && determinant_3x3(&inverse_bind) < 0.0 {
        for element in &mut inverse_bind[..4] {
            *element = -*element;
        }
    }
    inverse_bind
}

fn determinant_3x3(row_major: &[f32; 16]) -> f64 {
    let m: [f64; 16] = row_major.map(f64::from);
    m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8])
        + m[2] * (m[4] * m[9] - m[5] * m[8])
}

fn column_major(row_major: &[f32; 16]) -> [f32; 16] {
    std::array::from_fn(|index| row_major[(index % 4) * 4 + index / 4])
}

// Gauss-Jordan in double precision rounded to float at the end, None for a singular matrix.
fn inverse(row_major: &[f32; 16]) -> Option<[f32; 16]> {
    let mut augmented = [[0f64; 8]; 4];
    for row in 0..4 {
        for column in 0..4 {
            augmented[row][column] = f64::from(row_major[row * 4 + column]);
        }
        augmented[row][4 + row] = 1.0;
    }
    for pivot in 0..4 {
        let mut best = pivot;
        for row in pivot + 1..4 {
            if augmented[row][pivot].abs() > augmented[best][pivot].abs() {
                best = row;
            }
        }
        if augmented[best][pivot].abs() < 1e-12 {
            return None;
        }
        augmented.swap(pivot, best);
        let scale = augmented[pivot][pivot];
        for value in &mut augmented[pivot] {
            *value /= scale;
        }
        let pivot_row = augmented[pivot];
        for (row, values) in augmented.iter_mut().enumerate() {
            if row == pivot {
                continue;
            }
            let factor = values[pivot];
            for (value, pivot_value) in values.iter_mut().zip(pivot_row) {
                *value -= factor * pivot_value;
            }
        }
    }
    Some(std::array::from_fn(|index| {
        augmented[index / 4][4 + index % 4] as f32
    }))
}

#[derive(Default)]
struct GlbWriter {
    binary: Vec<u8>,
    buffer_views: Vec<String>,
    accessors: Vec<String>,
}

impl GlbWriter {
    fn floats(&mut self, values: &[f32], components: usize, with_bounds: bool) -> Result<usize> {
        let accessor_type = ["SCALAR", "SCALAR", "VEC2", "VEC3", "VEC4"][components];
        let bytes: Vec<u8> = values
            .iter()
            .flat_map(|value| value.to_le_bytes())
            .collect();
        let view = self.view(&bytes, ARRAY_BUFFER_TARGET);
        let count = values.len() / components;
        let mut bounds_text = String::new();
        if with_bounds && count > 0 {
            if let Some(at) = values.iter().position(|value| !value.is_finite()) {
                return Err(invalid_data(format!(
                    "A glTF accessor's bounds cannot hold NaN or infinity: element {} component {} is {}.",
                    at / components,
                    at % components,
                    number_words(f64::from(values[at]))
                )));
            }
            let column = |component: usize| {
                (0..count).map(move |element| values[element * components + component])
            };
            let (min, max): (Vec<f32>, Vec<f32>) = (0..components)
                .map(|component| bounds(column(component)))
                .collect::<Result<Vec<_>>>()?
                .into_iter()
                .unzip();
            bounds_text = format!(
                ",\"min\":{},\"max\":{}",
                json_floats(&min)?,
                json_floats(&max)?
            );
        }
        Ok(self.accessor(format!(
            "{{\"bufferView\":{view},\"componentType\":{},\"count\":{count},\"type\":\"{accessor_type}\"{bounds_text}}}",
            component_type::FLOAT
        )))
    }

    fn unsigned_shorts(&mut self, values: &[u16]) -> usize {
        let bytes: Vec<u8> = values
            .iter()
            .flat_map(|value| value.to_le_bytes())
            .collect();
        let view = self.view(&bytes, ARRAY_BUFFER_TARGET);
        self.accessor(format!(
            "{{\"bufferView\":{view},\"componentType\":{},\"count\":{},\"type\":\"VEC4\"}}",
            component_type::UNSIGNED_SHORT,
            values.len() / 4
        ))
    }

    fn indices(&mut self, values: &[i32]) -> usize {
        let bytes: Vec<u8> = values
            .iter()
            .flat_map(|&value| (value as u32).to_le_bytes())
            .collect();
        let view = self.view(&bytes, ELEMENT_ARRAY_BUFFER_TARGET);
        self.accessor(format!(
            "{{\"bufferView\":{view},\"componentType\":{},\"count\":{},\"type\":\"SCALAR\"}}",
            component_type::UNSIGNED_INT,
            values.len()
        ))
    }

    fn inverse_bind_matrices(&mut self, bones: &[Bone], bake_joint_mirrors: bool) -> usize {
        let bytes: Vec<u8> = bones
            .iter()
            .flat_map(|bone| column_major(&written_inverse_bind(bone, bake_joint_mirrors)))
            .flat_map(f32::to_le_bytes)
            .collect();
        let view = self.view(&bytes, 0);
        self.accessor(format!(
            "{{\"bufferView\":{view},\"componentType\":{},\"count\":{},\"type\":\"MAT4\"}}",
            component_type::FLOAT,
            bones.len()
        ))
    }

    fn pad(&mut self) {
        while !self.binary.len().is_multiple_of(4) {
            self.binary.push(0);
        }
    }

    fn view(&mut self, bytes: &[u8], target: u32) -> usize {
        self.pad();
        let offset = self.binary.len();
        self.binary.extend_from_slice(bytes);
        let target_json = if target != 0 {
            format!(",\"target\":{target}")
        } else {
            String::new()
        };
        self.buffer_views.push(format!(
            "{{\"buffer\":0,\"byteOffset\":{offset},\"byteLength\":{}{target_json}}}",
            bytes.len()
        ));
        self.buffer_views.len() - 1
    }

    fn accessor(&mut self, json: String) -> usize {
        self.accessors.push(json);
        self.accessors.len() - 1
    }

    fn finish(
        mut self,
        mesh: &Mesh,
        mesh_name: &str,
        attributes: &Attributes,
        targets: &[Attributes],
        primitives: &[(u32, usize)],
        bake_joint_mirrors: bool,
    ) -> Result<Vec<u8>> {
        let skinned = mesh.bone_bindings.is_some() && !mesh.bones.is_empty();
        let inverse_bind_matrices =
            skinned.then(|| self.inverse_bind_matrices(&mesh.bones, bake_joint_mirrors));
        self.pad();
        let mut nodes = Vec::new();
        if skinned {
            for bone in &mesh.bones {
                nodes.push(format!(
                    "{{\"name\":{}{}}}",
                    json_string(&bone.name),
                    joint_matrix(bone, bake_joint_mirrors)?
                ));
            }
        }
        let skin_reference = if skinned { ",\"skin\":0" } else { "" };
        nodes.push(format!(
            "{{\"name\":{},\"mesh\":0{skin_reference}}}",
            json_string(mesh_name)
        ));

        let attribute_json = json_object(attributes);
        let target_json = if targets.is_empty() {
            String::new()
        } else {
            let texts: Vec<String> = targets.iter().map(json_object).collect();
            format!(",\"targets\":[{}]", texts.join(","))
        };
        let primitive_json: Vec<String> = primitives
            .iter()
            .map(|(mode, indices)| format!("{{\"attributes\":{attribute_json},\"indices\":{indices},\"mode\":{mode}{target_json}}}"))
            .collect();
        let extras = if targets.is_empty() {
            String::new()
        } else {
            let names: Vec<String> = mesh
                .blend_shapes
                .iter()
                .map(|shape| json_string(&shape.name))
                .collect();
            format!(",\"extras\":{{\"targetNames\":[{}]}}", names.join(","))
        };
        let skins = match inverse_bind_matrices {
            Some(matrices) => format!(
                ",\"skins\":[{{\"inverseBindMatrices\":{matrices},\"joints\":{}}}]",
                json_range(mesh.bones.len())
            ),
            None => String::new(),
        };
        let json = format!(
            "{{\"asset\":{{\"version\":\"2.0\",\"generator\":\"Resonite.Assets\"}},\"scene\":0,\"scenes\":[{{\"nodes\":{}}}],\"nodes\":[{}],\"meshes\":[{{\"name\":{},\"primitives\":[{}]{extras}}}]{skins},\"accessors\":[{}],\"bufferViews\":[{}],\"buffers\":[{{\"byteLength\":{}}}]}}",
            json_range(nodes.len()),
            nodes.join(","),
            json_string(mesh_name),
            primitive_json.join(","),
            self.accessors.join(","),
            self.buffer_views.join(","),
            self.binary.len()
        );
        Ok(container(json.as_bytes(), &self.binary))
    }
}

// A joint node sits at its bind pose so the file opens in bind pose, though to_mesh reads matrices.
fn joint_matrix(bone: &Bone, bake_joint_mirrors: bool) -> Result<String> {
    Ok(
        match inverse(&written_inverse_bind(bone, bake_joint_mirrors)) {
            Some(joint_to_mesh) => {
                format!(
                    ",\"matrix\":{}",
                    json_floats(&column_major(&joint_to_mesh))?
                )
            }
            None => String::new(),
        },
    )
}

fn container(json: &[u8], binary: &[u8]) -> Vec<u8> {
    let json_length = (json.len() + 3) & !3;
    let binary_length = (binary.len() + 3) & !3;
    let total = 12
        + 8
        + json_length
        + if binary_length > 0 {
            8 + binary_length
        } else {
            0
        };
    let mut bytes = Vec::with_capacity(total);
    for word in [GLB_MAGIC, 2, total as u32, json_length as u32, JSON_CHUNK] {
        bytes.extend_from_slice(&word.to_le_bytes());
    }
    bytes.extend_from_slice(json);
    bytes.resize(20 + json_length, b' ');
    if binary_length > 0 {
        bytes.extend_from_slice(&(binary_length as u32).to_le_bytes());
        bytes.extend_from_slice(&BINARY_CHUNK.to_le_bytes());
        bytes.extend_from_slice(binary);
        bytes.resize(total, 0);
    }
    bytes
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn colour_curves_follow_the_engine_functions() {
        assert_eq!(12.92f32 * 0.002, linear_to_srgb(0.002));
        assert_eq!(1.0, linear_to_srgb(1.0));
        assert_eq!(-linear_to_srgb(0.5), linear_to_srgb(-0.5));
        assert_eq!(0.5f32.powf(5.0 / 12.0) * 1.055 - 0.055, linear_to_srgb(0.5));
        assert_eq!(0.02f32 / 12.92, srgb_to_linear(0.02));
    }

    #[test]
    fn a_matrix_times_its_inverse_is_the_identity() {
        let matrix = [
            2.0, 0.0, 0.0, 1.0, 0.0, 1.0, 0.0, 2.0, 0.0, 0.0, 4.0, 3.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let inverted = inverse(&matrix).unwrap();
        for row in 0..4 {
            for column in 0..4 {
                let product: f32 = (0..4)
                    .map(|step| matrix[row * 4 + step] * inverted[step * 4 + column])
                    .sum();
                assert_eq!(if row == column { 1.0 } else { 0.0 }, product);
            }
        }
        assert!(inverse(&[0.0; 16]).is_none());
    }
}

#[cfg(test)]
mod json_number_tests {
    use super::*;

    // fixtures/gltf/float_text.json holds float.ToString("R") for each sample, as .NET wrote it.
    #[test]
    fn json_numbers_are_written_as_dotnet_writes_them() {
        let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../fixtures/gltf/float_text.json");
        let Json::Array(samples) = Json::parse(&std::fs::read(path).unwrap()).unwrap() else {
            panic!("float_text.json is not an array")
        };
        for sample in samples {
            let Json::Array(pair) = sample else {
                panic!("a sample is not [bits, text]")
            };
            let (Some(bits), Some(text)) = (pair[0].as_str(), pair[1].as_str()) else {
                panic!("a sample is not [bits, text]")
            };
            let value = f32::from_bits(u32::from_str_radix(bits, 16).unwrap());
            assert_eq!(json_float(value).unwrap(), text, "{bits}");
        }
    }
}
