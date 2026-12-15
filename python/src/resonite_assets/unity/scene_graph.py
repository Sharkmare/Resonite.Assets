from __future__ import annotations

import re
from dataclasses import dataclass, field, replace

from ..binary import AssetFormatError
from . import yaml
from .documents import UnityDocument, UnityReference

GAME_OBJECT_CLASS = 1
PREFAB_INSTANCE_CLASS = 1001
SCENE_ROOTS_CLASS = 1660057539
_NESTED_ADDRESS_MASK = (1 << 63) - 1
_TRANSFORM_TYPES = ("Transform", "RectTransform")
# Unity before 2018.3 named the prefab fields differently, and the editor renames them on upgrade.
_LEGACY_FIELD_NAMES = (("m_PrefabParentObject", "m_CorrespondingSourceObject"),
                       ("m_PrefabInternal", "m_PrefabInstance"),
                       ("m_ParentPrefab", "m_SourcePrefab"))
_ARRAY_ELEMENT = re.compile(r"^data\[([0-9]+)\]$")
_MANAGED_REFERENCE = re.compile(r"^managedReferences\[(-?[0-9]+)\]\.(.+)$")
# An override past this many items is stale, so a crafted file cannot force a huge allocation.
MAXIMUM_ARRAY_LENGTH = 1 << 24


def nested_address(instance: int, source_file_id: int) -> int:
    """The address Unity gives an object of a prefab instance inside the file that holds the instance."""
    return _signed((instance ^ source_file_id) & _NESTED_ADDRESS_MASK)


def _signed(value: int) -> int:
    value &= (1 << 64) - 1
    return value - (1 << 64) if value >= 1 << 63 else value


@dataclass(frozen=True)
class UnityOrigin:
    """The asset and fileID that defined an object, and the instances it came through, outermost first."""
    asset_path: str
    file_id: int
    instance_chain: tuple = ()


@dataclass(frozen=True)
class UnitySceneComponent:
    address: int
    class_id: int
    type_name: str
    fields: yaml.YamlNode
    origin: UnityOrigin


@dataclass(frozen=True)
class UnityModelObjectReference:
    instance: int
    model_guid: str
    file_id: int


@dataclass(frozen=True)
class UnityOverride:
    target: UnityReference
    property_path: str
    value: str
    object_reference: UnityReference | None


@dataclass(frozen=True)
class UnityModelInstance:
    address: int
    model_guid: str
    model_path: str | None
    parent: int | None
    parent_in_model: UnityModelObjectReference | None
    overrides: tuple
    removed_objects: tuple
    origin: UnityOrigin


@dataclass(frozen=True)
class UnityStaleOverride:
    instance: int
    override: UnityOverride
    reason: str


@dataclass(frozen=True)
class UnityUnresolvedInstance:
    instance: int
    source_guid: str | None
    source_path: str | None
    reason: str


@dataclass
class UnitySceneObject:
    address: int
    name: str
    active: bool
    layer: str
    tag: str
    game_object: UnitySceneComponent
    parent: int | None = None
    parent_in_model: UnityModelObjectReference | None = None
    children: list = field(default_factory=list)
    transform: UnitySceneComponent | None = None
    components: list = field(default_factory=list)


class _Document:
    def __init__(self, address, class_id, type_name, fields, origin):
        self.address, self.class_id, self.type_name, self.fields, self.origin = address, class_id, type_name, fields, origin

    def component(self) -> UnitySceneComponent:
        return UnitySceneComponent(self.address, self.class_id, self.type_name, self.fields, self.origin)


class _Expansion:
    def __init__(self):
        self.documents: list[_Document] = []
        self.model_objects: dict[int, UnityModelObjectReference] = {}
        self.model_instances: list[UnityModelInstance] = []
        self.stale: list[UnityStaleOverride] = []
        self.unresolved: list[UnityUnresolvedInstance] = []


def _text(node, default):
    return node.text if node is not None and node.text is not None else default


def _reference_id(node) -> int:
    reference = UnityReference.of(node)
    return reference.file_id if reference is not None else 0


