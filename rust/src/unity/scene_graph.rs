//! A scene or prefab's hierarchy as the editor shows it, with prefab instances expanded.

use std::collections::{HashMap, HashSet};
use std::rc::Rc;

use crate::ordered_map::OrderedMap;

use super::documents::{UnityDocument, UnityReference};
use super::project::UnityProject;
use super::yaml::YamlNode;
use crate::error::{invalid_data, Error, Result};

pub const GAME_OBJECT_CLASS: i32 = 1;
pub const PREFAB_INSTANCE_CLASS: i32 = 1001;
pub const SCENE_ROOTS_CLASS: i32 = 1_660_057_539;
/// An override past this index or size is stale, so a crafted file cannot force a huge allocation.
pub const MAXIMUM_ARRAY_LENGTH: usize = 1 << 24;
const TRANSFORM_TYPES: [&str; 2] = ["Transform", "RectTransform"];
/// Unity before 2018.3 named the prefab fields differently, and the editor renames them on upgrade.
const LEGACY_FIELD_NAMES: [(&str, &str); 3] = [
    ("m_PrefabParentObject", "m_CorrespondingSourceObject"),
    ("m_PrefabInternal", "m_PrefabInstance"),
    ("m_ParentPrefab", "m_SourcePrefab"),
];
const SELF_INSTANTIATION: &str = "instantiates itself";

/// The address Unity gives an object of a prefab instance inside the file that holds the instance.
pub fn nested_address(instance: i64, source_file_id: i64) -> i64 {
    (instance ^ source_file_id) & i64::MAX
}

