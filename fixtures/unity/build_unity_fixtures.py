"""Writes the folder named by its argument (fixtures/unity) from Python trees, so no reader sets the outlines."""
import gzip
import hashlib
import io
import json
import struct
import sys
import tarfile
import zlib
from pathlib import Path

TAG_DIRECTIVE = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"
FIXED_TIME = 0
GZIP_LEVEL = 9


class Flow(dict):
    """A mapping Unity writes on one line: references, vectors, colours."""


def ref(file_id, guid=None, type_=None):
    flow = Flow(fileID=str(file_id))
    if guid is not None:
        flow["guid"] = guid
        flow["type"] = str(type_)
    return flow


def vector3(x, y, z):
    return Flow(x=str(x), y=str(y), z=str(z))


def quaternion(x, y, z, w):
    return Flow(x=str(x), y=str(y), z=str(z), w=str(w))


PLAIN_UNSAFE_START = set("-?:,[]{}#&*!|>'\"%@` ")


def scalar_text(value):
    if value == "":
        return ""
    if value[0] in PLAIN_UNSAFE_START or ": " in value or " #" in value or value.endswith((" ", ":")) or "\n" in value:
        return "'" + value.replace("'", "''") + "'"
    return value


def emit_flow(value):
    if isinstance(value, dict):
        return "{" + ", ".join("%s: %s" % (key, emit_flow(item)) for key, item in value.items()) + "}"
    if isinstance(value, list):
        return "[" + ", ".join(emit_flow(item) for item in value) + "]"
    return scalar_text(value)


def emit_value(key_prefix, value, indent, lines):
    """One `key: value` (or `- value`) line and what nests under it, in Unity's block layout."""
    pad = " " * indent
    if isinstance(value, Flow) or (isinstance(value, (dict, list)) and not value):
        lines.append("%s%s %s" % (pad, key_prefix, emit_flow(value)))
    elif isinstance(value, dict):
        lines.append("%s%s" % (pad, key_prefix))
        emit_mapping(value, indent + 2, lines)
    elif isinstance(value, list):
        lines.append("%s%s" % (pad, key_prefix))
        # Unity writes a sequence under a key at the key's own indent.
        sequence_indent = indent if key_prefix.endswith(":") else indent + 2
        for item in value:
            emit_item(item, sequence_indent, lines)
    else:
        text = scalar_text(value)
        lines.append(("%s%s %s" % (pad, key_prefix, text)).rstrip(" ") if text else "%s%s" % (pad, key_prefix))


def emit_item(item, indent, lines):
    pad = " " * indent
    if isinstance(item, dict) and not isinstance(item, Flow) and item:
        first = True
        for key, value in item.items():
            if first:
                nested = []
                emit_value(key + ":", value, indent + 2, nested)
                nested[0] = pad + "- " + nested[0][indent + 2:]
                lines.extend(nested)
                first = False
            else:
                emit_value(key + ":", value, indent + 2, lines)
    else:
        emit_value("-", item, indent, lines)


def emit_mapping(mapping, indent, lines):
    for key, value in mapping.items():
        emit_value(key + ":", value, indent, lines)


def unity_file(documents):
    """YAML text for [(class_id, file_id, stripped, type_name, fields)]."""
    lines = []
    for class_id, file_id, stripped, type_name, fields in documents:
        lines.append("--- !u!%d &%s%s" % (class_id, file_id, " stripped" if stripped else ""))
        emit_value(type_name + ":", fields, 0, lines)
    return TAG_DIRECTIVE + "\n".join(lines) + "\n"


def meta_file(fields):
    lines = []
    emit_mapping(fields, 0, lines)
    return "\n".join(lines) + "\n"


def plain_tree(value):
    """The outline form of a tree: Flow mappings become ordinary ones."""
    if isinstance(value, dict):
        return {key: plain_tree(item) for key, item in value.items()}
    if isinstance(value, list):
        return [plain_tree(item) for item in value]
    return value


def documents_outline(documents):
    return [{"class_id": class_id, "file_id": str(file_id), "stripped": stripped, "type": type_name,
             "fields": plain_tree(fields)} for class_id, file_id, stripped, type_name, fields in documents]


# Fixed, so the files and their outlines are stable.
GUIDS = {
    "Assets/Fixture": "0f000000000000000000000000000001",
    "Assets/Fixture/Scenes/Main.unity": "0f000000000000000000000000000002",
    "Assets/Fixture/Prefabs/Box.prefab": "0f000000000000000000000000000003",
    "Assets/Fixture/Prefabs/Lid.prefab": "0f000000000000000000000000000004",
    "Assets/Fixture/Prefabs/BoxVariant.prefab": "0f000000000000000000000000000005",
    "Assets/Fixture/Materials/Red.mat": "0f000000000000000000000000000006",
    "Assets/Fixture/Materials/RedVariant.mat": "0f000000000000000000000000000007",
    "Assets/Fixture/Textures/Checker.png": "0f000000000000000000000000000008",
    "Assets/Fixture/Animation/Door.controller": "0f000000000000000000000000000009",
    "Assets/Fixture/Animation/Door.anim": "0f00000000000000000000000000000a",
    "Assets/Fixture/Data/Strings.asset": "0f00000000000000000000000000000b",
    "Assets/Fixture/Scripts/Spinner.cs": "0f00000000000000000000000000000c",
    "Assets/Fixture/Models/Crate.fbx": "0f00000000000000000000000000000e",
}
# Unity's built-in resources: the Standard shader and the cube mesh.
STANDARD_SHADER = ref(46, "0000000000000000f000000000000000", 0)
CUBE_MESH = ref(10202, "0000000000000000e000000000000000", 0)


def guid(path):
    return GUIDS[path]


def game_object(file_id, name, components, active="1"):
    return (1, file_id, False, "GameObject", {
        "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0), "m_PrefabInstance": ref(0),
        "m_PrefabAsset": ref(0), "serializedVersion": "6",
        "m_Component": [{"component": ref(component)} for component in components],
        "m_Layer": "0", "m_Name": name, "m_TagString": "Untagged", "m_Icon": ref(0),
        "m_NavMeshLayer": "0", "m_StaticEditorFlags": "0", "m_IsActive": active})


def transform(file_id, owner, father, children, position=(0, 0, 0), rotation=(0, 0, 0, 1), scale=(1, 1, 1)):
    return (4, file_id, False, "Transform", {
        "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0), "m_PrefabInstance": ref(0),
        "m_PrefabAsset": ref(0), "m_GameObject": ref(owner), "serializedVersion": "2",
        "m_LocalRotation": quaternion(*rotation), "m_LocalPosition": vector3(*position),
        "m_LocalScale": vector3(*scale), "m_ConstrainProportionsScale": "0",
        "m_Children": [ref(child) for child in children], "m_Father": ref(father),
        "m_LocalEulerAnglesHint": vector3(0, 0, 0)})


def mesh_filter(file_id, owner, mesh):
    return (33, file_id, False, "MeshFilter", {
        "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0), "m_PrefabInstance": ref(0),
        "m_PrefabAsset": ref(0), "m_GameObject": ref(owner), "m_Mesh": mesh})


def mesh_renderer(file_id, owner, materials):
    return (23, file_id, False, "MeshRenderer", {
        "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0), "m_PrefabInstance": ref(0),
        "m_PrefabAsset": ref(0), "m_GameObject": ref(owner), "m_Enabled": "1", "m_CastShadows": "1",
        "m_Materials": materials, "m_SortingOrder": "0"})


def stripped(class_id, file_id, type_name, source, instance):
    return (class_id, file_id, True, type_name, {"m_CorrespondingSourceObject": source, "m_PrefabInstance": ref(instance),
                                                  "m_PrefabAsset": ref(0)})


def modification(target, property_path, value="", object_reference=None):
    return {"target": target, "propertyPath": property_path, "value": value,
            "objectReference": object_reference if object_reference is not None else ref(0)}


def prefab_instance(file_id, parent, source_guid, modifications, removed_components=(), added_objects=(), added_components=()):
    return (1001, file_id, False, "PrefabInstance", {
        "m_ObjectHideFlags": "0", "serializedVersion": "2",
        "m_Modification": {
            "serializedVersion": "3", "m_TransformParent": ref(parent),
            "m_Modifications": modifications,
            "m_RemovedComponents": list(removed_components), "m_RemovedGameObjects": [],
            "m_AddedGameObjects": list(added_objects), "m_AddedComponents": list(added_components)},
        "m_SourcePrefab": ref(100100000, source_guid, 3)})


def lid_prefab():
    return [game_object(100, "Lid", [101]), transform(101, 100, 0, [], position=(0, 0.5, 0))]


LID_IN_BOX = 5000


def box_prefab():
    lid = guid("Assets/Fixture/Prefabs/Lid.prefab")
    # The nested Lid instance's objects, as Box.prefab addresses them: instance fileID XOR source fileID.
    lid_transform = LID_IN_BOX ^ 101
    return [
        game_object(10, "Box", [11, 12, 13]),
        transform(11, 10, 0, [lid_transform]),
        mesh_filter(12, 10, CUBE_MESH),
        mesh_renderer(13, 10, [ref(2100000, guid("Assets/Fixture/Materials/Red.mat"), 2)]),
        prefab_instance(LID_IN_BOX, 11, lid, [
            modification(ref(100, lid, 3), "m_Name", "Box Lid"),
            modification(ref(101, lid, 3), "m_LocalPosition.y", "0.75")]),
        stripped(4, lid_transform, "Transform", ref(101, lid, 3), LID_IN_BOX),
    ]


VARIANT_INSTANCE = 7000


def box_variant_prefab():
    box = guid("Assets/Fixture/Prefabs/Box.prefab")
    return [
        prefab_instance(VARIANT_INSTANCE, 0, box, [
            modification(ref(10, box, 3), "m_Name", "Box Variant"),
            modification(ref(13, box, 3), "m_Materials.Array.data[0]", "",
                         ref(2100000, guid("Assets/Fixture/Materials/RedVariant.mat"), 2))]),
    ]


SCENE_BOX_INSTANCE = 900


def main_scene():
    box = guid("Assets/Fixture/Prefabs/Box.prefab")
    variant = guid("Assets/Fixture/Prefabs/BoxVariant.prefab")
    crate = guid("Assets/Fixture/Models/Crate.fbx")
    # A scene gives a stripped stand-in an id of its own, unlike a prefab file: it is not the instance's nested address.
    box_transform = 901
    spinner = (114, 30, False, "MonoBehaviour", {
        "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0), "m_PrefabInstance": ref(0),
        "m_PrefabAsset": ref(0), "m_GameObject": ref(20), "m_Enabled": "1", "m_EditorHideFlags": "0",
        "m_Script": ref(11500000, guid("Assets/Fixture/Scripts/Spinner.cs"), 3), "m_Name": "",
        "m_EditorClassIdentifier": "", "speed": "90", "target": ref(box_transform)})
    return [
        (29, 1, False, "OcclusionCullingSettings", {"m_ObjectHideFlags": "0", "serializedVersion": "2"}),
        game_object(20, "World", [21, 30]),
        transform(21, 20, 0, [23, box_transform, CRATE_IN_SCENE ^ 400000], position=(0, 1, 0)),
        game_object(22, "On", [23], active="0"),
        transform(23, 22, 21, [], position=(-1.5, 0, 2), rotation=(0, 0.70710677, 0, 0.70710677), scale=(2, 2, 2)),
        spinner,
        prefab_instance(SCENE_BOX_INSTANCE, 21, box, [
            modification(ref(11, box, 3), "m_LocalPosition.x", "3"),
            modification(ref(10, box, 3), "m_IsActive", "1"),
            modification(ref(999, box, 3), "m_Name", "Gone"),
            # A material slot added past the source's one, then an index and a size past what the readers allocate.
            modification(ref(13, box, 3), "m_Materials.Array.data[1]", "", ref(2100000, guid("Assets/Fixture/Materials/RedVariant.mat"), 2)),
            modification(ref(13, box, 3), "m_Materials.Array.data[16777216]", "", ref(2100000, guid("Assets/Fixture/Materials/Red.mat"), 2)),
            modification(ref(13, box, 3), "m_Materials.Array.size", "4000000000")],
            removed_components=[ref(12, box, 3)]),
        stripped(4, box_transform, "Transform", ref(11, box, 3), SCENE_BOX_INSTANCE),
        prefab_instance(910, 0, variant, [modification(ref(7000 ^ 11, variant, 3), "m_LocalPosition.z", "-4")]),
        prefab_instance(CRATE_IN_SCENE, 21, crate, [modification(ref(100000, crate, 3), "m_Name", "Crate One")]),
        stripped(4, CRATE_IN_SCENE ^ 400000, "Transform", ref(400000, crate, 3), CRATE_IN_SCENE),
        game_object(40, "Handle", [41]),
        transform(41, 40, CRATE_IN_SCENE ^ 400000, [], position=(0, 0.25, 0)),
    ]