class UnitySceneGraph:
    def __init__(self, asset_path: str, expansion: _Expansion):
        self.asset_path = asset_path
        objects: dict[int, UnitySceneObject] = {}
        others: list[UnitySceneComponent] = []
        on_models = []
        for document in expansion.documents:
            if document.class_id != GAME_OBJECT_CLASS:
                continue
            fields = document.fields
            objects[document.address] = UnitySceneObject(
                address=document.address, name=_text(fields["m_Name"], ""), active=_text(fields["m_IsActive"], "1") == "1",
                layer=_text(fields["m_Layer"], "0"), tag=_text(fields["m_TagString"], "Untagged"), game_object=document.component())
        owned: dict[int, list] = {}
        for document in expansion.documents:
            if document.class_id == GAME_OBJECT_CLASS:
                continue
            owner = UnityReference.of(document.fields["m_GameObject"])
            if owner is None or owner.is_null:
                others.append(document.component())
            elif owner.file_id in objects:
                owned.setdefault(owner.file_id, []).append(document.component())
            elif owner.file_id in expansion.model_objects:
                on_models.append((expansion.model_objects[owner.file_id], document.component()))
            else:
                others.append(document.component())
        for scene_object in objects.values():
            components = owned.get(scene_object.address, [])
            listed = scene_object.game_object.fields["m_Component"]
            order = [_reference_id(item["component"]) for item in listed.items] if isinstance(listed, yaml.YamlSequence) else []

            def rank(component, order=order):
                return order.index(component.address) if component.address in order else len(order) + 1 << 40
            scene_object.components.extend(sorted(components, key=rank))
            scene_object.transform = next((component for component in scene_object.components if component.type_name in _TRANSFORM_TYPES), None)
        owner_of_transform = {scene_object.transform.address: scene_object.address
                              for scene_object in objects.values() if scene_object.transform is not None}
        roots = []
        for scene_object in objects.values():
            father = _reference_id(scene_object.transform.fields["m_Father"]) if scene_object.transform is not None else 0
            if father == 0:
                roots.append(scene_object.address)
            elif father in owner_of_transform:
                scene_object.parent = owner_of_transform[father]
            elif father in expansion.model_objects:
                scene_object.parent_in_model = expansion.model_objects[father]
            else:
                roots.append(scene_object.address)
        for parent in objects.values():
            children = parent.transform.fields["m_Children"] if parent.transform is not None else None
            listed = [owner_of_transform[address] for address in
                      (_reference_id(item) for item in children.items) if address in owner_of_transform] \
                if isinstance(children, yaml.YamlSequence) else []
            actual = [child.address for child in objects.values() if child.parent == parent.address]
            for child in listed:
                if child in actual and child not in parent.children:
                    parent.children.append(child)
            parent.children.extend(child for child in actual if child not in parent.children)
        self.objects = objects
        self.roots = _order_roots(roots, others, owner_of_transform)
        # Documents that belong to no GameObject: scene settings, scriptable objects, SceneRoots.
        self.other_documents = others
        self.model_instances = expansion.model_instances
        # Components added onto an object of a model, which the library cannot place on a node yet.
        self.components_on_model_objects = on_models
        self.stale_overrides = expansion.stale
        self.unresolved = expansion.unresolved

    @staticmethod
    def resolve(project, guid: str) -> "UnitySceneGraph":
        path = project.path_of(guid)
        if path is None:
            raise AssetFormatError(f"The project has no asset with the GUID {guid}.")
        return UnitySceneGraph(path, _Resolver(project).expand(guid, []))

    @staticmethod
    def resolve_path(project, asset_path: str) -> "UnitySceneGraph":
        guid = project.guid_at(asset_path)
        if guid is None:
            raise AssetFormatError(f"The project has no asset at '{asset_path}'.")
        return UnitySceneGraph.resolve(project, guid)


