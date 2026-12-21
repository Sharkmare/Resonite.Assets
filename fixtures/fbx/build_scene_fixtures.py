"""Writes the FBX scene fixtures (node transforms in every Euler order, pivots, offsets, animation stacks).

    python fixtures/fbx/build_scene_fixtures.py fixtures/fbx

The files are ASCII FBX 7.4 written from the tables below, so what a reader must find in them is stated here and not
taken from any reader under test.
"""
import argparse
import sys
from pathlib import Path

KTIME_PER_SECOND = 46186158000
ROTATION_ORDER_NAMES = ["XYZ", "XZY", "YZX", "YXZ", "ZXY", "ZYX"]
CONSTANT_KEY = 0x2
LINEAR_KEY = 0x4
CUBIC_KEY = 0x8


def vector_property(name: str, values: tuple) -> str:
    kind = "Lcl Translation" if name == "Lcl Translation" else "Lcl Rotation" if name == "Lcl Rotation" else "Lcl Scaling" if name == "Lcl Scaling" else "Vector3D"
    flag = "A" if name.startswith("Lcl") else ""
    return f'\t\t\tP: "{name}", "{kind}", "", "{flag}",{",".join(repr(value) for value in values)}\n'


def model_text(model_id: int, name: str, properties: dict) -> str:
    lines = ""
    for key, value in properties.items():
        if key == "RotationOrder":
            lines += f'\t\t\tP: "RotationOrder", "enum", "", "",{value}\n'
        elif key == "RotationActive":
            lines += f'\t\t\tP: "RotationActive", "bool", "", "",{value}\n'
        else:
            lines += vector_property(key, value)
    return f'\tModel: {model_id}, "Model::{name}", "LimbNode" {{\n\t\tVersion: 232\n\t\tProperties70:  {{\n{lines}\t\t}}\n\t}}\n'


def rich_transform(order_index: int) -> dict:
    step = order_index + 1
    return {
        "Lcl Translation": (1.5 * step, -2.0 + step, 0.5 * step),
        "RotationOffset": (0.25 * step, 0.5, -0.75),
        "RotationPivot": (0.5, -0.25 * step, 1.0),
        "PreRotation": (10.0 * step, -20.0, 5.0 * step),
        "Lcl Rotation": (15.0 * step, 25.0 - 3 * step, -40.0 + 7 * step),
        "PostRotation": (-8.0, 12.0 * step, 3.0),
        "ScalingOffset": (0.1, 0.2 * step, -0.3),
        "ScalingPivot": (-0.5, 0.75, 0.25 * step),
        "Lcl Scaling": (1.0 + 0.25 * step, 0.5 + 0.1 * step, 2.0 - 0.2 * step),
        "GeometricTranslation": (0.3, 0.4, 0.5),
        "GeometricRotation": (30.0, 0.0, -10.0),
        "GeometricScaling": (1.5, 1.0, 0.5),
        "RotationOrder": order_index,
    }