CRATE_IN_SCENE = 920
# The scene graphs of Main.unity and BoxVariant.prefab, worked out by hand: objects depth first in child order.
ORIGIN = {"x": "0", "y": "0", "z": "0"}
RED_VARIANT = "0f000000000000000000000000000007"
RED = "0f000000000000000000000000000006"
PAST_ARRAY_BOUND = "the property path indexes or sizes an array past 16777216 items"
BOX_VARIANT_OBJECTS = [
    {"path": "Box Variant", "active": True, "components": ["Transform", "MeshFilter", "MeshRenderer"],
     "position": ORIGIN, "materials": [RED_VARIANT]},
    {"path": "Box Variant/Box Lid", "active": True, "components": ["Transform"],
     "position": {"x": "0", "y": "0.75", "z": "0"}, "materials": []},
]
SCENE_OUTLINES = {
    "Assets/Fixture/Scenes/Main.unity": {
        "roots": ["World", "Box Variant"],
        "objects": [
            {"path": "World", "active": True, "components": ["Transform", "MonoBehaviour"],
             "position": {"x": "0", "y": "1", "z": "0"}, "materials": []},
            {"path": "World/On", "active": False, "components": ["Transform"],
             "position": {"x": "-1.5", "y": "0", "z": "2"}, "materials": []},
            {"path": "World/Box", "active": True, "components": ["Transform", "MeshRenderer"],
             "position": {"x": "3", "y": "0", "z": "0"}, "materials": [RED, RED_VARIANT]},
            {"path": "World/Box/Box Lid", "active": True, "components": ["Transform"],
             "position": {"x": "0", "y": "0.75", "z": "0"}, "materials": []},
            {"path": "Box Variant", "active": True, "components": ["Transform", "MeshFilter", "MeshRenderer"],
             "position": {"x": "0", "y": "0", "z": "-4"}, "materials": [RED_VARIANT]},
            {"path": "Box Variant/Box Lid", "active": True, "components": ["Transform"],
             "position": {"x": "0", "y": "0.75", "z": "0"}, "materials": []},
        ],
        "spinner_target": "World/Box",
        "model_instances": [{"model": "Assets/Fixture/Models/Crate.fbx", "parent": "World", "overrides": 1}],
        "attached_to_models": [{"path": "Handle", "model": "Assets/Fixture/Models/Crate.fbx", "file_id": "400000"}],
        "stale_overrides": [
            {"property": "m_Name", "target_file_id": "999", "reason": "the source has no object with the target's fileID"},
            {"property": "m_Materials.Array.data[16777216]", "target_file_id": "13", "reason": PAST_ARRAY_BOUND},
            {"property": "m_Materials.Array.size", "target_file_id": "13", "reason": PAST_ARRAY_BOUND}],
    },
    "Assets/Fixture/Prefabs/BoxVariant.prefab": {
        "roots": ["Box Variant"], "objects": BOX_VARIANT_OBJECTS, "spinner_target": None,
        "model_instances": [], "attached_to_models": [], "stale_overrides": [],
    },
}


def red_material():
    return [(21, 2100000, False, "Material", {
        "serializedVersion": "8", "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0),
        "m_PrefabInstance": ref(0), "m_PrefabAsset": ref(0), "m_Name": "Red", "m_Shader": STANDARD_SHADER,
        "m_Parent": ref(0), "m_ModifiedSerializedProperties": "0", "m_ValidKeywords": ["_EMISSION"],
        "m_InvalidKeywords": [], "m_LightmapFlags": "4", "m_EnableInstancingVariants": "0",
        "m_DoubleSidedGI": "0", "m_CustomRenderQueue": "-1", "stringTagMap": {}, "disabledShaderPasses": [],
        "m_LockedProperties": "",
        "m_SavedProperties": {
            "serializedVersion": "3",
            "m_TexEnvs": [{"_MainTex": {"m_Texture": ref(2800000, guid("Assets/Fixture/Textures/Checker.png"), 3),
                                        "m_Scale": Flow(x="2", y="2"), "m_Offset": Flow(x="0", y="0")}},
                          {"_BumpMap": {"m_Texture": ref(0), "m_Scale": Flow(x="1", y="1"), "m_Offset": Flow(x="0", y="0")}}],
            "m_Ints": [],
            "m_Floats": [{"_Glossiness": "0.25"}, {"_Metallic": "0"}],
            "m_Colors": [{"_Color": Flow(r="1", g="0", b="0", a="1")}, {"_EmissionColor": Flow(r="0", g="0", b="0", a="1")}]},
        "m_BuildTextureStacks": []})]


def red_variant_material():
    return [(21, 2100000, False, "Material", {
        "serializedVersion": "8", "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0),
        "m_PrefabInstance": ref(0), "m_PrefabAsset": ref(0), "m_Name": "RedVariant", "m_Shader": STANDARD_SHADER,
        "m_Parent": ref(2100000, guid("Assets/Fixture/Materials/Red.mat"), 2), "m_ModifiedSerializedProperties": "0",
        "m_ValidKeywords": [], "m_InvalidKeywords": [], "m_LightmapFlags": "4", "m_EnableInstancingVariants": "0",
        "m_DoubleSidedGI": "0", "m_CustomRenderQueue": "-1", "stringTagMap": {}, "disabledShaderPasses": [],
        "m_LockedProperties": "",
        "m_SavedProperties": {"serializedVersion": "3", "m_TexEnvs": [], "m_Ints": [],
                              "m_Floats": [{"_Glossiness": "0.75"}], "m_Colors": []},
        "m_BuildTextureStacks": []})]


def door_controller():
    clip = ref(7400000, guid("Assets/Fixture/Animation/Door.anim"), 2)
    return [
        (91, 9100000, False, "AnimatorController", {
            "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0), "m_PrefabInstance": ref(0),
            "m_PrefabAsset": ref(0), "m_Name": "Door", "serializedVersion": "5",
            "m_AnimatorParameters": [{"m_Name": "Open", "m_Type": "4", "m_DefaultFloat": "0", "m_DefaultInt": "0",
                                      "m_DefaultBool": "0", "m_Controller": ref(0)}],
            "m_AnimatorLayers": [{"serializedVersion": "5", "m_Name": "Base Layer", "m_StateMachine": ref(-4400000000000000001),
                                  "m_Mask": ref(0), "m_Motions": [], "m_Behaviours": [], "m_BlendingMode": "0",
                                  "m_SyncedLayerIndex": "-1", "m_DefaultWeight": "0", "m_IKPass": "0",
                                  "m_SyncedLayerAffectsTiming": "0", "m_Controller": ref(9100000)}]}),
        (1107, -4400000000000000001, False, "AnimatorStateMachine", {
            "serializedVersion": "6", "m_ObjectHideFlags": "1", "m_CorrespondingSourceObject": ref(0),
            "m_PrefabInstance": ref(0), "m_PrefabAsset": ref(0), "m_Name": "Base Layer",
            "m_ChildStates": [{"serializedVersion": "1", "m_State": ref(1102000000000000002),
                               "m_Position": Flow(x="200", y="0", z="0")}],
            "m_ChildStateMachines": [], "m_AnyStateTransitions": [], "m_EntryTransitions": [],
            "m_StateMachineTransitions": {}, "m_StateMachineBehaviours": [],
            "m_DefaultState": ref(1102000000000000002)}),
        (1102, 1102000000000000002, False, "AnimatorState", {
            "serializedVersion": "6", "m_ObjectHideFlags": "1", "m_CorrespondingSourceObject": ref(0),
            "m_PrefabInstance": ref(0), "m_PrefabAsset": ref(0), "m_Name": "Swing", "m_Speed": "1",
            "m_Transitions": [], "m_StateMachineBehaviours": [], "m_Motion": clip, "m_Tag": ""}),
    ]


def door_clip():
    return [(74, 7400000, False, "AnimationClip", {
        "m_ObjectHideFlags": "0", "m_CorrespondingSourceObject": ref(0), "m_PrefabInstance": ref(0),
        "m_PrefabAsset": ref(0), "m_Name": "Door", "serializedVersion": "7", "m_Legacy": "0",
        "m_RotationCurves": [], "m_PositionCurves": [], "m_ScaleCurves": [],
        "m_FloatCurves": [{"curve": {"serializedVersion": "2", "m_Curve": [
            {"serializedVersion": "3", "time": "0", "value": "0", "inSlope": "0", "outSlope": "0", "tangentMode": "136",
             "weightedMode": "0", "inWeight": "0.33333334", "outWeight": "0.33333334"},
            {"serializedVersion": "3", "time": "1", "value": "90", "inSlope": "0", "outSlope": "0", "tangentMode": "136",
             "weightedMode": "0", "inWeight": "0.33333334", "outWeight": "0.33333334"}],
            "m_PreInfinity": "2", "m_PostInfinity": "2", "m_RotationOrder": "4"},
            "attribute": "localEulerAnglesRaw.y", "path": "Hinge/Door", "classID": "4", "script": ref(0)}],
        "m_SampleRate": "60", "m_WrapMode": "0", "m_Events": []})]


# Written as text: the quoting and folding cases. Each value is what YAML 1.1 reads the text as.
STRINGS_TEXT = """%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &11400000
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_Name: Strings
  plainWithColon: a:b
  plainFolded: first line
    second line

    after a blank line
  singleQuoted: 'it''s # not a comment'
  singleFolded: 'one
    two'
  doubleEscapes: "tab\\tquote\\" backslash\\\\ unicode\\u00e9 hex\\x41"
  namedEscapes: "\\N\\_\\L\\P\\e\\0\\a\\b\\v\\f\\r\\/\\ \\U0001F600"
  doubleJoined: "joined\\
    together"
  escapedBeforeBreak: "tab\\t
    next"
  spacesBeforeBreak: 'a   
    b'
  empty:
  emptyQuoted: ''
  onWord: On
  nullWord: Null
  numberText: 007
  negativeKey:
    -5: minus five
  nestedFlow: {a: [1, 2, {b: c}], d: }
  emptyFlow: {}
  emptyList: []
  list:
  - one
  - - nested
    - pair
  -
    deep: value
  trailingComment: value # a comment
"""
STRINGS_TREE = {
    "m_ObjectHideFlags": "0", "m_Name": "Strings", "plainWithColon": "a:b",
    "plainFolded": "first line second line\nafter a blank line",
    "singleQuoted": "it's # not a comment", "singleFolded": "one two",
    "doubleEscapes": "tab\tquote\" backslash\\ unicode\u00e9 hexA",
    "namedEscapes": "\x85\xa0\u2028\u2029\x1b\0\a\b\v\f\r/ \U0001F600",
    "doubleJoined": "joinedtogether", "escapedBeforeBreak": "tab\t next", "spacesBeforeBreak": "a b", "empty": "", "emptyQuoted": "", "onWord": "On", "nullWord": "Null",
    "numberText": "007", "negativeKey": {"-5": "minus five"},
    "nestedFlow": {"a": ["1", "2", {"b": "c"}], "d": ""}, "emptyFlow": {}, "emptyList": [],
    "list": ["one", ["nested", "pair"], {"deep": "value"}], "trailingComment": "value",
}


# Unity 5's repeated `data:` keys: every entry is kept in order, where a general YAML loader keeps only the last.
LEGACY_MATERIAL_TEXT = """%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!21 &2100000
Material:
  serializedVersion: 6
  m_PrefabParentObject: {fileID: 0}
  m_PrefabInternal: {fileID: 0}
  m_Name: Legacy
  m_ShaderKeywords: 
  m_SavedProperties:
    serializedVersion: 2
    m_Floats:
      data:
        first:
          name: _Glossiness
        second: 0.5
      data:
        first:
          name: _Metallic
        second: 0
"""
LEGACY_MATERIAL_TREE = {
    "serializedVersion": "6", "m_PrefabParentObject": {"fileID": "0"}, "m_PrefabInternal": {"fileID": "0"},
    "m_Name": "Legacy", "m_ShaderKeywords": "",
    "m_SavedProperties": {"serializedVersion": "2", "m_Floats": {"$entries": [
        ["data", {"first": {"name": "_Glossiness"}, "second": "0.5"}],
        ["data", {"first": {"name": "_Metallic"}, "second": "0"}]]}},
}
# Unity 4's property sheets, and the keyword string and tag map older material files carry.
UNITY4_MATERIAL_TEXT = """%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!21 &2100000
Material:
  serializedVersion: 6
  m_PrefabParentObject: {fileID: 0}
  m_PrefabInternal: {fileID: 0}
  m_Name: Unity4
  m_Shader: {fileID: 10752, guid: 0000000000000000f000000000000000, type: 0}
  m_ShaderKeywords: _ALPHATEST_ON _EMISSION
  m_LightmapFlags: 5
  m_CustomRenderQueue: 2450
  stringTagMap:
    RenderType: TransparentCutout
  m_SavedProperties:
    serializedVersion: 2
    m_TexEnvs:
      data:
        first:
          name: _MainTex
        second:
          m_Texture: {fileID: 2800000, guid: 0f00000000000000000000000000000e, type: 3}
          m_Scale: {x: 2, y: 3}
          m_Offset: {x: 0.5, y: 0}
      data:
        first:
          name: _BumpMap
        second:
          m_Texture: {fileID: 0}
          m_Scale: {x: 1, y: 1}
          m_Offset: {x: 0, y: 0}
    m_Floats:
      data:
        first:
          name: _Cutoff
        second: 0.5
    m_Colors:
      data:
        first:
          name: _Color
        second: {r: 1, g: 0.5, b: 0.25, a: 1}
"""


