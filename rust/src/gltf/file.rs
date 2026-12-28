//! A glTF 2.0 asset from a .glb, or a .gltf with buffers beside it or embedded as data URIs.
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock};

use crate::error::{invalid_argument, invalid_data, not_supported, Result};
use crate::gltf::to_mesh::{MeshPlacement, SkinSetValues};
use crate::json::Json;

pub const GLB_MAGIC: u32 = 0x4654_6C67;
pub const JSON_CHUNK: u32 = 0x4E4F_534A;
pub const BINARY_CHUNK: u32 = 0x004E_4942;
const BASE64_MARKER: &str = ";base64,";
// The .NET array limit, so a hostile count is refused before anything is allocated.
const MAXIMUM_COMPONENTS: usize = 0x7FFF_FFC7;

// Any other required extension changes how data is stored, so it makes the file unreadable.
const READABLE_EXTENSIONS: [&str; 3] = [
    "KHR_mesh_quantization",
    "KHR_materials_unlit",
    "KHR_texture_transform",
];

pub mod component_type {
    pub const BYTE: i64 = 5120;
    pub const UNSIGNED_BYTE: i64 = 5121;
    pub const SHORT: i64 = 5122;
    pub const UNSIGNED_SHORT: i64 = 5123;
    pub const UNSIGNED_INT: i64 = 5125;
    pub const FLOAT: i64 = 5126;

    pub fn size(component_type: i64) -> Option<usize> {
        match component_type {
            BYTE | UNSIGNED_BYTE => Some(1),
            SHORT | UNSIGNED_SHORT => Some(2),
            UNSIGNED_INT | FLOAT => Some(4),
            _ => None,
        }
    }
}

pub struct GltfFile {
    root: Json,
    buffers: Vec<Vec<u8>>,
    placements: OnceLock<HashMap<usize, MeshPlacement>>,
    // What partial reads and checks learn once per file, so each further mesh costs only what it uses.
    sparse_entries: Mutex<HashMap<usize, Arc<Vec<u64>>>>,
    pub(crate) skin_sets: Mutex<HashMap<(usize, usize), SkinSetValues>>,
}

impl GltfFile {
    pub fn read_file(path: impl AsRef<Path>) -> Result<Self> {
        let path = path.as_ref();
        let directory = std::path::absolute(path)?
            .parent()
            .map(Path::to_path_buf)
            .unwrap_or_else(|| PathBuf::from("."));
        Self::read(&std::fs::read(path)?, Some(&directory))
    }

    // base_directory resolves buffer URIs that name files, and None refuses them.
    pub fn read(bytes: &[u8], base_directory: Option<&Path>) -> Result<Self> {
        let (json, glb_binary) = if bytes.len() >= 4 && read_u32(bytes, 0)? == GLB_MAGIC {
            split_glb(bytes)?
        } else {
            (bytes, None)
        };
        let root = Json::parse(json)
            .map_err(|error| invalid_data(format!("The glTF JSON cannot be read: {error}")))?;
        require_version(&root)?;
        require_readable(&root)?;
        require_integers(&root)?;
        let buffers = load_buffers(&root, glb_binary, base_directory)?;
        Ok(Self {
            root,
            buffers,
            placements: OnceLock::new(),
            sparse_entries: Mutex::default(),
            skin_sets: Mutex::default(),
        })
    }

    // Read from the nodes once, so converting every mesh of a file stays linear.
    pub(crate) fn placement(&self, mesh_index: usize) -> Result<MeshPlacement> {
        let placements = match self.placements.get() {
            Some(placements) => placements,
            None => {
                let built = MeshPlacement::by_mesh(self.items("nodes"))?;
                self.placements.get_or_init(|| built)
            }
        };
        Ok(placements.get(&mesh_index).copied().unwrap_or_default())
    }

    pub fn root(&self) -> &Json {
        &self.root
    }

