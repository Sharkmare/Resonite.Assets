from __future__ import annotations

import hashlib

from . import yaml

REPEATED_KEYS_FORM = "$entries"


def node(value: yaml.YamlNode):
    if isinstance(value, yaml.YamlScalar):
        return value.value
    if isinstance(value, yaml.YamlSequence):
        return [node(item) for item in value.items]
    if value.has_repeated_keys:
        return {REPEATED_KEYS_FORM: [[key, node(item)] for key, item in value.entries]}
    return {key: node(item) for key, item in value.entries}


def documents(unity_file) -> list:
    return [{"class_id": document.class_id, "file_id": str(document.file_id), "stripped": document.stripped,
             "type": document.type_name, "fields": node(document.fields)} for document in unity_file.documents]


def reference(value) -> dict | None:
    if value is None:
        return None
    return {"file_id": str(value.file_id), "guid": value.guid, "type": value.type}


def _vector(value) -> dict:
    return {"x": value.x, "y": value.y}


def _numbers(values) -> list:
    return [{"name": number.name, "value": number.value} for number in values]


def material(unity_material) -> dict:
    return {
        "name": unity_material.name,
        "shader": reference(unity_material.shader),
        "parent": reference(unity_material.parent),
        "keywords": list(unity_material.keywords),
        "invalid_keywords": list(unity_material.invalid_keywords),
        "custom_render_queue": unity_material.custom_render_queue,
        "lightmap_flags": unity_material.lightmap_flags,
        "double_sided_gi": unity_material.double_sided_gi,
        "enable_instancing_variants": unity_material.enable_instancing_variants,
        "disabled_shader_passes": list(unity_material.disabled_shader_passes),
        "string_tags": [[key, value] for key, value in unity_material.string_tags],
        "textures": [{"name": texture.name, "texture": reference(texture.texture), "scale": _vector(texture.scale),
                      "offset": _vector(texture.offset)} for texture in unity_material.textures],
        "floats": _numbers(unity_material.floats),
        "ints": _numbers(unity_material.ints),
        "colors": [{"name": color.name, "r": color.r, "g": color.g, "b": color.b, "a": color.a}
                   for color in unity_material.colors],
    }


def _mesh_vector(vector) -> dict:
    return {"x": vector.x, "y": vector.y, "z": vector.z}


def _mesh_box(box) -> dict:
    return {"center": _mesh_vector(box.center), "extent": _mesh_vector(box.extent)}


def mesh(unity_mesh) -> dict:
    return {
        "name": unity_mesh.name, "serialized_version": unity_mesh.serialized_version,
        "compression": unity_mesh.compression,
        "index_format": unity_mesh.index_format, "vertex_count": unity_mesh.vertex_count,
        "bounds": _mesh_box(unity_mesh.bounds),
        "sub_meshes": [{"first_byte": sub.first_byte, "index_count": sub.index_count, "topology": sub.topology,
                        "base_vertex": sub.base_vertex, "first_vertex": sub.first_vertex,
                        "vertex_count": sub.vertex_count, "bounds": _mesh_box(sub.bounds)} for sub in unity_mesh.sub_meshes],
        "indices": list(unity_mesh.indices),
        "layout": [{"stream": slot.stream, "offset": slot.offset, "format": slot.format, "dimension": slot.dimension}
                   for slot in unity_mesh.layout],
        "channels": [{"name": channel.name, "format": channel.format, "dimension": channel.dimension,
                      "values": list(channel.values)} for channel in unity_mesh.channels],
        "shape_vertices": [{"vertex": _mesh_vector(shape.vertex), "normal": _mesh_vector(shape.normal),
                            "tangent": _mesh_vector(shape.tangent), "index": shape.index} for shape in unity_mesh.shape_vertices],
        "shapes": [{"first_vertex": shape.first_vertex, "vertex_count": shape.vertex_count,
                    "has_normals": shape.has_normals, "has_tangents": shape.has_tangents} for shape in unity_mesh.shapes],
        "shape_channels": [{"name": channel.name, "name_hash": channel.name_hash, "frame_index": channel.frame_index,
                            "frame_count": channel.frame_count} for channel in unity_mesh.shape_channels],
        "full_weights": list(unity_mesh.full_weights),
        "bind_poses": [list(pose) for pose in unity_mesh.bind_poses],
        "bones_bounds": [{"min": _mesh_vector(box.min), "max": _mesh_vector(box.max)} for box in unity_mesh.bones_bounds],
        "bone_name_hashes": unity_mesh.bone_name_hashes, "root_bone_name_hash": unity_mesh.root_bone_name_hash,
    }


def _human_vector(vector) -> dict:
    parts = {"x": vector.x, "y": vector.y, "z": vector.z}
    if vector.w is not None:
        parts["w"] = vector.w
    return parts


def human_description(description) -> dict:
    return {
        "guid": description.guid, "serialized_version": description.serialized_version,
        "importer": dict(description.importer), "settings": dict(description.settings),
        "root_motion_bone_rotation": (_human_vector(description.root_motion_bone_rotation)
                                      if description.root_motion_bone_rotation is not None else None),
        "human": [{"bone_name": bone.bone_name, "human_name": bone.human_name,
                   "limit": {"min": _human_vector(bone.limit.min), "max": _human_vector(bone.limit.max),
                             "value": _human_vector(bone.limit.value), "length": bone.limit.length,
                             "modified": bone.limit.modified}} for bone in description.human],
        "skeleton": [{"name": bone.name, "parent_name": bone.parent_name, "position": _human_vector(bone.position),
                      "rotation": _human_vector(bone.rotation), "scale": _human_vector(bone.scale),
                      "transform_modified": bone.transform_modified} for bone in description.skeleton],
    }


def texture_importer(importer) -> dict:
    return {"guid": importer.guid, "serialized_version": importer.serialized_version,
            "settings": dict(importer.settings), "mipmaps": dict(importer.mipmaps), "sampler": dict(importer.sampler),
            "normal_map": dict(importer.normal_map), "sprite": dict(importer.sprite),
            "platforms": [dict(platform) for platform in importer.platforms]}


def package(unity_package) -> dict:
    icon = unity_package.icon
    return {"icon": None if icon is None else {"length": icon.length, "sha256": icon.sha256}, "entries": [{
        "guid": entry.guid,
        "path": entry.path,
        "pathname_extra_lines": list(entry.pathname_extra_lines),
        "meta_sha256": hashlib.sha256(entry.meta).hexdigest() if entry.meta is not None else None,
        "asset_length": entry.asset_length if entry.has_asset else None,
        "asset_sha256": entry.asset_sha256,
        "preview": entry.has_preview,
        "apple_double": [{"member": item.member, "length": item.length, "sha256": item.sha256}
                         for item in entry.apple_double],
    } for entry in unity_package.entries]}
