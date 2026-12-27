# Writes the geometry number edge inputs, cases.json and library_cases.json beside itself.
import base64
import json
import struct
import sys
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
FIXTURES = HERE.parents[1]
sys.path.insert(0, str(FIXTURES.parent / "python" / "src"))
sys.path.insert(0, str(FIXTURES / "fbx"))

from build_fbx_fixtures import Node, Prop, encode_binary  # noqa: E402
from resonite_assets import meshes  # noqa: E402
from resonite_assets.fbx.document import FbxDocument  # noqa: E402

CASES = []
LIBRARY_CASES = []


def refusal(name, args, *stderr):
    CASES.append({"name": name, "args": args, "exit": 1, "stderr": list(stderr)})


def library(name, operation, source, *stderr):
    LIBRARY_CASES.append({"name": name, "operation": operation, "input": source, "stderr": list(stderr)})


def write(name, content):
    data = content.encode("utf-8") if isinstance(content, str) else content
    (HERE / name).write_bytes(data)


def replaced(text, old, new):
    assert text.count(old) >= 1, old
    return text.replace(old, new, 1)


def unity():
    base = (FIXTURES / "unity" / "legacy" / "Triangle.asset").read_text(encoding="utf-8").replace("\r\n", "\n")
    start = base.index("  - e00: 1")
    end = base.index("  m_BoneNameHashes")
    base = base[:end] + base[start:end] * 2 + base[end:]
    write("bones.txt", "Root\nTip\nEnd\n")
    edits = [
        ("unity_index_count_huge", "indexCount: 3", "indexCount: 9223372036854775807",
         ["m_SubMeshes[0] reaches past m_IndexBuffer", "indexCount 9223372036854775807"]),
        ("unity_first_byte_huge", "firstByte: 0", "firstByte: 9223372036854775806",
         ["m_SubMeshes[0] reaches past m_IndexBuffer", "firstByte 9223372036854775806"]),
        ("unity_index_count_underscore", "indexCount: 3", "indexCount: 0_3", ["m_SubMeshes[0].indexCount is not an integer", "'0_3'"]),
        ("unity_channel_dimension_wide", "dimension: 3", "dimension: 4294967299", ["m_Channels[0].dimension is not an integer", "4294967299"]),
        ("unity_channel_offset_negative", "offset: 12", "offset: -12", ["m_Channels[1]", "offset -12"]),
        ("unity_vertex_count_negative", "m_VertexCount: 3", "m_VertexCount: -3", ["m_VertexCount is negative: -3"]),
        ("unity_shape_index_fullwidth", "index: 1\n", "index: \uff11\n", ["m_Shapes.vertices[0].index is not an integer"]),
        ("unity_delta_overflows", "z: .5}\n      normal", "z: 1e39}\n      normal", ["m_Shapes.vertices[0].vertex.z is '1e39'", "does not fit a 32-bit float"]),
        ("unity_bind_pose_inf", "e00: 1\n", "e00: inf\n", ["m_BindPose[0].e00 is 'inf', not a number"]),
        ("unity_full_weight_underscore", "- 100\n", "- 1_0\n", ["m_Shapes.fullWeights[0] is '1_0', not a number"]),
        ("unity_frame_count_wraps", "frameIndex: 0\n      frameCount: 1", "frameIndex: 1\n      frameCount: 2147483647",
         ["names frames past", "frameIndex 1, frameCount 2147483647"]),
    ]
    arguments = lambda name: ["unity", "mesh-to-meshx", f"{{case}}/{name}.asset", "{out}/out.meshx", "--bone-names", "{case}/bones.txt"]
    for name, old, new, stderr in edits:
        write(f"{name}.asset", replaced(base, old, new))
        refusal(name, arguments(name), *stderr)
    spelt = replaced(replaced(base, "z: .5}\n      normal", "z: NaN}\n      normal"), "e03: 0", "e03: -Infinity")
    write("unity_nan_and_infinity.asset", spelt)
    CASES.append({"name": "unity_nan_and_infinity", "args": arguments("unity_nan_and_infinity"), "exit": 0,
                  "outputs": {"out.meshx": "unity_nan_and_infinity.meshx"}})