    // The bytes of one buffer as loaded: the GLB binary chunk, a data URI or a file beside the .gltf.
    pub fn buffer(&self, index: usize) -> Result<&[u8]> {
        self.buffers
            .get(index)
            .map(Vec::as_slice)
            .ok_or_else(|| invalid_data(format!("buffers[{index}] does not exist.")))
    }

    pub fn count(&self, collection: &str) -> usize {
        match self.root.get(collection) {
            Some(Json::Array(items)) => items.len(),
            _ => 0,
        }
    }

    pub fn items(&self, collection: &str) -> &[Json] {
        match self.root.get(collection) {
            Some(Json::Array(items)) => items,
            _ => &[],
        }
    }

    // The one entry an index or a name chooses, or the only one when neither is given.
    pub(crate) fn select(
        &self,
        collection: &str,
        singular: &str,
        index: Option<usize>,
        name: Option<&str>,
    ) -> Result<usize> {
        let count = self.count(collection);
        if let Some(index) = index {
            return if index < count {
                Ok(index)
            } else {
                Err(invalid_argument(format!(
                    "{singular} {index} does not exist; the file has {count}."
                )))
            };
        }
        let entries = self.items(collection);
        if let Some(name) = name {
            let matches: Vec<usize> = (0..count)
                .filter(|&candidate| name_of(&entries[candidate]) == name)
                .collect();
            return match matches.as_slice() {
                [only] => Ok(*only),
                _ => Err(invalid_argument(format!(
                    "{} {collection} are named '{name}'.",
                    matches.len()
                ))),
            };
        }
        match count {
            1 => Ok(0),
            0 => Err(invalid_data(format!("The file has no {collection}."))),
            _ => {
                let listed = entries
                    .iter()
                    .enumerate()
                    .map(|(candidate, entry)| format!("{candidate}: '{}'", name_of(entry)))
                    .collect::<Vec<_>>()
                    .join(", ");
                Err(invalid_argument(format!(
                    "The file has {count} {collection} ({listed}); choose one by index or name."
                )))
            }
        }
    }

    pub fn item(&self, collection: &str, index: usize) -> Result<&Json> {
        self.items(collection)
            .get(index)
            .ok_or_else(|| invalid_data(format!("{collection}[{index}] does not exist.")))
    }

    pub fn accessor_count(&self, accessor: usize) -> Result<usize> {
        required_index(self.item("accessors", accessor)?, "count")
    }

    pub fn accessor_components(&self, accessor: usize) -> Result<usize> {
        components_of(self.item("accessors", accessor)?.get("type"))
    }

    // Normalized integers are scaled as the glTF specification says, others converted as they are.
    pub fn read_floats(&self, accessor: usize) -> Result<Vec<f32>> {
        self.read_floats_at(accessor, None)
    }

    // Only the named elements are read, and None means all of them.
    pub(crate) fn read_floats_at(
        &self,
        accessor: usize,
        elements: Option<&[usize]>,
    ) -> Result<Vec<f32>> {
        let description = self.item("accessors", accessor)?;
        let kind = required_integer(description, "componentType")?;
        let normalized = matches!(description.get("normalized"), Some(Json::Bool(true)));
        self.read_components(accessor, description, elements, |bytes, offset| {
            read_float(bytes, offset, kind, normalized)
        })
    }

    // Unsigned integer components (indices, joints), refusing floats.
    pub fn read_unsigned(&self, accessor: usize) -> Result<Vec<u32>> {
        self.read_unsigned_at(accessor, None)
    }

    pub(crate) fn read_unsigned_at(
        &self,
        accessor: usize,
        elements: Option<&[usize]>,
    ) -> Result<Vec<u32>> {
        let description = self.item("accessors", accessor)?;
        let kind = required_integer(description, "componentType")?;
        if !is_unsigned(kind) {
            return Err(invalid_data(format!(
                "Accessor {accessor} has component type {kind}, expected an unsigned integer."
            )));
        }
        self.read_components(accessor, description, elements, |bytes, offset| {
            read_unsigned(bytes, offset, kind)
        })
    }