# Unity 5's property lists of first and second pairs, and a keyword list where older files write a string.
UNITY5_PAIRS_MATERIAL_TEXT = """%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!21 &2100000
Material:
  serializedVersion: 6
  m_ObjectHideFlags: 0
  m_PrefabParentObject: {fileID: 0}
  m_PrefabInternal: {fileID: 0}
  m_Name: Unity5Pairs
  m_Shader: {fileID: 4800000, guid: 0f00000000000000000000000000000f, type: 3}
  m_ShaderKeywords: []
  m_LightmapFlags: 4
  m_CustomRenderQueue: -1
  stringTagMap: {}
  m_SavedProperties:
    serializedVersion: 2
    m_TexEnvs:
    - first:
        name: _BumpMap
      second:
        m_Texture: {fileID: 2800000, guid: 0f00000000000000000000000000000e, type: 3}
        m_Scale: {x: 1, y: 1}
        m_Offset: {x: 0, y: 0}
    m_Floats:
    - first:
        name: _Glossiness
      second: 0.5
    m_Colors:
    - first:
        name: _Color
      second: {r: 0.25, g: 0.5, b: 0.75, a: 1}
"""


# A Unity 2020 importer with sprite, normal map and platform settings, and one from Unity 4 with the older keys.
TEXTURE_IMPORTER_TEXT = """fileFormatVersion: 2
guid: 0f00000000000000000000000000000a
TextureImporter:
  internalIDToNameTable: []
  externalObjects: {}
  serializedVersion: 12
  mipmaps:
    mipMapMode: 0
    enableMipMap: 1
    sRGBTexture: 1
    linearTexture: 0
    fadeOut: 0
    borderMipMap: 0
    mipMapsPreserveCoverage: 0
    alphaTestReferenceValue: 0.5
    mipMapFadeDistanceStart: 1
    mipMapFadeDistanceEnd: 3
  bumpmap:
    convertToNormalMap: 0
    externalNormalMap: 0
    heightScale: 0.25
    normalMapFilter: 0
    flipGreenChannel: 1
  isReadable: 1
  streamingMipmaps: 1
  vTOnly: 0
  grayScaleToAlpha: 0
  generateCubemap: 6
  textureFormat: 1
  maxTextureSize: 1024
  textureSettings:
    serializedVersion: 2
    filterMode: 2
    aniso: 16
    mipBias: -100
    wrapU: 0
    wrapV: 1
    wrapW: -1
  nPOTScale: 0
  lightmap: 0
  compressionQuality: 50
  spriteMode: 1
  spriteExtrude: 1
  spriteMeshType: 1
  alignment: 0
  spritePivot: {x: .5, y: .25}
  spritePixelsToUnits: 100
  spriteBorder: {x: 1, y: 2, z: 3, w: 4}
  spriteGenerateFallbackPhysicsShape: 1
  alphaUsage: 1
  alphaIsTransparency: 1
  spriteTessellationDetail: -1
  textureType: 8
  textureShape: 1
  singleChannelComponent: 0
  platformSettings:
  - serializedVersion: 3
    buildTarget: DefaultTexturePlatform
    maxTextureSize: 1024
    resizeAlgorithm: 0
    textureFormat: -1
    textureCompression: 1
    compressionQuality: 50
    crunchedCompression: 0
    allowsAlphaSplitting: 0
    overridden: 0
  - serializedVersion: 3
    buildTarget: Android
    maxTextureSize: 256
    resizeAlgorithm: 1
    textureFormat: 50
    textureCompression: 2
    compressionQuality: 100
    crunchedCompression: 1
    allowsAlphaSplitting: 0
    overridden: 1
  spriteSheet:
    serializedVersion: 2
    sprites: []
    outline: []
    nameFileIdTable: {}
  userData:
  assetBundleName:
  assetBundleVariant:
"""
TEXTURE_IMPORTER_OLD_TEXT = """fileFormatVersion: 2
guid: 0f00000000000000000000000000000b
TextureImporter:
  serializedVersion: 2
  mipmaps:
    mipMapMode: 0
    enableMipMap: 1
    linearTexture: 1
    correctGamma: 0
    fadeOut: 0
    borderMipMap: 0
    mipMapFadeDistanceStart: 1
    mipMapFadeDistanceEnd: 3
  bumpmap:
    convertToNormalMap: 0
    externalNormalMap: 0
    heightScale: .25
    normalMapFilter: 0
  isReadable: 0
  grayScaleToAlpha: 0
  generateCubemap: 0
  seamlessCubemap: 0
  textureFormat: -1
  maxTextureSize: 512
  textureSettings:
    filterMode: -1
    aniso: -1
    mipBias: -1
    wrapMode: 1
  nPOTScale: 1
  lightmap: 0
  compressionQuality: 50
  spriteMode: 0
  spriteExtrude: 1
  spriteMeshType: 1
  alignment: 0
  spritePivot: {x: 0.5, y: 0.5}
  spriteBorder: {x: 0, y: 0, z: 0, w: 0}
  spritePixelsToUnits: 100
  alphaIsTransparency: 0
  textureType: 2
  buildTargetSettings: []
  spriteSheet:
    sprites: []
  spritePackingTag:
  userData:
"""


def texture_importer_outline(guid_text, serialized_version, **groups):
    """What a reader returns for an importer that holds nothing, with the settings a file gives laid over it."""
    outline = {
        "guid": guid_text, "serialized_version": serialized_version,
        "settings": dict.fromkeys(["texture_type", "texture_shape", "alpha_usage", "alpha_is_transparency", "is_readable",
                                   "npot_scale", "streaming_mipmaps", "single_channel_component", "gray_scale_to_alpha",
                                   "generate_cubemap", "max_texture_size", "texture_format", "compression_quality"]),
        "mipmaps": dict.fromkeys(["enable", "mode", "srgb", "linear", "preserve_coverage", "alpha_test_reference_value",
                                  "fade_out", "border"]),
        "sampler": dict.fromkeys(["filter_mode", "aniso", "mip_bias", "wrap_mode", "wrap_u", "wrap_v", "wrap_w"]),
        "normal_map": dict.fromkeys(["convert_to_normal_map", "height_scale", "normal_map_filter", "flip_green_channel"]),
        "sprite": dict.fromkeys(["mode", "pixels_to_units", "mesh_type", "extrude", "generate_fallback_physics_shape",
                                 "pivot_x", "pivot_y", "border_x", "border_y", "border_z", "border_w"]),
        "platforms": [],
    }
    for group, values in groups.items():
        if group == "platforms":
            outline[group] = [dict.fromkeys(["build_target", "max_texture_size", "texture_format", "texture_compression",
                                             "compression_quality", "crunched_compression", "overridden",
                                             "resize_algorithm"], None) | platform for platform in values]
        else:
            outline[group].update(values)
    return outline


def texture_importer_outlines():
    """The importers worked out by hand from the values the fixtures write, keyed by their path under the fixtures."""
    return {
        "project/Assets/Fixture/Textures/Checker.png.meta": texture_importer_outline(
            "0f000000000000000000000000000008", "12",
            settings={"texture_type": "0", "texture_shape": "1", "alpha_usage": "1", "alpha_is_transparency": "0",
                      "is_readable": "0", "npot_scale": "1", "max_texture_size": "2048", "texture_format": "1",
                      "compression_quality": "50"},
            mipmaps={"enable": "1", "mode": "0", "srgb": "0", "linear": "0"},
            sampler={"filter_mode": "0", "aniso": "1", "mip_bias": "0", "wrap_u": "1", "wrap_v": "0", "wrap_w": "0"},
            sprite={"mode": "0"}),
        "legacy/Texture.png.meta": texture_importer_outline(
            "0f00000000000000000000000000000a", "12",
            settings={"texture_type": "8", "texture_shape": "1", "alpha_usage": "1", "alpha_is_transparency": "1",
                      "is_readable": "1", "npot_scale": "0", "streaming_mipmaps": "1", "single_channel_component": "0",
                      "gray_scale_to_alpha": "0", "generate_cubemap": "6", "max_texture_size": "1024",
                      "texture_format": "1", "compression_quality": "50"},
            mipmaps={"enable": "1", "mode": "0", "srgb": "1", "linear": "0", "preserve_coverage": "0",
                     "alpha_test_reference_value": "0.5", "fade_out": "0", "border": "0"},
            sampler={"filter_mode": "2", "aniso": "16", "mip_bias": "-100", "wrap_u": "0", "wrap_v": "1", "wrap_w": "-1"},
            normal_map={"convert_to_normal_map": "0", "height_scale": "0.25", "normal_map_filter": "0",
                        "flip_green_channel": "1"},
            sprite={"mode": "1", "pixels_to_units": "100", "mesh_type": "1", "extrude": "1",
                    "generate_fallback_physics_shape": "1", "pivot_x": ".5", "pivot_y": ".25", "border_x": "1",
                    "border_y": "2", "border_z": "3", "border_w": "4"},
            platforms=[{"build_target": "DefaultTexturePlatform", "max_texture_size": "1024", "texture_format": "-1",
                        "texture_compression": "1", "compression_quality": "50", "crunched_compression": "0",
                        "overridden": "0", "resize_algorithm": "0"},
                       {"build_target": "Android", "max_texture_size": "256", "texture_format": "50",
                        "texture_compression": "2", "compression_quality": "100", "crunched_compression": "1",
                        "overridden": "1", "resize_algorithm": "1"}]),
        "legacy/TextureOld.png.meta": texture_importer_outline(
            "0f00000000000000000000000000000b", "2",
            settings={"texture_type": "2", "is_readable": "0", "npot_scale": "1", "gray_scale_to_alpha": "0",
                      "generate_cubemap": "0", "max_texture_size": "512", "texture_format": "-1",
                      "compression_quality": "50", "alpha_is_transparency": "0"},
            mipmaps={"enable": "1", "mode": "0", "linear": "1", "fade_out": "0", "border": "0"},
            sampler={"filter_mode": "-1", "aniso": "-1", "mip_bias": "-1", "wrap_mode": "1"},
            normal_map={"convert_to_normal_map": "0", "height_scale": ".25", "normal_map_filter": "0"},
            sprite={"mode": "0", "pixels_to_units": "100", "mesh_type": "1", "extrude": "1", "pivot_x": "0.5",
                    "pivot_y": "0.5", "border_x": "0", "border_y": "0", "border_z": "0", "border_w": "0"}),
    }


# Each is a valid .meta a TextureImporter reader still refuses, named for the rule it breaks.
MALFORMED_TEXTURE_IMPORTERS = {
    "no_texture_importer.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nDefaultImporter:\n  userData:\n",
    "importer_without_guid.meta": "fileFormatVersion: 2\nTextureImporter:\n  serializedVersion: 12\n",
    "mipmaps_not_a_mapping.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nTextureImporter:\n  mipmaps: 1\n",
    "setting_not_a_scalar.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nTextureImporter:\n  textureType: {a: 1}\n",
    "sampler_setting_not_a_scalar.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nTextureImporter:\n  textureSettings:\n    wrapU: [1]\n",
    "platform_settings_not_a_list.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nTextureImporter:\n  platformSettings: 3\n",
    "platform_item_not_a_mapping.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nTextureImporter:\n  platformSettings:\n  - 3\n",
    "platform_setting_not_a_scalar.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nTextureImporter:\n  platformSettings:\n  - buildTarget: {a: 1}\n",
}