def unity_compressed():
    base = (FIXTURES / "unity" / "unity_made" / "CompressedLow.asset").read_text(encoding="utf-8").replace("\r\n", "\n")
    before, after = base.split("m_FloatColors:", 1)
    spelt = before + "m_FloatColors:" + replaced(after, "m_Range: 1\n", "m_Range: NaN\n")
    write("unity_float_colour_nan.asset", spelt)
    refusal("unity_float_colour_nan", ["unity", "mesh-to-meshx", "{case}/unity_float_colour_nan.asset", "{out}/out.meshx"],
            "m_CompressedMesh.m_FloatColors item 0 is NaN; a colour must be finite")


def mesh(**changes):
    built = meshes.Mesh(positions=np.array([[0, 0, 0], [1, 0, 0], [0, 1, 0]], np.float32))
    built.submeshes.append(meshes.Submesh(meshes.SubmeshTopology.Triangles, np.array([0, 1, 2], np.int32)))
    for key, value in changes.items():
        setattr(built, key, value)
    return built


def meshx():
    plain = lambda built: meshes.to_bytes(built, meshes.AssetEncoding.PLAIN)
    bound = mesh(bone_indices=np.array([[0, -1, -1, -1], [0, 70000, -1, -1], [0, -5, -1, -1]], np.int32),
                 bone_weights=np.array([[1, 0, 0, 0]] * 3, np.float32),
                 bones=[meshes.Bone("Root", tuple(float(row == column) for row in range(4) for column in range(4)))])
    write("bone_index_past_bones.meshx", plain(bound))
    library("bone_index_past_bones", "gltf-export", "bone_index_past_bones.meshx", "Vertex 1 names bone 70000", "1 bones")
    write("submesh_index_negative.meshx", plain(mesh(submeshes=[meshes.Submesh(meshes.SubmeshTopology.Triangles, np.array([0, -1, 2], np.int32))])))
    library("submesh_index_negative", "gltf-export", "submesh_index_negative.meshx", "Submesh 0 index", "is -1", "3 vertices")
    nan = mesh()
    nan.positions = np.array([[0, 0, 0], [1, float("nan"), 0], [0, 1, 0]], np.float32)
    write("position_nan.meshx", plain(nan))
    library("position_nan", "gltf-export", "position_nan.meshx", "bounds cannot hold NaN or infinity", "element 1 component 1 is NaN")

    triangles = plain(mesh())
    count_at = triangles.index(b"Triangles") + len(b"Triangles")
    assert triangles[count_at] == 1
    write("submesh_count_huge.meshx", triangles[:count_at] + bytes([0xD6, 0xAA, 0xD5, 0xAA, 0x05]) + triangles[count_at + 1:])
    refusal("submesh_count_huge", ["convert", "{case}/submesh_count_huge.meshx", "{out}/out.meshx"], "Submesh of 1431655766 elements is too large")

    sparse = meshes.BlendShape("Smile", meshes.BlendShapeStorage.Sparse)
    frame = meshes.BlendShapeFrame(1.0, np.array([[0, 0, 1]], np.float32), ranges=[meshes.SparseRange(0, 1, 1)])
    sparse.frames.append(frame)
    valid = plain(mesh(blend_shapes=[sparse]))
    assert valid.endswith(bytes([1, 0, 1, 1]))
    write("sparse_range_wraps.meshx", valid[:-3] + bytes([0, 1, 0xFF, 0xFF, 0xFF, 0xFF, 0x07]))
    refusal("sparse_range_wraps", ["convert", "{case}/sparse_range_wraps.meshx", "{out}/out.meshx"],
            "Blendshape 'Smile' has a range outside its data or the mesh", "frame 0, range 0", "length 2147483647")


def version_4_weights():
    text = lambda value: bytes([len(value)]) + value
    body = struct.pack("<9f", 0, 0, 0, 1, 0, 0, 0, 1, 0)
    for first in (float("nan"), 2.0, 1.0):
        body += bytes([0, 1, 0, 0]) + struct.pack("<4f", first, 1, 0, 0)
    body += text(b"Triangles") + bytes([1]) + struct.pack("<3i", 0, 1, 2)
    identity = struct.pack("<16f", *(float(row == column) for row in range(4) for column in range(4)))
    body += text(b"Root") + identity + text(b"Tip") + identity
    header = text(b"MeshX") + struct.pack("<iI", 4, 8) + bytes([3, 1, 2, 0, 0])
    write("version_4_nan_weight.meshx", header + body)
    CASES.append({"name": "version_4_nan_weight", "args": ["convert", "{case}/version_4_nan_weight.meshx", "{out}/out.meshx", "--encoding", "plain"],
                  "exit": 0, "outputs": {"out.meshx": "version_4_nan_weight.converted.meshx"}})