def parts_fixture() -> str:
    """One model per property, so a disagreement names the property."""
    parts = {
        "Translation": {"Lcl Translation": (1.0, 2.0, 3.0)},
        "Rotation Offset": {"RotationOffset": (1.0, 2.0, 3.0)},
        "Rotation Pivot Only": {"RotationPivot": (1.0, 2.0, 3.0)},
        "Rotation Pivot With Rotation": {"RotationPivot": (1.0, 2.0, 3.0), "Lcl Rotation": (30.0, 40.0, 50.0)},
        "Pre Rotation": {"PreRotation": (30.0, 40.0, 50.0)},
        "Rotation": {"Lcl Rotation": (30.0, 40.0, 50.0)},
        "Post Rotation": {"PostRotation": (30.0, 40.0, 50.0)},
        "Pre And Rotation": {"PreRotation": (30.0, 40.0, 50.0), "Lcl Rotation": (-20.0, 10.0, 60.0)},
        "Rotation And Post": {"PostRotation": (30.0, 40.0, 50.0), "Lcl Rotation": (-20.0, 10.0, 60.0)},
        "Scaling Offset": {"ScalingOffset": (1.0, 2.0, 3.0)},
        "Scaling Pivot With Scaling": {"ScalingPivot": (1.0, 2.0, 3.0), "Lcl Scaling": (2.0, 3.0, 4.0)},
        "Scaling": {"Lcl Scaling": (2.0, 3.0, 4.0)},
        "Geometric Translation": {"GeometricTranslation": (1.0, 2.0, 3.0)},
        "Geometric Rotation": {"GeometricRotation": (30.0, 40.0, 50.0)},
        "Geometric Scaling": {"GeometricScaling": (2.0, 3.0, 4.0)},
    }
    for order_index, order in enumerate(ROTATION_ORDER_NAMES):
        parts[f"Rotation Order {order}"] = {"Lcl Rotation": (30.0, 40.0, 50.0), "RotationOrder": order_index}
    for order_index, order in enumerate(ROTATION_ORDER_NAMES):
        parts[f"Pre And Rotation Order {order}"] = {"PreRotation": (30.0, -20.0, 15.0), "Lcl Rotation": (45.0, 19.0, -19.0), "RotationOrder": order_index}
        parts[f"Rotation And Post Order {order}"] = {"PostRotation": (-8.0, 36.0, 3.0), "Lcl Rotation": (45.0, 19.0, -19.0), "RotationOrder": order_index}
        parts[f"Post Alone Order {order}"] = {"PostRotation": (-8.0, 36.0, 3.0), "RotationOrder": order_index}
        parts[f"Pre Alone Order {order}"] = {"PreRotation": (30.0, -20.0, 15.0), "RotationOrder": order_index}
    full = rich_transform(2)
    parts["Full Order YZX"] = dict(full)
    for dropped in full:
        if dropped != "RotationOrder":
            parts[f"Full Order YZX Without {dropped}"] = {key: value for key, value in full.items() if key != dropped}
    objects, connections = "", ""
    for index, (name, properties) in enumerate(parts.items()):
        objects += model_text(500 + index, name, properties)
        connections += f'\tC: "OO", {500 + index}, 0\n'
    return document(objects, connections, "One model per transform property.")


def curve_text(curve_id: int, name: str, times: list, values: list, flags: list, group_sizes: list) -> str:
    key_times = ",".join(str(int(round(time * KTIME_PER_SECOND))) for time in times)
    key_values = ",".join(repr(value) for value in values)
    attr_data = ",".join("0,0,0,0" for _ in flags)
    return (
        f'\tAnimationCurve: {curve_id}, "AnimCurve::{name}", "" {{\n\t\tDefault: 0\n\t\tKeyVer: 4009\n'
        f'\t\tKeyTime: *{len(times)} {{\n\t\t\ta: {key_times}\n\t\t}}\n'
        f'\t\tKeyValueFloat: *{len(values)} {{\n\t\t\ta: {key_values}\n\t\t}}\n'
        f'\t\tKeyAttrFlags: *{len(flags)} {{\n\t\t\ta: {",".join(str(flag) for flag in flags)}\n\t\t}}\n'
        f'\t\tKeyAttrDataFloat: *{len(flags) * 4} {{\n\t\t\ta: {attr_data}\n\t\t}}\n'
        f'\t\tKeyAttrRefCount: *{len(group_sizes)} {{\n\t\t\ta: {",".join(str(size) for size in group_sizes)}\n\t\t}}\n\t}}\n'
    )


def curve_node_text(node_id: int, label: str, defaults: tuple) -> str:
    entries = "".join(f'\t\t\tP: "d|{axis}", "Number", "", "A",{value!r}\n' for axis, value in zip("XYZ", defaults))
    return f'\tAnimationCurveNode: {node_id}, "AnimCurveNode::{label}", "" {{\n\t\tProperties70:  {{\n{entries}\t\t}}\n\t}}\n'


