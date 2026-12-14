"""Structural and budget validation for the exported stage GLB.

This intentionally parses the glTF container rather than trusting a renderer
log. It checks self-containment, required anchors, mesh attributes, textures,
materials, Draco usage, and the project budgets.
"""

from __future__ import annotations

import argparse
import json
import math
import struct
from pathlib import Path


def read_glb(path: Path) -> tuple[dict, bytes]:
    data = path.read_bytes()
    magic, version, total = struct.unpack_from("<III", data, 0)
    if magic != 0x46546C67 or version != 2 or total != len(data):
        raise SystemExit("not a valid glTF 2.0 binary")
    offset = 12
    document = None
    binary = b""
    while offset < total:
        length, kind = struct.unpack_from("<II", data, offset)
        offset += 8
        chunk = data[offset:offset + length]
        offset += length
        if kind == 0x4E4F534A:
            document = json.loads(chunk.decode("utf-8"))
        elif kind == 0x004E4942:
            binary = chunk
    if document is None:
        raise SystemExit("GLB has no JSON chunk")
    return document, binary


def node_world_quaternion(nodes, index, parent=None):
    node = nodes[index]
    t = node.get("translation", [0, 0, 0])
    r = node.get("rotation", [0, 0, 0, 1])
    s = node.get("scale", [1, 1, 1])
    p = node.get("matrix")
    return t, r, s, p