/// The defining asset and fileID, and the prefab instances it came through, outermost first.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityOrigin {
    pub asset_path: String,
    pub file_id: i64,
    pub instance_chain: Vec<i64>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnitySceneComponent {
    pub address: i64,
    pub class_id: i32,
    pub type_name: String,
    pub fields: YamlNode,
    pub origin: UnityOrigin,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityModelObjectReference {
    pub instance: i64,
    pub model_guid: String,
    pub file_id: i64,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityOverride {
    pub target: UnityReference,
    pub property_path: String,
    pub value: String,
    pub object_reference: Option<UnityReference>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityModelInstance {
    pub address: i64,
    pub model_guid: String,
    pub model_path: Option<String>,
    pub parent: Option<i64>,
    pub parent_in_model: Option<UnityModelObjectReference>,
    pub overrides: Vec<UnityOverride>,
    pub removed_objects: Vec<i64>,
    pub origin: UnityOrigin,
}

/// An override whose target or property path no longer exists, which the editor keeps and ignores.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityStaleOverride {
    pub instance: i64,
    pub change: UnityOverride,
    pub reason: String,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityUnresolvedInstance {
    pub instance: i64,
    pub source_guid: Option<String>,
    pub source_path: Option<String>,
    pub reason: String,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnitySceneObject {
    pub address: i64,
    pub name: String,
    pub active: bool,
    pub layer: String,
    pub tag: String,
    pub game_object: UnitySceneComponent,
    pub parent: Option<i64>,
    pub parent_in_model: Option<UnityModelObjectReference>,
    pub children: Vec<i64>,
    pub transform: Option<UnitySceneComponent>,
    pub components: Vec<UnitySceneComponent>,
}

#[derive(Clone, Default)]
struct Expansion {
    documents: Vec<UnitySceneComponent>,
    model_objects: OrderedMap<i64, UnityModelObjectReference>,
    model_instances: Vec<UnityModelInstance>,
    stale: Vec<UnityStaleOverride>,
    unresolved: Vec<UnityUnresolvedInstance>,
}

pub struct UnitySceneGraph {
    pub asset_path: String,
    pub objects: OrderedMap<i64, UnitySceneObject>,
    pub roots: Vec<i64>,
    /// Documents that belong to no GameObject: scene settings, scriptable objects, SceneRoots.
    pub other_documents: Vec<UnitySceneComponent>,
    pub model_instances: Vec<UnityModelInstance>,
    /// Components added onto an object of a model, which the library cannot place on a node yet.
    pub components_on_model_objects: Vec<(UnityModelObjectReference, UnitySceneComponent)>,
    pub stale_overrides: Vec<UnityStaleOverride>,
    pub unresolved: Vec<UnityUnresolvedInstance>,
}

fn text_or(node: Option<&YamlNode>, default: &str) -> String {
    node.and_then(YamlNode::text).unwrap_or(default).to_owned()
}

fn reference_id(node: Option<&YamlNode>) -> i64 {
    UnityReference::of(node).map_or(0, |reference| reference.file_id)
}

fn is_transform(type_name: &str) -> bool {
    TRANSFORM_TYPES.contains(&type_name)
}

impl UnitySceneGraph {
    fn build(asset_path: String, expansion: Expansion) -> UnitySceneGraph {
        let mut objects: OrderedMap<i64, UnitySceneObject> = OrderedMap::new();
        let mut others = Vec::new();
        let mut on_models = Vec::new();
        for document in &expansion.documents {
            if document.class_id != GAME_OBJECT_CLASS {
                continue;
            }
            let fields = &document.fields;
            objects.insert(
                document.address,
                UnitySceneObject {
                    address: document.address,
                    name: text_or(fields.get("m_Name"), ""),
                    active: text_or(fields.get("m_IsActive"), "1") == "1",
                    layer: text_or(fields.get("m_Layer"), "0"),
                    tag: text_or(fields.get("m_TagString"), "Untagged"),
                    game_object: document.clone(),
                    parent: None,
                    parent_in_model: None,
                    children: Vec::new(),
                    transform: None,
                    components: Vec::new(),
                },
            );
        }
        let mut owned: HashMap<i64, Vec<UnitySceneComponent>> = HashMap::new();
        for document in expansion.documents {
            if document.class_id == GAME_OBJECT_CLASS {
                continue;
            }
            match UnityReference::of(document.fields.get("m_GameObject")) {
                Some(owner) if !owner.is_null() && objects.contains_key(&owner.file_id) => {
                    owned.entry(owner.file_id).or_default().push(document);
                }
                Some(owner)
                    if !owner.is_null() && expansion.model_objects.contains_key(&owner.file_id) =>
                {
                    on_models.push((
                        expansion.model_objects.get(&owner.file_id).unwrap().clone(),
                        document,
                    ));
                }
                _ => others.push(document),
            }
        }
        for scene_object in objects.values_mut() {
            let mut components = owned.remove(&scene_object.address).unwrap_or_default();
            let order: Vec<i64> = scene_object
                .game_object
                .fields
                .get("m_Component")
                .and_then(YamlNode::items)
                .map(|items| {
                    items
                        .iter()
                        .map(|item| reference_id(item.get("component")))
                        .collect()
                })
                .unwrap_or_default();
            components.sort_by_key(|component| {
                order
                    .iter()
                    .position(|&address| address == component.address)
                    .unwrap_or(usize::MAX)
            });
            scene_object.transform = components
                .iter()
                .find(|component| is_transform(&component.type_name))
                .cloned();
            scene_object.components = components;
        }
        let owner_of_transform: HashMap<i64, i64> = objects
            .values()
            .filter_map(|scene_object| {
                scene_object
                    .transform
                    .as_ref()
                    .map(|transform| (transform.address, scene_object.address))
            })
            .collect();
        let mut roots = Vec::new();
        for scene_object in objects.values_mut() {
            let father = scene_object.transform.as_ref().map_or(0, |transform| {
                reference_id(transform.fields.get("m_Father"))
            });
            if father == 0 {
                roots.push(scene_object.address);
            } else if let Some(&parent) = owner_of_transform.get(&father) {
                scene_object.parent = Some(parent);
            } else if let Some(model_object) = expansion.model_objects.get(&father) {
                scene_object.parent_in_model = Some(model_object.clone());
            } else {
                roots.push(scene_object.address);
            }
        }
        let parents: Vec<(i64, Option<i64>)> = objects
            .values()
            .map(|scene_object| (scene_object.address, scene_object.parent))
            .collect();
        for parent in objects.values_mut() {
            let listed: Vec<i64> = parent
                .transform
                .as_ref()
                .and_then(|transform| transform.fields.get("m_Children"))
                .and_then(YamlNode::items)
                .map(|items| {
                    items
                        .iter()
                        .filter_map(|item| {
                            owner_of_transform.get(&reference_id(Some(item))).copied()
                        })
                        .collect()
                })
                .unwrap_or_default();
            let actual: Vec<i64> = parents
                .iter()
                .filter(|(_, child_parent)| *child_parent == Some(parent.address))
                .map(|(child, _)| *child)
                .collect();
            for child in listed {
                if actual.contains(&child) && !parent.children.contains(&child) {
                    parent.children.push(child);
                }
            }
            for child in actual {
                if !parent.children.contains(&child) {
                    parent.children.push(child);
                }
            }
        }
        let roots = order_roots(roots, &others, &owner_of_transform);
        UnitySceneGraph {
            asset_path,
            objects,
            roots,
            other_documents: others,
            model_instances: expansion.model_instances,
            components_on_model_objects: on_models,
            stale_overrides: expansion.stale,
            unresolved: expansion.unresolved,
        }
    }

    pub fn resolve(project: &UnityProject, guid: &str) -> Result<UnitySceneGraph> {
        let Some(path) = project.path_of(guid) else {
            return Err(invalid_data(format!(
                "The project has no asset with the GUID {guid}."
            )));
        };
        let mut resolver = Resolver {
            project,
            expanded: HashMap::new(),
        };
        let expansion = resolver.expand(guid, &[])?;
        Ok(UnitySceneGraph::build(
            path.to_owned(),
            (*expansion).clone(),
        ))
    }

    pub fn resolve_path(project: &UnityProject, asset_path: &str) -> Result<UnitySceneGraph> {
        let Some(guid) = project.guid_at(asset_path) else {
            return Err(invalid_data(format!(
                "The project has no asset at '{asset_path}'."
            )));
        };
        UnitySceneGraph::resolve(project, guid)
    }
}

/// A scene listing its roots (SceneRoots, Unity 2022.2 and later) keeps that order.
fn order_roots(
    roots: Vec<i64>,
    others: &[UnitySceneComponent],
    owner_of_transform: &HashMap<i64, i64>,
) -> Vec<i64> {
    let listed = others
        .iter()
        .find(|document| document.class_id == SCENE_ROOTS_CLASS)
        .and_then(|document| document.fields.get("m_Roots"))
        .and_then(YamlNode::items);
    let Some(listed) = listed else {
        return roots;
    };
    let order: Vec<i64> = listed
        .iter()
        .filter_map(|item| owner_of_transform.get(&reference_id(Some(item))).copied())
        .collect();
    let mut ordered: Vec<i64> = order
        .iter()
        .copied()
        .filter(|root| roots.contains(root))
        .collect();
    ordered.extend(roots.iter().copied().filter(|root| !order.contains(root)));
    ordered
}

fn field<'n>(fields: &'n YamlNode, name: &str) -> Option<&'n YamlNode> {
    fields.get(name).or_else(|| {
        LEGACY_FIELD_NAMES
            .iter()
            .find(|(_, current)| *current == name)
            .and_then(|(legacy, _)| fields.get(legacy))
    })
}

fn renamed(fields: &YamlNode) -> YamlNode {
    match fields {
        YamlNode::Mapping(entries) => YamlNode::Mapping(
            entries
                .iter()
                .map(|(key, value)| {
                    let name = LEGACY_FIELD_NAMES
                        .iter()
                        .find(|(legacy, _)| legacy == key)
                        .map_or(key.as_str(), |(_, current)| current);
                    (name.to_owned(), value.clone())
                })
                .collect(),
        ),
        _ => fields.clone(),
    }
}

/// Files before 2018.3 hold one class 1001 document for the prefab itself (m_IsPrefabParent: 1).
fn is_own_prefab_document(document: &UnityDocument) -> bool {
    document.class_id == PREFAB_INSTANCE_CLASS
        && document
            .fields
            .get("m_IsPrefabParent")
            .and_then(YamlNode::text)
            == Some("1")
}

fn is_prefab_instance(document: &UnityDocument) -> bool {
    document.class_id == PREFAB_INSTANCE_CLASS && !is_own_prefab_document(document)
}

fn references(node: Option<&YamlNode>) -> Vec<UnityReference> {
    node.and_then(YamlNode::items)
        .map(|items| {
            items
                .iter()
                .filter_map(|item| UnityReference::of(Some(item)))
                .filter(|reference| !reference.is_null())
                .collect()
        })
        .unwrap_or_default()
}

fn local_reference(entries: &[(String, YamlNode)], node: &YamlNode) -> Option<i64> {
    node.get("fileID")?.text()?;
    let reference = UnityReference::of(Some(node))?;
    if node
        .get("guid")
        .and_then(YamlNode::text)
        .is_some_and(|guid| !guid.is_empty())
    {
        return None;
    }
    if !entries
        .iter()
        .all(|(key, _)| matches!(key.as_str(), "fileID" | "guid" | "type"))
    {
        return None;
    }
    Some(reference.file_id)
}

/// References into other assets stay as they are.
fn remap(node: &YamlNode, address: &dyn Fn(i64) -> i64) -> YamlNode {
    match node {
        YamlNode::Mapping(entries) => match local_reference(entries, node) {
            Some(file_id) if file_id != 0 => YamlNode::Mapping(
                entries
                    .iter()
                    .map(|(key, value)| {
                        if key == "fileID" {
                            (key.clone(), YamlNode::Scalar(address(file_id).to_string()))
                        } else {
                            (key.clone(), value.clone())
                        }
                    })
                    .collect(),
            ),
            _ => YamlNode::Mapping(
                entries
                    .iter()
                    .map(|(key, value)| (key.clone(), remap(value, address)))
                    .collect(),
            ),
        },
        YamlNode::Sequence(items) => {
            YamlNode::Sequence(items.iter().map(|item| remap(item, address)).collect())
        }
        YamlNode::Scalar(_) => node.clone(),
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum PathStep {
    Key(String),
    /// `Array.data[n]`, its digits as written.
    Index(String),
    /// `Array.size`.
    Size,
}

fn array_element(part: &str) -> Option<&str> {
    let digits = part.strip_prefix("data[")?.strip_suffix(']')?;
    (!digits.is_empty() && digits.bytes().all(|byte| byte.is_ascii_digit())).then_some(digits)
}

pub fn steps(path: &str) -> Vec<PathStep> {
    let parts: Vec<&str> = path.split('.').collect();
    let mut result = Vec::new();
    let mut position = 0;
    while position < parts.len() {
        if parts[position] == "Array" && position + 1 < parts.len() {
            if let Some(digits) = array_element(parts[position + 1]) {
                result.push(PathStep::Index(digits.to_owned()));
                position += 2;
                continue;
            }
            if parts[position + 1] == "size" {
                result.push(PathStep::Size);
                position += 2;
                continue;
            }
        }
        result.push(PathStep::Key(parts[position].to_owned()));
        position += 1;
    }
    result
}

/// The count ASCII digits name, or None when it is past what any array here may hold.
fn count(digits: &str) -> Option<usize> {
    let significant = digits.trim_start_matches('0');
    if significant.len() > MAXIMUM_ARRAY_LENGTH.to_string().len() {
        return None;
    }
    Some(significant.parse().unwrap_or(0))
}

fn get<'n>(node: &'n YamlNode, steps: &[PathStep]) -> Option<&'n YamlNode> {
    let mut node = node;
    for step in steps {
        node = match (step, node) {
            (PathStep::Key(name), YamlNode::Mapping(_)) => node.get(name)?,
            (PathStep::Index(digits), YamlNode::Sequence(items)) => items.get(count(digits)?)?,
            _ => return None,
        };
    }
    Some(node)
}

/// None when the path runs through a value of the wrong kind.
pub fn set_path(node: &YamlNode, steps: &[PathStep], value: &YamlNode) -> Option<YamlNode> {
    let Some((step, rest)) = steps.split_first() else {
        return Some(value.clone());
    };
    let empty = node.is_empty_scalar();
    match step {
        PathStep::Size => {
            let size_text = value.text()?;
            if !rest.is_empty()
                || size_text.is_empty()
                || !size_text.bytes().all(|byte| byte.is_ascii_digit())
            {
                return None;
            }
            let size = count(size_text).filter(|&size| size <= i32::MAX as usize)?;
            match node {
                YamlNode::Sequence(items) => {
                    let mut items: Vec<YamlNode> = items.iter().take(size).cloned().collect();
                    items.resize(size, YamlNode::empty());
                    Some(YamlNode::Sequence(items))
                }
                _ if empty => Some(YamlNode::Sequence(vec![YamlNode::empty(); size])),
                _ => None,
            }
        }
        PathStep::Index(digits) => {
            if !matches!(node, YamlNode::Sequence(_)) && !empty {
                return None;
            }
            let index = count(digits)?;
            let mut items = match node {
                YamlNode::Sequence(items) => items.clone(),
                _ => Vec::new(),
            };
            if items.len() <= index {
                items.resize(index + 1, YamlNode::empty());
            }
            items[index] = set_path(&items[index], rest, value)?;
            Some(YamlNode::Sequence(items))
        }
        PathStep::Key(name) => {
            if !matches!(node, YamlNode::Mapping(_)) && !empty {
                return None;
            }
            let mut entries = match node {
                YamlNode::Mapping(entries) => entries.clone(),
                _ => Vec::new(),
            };
            let position = entries.iter().position(|(key, _)| key == name);
            let current =
                position.map_or_else(YamlNode::empty, |position| entries[position].1.clone());
            let written = set_path(&current, rest, value)?;
            match position {
                Some(position) => entries[position].1 = written,
                None => entries.push((name.clone(), written)),
            }
            Some(YamlNode::Mapping(entries))
        }
    }
}

fn reference_node(reference: Option<&UnityReference>) -> YamlNode {
    let Some(reference) = reference.filter(|reference| !reference.is_null()) else {
        return YamlNode::Mapping(vec![("fileID".into(), YamlNode::Scalar("0".into()))]);
    };
    let mut entries = vec![(
        "fileID".to_owned(),
        YamlNode::Scalar(reference.file_id.to_string()),
    )];
    if let Some(guid) = &reference.guid {
        entries.push(("guid".into(), YamlNode::Scalar(guid.clone())));
        entries.push((
            "type".into(),
            YamlNode::Scalar(reference.reference_type.unwrap_or(0).to_string()),
        ));
    }
    YamlNode::Mapping(entries)
}

/// `managedReferences[<rid>].<path>`: the rid and the path inside its data.
fn managed_reference(path: &str) -> Option<(&str, &str)> {
    let rest = path.strip_prefix("managedReferences[")?;
    let close = rest.find(']')?;
    let rid = &rest[..close];
    let digits = rid.strip_prefix('-').unwrap_or(rid);
    if digits.is_empty() || !digits.bytes().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    let inner = rest[close + 1..].strip_prefix('.')?;
    (!inner.is_empty()).then_some((rid, inner))
}

fn past_array_bound(change: &UnityOverride) -> bool {
    let path = managed_reference(&change.property_path)
        .map_or(change.property_path.as_str(), |(_, inner)| inner);
    let steps = steps(path);
    let index_past = steps.iter().any(|step| {
        matches!(step, PathStep::Index(digits) if count(digits).is_none_or(|index| index >= MAXIMUM_ARRAY_LENGTH))
    });
    // A size that is not a count at all leads nowhere, and is reported so by apply.
    let value = &change.value;
    let size_past = steps.last() == Some(&PathStep::Size)
        && !value.is_empty()
        && value.bytes().all(|byte| byte.is_ascii_digit())
        && count(value).is_none_or(|size| size > MAXIMUM_ARRAY_LENGTH);
    index_past || size_past
}

/// A reference when the field holds one, or is empty and the override carries one.
fn apply(fields: &YamlNode, change: &UnityOverride) -> Option<YamlNode> {
    let mut path = change.property_path.as_str();
    let mut all_steps = Vec::new();
    if let Some((rid, inner)) = managed_reference(path) {
        let ref_ids = fields.get("references")?.get("RefIds")?.items()?;
        let index = ref_ids
            .iter()
            .position(|entry| entry.get("rid").and_then(YamlNode::text) == Some(rid))?;
        all_steps.extend([
            PathStep::Key("references".into()),
            PathStep::Key("RefIds".into()),
            PathStep::Index(index.to_string()),
            PathStep::Key("data".into()),
        ]);
        path = inner;
    }
    all_steps.extend(steps(path));
    let is_reference = match get(fields, &all_steps) {
        Some(existing @ YamlNode::Mapping(_)) => existing.get("fileID").is_some(),
        _ => change
            .object_reference
            .as_ref()
            .is_some_and(|reference| !reference.is_null()),
    };
    let value = if is_reference {
        reference_node(change.object_reference.as_ref())
    } else {
        YamlNode::Scalar(change.value.clone())
    };
    set_path(fields, &all_steps, &value)
}

fn overrides(modification: &YamlNode, own: &dyn Fn(i64) -> i64) -> Vec<UnityOverride> {
    let Some(listed) = modification
        .get("m_Modifications")
        .and_then(YamlNode::items)
    else {
        return Vec::new();
    };
    listed
        .iter()
        .filter_map(|item| {
            let target = UnityReference::of(item.get("target"))?;
            let object_reference =
                UnityReference::of(item.get("objectReference")).map(|reference| {
                    if reference.is_local() && !reference.is_null() {
                        UnityReference {
                            file_id: own(reference.file_id),
                            ..reference
                        }
                    } else {
                        reference
                    }
                });
            Some(UnityOverride {
                target,
                property_path: text_or(item.get("propertyPath"), ""),
                value: text_or(item.get("value"), ""),
                object_reference,
            })
        })
        .collect()
}

fn reference_id_or_none(node: Option<&YamlNode>) -> Option<i64> {
    UnityReference::of(node).map(|reference| reference.file_id)
}

/// A removed GameObject takes its components and every object under its transform with it.
fn remove_object(
    documents: &OrderedMap<i64, UnitySceneComponent>,
    game_object: i64,
    removed: &mut HashSet<i64>,
) {
    if !removed.insert(game_object) {
        return;
    }
    let components: Vec<&UnitySceneComponent> = documents
        .values()
        .filter(|document| {
            reference_id_or_none(document.fields.get("m_GameObject")) == Some(game_object)
        })
        .collect();
    for component in components {
        removed.insert(component.address);
        if !is_transform(&component.type_name) {
            continue;
        }
        let owners: Vec<i64> = documents
            .values()
            .filter(|document| {
                is_transform(&document.type_name)
                    && reference_id_or_none(document.fields.get("m_Father"))
                        == Some(component.address)
            })
            .filter_map(|child| reference_id_or_none(child.fields.get("m_GameObject")))
            .collect();
        for owner in owners {
            remove_object(documents, owner, removed);
        }
    }
}

struct Resolver<'p> {
    project: &'p UnityProject,
    expanded: HashMap<String, Rc<Expansion>>,
}

impl Resolver<'_> {
    fn expand(&mut self, guid: &str, chain: &[String]) -> Result<Rc<Expansion>> {
        if let Some(expansion) = self.expanded.get(guid) {
            return Ok(expansion.clone());
        }
        let project = self.project;
        let asset_path = project.path_of(guid).unwrap_or(guid).to_owned();
        if chain.iter().any(|item| item == guid) {
            let names: Vec<&str> = chain
                .iter()
                .map(|item| project.path_of(item).unwrap_or(item))
                .collect();
            return Err(invalid_data(format!(
                "{asset_path}: the prefab {SELF_INSTANTIATION} through {}.",
                names.join(" -> ")
            )));
        }
        let unity_file = project.read_file(guid)?;
        let mut result = Expansion::default();
        let instances: Vec<&UnityDocument> = unity_file
            .documents
            .iter()
            .filter(|document| is_prefab_instance(document))
            .collect();
        let source_of_instance: HashMap<i64, Option<String>> = instances
            .iter()
            .map(|document| {
                let source = UnityReference::of(field(&document.fields, "m_SourcePrefab"));
                (document.file_id, source.and_then(|source| source.guid))
            })
            .collect();
        let mut aliases: HashMap<i64, i64> = HashMap::new();
        // A stripped stand-in is the source object at the instance's nested address.
        for document in &unity_file.documents {
            if !document.stripped {
                continue;
            }
            let source = UnityReference::of(field(&document.fields, "m_CorrespondingSourceObject"));
            let instance = UnityReference::of(field(&document.fields, "m_PrefabInstance"));
            let (Some(source), Some(instance)) =
                (source, instance.filter(|instance| !instance.is_null()))
            else {
                return Err(invalid_data(format!(
                    "{asset_path}: the stripped document {} names no source object or no prefab instance.",
                    document.file_id
                )));
            };
            let address = nested_address(instance.file_id, source.file_id);
            aliases.insert(document.file_id, address);
            let source_guid = source
                .guid
                .clone()
                .or_else(|| source_of_instance.get(&instance.file_id).cloned().flatten());
            if let Some(source_guid) = source_guid {
                if project.is_model(&source_guid)? {
                    result.model_objects.insert(
                        address,
                        UnityModelObjectReference {
                            instance: instance.file_id,
                            model_guid: source_guid,
                            file_id: source.file_id,
                        },
                    );
                }
            }
        }
        let own = |file_id: i64| aliases.get(&file_id).copied().unwrap_or(file_id);
        for document in &unity_file.documents {
            if document.stripped || is_prefab_instance(document) || is_own_prefab_document(document)
            {
                continue;
            }
            result.documents.push(UnitySceneComponent {
                address: document.file_id,
                class_id: document.class_id,
                type_name: document.type_name.clone(),
                fields: remap(&renamed(&document.fields), &own),
                origin: UnityOrigin {
                    asset_path: asset_path.clone(),
                    file_id: document.file_id,
                    instance_chain: Vec::new(),
                },
            });
        }
        let mut inner_chain = chain.to_vec();
        inner_chain.push(guid.to_owned());
        for instance in instances {
            self.adopt(&mut result, instance, &asset_path, &inner_chain, &own)?;
        }
        let result = Rc::new(result);
        self.expanded.insert(guid.to_owned(), result.clone());
        Ok(result)
    }

    fn adopt(
        &mut self,
        result: &mut Expansion,
        instance: &UnityDocument,
        asset_path: &str,
        chain: &[String],
        own: &dyn Fn(i64) -> i64,
    ) -> Result<()> {
        let project = self.project;
        let empty = YamlNode::empty();
        let modification = field(&instance.fields, "m_Modification").unwrap_or(&empty);
        let source = UnityReference::of(field(&instance.fields, "m_SourcePrefab"));
        let parent_transform = own(reference_id(modification.get("m_TransformParent")));
        let changes = overrides(modification, own);
        let Some(source_guid) = source.and_then(|source| source.guid) else {
            result.unresolved.push(UnityUnresolvedInstance {
                instance: instance.file_id,
                source_guid: None,
                source_path: None,
                reason: "the instance names no source prefab".into(),
            });
            return Ok(());
        };
        let Some(source_path) = project.path_of(&source_guid).map(str::to_owned) else {
            result.unresolved.push(UnityUnresolvedInstance {
                instance: instance.file_id,
                source_guid: Some(source_guid),
                source_path: None,
                reason: "the source's GUID is not in the project".into(),
            });
            return Ok(());
        };
        let instance_origin = |chain: &[i64]| -> Vec<i64> {
            let mut extended = vec![instance.file_id];
            extended.extend_from_slice(chain);
            extended
        };
        if project.is_model(&source_guid)? {
            let mut removed_references = references(modification.get("m_RemovedGameObjects"));
            removed_references.extend(references(modification.get("m_RemovedComponents")));
            result.model_instances.push(UnityModelInstance {
                address: instance.file_id,
                model_guid: source_guid,
                model_path: Some(source_path),
                parent: (parent_transform != 0).then_some(parent_transform),
                parent_in_model: result.model_objects.get(&parent_transform).cloned(),
                overrides: changes,
                removed_objects: removed_references
                    .iter()
                    .map(|reference| reference.file_id)
                    .collect(),
                origin: UnityOrigin {
                    asset_path: asset_path.to_owned(),
                    file_id: instance.file_id,
                    instance_chain: Vec::new(),
                },
            });
            return Ok(());
        }
        let inner = match self.expand(&source_guid, chain) {
            Ok(inner) => inner,
            Err(Error::InvalidData(message)) if !message.contains(SELF_INSTANTIATION) => {
                result.unresolved.push(UnityUnresolvedInstance {
                    instance: instance.file_id,
                    source_guid: Some(source_guid),
                    source_path: Some(source_path),
                    reason: message,
                });
                return Ok(());
            }
            Err(error) => return Err(error),
        };
        let nested = |file_id: i64| {
            if file_id == 0 {
                0
            } else {
                nested_address(instance.file_id, file_id)
            }
        };

        let mut adopted: OrderedMap<i64, UnitySceneComponent> = OrderedMap::new();
        let mut taken: HashSet<i64> = result
            .documents
            .iter()
            .map(|document| document.address)
            .collect();
        for document in &inner.documents {
            let address = nested(document.address);
            if !taken.insert(address) {
                return Err(invalid_data(format!(
                    "{asset_path}: the object {} of instance {} lands on the address {address}, which another object holds.",
                    document.address, instance.file_id
                )));
            }
            adopted.insert(
                address,
                UnitySceneComponent {
                    address,
                    class_id: document.class_id,
                    type_name: document.type_name.clone(),
                    fields: remap(&document.fields, &nested),
                    origin: UnityOrigin {
                        instance_chain: instance_origin(&document.origin.instance_chain),
                        ..document.origin.clone()
                    },
                },
            );
        }
        // The source's own roots hang from the transform the instance names.
        if parent_transform != 0 {
            let father = YamlNode::Mapping(vec![(
                "fileID".into(),
                YamlNode::Scalar(parent_transform.to_string()),
            )]);
            for document in adopted.values_mut() {
                if is_transform(&document.type_name)
                    && reference_id(document.fields.get("m_Father")) == 0
                {
                    if let Some(fields) = set_path(
                        &document.fields,
                        &[PathStep::Key("m_Father".into())],
                        &father,
                    ) {
                        document.fields = fields;
                    }
                }
            }
        }
        for (address, model_object) in inner.model_objects.iter() {
            result.model_objects.insert(
                nested(*address),
                UnityModelObjectReference {
                    instance: nested(model_object.instance),
                    ..model_object.clone()
                },
            );
        }
        for model in &inner.model_instances {
            result.model_instances.push(UnityModelInstance {
                address: nested(model.address),
                parent: match model.parent {
                    Some(parent) => Some(nested(parent)),
                    None => (parent_transform != 0).then_some(parent_transform),
                },
                parent_in_model: model.parent_in_model.as_ref().map(|reference| {
                    UnityModelObjectReference {
                        instance: nested(reference.instance),
                        ..reference.clone()
                    }
                }),
                origin: UnityOrigin {
                    instance_chain: instance_origin(&model.origin.instance_chain),
                    ..model.origin.clone()
                },
                ..model.clone()
            });
        }
        result
            .stale
            .extend(inner.stale.iter().map(|stale| UnityStaleOverride {
                instance: nested(stale.instance),
                ..stale.clone()
            }));
        result
            .unresolved
            .extend(
                inner
                    .unresolved
                    .iter()
                    .map(|unresolved| UnityUnresolvedInstance {
                        instance: nested(unresolved.instance),
                        ..unresolved.clone()
                    }),
            );

        for change in changes {
            let stale = |reason: &str| UnityStaleOverride {
                instance: instance.file_id,
                change: change.clone(),
                reason: reason.to_owned(),
            };
            if change
                .target
                .guid
                .as_ref()
                .is_some_and(|guid| *guid != source_guid)
            {
                result.stale.push(stale(
                    "the target is in another asset than the instance's source",
                ));
                continue;
            }
            let target = nested(change.target.file_id);
            let Some(document) = adopted.get_mut(&target) else {
                let reason = if inner.model_objects.contains_key(&change.target.file_id) {
                    "the target is an object of a model, which is not read yet"
                } else {
                    "the source has no object with the target's fileID"
                };
                result.stale.push(stale(reason));
                continue;
            };
            if past_array_bound(&change) {
                result.stale.push(stale(&format!(
                    "the property path indexes or sizes an array past {MAXIMUM_ARRAY_LENGTH} items"
                )));
                continue;
            }
            match apply(&document.fields, &change) {
                Some(fields) => document.fields = fields,
                None => result.stale.push(stale(
                    "the property path leads nowhere in the target's fields",
                )),
            }
        }

        let mut removed: HashSet<i64> = HashSet::new();
        for reference in references(modification.get("m_RemovedComponents")) {
            removed.insert(nested(reference.file_id));
        }
        for reference in references(modification.get("m_RemovedGameObjects")) {
            remove_object(&adopted, nested(reference.file_id), &mut removed);
        }
        result.documents.extend(
            adopted
                .into_values()
                .filter(|document| !removed.contains(&document.address)),
        );
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::unity::documents::parse_int64;

    #[test]
    fn a_nested_address_is_the_xor_with_the_sign_bit_cleared() {
        assert_eq!(nested_address(5000, 11), 5000 ^ 11);
        assert_eq!(nested_address(-1, 0), i64::MAX);
    }

    #[test]
    fn a_size_resizes_and_an_index_grows_an_empty_field() {
        let grown = set_path(
            &YamlNode::empty(),
            &steps("list.Array.data[2]"),
            &YamlNode::Scalar("x".into()),
        )
        .unwrap();
        let list = grown.get("list").and_then(YamlNode::items).unwrap();
        assert_eq!(list.len(), 3);
        assert_eq!(list[2].text(), Some("x"));
        let sized = set_path(
            &grown,
            &steps("list.Array.size"),
            &YamlNode::Scalar("1".into()),
        )
        .unwrap();
        assert_eq!(
            sized.get("list").and_then(YamlNode::items).unwrap().len(),
            1
        );
        assert!(set_path(
            &YamlNode::Scalar("text".into()),
            &steps("a"),
            &YamlNode::empty()
        )
        .is_none());
    }

    #[test]
    fn a_parsed_int64_takes_a_sign_and_refuses_overflow() {
        assert_eq!(
            parse_int64("-4400000000000000001"),
            Some(-4400000000000000001)
        );
        assert_eq!(parse_int64("+7"), Some(7));
        assert_eq!(parse_int64("9223372036854775808"), None);
        assert_eq!(parse_int64("1e3"), None);
    }
}