def gltf_document(positions=None, extra_accessors=(), attributes=None, **root):
    positions = positions or [0, 0, 0, 1, 0, 0, 0, 1, 0]
    blobs = [struct.pack(f"<{len(positions)}f", *positions)] + [blob for blob, _ in extra_accessors]
    offset, views = 0, []
    for blob in blobs:
        views.append({"buffer": 0, "byteOffset": offset, "byteLength": len(blob)})
        offset += len(blob)
    accessors = [{"bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3"}]
    accessors += [{"bufferView": index + 1, **description} for index, (_, description) in enumerate(extra_accessors)]
    document = {
        "asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"mesh": 0, "name": "Body"}],
        "meshes": [{"primitives": [{"attributes": {"POSITION": 0, **(attributes or {})}}]}],
        "accessors": accessors, "bufferViews": views,
        "buffers": [{"byteLength": offset, "uri": "data:application/octet-stream;base64," + base64.b64encode(b"".join(blobs)).decode()}],
    }
    document.update(root)
    return document


def skinned(joints, weights, sets=1):
    extra, attributes = [], {}
    for number in range(sets):
        extra.append((struct.pack("<12I", *joints * 3), {"componentType": 5125, "count": 3, "type": "VEC4"}))
        attributes[f"JOINTS_{number}"] = len(extra)
        extra.append((struct.pack("<12f", *weights * 3), {"componentType": 5126, "count": 3, "type": "VEC4"}))
        attributes[f"WEIGHTS_{number}"] = len(extra)
    nodes = [{"mesh": 0, "skin": 0, "name": "Body"}] + [{"name": f"Bone{index}"} for index in range(8)]
    return gltf_document(extra_accessors=extra, attributes=attributes, nodes=nodes, scenes=[{"nodes": list(range(9))}],
                         skins=[{"joints": list(range(1, 9))}])