def document(objects: str, connections: str, comment: str) -> str:
    return (
        f"; FBX 7.4.0 project file\n; {comment}\n"
        "FBXHeaderExtension:  {\n\tFBXHeaderVersion: 1003\n\tFBXVersion: 7400\n}\n"
        "GlobalSettings:  {\n\tVersion: 1000\n\tProperties70:  {\n"
        '\t\tP: "UpAxis", "int", "Integer", "",1\n\t\tP: "UpAxisSign", "int", "Integer", "",1\n'
        '\t\tP: "FrontAxis", "int", "Integer", "",2\n\t\tP: "FrontAxisSign", "int", "Integer", "",1\n'
        '\t\tP: "CoordAxis", "int", "Integer", "",0\n\t\tP: "CoordAxisSign", "int", "Integer", "",1\n'
        '\t\tP: "UnitScaleFactor", "double", "Number", "",1\n\t}\n}\n'
        f"Objects:  {{\n{objects}}}\nConnections:  {{\n{connections}}}\n"
    )


def transforms_fixture() -> str:
    objects, connections = "", ""
    for index, order in enumerate(ROTATION_ORDER_NAMES):
        model_id = 1000 + index
        objects += model_text(model_id, f"Order {order}", rich_transform(index))
        connections += f"\tC: \"OO\", {model_id}, 0\n"
    parent_id, child_id = 1100, 1101
    objects += model_text(parent_id, "Parent", {"Lcl Translation": (3.0, 0.0, 0.0), "Lcl Rotation": (0.0, 90.0, 0.0), "Lcl Scaling": (2.0, 2.0, 2.0)})
    objects += model_text(child_id, "Child", {"Lcl Translation": (1.0, 2.0, 3.0), "PreRotation": (0.0, 0.0, 45.0)})
    connections += f'\tC: "OO", {parent_id}, 0\n\tC: "OO", {child_id}, {parent_id}\n'
    return document(objects, connections, "Models with every Euler order, pivots, offsets, pre and post rotation, and a parent chain.")