    fn read_components<T: Copy + Default>(
        &self,
        accessor: usize,
        description: &Json,
        picked: Option<&[usize]>,
        read: impl Fn(&[u8], usize) -> Result<T>,
    ) -> Result<Vec<T>> {
        let count = required_index(description, "count")?;
        let components = components_of(description.get("type"))?;
        let kind = required_integer(description, "componentType")?;
        let component_size = size_of_component(kind)?;
        let total = count
            .checked_mul(components)
            .filter(|&total| total <= MAXIMUM_COMPONENTS)
            .ok_or_else(|| invalid_data(format!("Accessor count {count} is out of range.")))?;
        let element_size = components * component_size;
        let mut source = None;
        if let Some(view) = optional_index(description, "bufferView")? {
            let accessor_offset = optional_index(description, "byteOffset")?.unwrap_or(0);
            let (bytes, start, stride, length) = self.view(view, element_size)?;
            let end = match count {
                0 => Some(0),
                _ => (count - 1)
                    .checked_mul(stride)
                    .and_then(|span| span.checked_add(accessor_offset + element_size)),
            };
            if end.is_none_or(|end| end > length) {
                return Err(invalid_data(format!(
                    "An accessor of {count} elements reads past the end of buffer view {view}."
                )));
            }
            source = Some((bytes, start + accessor_offset, stride));
        }
        let rows = picked.map_or(count, <[usize]>::len);
        let held = if picked.is_some() {
            rows * components
        } else {
            total
        };
        let mut values = Vec::new();
        values.try_reserve_exact(held).map_err(|_| {
            invalid_data(format!(
                "An accessor of {held} components cannot be held in memory."
            ))
        })?;
        values.resize(held, T::default());
        if let Some((bytes, start, stride)) = source {
            for row in 0..rows {
                let element = picked.map_or(row, |elements| elements[row]);
                for component in 0..components {
                    values[row * components + component] =
                        read(bytes, start + element * stride + component * component_size)?;
                }
            }
        }
        if let Some(sparse) = description.get("sparse") {
            self.apply_sparse(
                accessor,
                sparse,
                count,
                picked,
                &mut values,
                components,
                component_size,
                &read,
            )?;
        }
        Ok(values)
    }

    #[allow(clippy::too_many_arguments)]
    fn apply_sparse<T>(
        &self,
        accessor: usize,
        sparse: &Json,
        elements: usize,
        picked: Option<&[usize]>,
        values: &mut [T],
        components: usize,
        component_size: usize,
        read: &impl Fn(&[u8], usize) -> Result<T>,
    ) -> Result<()> {
        let count = required_index(sparse, "count")?;
        if count > elements {
            return Err(invalid_data(format!(
                "A sparse accessor replaces {count} of its {elements} elements."
            )));
        }
        let indices = sparse
            .get("indices")
            .ok_or_else(|| invalid_data("A sparse accessor has no indices."))?;
        let index_kind = required_integer(indices, "componentType")?;
        let index_size = size_of_component(index_kind)?;
        let (index_bytes, index_start) = self.sparse_start(indices, index_size, count)?;
        let sparse_values = sparse
            .get("values")
            .ok_or_else(|| invalid_data("A sparse accessor has no values."))?;
        let (value_bytes, value_start) =
            self.sparse_start(sparse_values, components * component_size, count)?;
        let named = |entry: usize| {
            let element =
                read_unsigned(index_bytes, index_start + entry * index_size, index_kind)? as usize;
            if element >= elements {
                return Err(invalid_data(format!(
                    "A sparse accessor names element {element} of {elements}."
                )));
            }
            Ok(element)
        };
        let mut replace = |row: usize, entry: usize| -> Result<()> {
            for component in 0..components {
                values[row * components + component] = read(
                    value_bytes,
                    value_start + (entry * components + component) * component_size,
                )?;
            }
            Ok(())
        };
        let Some(picked) = picked else {
            for entry in 0..count {
                replace(named(entry)?, entry)?;
            }
            return Ok(());
        };
        // Each entry as element and then position, sorted, so the last entry naming an element wins.
        let kept = self.sparse_entries.lock().unwrap().get(&accessor).cloned();
        let sorted = match kept {
            Some(sorted) => sorted,
            None => {
                let mut packed = (0..count)
                    .map(|entry| Ok((named(entry)? as u64) << 32 | entry as u64))
                    .collect::<Result<Vec<u64>>>()?;
                packed.sort_unstable();
                let packed = Arc::new(packed);
                self.sparse_entries
                    .lock()
                    .unwrap()
                    .insert(accessor, Arc::clone(&packed));
                packed
            }
        };
        for (row, &element) in picked.iter().enumerate() {
            let after =
                sorted.partition_point(|&key| key <= (element as u64) << 32 | u64::from(u32::MAX));
            if after > 0 && (sorted[after - 1] >> 32) as usize == element {
                replace(row, sorted[after - 1] as u32 as usize)?;
            }
        }
        Ok(())
    }