def gltf():
    def case(name, document, *stderr):
        write(f"{name}.gltf", document if isinstance(document, str) else json.dumps(document))
        refusal(name, ["check", f"{{case}}/{name}.gltf"], *stderr)

    text = json.dumps(gltf_document())
    case("gltf_count_fraction", replaced(text, '"count": 3', '"count": 3.5'), "accessors[0].count is 3.5, not a 32-bit integer")
    case("gltf_nan_literal", replaced(text, '"version": "2.0"}', '"version": "2.0", "extras": NaN}'), "The glTF JSON cannot be read")
    case("gltf_joint_past_int", skinned([4294967295, 0, 0, 0], [1, 0, 0, 0]), "names joint 4294967295", "the skin has 8")

    case("gltf_weight_sum_overflows", skinned([0, 1, 2, 3], [3e38, 3e38, 3e38, 3e38], sets=2),
         "Vertex 0 has kept weights summing to infinity")

    document = json.dumps(gltf_document()).encode()
    document += b" " * (-len(document) % 4)
    declared = 20 + len(document) - 4
    write("glb_chunk_past_length.glb", struct.pack("<4sII", b"glTF", 2, declared) + struct.pack("<I4s", len(document), b"JSON") + document)
    refusal("glb_chunk_past_length", ["check", "{case}/glb_chunk_past_length.glb"], "A GLB chunk", "past the end of the file")

    nan = float("nan")
    deltas = struct.pack("<9f", 0, 0, nan, 0, 0, nan, 0, 0, nan)
    shape = gltf_document(extra_accessors=[(deltas, {"componentType": 5126, "count": 3, "type": "VEC3"})])
    shape["meshes"][0]["primitives"][0]["targets"] = [{"POSITION": 1}]
    shape["meshes"][0]["extras"] = {"targetNames": ["Smile"]}
    write("check_blendshape_nan.gltf", json.dumps(shape))
    CASES.append({"name": "check_blendshape_nan", "args": ["check", "{case}/check_blendshape_nan.gltf"], "exit": 0, "stdout": "check_blendshape_nan.txt"})

    def material(**pbr):
        document = gltf_document()
        document["materials"] = [{"name": "Skin", "pbrMetallicRoughness": pbr}]
        document["meshes"][0]["primitives"][0]["material"] = 0
        return json.dumps(document)

    refused = [("check_factor_past_float", material(metallicFactor="X").replace('"X"', "1e39"),
                "materials[0].pbrMetallicRoughness.metallicFactor is 1e39"),
               ("check_factor_huge_integer", material(roughnessFactor=10 ** 40),
                "materials[0].pbrMetallicRoughness.roughnessFactor is 1" + "0" * 40),
               ]
    for name, document, message in refused:
        write(f"{name}.gltf", document)
        refusal(name, ["check", f"{{case}}/{name}.gltf"], f"{message}, which does not fit a 32-bit float")

    def textured(sampler="0", index="0"):
        document = gltf_document()
        document["materials"] = [{"name": "Skin", "pbrMetallicRoughness": {"baseColorTexture": {"index": "@I"}}}]
        document["meshes"][0]["primitives"][0]["material"] = 0
        document.update(textures=[{"sampler": "@S", "source": 0}], samplers=[{}], images=[{"uri": "data:image/png;base64,AAAA"}])
        return json.dumps(document).replace('"@I"', index).replace('"@S"', sampler)

    at = "materials[0].pbrMetallicRoughness.baseColorTexture.index"
    case("check_sampler_past_int", textured(sampler="1e99"), "textures[0].sampler is 1e99, not a 32-bit integer")
    case("check_texture_index_string", textured(index='"a"'), at, "not a 32-bit integer")
    write("check_texture_integers_as_floats.gltf", textured(sampler="0.0", index="0e0"))
    repeated = replaced(textured(), '"name": "Body"', '"name": "Body", "name": "Other"')
    write("check_repeated_key_beside_float.gltf", replaced(repeated, '"count": 3', '"count": 3.0'))
    for name in ("check_texture_integers_as_floats", "check_repeated_key_beside_float"):
        CASES.append({"name": name, "args": ["check", f"{{case}}/{name}.gltf"], "exit": 0})
    case("gltf_version_1", replaced(json.dumps(gltf_document()), '"version": "2.0"', '"version": "1.0"'), "glTF version 1.0; only 2 is read")

    body = json.dumps(gltf_document())
    unread = json.loads(body)
    unread["extras"] = {"limit": "HUGE"}
    unread["extensions"] = {"VENDOR_unknown": {"range": ["-HUGE", "HUGE"]}}
    unread["accessors"][0]["min"], unread["accessors"][0]["max"] = ["-HUGE"] * 3, ["HUGE"] * 3
    imported = [("check_scale_rounds_to_zero", replaced(body, '"name": "Body"', '"scale": [1, 1e-50, 1], "name": "Body"')),
                ("check_unread_numbers_past_double", json.dumps(unread).replace('"-HUGE"', "-1.8e308").replace('"HUGE"', "1.8e308")),
                ("check_count_written_as_float", replaced(body, '"count": 3', '"count": 3.0'))]
    for name, document in imported:
        write(f"{name}.gltf", document)
        CASES.append({"name": name, "args": ["check", f"{{case}}/{name}.gltf"], "exit": 0})


def binary_fbx_node(name, properties=b"", count=0, children=(), at=0):
    head = 13 + len(name)
    body_at = at + head + len(properties)
    body = b""
    for child in children:
        body += child(body_at + len(body))
    if children:
        body += bytes(13)
    end = body_at + len(body)
    return struct.pack("<IIIB", end, count, len(properties), len(name)) + name + properties + body


def binary_fbx_infinite_rotation():
    text = lambda value: b"S" + struct.pack("<I", len(value)) + value
    number = lambda value: b"D" + struct.pack("<d", value)
    node = lambda name, properties=(), children=(): lambda at: binary_fbx_node(name, b"".join(properties), len(properties), children, at)
    rotation = node(b"P", [text(b"Lcl Rotation"), text(b"Lcl Rotation"), text(b""), text(b"A"), number(float("inf")), number(0), number(0)])
    model = node(b"Model", [b"L" + struct.pack("<q", 2000), text(b"Arm\x00\x01Model"), text(b"LimbNode")], [node(b"Properties70", children=[rotation])])
    top = b"Kaydara FBX Binary  \x00\x1a\x00" + struct.pack("<I", 7400)
    top += node(b"Objects", children=[model])(len(top))
    write("fbx_rotation_infinite.fbx", top + bytes(13))
    library("fbx_rotation_infinite", "fbx-animation", "fbx_rotation_infinite.fbx", "Model 'Arm' property 'Lcl Rotation' is infinity")