# A ModelImporter .meta with a humanoid description: two bones, a skeleton that names its parents, and the tuning values.
HUMAN_DESCRIPTION_TEXT = """fileFormatVersion: 2
guid: 0f000000000000000000000000000012
ModelImporter:
  serializedVersion: 22200
  humanDescription:
    serializedVersion: 3
    human:
    - boneName: Hips
      humanName: Hips
      limit:
        min: {x: 0, y: 0, z: 0}
        max: {x: 0, y: 0, z: 0}
        value: {x: 0, y: 0, z: 0}
        length: 0
        modified: 0
    - boneName: Arm.L
      humanName: LeftUpperArm
      limit:
        min: {x: -60, y: -30, z: -20}
        max: {x: 60, y: 30, z: 20}
        value: {x: 0, y: 0, z: 0}
        length: 0.25
        modified: 1
    skeleton:
    - name: Character
      parentName:
      position: {x: 0, y: 0, z: 0}
      rotation: {x: 0, y: 0, z: 0, w: 1}
      scale: {x: 1, y: 1, z: 1}
    - name: Hips
      parentName: Character
      position: {x: -0, y: .41803354, z: 2.661807e-09}
      rotation: {x: -.707106829, y: 0, z: -0, w: .707106829}
      scale: {x: 1, y: 1, z: 1}
    armTwist: 0.5
    foreArmTwist: .5
    upperLegTwist: 0.5
    legTwist: 0.5
    armStretch: 0.05
    legStretch: 0.05
    feetSpacing: 0
    globalScale: 1
    rootMotionBoneName: Hips
    hasTranslationDoF: 0
    hasExtraRoot: 1
    skeletonHasParents: 1
  lastHumanDescriptionAvatarSource: {instanceID: 0}
  animationType: 3
  avatarSetup: 1
  userData:
"""
# Unity 5.0 wrote no serializedVersion, named no parents, marked each transform, and kept a root motion rotation.
HUMAN_DESCRIPTION_OLD_TEXT = """fileFormatVersion: 2
guid: 0f000000000000000000000000000013
ModelImporter:
  copyAvatar: 0
  humanDescription:
    human: []
    skeleton:
    - name: Rig
      position: {x: 0, y: 0, z: 0}
      rotation: {x: 0, y: 0, z: 0, w: 1}
      scale: {x: 1, y: 1, z: 1}
      transformModified: 1
    armTwist: 0.5
    foreArmTwist: 0.42
    rootMotionBoneName:
    rootMotionBoneRotation: {x: 0, y: 0, z: 0, w: 1}
  animationType: 2
"""
HUMAN_VECTOR_KEYS = {"position": ("x", "y", "z"), "rotation": ("x", "y", "z", "w"), "scale": ("x", "y", "z")}
HUMAN_SETTING_NAMES = ["arm_twist", "fore_arm_twist", "upper_leg_twist", "leg_twist", "arm_stretch", "leg_stretch",
                       "feet_spacing", "global_scale", "root_motion_bone_name", "has_translation_dof", "has_extra_root",
                       "skeleton_has_parents"]


def vector_outline(*components, w=None):
    outline = dict(zip(("x", "y", "z"), components))
    if w is not None:
        outline["w"] = w
    return outline


def human_description_outlines():
    """The descriptions worked out by hand from the values the fixtures write, keyed by their path under the fixtures."""
    zero = vector_outline("0", "0", "0")
    one = vector_outline("1", "1", "1")
    return {
        "legacy/Human.fbx.meta": {
            "guid": "0f000000000000000000000000000012", "serialized_version": "3",
            "importer": {"animation_type": "3", "avatar_setup": "1", "copy_avatar": None},
            "settings": {"arm_twist": "0.5", "fore_arm_twist": ".5", "upper_leg_twist": "0.5", "leg_twist": "0.5",
                         "arm_stretch": "0.05", "leg_stretch": "0.05", "feet_spacing": "0", "global_scale": "1",
                         "root_motion_bone_name": "Hips", "has_translation_dof": "0", "has_extra_root": "1",
                         "skeleton_has_parents": "1"},
            "root_motion_bone_rotation": None,
            "human": [
                {"bone_name": "Hips", "human_name": "Hips",
                 "limit": {"min": zero, "max": zero, "value": zero, "length": "0", "modified": "0"}},
                {"bone_name": "Arm.L", "human_name": "LeftUpperArm",
                 "limit": {"min": vector_outline("-60", "-30", "-20"), "max": vector_outline("60", "30", "20"),
                           "value": zero, "length": "0.25", "modified": "1"}},
            ],
            "skeleton": [
                {"name": "Character", "parent_name": "", "position": zero, "rotation": vector_outline("0", "0", "0", w="1"),
                 "scale": one, "transform_modified": None},
                {"name": "Hips", "parent_name": "Character", "position": vector_outline("-0", ".41803354", "2.661807e-09"),
                 "rotation": vector_outline("-.707106829", "0", "-0", w=".707106829"), "scale": one,
                 "transform_modified": None},
            ],
        },
        "legacy/HumanOld.fbx.meta": {
            "guid": "0f000000000000000000000000000013", "serialized_version": None,
            "importer": {"animation_type": "2", "avatar_setup": None, "copy_avatar": "0"},
            "settings": dict.fromkeys(HUMAN_SETTING_NAMES) | {"arm_twist": "0.5", "fore_arm_twist": "0.42",
                                                                "root_motion_bone_name": ""},
            "root_motion_bone_rotation": vector_outline("0", "0", "0", w="1"),
            "human": [],
            "skeleton": [{"name": "Rig", "parent_name": None, "position": zero,
                          "rotation": vector_outline("0", "0", "0", w="1"), "scale": one, "transform_modified": "1"}],
        },
    }


HUMAN_FILE_HEAD = "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nModelImporter:\n  humanDescription:\n"
# Each is a valid .meta a humanDescription reader still refuses, named for the rule it breaks.
MALFORMED_HUMAN_DESCRIPTIONS = {
    "no_model_importer.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nDefaultImporter:\n  userData:\n",
    "no_human_description.meta": "fileFormatVersion: 2\nguid: 0f00000000000000000000000000000c\nModelImporter:\n  animationType: 3\n",
    "description_without_guid.meta": "fileFormatVersion: 2\nModelImporter:\n  humanDescription:\n    human: []\n",
    "human_not_a_list.meta": HUMAN_FILE_HEAD + "    human: 3\n",
    "human_item_not_a_mapping.meta": HUMAN_FILE_HEAD + "    human:\n    - 3\n",
    "human_without_bone_name.meta": HUMAN_FILE_HEAD + "    human:\n    - humanName: Hips\n      limit: {}\n",
    "human_without_limit.meta": HUMAN_FILE_HEAD + "    human:\n    - boneName: Hips\n      humanName: Hips\n",
    "limit_without_min.meta": HUMAN_FILE_HEAD
    + "    human:\n    - boneName: Hips\n      humanName: Hips\n      limit:\n        max: {x: 0, y: 0, z: 0}\n"
    "        value: {x: 0, y: 0, z: 0}\n",
    "limit_vector_without_z.meta": HUMAN_FILE_HEAD
    + "    human:\n    - boneName: Hips\n      humanName: Hips\n      limit:\n        min: {x: 0, y: 0}\n"
    "        max: {x: 0, y: 0, z: 0}\n        value: {x: 0, y: 0, z: 0}\n",
    "skeleton_not_a_list.meta": HUMAN_FILE_HEAD + "    skeleton: 3\n",
    "skeleton_without_name.meta": HUMAN_FILE_HEAD + "    skeleton:\n    - position: {x: 0, y: 0, z: 0}\n",
    "skeleton_rotation_without_w.meta": HUMAN_FILE_HEAD
    + "    skeleton:\n    - name: Rig\n      position: {x: 0, y: 0, z: 0}\n      rotation: {x: 0, y: 0, z: 0}\n"
    "      scale: {x: 1, y: 1, z: 1}\n",
    "human_setting_not_a_scalar.meta": HUMAN_FILE_HEAD + "    armTwist: {a: 1}\n",
    "root_motion_rotation_not_a_mapping.meta": HUMAN_FILE_HEAD + "    rootMotionBoneRotation: 3\n",
}


# A skinned triangle with three vertex streams (float32, unorm8 beside float32, float32 beside uint32), one blend shape
# frame, one bind pose and one bone box, so each decoded format and the stream alignment are in play.
MESH_STREAM_ZERO = struct.pack("<18f", 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 1)
MESH_STREAM_ONE = b"".join(
    bytes(color) + struct.pack("<2f", *uv)
    for color, uv in (((255, 0, 0, 255), (0, 0)), ((0, 255, 0, 255), (1, 0)), ((0, 0, 255, 255), (0, 1))))
MESH_STREAM_TWO = b"".join(
    struct.pack("<4f4I", 1, 0, 0, 0, bone, 0, 0, 0) for bone in range(3))
MESH_VERTEX_DATA = (MESH_STREAM_ZERO + bytes(8) + MESH_STREAM_ONE + bytes(12) + MESH_STREAM_TWO)
MESH_CHANNEL_SLOTS = [(0, 0, 0, 3), (0, 12, 0, 3), (0, 0, 0, 0), (1, 0, 2, 4), (1, 4, 0, 2)] + [(0, 0, 0, 0)] * 7 + [(2, 0, 0, 4), (2, 16, 10, 4)]


def mesh_channels_text(slots):
    return "".join(f"    - stream: {s}\n      offset: {o}\n      format: {f}\n      dimension: {d}\n" for s, o, f, d in slots)


def mesh_asset_text(compression="0", stream_size="0", index_format="0", slots=None, vertex_data=None, data_size=None,
                    index_hex="000001000200", sub_mesh_count="3", sub_mesh_first_byte="0", vertex_count="3",
                    with_shapes=True, shape_vertex_extra="      tangent: {x: 0, y: 0, z: 0}\n"):
    slots = MESH_CHANNEL_SLOTS if slots is None else slots
    vertex_data = MESH_VERTEX_DATA if vertex_data is None else vertex_data
    data_size = len(vertex_data) if data_size is None else data_size
    shapes = (
        "    vertices:\n    - vertex: {x: 0, y: 0, z: .5}\n      normal: {x: 0, y: 0, z: 0}\n" + shape_vertex_extra +
        "      index: 1\n    shapes:\n    - firstVertex: 0\n      vertexCount: 1\n      hasNormals: 0\n      hasTangents: 0\n"
        "    channels:\n    - name: Smile\n      nameHash: 123\n      frameIndex: 0\n      frameCount: 1\n"
        "    fullWeights:\n    - 100\n"
        if with_shapes else "    vertices: []\n    shapes: []\n    channels: []\n    fullWeights: []\n")
    bind_pose = "  m_BindPose:\n  - " + "\n    ".join(f"e{r}{c}: {1 if r == c else 0}" for r in range(4) for c in range(4)) + "\n" if with_shapes else "  m_BindPose: []\n"
    bones = ("  m_BonesAABB:\n  - m_Min: {x: -1, y: -1, z: -1}\n    m_Max: {x: 1, y: 1, z: 1}\n" if with_shapes
             else "  m_BonesAABB: []\n")
    return (
        "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!43 &4300000\nMesh:\n  m_ObjectHideFlags: 0\n"
        "  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n"
        "  m_Name: Triangle\n  serializedVersion: 11\n  m_SubMeshes:\n  - serializedVersion: 2\n"
        f"    firstByte: {sub_mesh_first_byte}\n    indexCount: {sub_mesh_count}\n    topology: 0\n    baseVertex: 0\n    firstVertex: 0\n"
        "    vertexCount: 3\n    localAABB:\n      m_Center: {x: .5, y: .5, z: 0}\n      m_Extent: {x: .5, y: .5, z: 0}\n"
        "  m_Shapes:\n" + shapes + bind_pose +
        ("  m_BoneNameHashes: 2ccffd86\n  m_RootBoneNameHash: 2264780588\n" if with_shapes else "  m_BoneNameHashes: \n  m_RootBoneNameHash: 0\n") +
        bones + f"  m_MeshCompression: {compression}\n  m_IsReadable: 1\n  m_KeepVertices: 1\n  m_KeepIndices: 1\n"
        f"  m_IndexFormat: {index_format}\n  m_IndexBuffer: {index_hex}\n  m_VertexData:\n    serializedVersion: 3\n"
        f"    m_VertexCount: {vertex_count}\n    m_Channels:\n" + mesh_channels_text(slots) +
        f"    m_DataSize: {data_size}\n    _typelessdata: {vertex_data.hex()}\n  m_LocalAABB:\n"
        "    m_Center: {x: .5, y: .5, z: 0}\n    m_Extent: {x: .5, y: .5, z: 0}\n  m_StreamData:\n"
        f"    serializedVersion: 2\n    offset: 0\n    size: {stream_size}\n    path: \n")