def _order_roots(roots, others, owner_of_transform):
    """SceneRoots (Unity 2022.2 and later) sets the root order where present, else the file's order."""
    scene_roots = next((document for document in others if document.class_id == SCENE_ROOTS_CLASS), None)
    listed = scene_roots.fields["m_Roots"] if scene_roots is not None else None
    if not isinstance(listed, yaml.YamlSequence):
        return roots
    order = [owner_of_transform[address] for address in (_reference_id(item) for item in listed.items) if address in owner_of_transform]
    return [root for root in order if root in roots] + [root for root in roots if root not in order]


def _field(fields, name):
    value = fields[name]
    if value is not None:
        return value
    for legacy, current in _LEGACY_FIELD_NAMES:
        if current == name:
            return fields[legacy]
    return None


def _renamed(fields):
    if not isinstance(fields, yaml.YamlMapping) or not any(key == legacy for key, _ in fields.entries for legacy, _ in _LEGACY_FIELD_NAMES):
        return fields
    names = dict(_LEGACY_FIELD_NAMES)
    return yaml.YamlMapping(tuple((names.get(key, key), value) for key, value in fields.entries))


def _is_own_prefab_document(document: UnityDocument) -> bool:
    """Files before 2018.3 hold one class 1001 document for the prefab itself (m_IsPrefabParent: 1)."""
    return document.class_id == PREFAB_INSTANCE_CLASS and _text(document.fields["m_IsPrefabParent"], None) == "1"


def _is_prefab_instance(document: UnityDocument) -> bool:
    return document.class_id == PREFAB_INSTANCE_CLASS and not _is_own_prefab_document(document)


def _references(node):
    if not isinstance(node, yaml.YamlSequence):
        return []
    return [reference for reference in (UnityReference.of(item) for item in node.items) if reference is not None and not reference.is_null]


def _is_local_reference(mapping: yaml.YamlMapping):
    file_id = mapping.get_first("fileID")
    if file_id is None or file_id.text is None:
        return None
    reference = UnityReference.of(mapping)
    if reference is None:
        return None
    guid = mapping.get_first("guid")
    if guid is not None and guid.text:
        return None
    if not all(key in ("fileID", "guid", "type") for key, _ in mapping.entries):
        return None
    return reference.file_id


def _remap(node, address):
    """Rewrites local references to resolved addresses and leaves references into other assets."""
    if isinstance(node, yaml.YamlMapping):
        file_id = _is_local_reference(node)
        if file_id is not None and file_id != 0:
            return yaml.YamlMapping(tuple((key, yaml.YamlScalar(str(address(file_id))) if key == "fileID" else value)
                                          for key, value in node.entries))
        return yaml.YamlMapping(tuple((key, _remap(value, address)) for key, value in node.entries))
    if isinstance(node, yaml.YamlSequence):
        return yaml.YamlSequence(tuple(_remap(item, address) for item in node.items))
    return node


def _steps(path: str):
    """Steps ("key", name), ("index", n) for `Array.data[n]` and ("size", "") for `Array.size`."""
    parts = path.split(".")
    steps = []
    position = 0
    while position < len(parts):
        if parts[position] == "Array" and position + 1 < len(parts):
            element = _ARRAY_ELEMENT.match(parts[position + 1])
            if element:
                steps.append(("index", element.group(1)))
                position += 2
                continue
            if parts[position + 1] == "size":
                steps.append(("size", ""))
                position += 2
                continue
        steps.append(("key", parts[position]))
        position += 1
    return steps


def _get(node, steps):
    for kind, argument in steps:
        if kind == "key" and isinstance(node, yaml.YamlMapping):
            node = node.get_first(argument)
        elif kind == "index" and isinstance(node, yaml.YamlSequence) and int(argument) < len(node.items):
            node = node.items[int(argument)]
        else:
            return None
        if node is None:
            return None
    return node