    // The buffer and start of tightly packed sparse data, checked to lie inside its buffer view.
    fn sparse_start(
        &self,
        part: &Json,
        element_size: usize,
        count: usize,
    ) -> Result<(&[u8], usize)> {
        let view = required_index(part, "bufferView")?;
        let (bytes, start, _, length) = self.view(view, element_size)?;
        let offset = optional_index(part, "byteOffset")?.unwrap_or(0);
        if count
            .checked_mul(element_size)
            .and_then(|size| size.checked_add(offset))
            .is_none_or(|end| end > length)
        {
            return Err(invalid_data(format!(
                "Sparse data of {count} elements reads past the end of buffer view {view}."
            )));
        }
        Ok((bytes, start + offset))
    }

    // The view's buffer, start, stride and length, after checking the view lies inside its buffer.
    fn view(
        &self,
        index: usize,
        packed_element_size: usize,
    ) -> Result<(&[u8], usize, usize, usize)> {
        let view = self.item("bufferViews", index)?;
        let buffer = required_index(view, "buffer")?;
        let bytes = self.buffers.get(buffer).ok_or_else(|| {
            invalid_data(format!(
                "Buffer view {index} names buffer {buffer}, which does not exist."
            ))
        })?;
        let start = optional_index(view, "byteOffset")?.unwrap_or(0);
        let length = required_index(view, "byteLength")?;
        if start
            .checked_add(length)
            .is_none_or(|end| end > bytes.len())
        {
            return Err(invalid_data(format!(
                "Buffer view {index} runs past the end of buffer {buffer}."
            )));
        }
        let stride = optional_index(view, "byteStride")?.unwrap_or(packed_element_size);
        if stride < packed_element_size {
            return Err(invalid_data(format!(
                "Buffer view {index} has a stride of {stride} bytes, under the {packed_element_size} of one element."
            )));
        }
        Ok((bytes, start, stride, length))
    }
}

pub(crate) fn integer_of(value: &Json, key: &str) -> Result<i64> {
    match value {
        Json::Number(text) => text
            .parse::<i64>()
            .ok()
            .or_else(|| {
                text.parse::<f64>()
                    .ok()
                    .filter(|value| value.fract() == 0.0 && value.abs() < 9.0e15)
                    .map(|value| value as i64)
            })
            .ok_or_else(|| invalid_data(format!("'{key}' is {text}, not an integer."))),
        other => Err(invalid_data(format!(
            "'{key}' is a {}, not a number.",
            other.kind_name()
        ))),
    }
}

pub(crate) fn optional_integer(object: &Json, key: &str) -> Result<Option<i64>> {
    object
        .get(key)
        .map(|value| integer_of(value, key))
        .transpose()
}