def quat_rotate(q, v):
    x, y, z, w = q
    vx, vy, vz = v
    tx = 2 * (y * vz - z * vy)
    ty = 2 * (z * vx - x * vz)
    tz = 2 * (x * vy - y * vx)
    return (
        vx + w * tx + y * tz - z * ty,
        vy + w * ty + z * tx - x * tz,
        vz + w * tz + x * ty - y * tx,
    )


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("glb")
    parser.add_argument("--report", default=None)
    args = parser.parse_args()
    path = Path(args.glb).resolve()
    document, binary = read_glb(path)
    nodes = document.get("nodes", [])
    meshes = document.get("meshes", [])
    accessors = document.get("accessors", [])
    views = document.get("bufferViews", [])
    materials = document.get("materials", [])
    images = document.get("images", [])
    textures = document.get("textures", [])
    node_names = {node.get("name") for node in nodes}
    required = {
        "_SURVIVOR_1", "_SURVIVOR_2", "_SURVIVOR_3", "_SURVIVOR_4",
        "_HUNTER", "_CAMERA_INITIAL", "_CAMERA_TARGET",
    }
    missing = sorted(required - node_names)
    triangles = 0
    vertices = 0
    primitives = 0
    draco_primitives = 0
    missing_attrs = []
    texture_coords = set()
    for mesh in meshes:
        for primitive in mesh.get("primitives", []):
            primitives += 1
            attrs = primitive.get("attributes", {})
            if "POSITION" not in attrs or "NORMAL" not in attrs:
                missing_attrs.append((mesh.get("name"), sorted(attrs)))
            texture_coords.update(key for key in attrs if key.startswith("TEXCOORD_"))
            if "indices" in primitive:
                count = accessors[primitive["indices"]].get("count", 0)
            else:
                count = accessors[attrs["POSITION"]].get("count", 0)
            triangles += count // 3
            vertices += accessors[attrs["POSITION"]].get("count", 0)
            if "KHR_draco_mesh_compression" in primitive.get("extensions", {}):
                draco_primitives += 1
    external_buffers = [buffer for buffer in document.get("buffers", []) if "uri" in buffer]
    external_images = [image for image in images if "uri" in image]
    # All images should be embedded via buffer views.
    embedded_images = [image for image in images if "bufferView" in image]
    image_bytes = sum(views[image["bufferView"]]["byteLength"] for image in embedded_images)
    ao_tex_coords = []
    for material in materials:
        occlusion = material.get("occlusionTexture")
        if occlusion:
            ao_tex_coords.append(occlusion.get("texCoord", 0))
    color0 = []
    for mesh in meshes:
        for primitive in mesh.get("primitives", []):
            if "COLOR_0" in primitive.get("attributes", {}):
                color0.append(mesh.get("name"))
    for node in nodes:
        if node.get("name") in required:
            node["_validation"] = {
                "translation": node.get("translation"),
                "rotation": node.get("rotation"),
            }
    camera_node = next(node for node in nodes if node.get("name") == "_CAMERA_INITIAL")
    target_node = next(node for node in nodes if node.get("name") == "_CAMERA_TARGET")
    camera_pos = camera_node.get("translation", [0, 0, 0])
    target_pos = target_node.get("translation", [0, 0, 0])
    quat = camera_node.get("rotation", [0, 0, 0, 1])
    forward = quat_rotate(quat, (0, 0, -1))
    expected = (
        target_pos[0] - camera_pos[0],
        target_pos[1] - camera_pos[1],
        target_pos[2] - camera_pos[2],
    )
    expected_len = math.sqrt(sum(value * value for value in expected)) or 1.0
    expected = tuple(value / expected_len for value in expected)
    alignment = sum(a * b for a, b in zip(forward, expected))
    bounds = None
    # POSITION accessor min/max are in glTF coordinates.
    for mesh in meshes:
        for primitive in mesh.get("primitives", []):
            accessor = accessors[primitive["attributes"]["POSITION"]]
            if "min" in accessor and "max" in accessor:
                if bounds is None:
                    bounds = [list(accessor["min"]), list(accessor["max"])]
                else:
                    for axis in range(3):
                        bounds[0][axis] = min(bounds[0][axis], accessor["min"][axis])
                        bounds[1][axis] = max(bounds[1][axis], accessor["max"][axis])
    report = {
        "file": str(path),
        "bytes": path.stat().st_size,
        "mib": round(path.stat().st_size / (1024 * 1024), 3),
        "binaryChunkBytes": len(binary),
        "nodes": len(nodes),
        "meshes": len(meshes),
        "primitives": primitives,
        "materials": len(materials),
        "textures": len(textures),
        "images": len(images),
        "embeddedImageBytes": image_bytes,
        "vertices": vertices,
        "triangles": triangles,
        "dracoPrimitives": draco_primitives,
        "requiredAnchorsMissing": missing,
        "externalBuffers": len(external_buffers),
        "externalImages": len(external_images),
        "missingPositionOrNormal": missing_attrs,
        "textureCoordinates": sorted(texture_coords),
        "occlusionTexCoords": sorted(set(ao_tex_coords)),
        "vertexColorMeshes": len(color0),
        "extensionsUsed": document.get("extensionsUsed", []),
        "cameraToTargetAlignment": round(alignment, 6),
        "cameraForward": [round(value, 6) for value in forward],
        "cameraTargetDirection": [round(value, 6) for value in expected],
        "bounds": bounds,
        "size": [
            round(bounds[1][i] - bounds[0][i], 3) if bounds else None
            for i in range(3)
        ] if bounds else None,
    }
    budget_errors = []
    if missing:
        budget_errors.append("missing anchors")
    if external_buffers or external_images:
        budget_errors.append("not self-contained")
    if not (5.0 <= report["mib"] <= 10.0):
        budget_errors.append("GLB size outside 5-10 MiB")
    if not (30000 <= triangles <= 80000):
        budget_errors.append("triangle count outside 30000-80000")
    if len(materials) >= 20:
        budget_errors.append("material count is not below 20")
    if alignment < 0.999:
        budget_errors.append("camera marker orientation is wrong")
    if missing_attrs:
        budget_errors.append("mesh missing POSITION or NORMAL")
    if not ao_tex_coords:
        budget_errors.append("no baked occlusion textures")
    report["budgetErrors"] = budget_errors
    report["pass"] = not budget_errors
    print(json.dumps(report, indent=2))
    if args.report:
        Path(args.report).write_text(json.dumps(report, indent=2), encoding="utf-8")
    if budget_errors:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