def set_path(node, steps, value):
    """(written tree, True) with missing fields made, or (tree, False) at a wrong-kind value."""
    if not steps:
        return value, True
    kind, argument = steps[0]
    rest = steps[1:]
    empty = isinstance(node, yaml.YamlScalar) and node.value == ""
    if kind == "size":
        size_text = value.text
        if rest or size_text is None or not size_text.isascii() or not size_text.isdigit() or int(size_text) > (1 << 31) - 1:
            return node, False
        size = int(size_text)
        if not isinstance(node, yaml.YamlSequence):
            return (yaml.YamlSequence((yaml.EMPTY,) * size), True) if empty else (node, False)
        items = list(node.items[:size])
        items.extend([yaml.EMPTY] * (size - len(items)))
        return yaml.YamlSequence(tuple(items)), True
    if kind == "index":
        if not isinstance(node, yaml.YamlSequence) and not empty:
            return node, False
        index = int(argument)
        items = list(node.items) if isinstance(node, yaml.YamlSequence) else []
        items.extend([yaml.EMPTY] * (index + 1 - len(items)))
        child, applied = set_path(items[index], rest, value)
        if not applied:
            return node, False
        items[index] = child
        return yaml.YamlSequence(tuple(items)), True
    if not isinstance(node, yaml.YamlMapping) and not empty:
        return node, False
    entries = list(node.entries) if isinstance(node, yaml.YamlMapping) else []
    position = next((index for index, (key, _) in enumerate(entries) if key == argument), -1)
    current = entries[position][1] if position >= 0 else yaml.EMPTY
    written, applied = set_path(current, rest, value)
    if not applied:
        return node, False
    if position >= 0:
        entries[position] = (argument, written)
    else:
        entries.append((argument, written))
    return yaml.YamlMapping(tuple(entries)), True


def _reference_node(reference: UnityReference | None):
    if reference is None or reference.is_null:
        return yaml.YamlMapping((("fileID", yaml.YamlScalar("0")),))
    entries = [("fileID", yaml.YamlScalar(str(reference.file_id)))]
    if reference.guid is not None:
        entries.append(("guid", yaml.YamlScalar(reference.guid)))
        entries.append(("type", yaml.YamlScalar(str(reference.type or 0))))
    return yaml.YamlMapping(tuple(entries))


def _past_array_bound(change: UnityOverride) -> bool:
    managed = _MANAGED_REFERENCE.match(change.property_path)
    steps = _steps(managed.group(2) if managed else change.property_path)
    if any(kind == "index" and _count(argument) >= MAXIMUM_ARRAY_LENGTH for kind, argument in steps):
        return True
    # A size that is not a count at all leads nowhere, and is reported so by _apply.
    value = change.value
    return bool(steps) and steps[-1][0] == "size" and value.isascii() and value.isdigit() and _count(value) > MAXIMUM_ARRAY_LENGTH


def _count(digits: str) -> int:
    """The digits' number, or bound + 1 when too long, since int() refuses a few thousand digits."""
    significant = digits.lstrip("0") or "0"
    return int(significant) if len(significant) <= len(str(MAXIMUM_ARRAY_LENGTH)) else MAXIMUM_ARRAY_LENGTH + 1


def _apply(fields, change: UnityOverride):
    """Writes one override into a copy, as a reference when the override has one and the field allows it."""
    path = change.property_path
    prefix = []
    managed = _MANAGED_REFERENCE.match(path)
    if managed:
        references = fields["references"]
        ref_ids = references["RefIds"] if references is not None else None
        if not isinstance(ref_ids, yaml.YamlSequence):
            return fields, False
        index = next((position for position, entry in enumerate(ref_ids.items) if _text(entry["rid"], None) == managed.group(1)), -1)
        if index < 0:
            return fields, False
        prefix = [("key", "references"), ("key", "RefIds"), ("index", str(index)), ("key", "data")]
        path = managed.group(2)
    steps = prefix + _steps(path)
    existing = _get(fields, steps)
    if isinstance(existing, yaml.YamlMapping):
        is_reference = existing.get_first("fileID") is not None
    else:
        is_reference = change.object_reference is not None and not change.object_reference.is_null
    value = _reference_node(change.object_reference) if is_reference else yaml.YamlScalar(change.value)
    return set_path(fields, steps, value)