pub(crate) fn required_integer(object: &Json, key: &str) -> Result<i64> {
    optional_integer(object, key)?.ok_or_else(|| invalid_data(format!("'{key}' is missing.")))
}

pub(crate) fn optional_index(object: &Json, key: &str) -> Result<Option<usize>> {
    optional_integer(object, key)?
        .map(|value| {
            usize::try_from(value)
                .map_err(|_| invalid_data(format!("'{key}' is {value}, not an index.")))
        })
        .transpose()
}

pub(crate) fn required_index(object: &Json, key: &str) -> Result<usize> {
    optional_index(object, key)?.ok_or_else(|| invalid_data(format!("'{key}' is missing.")))
}

fn is_unsigned(kind: i64) -> bool {
    matches!(
        kind,
        component_type::UNSIGNED_BYTE
            | component_type::UNSIGNED_SHORT
            | component_type::UNSIGNED_INT
    )
}

fn size_of_component(kind: i64) -> Result<usize> {
    component_type::size(kind)
        .ok_or_else(|| invalid_data(format!("Unknown accessor component type {kind}.")))
}

fn components_of(accessor_type: Option<&Json>) -> Result<usize> {
    match accessor_type.and_then(Json::as_str) {
        Some("SCALAR") => Ok(1),
        Some("VEC2") => Ok(2),
        Some("VEC3") => Ok(3),
        Some("VEC4") => Ok(4),
        Some("MAT4") => Ok(16),
        other => Err(not_supported(format!(
            "Accessor type {} is not read.",
            other.unwrap_or("")
        ))),
    }
}

fn bytes_at<const N: usize>(bytes: &[u8], offset: usize) -> Result<[u8; N]> {
    offset
        .checked_add(N)
        .and_then(|end| bytes.get(offset..end))
        .map(|slice| slice.try_into().expect("slice has N bytes"))
        .ok_or_else(|| invalid_data("An accessor reaches past the end of its buffer."))
}

pub(crate) fn name_of(element: &Json) -> &str {
    element.get("name").and_then(Json::as_str).unwrap_or("")
}

fn read_u32(bytes: &[u8], offset: usize) -> Result<u32> {
    Ok(u32::from_le_bytes(bytes_at(bytes, offset)?))
}

fn read_float(bytes: &[u8], offset: usize, kind: i64, normalized: bool) -> Result<f32> {
    Ok(match kind {
        component_type::FLOAT => f32::from_le_bytes(bytes_at(bytes, offset)?),
        component_type::UNSIGNED_BYTE => {
            let value = f32::from(bytes_at::<1>(bytes, offset)?[0]);
            if normalized {
                value / 255.0
            } else {
                value
            }
        }
        component_type::BYTE => {
            let value = f32::from(i8::from_le_bytes(bytes_at(bytes, offset)?));
            if normalized {
                (value / 127.0).max(-1.0)
            } else {
                value
            }
        }
        component_type::UNSIGNED_SHORT => {
            let value = f32::from(u16::from_le_bytes(bytes_at(bytes, offset)?));
            if normalized {
                value / 65535.0
            } else {
                value
            }
        }
        component_type::SHORT => {
            let value = f32::from(i16::from_le_bytes(bytes_at(bytes, offset)?));
            if normalized {
                (value / 32767.0).max(-1.0)
            } else {
                value
            }
        }
        component_type::UNSIGNED_INT => read_u32(bytes, offset)? as f32,
        _ => {
            return Err(invalid_data(format!(
                "Unknown accessor component type {kind}."
            )))
        }
    })
}

fn read_unsigned(bytes: &[u8], offset: usize, kind: i64) -> Result<u32> {
    match kind {
        component_type::UNSIGNED_BYTE => Ok(u32::from(bytes_at::<1>(bytes, offset)?[0])),
        component_type::UNSIGNED_SHORT => {
            Ok(u32::from(u16::from_le_bytes(bytes_at(bytes, offset)?)))
        }
        component_type::UNSIGNED_INT => read_u32(bytes, offset),
        _ => Err(invalid_data(format!(
            "Component type {kind} is not an unsigned integer."
        ))),
    }
}