def animation_fixture() -> str:
    objects = model_text(2000, "Arm", {"Lcl Translation": (1.0, 2.0, 3.0), "PreRotation": (0.0, 20.0, 0.0), "Lcl Rotation": (10.0, 0.0, 0.0), "RotationOrder": 4})
    objects += model_text(2001, "Hand", {"Lcl Translation": (0.0, 1.0, 0.0)})
    connections = '\tC: "OO", 2000, 0\n\tC: "OO", 2001, 2000\n'
    objects += '\tAnimationStack: 3000, "AnimStack::Wave", "" {\n\t\tProperties70:  {\n\t\t\tP: "LocalStart", "KTime", "Time", "",0\n'
    objects += f'\t\t\tP: "LocalStop", "KTime", "Time", "",{2 * KTIME_PER_SECOND}\n\t\t}}\n\t}}\n'
    objects += '\tAnimationLayer: 3001, "AnimLayer::BaseLayer", "" {\n\t}\n'
    connections += '\tC: "OO", 3001, 3000\n'
    objects += curve_node_text(3100, "T", (1.0, 2.0, 3.0))
    connections += '\tC: "OO", 3100, 3001\n\tC: "OP", 3100, 2000, "Lcl Translation"\n'
    objects += curve_text(3101, "TX", [0.0, 1.0, 2.0], [1.0, 4.0, 4.0], [LINEAR_KEY, CONSTANT_KEY], [2, 1])
    objects += curve_text(3102, "TZ", [0.0, 0.5, 2.0], [3.0, 3.0, -3.0], [LINEAR_KEY], [3])
    connections += '\tC: "OP", 3101, 3100, "d|X"\n\tC: "OP", 3102, 3100, "d|Z"\n'
    objects += curve_node_text(3200, "R", (10.0, 0.0, 0.0))
    connections += '\tC: "OO", 3200, 3001\n\tC: "OP", 3200, 2000, "Lcl Rotation"\n'
    objects += curve_text(3201, "RX", [0.0, 1.0, 2.0], [10.0, 100.0, -80.0], [LINEAR_KEY], [3])
    objects += curve_text(3202, "RY", [0.0, 2.0], [0.0, 30.0], [LINEAR_KEY], [2])
    connections += '\tC: "OP", 3201, 3200, "d|X"\n\tC: "OP", 3202, 3200, "d|Y"\n'
    objects += curve_node_text(3300, "S", (1.0, 1.0, 1.0))
    connections += '\tC: "OO", 3300, 3001\n\tC: "OP", 3300, 2001, "Lcl Scaling"\n'
    objects += curve_text(3301, "SY", [0.0, 1.0], [1.0, 2.0], [LINEAR_KEY], [2])
    connections += '\tC: "OP", 3301, 3300, "d|Y"\n'
    objects += model_text(2100, "Bone", {"Lcl Translation": (0.5, 0.0, -1.0), "Lcl Rotation": (0.0, 0.0, 0.0), "RotationOrder": 3})
    connections += '\tC: "OO", 2100, 0\n'
    objects += curve_node_text(3400, "T", (0.5, 0.0, -1.0))
    connections += '\tC: "OO", 3400, 3001\n\tC: "OP", 3400, 2100, "Lcl Translation"\n'
    objects += curve_text(3401, "TY", [0.0, 1.5], [0.0, 3.0], [LINEAR_KEY], [2])
    connections += '\tC: "OP", 3401, 3400, "d|Y"\n'
    objects += curve_node_text(3500, "R", (0.0, 0.0, 0.0))
    connections += '\tC: "OO", 3500, 3001\n\tC: "OP", 3500, 2100, "Lcl Rotation"\n'
    objects += curve_text(3501, "RX", [0.0, 0.5, 1.5], [0.0, 60.0, 20.0], [LINEAR_KEY], [3])
    objects += curve_text(3502, "RZ", [0.0, 1.0], [0.0, -45.0], [LINEAR_KEY], [2])
    connections += '\tC: "OP", 3501, 3500, "d|X"\n\tC: "OP", 3502, 3500, "d|Z"\n'
    return document(objects, connections, "One stack: linear and constant translation, Euler rotation with unequal key times, and scale, on a chain and on a plain model.")


def cubic_fixture() -> str:
    objects = model_text(2000, "Bone", {})
    connections = '\tC: "OO", 2000, 0\n'
    objects += '\tAnimationStack: 3000, "AnimStack::Cubic", "" {\n\t}\n\tAnimationLayer: 3001, "AnimLayer::BaseLayer", "" {\n\t}\n'
    connections += '\tC: "OO", 3001, 3000\n'
    objects += curve_node_text(3100, "T", (0.0, 0.0, 0.0))
    connections += '\tC: "OO", 3100, 3001\n\tC: "OP", 3100, 2000, "Lcl Translation"\n'
    objects += curve_text(3101, "TX", [0.0, 1.0], [0.0, 1.0], [CUBIC_KEY], [2])
    connections += '\tC: "OP", 3101, 3100, "d|X"\n'
    return document(objects, connections, "A cubic key, which the conversion refuses unless the loss is allowed.")


def two_stack_fixture() -> str:
    objects = model_text(2000, "Bone", {})
    connections = '\tC: "OO", 2000, 0\n'
    for index, name in enumerate(["First", "Second"]):
        stack, layer, node, curve = 3000 + 10 * index, 3001 + 10 * index, 3002 + 10 * index, 3003 + 10 * index
        objects += f'\tAnimationStack: {stack}, "AnimStack::{name}", "" {{\n\t}}\n\tAnimationLayer: {layer}, "AnimLayer::BaseLayer", "" {{\n\t}}\n'
        connections += f'\tC: "OO", {layer}, {stack}\n'
        objects += curve_node_text(node, "T", (0.0, 0.0, 0.0))
        connections += f'\tC: "OO", {node}, {layer}\n\tC: "OP", {node}, 2000, "Lcl Translation"\n'
        objects += curve_text(curve, "TX", [0.0, 1.0], [0.0, 1.0 + index], [LINEAR_KEY], [2])
        connections += f'\tC: "OP", {curve}, {node}, "d|X"\n'
    return document(objects, connections, "Two stacks, so a conversion has to be told which one.")