def _overrides(modification, own):
    overrides = []
    listed = modification["m_Modifications"]
    if not isinstance(listed, yaml.YamlSequence):
        return overrides
    for item in listed.items:
        target = UnityReference.of(item["target"])
        if target is None:
            continue
        object_reference = UnityReference.of(item["objectReference"])
        if object_reference is not None and object_reference.is_local and not object_reference.is_null:
            object_reference = replace(object_reference, file_id=own(object_reference.file_id))
        overrides.append(UnityOverride(target, _text(item["propertyPath"], ""), _text(item["value"], ""), object_reference))
    return overrides


def _remove_object(documents: dict, game_object: int, removed: set) -> None:
    """A removed GameObject takes its components and every object under its transform with it."""
    if game_object in removed:
        return
    removed.add(game_object)
    components = [document for document in documents.values() if _reference_id_or_none(document.fields["m_GameObject"]) == game_object]
    for component in components:
        removed.add(component.address)
        if component.type_name not in _TRANSFORM_TYPES:
            continue
        children = [document for document in documents.values() if document.type_name in _TRANSFORM_TYPES
                    and _reference_id_or_none(document.fields["m_Father"]) == component.address]
        for child in children:
            owner = UnityReference.of(child.fields["m_GameObject"])
            if owner is not None:
                _remove_object(documents, owner.file_id, removed)


def _reference_id_or_none(node):
    reference = UnityReference.of(node)
    return reference.file_id if reference is not None else None