def fbx():
    mesh_text = (FIXTURES / "fbx" / "synthetic_shape_without_normals.fbx").read_text(encoding="utf-8").replace("\r\n", "\n")
    scene_text = (FIXTURES / "fbx" / "scene_animation.fbx").read_text(encoding="utf-8").replace("\r\n", "\n")

    def case(name, text, output, *stderr):
        write(f"{name}.fbx", text)
        library(name, "fbx-mesh" if output.endswith(".meshx") else "fbx-animation", f"{name}.fbx", *stderr)

    case("fbx_vertex_overflows", replaced(mesh_text, "a: 0,0,0,1,0,0", "a: 1e39,0,0,1,0,0"), "out.meshx",
         "Vertices value 0 is", "does not fit a 32-bit float")
    for name, text in (("fbx_vertex_rounds_to_zero", replaced(mesh_text, "a: 0,0,0,1,0,0", "a: 1e-50,0,0,1,0,0")),
                       ("fbx_number_below_double", replaced(mesh_text, "a: 0,0,0,1,0,0", "a: 1e-400,0,0,1,0,0")),
                       ("fbx_rotation_rounds_to_zero", replaced(scene_text, '"A",10.0,0.0,0.0', '"A",1e-50,0.0,0.0'))):
        write(f"{name}.fbx", text)
        CASES.append({"name": name, "args": ["check", f"{{case}}/{name}.fbx"], "exit": 0})
    case("fbx_text_number_infinite", replaced(mesh_text, "a: 0,0,0,1,0,0", "a: 1e999,0,0,1,0,0"), "out.meshx", "'1e999' is out of range")
    case("fbx_rotation_overflows", replaced(scene_text, '"A",10.0,0.0,0.0', '"A",1e39,0.0,0.0'), "out.animx",
         "Model 'Arm' property 'Lcl Rotation' is", "fit a 32-bit float")
    case("fbx_curve_key_overflows", replaced(scene_text, "a: 1.0,4.0,4.0", "a: 1.0,1e39,4.0"), "out.animx", "value 1 is", "does not fit a 32-bit float")
    case("fbx_translation_sum_overflows", replaced(scene_text, '"A",1.0,2.0,3.0\n',
         '"A",3e38,2.0,3.0\n\t\t\tP: "RotationOffset", "Vector3D", "", "",3e38,0.0,0.0\n'), "out.animx",
         "A transform's position is", "does not fit a 32-bit float")


def binary_fbx_skin_weights():
    source = FbxDocument.read_file(FIXTURES / "fbx" / "synthetic_five_influences.fbx")

    def node(read, weight):
        props = [Prop(prop.type, prop.value.tolist() if isinstance(prop.value, np.ndarray) else prop.value) for prop in read.properties]
        if read.name == "Weights" and weight is not None:
            props = [Prop("d", [weight])]
        children = [node(child, weight) for child in read.children]
        return Node(read.name, props, children)

    for name, weight, word in (("fbx_skin_weight_nan", float("nan"), "NaN"),
                               ("fbx_skin_weight_negative_infinite", float("-inf"), "-infinity")):
        write(f"{name}.fbx", encode_binary([node(read, weight) for read in source.nodes], 7400))
        library(name, "fbx-mesh", f"{name}.fbx", f"Cluster 'Bone 1' weight 0 is {word}")


unity()
unity_compressed()
meshx()
version_4_weights()
gltf()
fbx()
binary_fbx_infinite_rotation()
binary_fbx_skin_weights()
write("cases.json", json.dumps({"cases": CASES}, indent=1) + "\n")
write("library_cases.json", json.dumps({"cases": LIBRARY_CASES}, indent=1) + "\n")
print(len(CASES), "CLI cases,", len(LIBRARY_CASES), "library cases")