# Three indices of 32 bits and one float32 channel, with nothing skinned.
MESH_WIDE_TEXT = mesh_asset_text(
    index_format="1", index_hex="000000000100000002000000", with_shapes=False,
    slots=[(0, 0, 0, 3)] + [(0, 0, 0, 0)] * 13, vertex_data=struct.pack("<9f", 0, 0, 0, 1, 0, 0, 0, 1, 0))
MESH_SLOTS_WITHOUT_ONE = MESH_CHANNEL_SLOTS[:-1]
MESH_UNKNOWN_FORMAT_SLOTS = [(0, 0, 12, 3)] + MESH_CHANNEL_SLOTS[1:]
MESH_TWO_DOCUMENTS = mesh_asset_text() + mesh_asset_text().split("\n", 2)[2].replace("&4300000", "&4300001")
MALFORMED_MESHES = {
    "mesh_none.asset": MESH_WIDE_TEXT.replace("--- !u!43 &4300000\nMesh:", "--- !u!21 &4300000\nMaterial:"),
    "mesh_twice.asset": MESH_TWO_DOCUMENTS,
    "mesh_compression_section_missing.asset": mesh_asset_text(compression="2"),
    "mesh_external_stream.asset": mesh_asset_text(stream_size="8"),
    "mesh_index_format_two.asset": mesh_asset_text(index_format="2"),
    "mesh_index_hex_odd.asset": mesh_asset_text(index_hex="00000100020"),
    "mesh_index_width.asset": mesh_asset_text(index_hex="0000010002"),
    "mesh_sub_mesh_past_indices.asset": mesh_asset_text(sub_mesh_count="4"),
    "mesh_data_size_differs.asset": mesh_asset_text(data_size=len(MESH_VERTEX_DATA) - 1),
    "mesh_streams_differ.asset": mesh_asset_text(vertex_data=MESH_VERTEX_DATA[:-8]),
    "mesh_vertex_format_unknown.asset": mesh_asset_text(slots=MESH_UNKNOWN_FORMAT_SLOTS),
    "mesh_dimension_five.asset": mesh_asset_text(slots=[(0, 0, 0, 5)] + MESH_CHANNEL_SLOTS[1:]),
    "mesh_thirteen_channels.asset": mesh_asset_text(slots=MESH_SLOTS_WITHOUT_ONE),
    "mesh_shape_without_tangent.asset": mesh_asset_text(shape_vertex_extra=""),
}


COMPRESSED_BASE_FILE = "unity_made/CompressedMedium.asset"
COMPRESSED_TRIANGLES = "      m_Data: 20882086186490428a29e698830e4a28a9a4965a6cb1c69a6beeb9071f8c30ca2827\n"
COMPRESSED_EMPTY_WEIGHTS = "    m_Weights:\n      m_NumItems: 0\n      m_Data: \n      m_BitSize: 0\n"
COMPRESSED_EDITS = {
    "mesh_compressed_weights.asset": (COMPRESSED_EMPTY_WEIGHTS, "    m_Weights:\n      m_NumItems: 8\n      m_Data: ff\n      m_BitSize: 1\n"),
    "mesh_compressed_uv_info.asset": ("m_UVInfo: 5", "m_UVInfo: 6"),
    "mesh_compressed_data_short.asset": (COMPRESSED_TRIANGLES, COMPRESSED_TRIANGLES[:-3] + "\n"),
    "mesh_compressed_level_four.asset": ("m_MeshCompression: 2", "m_MeshCompression: 4"),
    "mesh_compressed_triangle_past_vertices.asset": (COMPRESSED_TRIANGLES, COMPRESSED_TRIANGLES.replace("m_Data: 20", "m_Data: ff")),
}


def compressed_malformed_meshes(fixtures_folder):
    """Each refusal is the Unity-made compressed mesh with one edit, so it fails for that reason alone."""
    base = (fixtures_folder / COMPRESSED_BASE_FILE).read_text(encoding="utf-8")
    meshes = {}
    for name, (old, new) in COMPRESSED_EDITS.items():
        assert base.count(old) == 1, (name, old)
        meshes[name] = base.replace(old, new)
    return meshes


CONVERT_ASYMMETRIC_FILE = "unity_made/ConvertAsymmetric.asset"
CONVERT_SKINNED_FILE = "unity_made/ConvertSkinned.asset"
SECOND_SUB_MESH = "    firstByte: 24\n    indexCount: 3\n    topology: 0\n"
SKINNED_SECOND_BIND_POSE_START = "  - e00: 0.8660254\n"
SKINNED_BIND_POSES_END = "  m_BoneNameHashes:"
SHAPE_INDEX_FIRST = "      index: 1\n"
SHAPE_INDEX_SECOND = "      index: 2\n"
BONE_HASHES_EMPTY = "  m_BoneNameHashes: \n"
AMBIGUOUS_PAIR = ("plumless", "buckeroo")


def crc32_little_endian_hex(path):
    return zlib.crc32(path.encode("utf-8")).to_bytes(4, "little").hex()


def hashed_skinned_meshes(fixtures_folder):
    """The Unity-made skinned mesh with the hashes of its bone paths filled in the way Unity stores them."""
    skinned = (fixtures_folder / CONVERT_SKINNED_FILE).read_text(encoding="utf-8")
    assert skinned.count(BONE_HASHES_EMPTY) == 1
    hashed = {"Root": ("Root", "Root/Child"), "Ambiguous": (AMBIGUOUS_PAIR[0], "Root/Child")}
    return {f"ConvertSkinned{name}.asset": skinned.replace(BONE_HASHES_EMPTY, "  m_BoneNameHashes: " + "".join(map(crc32_little_endian_hex, paths)) + "\n")
            for name, paths in hashed.items()}


BONE_PATH_CASES = [
    {"file": "legacy/ConvertSkinnedRoot.asset", "candidates": ["Armature/Hips", "Root", "Child", "Root/Child"],
     "paths": ["Root", "Root/Child"], "names": ["Root", "Child"]},
    {"file": "legacy/ConvertSkinnedRoot.asset", "candidates": ["Root", "Child"], "paths": ["Root", None],
     "refusal": "no candidate path hashes to 1 of 2 bones, the first being bone 1"},
    {"file": "legacy/ConvertSkinnedAmbiguous.asset", "candidates": [AMBIGUOUS_PAIR[0], AMBIGUOUS_PAIR[1], "Root/Child"],
     "refusal": "bone 0 hash %d matches more than one candidate path" % zlib.crc32(AMBIGUOUS_PAIR[0].encode("utf-8"))},
]
# What Unity wrote for the transform path Armature/Hips in a mesh it saved, kept as a number.
UNITY_WRITTEN_PATH_HASHES = {
    "Armature/Hips": 3561920168,
    "Root": 3066451557,
    "Wurzel/H\u00fcfte/Schulter": 585158817,
    "\u00c4rmel": 3211745566,
    "\u65e5\u672c/\u9aa8": 4172009251,
}

CONVERSION_STRIP_TOPOLOGY = 1
UNITY_MADE_TOPOLOGY_REFUSALS = {"TopologyQuads": 2, "TopologyLines": 3, "TopologyLineStrip": 4}


def conversion_malformed_meshes(fixtures_folder):
    """Each refusal is a Unity-made mesh with one edit, so it fails for that reason alone."""
    asymmetric = (fixtures_folder / CONVERT_ASYMMETRIC_FILE).read_text(encoding="utf-8")
    skinned = (fixtures_folder / CONVERT_SKINNED_FILE).read_text(encoding="utf-8")
    assert asymmetric.count(SECOND_SUB_MESH) == 1
    meshes = {}
    meshes["mesh_convert_topology_triangle_strip.asset"] = asymmetric.replace(SECOND_SUB_MESH, SECOND_SUB_MESH.replace("topology: 0", f"topology: {CONVERSION_STRIP_TOPOLOGY}"))
    assert asymmetric.count(SHAPE_INDEX_FIRST) == 1 and asymmetric.count(SHAPE_INDEX_SECOND) == 1
    meshes["mesh_convert_shape_unordered.asset"] = asymmetric.replace(SHAPE_INDEX_FIRST, "      index: @\n").replace(SHAPE_INDEX_SECOND, SHAPE_INDEX_FIRST).replace("      index: @\n", SHAPE_INDEX_SECOND)
    start, end = skinned.index(SKINNED_SECOND_BIND_POSE_START), skinned.index(SKINNED_BIND_POSES_END)
    assert skinned.count(SKINNED_SECOND_BIND_POSE_START) == 1 and start < end
    meshes["mesh_convert_bone_past_bind_poses.asset"] = skinned[:start] + skinned[end:]
    return meshes


CONVERSION_REFUSALS = [
    {"file": "malformed/mesh_convert_topology_triangle_strip.asset", "options": {}, "message": "has topology 1, and only triangles (0) and points (5) are read"},
    {"file": "unity_made/TopologyQuads.asset", "options": {}, "message": "has topology 2, and only triangles (0) and points (5) are read"},
    {"file": "unity_made/TopologyLines.asset", "options": {}, "message": "has topology 3, and only triangles (0) and points (5) are read"},
    {"file": "unity_made/TopologyLineStrip.asset", "options": {}, "message": "has topology 4, and only triangles (0) and points (5) are read"},
    {"file": "malformed/mesh_convert_shape_unordered.asset", "options": {}, "message": "delta 1 moves vertex 1, which is out of order or outside the mesh"},
    {"file": "malformed/mesh_convert_bone_past_bind_poses.asset", "options": {"bone_names": ["Root"]}, "message": "names bone 1, but the mesh has 1 bind poses"},
    {"file": CONVERT_SKINNED_FILE, "options": {}, "message": "has 2 bind poses and keeps only hashes of its bone names, so the bone names are needed"},
    {"file": CONVERT_SKINNED_FILE, "options": {"bone_names": ["Root"]}, "message": "has 2 bind poses, but 1 bone names were given"},
    {"file": CONVERT_ASYMMETRIC_FILE, "options": {"bone_names": ["Root"]}, "message": "has no bind poses, but 1 bone names were given"},
]


def mesh_conversion_outlines():
    """The library Mesh each Unity-made mesh converts to, worked out by hand from the script that built it (ConversionProof.cs)."""
    third = 1 / 3
    asymmetric = {
        "positions": [[0, 0, 0], [0, 3, 0], [1, 3, 0], [1, 1, 0], [2, 1, 0], [2, 0, 0], [3, 0, 0], [3, 1, 0], [4, 0, 0]],
        "normals": [[0, 0, -1]] * 9, "tangents": None,
        "colors": [[1, 1, 1, 1]] * 6 + [[0.5, 0.5, 0.5, 1]] * 3,
        "color_profile": "Linear",
        "uv_channels": [{"dimension": 2, "values": [0, 0, 0, 1, 0.5, 1, 0.5, third, 1, third, 1, 0, 0, 0, 0, 0, 0, 0]}],
        "bone_bindings": None,
        "submeshes": [{"topology": "Triangles", "indices": [0, 1, 2, 0, 2, 3, 0, 3, 5, 3, 4, 5]},
                      {"topology": "Triangles", "indices": [6, 7, 8]}],
        "bones": [],
        "blend_shapes": [{"name": "Lean", "storage": "Sparse", "has_normals": False, "has_tangents": False,
                          "frames": [{"weight": 1, "ranges": [[0, 1, 2]], "position_deltas": [[0.75, 0, 0], [0.75, 0, 0]]}]}],
    }
    cosine, sine = 0.8660254, 0.5
    skinned = {
        "positions": [[0, 0, 0], [1, 0, 0], [0, 1, 0], [1, 1, 0], [0, 2, 0], [1, 2, 0]],
        "normals": None, "tangents": None, "colors": None, "color_profile": "sRGB", "uv_channels": [],
        "bone_bindings": [{"bone_indices": [0, 0, 0, 0], "weights": [1, 0, 0, 0]}, {"bone_indices": [0, 0, 0, 0], "weights": [1, 0, 0, 0]},
                          {"bone_indices": [0, 1, 0, 0], "weights": [0.5, 0.5, 0, 0]}, {"bone_indices": [0, 1, 0, 0], "weights": [0.5, 0.5, 0, 0]},
                          {"bone_indices": [1, 0, 0, 0], "weights": [1, 0, 0, 0]}, {"bone_indices": [1, 0, 0, 0], "weights": [1, 0, 0, 0]}],
        "submeshes": [{"topology": "Triangles", "indices": [0, 2, 1, 1, 2, 3, 2, 4, 3, 3, 4, 5]}],
        "bones": [{"name": "Root", "bind_pose": [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]},
                  {"name": "Child", "bind_pose": [cosine, sine, 0, -0.5, -sine, cosine, 0, -cosine, 0, 0, 1, 0, 0, 0, 0, 1]}],
        "blend_shapes": [],
    }
    points = {
        "positions": [[0, 0, 0], [1, 0, 0], [1, 1, 0], [0, 1, 0]], "normals": None, "tangents": None, "colors": None, "color_profile": "Linear",
        "uv_channels": [], "bone_bindings": None, "submeshes": [{"topology": "Points", "indices": [0]}], "bones": [], "blend_shapes": [],
    }
    return [{"file": CONVERT_ASYMMETRIC_FILE, "options": {}, "mesh": asymmetric},
            {"file": CONVERT_SKINNED_FILE, "options": {"bone_names": ["Root", "Child"], "vertex_colour_profile": "sRGB"}, "mesh": skinned},
            {"file": "unity_made/TopologyPoints.asset", "options": {}, "mesh": points}]