class _Resolver:
    def __init__(self, project):
        self.project = project
        self.expanded: dict[str, _Expansion] = {}

    def expand(self, guid: str, chain: list) -> _Expansion:
        if guid in self.expanded:
            return self.expanded[guid]
        project = self.project
        asset_path = project.path_of(guid) or guid
        if guid in chain:
            names = " -> ".join(project.path_of(item) or item for item in chain)
            raise AssetFormatError(f"{asset_path}: the prefab instantiates itself through {names}.")
        unity_file = project.read_file(guid)
        result = _Expansion()
        instances = [document for document in unity_file.documents if _is_prefab_instance(document)]
        source_of_instance = {}
        for document in instances:
            source = UnityReference.of(_field(document.fields, "m_SourcePrefab"))
            source_of_instance[document.file_id] = source.guid if source is not None else None
        aliases = {}
        # A stripped stand-in is the object at its instance's nested address, so references to it go there.
        for document in unity_file.documents:
            if not document.stripped:
                continue
            source = UnityReference.of(_field(document.fields, "m_CorrespondingSourceObject"))
            instance = UnityReference.of(_field(document.fields, "m_PrefabInstance"))
            if source is None or instance is None or instance.is_null:
                raise AssetFormatError(f"{asset_path}: the stripped document {document.file_id} names no source object or no prefab instance.")
            address = nested_address(instance.file_id, source.file_id)
            aliases[document.file_id] = address
            source_guid = source.guid or source_of_instance.get(instance.file_id)
            if source_guid is not None and project.is_model(source_guid):
                result.model_objects[address] = UnityModelObjectReference(instance.file_id, source_guid, source.file_id)

        def own(file_id):
            return aliases.get(file_id, file_id)

        for document in unity_file.documents:
            if document.stripped or _is_prefab_instance(document) or _is_own_prefab_document(document):
                continue
            result.documents.append(_Document(document.file_id, document.class_id, document.type_name,
                                              _remap(_renamed(document.fields), own), UnityOrigin(asset_path, document.file_id, ())))
        inner_chain = chain + [guid]
        for instance in instances:
            self.adopt(result, instance, asset_path, inner_chain, own)
        self.expanded[guid] = result
        return result

    def adopt(self, result: _Expansion, instance: UnityDocument, asset_path: str, chain: list, own) -> None:
        project = self.project
        modification = _field(instance.fields, "m_Modification") or yaml.EMPTY
        source = UnityReference.of(_field(instance.fields, "m_SourcePrefab"))
        parent_transform = own(_reference_id(modification["m_TransformParent"]))
        overrides = _overrides(modification, own)
        if source is None or source.guid is None:
            result.unresolved.append(UnityUnresolvedInstance(instance.file_id, None, None, "the instance names no source prefab"))
            return
        source_guid = source.guid
        source_path = project.path_of(source_guid)
        if source_path is None:
            result.unresolved.append(UnityUnresolvedInstance(instance.file_id, source_guid, None, "the source's GUID is not in the project"))
            return
        if project.is_model(source_guid):
            removed = [reference.file_id for reference in _references(modification["m_RemovedGameObjects"]) + _references(modification["m_RemovedComponents"])]
            result.model_instances.append(UnityModelInstance(
                instance.file_id, source_guid, source_path, None if parent_transform == 0 else parent_transform,
                result.model_objects.get(parent_transform), tuple(overrides), tuple(removed), UnityOrigin(asset_path, instance.file_id, ())))
            return
        try:
            inner = self.expand(source_guid, chain)
        except AssetFormatError as error:
            if "instantiates itself" in str(error):
                raise
            result.unresolved.append(UnityUnresolvedInstance(instance.file_id, source_guid, source_path, str(error)))
            return

        def nested(file_id):
            return 0 if file_id == 0 else nested_address(instance.file_id, file_id)

        adopted: dict[int, _Document] = {}
        taken = {document.address for document in result.documents}
        for document in inner.documents:
            address = nested(document.address)
            if address in taken:
                raise AssetFormatError(f"{asset_path}: the object {document.address} of instance {instance.file_id} lands on the address {address}, which another object holds.")
            taken.add(address)
            adopted[address] = _Document(address, document.class_id, document.type_name, _remap(document.fields, nested),
                                         replace(document.origin, instance_chain=(instance.file_id,) + document.origin.instance_chain))
        # The source's own roots hang from the transform the instance names.
        for document in adopted.values():
            if document.type_name in _TRANSFORM_TYPES and _reference_id(document.fields["m_Father"]) == 0 and parent_transform != 0:
                document.fields = set_path(document.fields, [("key", "m_Father")],
                                           yaml.YamlMapping((("fileID", yaml.YamlScalar(str(parent_transform))),)))[0]
        for address, model_object in inner.model_objects.items():
            result.model_objects[nested(address)] = replace(model_object, instance=nested(model_object.instance))
        for model in inner.model_instances:
            result.model_instances.append(replace(
                model, address=nested(model.address),
                parent=nested(model.parent) if model.parent is not None else (None if parent_transform == 0 else parent_transform),
                parent_in_model=replace(model.parent_in_model, instance=nested(model.parent_in_model.instance)) if model.parent_in_model else None,
                origin=replace(model.origin, instance_chain=(instance.file_id,) + model.origin.instance_chain)))
        result.stale.extend(replace(stale, instance=nested(stale.instance)) for stale in inner.stale)
        result.unresolved.extend(replace(unresolved, instance=nested(unresolved.instance)) for unresolved in inner.unresolved)

        for change in overrides:
            if change.target.guid is not None and change.target.guid != source_guid:
                result.stale.append(UnityStaleOverride(instance.file_id, change, "the target is in another asset than the instance's source"))
                continue
            target = nested(change.target.file_id)
            document = adopted.get(target)
            if document is None:
                reason = ("the target is an object of a model, which is not read yet" if change.target.file_id in inner.model_objects
                          else "the source has no object with the target's fileID")
                result.stale.append(UnityStaleOverride(instance.file_id, change, reason))
                continue
            if _past_array_bound(change):
                result.stale.append(UnityStaleOverride(instance.file_id, change, f"the property path indexes or sizes an array past {MAXIMUM_ARRAY_LENGTH} items"))
                continue
            fields, applied = _apply(document.fields, change)
            if applied:
                document.fields = fields
            else:
                result.stale.append(UnityStaleOverride(instance.file_id, change, "the property path leads nowhere in the target's fields"))

        removed: set = set()
        for reference in _references(modification["m_RemovedComponents"]):
            removed.add(nested(reference.file_id))
        for reference in _references(modification["m_RemovedGameObjects"]):
            _remove_object(adopted, nested(reference.file_id), removed)
        result.documents.extend(document for document in adopted.values() if document.address not in removed)