fn split_glb(bytes: &[u8]) -> Result<(&[u8], Option<&[u8]>)> {
    let version = read_u32(bytes, 4).map_err(|_| invalid_data("The GLB header is cut short."))?;
    if version != 2 {
        return Err(not_supported(format!(
            "GLB version {version}; only 2 is read."
        )));
    }
    let length = (read_u32(bytes, 8)? as usize).min(bytes.len());
    let (mut json, mut binary) = (None, None);
    let mut position = 12;
    while position + 8 <= length {
        let chunk_length = read_u32(bytes, position)? as usize;
        let chunk_type = read_u32(bytes, position + 4)?;
        let chunk = (position + 8)
            .checked_add(chunk_length)
            .filter(|&end| end <= length)
            .and_then(|end| bytes.get(position + 8..end))
            .ok_or_else(|| invalid_data("A GLB chunk reaches past the end of the file."))?;
        let end = position + 8 + chunk_length;
        if chunk_type == JSON_CHUNK && json.is_none() {
            json = Some(chunk);
        } else if chunk_type == BINARY_CHUNK && binary.is_none() {
            binary = Some(chunk);
        }
        position = end;
    }
    Ok((
        json.ok_or_else(|| invalid_data("GLB has no JSON chunk."))?,
        binary,
    ))
}

fn require_version(root: &Json) -> Result<()> {
    let version = root.get("asset").and_then(|asset| asset.get("version"));
    match version.and_then(Json::as_str) {
        Some(version) if version.split('.').next() == Some("1") => Err(not_supported(format!(
            "glTF version {version}; only 2 is read."
        ))),
        _ => Ok(()),
    }
}

// For an integer the loader leaves unread, as only the import check reads it.
pub(crate) fn index_at(value: &Json, path: &str) -> Result<usize> {
    require_member(value, &[], path)?;
    let number = integer_of(value, path)?;
    usize::try_from(number).map_err(|_| invalid_data(format!("{path} is {number}, not an index.")))
}

// Every member read as an integer, where * stands for each entry of an array or object.
const INTEGER_MEMBERS: [&str; 32] = [
    "scenes.*.nodes.*",
    "nodes.*.mesh",
    "nodes.*.skin",
    "nodes.*.children.*",
    "skins.*.inverseBindMatrices",
    "skins.*.skeleton",
    "skins.*.joints.*",
    "buffers.*.byteLength",
    "bufferViews.*.buffer",
    "bufferViews.*.byteOffset",
    "bufferViews.*.byteLength",
    "bufferViews.*.byteStride",
    "accessors.*.bufferView",
    "accessors.*.byteOffset",
    "accessors.*.componentType",
    "accessors.*.count",
    "accessors.*.sparse.count",
    "accessors.*.sparse.indices.bufferView",
    "accessors.*.sparse.indices.byteOffset",
    "accessors.*.sparse.indices.componentType",
    "accessors.*.sparse.values.bufferView",
    "accessors.*.sparse.values.byteOffset",
    "meshes.*.primitives.*.indices",
    "meshes.*.primitives.*.material",
    "meshes.*.primitives.*.mode",
    "meshes.*.primitives.*.attributes.*",
    "meshes.*.primitives.*.targets.*.*",
    "animations.*.channels.*.sampler",
    "animations.*.channels.*.target.node",
    "animations.*.samplers.*.input",
    "animations.*.samplers.*.output",
    "images.*.bufferView",
];

fn require_integers(root: &Json) -> Result<()> {
    INTEGER_MEMBERS.iter().try_for_each(|member| {
        let parts: Vec<&str> = member.split('.').collect();
        require_member(root, &parts, "")
    })
}

