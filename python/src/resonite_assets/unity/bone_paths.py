from __future__ import annotations

import struct
import zlib
from typing import Iterable

from ..binary import AssetFormatError
from .human_description import UnityHumanDescription
from .mesh import UnityMesh
from .scene_graph import UnitySceneGraph

PATH_SEPARATOR = "/"
MAXIMUM_DEPTH = 256


def hash_path(path: str) -> int:
    """Unity's hash of a transform path: the CRC-32 of its bytes, '/'-joined from the avatar root."""
    return zlib.crc32(path.encode("utf-8")) & 0xFFFFFFFF


def bone_hashes(unity_mesh: UnityMesh) -> tuple:
    text = unity_mesh.bone_name_hashes
    if len(text) % 8 or any(character not in "0123456789abcdefABCDEF" for character in text):
        raise AssetFormatError(f"Unity mesh '{unity_mesh.name}': m_BoneNameHashes is not a whole number of 32 bit hex values.")
    return struct.unpack(f"<{len(text) // 8}I", bytes.fromhex(text))


def suffix_paths(chain: list) -> list:
    """Every path a chain of names gives from some ancestor down, since the avatar root is not known."""
    return [PATH_SEPARATOR.join(chain[start:]) for start in range(len(chain))]


def skeleton_paths(description: UnityHumanDescription) -> list:
    """The paths of a model's skeleton transforms, from every ancestor down."""
    by_name = {bone.name: bone for bone in description.skeleton}
    paths = []
    for bone in description.skeleton:
        chain, current = [bone.name], bone
        while current.parent_name is not None and current.parent_name in by_name and len(chain) < MAXIMUM_DEPTH:
            current = by_name[current.parent_name]
            chain.append(current.name)
        paths.extend(suffix_paths(chain[::-1]))
    return paths


def scene_paths(graph: UnitySceneGraph) -> list:
    """The paths of a prefab or scene's objects, from every ancestor down."""
    paths = []
    for scene_object in graph.objects.values():
        chain, current = [scene_object.name], scene_object
        while current.parent is not None and current.parent in graph.objects and len(chain) < MAXIMUM_DEPTH:
            current = graph.objects[current.parent]
            chain.append(current.name)
        paths.extend(suffix_paths(chain[::-1]))
    return paths


def resolve(unity_mesh: UnityMesh, candidate_paths: Iterable) -> list:
    """The path of each bind pose, None where none hashes to it, refusing a shared hash."""
    by_hash: dict = {}
    for path in candidate_paths:
        known = by_hash.setdefault(hash_path(path), path)
        if known != path:
            by_hash[hash_path(path)] = None
    resolved = []
    for index, value in enumerate(bone_hashes(unity_mesh)):
        if value in by_hash and by_hash[value] is None:
            raise AssetFormatError(f"Unity mesh '{unity_mesh.name}': bone {index} hash {value} matches more than one candidate path.")
        resolved.append(by_hash.get(value))
    return resolved


def bone_names(unity_mesh: UnityMesh, candidate_paths: Iterable) -> list:
    """The name of each bone, the last element of its resolved path, refusing a bone no candidate resolves."""
    resolved = resolve(unity_mesh, candidate_paths)
    missing = [index for index, path in enumerate(resolved) if path is None]
    if missing:
        raise AssetFormatError(f"Unity mesh '{unity_mesh.name}': no candidate path hashes to {len(missing)} of {len(resolved)} bones, the first being bone {missing[0]}.")
    return [path.rsplit(PATH_SEPARATOR, 1)[-1] for path in resolved]