def zero_vector():
    return {"x": "0", "y": "0", "z": "0"}


def mesh_outlines():
    """The meshes worked out by hand from the values the fixtures write, keyed by their path under the fixtures."""
    box = {"center": {"x": ".5", "y": ".5", "z": "0"}, "extent": {"x": ".5", "y": ".5", "z": "0"}}
    sub_mesh = {"first_byte": "0", "index_count": "3", "topology": "0", "base_vertex": "0", "first_vertex": "0",
                "vertex_count": "3", "bounds": box}
    layout = [{"stream": str(s), "offset": str(o), "format": str(f), "dimension": str(d)} for s, o, f, d in MESH_CHANNEL_SLOTS]
    wide_layout = [{"stream": "0", "offset": "0", "format": "0", "dimension": "3"}] + [
        {"stream": "0", "offset": "0", "format": "0", "dimension": "0"}] * 13
    return {
        "legacy/Triangle.asset": {
            "name": "Triangle", "serialized_version": "11", "compression": "0", "index_format": 0, "vertex_count": 3, "bounds": box,
            "sub_meshes": [sub_mesh], "indices": [0, 1, 2], "layout": layout,
            "channels": [
                {"name": "position", "format": 0, "dimension": 3, "values": [0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0]},
                {"name": "normal", "format": 0, "dimension": 3, "values": [0.0, 0.0, 1.0, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0]},
                {"name": "color", "format": 2, "dimension": 4,
                 "values": [1.0, 0.0, 0.0, 1.0, 0.0, 1.0, 0.0, 1.0, 0.0, 0.0, 1.0, 1.0]},
                {"name": "uv0", "format": 0, "dimension": 2, "values": [0.0, 0.0, 1.0, 0.0, 0.0, 1.0]},
                {"name": "blend_weight", "format": 0, "dimension": 4,
                 "values": [1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0]},
                {"name": "blend_indices", "format": 10, "dimension": 4, "values": [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0]},
            ],
            "shape_vertices": [{"vertex": {"x": "0", "y": "0", "z": ".5"}, "normal": zero_vector(), "tangent": zero_vector(),
                                "index": "1"}],
            "shapes": [{"first_vertex": "0", "vertex_count": "1", "has_normals": "0", "has_tangents": "0"}],
            "shape_channels": [{"name": "Smile", "name_hash": "123", "frame_index": "0", "frame_count": "1"}],
            "full_weights": ["100"],
            "bind_poses": [["1", "0", "0", "0", "0", "1", "0", "0", "0", "0", "1", "0", "0", "0", "0", "1"]],
            "bones_bounds": [{"min": {"x": "-1", "y": "-1", "z": "-1"}, "max": {"x": "1", "y": "1", "z": "1"}}],
            "bone_name_hashes": "2ccffd86", "root_bone_name_hash": "2264780588",
        },
        "legacy/TriangleWide.asset": {
            "name": "Triangle", "serialized_version": "11", "compression": "0", "index_format": 1, "vertex_count": 3, "bounds": box,
            "sub_meshes": [sub_mesh], "indices": [0, 1, 2], "layout": wide_layout,
            "channels": [{"name": "position", "format": 0, "dimension": 3, "values": [0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0]}],
            "shape_vertices": [], "shapes": [], "shape_channels": [], "full_weights": [], "bind_poses": [], "bones_bounds": [],
            "bone_name_hashes": "", "root_bone_name_hash": "0",
        },
    }


def reference_outline(file_id, guid_text=None, type_=None):
    return {"file_id": str(file_id), "guid": guid_text, "type": type_}


def texture_outline(name, texture, scale=("1", "1"), offset=("0", "0")):
    return {"name": name, "texture": texture, "scale": {"x": scale[0], "y": scale[1]},
            "offset": {"x": offset[0], "y": offset[1]}}


def number_outline(name, value):
    return {"name": name, "value": value}


def color_outline(name, r, g, b, a):
    return {"name": name, "r": r, "g": g, "b": b, "a": a}


def material_outline(**fields):
    """What a reader returns for a material that holds nothing, with the fields a file sets laid over it."""
    outline = {"name": "", "shader": None, "parent": None, "keywords": [], "invalid_keywords": [],
               "custom_render_queue": -1, "lightmap_flags": 0, "double_sided_gi": False,
               "enable_instancing_variants": False, "disabled_shader_passes": [], "string_tags": [],
               "textures": [], "floats": [], "ints": [], "colors": []}
    outline.update(fields)
    return outline


def material_outlines():
    """The materials worked out by hand from the values the fixture writes, keyed by their path under the fixtures."""
    null_reference = reference_outline(0)
    standard = reference_outline(46, "0000000000000000f000000000000000", 0)
    checker = reference_outline(2800000, guid("Assets/Fixture/Textures/Checker.png"), 3)
    red = guid("Assets/Fixture/Materials/Red.mat")
    return {
        "project/Assets/Fixture/Materials/Red.mat": material_outline(
            name="Red", shader=standard, parent=null_reference, keywords=["_EMISSION"], lightmap_flags=4,
            textures=[texture_outline("_MainTex", checker, scale=("2", "2")),
                      texture_outline("_BumpMap", null_reference)],
            floats=[number_outline("_Glossiness", "0.25"), number_outline("_Metallic", "0")],
            colors=[color_outline("_Color", "1", "0", "0", "1"), color_outline("_EmissionColor", "0", "0", "0", "1")]),
        "project/Assets/Fixture/Materials/RedVariant.mat": material_outline(
            name="RedVariant", shader=standard, parent=reference_outline(2100000, red, 2), lightmap_flags=4,
            floats=[number_outline("_Glossiness", "0.75")]),
        "legacy/Legacy.mat": material_outline(
            name="Legacy", floats=[number_outline("_Glossiness", "0.5"), number_outline("_Metallic", "0")]),
        "legacy/Unity5Pairs.mat": material_outline(
            name="Unity5Pairs", shader=reference_outline(4800000, "0f00000000000000000000000000000f", 3),
            lightmap_flags=4,
            textures=[texture_outline("_BumpMap", reference_outline(2800000, "0f00000000000000000000000000000e", 3))],
            floats=[number_outline("_Glossiness", "0.5")], colors=[color_outline("_Color", "0.25", "0.5", "0.75", "1")]),
        "legacy/Unity4.mat": material_outline(
            name="Unity4", shader=reference_outline(10752, "0000000000000000f000000000000000", 0),
            keywords=["_ALPHATEST_ON", "_EMISSION"], lightmap_flags=5, custom_render_queue=2450,
            string_tags=[["RenderType", "TransparentCutout"]],
            textures=[texture_outline("_MainTex", reference_outline(2800000, "0f00000000000000000000000000000e", 3),
                                      scale=("2", "3"), offset=("0.5", "0")),
                      texture_outline("_BumpMap", null_reference)],
            floats=[number_outline("_Cutoff", "0.5")], colors=[color_outline("_Color", "1", "0.5", "0.25", "1")]),
    }


def material_text(body, header="--- !u!21 &2100000"):
    return "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" + header + "\nMaterial:\n" + body


# Each is valid YAML a Material reader still refuses, named for the rule it breaks.
MALFORMED_MATERIALS = {
    "no_material.mat": "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &1\nGameObject:\n  m_Name: Not a material\n",
    "two_materials.mat": material_text("  m_Name: One\n") + material_text("  m_Name: Two\n", "--- !u!21 &2100001"),
    "stripped_material.mat": material_text("  m_CorrespondingSourceObject: {fileID: 2100000}\n", "--- !u!21 &2100000 stripped"),
    "section_not_a_list.mat": material_text("  m_SavedProperties:\n    m_Floats: 3\n"),
    "section_item_with_two_keys.mat": material_text("  m_SavedProperties:\n    m_Floats:\n    - _A: 1\n      _B: 2\n"),
    "section_pair_without_name.mat": material_text("  m_SavedProperties:\n    m_Floats:\n    - first: {}\n      second: 1\n"),
    "unity4_entry_not_data.mat": material_text("  m_SavedProperties:\n    m_Floats:\n      info:\n        first:\n          name: _A\n        second: 1\n"),
    "unity4_entry_without_name.mat": material_text("  m_SavedProperties:\n    m_Floats:\n      data:\n        second: 1\n"),
    "texture_without_scale.mat": material_text("  m_SavedProperties:\n    m_TexEnvs:\n    - _MainTex:\n        m_Texture: {fileID: 0}\n        m_Offset: {x: 0, y: 0}\n"),
    "texture_not_a_reference.mat": material_text("  m_SavedProperties:\n    m_TexEnvs:\n    - _MainTex:\n        m_Texture: none\n        m_Scale: {x: 1, y: 1}\n        m_Offset: {x: 0, y: 0}\n"),
    "float_not_a_scalar.mat": material_text("  m_SavedProperties:\n    m_Floats:\n    - _A: {x: 1}\n"),
    "color_without_alpha.mat": material_text("  m_SavedProperties:\n    m_Colors:\n    - _Color: {r: 1, g: 1, b: 1}\n"),
    "render_queue_not_an_integer.mat": material_text("  m_CustomRenderQueue: soon\n"),
    "render_queue_out_of_range.mat": material_text("  m_CustomRenderQueue: 2147483648\n"),
    "flag_not_zero_or_one.mat": material_text("  m_DoubleSidedGI: 2\n"),
    "shader_not_a_reference.mat": material_text("  m_Shader: Standard\n"),
    "keywords_not_a_list.mat": material_text("  m_ValidKeywords: _A\n"),
    "tag_map_not_text.mat": material_text("  stringTagMap:\n    RenderType: {a: 1}\n"),
}


# Unity writes a PluginImporter's empty key bare as ": Any"; YAML loaders refuse it, the readers take the key "".
PLUGIN_META_TEXT = """fileFormatVersion: 2
guid: 0f00000000000000000000000000000d
PluginImporter:
  externalObjects: {}
  serializedVersion: 2
  platformData:
  - first:
      : Any
    second:
      enabled: 0
      settings: {}
  - first:
      Any: 
    second:
      enabled: 1
      settings: {}
  userData: 
"""
PLUGIN_META_TREE = {
    "fileFormatVersion": "2", "guid": "0f00000000000000000000000000000d",
    "PluginImporter": {"externalObjects": {}, "serializedVersion": "2", "platformData": [
        {"first": {"": "Any"}, "second": {"enabled": "0", "settings": {}}},
        {"first": {"Any": ""}, "second": {"enabled": "1", "settings": {}}}], "userData": ""},
}


def folder_meta(asset_guid):
    return {"fileFormatVersion": "2", "guid": asset_guid, "folderAsset": "yes", "DefaultImporter": {
        "externalObjects": {}, "userData": "", "assetBundleName": "", "assetBundleVariant": ""}}


def native_meta(asset_guid, main_object):
    return {"fileFormatVersion": "2", "guid": asset_guid, "NativeFormatImporter": {
        "externalObjects": {}, "mainObjectFileID": str(main_object), "userData": "", "assetBundleName": "",
        "assetBundleVariant": ""}}


def prefab_meta(asset_guid):
    return {"fileFormatVersion": "2", "guid": asset_guid, "PrefabImporter": {
        "externalObjects": {}, "userData": "", "assetBundleName": "", "assetBundleVariant": ""}}


def texture_meta(asset_guid):
    return {"fileFormatVersion": "2", "guid": asset_guid, "TextureImporter": {
        "internalIDToNameTable": [], "externalObjects": {}, "serializedVersion": "12",
        "mipmaps": {"mipMapMode": "0", "enableMipMap": "1", "sRGBTexture": "0", "linearTexture": "0"},
        "isReadable": "0", "textureFormat": "1", "maxTextureSize": "2048",
        "textureSettings": {"serializedVersion": "2", "filterMode": "0", "aniso": "1", "mipBias": "0",
                            "wrapU": "1", "wrapV": "0", "wrapW": "0"},
        "nPOTScale": "1", "lightmap": "0", "compressionQuality": "50", "spriteMode": "0",
        "alphaUsage": "1", "alphaIsTransparency": "0", "textureType": "0", "textureShape": "1",
        "userData": "", "assetBundleName": "", "assetBundleVariant": ""}}


