import json

import numpy as np
import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets import meshes
from resonite_assets.binary import AssetFormatError
from resonite_assets.compression import AssetEncoding
from resonite_assets.conversion import LossRefusedError
from resonite_assets.fbx import FbxBlendShapeLayout, FbxDocument, FbxMeshOptions
from resonite_assets.fbx import to_mesh
from resonite_assets.meshes import ColorProfile

# The .NET engine tests compare these conversions with Resonite's own import; these hold the converter to its fixtures.
CONVERSIONS = json.loads(fixture_path("fbx/conversions.json").read_text(encoding="utf-8"))


def converted(name, options=None):
    return to_mesh.convert_file(fixture_path(f"fbx/{name}.fbx"), options or FbxMeshOptions(allowed_losses=to_mesh.LOSS_NAMES))


# One geometry: a triangle, then the given objects and connections after the mesh's own.
def ascii_document(polygon_indices, extra_objects="", extra_connections=""):
    count = len(polygon_indices.split(","))
    text = f"""
Objects:  {{
    Geometry: 100, "Geometry::Shape", "Mesh" {{
        Vertices: *12 {{ a: 0,0,0,1,0,0,0,1,0,1,1,0 }}
        PolygonVertexIndex: *{count} {{ a: {polygon_indices} }}
    }}
    Model: 200, "Model::Shape", "Mesh" {{
    }}
    {extra_objects}
}}
Connections:  {{
    C: "OO",200,0
    C: "OO",100,200
    {extra_connections}
}}
"""
    return FbxDocument.read(text.encode("utf-8"))


@pytest.mark.parametrize("case", CONVERSIONS["cases"], ids=lambda case: case["input"])
def test_every_case_converts_to_its_meshx_with_the_listed_losses(case):
    conversion = to_mesh.convert_file(fixture_path(f"fbx/{case['input']}"), FbxMeshOptions(allowed_losses=case["allow"]))

    assert meshes.to_bytes(conversion.mesh, AssetEncoding.PLAIN) == fixture_bytes(f"fbx/{case['output']}")
    assert {loss.name: loss.count for loss in conversion.losses} == case["losses"]
    assert len(conversion.warnings) == case["warnings"]


def test_a_loss_that_was_not_allowed_is_refused():
    with pytest.raises(LossRefusedError) as refused:
        converted("synthetic_mesh", FbxMeshOptions())
    assert sorted(loss.name for loss in refused.value.losses) == [to_mesh.COLOUR_SETS_BEYOND_FIRST, to_mesh.LINE_POLYGONS]


def test_colours_are_stored_as_srgb_unless_told_otherwise():
    assert converted("blender_polygons").mesh.color_profile == ColorProfile.sRGB
    linear = converted("blender_polygons", FbxMeshOptions(vertex_colour_profile=ColorProfile.Linear))
    assert linear.mesh.color_profile == ColorProfile.Linear
    with pytest.raises(ValueError):
        converted("blender_polygons", FbxMeshOptions(vertex_colour_profile=ColorProfile.sRGBAlpha))


def test_each_material_is_a_submesh_and_each_polygon_a_fan():
    mesh = converted("blender_polygons").mesh
    # A quad and a triangle use material 0, the pentagon material 1.
    assert [submesh.element_count for submesh in mesh.submeshes] == [3, 3]
    assert len(mesh.uv_channels) == 2


def test_a_cluster_is_a_bone_bound_by_its_transform():
    mesh = converted("blender_skinned").mesh
    assert [bone.name for bone in mesh.bones] == ["Lower", "Upper"]
    assert mesh.bones[1].bind_pose[7] == -1.0
    assert np.allclose(mesh.bone_weights[:, 0] + mesh.bone_weights[:, 1], 1.0, atol=1e-6)


def test_a_channel_is_one_blendshape_named_as_the_author_named_it():
    mesh = converted("blender_shape_keys").mesh
    assert [shape.name for shape in mesh.blend_shapes] == ["Raise", "Widen"]
    assert all([frame.weight for frame in shape.frames] == [1.0] for shape in mesh.blend_shapes)


def test_the_shapes_of_one_channel_are_its_frames_at_their_full_weights():
    document = ascii_document("0,1,-3", """
        Deformer: 300, "Deformer::Shape", "BlendShape" {
        }
        Deformer: 301, "SubDeformer::Smile", "BlendShapeChannel" {
            FullWeights: *2 { a: 40,100 }
        }
        Geometry: 302, "Geometry::Half", "Shape" {
            Indexes: *1 { a: 1 }
            Vertices: *3 { a: 0,0,1 }
        }
        Geometry: 303, "Geometry::Full", "Shape" {
            Indexes: *1 { a: 1 }
            Vertices: *3 { a: 0,0,2 }
        }
        """, """
        C: "OO",300,100
        C: "OO",301,300
        C: "OO",302,301
        C: "OO",303,301
        """)
    (shape,) = to_mesh.convert(document).mesh.blend_shapes
    assert shape.name == "Smile"
    assert [frame.weight for frame in shape.frames] == [float(np.float32(0.4)), 1.0]
    assert [float(frame.position_deltas[:, 2].max()) for frame in shape.frames] == [1.0, 2.0]


def test_shapes_can_be_split_and_named_as_the_import_names_them():
    mesh = converted("synthetic_in_between", FbxMeshOptions(blend_shape_layout=FbxBlendShapeLayout.PER_SHAPE_AS_IMPORTED)).mesh
    assert [shape.name for shape in mesh.blend_shapes] == ["Smile.Half", "Smile.Full"]
    assert all([frame.weight for frame in shape.frames] == [1.0] for shape in mesh.blend_shapes)
    assert [float(shape.frames[0].position_deltas[:, 1].max()) for shape in mesh.blend_shapes] == [0.25, 0.5]


@pytest.mark.parametrize("indices", ["0,1,-5", "0,1,2"])
def test_a_polygon_outside_the_vertices_or_without_an_end_is_refused(indices):
    with pytest.raises(AssetFormatError):
        to_mesh.convert(ascii_document(indices))


def test_a_geometry_without_its_polygons_is_refused():
    text = """
Objects:  {
    Geometry: 100, "Geometry::Shape", "Mesh" {
        Vertices: *3 { a: 0,0,0 }
    }
    Model: 200, "Model::Shape", "Mesh" {
    }
}
Connections:  {
    C: "OO",200,0
    C: "OO",100,200
}
"""
    with pytest.raises(AssetFormatError):
        to_mesh.convert(FbxDocument.read(text.encode("utf-8")))


def test_a_mesh_is_chosen_by_name():
    assert to_mesh.convert(ascii_document("0,1,-3"), FbxMeshOptions(mesh_name="Shape")).mesh.vertex_count == 3
    with pytest.raises(ValueError):
        to_mesh.convert(ascii_document("0,1,-3"), FbxMeshOptions(mesh_name="Other"))