fn require_member(value: &Json, parts: &[&str], path: &str) -> Result<()> {
    let Some((&part, rest)) = parts.split_first() else {
        return match value {
            Json::Number(text)
                if text.parse::<f64>().is_ok_and(|number| {
                    number.fract() == 0.0
                        && number >= f64::from(i32::MIN)
                        && number <= f64::from(i32::MAX)
                }) =>
            {
                Ok(())
            }
            Json::Number(text) => Err(invalid_data(format!(
                "{path} is {text}, not a 32-bit integer."
            ))),
            other => Err(invalid_data(format!(
                "{path} is a {}, not a 32-bit integer.",
                other.kind_name()
            ))),
        };
    };
    match value {
        Json::Array(items) if part == "*" => items
            .iter()
            .enumerate()
            .try_for_each(|(index, item)| require_member(item, rest, &format!("{path}[{index}]"))),
        Json::Object(entries) => entries
            .iter()
            .filter(|(name, _)| part == "*" || name == part)
            .try_for_each(|(name, item)| {
                let dot = if path.is_empty() { "" } else { "." };
                require_member(item, rest, &format!("{path}{dot}{name}"))
            }),
        _ => Ok(()),
    }
}

fn require_readable(root: &Json) -> Result<()> {
    let Some(Json::Array(required)) = root.get("extensionsRequired") else {
        return Ok(());
    };
    let unreadable: Vec<&str> = required
        .iter()
        .map(|name| name.as_str().unwrap_or(""))
        .filter(|name| !READABLE_EXTENSIONS.contains(name))
        .collect();
    if unreadable.is_empty() {
        return Ok(());
    }
    Err(not_supported(format!(
        "The file requires glTF extensions this library does not read: {}.",
        unreadable.join(", ")
    )))
}

fn load_buffers(
    root: &Json,
    glb_binary: Option<&[u8]>,
    base_directory: Option<&Path>,
) -> Result<Vec<Vec<u8>>> {
    let Some(Json::Array(buffers)) = root.get("buffers") else {
        return Ok(Vec::new());
    };
    buffers
        .iter()
        .enumerate()
        .map(
            |(index, buffer)| match (buffer.get("uri").and_then(Json::as_str), glb_binary) {
                (Some(uri), _) => load_uri(uri, base_directory),
                (None, Some(binary)) if index == 0 => Ok(binary.to_vec()),
                _ => Err(invalid_data(format!(
                    "Buffer {index} has no uri and no GLB binary chunk."
                ))),
            },
        )
        .collect()
}

fn load_uri(uri: &str, base_directory: Option<&Path>) -> Result<Vec<u8>> {
    if uri.starts_with("data:") {
        let marker = uri
            .find(BASE64_MARKER)
            .ok_or_else(|| not_supported("A data URI buffer that is not base64."))?;
        return crate::base64::decode(&uri[marker + BASE64_MARKER.len()..]).map_err(|error| {
            invalid_data(format!("A data URI buffer is not valid base64: {error}"))
        });
    }
    let directory = base_directory.ok_or_else(|| {
        invalid_data(format!(
            "Buffer '{uri}' is a separate file, and no folder was given to find it in."
        ))
    })?;
    Ok(std::fs::read(directory.join(percent_decoded(uri)))?)
}

// Uri.UnescapeDataString: %XX sequences become the bytes they name, read as UTF-8.
fn percent_decoded(uri: &str) -> String {
    let bytes = uri.as_bytes();
    let mut decoded = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        let escaped = (bytes[index] == b'%')
            .then(|| bytes.get(index + 1..index + 3))
            .flatten()
            .and_then(|hex| std::str::from_utf8(hex).ok())
            .and_then(|hex| u8::from_str_radix(hex, 16).ok());
        match escaped {
            Some(byte) => {
                decoded.push(byte);
                index += 3;
            }
            None => {
                decoded.push(bytes[index]);
                index += 1;
            }
        }
    }
    String::from_utf8_lossy(&decoded).into_owned()
}