def model_meta(asset_guid):
    return {"fileFormatVersion": "2", "guid": asset_guid, "ModelImporter": {
        "serializedVersion": "22200", "internalIDToNameTable": [], "externalObjects": {},
        "materials": {"materialImportMode": "2", "materialName": "0", "materialSearch": "1", "materialLocation": "1"},
        "meshes": {"globalScale": "1", "useFileScale": "1"}, "importAnimation": "1",
        "animationType": "2", "humanDescription": {"serializedVersion": "3", "human": [], "skeleton": []},
        "userData": "", "assetBundleName": "", "assetBundleVariant": ""}}


def script_meta(asset_guid):
    return {"fileFormatVersion": "2", "guid": asset_guid, "MonoImporter": {
        "externalObjects": {}, "serializedVersion": "2", "defaultReferences": [], "executionOrder": "0",
        "icon": Flow(instanceID="0"), "userData": "", "assetBundleName": "", "assetBundleVariant": ""}}


CHECKER_PNG = bytes.fromhex(
    "89504e470d0a1a0a0000000d4948445200000002000000020802000000fdd49a73"
    "0000001649444154789c63f8cfc0f01f0418fe3330fc070400f1d01fe1eb8d3ff0"
    "0000000049454e44ae426082")
SPINNER_CS = b"using UnityEngine;\n\npublic class Spinner : MonoBehaviour\n{\n    public float speed;\n    public Transform target;\n}\n"


def project_assets():
    """[(path, asset bytes or None for a folder, meta tree, outline of the asset's documents or None)]."""
    yaml_assets = [
        ("Assets/Fixture/Scenes/Main.unity", main_scene(), native_meta),
        ("Assets/Fixture/Prefabs/Box.prefab", box_prefab(), None),
        ("Assets/Fixture/Prefabs/Lid.prefab", lid_prefab(), None),
        ("Assets/Fixture/Prefabs/BoxVariant.prefab", box_variant_prefab(), None),
        ("Assets/Fixture/Materials/Red.mat", red_material(), 2100000),
        ("Assets/Fixture/Materials/RedVariant.mat", red_variant_material(), 2100000),
        ("Assets/Fixture/Animation/Door.controller", door_controller(), 9100000),
        ("Assets/Fixture/Animation/Door.anim", door_clip(), 7400000),
    ]
    assets = [("Assets/Fixture", None, folder_meta(guid("Assets/Fixture")), None)]
    for path, documents, main_object in yaml_assets:
        if path.endswith(".prefab"):
            meta = prefab_meta(guid(path))
        elif path.endswith(".unity"):
            meta = {"fileFormatVersion": "2", "guid": guid(path), "DefaultImporter": {
                "externalObjects": {}, "userData": "", "assetBundleName": "", "assetBundleVariant": ""}}
        else:
            meta = native_meta(guid(path), main_object)
        assets.append((path, unity_file(documents).encode("utf-8"), meta, documents_outline(documents)))
    strings_outline = [{"class_id": 114, "file_id": "11400000", "stripped": False, "type": "MonoBehaviour", "fields": STRINGS_TREE}]
    assets.append(("Assets/Fixture/Data/Strings.asset", STRINGS_TEXT.encode("utf-8"),
                   native_meta(guid("Assets/Fixture/Data/Strings.asset"), 11400000), strings_outline))
    assets.append(("Assets/Fixture/Textures/Checker.png", CHECKER_PNG, texture_meta(guid("Assets/Fixture/Textures/Checker.png")), None))
    assets.append(("Assets/Fixture/Scripts/Spinner.cs", SPINNER_CS, script_meta(guid("Assets/Fixture/Scripts/Spinner.cs")), None))
    # Any model file stands in: the scene graph keeps a model instance as a reference and does not read the model.
    crate = Path(__file__).resolve().parent.parent / "fbx" / "ascii_7400.fbx"
    assets.append(("Assets/Fixture/Models/Crate.fbx", crate.read_bytes(), model_meta(guid("Assets/Fixture/Models/Crate.fbx")), None))
    return assets


def tar_member(tar, name, data=None, directory=False, kind=None, pax_path=False):
    # A PAX path record names the member; the ustar name field holds a placeholder no reader may use.
    info = tarfile.TarInfo(PAX_PLACEHOLDER if pax_path else name)
    if pax_path:
        info.pax_headers = {"path": name,
                            PAX_BINARY_ATTRIBUTE[0]: PAX_BINARY_ATTRIBUTE[1].decode("utf-8", "surrogateescape")}
    info.mtime = FIXED_TIME
    info.uid = info.gid = 0
    info.uname = info.gname = ""
    if directory:
        info.type = tarfile.DIRTYPE
        info.mode = 0o755
        tar.addfile(info)
        return
    if kind is not None:
        info.type = kind
        info.linkname = "elsewhere"
        tar.addfile(info)
        return
    info.mode = 0o644
    info.size = len(data)
    tar.addfile(info, io.BytesIO(data))


def gzip_bytes(raw):
    out = io.BytesIO()
    with gzip.GzipFile(fileobj=out, mode="wb", compresslevel=GZIP_LEVEL, mtime=FIXED_TIME, filename="") as compressed:
        compressed.write(raw)
    return out.getvalue()


PAX_PLACEHOLDER = "pax-names-this-member"


def tar_bytes(write_members, tar_format=tarfile.GNU_FORMAT):
    raw = io.BytesIO()
    with tarfile.open(fileobj=raw, mode="w", format=tar_format) as tar:
        write_members(tar)
    return raw.getvalue()


# An AppleDouble header (version 2, filler) with no entries; the readers check only the magic number.
APPLE_DOUBLE_HEADER = b"\x00\x05\x16\x07" + b"\x00\x02\x00\x00" + b"Mac OS X        " + b"\x00\x00"


ICON_BYTES = b"\x89PNG\r\n\x1a\n" + b"fixture package icon"


def package_bytes(entries, name_prefix="", pax_paths=False, apple_double=None, icon=None):
    """Members in Unity's order (folder, asset, meta, pathname), each AppleDouble `._<member>` after its folder."""
    apple_double = apple_double or {}

    def members(tar):
        if icon is not None:
            tar_member(tar, name_prefix + ".icon.png", icon, pax_path=pax_paths)
        for entry_guid, path, asset, meta in entries:
            tar_member(tar, name_prefix + entry_guid, directory=True, pax_path=pax_paths)
            for member, data in apple_double.get(entry_guid, []):
                tar_member(tar, "%s%s/._%s" % (name_prefix, entry_guid, member), data, pax_path=pax_paths)
            if asset is not None:
                tar_member(tar, "%s%s/asset" % (name_prefix, entry_guid), asset, pax_path=pax_paths)
            tar_member(tar, "%s%s/asset.meta" % (name_prefix, entry_guid), meta.encode("utf-8"), pax_path=pax_paths)
            tar_member(tar, "%s%s/pathname" % (name_prefix, entry_guid), path.encode("utf-8"), pax_path=pax_paths)
    return gzip_bytes(tar_bytes(members, tarfile.PAX_FORMAT if pax_paths else tarfile.GNU_FORMAT))


# Binary, with a newline and a NUL: a reader that splits or decodes the PAX header as text fails here.
PAX_BINARY_ATTRIBUTE = ("SCHILY.xattr.com.apple.metadata:kMDItemWhereFroms", b"bplist00\x80\xff\x00\n\x08")


def pax_record(key, value):
    body = b" " + key.encode("ascii") + b"=" + value + b"\n"
    length = len(body) + 1
    while len(str(length)) + len(body) != length:
        length += 1
    return str(length).encode("ascii") + body


def raw_header(name, size, flag):
    header = bytearray(tarfile.BLOCKSIZE)
    header[:len(name)] = name
    header[100:108] = b"0000644\0"
    header[108:116] = header[116:124] = b"0000000\0"
    header[124:136] = b"%011o\0" % size
    header[136:148] = b"%011o\0" % FIXED_TIME
    header[156:157] = flag
    header[257:265] = b"ustar\x0000"
    header[148:156] = b" " * 8
    header[148:156] = b"%06o\0 " % sum(header)
    return bytes(header)


def padded_block(data):
    return data + bytes(-len(data) % tarfile.BLOCKSIZE)


def pax_sized_member(name, data, directory=False):
    """A member named and sized by its PAX header alone: the ustar name is a placeholder and the size field 0."""
    records = pax_record("path", name.encode("utf-8")) + pax_record(*PAX_BINARY_ATTRIBUTE)
    if not directory:
        records += pax_record("size", str(len(data)).encode("ascii"))
    return (raw_header(b"PaxHeader/" + PAX_PLACEHOLDER.encode("ascii"), len(records), b"x") + padded_block(records)
            + raw_header(PAX_PLACEHOLDER.encode("ascii"), 0, b"5" if directory else b"0") + padded_block(data))


def pax_sized_package(entries):
    archive = bytearray()
    for entry_guid, path, asset, meta in entries:
        archive += pax_sized_member(entry_guid + "/", b"", directory=True)
        if asset is not None:
            archive += pax_sized_member(entry_guid + "/asset", asset)
        archive += pax_sized_member(entry_guid + "/asset.meta", meta.encode("utf-8"))
        archive += pax_sized_member(entry_guid + "/pathname", path.encode("utf-8"))
    archive += bytes(2 * tarfile.BLOCKSIZE)
    return gzip_bytes(bytes(archive))


def sha256(data):
    return hashlib.sha256(data).hexdigest() if data is not None else None


def package_outline(entries, apple_double=None, icon=None):
    return {"icon": None if icon is None else {"length": len(icon), "sha256": sha256(icon)}, "entries": [{"guid": entry_guid, "path": path, "pathname_extra_lines": [],
                         "meta_sha256": sha256(meta.encode("utf-8")),
                         "asset_length": len(asset) if asset is not None else None,
                         "asset_sha256": sha256(asset), "preview": False,
                         "apple_double": [{"member": member, "length": len(data), "sha256": sha256(data)}
                                          for member, data in (apple_double or {}).get(entry_guid, [])]}
                        for entry_guid, path, asset, meta in entries]}


GZIP_TRAILER_LENGTH = 8