def negative_time_fixture() -> str:
    objects = model_text(2000, "Bone", {})
    connections = '\tC: "OO", 2000, 0\n'
    objects += '\tAnimationStack: 3000, "AnimStack::Early", "" {\n\t}\n\tAnimationLayer: 3001, "AnimLayer::BaseLayer", "" {\n\t}\n'
    connections += '\tC: "OO", 3001, 3000\n'
    objects += curve_node_text(3100, "T", (0.0, 0.0, 0.0))
    connections += '\tC: "OO", 3100, 3001\n\tC: "OP", 3100, 2000, "Lcl Translation"\n'
    objects += curve_text(3101, "TX", [-0.5, 1.0], [0.0, 3.0], [LINEAR_KEY], [2])
    connections += '\tC: "OP", 3101, 3100, "d|X"\n'
    return document(objects, connections, "A key before time zero.")


def blendshape_fixture() -> str:
    objects = model_text(2000, "Face", {})
    connections = '\tC: "OO", 2000, 0\n'
    objects += '\tGeometry: 100, "Geometry::Face", "Mesh" {\n\t\tVertices: *9 {\n\t\t\ta: 0,0,0,1,0,0,0,1,0\n\t\t}\n\t\tPolygonVertexIndex: *3 {\n\t\t\ta: 0,1,-3\n\t\t}\n\t}\n'
    objects += '\tDeformer: 200, "Deformer::Shapes", "BlendShape" {\n\t}\n\tDeformer: 201, "SubDeformer::Smile", "BlendShapeChannel" {\n\t}\n\tDeformer: 202, "SubDeformer::Frown", "BlendShapeChannel" {\n\t}\n'
    connections += '\tC: "OO", 100, 2000\n\tC: "OO", 200, 100\n\tC: "OO", 201, 200\n\tC: "OO", 202, 200\n'
    objects += '\tAnimationStack: 3000, "AnimStack::Blink", "" {\n\t}\n\tAnimationLayer: 3001, "AnimLayer::BaseLayer", "" {\n\t}\n'
    connections += '\tC: "OO", 3001, 3000\n'
    objects += curve_node_text(3100, "DeformPercent", (0.0, 0.0, 0.0)).replace('"d|X"', '"d|DeformPercent"').replace('\t\t\tP: "d|Y", "Number", "", "A",0.0\n', '').replace('\t\t\tP: "d|Z", "Number", "", "A",0.0\n', '')
    connections += '\tC: "OO", 3100, 3001\n\tC: "OP", 3100, 202, "DeformPercent"\n'
    objects += curve_text(3101, "DeformPercent", [0.0, 1.0], [0.0, 50.0], [LINEAR_KEY], [2])
    connections += '\tC: "OP", 3101, 3100, "d|DeformPercent"\n'
    return document(objects, connections, "A blendshape weight animated in percent, on the second channel of a mesh.")


FIXTURES = {
    "scene_blendshape.fbx": blendshape_fixture,
    "scene_transforms.fbx": transforms_fixture,
    "scene_transform_parts.fbx": parts_fixture,
    "scene_animation.fbx": animation_fixture,
    "scene_cubic_key.fbx": cubic_fixture,
    "scene_two_stacks.fbx": two_stack_fixture,
    "scene_negative_time.fbx": negative_time_fixture,
}


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("folder", type=Path)
    folder = parser.parse_args(argv[1:]).folder
    for name, build in FIXTURES.items():
        (folder / name).write_bytes(build().encode("utf-8"))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