def malformed_packages(entries):
    good_guid, good_path, good_asset, good_meta = next(entry for entry in entries if entry[2] is not None)

    def single(path, asset=b"x"):
        return package_bytes([(good_guid, path, asset, good_meta)])

    def custom(write):
        return gzip_bytes(tar_bytes(write))

    plain_tar = tar_bytes(lambda tar: tar_member(tar, good_guid + "/pathname", good_path.encode("utf-8")))
    whole = package_bytes(entries)
    return {
        "path_traversal": single("Assets/../../outside.txt"),
        "absolute_path": single("/Assets/outside.txt"),
        "backslash_path": single("Assets\\outside.txt"),
        "drive_path": single("C:/outside.txt"),
        "empty_pathname": single(""),
        "same_path_twice": package_bytes([(good_guid, good_path, b"a", good_meta),
                                          ("0f0000000000000000000000000000ff", good_path, b"b", good_meta)]),
        "asset_without_pathname": custom(lambda tar: tar_member(tar, good_guid + "/asset", b"x")),
        "folder_not_a_guid": custom(lambda tar: tar_member(tar, "not-a-guid/pathname", b"Assets/x")),
        "uppercase_guid": custom(lambda tar: tar_member(tar, good_guid.upper() + "/pathname", b"Assets/x")),
        "member_too_deep": custom(lambda tar: tar_member(tar, good_guid + "/inner/asset", b"x")),
        "unknown_member": custom(lambda tar: tar_member(tar, good_guid + "/readme.txt", b"x")),
        "symbolic_link": custom(lambda tar: tar_member(tar, good_guid + "/asset", kind=tarfile.SYMTYPE)),
        "apple_double_without_magic": custom(lambda tar: tar_member(tar, good_guid + "/._asset", b"not resource data")),
        "apple_double_of_unknown_member": custom(lambda tar: tar_member(tar, good_guid + "/._readme.txt", APPLE_DOUBLE_HEADER)),
        "apple_double_twice": custom(lambda tar: (tar_member(tar, good_guid + "/._asset", APPLE_DOUBLE_HEADER),
                                                  tar_member(tar, good_guid + "/._asset", APPLE_DOUBLE_HEADER))),
        "icon_twice": custom(lambda tar: (tar_member(tar, ".icon.png", ICON_BYTES), tar_member(tar, ".icon.png", ICON_BYTES))),
        "icon_is_a_folder": custom(lambda tar: tar_member(tar, ".icon.png", directory=True)),
        "apple_double_without_pathname": custom(lambda tar: tar_member(tar, good_guid + "/._asset", APPLE_DOUBLE_HEADER)),
        "two_pathnames": custom(lambda tar: (tar_member(tar, good_guid + "/pathname", b"Assets/a"),
                                             tar_member(tar, good_guid + "/pathname", b"Assets/b"))),
        "not_gzip": plain_tar,
        "truncated": whole[: len(whole) // 2],
        # The tar is whole in these; only the gzip trailer (RFC 1952 CRC-32 and length) shows the stream is broken.
        "trailer_missing": whole[:-GZIP_TRAILER_LENGTH],
        "trailer_cut": whole[:-3],
        "trailer_wrong_crc": whole[:-GZIP_TRAILER_LENGTH] + bytes(byte ^ 0xFF for byte in whole[-8:-4]) + whole[-4:],
        "trailer_wrong_length": whole[:-4] + ((int.from_bytes(whole[-4:], "little") + 1) & 0xFFFFFFFF).to_bytes(4, "little"),
        "second_gzip_member": whole + gzip_bytes(bytes(tarfile.BLOCKSIZE)),
        "data_after_trailer": whole + b"junk",
    }


MALFORMED_YAML = {
    "block_scalar.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  text: |\n    literal\n",
    "anchor.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  value: &name 1\n",
    "alias.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  value: *name\n",
    "local_tag.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  value: !!str 1\n",
    "tab_indent.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n\tvalue: 1\n",
    "complex_key.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  ? value\n  : 1\n",
    "bad_header.asset": TAG_DIRECTIVE + "--- !u!114 1\nMonoBehaviour:\n  value: 1\n",
    "missing_tag_directive.asset": "%YAML 1.1\n--- !u!114 &1\nMonoBehaviour:\n  value: 1\n",
    "unknown_directive.asset": TAG_DIRECTIVE + "%OTHER x\n--- !u!114 &1\nMonoBehaviour:\n  value: 1\n",
    "duplicate_file_id.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  a: 1\n--- !u!114 &1\nMonoBehaviour:\n  a: 2\n",
    "unclosed_flow.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  value: {fileID: 1\n",
    "unclosed_quote.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  value: 'open\n",
    "plain_with_mapping_indicator.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  value: a: b\n",
    "two_types_in_one_document.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  a: 1\nOther:\n  b: 2\n",
    "bad_indentation.asset": TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  a: 1\n    b: 2\n",
    "binary_serialized_file.asset": None,
    "deep_block_nesting.asset": None,
    "deep_flow_nesting.asset": None,
}
# Every node counts as a level, from the type mapping down to the scalar at the bottom.
NESTING_BOUND = 256


def nested_block(levels):
    """`levels` mappings nested under the type down to `a: 1`, so levels + 2 deep in all."""
    lines = ["MonoBehaviour:"]
    for level in range(levels):
        lines.append("  " * (level + 1) + "a:" + (" 1" if level == levels - 1 else ""))
    return TAG_DIRECTIVE + "--- !u!114 &1\n" + "\n".join(lines) + "\n"


def nested_flow(levels):
    return TAG_DIRECTIVE + "--- !u!114 &1\nMonoBehaviour:\n  a: " + "[" * levels + "]" * levels + "\n"


MALFORMED_TEXT = {
    "deep_block_nesting.asset": lambda: nested_block(NESTING_BOUND - 1),
    # The type mapping, the fields mapping and the value make three levels before the first bracket.
    "deep_flow_nesting.asset": lambda: nested_flow(NESTING_BOUND - 2),
}
# The first bytes of a binary SerializedFile (version 22 header): not text, so the document reader refuses it.
BINARY_SERIALIZED_HEAD = bytes(8) + b"\x00\x00\x00\x16" + bytes(4) + b"2022.3.22f1\x00"


def main(argv):
    out = Path(argv[1])
    (out / "malformed").mkdir(parents=True, exist_ok=True)
    (out / "project").mkdir(parents=True, exist_ok=True)
    assets = project_assets()
    entries = [(guid(path), path, asset, meta_file(meta)) for path, asset, meta, _ in assets]
    (out / "fixture_project.unitypackage").write_bytes(package_bytes(entries))
    (out / "fixture_project.outline.json").write_text(json.dumps(package_outline(entries), indent=1) + "\n", encoding="utf-8")
    # Older editors wrote members under "./" and a second pathname line; the same project in that form.
    dotted = [(entry_guid, path + "\n00", asset, meta) for entry_guid, path, asset, meta in entries]
    (out / "dotted_members.unitypackage").write_bytes(package_bytes(dotted, name_prefix="./"))
    dotted_outline = package_outline(entries)
    for item in dotted_outline["entries"]:
        item["pathname_extra_lines"] = ["00"]
    (out / "dotted_members.outline.json").write_text(json.dumps(dotted_outline, indent=1) + "\n", encoding="utf-8")
    # The same project with every member named by a PAX path record.
    (out / "pax_paths.unitypackage").write_bytes(package_bytes(entries, pax_paths=True))
    # The same project with every member's size in its PAX header and 0 in the ustar size field.
    (out / "pax_sizes.unitypackage").write_bytes(pax_sized_package(entries))
    # The same project as packed on macOS: AppleDouble members beside two of its files, recorded and not kept.
    first_guid = entries[0][0]
    apple_double = {first_guid: [("asset", APPLE_DOUBLE_HEADER), ("asset.meta", APPLE_DOUBLE_HEADER + b"\x00" * 6)]}
    (out / "apple_double.unitypackage").write_bytes(package_bytes(entries, apple_double=apple_double))
    (out / "apple_double.outline.json").write_text(json.dumps(package_outline(entries, apple_double), indent=1) + "\n",
                                                   encoding="utf-8")

    # The same project as Unity's export dialog writes it with a package icon, recorded and not kept.
    (out / "package_icon.unitypackage").write_bytes(package_bytes(entries, icon=ICON_BYTES))
    (out / "package_icon.outline.json").write_text(json.dumps(package_outline(entries, icon=ICON_BYTES), indent=1) + "\n",
                                                   encoding="utf-8")

    yaml_cases = []
    legacy = out / "legacy"
    legacy.mkdir(exist_ok=True)
    (legacy / "Legacy.mat").write_text(LEGACY_MATERIAL_TEXT, encoding="utf-8", newline="\n")
    yaml_cases.append({"file": "legacy/Legacy.mat", "documents": [
        {"class_id": 21, "file_id": "2100000", "stripped": False, "type": "Material", "fields": LEGACY_MATERIAL_TREE}]})
    (legacy / "Texture.png.meta").write_text(TEXTURE_IMPORTER_TEXT, encoding="utf-8", newline="\n")
    (legacy / "TextureOld.png.meta").write_text(TEXTURE_IMPORTER_OLD_TEXT, encoding="utf-8", newline="\n")
    for name, content in MALFORMED_TEXTURE_IMPORTERS.items():
        (out / "malformed" / name).write_text(content, encoding="utf-8", newline="\n")
    (legacy / "Human.fbx.meta").write_text(HUMAN_DESCRIPTION_TEXT, encoding="utf-8", newline="\n")
    (legacy / "HumanOld.fbx.meta").write_text(HUMAN_DESCRIPTION_OLD_TEXT, encoding="utf-8", newline="\n")
    for name, content in MALFORMED_HUMAN_DESCRIPTIONS.items():
        (out / "malformed" / name).write_text(content, encoding="utf-8", newline="\n")
    (legacy / "Triangle.asset").write_text(mesh_asset_text(), encoding="utf-8", newline="\n")
    (legacy / "TriangleWide.asset").write_text(MESH_WIDE_TEXT, encoding="utf-8", newline="\n")
    conversion_malformed = conversion_malformed_meshes(out)
    for name, content in hashed_skinned_meshes(out).items():
        (legacy / name).write_text(content, encoding="utf-8", newline="\n")
    malformed_meshes = {**MALFORMED_MESHES, **compressed_malformed_meshes(out), **conversion_malformed}
    for name, content in malformed_meshes.items():
        (out / "malformed" / name).write_text(content, encoding="utf-8", newline="\n")
    (legacy / "Unity4.mat").write_text(UNITY4_MATERIAL_TEXT, encoding="utf-8", newline="\n")
    (legacy / "Unity5Pairs.mat").write_text(UNITY5_PAIRS_MATERIAL_TEXT, encoding="utf-8", newline="\n")
    for name, content in MALFORMED_MATERIALS.items():
        (out / "malformed" / name).write_text(content, encoding="utf-8", newline="\n")
    (legacy / "Plugin.dll.meta").write_text(PLUGIN_META_TEXT, encoding="utf-8", newline="\n")
    yaml_cases.append({"file": "legacy/Plugin.dll.meta", "meta": PLUGIN_META_TREE})
    # Recorded as a count of `a` keys because its outline is deeper than JSON readers take by default.
    deep_levels = NESTING_BOUND - 2
    (legacy / "Deep.asset").write_text(nested_block(deep_levels), encoding="utf-8", newline="\n")
    for path, asset, meta, outline in assets:
        stem = path.rsplit("/", 1)[-1]
        target = out / "project" / path
        target.parent.mkdir(parents=True, exist_ok=True)
        meta_text = meta_file(meta)
        (out / "project" / (path + ".meta")).write_text(meta_text, encoding="utf-8", newline="\n")
        meta_outline = plain_tree(meta)
        case = {"file": "project/" + path + ".meta", "meta": meta_outline}
        yaml_cases.append(case)
        if asset is None:
            target.mkdir(exist_ok=True)
            continue
        target.write_bytes(asset)
        if outline is not None:
            yaml_cases.append({"file": "project/" + path, "documents": outline})
        del stem
    malformed = []
    for name, data in malformed_packages(entries).items():
        (out / "malformed" / (name + ".unitypackage")).write_bytes(data)
        malformed.append("malformed/%s.unitypackage" % name)
    malformed_yaml = []
    for name, text in MALFORMED_YAML.items():
        if name in MALFORMED_TEXT:
            text = MALFORMED_TEXT[name]()
        data = BINARY_SERIALIZED_HEAD if text is None else text.encode("utf-8")
        (out / "malformed" / name).write_bytes(data)
        malformed_yaml.append("malformed/" + name)
    manifest = {
        "packages": [{"input": "fixture_project.unitypackage", "outline": "fixture_project.outline.json"},
                     {"input": "dotted_members.unitypackage", "outline": "dotted_members.outline.json"},
                     {"input": "pax_paths.unitypackage", "outline": "fixture_project.outline.json"},
                     {"input": "pax_sizes.unitypackage", "outline": "fixture_project.outline.json"},
                     {"input": "apple_double.unitypackage", "outline": "apple_double.outline.json"},
                     {"input": "package_icon.unitypackage", "outline": "package_icon.outline.json"}],
        "yaml": yaml_cases,
        "malformed_packages": malformed,
        "malformed_yaml": malformed_yaml,
        "deepest": {"file": "legacy/Deep.asset", "levels": deep_levels},
        "materials": [{"file": file, "material": outline} for file, outline in material_outlines().items()],
        "malformed_materials": ["malformed/" + name for name in MALFORMED_MATERIALS],
        "texture_importers": [{"file": file, "texture_importer": outline}
                              for file, outline in texture_importer_outlines().items()],
        "malformed_texture_importers": ["malformed/" + name for name in MALFORMED_TEXTURE_IMPORTERS],
        "meshes": [{"file": file, "mesh": outline} for file, outline in mesh_outlines().items()],
        "malformed_meshes": ["malformed/" + name for name in malformed_meshes if name not in conversion_malformed],
        "mesh_conversions": mesh_conversion_outlines(),
        "bone_path_cases": BONE_PATH_CASES,
        "unity_written_path_hashes": UNITY_WRITTEN_PATH_HASHES,
        "mesh_conversion_refusals": CONVERSION_REFUSALS,
        "unity_made_compressed_meshes": json.loads((out / "unity_made" / "compressed.json").read_text(encoding="utf-8")),
        "unity_made_meshes": json.loads((out / "unity_made" / "formats.json").read_text(encoding="utf-8")),
        "human_descriptions": [{"file": file, "human_description": outline}
                               for file, outline in human_description_outlines().items()],
        "malformed_human_descriptions": ["malformed/" + name for name in MALFORMED_HUMAN_DESCRIPTIONS],
        "scenes": [{"package": "fixture_project.unitypackage", "asset": asset, **outline} for asset, outline in SCENE_OUTLINES.items()],
    }
    (out / "cases.json").write_text(json.dumps(manifest, indent=1, ensure_ascii=True) + "\n", encoding="utf-8")
    print("%d YAML files, %d malformed packages, %d malformed YAML files"
          % (len(yaml_cases), len(malformed), len(malformed_yaml)))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
