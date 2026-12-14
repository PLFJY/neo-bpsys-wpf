"""Build the original neo-bpsys default gothic stage in Blender.

The scene is generated entirely from code so the delivered .blend remains
reviewable and reproducable. Run with Blender 4.5 LTS:

    blender -b --factory-startup --python build_stage.py -- \
        --textures artifacts/3d-stage/textures \
        --out artifacts/3d-stage/output \
        --preview artifacts/3d-stage/previews \
        --render quick

All geometry, materials, texture authoring, bake data, markers and preview
lighting in this repository are original work created for this project.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import random
import sys
from pathlib import Path

import bpy
import bmesh
from mathutils import Matrix, Quaternion, Vector
from mathutils.geometry import tessellate_polygon


STAGE_TOP = 0.505
STAGE_FRONT = 3.95
STAGE_BACK = -3.95
STAGE_HALF_W = 8.2
GROUND_Z = 0.0
CAMERA_POS = Vector((0.95, 13.30, 6.20))
CAMERA_TARGET = Vector((0.95, 0.10, 2.75))
SURVIVOR_XS = (-3.45, -1.15, 1.15, 3.45)
SURVIVOR_Y = 0.55
HUNTER_X = 6.12
HUNTER_Y = -0.22
HUNTER_TOP = 1.06

EXPORT_OBJECTS: list[bpy.types.Object] = []
MARKERS: list[bpy.types.Object] = []
BUILDERS: dict[str, "Builder"] = {}
TEXTURE_DIR: Path
OUT_DIR: Path
PREVIEW_DIR: Path
AO_IMAGE: bpy.types.Image | None = None
CANDLE_POSITIONS: list[tuple[Vector, float, float]] = []
STAGE_COLLECTION: bpy.types.Collection | None = None
ANCHOR_COLLECTION: bpy.types.Collection | None = None
PREVIEW_COLLECTION: bpy.types.Collection | None = None


def srgb(hex_value: str, alpha: float = 1.0) -> tuple[float, float, float, float]:
    value = hex_value.lstrip("#")
    return (
        int(value[0:2], 16) / 255.0,
        int(value[2:4], 16) / 255.0,
        int(value[4:6], 16) / 255.0,
        alpha,
    )


def ensure_dir(path: Path) -> None:
    path.mkdir(parents=True, exist_ok=True)


def deselect_all() -> None:
    for obj in bpy.context.view_layer.objects:
        obj.select_set(False)


def load_image(name: str, color_space: str, path: Path | None = None) -> bpy.types.Image:
    image = bpy.data.images.load(str(path or (TEXTURE_DIR / name)), check_existing=True)
    image.colorspace_settings.name = color_space
    image.use_fake_user = True
    return image


def gltf_output_group() -> bpy.types.NodeTree:
    group = bpy.data.node_groups.get("glTF Material Output")
    if group:
        return group
    group = bpy.data.node_groups.new("glTF Material Output", "ShaderNodeTree")
    group.interface.new_socket("Occlusion", in_out="INPUT", socket_type="NodeSocketFloat")
    group.interface.new_socket("Thickness", in_out="INPUT", socket_type="NodeSocketFloat")
    group.nodes.new("NodeGroupInput")
    group.nodes.new("NodeGroupOutput")
    return group


def make_ao_image() -> bpy.types.Image:
    image = bpy.data.images.new("BakedAO", 2048, 2048, alpha=False, float_buffer=False)
    image.colorspace_settings.name = "Non-Color"
    image.generated_color = (0.72, 0.72, 0.72, 1.0)
    image.use_fake_user = True
    return image


def make_material(
    name: str,
    base_image: bpy.types.Image | None,
    normal_image: bpy.types.Image | None,
    roughness: float,
    metallic: float = 0.0,
    base_color: tuple[float, float, float, float] | None = None,
    emission_image: bpy.types.Image | None = None,
    emission_color: tuple[float, float, float, float] | None = None,
    emission_strength: float = 0.0,
    double_sided: bool = False,
) -> bpy.types.Material:
    material = bpy.data.materials.new(name)
    material.use_nodes = True
    material.use_backface_culling = not double_sided
    nodes = material.node_tree.nodes
    links = material.node_tree.links
    nodes.clear()

    output = nodes.new("ShaderNodeOutputMaterial")
    output.location = (760, 20)
    principled = nodes.new("ShaderNodeBsdfPrincipled")
    principled.location = (440, 20)
    principled.inputs["Roughness"].default_value = roughness
    principled.inputs["Metallic"].default_value = metallic
    links.new(principled.outputs["BSDF"], output.inputs["Surface"])

    if base_image:
        tex = nodes.new("ShaderNodeTexImage")
        tex.name = "BaseColor"
        tex.label = name + " Base Color"
        tex.image = base_image
        tex.location = (30, 280)
        links.new(tex.outputs["Color"], principled.inputs["Base Color"])
    elif base_color:
        principled.inputs["Base Color"].default_value = base_color

    if normal_image:
        tex = nodes.new("ShaderNodeTexImage")
        tex.name = "Normal"
        tex.image = normal_image
        tex.location = (30, -40)
        normal = nodes.new("ShaderNodeNormalMap")
        normal.location = (250, -40)
        normal.inputs["Strength"].default_value = 0.85
        links.new(tex.outputs["Color"], normal.inputs["Color"])
        links.new(normal.outputs["Normal"], principled.inputs["Normal"])

    if emission_image:
        tex = nodes.new("ShaderNodeTexImage")
        tex.name = "Emission"
        tex.image = emission_image
        tex.location = (30, -340)
        links.new(tex.outputs["Color"], principled.inputs["Emission Color"])
        principled.inputs["Emission Strength"].default_value = emission_strength
    elif emission_color:
        principled.inputs["Emission Color"].default_value = emission_color
        principled.inputs["Emission Strength"].default_value = emission_strength

    # glTF occlusion is read from the special output node group. Each material
    # points at the shared baked atlas and its second UV set.
    if AO_IMAGE is not None:
        uv = nodes.new("ShaderNodeUVMap")
        uv.name = "UVMapAO"
        uv.uv_map = "UVMapAO"
        uv.location = (30, -680)
        ao_tex = nodes.new("ShaderNodeTexImage")
        ao_tex.name = "AO_BAKE"
        ao_tex.label = "Baked ambient occlusion"
        ao_tex.image = AO_IMAGE
        ao_tex.location = (250, -680)
        ao_tex.extension = "EXTEND"
        links.new(uv.outputs["UV"], ao_tex.inputs["Vector"])
        group = nodes.new("ShaderNodeGroup")
        group.node_tree = gltf_output_group()
        group.location = (500, -680)
        group.inputs["Occlusion"].default_value = 1.0
        links.new(ao_tex.outputs["Color"], group.inputs["Occlusion"])

    material.diffuse_color = base_color or (0.5, 0.5, 0.5, 1.0)
    return material


class Builder:
    """Accumulates one logical, material-batched scene object."""

    def __init__(
        self,
        name: str,
        materials: list[bpy.types.Material],
        bevel: float = 0.0,
        uv_scales: list[float] | None = None,
        recalc_normals: bool = True,
        tint: float = 0.94,
        tint_cool: float = 0.0,
        tint_warm: float = 0.0,
    ):
        self.name = name
        self.materials = materials
        self.bevel = bevel
        self.uv_scales = uv_scales or [1.0] * len(materials)
        self.recalc_normals = recalc_normals
        self.tint = tint
        self.tint_cool = tint_cool
        self.tint_warm = tint_warm
        self.verts: list[tuple[float, float, float]] = []
        self.faces: list[tuple[int, ...]] = []
        self.face_mats: list[int] = []
        self.face_smooth: list[bool] = []
        self.face_uvs: list[list[tuple[float, float]] | None] = []

    def _append_mesh(
        self,
        verts,
        faces,
        mat: int = 0,
        smooth: bool = False,
        uvs: list[list[tuple[float, float]]] | None = None,
    ) -> None:
        offset = len(self.verts)
        self.verts.extend(tuple(float(v) for v in vertex) for vertex in verts)
        for index, face in enumerate(faces):
            if len(face) < 3:
                continue
            self.faces.append(tuple(offset + int(i) for i in face))
            self.face_mats.append(mat)
            self.face_smooth.append(smooth)
            self.face_uvs.append(uvs[index] if uvs and index < len(uvs) else None)

    def add_box(
        self,
        center,
        size,
        mat: int = 0,
        smooth: bool = False,
        rot_z: float = 0.0,
    ) -> None:
        center = Vector(center)
        sx, sy, sz = (float(v) * 0.5 for v in size)
        vertices = [
            Vector((-sx, -sy, -sz)), Vector((sx, -sy, -sz)), Vector((sx, sy, -sz)), Vector((-sx, sy, -sz)),
            Vector((-sx, -sy, sz)), Vector((sx, -sy, sz)), Vector((sx, sy, sz)), Vector((-sx, sy, sz)),
        ]
        if rot_z:
            rotation = Matrix.Rotation(rot_z, 3, "Z")
            vertices = [rotation @ vertex for vertex in vertices]
        vertices = [center + vertex for vertex in vertices]
        faces = [
            (0, 3, 2, 1), (4, 5, 6, 7), (0, 1, 5, 4),
            (1, 2, 6, 5), (2, 3, 7, 6), (3, 0, 4, 7),
        ]
        self._append_mesh(vertices, faces, mat, smooth)

    def add_cylinder(
        self,
        p0,
        p1,
        radius0: float,
        radius1: float | None = None,
        segments: int = 12,
        mat: int = 0,
        caps: bool = True,
        smooth: bool = True,
    ) -> None:
        p0 = Vector(p0)
        p1 = Vector(p1)
        radius1 = radius0 if radius1 is None else radius1
        axis = (p1 - p0)
        if axis.length < 1e-8:
            return
        axis.normalize()
        reference = Vector((0, 0, 1)) if abs(axis.z) < 0.92 else Vector((0, 1, 0))
        side = axis.cross(reference).normalized()
        other = axis.cross(side).normalized()
        verts = []
        for index in range(segments):
            angle = 2 * math.pi * index / segments
            radial = side * math.cos(angle) + other * math.sin(angle)
            verts.append(p0 + radial * radius0)
            verts.append(p1 + radial * radius1)
        faces = []
        for index in range(segments):
            nxt = (index + 1) % segments
            faces.append((index * 2, nxt * 2, nxt * 2 + 1, index * 2 + 1))
        if caps:
            faces.append(tuple(range(0, segments * 2, 2))[::-1])
            faces.append(tuple(range(1, segments * 2, 2)))
        self._append_mesh(verts, faces, mat, smooth)

    def add_cone(
        self,
        base,
        tip,
        radius: float,
        segments: int = 10,
        mat: int = 0,
        smooth: bool = True,
    ) -> None:
        self.add_cylinder(base, tip, radius, 0.0007, segments, mat, caps=True, smooth=smooth)

    def add_torus(
        self,
        center,
        axis,
        major_radius: float,
        minor_radius: float,
        major_segments: int = 24,
        minor_segments: int = 8,
        mat: int = 0,
    ) -> None:
        center = Vector(center)
        axis = Vector(axis).normalized()
        reference = Vector((0, 0, 1)) if abs(axis.z) < 0.9 else Vector((1, 0, 0))
        u = axis.cross(reference).normalized()
        v = axis.cross(u).normalized()
        verts = []
        for i in range(major_segments):
            a = 2 * math.pi * i / major_segments
            radial = u * math.cos(a) + v * math.sin(a)
            center_ring = center + radial * major_radius
            for j in range(minor_segments):
                b = 2 * math.pi * j / minor_segments
                verts.append(center_ring + radial * (math.cos(b) * minor_radius) + axis * (math.sin(b) * minor_radius))
        faces = []
        for i in range(major_segments):
            ni = (i + 1) % major_segments
            for j in range(minor_segments):
                nj = (j + 1) % minor_segments
                faces.append((i * minor_segments + j, ni * minor_segments + j,
                              ni * minor_segments + nj, i * minor_segments + nj))
        self._append_mesh(verts, faces, mat, True)

    def add_tube(
        self,
        points,
        radii,
        segments: int = 8,
        mat: int = 0,
        smooth: bool = True,
        caps: bool = True,
    ) -> None:
        points = [Vector(p) for p in points]
        if len(points) < 2:
            return
        if isinstance(radii, (float, int)):
            radii = [float(radii)] * len(points)
        if len(radii) == 1:
            radii = radii * len(points)
        verts = []
        previous_side = None
        for index, point in enumerate(points):
            if index == 0:
                tangent = (points[1] - points[0]).normalized()
            elif index == len(points) - 1:
                tangent = (points[-1] - points[-2]).normalized()
            else:
                tangent = (points[index + 1] - points[index - 1]).normalized()
            if previous_side is None:
                reference = Vector((0, 0, 1)) if abs(tangent.z) < 0.9 else Vector((0, 1, 0))
                side = tangent.cross(reference).normalized()
            else:
                side = previous_side - tangent * previous_side.dot(tangent)
                if side.length < 1e-7:
                    reference = Vector((0, 0, 1)) if abs(tangent.z) < 0.9 else Vector((0, 1, 0))
                    side = tangent.cross(reference)
                side.normalize()
            previous_side = side
            other = tangent.cross(side).normalized()
            for j in range(segments):
                angle = 2 * math.pi * j / segments
                verts.append(point + (side * math.cos(angle) + other * math.sin(angle)) * radii[index])
        faces = []
        for i in range(len(points) - 1):
            for j in range(segments):
                nj = (j + 1) % segments
                a = i * segments + j
                b = i * segments + nj
                c = (i + 1) * segments + nj
                d = (i + 1) * segments + j
                faces.append((a, b, c, d))
        if caps:
            faces.append(tuple(range(segments))[::-1])
            faces.append(tuple((len(points) - 1) * segments + j for j in range(segments)))
        self._append_mesh(verts, faces, mat, smooth)

    def add_prism(self, outline_xy, z0: float, z1: float, mat: int = 0, smooth: bool = False) -> None:
        outline_xy = [Vector((float(x), float(y))) for x, y in outline_xy]
        n = len(outline_xy)
        if n < 3:
            return
        verts = [(p.x, p.y, z0) for p in outline_xy] + [(p.x, p.y, z1) for p in outline_xy]
        # Triangulate caps to support slightly concave outlines.
        poly3d = [Vector((p.x, p.y, 0)) for p in outline_xy]
        triangles = tessellate_polygon([poly3d])
        faces = []
        for tri in triangles:
            faces.append((tri[2], tri[1], tri[0]))
        for tri in triangles:
            faces.append((tri[0] + n, tri[1] + n, tri[2] + n))
        for i in range(n):
            ni = (i + 1) % n
            faces.append((i, ni, ni + n, i + n))
        self._append_mesh(verts, faces, mat, smooth)

    def add_flat_ring(
        self,
        center,
        inner_radius: float,
        outer_radius: float,
        z: float,
        segments: int = 64,
        mat: int = 0,
    ) -> None:
        cx, cy = center
        verts = []
        for i in range(segments):
            a = 2 * math.pi * i / segments
            verts.append((cx + math.cos(a) * inner_radius, cy + math.sin(a) * inner_radius, z))
            verts.append((cx + math.cos(a) * outer_radius, cy + math.sin(a) * outer_radius, z))
        faces = []
        for i in range(segments):
            ni = (i + 1) % segments
            faces.append((i * 2, i * 2 + 1, ni * 2 + 1, ni * 2))
        self._append_mesh(verts, faces, mat, False)

    def add_disc(
        self,
        center,
        normal,
        radius: float,
        segments: int = 64,
        mat: int = 0,
        uvs: list[list[tuple[float, float]]] | None = None,
    ) -> None:
        center = Vector(center)
        normal = Vector(normal).normalized()
        reference = Vector((0, 0, 1)) if abs(normal.z) < 0.9 else Vector((1, 0, 0))
        u = normal.cross(reference).normalized()
        v = normal.cross(u).normalized()
        verts = [center + u * radius * math.cos(2 * math.pi * i / segments) + v * radius * math.sin(2 * math.pi * i / segments)
                 for i in range(segments)]
        faces = []
        for i in range(segments):
            faces.append((i, (i + 1) % segments, segments))
        verts.append(center)
        self._append_mesh(verts, faces, mat, False, uvs)

    def add_ellipsoid(
        self,
        center,
        radii,
        segments: int = 16,
        rings: int = 8,
        mat: int = 0,
        rot_z: float = 0.0,
    ) -> None:
        center = Vector(center)
        rx, ry, rz = radii
        rotation = Matrix.Rotation(rot_z, 3, "Z")
        verts = []
        for ring in range(rings + 1):
            phi = math.pi * ring / rings
            z = math.cos(phi)
            s = math.sin(phi)
            for seg in range(segments):
                theta = 2 * math.pi * seg / segments
                point = Vector((rx * s * math.cos(theta), ry * s * math.sin(theta), rz * z))
                verts.append(center + rotation @ point)
        faces = []
        for ring in range(rings):
            for seg in range(segments):
                ns = (seg + 1) % segments
                a = ring * segments + seg
                b = ring * segments + ns
                c = (ring + 1) * segments + ns
                d = (ring + 1) * segments + seg
                if ring == 0:
                    faces.append((a, c, d))
                elif ring == rings - 1:
                    faces.append((a, b, c))
                else:
                    faces.append((a, b, c, d))
        self._append_mesh(verts, faces, mat, True)

    def add_lathe(
        self,
        center,
        profile,
        segments: int = 20,
        mat: int = 0,
        smooth: bool = True,
        cap_bottom: bool = True,
        cap_top: bool = True,
    ) -> None:
        """Revolve a list of (radius, z-offset) profile points around Z."""
        center = Vector(center)
        verts = []
        for radius, z in profile:
            for segment in range(segments):
                angle = 2 * math.pi * segment / segments
                verts.append(center + Vector((radius * math.cos(angle), radius * math.sin(angle), z)))
        faces = []
        for ring in range(len(profile) - 1):
            for segment in range(segments):
                nxt = (segment + 1) % segments
                a = ring * segments + segment
                b = ring * segments + nxt
                c = (ring + 1) * segments + nxt
                d = (ring + 1) * segments + segment
                faces.append((a, b, c, d))
        if cap_bottom and profile[0][0] > 1e-5:
            faces.append(tuple(range(segments))[::-1])
        if cap_top and profile[-1][0] > 1e-5:
            faces.append(tuple((len(profile) - 1) * segments + i for i in range(segments)))
        self._append_mesh(verts, faces, mat, smooth)

    def add_leaf(self, center, direction, normal, length: float, width: float, mat: int = 0) -> None:
        center = Vector(center)
        direction = Vector(direction).normalized()
        normal = Vector(normal)
        normal = (normal - direction * normal.dot(direction)).normalized()
        side = direction.cross(normal).normalized()
        points = [
            center,
            center + direction * length * 0.35 + side * width * 0.5,
            center + direction * length,
            center + direction * length * 0.35 - side * width * 0.5,
        ]
        verts = [p + normal * (length * 0.035 * math.sin(math.pi * i / 3)) for i, p in enumerate(points)]
        self._append_mesh(verts, [(0, 1, 2), (0, 2, 3)], mat, False)

    def add_petal(self, center, direction, up, length: float, width: float, mat: int = 0) -> None:
        center = Vector(center)
        direction = Vector(direction).normalized()
        up = Vector(up).normalized()
        side = direction.cross(up).normalized()
        p0 = center - direction * length * 0.5
        p1 = center + side * width
        p2 = center + direction * length * 0.5
        p3 = center - side * width
        mid = center + up * length * 0.15
        verts = [p0, p1, mid, p2, p3]
        self._append_mesh(verts, [(0, 1, 2), (2, 3, 4), (0, 2, 4)], mat, True)

    def add_arch_band(
        self,
        center_x: float,
        y_front: float,
        y_back: float,
        half_width: float,
        base_z: float,
        spring_z: float,
        rise: float,
        thickness: float,
        mat: int = 0,
        segments: int = 18,
    ) -> None:
        outer = arch_outline(center_x, half_width, base_z, spring_z, rise, segments)
        inner = arch_outline(center_x, max(0.12, half_width - thickness), base_z,
                             spring_z + thickness * 0.02, max(0.2, rise - thickness * 1.08), segments)
        count = min(len(outer), len(inner))
        outer = outer[:count]
        inner = inner[:count]
        n = count
        verts = []
        for y in (y_back, y_front):
            verts.extend((p[0], y, p[1]) for p in outer)
            verts.extend((p[0], y, p[1]) for p in inner)
        faces = []
        # front and back bands
        for i in range(n - 1):
            faces.append((i, i + 1, n + i + 1, n + i))
            faces.append((2 * n + i, 2 * n + i + 1, 3 * n + i + 1, 3 * n + i))
        # outer and inner cheeks
        for i in range(n - 1):
            faces.append((i, 2 * n + i, 2 * n + i + 1, i + 1))
            faces.append((n + i, n + i + 1, 3 * n + i + 1, 3 * n + i))
        # bottom caps
        faces.append((0, n, 3 * n, 2 * n))
        faces.append((n - 1, 2 * n - 1, 3 * n - 1, 4 * n - 1))
        self._append_mesh(verts, faces, mat, False)

    def add_arch_plane(
        self,
        center_x: float,
        y: float,
        half_width: float,
        base_z: float,
        spring_z: float,
        rise: float,
        mat: int,
        segments: int = 18,
        uv_cell: tuple[float, float, float, float] = (0.0, 0.0, 1.0, 1.0),
        u_axis=(1.0, 0.0, 0.0),
        origin=None,
    ) -> None:
        outline = arch_outline(center_x, half_width, base_z, spring_z, rise, segments)
        u_axis = Vector(u_axis)
        origin = Vector(origin if origin is not None else (0, y, 0))
        if abs(u_axis.x) > 0.5:
            # arch_outline already includes center_x; do not offset it twice.
            verts = [Vector((p[0], y, p[1])) for p in outline]
        else:
            verts = [Vector((origin.x, origin.y + p[0], p[1])) for p in outline]
        poly = [Vector((v.x, v.y, v.z)) for v in verts]
        triangles = tessellate_polygon([poly])
        min_x = min(p[0] for p in outline)
        max_x = max(p[0] for p in outline)
        min_z = min(p[1] for p in outline)
        max_z = max(p[1] for p in outline)
        u0, v0, u1, v1 = uv_cell
        faces = []
        uvs = []
        for tri in triangles:
            faces.append(tuple(tri))
            face_uv = []
            for index in tri:
                p = outline[index]
                u = u0 + (u1 - u0) * ((p[0] - min_x) / max(max_x - min_x, 1e-6))
                v = v0 + (v1 - v0) * ((p[1] - min_z) / max(max_z - min_z, 1e-6))
                face_uv.append((u, v))
            uvs.append(face_uv)
        self._append_mesh(verts, faces, mat, False, uvs)

    def add_quad(
        self,
        p0,
        p1,
        p2,
        p3,
        mat: int = 0,
        uvs: list[tuple[float, float]] | None = None,
        smooth: bool = False,
    ) -> None:
        self._append_mesh([p0, p1, p2, p3], [(0, 1, 2, 3)], mat, smooth,
                          [uvs] if uvs else None)

    def add_raw(self, verts, faces, mat: int = 0, smooth: bool = False,
                uvs: list[list[tuple[float, float]]] | None = None) -> None:
        self._append_mesh(verts, faces, mat, smooth, uvs)

    def finalize(self) -> bpy.types.Object | None:
        if not self.faces:
            return None
        print(f"finalize start {self.name}: {len(self.verts)} verts / {len(self.faces)} faces", flush=True)
        mesh = bpy.data.meshes.new(self.name + "_Mesh")
        mesh.from_pydata(self.verts, [], self.faces)
        mesh.validate(verbose=False)
        mesh.update(calc_edges=True)
        if len(mesh.polygons) != len(self.faces):
            print(f"WARNING: {self.name} has invalid faces; expected {len(self.faces)}, got {len(mesh.polygons)}")
        for material in self.materials:
            mesh.materials.append(material)
        for index, polygon in enumerate(mesh.polygons):
            if index < len(self.face_mats):
                polygon.material_index = min(self.face_mats[index], len(self.materials) - 1)
                polygon.use_smooth = self.face_smooth[index]

        obj = bpy.data.objects.new(self.name, mesh)
        (STAGE_COLLECTION or bpy.context.scene.collection).objects.link(obj)
        EXPORT_OBJECTS.append(obj)

        if self.recalc_normals:
            bm = bmesh.new()
            bm.from_mesh(mesh)
            bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
            bm.to_mesh(mesh)
            bm.free()
            mesh.update()

        if self.bevel > 0:
            print(f"finalize bevel {self.name}", flush=True)
            deselect_all()
            bpy.context.view_layer.objects.active = obj
            obj.select_set(True)
            modifier = obj.modifiers.new("EdgeSoftening", "BEVEL")
            modifier.width = self.bevel
            modifier.segments = 1
            modifier.limit_method = "ANGLE"
            modifier.angle_limit = math.radians(34)
            modifier.use_clamp_overlap = True
            modifier.harden_normals = True
            try:
                bpy.ops.object.modifier_apply(modifier=modifier.name)
            except RuntimeError as exc:
                print(f"WARNING: bevel failed on {self.name}: {exc}")
            obj.select_set(False)

        mesh = obj.data
        make_base_uvs(obj, self.uv_scales)
        print(f"finalize base uv {self.name}", flush=True)
        if any(uvs is not None for uvs in self.face_uvs):
            uv_layer = mesh.uv_layers.get("UVMap")
            for polygon_index, polygon in enumerate(mesh.polygons):
                if polygon_index >= len(self.face_uvs) or self.face_uvs[polygon_index] is None:
                    continue
                face_uv = self.face_uvs[polygon_index]
                if len(face_uv) != len(polygon.loop_indices):
                    continue
                for loop_index, uv in zip(polygon.loop_indices, face_uv):
                    uv_layer.data[loop_index].uv = uv
        apply_vertex_tint(obj, self.tint, self.tint_cool, self.tint_warm)
        # glTF tangent generation only accepts triangles/quads. Triangulating
        # here also gives the runtime a predictable, stable index buffer.
        deselect_all()
        bpy.context.view_layer.objects.active = obj
        obj.select_set(True)
        triangulate = obj.modifiers.new("ExportTriangulation", "TRIANGULATE")
        triangulate.quad_method = "BEAUTY"
        triangulate.ngon_method = "BEAUTY"
        try:
            bpy.ops.object.modifier_apply(modifier=triangulate.name)
        except RuntimeError as exc:
            print(f"WARNING: triangulation failed on {self.name}: {exc}")
        obj.select_set(False)
        print(f"finalize done {self.name}", flush=True)
        return obj


def arch_outline(center_x: float, half_width: float, base_z: float, spring_z: float, rise: float,
                 segments: int = 18) -> list[tuple[float, float]]:
    """Return a two-centred pointed arch outline from lower left to lower right."""
    half_width = max(half_width, 0.05)
    rise = max(rise, half_width * 0.3)
    c = (rise * rise - half_width * half_width) / (2 * half_width)
    radius = half_width + c
    angle_end = math.atan2(rise, -c)
    points: list[tuple[float, float]] = [(center_x - half_width, base_z), (center_x - half_width, spring_z)]
    for i in range(1, segments + 1):
        t = i / segments
        angle = math.pi + (angle_end - math.pi) * t
        x = c + radius * math.cos(angle)
        z = spring_z + radius * math.sin(angle)
        points.append((center_x + x, z))
    for i in range(segments - 1, -1, -1):
        t = i / segments
        angle = math.pi + (angle_end - math.pi) * t
        x = c + radius * math.cos(angle)
        z = spring_z + radius * math.sin(angle)
        points.append((center_x - x, z))
    points.extend([(center_x + half_width, spring_z), (center_x + half_width, base_z)])
    # Remove adjacent duplicates to keep face indices stable.
    cleaned = []
    for point in points:
        if not cleaned or (Vector(point) - Vector(cleaned[-1])).length > 1e-6:
            cleaned.append(point)
    return cleaned


def rounded_rect(cx: float, cy: float, half_w: float, half_d: float, radius: float,
                 segments: int = 7) -> list[tuple[float, float]]:
    radius = min(radius, half_w * 0.9, half_d * 0.9)
    x0, x1 = cx - half_w, cx + half_w
    y0, y1 = cy - half_d, cy + half_d
    points = []
    corners = [
        (x1 - radius, y0 + radius, -90),
        (x1 - radius, y1 - radius, 0),
        (x0 + radius, y1 - radius, 90),
        (x0 + radius, y0 + radius, 180),
    ]
    for ccx, ccy, start in corners:
        for i in range(segments + 1):
            angle = math.radians(start + 90 * i / segments)
            points.append((ccx + radius * math.cos(angle), ccy + radius * math.sin(angle)))
    cleaned = []
    for point in points:
        if not cleaned or (Vector(point) - Vector(cleaned[-1])).length > 1e-6:
            cleaned.append(point)
    return cleaned


def make_base_uvs(obj: bpy.types.Object, uv_scales: list[float]) -> None:
    mesh = obj.data
    uv_layer = mesh.uv_layers.get("UVMap") or mesh.uv_layers.new(name="UVMap")
    mesh.uv_layers.active = uv_layer
    uv_layer.active_render = False
    material_names = [material.name if material else "" for material in mesh.materials]
    for polygon in mesh.polygons:
        normal = polygon.normal
        material_index = min(polygon.material_index, len(uv_scales) - 1)
        scale = uv_scales[material_index]
        axis = max(range(3), key=lambda idx: abs(normal[idx]))
        for loop_index in polygon.loop_indices:
            vertex = mesh.vertices[mesh.loops[loop_index].vertex_index].co
            if axis == 0:
                u, v = vertex.y, vertex.z
            elif axis == 1:
                u, v = vertex.x, vertex.z
            else:
                u, v = vertex.x, vertex.y
            uv_layer.data[loop_index].uv = (u * scale + 0.5, v * scale + 0.5)


def apply_vertex_tint(obj: bpy.types.Object, tint: float, cool: float, warm: float) -> None:
    mesh = obj.data
    color = mesh.color_attributes.get("Col")
    if color is None:
        color = mesh.color_attributes.new(name="Col", type="FLOAT_COLOR", domain="CORNER")
    mesh.color_attributes.active_color = color
    for polygon in mesh.polygons:
        for loop_index in polygon.loop_indices:
            vertex = mesh.vertices[mesh.loops[loop_index].vertex_index]
            z = vertex.co.z
            gradient_warm = max(0.0, 1.0 - z / 4.5) * warm
            gradient_cool = max(0.0, min(1.0, (z - 2.5) / 5.0)) * cool
            values = (
                min(1.0, tint + gradient_warm * 0.95 - gradient_cool * 0.10),
                min(1.0, tint + gradient_warm * 0.60 + gradient_cool * 0.04),
                min(1.0, tint + gradient_warm * 0.38 + gradient_cool * 0.12),
                1.0,
            )
            color.data[loop_index].color = values


def builder(
    name: str,
    material: bpy.types.Material,
    *,
    bevel: float = 0.0,
    uv_scale: float = 0.5,
    recalc_normals: bool = True,
    tint: float = 0.94,
    tint_cool: float = 0.0,
    tint_warm: float = 0.0,
) -> Builder:
    instance = Builder(name, [material], bevel=bevel, uv_scales=[uv_scale],
                       recalc_normals=recalc_normals, tint=tint, tint_cool=tint_cool, tint_warm=tint_warm)
    BUILDERS[name] = instance
    return instance


def add_marker(name: str, location, rotation_quaternion=None) -> bpy.types.Object:
    empty = bpy.data.objects.new(name, None)
    empty.empty_display_type = "PLAIN_AXES"
    empty.empty_display_size = 0.38
    empty.location = location
    if rotation_quaternion is not None:
        empty.rotation_mode = "QUATERNION"
        empty.rotation_quaternion = rotation_quaternion
    (ANCHOR_COLLECTION or bpy.context.scene.collection).objects.link(empty)
    MARKERS.append(empty)
    return empty


MAT: dict[str, bpy.types.Material] = {}


VIEWPORT_COLORS = {
    "MAT_Stone": (0.20, 0.22, 0.24, 1.0),
    "MAT_Wood": (0.24, 0.14, 0.08, 1.0),
    "MAT_MarbleFloor": (0.25, 0.25, 0.24, 1.0),
    "MAT_Parquet": (0.26, 0.16, 0.085, 1.0),
    "MAT_Damask": (0.075, 0.13, 0.10, 1.0),
    "MAT_Velvet": (0.24, 0.045, 0.06, 1.0),
    "MAT_Brass": (0.52, 0.38, 0.15, 1.0),
    "MAT_Iron": (0.05, 0.055, 0.065, 1.0),
    "MAT_GlassRose": (0.16, 0.28, 0.42, 1.0),
    "MAT_GlassLancet": (0.14, 0.25, 0.35, 1.0),
    "MAT_Candle": (0.62, 0.56, 0.40, 1.0),
    "MAT_Flame": (1.0, 0.32, 0.06, 1.0),
    "MAT_Portrait": (0.18, 0.15, 0.12, 1.0),
    "MAT_Clock": (0.55, 0.50, 0.40, 1.0),
    "MAT_Medallion": (0.16, 0.15, 0.13, 1.0),
    "MAT_Carpet": (0.20, 0.045, 0.055, 1.0),
    "MAT_RavenFeather": (0.01, 0.012, 0.016, 1.0),
    "MAT_ThornVine": (0.028, 0.045, 0.027, 1.0),
    "MAT_ContactShadow": (0.02, 0.015, 0.012, 1.0),
}


def apply_viewport_appearance() -> None:
    """Make Solid mode readable and open the Layout viewport in Material Preview.

    The materials are image-based, so Blender's default Solid shading shows
    only flat material viewport colors. Without this, a fresh open of the
    .blend looks like an uncolored white/grey blockout even though the glTF
    materials and textures are correct.
    """
    for name, color in VIEWPORT_COLORS.items():
        material = MAT.get(name) or bpy.data.materials.get(name)
        if material is not None:
            material.diffuse_color = color
    for screen in bpy.data.screens:
        for area in screen.areas:
            if area.type != "VIEW_3D":
                continue
            for space in area.spaces:
                if space.type != "VIEW_3D":
                    continue
                if screen.name in {"Layout", "Modeling", "Animation", "Shading"}:
                    space.shading.type = "MATERIAL"
                    space.shading.use_scene_lights = True
                    space.shading.use_scene_world = True
                    if screen.name == "Layout":
                        space.region_3d.view_perspective = "CAMERA"
                        space.overlay.show_extras = False
                elif screen.name == "Texture Paint":
                    space.shading.type = "SOLID"
                    space.shading.color_type = "TEXTURE"
                else:
                    space.shading.type = "SOLID"
                    space.shading.color_type = "MATERIAL"


def setup_scene() -> None:
    global AO_IMAGE, STAGE_COLLECTION, ANCHOR_COLLECTION, PREVIEW_COLLECTION
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.name = "Mourning_Theatre"
    scene.unit_settings.system = "METRIC"
    scene.unit_settings.scale_length = 1.0
    scene.unit_settings.length_unit = "METERS"
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 64
    scene.cycles.use_denoising = True
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.look = "AgX - Medium High Contrast"
    scene.view_settings.exposure = 0.62
    scene.render.film_transparent = False
    scene.render.fps = 24
    scene["asset_name"] = "The Mourning Theatre"
    scene["asset_purpose"] = "neo-bpsys-wpf default 3D stage"
    scene["asset_artist"] = "Original procedural work for neo-bpsys-wpf"
    scene["asset_license"] = "Repository project asset; no third-party art"
    scene["reference_height"] = 1.7
    scene["units"] = "meters"
    scene["triangle_budget"] = "30000-80000"

    world = bpy.data.worlds.new("MourningWorld")
    world.use_nodes = True
    world.node_tree.nodes.clear()
    output = world.node_tree.nodes.new("ShaderNodeOutputWorld")
    background = world.node_tree.nodes.new("ShaderNodeBackground")
    background.inputs["Color"].default_value = (0.006, 0.010, 0.016, 1.0)
    background.inputs["Strength"].default_value = 0.18
    world.node_tree.links.new(background.outputs["Background"], output.inputs["Surface"])
    scene.world = world

    STAGE_COLLECTION = bpy.data.collections.new("STAGE")
    ANCHOR_COLLECTION = bpy.data.collections.new("ANCHORS")
    PREVIEW_COLLECTION = bpy.data.collections.new("PREVIEW")
    scene.collection.children.link(STAGE_COLLECTION)
    scene.collection.children.link(ANCHOR_COLLECTION)
    scene.collection.children.link(PREVIEW_COLLECTION)

    AO_IMAGE = make_ao_image()


def setup_materials() -> None:
    stone = load_image("T_Stone_BaseColor.jpg", "sRGB")
    stone_n = load_image("T_Stone_Normal.png", "Non-Color")
    wood = load_image("T_Wood_BaseColor.jpg", "sRGB")
    wood_n = load_image("T_Wood_Normal.png", "Non-Color")
    marble = load_image("T_MarbleFloor_BaseColor.jpg", "sRGB")
    marble_n = load_image("T_MarbleFloor_Normal.png", "Non-Color")
    parquet = load_image("T_Parquet_BaseColor.jpg", "sRGB")
    parquet_n = load_image("T_Parquet_Normal.png", "Non-Color")
    damask = load_image("T_Damask_BaseColor.jpg", "sRGB")
    damask_n = load_image("T_Damask_Normal.png", "Non-Color")
    velvet = load_image("T_Velvet_BaseColor.jpg", "sRGB")
    velvet_n = load_image("T_Velvet_Normal.png", "Non-Color")
    brass = load_image("T_Brass_BaseColor.jpg", "sRGB")
    brass_n = load_image("T_Brass_Normal.png", "Non-Color")
    iron = load_image("T_Iron_BaseColor.jpg", "sRGB")
    iron_n = load_image("T_Iron_Normal.png", "Non-Color")
    glass_rose = load_image("T_Glass_Rose_BaseColor.jpg", "sRGB")
    glass_rose_emissive = load_image("T_Glass_Rose_Emissive.jpg", "sRGB")
    glass_lancet = load_image("T_Glass_Lancet_BaseColor.jpg", "sRGB")
    glass_lancet_emissive = load_image("T_Glass_Lancet_Emissive.jpg", "sRGB")
    candle = load_image("T_Candle_BaseColor.jpg", "sRGB")
    clock = load_image("T_ClockFace.jpg", "sRGB")
    medallion = load_image("T_Medallion.jpg", "sRGB")
    carpet = load_image("T_Carpet_BaseColor.jpg", "sRGB")
    portraits = load_image("T_Portrait_Atlas.jpg", "sRGB")
    contact_shadow = load_image("T_ContactShadow.png", "sRGB")

    MAT["Stone"] = make_material("MAT_Stone", stone, stone_n, 0.79)
    MAT["Wood"] = make_material("MAT_Wood", wood, wood_n, 0.58)
    MAT["Marble"] = make_material("MAT_MarbleFloor", marble, marble_n, 0.28)
    MAT["Parquet"] = make_material("MAT_Parquet", parquet, parquet_n, 0.34)
    MAT["Damask"] = make_material("MAT_Damask", damask, damask_n, 0.86, double_sided=True)
    MAT["Velvet"] = make_material("MAT_Velvet", velvet, velvet_n, 0.91, double_sided=True)
    MAT["Brass"] = make_material("MAT_Brass", brass, brass_n, 0.30, metallic=0.62)
    MAT["Iron"] = make_material("MAT_Iron", iron, iron_n, 0.48, metallic=0.44)
    MAT["GlassRose"] = make_material("MAT_GlassRose", glass_rose, None, 0.20, 0.0,
                                     emission_image=glass_rose_emissive, emission_strength=1.5,
                                     double_sided=True)
    MAT["GlassLancet"] = make_material("MAT_GlassLancet", glass_lancet, None, 0.22, 0.0,
                                       emission_image=glass_lancet_emissive, emission_strength=1.15,
                                       double_sided=True)
    MAT["Candle"] = make_material("MAT_Candle", candle, None, 0.62)
    MAT["Flame"] = make_material("MAT_Flame", None, None, 0.35, base_color=(0.18, 0.06, 0.015, 1.0),
                                 emission_color=(1.0, 0.30, 0.055, 1.0), emission_strength=4.5)
    MAT["Portrait"] = make_material("MAT_Portrait", portraits, None, 0.72, double_sided=True)
    MAT["Clock"] = make_material("MAT_Clock", clock, None, 0.35, double_sided=True)
    MAT["Medallion"] = make_material("MAT_Medallion", medallion, None, 0.30, metallic=0.25)
    MAT["Carpet"] = make_material("MAT_Carpet", carpet, None, 0.93, double_sided=True)
    MAT["Feather"] = make_material("MAT_RavenFeather", None, None, 0.37,
                                   base_color=(0.010, 0.012, 0.016, 1.0))
    MAT["Vine"] = make_material("MAT_ThornVine", None, None, 0.80,
                                base_color=(0.028, 0.045, 0.027, 1.0), double_sided=True)

    shadow = bpy.data.materials.new("MAT_ContactShadow")
    shadow.use_nodes = True
    shadow.use_backface_culling = False
    nodes = shadow.node_tree.nodes
    links = shadow.node_tree.links
    nodes.clear()
    output = nodes.new("ShaderNodeOutputMaterial")
    bsdf = nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Roughness"].default_value = 1.0
    bsdf.inputs["Metallic"].default_value = 0.0
    tex = nodes.new("ShaderNodeTexImage")
    tex.image = contact_shadow
    tex.interpolation = "Linear"
    links.new(tex.outputs["Color"], bsdf.inputs["Base Color"])
    links.new(tex.outputs["Alpha"], bsdf.inputs["Alpha"])
    links.new(bsdf.outputs["BSDF"], output.inputs["Surface"])
    shadow.blend_method = "BLEND"
    if hasattr(shadow, "surface_render_method"):
        shadow.surface_render_method = "BLENDED"
    if hasattr(shadow, "show_transparent_back"):
        shadow.show_transparent_back = False
    MAT["ContactShadow"] = shadow


def build_ground_and_stage() -> None:
    stone = builder("Stage_Stone", MAT["Stone"], bevel=0.009, uv_scale=0.48,
                    tint=1.0, tint_cool=0.02)
    marble = builder("Stage_Marble", MAT["Marble"], bevel=0.0, uv_scale=0.13,
                     tint=0.95, tint_cool=0.03)
    parquet = builder("Stage_Parquet", MAT["Parquet"], bevel=0.0, uv_scale=0.25,
                      tint=0.95, tint_warm=0.03)
    brass = builder("Stage_Brass", MAT["Brass"], bevel=0.003, uv_scale=1.1,
                    tint=0.99)
    wood = builder("Stage_Wood", MAT["Wood"], bevel=0.004, uv_scale=0.62,
                   tint=1.0, tint_warm=0.025)

    # The hall floor continues beyond the platform so low camera moves always
    # have a ground plane rather than a void beneath the stage.
    ground_uvs = [
        (-6.0, -4.0), (6.0, -4.0), (6.0, 5.2), (-6.0, 5.2),
    ]
    ground_verts = [
        (-16.0, -10.0, -0.015), (16.0, -10.0, -0.015),
        (16.0, 18.0, -0.015), (-16.0, 18.0, -0.015),
    ]
    marble.add_raw(ground_verts, [(0, 1, 2, 3)], uvs=[ground_uvs])

    base_outline = rounded_rect(0, 0.05, STAGE_HALF_W, 4.0, 1.15)
    plinth_outline = rounded_rect(0, 0.05, STAGE_HALF_W + 0.13, 4.13, 1.22)
    lip_outline = rounded_rect(0, 0.05, STAGE_HALF_W + 0.06, 4.06, 1.17)
    stone.add_prism(plinth_outline, 0.00, 0.15)
    stone.add_prism(base_outline, 0.15, 0.35)
    stone.add_prism(lip_outline, 0.35, 0.455)
    marble.add_prism(base_outline, 0.455, 0.482)
    parquet.add_prism(base_outline, 0.482, STAGE_TOP)

    # Recessed front panels with a restrained brass stud motif.
    for index in range(7):
        x = -5.4 + index * 1.8
        wood.add_box((x, 4.045, 0.27), (1.42, 0.035, 0.17))
        wood.add_box((x, 4.060, 0.27), (1.24, 0.025, 0.11))
        brass.add_disc((x, 4.090, 0.27), (0, 1, 0), 0.048, 16)
    stone.add_box((0, 4.02, 0.49), (13.9, 0.10, 0.055))
    brass.add_tube(
        [(x, 4.075, 0.505) for x in (-6.6, -4.4, -2.2, 0.0, 2.2, 4.4, 6.6)],
        [0.015] * 7, segments=5, smooth=True,
    )

    # Broad, shallow ceremonial steps. Stone risers and marble treads are
    # separate so the polished stone catches the low fill light.
    steps = [
        (4.42, 0.55, 6.35, 0.36, 0.00),
        (4.89, 0.55, 7.15, 0.24, 0.24),
        (5.36, 0.52, 7.95, 0.12, 0.12),
    ]
    for cy, half_d, half_w, top, base in steps:
        outline = rounded_rect(0, cy, half_w, half_d, 0.18)
        stone.add_prism(outline, 0.0, top - 0.035)
        marble.add_prism(outline, top - 0.035, top)
        front_points = []
        for i in range(18):
            a = math.pi * i / 17
            front_points.append((math.cos(a) * half_w, cy + half_d + math.sin(a) * 0.025, top + 0.006))
        brass.add_tube(front_points, [0.014] * len(front_points), segments=4, smooth=True)

    # Brass inlay / edge line follows the curved platform.
    edge = rounded_rect(0, 0.05, STAGE_HALF_W - 0.20, 3.80, 1.02, segments=9)
    tube_points = [(x, y, STAGE_TOP + 0.007) for x, y in edge]
    tube_points.append(tube_points[0])
    brass.add_tube(tube_points, [0.017] * len(tube_points), segments=4, smooth=True)
    outer = rounded_rect(0, 0.05, STAGE_HALF_W - 0.46, 3.54, 0.98, segments=9)
    outer_points = [(x, y, STAGE_TOP + 0.006) for x, y in outer]
    outer_points.append(outer_points[0])
    brass.add_tube(outer_points, [0.010] * len(outer_points), segments=4, smooth=True)

    for radius, width in ((2.34, 0.035), (2.48, 0.010), (3.08, 0.014)):
        brass.add_flat_ring((0, 0.55), radius - width, radius + width, STAGE_TOP + 0.008, 96)
    for index in range(8):
        angle = math.pi * 2 * index / 8
        x = math.cos(angle) * 2.78
        y = 0.55 + math.sin(angle) * 2.78
        brass.add_disc((x, y, STAGE_TOP + 0.009), (0, 0, 1), 0.052, 12)

    # Hunter's raised dais and its shallow approach step.
    dais = rounded_rect(HUNTER_X, HUNTER_Y, 1.50, 1.22, 0.26)
    dais_top = rounded_rect(HUNTER_X, HUNTER_Y, 1.54, 1.26, 0.28)
    stone.add_prism(dais, STAGE_TOP, HUNTER_TOP - 0.035)
    marble.add_prism(dais_top, HUNTER_TOP - 0.035, HUNTER_TOP)
    lower = rounded_rect(HUNTER_X, 0.89, 1.12, 0.35, 0.16)
    stone.add_prism(lower, STAGE_TOP, 0.78)
    marble.add_prism(lower, 0.78, 0.80)
    brass.add_tube(
        [(HUNTER_X + math.cos(math.pi * i / 20) * 1.55,
          HUNTER_Y + math.sin(math.pi * i / 20) * 1.29,
          HUNTER_TOP + 0.008) for i in range(21)],
        [0.012] * 21, segments=4, smooth=True,
    )

    # Stage medallion, inset slightly proud of the marble so it reads at a
    # distance without z-fighting.
    medallion = builder("Stage_Medallion", MAT["Medallion"], uv_scale=1.0,
                        recalc_normals=False, tint=0.95)
    medallion.add_disc((0, 0.55, STAGE_TOP + 0.011), (0, 0, 1), 2.16, 96)


def build_wainscot(stone, wood, brass) -> None:
    x0, x1 = -8.1, 8.1
    z0, z1 = 0.56, 2.02
    front_y = -4.405
    stone.add_box((0, -4.48, 0.56), (16.5, 0.18, 0.10))
    wood.add_box((0, front_y, 0.66), (16.35, 0.10, 0.18))
    wood.add_box((0, front_y, 1.94), (16.35, 0.11, 0.15))
    bays = 18
    bay_w = (x1 - x0) / bays
    for index in range(bays + 1):
        x = x0 + index * bay_w
        wood.add_box((x, front_y, (z0 + z1) * 0.5), (0.075, 0.10, z1 - z0))
    for index in range(bays):
        x = x0 + (index + 0.5) * bay_w
        wood.add_box((x, front_y + 0.005, 1.31), (bay_w - 0.14, 0.045, 1.05))
        wood.add_box((x, front_y + 0.028, 1.31), (bay_w - 0.29, 0.022, 0.91))
        # A slim inlaid bead catches a highlight along each panel.
        wood.add_box((x, front_y + 0.044, 0.83), (bay_w - 0.32, 0.012, 0.018))
        wood.add_box((x, front_y + 0.044, 1.79), (bay_w - 0.32, 0.012, 0.018))
        if index % 2 == 0:
            brass.add_disc((x, front_y + 0.070, 1.31), (0, 1, 0), 0.058, 16)
    # Base and crest rails.
    stone.add_box((0, -4.38, 0.51), (16.5, 0.20, 0.06))
    brass.add_tube(
        [(x, -4.345, 2.055) for x in (-7.95, -4.0, 0.0, 4.0, 7.95)],
        [0.012] * 5, segments=4, smooth=True,
    )


def add_arch_band_x(builder: Builder, x_front: float, x_back: float, y_center: float,
                    half_width: float, base_z: float, spring_z: float, rise: float,
                    thickness: float, mat: int = 0, segments: int = 18) -> None:
    outer = arch_outline(0, half_width, base_z, spring_z, rise, segments)
    inner = arch_outline(0, max(0.12, half_width - thickness), base_z,
                         spring_z + thickness * 0.02, max(0.2, rise - thickness * 1.08), segments)
    count = min(len(outer), len(inner))
    outer, inner = outer[:count], inner[:count]
    n = count
    verts = []
    for x in (x_back, x_front):
        verts.extend((x, y_center + p[0], p[1]) for p in outer)
        verts.extend((x, y_center + p[0], p[1]) for p in inner)
    faces = []
    for i in range(n - 1):
        faces.append((i, i + 1, n + i + 1, n + i))
        faces.append((2 * n + i, 2 * n + i + 1, 3 * n + i + 1, 3 * n + i))
        faces.append((i, 2 * n + i, 2 * n + i + 1, i + 1))
        faces.append((n + i, n + i + 1, 3 * n + i + 1, 3 * n + i))
    faces.append((0, n, 3 * n, 2 * n))
    faces.append((n - 1, 2 * n - 1, 3 * n - 1, 4 * n - 1))
    builder.add_raw(verts, faces, mat)


def add_arch_plane_x(builder: Builder, x: float, y_center: float, half_width: float,
                     base_z: float, spring_z: float, rise: float, mat: int,
                     segments: int = 18, uv_cell=(0.0, 0.0, 1.0, 1.0)) -> None:
    outline = arch_outline(0, half_width, base_z, spring_z, rise, segments)
    verts = [Vector((x, y_center + p[0], p[1])) for p in outline]
    triangles = tessellate_polygon([verts])
    min_u = min(p[0] for p in outline)
    max_u = max(p[0] for p in outline)
    min_z = min(p[1] for p in outline)
    max_z = max(p[1] for p in outline)
    u0, v0, u1, v1 = uv_cell
    faces, uvs = [], []
    for tri in triangles:
        faces.append(tuple(tri))
        face_uv = []
        for index in tri:
            p = outline[index]
            face_uv.append((
                u0 + (u1 - u0) * (p[0] - min_u) / max(max_u - min_u, 1e-6),
                v0 + (v1 - v0) * (p[1] - min_z) / max(max_z - min_z, 1e-6),
            ))
        uvs.append(face_uv)
    builder.add_raw(verts, faces, mat, uvs=uvs)


def build_back_wall() -> None:
    stone = builder("Arch_Stone", MAT["Stone"], bevel=0.0, uv_scale=0.46,
                    tint=1.0, tint_cool=0.05)
    wood = builder("Arch_Wood", MAT["Wood"], bevel=0.004, uv_scale=0.64,
                   tint=1.0, tint_warm=0.03)
    brass = builder("Arch_Brass", MAT["Brass"], bevel=0.003, uv_scale=1.0,
                    tint=0.99)
    damask = builder("Arch_Damask", MAT["Damask"], bevel=0.0, uv_scale=0.50,
                     recalc_normals=False, tint=0.98, tint_cool=0.035)
    lancet = builder("Window_Lancet", MAT["GlassLancet"], uv_scale=1.0,
                     recalc_normals=False, tint=1.0)
    rose_window = builder("Window_Rose", MAT["GlassRose"], uv_scale=1.0,
                          recalc_normals=False, tint=1.0)

    # Main wall mass, dado and cornice.
    stone.add_box((0, -4.86, 4.20), (17.4, 0.54, 8.40))
    stone.add_box((0, -4.55, 0.31), (17.4, 0.72, 0.62))
    stone.add_box((0, -4.50, 2.10), (17.2, 0.24, 0.18))
    stone.add_box((0, -4.48, 8.34), (17.6, 0.38, 0.28))
    stone.add_box((0, -4.40, 8.56), (17.9, 0.46, 0.20))
    # Vertical rhythm of shallow buttress strips.
    for x in (-8.2, -6.3, -4.3, -2.4, 2.4, 4.3, 6.3, 8.2):
        stone.add_box((x, -4.48, 4.70), (0.30, 0.20, 7.9))
        stone.add_box((x, -4.36, 8.20), (0.48, 0.24, 0.32))

    # Dark green damask field, deliberately low contrast.
    damask.add_quad((-8.05, -4.582, 2.20), (8.05, -4.582, 2.20),
                    (8.05, -4.582, 8.15), (-8.05, -4.582, 8.15),
                    uvs=[(0.0, 0.0), (4.0, 0.0), (4.0, 3.0), (0.0, 3.0)])
    build_wainscot(stone, wood, brass)

    # Central portal. The glass sits deep in the wall; all tracery is proud of
    # it so that the silhouettes remain readable in the dark.
    stone.add_arch_band(0, -4.27, -4.60, 3.30, 1.02, 4.28, 3.58, 0.36, segments=22)
    stone.add_arch_band(0, -4.185, -4.29, 3.48, 0.98, 4.26, 3.82, 0.12, segments=22)
    stone.add_arch_band(0, -4.205, -4.32, 2.91, 1.16, 4.28, 3.18, 0.10, segments=22)
    stone.add_box((0, -4.39, 1.00), (6.65, 0.34, 0.22))
    stone.add_box((0, -4.39, 4.94), (5.85, 0.22, 0.16))
    stone.add_box((0, -4.36, 1.20), (6.15, 0.30, 0.14))
    stone.add_box((0, -4.35, 7.75), (0.38, 0.32, 0.52))
    stone.add_torus((0, -4.38, 7.96), (0, 1, 0), 0.42, 0.09, 18, 6)
    # Fine gilded fillets trace the architectural profile and read as
    # restrained opulence against the cold stone.
    for width, spring, rise in ((3.34, 4.28, 3.63), (2.87, 4.28, 3.10)):
        edge = arch_outline(0, width, 1.03, spring, rise, 30)
        brass.add_tube([(x, -4.160, z) for x, z in edge],
                       [0.016] * len(edge), segments=4, smooth=True)
    # Crockets along the outer central arch.
    edge = arch_outline(0, 3.53, 1.05, 4.28, 3.80, 32)
    for index in range(2, len(edge) - 2, 3):
        px, pz = edge[index]
        if pz < 4.45:
            continue
        tangent = Vector((edge[index + 1][0] - edge[index - 1][0],
                          edge[index + 1][1] - edge[index - 1][1]))
        if tangent.length < 1e-6:
            continue
        tangent.normalize()
        normal = Vector((tangent.y, -tangent.x))
        if normal.x * (px - 0.0) < 0:
            normal *= -1
        base = Vector((px, -4.20, pz))
        stone.add_cone(base, base + Vector((normal.x * 0.18, 0.0, normal.y * 0.18)),
                       0.055, 5)
    for side in (-1, 1):
        stone.add_box((side * 3.30, -4.35, 5.30), (0.58, 0.30, 0.55))
        stone.add_box((side * 3.30, -4.35, 6.05), (0.38, 0.28, 0.44))
        stone.add_cone((side * 3.30, -4.36, 6.28), (side * 3.30, -4.36, 7.65), 0.30, 8)
        for j in range(5):
            z = 6.45 + j * 0.22
            stone.add_cone((side * 3.30 - side * 0.18, -4.32, z),
                           (side * 3.30 - side * 0.44, -4.25, z + 0.08), 0.065, 5)

    # Three lancets and a large rose window.
    for x in (-1.62, 0.0, 1.62):
        lancet.add_arch_plane(x, -4.515, 0.59, 1.29, 3.78, 0.98, 0, segments=18)
        stone.add_arch_band(x, -4.43, -4.55, 0.70, 1.18, 3.77, 1.08, 0.11, segments=18)
        stone.add_box((x, -4.46, 1.26), (1.32, 0.16, 0.12))
        stone.add_box((x, -4.455, 3.16), (0.055, 0.12, 2.52))
    for x in (-0.83, 0.83):
        stone.add_box((x, -4.45, 3.05), (0.16, 0.18, 3.52))
        brass.add_box((x, -4.345, 3.05), (0.035, 0.045, 3.52))
    stone.add_box((0, -4.46, 4.92), (5.55, 0.18, 0.16))
    brass.add_box((0, -4.355, 4.92), (5.55, 0.030, 0.045))
    rose_window.add_disc((0, -4.50, 6.18), (0, 1, 0), 1.20, 72)
    stone.add_torus((0, -4.43, 6.18), (0, 1, 0), 1.28, 0.075, 48, 8)
    stone.add_torus((0, -4.39, 6.18), (0, 1, 0), 1.37, 0.035, 48, 6)
    for i in range(12):
        angle = 2 * math.pi * i / 12
        x0 = math.cos(angle) * 0.30
        z0 = math.sin(angle) * 0.30
        x1 = math.cos(angle) * 1.20
        z1 = math.sin(angle) * 1.20
        stone.add_cylinder((x0, -4.40, 6.18 + z0), (x1, -4.40, 6.18 + z1), 0.030, segments=5)
    stone.add_torus((0, -4.40, 6.18), (0, 1, 0), 0.31, 0.055, 26, 5)
    stone.add_cylinder((0, -4.41, 5.03), (0, -4.41, 4.95), 0.20, 0.15, 16)

    # Side bays with one lancet each.
    for side in (-1, 1):
        x = side * 5.42
        stone.add_arch_band(x, -4.27, -4.60, 1.62, 0.92, 3.55, 2.18, 0.25, segments=20)
        stone.add_arch_band(x, -4.185, -4.29, 1.76, 0.90, 3.52, 2.42, 0.09, segments=20)
        lancet.add_arch_plane(x, -4.515, 1.27, 1.14, 3.36, 1.74, 0, segments=20)
        stone.add_arch_band(x, -4.43, -4.55, 1.39, 1.08, 3.34, 1.84, 0.10, segments=20)
        stone.add_box((x, -4.45, 1.10), (2.72, 0.24, 0.16))
        stone.add_box((x, -4.44, 3.10), (0.12, 0.18, 4.10))
        stone.add_box((x, -4.44, 3.62), (2.30, 0.16, 0.10))
        brass.add_box((x, -4.335, 3.62), (2.15, 0.028, 0.035))
        stone.add_box((x, -4.455, 2.98), (0.075, 0.12, 3.18))
        stone.add_box((x, -4.455, 3.46), (2.15, 0.10, 0.085))
        # Small crocketed hood stops.
        stone.add_box((x, -4.35, 6.10), (0.22, 0.28, 0.52))
        stone.add_cone((x, -4.34, 6.34), (x, -4.34, 6.92), 0.20, 8)
        for index in range(4):
            z = 6.46 + index * 0.13
            stone.add_cone((x - 0.14, -4.31, z), (x - 0.30, -4.23, z + 0.05), 0.050, 5)
            stone.add_cone((x + 0.14, -4.31, z), (x + 0.30, -4.23, z + 0.05), 0.050, 5)
        edge = arch_outline(x, 1.47, 0.92, 3.55, 2.18, 26)
        brass.add_tube([(ex, -4.160, ez) for ex, ez in edge],
                       [0.013] * len(edge), segments=4, smooth=True)
        edge = arch_outline(x, 1.73, 0.94, 3.55, 2.38, 26)
        for index in range(3, len(edge) - 3, 4):
            px, pz = edge[index]
            if pz < 3.65:
                continue
            tangent = Vector((edge[index + 1][0] - edge[index - 1][0],
                              edge[index + 1][1] - edge[index - 1][1]))
            if tangent.length < 1e-6:
                continue
            tangent.normalize()
            normal = Vector((tangent.y, -tangent.x))
            if normal.x * (px - x) < 0:
                normal *= -1
            base = Vector((px, -4.19, pz))
            stone.add_cone(base, base + Vector((normal.x * 0.12, 0.0, normal.y * 0.12)),
                           0.038, 5)

    # Wall sconces on the two inner columns.
    for side in (-1, 1):
        x = side * 3.30
        stone.add_box((x, -4.15, 3.48), (0.16, 0.32, 0.12))
        brass.add_tube([(x, -4.02, 3.45), (x, -3.84, 3.55), (x, -3.72, 3.76)],
                       [0.030, 0.026, 0.018], segments=6)
        CANDLE_POSITIONS.append((Vector((x, -3.72, 3.76)), 0.32, 0.085))
        for offset in (-0.25, 0.25):
            brass.add_tube([(x, -3.72, 3.76), (x + offset, -3.66, 3.93)],
                           [0.022, 0.014], segments=6)
            CANDLE_POSITIONS.append((Vector((x + offset, -3.66, 3.93)), 0.28, 0.075))


def build_columns() -> None:
    stone = BUILDERS.get("Arch_Stone")
    if stone is None:
        return
    brass = BUILDERS["Arch_Brass"]
    column_xs = (-7.30, -3.30, 3.30, 7.30)
    for side_index, x in enumerate(column_xs):
        y = -3.62
        z0 = STAGE_TOP
        stone.add_box((x, y, z0 + 0.12), (1.04, 1.04, 0.24))
        stone.add_box((x, y, z0 + 0.28), (0.84, 0.84, 0.14))
        stone.add_cylinder((x, y, z0 + 0.30), (x, y, z0 + 0.46), 0.38, 0.30, 12)
        stone.add_cylinder((x, y, z0 + 0.46), (x, y, z0 + 0.72), 0.31, 0.26, 12)
        # Clustered Gothic pier: a heavy central shaft and four colonnettes.
        stone.add_cylinder((x, y, z0 + 0.70), (x, y, z0 + 5.88), 0.255, 0.225, 12)
        for ox, oy in ((-0.29, 0.0), (0.29, 0.0), (0.0, -0.27), (0.0, 0.27)):
            stone.add_cylinder((x + ox, y + oy, z0 + 0.72), (x + ox, y + oy, z0 + 5.85),
                               0.095, 0.085, 8)
            stone.add_cylinder((x + ox, y + oy, z0 + 0.58), (x + ox, y + oy, z0 + 0.74),
                               0.14, 0.10, 8)
            stone.add_cylinder((x + ox, y + oy, z0 + 5.83), (x + ox, y + oy, z0 + 5.98),
                               0.10, 0.14, 8)
        for z in (1.18, 3.30, 5.72):
            stone.add_torus((x, y, z), (0, 0, 1), 0.30, 0.045, 12, 5)
        # Leaves and a bell capital.
        stone.add_cylinder((x, y, z0 + 5.90), (x, y, z0 + 6.15), 0.34, 0.47, 12)
        stone.add_cylinder((x, y, z0 + 6.15), (x, y, z0 + 6.42), 0.47, 0.34, 12)
        stone.add_box((x, y, z0 + 6.52), (0.82, 0.82, 0.20))
        for index in range(8):
            angle = 2 * math.pi * index / 8
            px = x + math.cos(angle) * 0.34
            py = y + math.sin(angle) * 0.34
            stone.add_leaf((px, py, z0 + 5.99), (math.cos(angle) * 0.3, math.sin(angle) * 0.3, -1.0),
                           (math.cos(angle), math.sin(angle), 0.0), 0.54, 0.23)
        # Pinnacle rising into the dark.
        stone.add_box((x, y, z0 + 6.75), (0.56, 0.56, 0.44))
        stone.add_cone((x, y, z0 + 6.96), (x, y, z0 + 8.18), 0.35, 8)
        stone.add_torus((x, y, z0 + 7.12), (0, 0, 1), 0.34, 0.035, 12, 4)
        for index in range(8):
            angle = 2 * math.pi * index / 8
            px = x + math.cos(angle) * 0.27
            py = y + math.sin(angle) * 0.27
            stone.add_cone((px, py, z0 + 7.05 + index * 0.07),
                           (px + math.cos(angle) * 0.20, py + math.sin(angle) * 0.20, z0 + 7.20 + index * 0.07),
                           0.055, 5)
        brass.add_torus((x, y, z0 + 6.46), (0, 0, 1), 0.37, 0.025, 16, 5)


def build_side_walls_and_ceiling() -> None:
    stone = BUILDERS["Arch_Stone"]
    wood = BUILDERS["Arch_Wood"]
    brass = BUILDERS["Arch_Brass"]
    damask = BUILDERS["Arch_Damask"]
    lancet = BUILDERS.get("Window_Lancet")
    if lancet is None:
        return
    for side in (-1, 1):
        x = side * 9.18
        stone.add_box((x, 0.2, 3.55), (0.40, 10.7, 7.10))
        stone.add_box((x - side * 0.14, 0.2, 0.30), (0.68, 10.8, 0.60))
        stone.add_box((x - side * 0.10, 0.2, 6.45), (0.60, 10.8, 0.26))
        stone.add_box((x - side * 0.10, 0.2, 6.67), (0.76, 10.9, 0.14))
        damask.add_quad(
            (side * 8.96, -4.8, 2.18), (side * 8.96, 5.2, 2.18),
            (side * 8.96, 5.2, 6.40), (side * 8.96, -4.8, 6.40),
            uvs=[(0, 0), (4.5, 0), (4.5, 2.2), (0, 2.2)],
        )
        # Pilasters and a simple dado.
        for y in (-4.5, -1.4, 1.7, 4.8):
            stone.add_box((side * 8.94, y, 3.55), (0.20, 0.20, 6.05))
            stone.add_box((side * 8.90, y, 6.45), (0.34, 0.38, 0.22))
        wood.add_box((side * 8.95, 0.3, 0.66), (0.14, 10.3, 0.18))
        wood.add_box((side * 8.95, 0.3, 1.98), (0.14, 10.3, 0.15))
        for y in (-4.8, -3.2, -1.6, 0.0, 1.6, 3.2, 4.8):
            wood.add_box((side * 8.92, y, 1.30), (0.12, 0.10, 1.08))
        # Three tall side windows.
        for y_center in (-2.55, 0.25, 3.05):
            add_arch_plane_x(lancet, side * 8.94, y_center, 0.87, 1.64, 4.22, 1.30,
                             0, segments=18)
            add_arch_band_x(stone, side * 8.79, side * 8.97, y_center, 1.05, 1.52, 4.20,
                            1.50, 0.16, segments=18)
            stone.add_box((side * 8.86, y_center, 1.50), (0.22, 1.95, 0.15))
            stone.add_box((side * 8.85, y_center, 4.16), (0.22, 1.85, 0.10))
            stone.add_box((side * 8.84, y_center, 2.75), (0.20, 1.48, 0.08))
            brass.add_box((side * 8.805, y_center, 3.73), (0.035, 1.42, 0.030))
        # A dark portrait at the stage-left and stage-right front wall.
        # Canvas faces are built in build_portraits(); frame lives here.
        py = 4.62
        fx = side * 8.86
        for z_center, height in ((3.20, 1.60),):
            wood.add_box((fx + side * 0.02, py, z_center + 0.82), (0.16, 1.45, 0.13))
            wood.add_box((fx + side * 0.02, py, z_center - 0.82), (0.16, 1.45, 0.13))
            wood.add_box((fx + side * 0.02, py - 0.71, z_center), (0.16, 0.13, 1.65))
            wood.add_box((fx + side * 0.02, py + 0.71, z_center), (0.16, 0.13, 1.65))
            brass.add_box((fx - side * 0.07, py, z_center + 0.86), (0.06, 1.55, 0.055))
            brass.add_box((fx - side * 0.07, py, z_center - 0.86), (0.06, 1.55, 0.055))
            brass.add_box((fx - side * 0.07, py - 0.76, z_center), (0.06, 0.055, 1.72))
            brass.add_box((fx - side * 0.07, py + 0.76, z_center), (0.06, 0.055, 1.72))
        # Base skirting follows the wall.
        stone.add_box((side * 8.92, 0.2, 0.08), (0.34, 10.8, 0.16))

    # Vaulted ceiling; its underside faces the hall.
    ceiling = builder("Ceiling_Stone", MAT["Stone"], uv_scale=0.38,
                      recalc_normals=False, tint=0.68, tint_cool=0.04)
    nx, ny = 26, 16
    verts = []
    for j in range(ny + 1):
        y = -5.4 + (11.2 * j / ny)
        for i in range(nx + 1):
            x = -9.05 + (18.1 * i / nx)
            edge = min(1.0, abs(x) / 9.05)
            z = 9.28 - 2.25 * (edge ** 1.65)
            verts.append((x, y, z))
    faces = []
    for j in range(ny):
        for i in range(nx):
            a = j * (nx + 1) + i
            b = a + 1
            c = b + nx + 1
            d = a + nx + 1
            faces.append((a, d, c, b))
    ceiling.add_raw(verts, faces)
    # Transverse ribs and a central ridge rib.
    for y in (-3.8, -1.2, 1.4, 4.0, 6.2):
        points = []
        for i in range(33):
            x = -9.05 + 18.1 * i / 32
            edge = min(1.0, abs(x) / 9.05)
            z = 9.22 - 2.24 * (edge ** 1.65)
            points.append((x, y, z - 0.07))
        stone.add_tube(points, [0.055] * len(points), segments=6, smooth=True)
    ridge = []
    for i in range(17):
        y = -5.4 + 11.2 * i / 16
        ridge.append((0, y, 9.20))
    stone.add_tube(ridge, [0.045] * len(ridge), segments=6, smooth=True)
    for side in (-1, 1):
        for y in (-3.8, 4.0):
            points = []
            for i in range(10):
                t = i / 9
                points.append((side * 9.05 * (1 - t), y, 9.20 - 2.18 * (1 - t) ** 1.65))
            stone.add_tube(points, [0.045] * len(points), segments=6, smooth=True)
    stone.add_cylinder((0, 0.2, 8.88), (0, 0.2, 9.23), 0.32, 0.18, 16)
    brass.add_torus((0, 0.2, 8.90), (0, 0, 1), 0.36, 0.032, 16, 5)


def apply_planar_uv(obj: bpy.types.Object, center, scale_u: float, scale_v: float,
                    axis_u: int = 0, axis_v: int = 1,
                    offset_u: float = 0.5, offset_v: float = 0.5) -> None:
    mesh = obj.data
    uv_layer = mesh.uv_layers.get("UVMap")
    if uv_layer is None:
        return
    for polygon in mesh.polygons:
        for loop_index in polygon.loop_indices:
            vertex = mesh.vertices[mesh.loops[loop_index].vertex_index].co
            uv_layer.data[loop_index].uv = (
                offset_u + (vertex[axis_u] - center[axis_u]) * scale_u,
                offset_v + (vertex[axis_v] - center[axis_v]) * scale_v,
            )


def apply_uv_bbox(obj: bpy.types.Object, axis_u: int = 0, axis_v: int = 1,
                  cell: tuple[float, float, float, float] = (0.0, 0.0, 1.0, 1.0)) -> None:
    mesh = obj.data
    if not mesh.vertices:
        return
    values_u = [v.co[axis_u] for v in mesh.vertices]
    values_v = [v.co[axis_v] for v in mesh.vertices]
    min_u, max_u = min(values_u), max(values_u)
    min_v, max_v = min(values_v), max(values_v)
    uv_layer = mesh.uv_layers.get("UVMap")
    if uv_layer is None:
        return
    u0, v0, u1, v1 = cell
    for polygon in mesh.polygons:
        for loop_index in polygon.loop_indices:
            vertex = mesh.vertices[mesh.loops[loop_index].vertex_index].co
            uv_layer.data[loop_index].uv = (
                u0 + (u1 - u0) * (vertex[axis_u] - min_u) / max(max_u - min_u, 1e-6),
                v0 + (v1 - v0) * (vertex[axis_v] - min_v) / max(max_v - min_v, 1e-6),
            )


def build_chandelier() -> None:
    iron = builder("Chandelier_Iron", MAT["Iron"], bevel=0.0, uv_scale=1.15,
                   tint=0.95)
    brass = builder("Chandelier_Brass", MAT["Brass"], bevel=0.002, uv_scale=1.1,
                    tint=0.98)
    center = Vector((0.0, 0.35, 5.58))
    iron.add_torus(center, (0, 0, 1), 1.48, 0.045, 40, 6)
    iron.add_torus(center + Vector((0, 0, 0.14)), (0, 0, 1), 1.12, 0.030, 32, 5)
    iron.add_torus(center + Vector((0, 0, -0.35)), (0, 0, 1), 0.34, 0.045, 20, 5)
    for index in range(12):
        angle = 2 * math.pi * index / 12
        x = math.cos(angle) * 1.48
        y = center.y + math.sin(angle) * 1.48
        # S-curved wrought-iron arm supporting each candle cup.
        points = [
            (math.cos(angle) * 0.34, center.y + math.sin(angle) * 0.34, center.z - 0.34),
            (math.cos(angle) * 0.92, center.y + math.sin(angle) * 0.92, center.z - 0.10),
            (math.cos(angle) * 1.34, center.y + math.sin(angle) * 1.34, center.z + 0.04),
            (x, y, center.z + 0.17),
        ]
        iron.add_tube(points, [0.035, 0.032, 0.028, 0.022], segments=6)
        brass.add_cylinder((x, y, center.z + 0.16), (x, y, center.z + 0.235), 0.105, 0.072, 10)
        brass.add_torus((x, y, center.z + 0.235), (0, 0, 1), 0.073, 0.012, 12, 4)
        CANDLE_POSITIONS.append((Vector((x, y, center.z + 0.245)), 0.36, 0.048))
        # Small pierced pendants between the candles.
        iron.add_cone((x, y, center.z - 0.08), (x, y, center.z - 0.44), 0.065, 6)
        brass.add_torus((x, y, center.z - 0.44), (0, 0, 1), 0.05, 0.011, 10, 4)
    # Crown and chain to the vault.
    iron.add_lathe(center + Vector((0, 0, 0.04)), [
        (0.10, 0.0), (0.18, 0.10), (0.16, 0.25), (0.08, 0.40), (0.12, 0.58), (0.04, 0.70),
    ], 12)
    for index in range(12):
        angle = 2 * math.pi * index / 12
        iron.add_tube([
            (math.cos(angle) * 1.42, center.y + math.sin(angle) * 1.42, center.z + 0.12),
            (math.cos(angle) * 0.82, center.y + math.sin(angle) * 0.82, center.z + 0.78),
            (math.cos(angle) * 0.16, center.y + math.sin(angle) * 0.16, center.z + 1.02),
        ], [0.018, 0.014, 0.010], segments=5)
    # Alternating chain links, deliberately low-poly.
    for index in range(7):
        z = center.z + 1.10 + index * 0.32
        axis = (1, 0, 0) if index % 2 == 0 else (0, 1, 0)
        iron.add_torus((0, center.y, z), axis, 0.12, 0.022, 10, 4)
    CANDLE_POSITIONS.append((Vector((0, center.y, center.z + 0.73)), 0.46, 0.060))
    brass.add_cylinder((0, center.y, center.z + 0.66), (0, center.y, center.z + 0.74), 0.09, 0.07, 10)


def build_candelabras() -> None:
    iron = BUILDERS["Chandelier_Iron"]
    brass = BUILDERS["Chandelier_Brass"]
    for side in (-1, 1):
        x = side * 7.15
        y = 3.18
        z0 = STAGE_TOP
        # Tripod feet and weighted base.
        iron.add_cylinder((x, y, z0), (x, y, z0 + 0.16), 0.27, 0.20, 10)
        for index in range(3):
            angle = 2 * math.pi * index / 3 + 0.3
            foot = Vector((x + math.cos(angle) * 0.40, y + math.sin(angle) * 0.40, z0 + 0.02))
            iron.add_tube([(x, y, z0 + 0.12), (foot.x, foot.y, z0 + 0.11), (foot.x, foot.y, z0)],
                          [0.045, 0.035, 0.020], segments=6)
        iron.add_lathe((x, y, z0 + 0.14), [
            (0.16, 0.0), (0.22, 0.08), (0.11, 0.24), (0.075, 0.38), (0.055, 1.34),
            (0.10, 1.50), (0.05, 1.60),
        ], 12)
        brass.add_torus((x, y, z0 + 0.72), (0, 0, 1), 0.075, 0.012, 12, 4)
        brass.add_torus((x, y, z0 + 1.32), (0, 0, 1), 0.105, 0.015, 12, 4)
        # Five arms of different lengths.
        for index, offset in enumerate((-0.38, -0.19, 0.0, 0.19, 0.38)):
            end = Vector((x + offset, y, z0 + 1.55 + (0.16 if index == 2 else 0.0)))
            iron.add_tube([
                (x, y, z0 + 1.36),
                (x + offset * 0.45, y + 0.02, z0 + 1.44),
                (x + offset * 0.80, y, z0 + 1.50),
                (end.x, end.y, end.z - 0.05),
            ], [0.026, 0.022, 0.017, 0.013], segments=5)
            brass.add_cylinder((end.x, end.y, end.z - 0.06), (end.x, end.y, end.z + 0.015),
                               0.085, 0.058, 8)
            CANDLE_POSITIONS.append((Vector((end.x, end.y, end.z + 0.02)), 0.31, 0.043))
        iron.add_cone((x, y, z0 + 1.62), (x, y, z0 + 1.86), 0.045, 6)
        brass.add_disc((x, y, z0 + 1.55), (0, 0, 1), 0.065, 12)


def build_candles() -> None:
    wax = builder("Candles_Wax", MAT["Candle"], uv_scale=2.0, tint=0.98)
    flames = builder("Flames", MAT["Flame"], uv_scale=1.0, tint=1.0)
    for base, height, radius in CANDLE_POSITIONS:
        p0 = base
        p1 = base + Vector((0, 0, height))
        wax.add_cylinder(p0, p1, radius, radius * 0.86, 8, caps=True, smooth=False)
        wax.add_cylinder(p1 - Vector((0, 0, 0.015)), p1 + Vector((0, 0, 0.008)),
                         radius * 0.88, radius * 0.70, 8, caps=True, smooth=False)
        # A single wax bead adds a handmade silhouette to each candle.
        bead_z = height * 0.62
        wax.add_cylinder(p0 + Vector((0, 0, bead_z)), p0 + Vector((0, 0, bead_z + 0.022)),
                         radius * 1.02, radius * 1.02, 8, caps=False, smooth=False)
        flame_center = p1 + Vector((0, 0, 0.065))
        flame_profile = [(0.001, 0.0), (0.026, 0.018), (0.034, 0.045),
                         (0.022, 0.085), (0.008, 0.135), (0.001, 0.16)]
        flames.add_lathe(flame_center, flame_profile, segments=8, smooth=True,
                         cap_bottom=False, cap_top=False)


def build_curtains() -> None:
    velvet = builder("Curtains_Velvet", MAT["Velvet"], uv_scale=0.62,
                     recalc_normals=False, tint=0.95, tint_warm=0.035)
    brass = BUILDERS["Arch_Brass"]
    for side in (-1, 1):
        center_x = side * 8.10
        nu, nv = 24, 40
        verts = []
        uvs = []
        bottom_offsets = [0.0] * (nu + 1)
        for j in range(nv + 1):
            v = j / nv
            z = 0.46 + v * 7.58
            tie = math.exp(-((v - 0.205) / 0.085) ** 2)
            half_width = 1.52 - 0.78 * tie + 0.10 * math.sin(v * 5.0)
            for i in range(nu + 1):
                u = i / nu * 2.0 - 1.0
                x = center_x + side * u * half_width
                fold = (0.095 * math.sin(u * math.pi * 5.2 + v * 1.8)
                        + 0.042 * math.sin(u * math.pi * 11.0 - v * 3.7)
                        + 0.06 * (1.0 - v) ** 1.4)
                y = 2.28 + fold
                if j == 0:
                    zz = z + 0.055 * math.sin(i * 1.7) + 0.018 * math.cos(i * 3.1)
                    verts.append((x, y, zz))
                else:
                    verts.append((x, y, z))
            uvs.append((side * -1, v))
        faces = []
        for j in range(nv):
            for i in range(nu):
                a = j * (nu + 1) + i
                b = a + 1
                c = b + nu + 1
                d = a + nu + 1
                faces.append((a, b, c, d))
        velvet.add_raw(verts, faces, smooth=True)
        # Fringe line at the hem.
        hem = [verts[i] for i in range(nu + 1)]
        hem = [Vector(p) + Vector((0, 0, -0.012)) for p in hem]
        brass.add_tube(hem, [0.011] * len(hem), segments=4, smooth=True)
        # Rod and finials.
        rod_x0 = side * 6.55
        rod_x1 = side * 9.55
        brass.add_cylinder((rod_x0, 2.18, 8.08), (rod_x1, 2.18, 8.08), 0.045, 0.045, 10)
        for x in (rod_x0, rod_x1):
            brass.add_cone((x, 2.18, 8.08), (x + side * 0.24, 2.18, 8.08), 0.10, 8)
            brass.add_ellipsoid((x + side * 0.26, 2.18, 8.08), (0.08, 0.08, 0.08), 8, 4)
        # Tieback and tassel.
        tie_z = 0.46 + 0.205 * 7.58
        tie_x = center_x + side * 0.65
        brass.add_tube([
            (tie_x - 0.42, 2.38, tie_z + 0.12),
            (tie_x, 2.40, tie_z),
            (tie_x + 0.42, 2.38, tie_z - 0.12),
        ], [0.026, 0.030, 0.026], segments=6)
        brass.add_ellipsoid((tie_x, 2.43, tie_z - 0.02), (0.10, 0.08, 0.10), 10, 5)
        brass.add_cone((tie_x, 2.43, tie_z - 0.10), (tie_x, 2.43, tie_z - 0.52), 0.075, 8)
        for index in range(5):
            angle = 2 * math.pi * index / 5
            brass.add_tube([
                (tie_x, 2.43, tie_z - 0.49),
                (tie_x + math.cos(angle) * 0.07, 2.43 + math.sin(angle) * 0.05, tie_z - 0.67),
            ], [0.012, 0.006], segments=4)


def build_carpet() -> None:
    carpet = builder("Carpet", MAT["Carpet"], uv_scale=1.0,
                     recalc_normals=False, tint=0.95)
    # Long aisle runner leading toward the stage.
    p0 = (-1.48, 5.94, 0.012)
    p1 = (1.48, 5.94, 0.012)
    p2 = (1.48, 14.75, 0.012)
    p3 = (-1.48, 14.75, 0.012)
    carpet.add_raw([p0, p1, p2, p3], [(0, 1, 2, 3)],
                   uvs=[[(0, 0), (1, 0), (1, 1), (0, 1)]])
    # Narrow carpet on the hunter's dais.
    p0 = (HUNTER_X - 1.22, HUNTER_Y - 0.88, HUNTER_TOP + 0.004)
    p1 = (HUNTER_X + 1.22, HUNTER_Y - 0.88, HUNTER_TOP + 0.004)
    p2 = (HUNTER_X + 1.22, HUNTER_Y + 0.98, HUNTER_TOP + 0.004)
    p3 = (HUNTER_X - 1.22, HUNTER_Y + 0.98, HUNTER_TOP + 0.004)
    carpet.add_raw([p0, p1, p2, p3], [(0, 1, 2, 3)],
                   uvs=[[(0, 0), (1, 0), (1, 1), (0, 1)]])
    brass = BUILDERS["Arch_Brass"]
    for y in (5.99, 14.68):
        brass.add_cylinder((-1.55, y, 0.028), (1.55, y, 0.028), 0.024, 0.024, 8)
        for x in (-1.55, 1.55):
            brass.add_cone((x, y, 0.028), (x, y, -0.055), 0.055, 8)


def build_banners() -> None:
    velvet = builder("Banners", MAT["Velvet"], uv_scale=0.72,
                     recalc_normals=False, tint=0.92, tint_warm=0.03)
    brass = BUILDERS["Arch_Brass"]
    for side in (-1, 1):
        cx = side * 3.30
        cy = -3.17
        top_z = 5.52
        height = 3.82
        nu, nv = 10, 18
        verts = []
        for j in range(nv + 1):
            v = j / nv
            for i in range(nu + 1):
                u = i / nu * 2.0 - 1.0
                fold = 0.032 * math.sin(u * math.pi * 4.0 + v * 1.4)
                x = cx + u * 0.31 + fold * 0.35
                y = cy + fold
                z = top_z - v * height
                if j == nv:
                    z -= 0.18 * (1.0 - abs(u)) ** 1.2
                verts.append((x, y, z))
        faces = []
        for j in range(nv):
            for i in range(nu):
                a = j * (nu + 1) + i
                b = a + 1
                c = b + nu + 1
                d = a + nu + 1
                faces.append((a, b, c, d))
        velvet.add_raw(verts, faces, smooth=True)
        # Gold border, rod and heraldic disc.
        left = [verts[j * (nu + 1)] for j in range(nv + 1)]
        right = [verts[j * (nu + 1) + nu] for j in range(nv + 1)]
        hem = [verts[nv * (nu + 1) + i] for i in range(nu + 1)]
        for line in (left, right, hem):
            brass.add_tube([Vector(p) + Vector((0, -0.014, 0)) for p in line],
                           [0.010] * len(line), segments=4, smooth=True)
        brass.add_cylinder((cx - 0.45, cy, top_z + 0.06), (cx + 0.45, cy, top_z + 0.06),
                           0.030, 0.030, 8)
        for x in (cx - 0.45, cx + 0.45):
            brass.add_ellipsoid((x, cy, top_z + 0.06), (0.06, 0.06, 0.06), 8, 4)
        crest_z = top_z - 1.57
        brass.add_torus((cx, cy - 0.06, crest_z), (0, 1, 0), 0.15, 0.018, 20, 5)
        brass.add_disc((cx, cy - 0.055, crest_z), (0, 1, 0), 0.135, 24)
        # Simple crown-and-thorn emblem, built from thin raised bars.
        for angle in (0, 45, 90, 135, 180, 225, 270, 315):
            a = math.radians(angle)
            brass.add_cylinder((cx + math.cos(a) * 0.045, cy - 0.075, crest_z + math.sin(a) * 0.045),
                               (cx + math.cos(a) * 0.11, cy - 0.075, crest_z + math.sin(a) * 0.11),
                               0.010, 0.003, 4)
        brass.add_cone((cx, cy - 0.08, crest_z + 0.13), (cx, cy - 0.08, crest_z + 0.28), 0.035, 5)
        for sx in (-0.28, 0.28):
            brass.add_cone((cx + sx, cy, top_z + 0.10), (cx + sx, cy, top_z - 0.34), 0.040, 6)


def build_throne() -> None:
    throne = Builder("Throne", [MAT["Wood"], MAT["Velvet"], MAT["Brass"]],
                     uv_scales=[0.7, 0.8, 1.1], bevel=0.004, recalc_normals=True,
                     tint=0.90, tint_warm=0.03)
    BUILDERS["Throne"] = throne
    x = HUNTER_X
    y = HUNTER_Y - 0.94
    z = HUNTER_TOP
    # Base and seat.
    throne.add_box((x, y, z + 0.10), (1.48, 0.90, 0.20), mat=0)
    throne.add_box((x, y, z + 0.24), (1.20, 0.72, 0.16), mat=0)
    throne.add_box((x, y + 0.03, z + 0.36), (0.96, 0.58, 0.13), mat=1)
    # Tall pointed back with a carved frame.
    back_y = y - 0.42
    throne.add_box((x, back_y, z + 1.35), (1.34, 0.12, 1.94), mat=0)
    throne.add_box((x, back_y + 0.07, z + 1.35), (1.00, 0.06, 1.52), mat=1)
    # Pointed crest.
    crest_verts = [
        (x - 0.67, back_y - 0.05, z + 2.28), (x + 0.67, back_y - 0.05, z + 2.28),
        (x, back_y - 0.05, z + 2.86), (x - 0.67, back_y + 0.07, z + 2.28),
        (x + 0.67, back_y + 0.07, z + 2.28), (x, back_y + 0.07, z + 2.86),
    ]
    crest_faces = [(0, 1, 2), (5, 4, 3), (0, 3, 4, 1), (1, 4, 5, 2), (2, 5, 3, 0)]
    throne.add_raw(crest_verts, crest_faces, mat=0)
    # Side posts, arms and brass finials.
    for side in (-1, 1):
        px = x + side * 0.68
        throne.add_cylinder((px, back_y + 0.02, z + 0.24), (px, back_y + 0.02, z + 2.55),
                            0.085, 0.060, 8, mat=0)
        throne.add_torus((px, back_y + 0.02, z + 0.58), (0, 0, 1), 0.12, 0.018, 10, 4, mat=2)
        throne.add_cone((px, back_y + 0.02, z + 2.55), (px, back_y + 0.02, z + 2.92),
                        0.10, 6, mat=2)
        throne.add_box((px - side * 0.05, y + 0.08, z + 0.76), (0.12, 0.66, 0.10), mat=2)
        throne.add_box((px - side * 0.05, y + 0.38, z + 0.66), (0.10, 0.10, 0.30), mat=2)
    # Tufted upholstery studs and a gilded rose on the crest.
    for row in range(4):
        for col in range(3):
            throne.add_disc((x - 0.25 + col * 0.25, back_y + 0.12, z + 0.98 + row * 0.26),
                            (0, 1, 0), 0.030, 8, mat=2)
    throne.add_torus((x, back_y + 0.10, z + 2.42), (0, 1, 0), 0.16, 0.025, 20, 5, mat=2)
    for i in range(8):
        a = 2 * math.pi * i / 8
        throne.add_cylinder((x, back_y + 0.16, z + 2.42),
                            (x + math.cos(a) * 0.14, back_y + 0.16, z + 2.42 + math.sin(a) * 0.14),
                            0.013, 0.004, 4, mat=2)
    throne.add_ellipsoid((x, back_y + 0.12, z + 2.42), (0.065, 0.035, 0.065), 8, 4, mat=2)


def build_ravens() -> None:
    ravens = Builder("Ravens", [MAT["Feather"], MAT["Brass"]],
                     uv_scales=[1.0, 1.0], bevel=0.0, recalc_normals=True, tint=0.98)
    BUILDERS["Ravens"] = ravens

    def add_raven(center, scale: float, yaw: float) -> None:
        center = Vector(center)
        forward = Vector((-math.sin(yaw), math.cos(yaw), 0.0))
        side = Vector((math.cos(yaw), math.sin(yaw), 0.0))
        body = center + Vector((0, 0, 0.15 * scale))
        ravens.add_ellipsoid(body, (0.12 * scale, 0.27 * scale, 0.14 * scale), 12, 6, 0, yaw)
        head = body + forward * (0.23 * scale) + Vector((0, 0, 0.11 * scale))
        ravens.add_ellipsoid(head, (0.085 * scale, 0.10 * scale, 0.085 * scale), 10, 5, 0, yaw)
        beak_start = head + forward * (0.07 * scale) + Vector((0, 0, 0.01 * scale))
        beak_end = beak_start + forward * (0.12 * scale)
        ravens.add_cone(beak_start, beak_end, 0.032 * scale, 6, 1)
        # Folded wings and long tail.
        for wing_side in (-1, 1):
            wing_center = body + side * (0.105 * scale * wing_side) + Vector((0, 0, 0.015 * scale))
            ravens.add_ellipsoid(wing_center, (0.075 * scale, 0.20 * scale, 0.075 * scale),
                                 10, 5, 0, yaw)
        tail = body - forward * (0.28 * scale) + Vector((0, 0, -0.03 * scale))
        ravens.add_ellipsoid(tail, (0.075 * scale, 0.20 * scale, 0.035 * scale), 10, 4, 0, yaw)
        # Feet and a glint of brass in each eye.
        for foot_side in (-1, 1):
            foot = body + side * (0.05 * scale * foot_side) - Vector((0, 0, 0.13 * scale))
            ravens.add_cylinder(foot, foot + Vector((0, 0, 0.15 * scale)),
                                0.014 * scale, 0.006 * scale, 5, 0)
        for eye_side in (-1, 1):
            eye = head + forward * (0.04 * scale) + side * (0.055 * scale * eye_side) + Vector((0, 0, 0.02 * scale))
            ravens.add_ellipsoid(eye, (0.014 * scale, 0.014 * scale, 0.014 * scale), 6, 3, 1)

    add_raven((-7.02, -1.28, 3.45), 1.05, math.radians(-72))
    add_raven((8.54, 6.42, 3.09), 0.95, math.radians(132))


def build_clock() -> None:
    wood = builder("Clock_Wood", MAT["Wood"], bevel=0.005, uv_scale=0.68,
                   tint=0.83, tint_warm=0.025)
    brass = BUILDERS["Arch_Brass"]
    face = builder("Clock_Face", MAT["Clock"], uv_scale=1.0,
                   recalc_normals=False, tint=1.0)
    iron = BUILDERS["Chandelier_Iron"]
    x, y = -7.02, -1.28
    z0 = STAGE_TOP
    front_y = y + 0.34
    wood.add_box((x, y, z0 + 0.11), (1.28, 0.78, 0.22))
    wood.add_box((x, y, z0 + 1.27), (1.02, 0.58, 2.10))
    wood.add_box((x, y, z0 + 2.36), (1.22, 0.68, 0.86))
    wood.add_box((x, y, z0 + 2.82), (1.36, 0.76, 0.16))
    # Broken pediment and finials.
    tri_y0, tri_y1 = y - 0.36, y + 0.36
    tri_verts = [
        (x - 0.72, tri_y0, z0 + 2.90), (x + 0.72, tri_y0, z0 + 2.90),
        (x, tri_y0, z0 + 3.36), (x - 0.72, tri_y1, z0 + 2.90),
        (x + 0.72, tri_y1, z0 + 2.90), (x, tri_y1, z0 + 3.36),
    ]
    tri_faces = [(0, 1, 2), (5, 4, 3), (0, 3, 4, 1), (1, 4, 5, 2), (2, 5, 3, 0)]
    wood.add_raw(tri_verts, tri_faces)
    for sx in (-0.52, 0.52):
        brass.add_cylinder((x + sx, y, z0 + 2.92), (x + sx, y, z0 + 3.38), 0.035, 0.018, 8)
        brass.add_ellipsoid((x + sx, y, z0 + 3.45), (0.07, 0.07, 0.09), 8, 4)
    # Trunk inset and pendulum.
    wood.add_box((x, front_y + 0.025, z0 + 1.22), (0.72, 0.05, 1.35))
    iron.add_box((x, front_y + 0.045, z0 + 1.22), (0.54, 0.02, 1.10))
    brass.add_cylinder((x, front_y + 0.075, z0 + 1.52), (x, front_y + 0.075, z0 + 0.76), 0.018, 0.014, 8)
    brass.add_disc((x, front_y + 0.075, z0 + 0.70), (0, 1, 0), 0.16, 24)
    brass.add_torus((x, front_y + 0.07, z0 + 0.70), (0, 1, 0), 0.17, 0.025, 24, 5)
    for z in (0.69, 1.05, 1.40):
        brass.add_box((x, front_y + 0.05, z0 + z), (0.58, 0.03, 0.028))
    # Clock bezel and dial.
    face.add_disc((x, front_y + 0.085, z0 + 2.46), (0, 1, 0), 0.40, 64)
    brass.add_torus((x, front_y + 0.045, z0 + 2.46), (0, 1, 0), 0.42, 0.055, 40, 6)
    brass.add_torus((x, front_y + 0.020, z0 + 2.46), (0, 1, 0), 0.48, 0.022, 40, 4)
    # Hood columns and base feet.
    for sx in (-0.47, 0.47):
        brass.add_cylinder((x + sx, front_y - 0.045, z0 + 2.00), (x + sx, front_y - 0.045, z0 + 2.76),
                           0.030, 0.030, 8)
    for sx in (-0.47, 0.47):
        wood.add_box((x + sx, y, z0 + 0.03), (0.16, 0.56, 0.16))
    # Clock face uses the full painted dial. Its planar UVs are assigned after
    # all builders are finalized.


def build_portraits() -> None:
    canvas = builder("Portraits", MAT["Portrait"], uv_scale=1.0,
                     recalc_normals=False, tint=0.92)
    for index, side in enumerate((-1, 1)):
        x = side * 8.78
        y = 4.62
        z = 3.20
        u0 = 0.0 if index == 0 else 0.5
        u1 = u0 + 0.5
        x = side * 8.91
        p0 = (x, y - 0.55, z - 0.67)
        p1 = (x, y + 0.55, z - 0.67)
        p2 = (x, y + 0.55, z + 0.67)
        p3 = (x, y - 0.55, z + 0.67)
        canvas.add_quad(p0, p1, p2, p3, uvs=[(u0, 0.02), (u1, 0.02), (u1, 0.98), (u0, 0.98)])


def build_birdcage_and_urns() -> None:
    props_stone = builder("Props_Stone", MAT["Stone"], bevel=0.006, uv_scale=0.55,
                          tint=0.89, tint_warm=0.02)
    brass = BUILDERS["Arch_Brass"]
    iron = BUILDERS["Chandelier_Iron"]
    # Left urn on a forecourt plinth.
    ux, uy = -8.62, 6.42
    props_stone.add_box((ux, uy, 0.50), (0.92, 0.92, 1.00))
    props_stone.add_box((ux, uy, 0.05), (1.15, 1.15, 0.10))
    props_stone.add_box((ux, uy, 1.02), (0.70, 0.70, 0.10))
    urn_profile = [
        (0.16, 0.02), (0.24, 0.07), (0.30, 0.18), (0.38, 0.42), (0.43, 0.58),
        (0.37, 0.74), (0.24, 0.86), (0.21, 1.01), (0.30, 1.08), (0.27, 1.14),
    ]
    props_stone.add_lathe((ux, uy, 1.10), urn_profile, 24)
    for side in (-1, 1):
        brass.add_tube([
            (ux + side * 0.34, uy + 0.02, 1.60),
            (ux + side * 0.50, uy + 0.05, 1.74),
            (ux + side * 0.44, uy + 0.02, 1.94),
            (ux + side * 0.29, uy, 1.98),
        ], [0.035, 0.028, 0.022, 0.015], segments=6)
    # Right birdcage on a matching plinth.
    bx, by = 8.54, 6.42
    props_stone.add_box((bx, by, 0.50), (0.92, 0.92, 1.00))
    props_stone.add_box((bx, by, 0.05), (1.15, 1.15, 0.10))
    props_stone.add_box((bx, by, 1.02), (0.70, 0.70, 0.10))
    cage_base = Vector((bx, by, 1.14))
    brass.add_cylinder(cage_base, cage_base + Vector((0, 0, 0.13)), 0.52, 0.44, 20)
    brass.add_torus(cage_base + Vector((0, 0, 0.14)), (0, 0, 1), 0.43, 0.035, 24, 5)
    iron.add_torus(cage_base + Vector((0, 0, 0.11)), (0, 0, 1), 0.47, 0.018, 24, 4)
    for index in range(12):
        angle = 2 * math.pi * index / 12
        x0 = bx + math.cos(angle) * 0.44
        y0 = by + math.sin(angle) * 0.44
        x1 = bx + math.cos(angle) * 0.31
        y1 = by + math.sin(angle) * 0.31
        brass.add_tube([
            (x0, y0, 1.28), (x0 * 1.02 - bx * 0.02, y0 * 1.02 - by * 0.02, 1.78),
            (x1, y1, 2.28), (bx, by, 2.72),
        ], [0.017, 0.014, 0.011, 0.006], segments=4)
    for z in (1.48, 1.84, 2.20):
        r = 0.46 - (z - 1.14) * 0.55
        brass.add_torus((bx, by, z), (0, 0, 1), r, 0.018, 20, 4)
    brass.add_cone((bx, by, 2.71), (bx, by, 3.02), 0.09, 8)
    brass.add_ellipsoid((bx, by, 3.06), (0.08, 0.08, 0.10), 8, 4)
    # Small swing inside the cage.
    brass.add_tube([
        (bx - 0.18, by, 2.34), (bx - 0.10, by + 0.04, 2.10),
        (bx + 0.10, by - 0.03, 2.10), (bx + 0.20, by, 2.34),
    ], [0.010, 0.009, 0.009, 0.010], segments=4)


def build_vines_and_petals() -> None:
    vine = Builder("Vines", [MAT["Vine"], MAT["Velvet"]], uv_scales=[1.0, 1.0],
                   bevel=0.0, recalc_normals=False, tint=0.94)
    BUILDERS["Vines"] = vine
    rng = random.Random(1437)
    # Two climbing rose vines on the inner piers.
    for side in (-1, 1):
        x0 = side * 3.30
        y0 = -3.40
        points = []
        for i in range(52):
            t = i / 51
            angle = 1.2 + t * math.pi * 4.2
            radius = 0.36 + 0.08 * math.sin(t * 11.0)
            points.append((
                x0 + math.cos(angle) * radius * 0.9,
                y0 + math.sin(angle) * radius,
                1.0 + t * 4.9,
            ))
        vine.add_tube(points, [0.018 + 0.010 * (1 - i / len(points)) for i in range(len(points))],
                      segments=5, smooth=True)
        for i in range(5, len(points) - 2, 3):
            p = Vector(points[i])
            tangent = (Vector(points[i + 1]) - Vector(points[i - 1])).normalized()
            outward = Vector((side * 0.9, -0.3, 0.2)).normalized()
            normal = tangent.cross(outward).normalized()
            leaf_dir = (tangent * 0.4 + outward * 0.8).normalized()
            vine.add_leaf(p + outward * 0.04, leaf_dir, normal, 0.20, 0.12, 0)
            if i % 9 == 0:
                center = p + outward * 0.16
                for petal in range(5):
                    angle = 2 * math.pi * petal / 5
                    direction = (Vector((math.cos(angle), math.sin(angle), 0.3)) + outward * 0.2).normalized()
                    vine.add_petal(center, direction, outward, 0.16, 0.07, 1)
                vine.add_ellipsoid(center, (0.035, 0.035, 0.035), 6, 3, 1)
    # A few vine tendrils spilling over the left urn.
    ux, uy = -8.62, 6.42
    for side in (-1, 1):
        points = []
        for i in range(18):
            t = i / 17
            points.append((ux + side * (0.18 + t * 0.36), uy + 0.20 + math.sin(t * 6) * 0.12,
                           2.10 + t * 0.55))
        vine.add_tube(points, [0.012] * len(points), segments=4, smooth=True)
        for i in range(2, len(points), 3):
            p = Vector(points[i])
            vine.add_leaf(p, (side * 0.6, 0.4, 0.7), (0, 0, 1), 0.14, 0.08, 0)

    petals = builder("Fallen_Petals", MAT["Velvet"], uv_scale=1.0,
                     recalc_normals=False, tint=0.96, tint_warm=0.02)
    for _ in range(96):
        zone = rng.random()
        if zone < 0.45:
            x = rng.uniform(-7.2, 7.2)
            y = rng.uniform(-2.6, 3.6)
            z = STAGE_TOP + 0.016
        else:
            x = rng.uniform(-6.6, 6.6)
            y = rng.uniform(6.2, 13.2)
            z = 0.018
        angle = rng.uniform(0, math.pi * 2)
        direction = (math.cos(angle), math.sin(angle), 0.0)
        petals.add_petal((x, y, z), direction, (0, 0, 1), rng.uniform(0.055, 0.12),
                         rng.uniform(0.028, 0.052))


def build_contact_shadows() -> None:
    shadows = builder("ContactShadows", MAT["ContactShadow"], uv_scale=1.0,
                      recalc_normals=False, tint=1.0)
    spots = [
        (SURVIVOR_XS[0], SURVIVOR_Y, STAGE_TOP + 0.018, 0.62, 0.50),
        (SURVIVOR_XS[1], SURVIVOR_Y, STAGE_TOP + 0.018, 0.62, 0.50),
        (SURVIVOR_XS[2], SURVIVOR_Y, STAGE_TOP + 0.018, 0.62, 0.50),
        (SURVIVOR_XS[3], SURVIVOR_Y, STAGE_TOP + 0.018, 0.62, 0.50),
        (HUNTER_X, HUNTER_Y, HUNTER_TOP + 0.021, 0.80, 0.64),
    ]
    for x, y, z, half_w, half_h in spots:
        p0 = (x - half_w, y - half_h, z)
        p1 = (x + half_w, y - half_h, z)
        p2 = (x + half_w, y + half_h, z)
        p3 = (x - half_w, y + half_h, z)
        shadows.add_quad(p0, p1, p2, p3,
                         uvs=[(0, 0), (1, 0), (1, 1), (0, 1)])


def finalize_all() -> list[bpy.types.Object]:
    objects = []
    for name, instance in BUILDERS.items():
        print(f"--- finalizing {name}", flush=True)
        obj = instance.finalize()
        if obj is not None:
            objects.append(obj)
    for obj in bpy.data.objects:
        if obj.type != "MESH":
            continue
        if obj.name == "Stage_Medallion":
            apply_uv_bbox(obj, 0, 1)
        elif obj.name == "Clock_Face":
            apply_uv_bbox(obj, 0, 2)
        elif obj.name == "Window_Rose":
            apply_uv_bbox(obj, 0, 2)
        elif obj.name == "Ground_Marble":
            apply_uv_bbox(obj, 0, 1)
    return objects


def build_markers() -> None:
    for index, x in enumerate(SURVIVOR_XS):
        add_marker(f"_SURVIVOR_{index + 1}", (x, SURVIVOR_Y, STAGE_TOP),
                   Quaternion((0, 0, 1), 0.0))
    add_marker("_HUNTER", (HUNTER_X, HUNTER_Y, HUNTER_TOP),
               Quaternion((0, 0, 1), math.radians(12.0)))
    direction = CAMERA_TARGET - CAMERA_POS
    add_marker("_CAMERA_INITIAL", CAMERA_POS, direction.to_track_quat("Y", "Z"))
    add_marker("_CAMERA_TARGET", CAMERA_TARGET)


def build_everything() -> None:
    setup_scene()
    setup_materials()
    apply_viewport_appearance()
    build_ground_and_stage()
    build_back_wall()
    build_columns()
    build_side_walls_and_ceiling()
    build_chandelier()
    build_candelabras()
    build_curtains()
    build_carpet()
    build_banners()
    build_throne()
    build_clock()
    build_portraits()
    build_birdcage_and_urns()
    build_vines_and_petals()
    build_ravens()
    build_contact_shadows()
    build_candles()
    finalize_all()
    build_markers()


def assign_ao_uvs(objects: list[bpy.types.Object]) -> None:
    columns = max(1, math.ceil(math.sqrt(len(objects))))
    if columns * columns < len(objects):
        columns += 1
    cell = 1.0 / columns
    padding = cell * 0.035
    for index, obj in enumerate(objects):
        if obj.type != "MESH" or not obj.data.polygons:
            continue
        if obj.name == "ContactShadows":
            continue
        mesh = obj.data
        uv_layer = mesh.uv_layers.get("UVMapAO") or mesh.uv_layers.new(name="UVMapAO")
        mesh.uv_layers.active = uv_layer
        uv_layer.active_render = True
        deselect_all()
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        bpy.ops.object.mode_set(mode="EDIT")
        bpy.ops.mesh.select_all(action="SELECT")
        try:
            bpy.ops.uv.smart_project(angle_limit=math.radians(66.0), island_margin=0.006,
                                     area_weight=0.0, correct_aspect=True, scale_to_bounds=False)
        finally:
            bpy.ops.object.mode_set(mode="OBJECT")
        # Mesh data references are invalidated by the edit-mode operator; get a
        # fresh RNA pointer before touching the UV loops.
        mesh = obj.data
        uv_layer = mesh.uv_layers.get("UVMapAO")
        if uv_layer is None:
            continue
        cx = index % columns
        cy = index // columns
        u0 = cx * cell + padding
        v0 = cy * cell + padding
        usable = cell - padding * 2
        for loop in uv_layer.data:
            loop.uv = (u0 + loop.uv.x * usable, v0 + loop.uv.y * usable)
        print(f"AO UV {index + 1:02d}/{len(objects):02d}: {obj.name}")


def bake_ao(samples: int, skip: bool) -> Path | None:
    if AO_IMAGE is None:
        return None
    objects = [obj for obj in EXPORT_OBJECTS if obj.type == "MESH" and obj.name != "ContactShadows"]
    assign_ao_uvs(objects)
    bpy.context.scene.render.engine = "CYCLES"
    bpy.context.scene.cycles.device = "CPU"
    bpy.context.scene.cycles.samples = samples
    bpy.context.scene.cycles.use_denoising = True
    try:
        bpy.context.scene.world.light_settings.distance = 2.4
        bpy.context.scene.world.light_settings.use_ambient_occlusion = True
    except Exception:
        pass
    if skip:
        # A neutral atlas is still valid for quick geometry previews.
        AO_IMAGE.generated_color = (0.82, 0.82, 0.82, 1.0)
        for obj in objects:
            base = obj.data.uv_layers.get("UVMap")
            if base:
                obj.data.uv_layers.active = base
                base.active_render = True
        return None
    bpy.ops.object.mode_set(mode="OBJECT")
    deselect_all()
    for obj in objects:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = objects[0]
    for material in bpy.data.materials:
        if not material.use_nodes:
            continue
        node = material.node_tree.nodes.get("AO_BAKE")
        if node is not None:
            material.node_tree.nodes.active = node
    print(f"Baking AO for {len(objects)} objects into a 2048 atlas...")
    bpy.ops.object.bake(type="AO", target="IMAGE_TEXTURES", use_clear=True, margin=8,
                        uv_layer="UVMapAO")
    path = TEXTURE_DIR / "T_BakedAO_2048.png"
    AO_IMAGE.filepath_raw = str(path)
    AO_IMAGE.file_format = "PNG"
    AO_IMAGE.save()
    for obj in objects:
        base = obj.data.uv_layers.get("UVMap")
        if base:
            obj.data.uv_layers.active = base
            base.active_render = True
    print(f"AO atlas written to {path}")
    return path


def create_preview_mannequin(location, yaw: float, height: float, name: str,
                             material: bpy.types.Material) -> list[bpy.types.Object]:
    """Temporary neutral stand-ins used only for framing previews."""
    objects = []
    base = Vector(location)
    rotation = Matrix.Rotation(yaw, 3, "Z")
    scale = height / 1.7

    def add_object(obj):
        if PREVIEW_COLLECTION is not None:
            PREVIEW_COLLECTION.objects.link(obj)
        else:
            bpy.context.scene.collection.objects.link(obj)
        obj.rotation_euler[2] = yaw
        objects.append(obj)

    # Head.
    bpy.ops.mesh.primitive_uv_sphere_add(segments=16, ring_count=8, radius=0.115 * scale,
                                         location=base + Vector((0, 0, 1.565 * scale)))
    head = bpy.context.object
    head.name = name + "_Head"
    head.data.materials.append(material)
    head.rotation_euler[2] = yaw
    if PREVIEW_COLLECTION:
        for col in list(head.users_collection):
            col.objects.unlink(head)
        PREVIEW_COLLECTION.objects.link(head)
    objects.append(head)
    # Neck / torso.
    bpy.ops.mesh.primitive_cone_add(vertices=12, radius1=0.16 * scale, radius2=0.25 * scale,
                                    depth=0.66 * scale, location=base + Vector((0, 0, 1.10 * scale)))
    torso = bpy.context.object
    torso.name = name + "_Torso"
    torso.data.materials.append(material)
    torso.rotation_euler[2] = yaw
    if PREVIEW_COLLECTION:
        for col in list(torso.users_collection):
            col.objects.unlink(torso)
        PREVIEW_COLLECTION.objects.link(torso)
    objects.append(torso)
    # Hips and legs.
    bpy.ops.mesh.primitive_cylinder_add(vertices=10, radius=0.15 * scale, depth=0.30 * scale,
                                        location=base + Vector((0, 0, 0.72 * scale)))
    hips = bpy.context.object
    hips.name = name + "_Hips"
    hips.data.materials.append(material)
    hips.rotation_euler[2] = yaw
    if PREVIEW_COLLECTION:
        for col in list(hips.users_collection):
            col.objects.unlink(hips)
        PREVIEW_COLLECTION.objects.link(hips)
    objects.append(hips)
    for side in (-1, 1):
        ox = side * 0.085 * scale
        bpy.ops.mesh.primitive_cylinder_add(vertices=8, radius=0.055 * scale,
                                            depth=0.66 * scale,
                                            location=base + Vector((ox, 0, 0.34 * scale)))
        leg = bpy.context.object
        leg.name = f"{name}_Leg{side}"
        leg.data.materials.append(material)
        leg.rotation_euler[2] = yaw
        if PREVIEW_COLLECTION:
            for col in list(leg.users_collection):
                col.objects.unlink(leg)
            PREVIEW_COLLECTION.objects.link(leg)
        objects.append(leg)
    # Arms.
    for side in (-1, 1):
        ox = side * 0.27 * scale
        bpy.ops.mesh.primitive_cylinder_add(vertices=8, radius=0.045 * scale,
                                            depth=0.64 * scale,
                                            location=base + Vector((ox, 0, 1.08 * scale)))
        arm = bpy.context.object
        arm.name = f"{name}_Arm{side}"
        arm.data.materials.append(material)
        arm.rotation_euler[2] = yaw
        if PREVIEW_COLLECTION:
            for col in list(arm.users_collection):
                col.objects.unlink(arm)
            PREVIEW_COLLECTION.objects.link(arm)
        objects.append(arm)
    return objects


def create_preview_setup(args) -> list[bpy.types.Object]:
    scene = bpy.context.scene
    camera_data = bpy.data.cameras.new("PreviewCamera")
    camera_data.sensor_fit = "HORIZONTAL"
    camera_data.angle = math.radians(60.0)
    camera = bpy.data.objects.new("PreviewCamera", camera_data)
    camera.location = CAMERA_POS
    camera.rotation_euler = (CAMERA_TARGET - CAMERA_POS).to_track_quat("-Z", "Y").to_euler()
    PREVIEW_COLLECTION.objects.link(camera)
    scene.camera = camera

    def area_light(name, location, target, energy, size, color, shape="SQUARE"):
        data = bpy.data.lights.new(name, "AREA")
        data.energy = energy
        data.shape = shape
        data.size = size
        data.color = color
        obj = bpy.data.objects.new(name, data)
        obj.location = location
        obj.rotation_euler = (Vector(target) - Vector(location)).to_track_quat("-Z", "Y").to_euler()
        PREVIEW_COLLECTION.objects.link(obj)
        return obj

    area_light("Key_Warm", (-6.2, 8.5, 7.0), (0.0, 0.0, 1.8), 2050.0, 3.6,
               (1.0, 0.73, 0.46))
    area_light("Fill_Cool", (7.2, 7.8, 5.2), (0.0, 0.0, 1.7), 520.0, 6.5,
               (0.45, 0.64, 0.96))
    area_light("Window_Rim", (2.5, -3.7, 4.8), (0.0, 0.0, 1.4), 620.0, 3.2,
               (0.34, 0.58, 0.92))
    area_light("Architecture_Wash", (0.0, 4.0, 6.8), (0.0, -4.4, 4.0), 260.0, 7.0,
               (0.58, 0.68, 0.86))
    area_light("Stage_Bounce", (0.0, 5.8, 0.3), (0.0, 0.0, 1.0), 150.0, 4.0,
               (0.95, 0.48, 0.28))
    # Warm practical under the chandelier.
    point_data = bpy.data.lights.new("Chandelier_Glow", "POINT")
    point_data.energy = 260.0
    point_data.color = (1.0, 0.64, 0.32)
    point_data.shadow_soft_size = 0.55
    point = bpy.data.objects.new("Chandelier_Glow", point_data)
    point.location = (0.0, 0.35, 5.65)
    PREVIEW_COLLECTION.objects.link(point)
    # A shaped warm pool gives the floor and characters a clear stage focus.
    spot_data = bpy.data.lights.new("Stage_Pool", "SPOT")
    spot_data.energy = 2300.0
    spot_data.color = (1.0, 0.64, 0.34)
    spot_data.spot_size = math.radians(58.0)
    spot_data.spot_blend = 0.62
    spot_data.shadow_soft_size = 1.2
    spot = bpy.data.objects.new("Stage_Pool", spot_data)
    spot.location = (0.3, 6.2, 8.6)
    spot.rotation_euler = (Vector((0.6, 0.2, 0.9)) - spot.location).to_track_quat("-Z", "Y").to_euler()
    PREVIEW_COLLECTION.objects.link(spot)
    # Cold back edge separating the cast from the architecture.
    rim_data = bpy.data.lights.new("Rim_Back", "SPOT")
    rim_data.energy = 1450.0
    rim_data.color = (0.33, 0.54, 0.92)
    rim_data.spot_size = math.radians(76.0)
    rim_data.spot_blend = 0.75
    rim_data.shadow_soft_size = 0.6
    rim = bpy.data.objects.new("Rim_Back", rim_data)
    rim.location = (0.4, -4.0, 6.2)
    rim.rotation_euler = (Vector((0.6, 0.4, 1.6)) - rim.location).to_track_quat("-Z", "Y").to_euler()
    PREVIEW_COLLECTION.objects.link(rim)
    # Hunter dais practical.
    dais_data = bpy.data.lights.new("Hunter_Glow", "POINT")
    dais_data.energy = 120.0
    dais_data.color = (1.0, 0.55, 0.28)
    dais_data.shadow_soft_size = 0.35
    dais = bpy.data.objects.new("Hunter_Glow", dais_data)
    dais.location = (HUNTER_X, 1.2, 2.3)
    PREVIEW_COLLECTION.objects.link(dais)

    # Preview-only material for the neutral mannequins.
    mannequin_material = bpy.data.materials.new("Preview_Mannequin")
    mannequin_material.use_nodes = True
    bsdf = mannequin_material.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (0.018, 0.022, 0.030, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.84
    mannequin_objects = []
    if args.mannequins:
        for index, x in enumerate(SURVIVOR_XS):
            mannequin_objects.extend(create_preview_mannequin(
                (x, SURVIVOR_Y, STAGE_TOP), 0.0, 1.7, f"Preview_Survivor_{index + 1}",
                mannequin_material))
        mannequin_objects.extend(create_preview_mannequin(
            (HUNTER_X, HUNTER_Y, HUNTER_TOP), math.radians(12.0), 2.35, "Preview_Hunter",
            mannequin_material))

    # Gentle bloom on the practicals and glass.
    scene.use_nodes = True
    tree = scene.node_tree
    tree.nodes.clear()
    render_layers = tree.nodes.new("CompositorNodeRLayers")
    glare = tree.nodes.new("CompositorNodeGlare")
    glare.glare_type = "FOG_GLOW"
    glare.quality = "HIGH"
    glare.threshold = 1.15
    glare.size = 7
    glare.mix = -0.78
    composite = tree.nodes.new("CompositorNodeComposite")
    tree.links.new(render_layers.outputs["Image"], glare.inputs["Image"])
    tree.links.new(glare.outputs["Image"], composite.inputs["Image"])
    return mannequin_objects


def render_previews(args) -> list[Path]:
    scene = bpy.context.scene
    outputs = []
    cameras = []
    # Main camera matches the exported _CAMERA_INITIAL composition.
    cameras.append(("preview_wide", scene.camera))
    architecture_data = bpy.data.cameras.new("Preview_Architecture_Camera")
    architecture_data.sensor_fit = "HORIZONTAL"
    architecture_data.angle = math.radians(48.0)
    architecture = bpy.data.objects.new("Preview_Architecture_Camera", architecture_data)
    architecture.location = (0.4, 7.4, 3.7)
    architecture.rotation_euler = (Vector((0.2, -4.1, 4.0)) - architecture.location).to_track_quat("-Z", "Y").to_euler()
    PREVIEW_COLLECTION.objects.link(architecture)
    cameras.append(("preview_architecture", architecture))
    detail_data = bpy.data.cameras.new("Preview_Detail_Camera")
    detail_data.sensor_fit = "HORIZONTAL"
    detail_data.angle = math.radians(46.0)
    detail = bpy.data.objects.new("Preview_Detail_Camera", detail_data)
    detail.location = (2.9, 6.9, 2.65)
    detail.rotation_euler = (Vector((4.4, -0.2, 1.55)) - detail.location).to_track_quat("-Z", "Y").to_euler()
    PREVIEW_COLLECTION.objects.link(detail)
    cameras.append(("preview_hunter", detail))
    three_data = bpy.data.cameras.new("Preview_ThreeQuarter_Camera")
    three_data.sensor_fit = "HORIZONTAL"
    three_data.angle = math.radians(54.0)
    three = bpy.data.objects.new("Preview_ThreeQuarter_Camera", three_data)
    three.location = (-5.8, 7.2, 3.0)
    three.rotation_euler = (Vector((0.5, -0.6, 1.5)) - three.location).to_track_quat("-Z", "Y").to_euler()
    PREVIEW_COLLECTION.objects.link(three)
    cameras.append(("preview_threequarter", three))

    if args.render == "quick":
        scene.render.resolution_x = 960
        scene.render.resolution_y = 540
        scene.cycles.samples = 24
        scene.cycles.use_denoising = True
        cameras = cameras[:2]
    else:
        scene.render.resolution_x = 1600
        scene.render.resolution_y = 900
        scene.cycles.samples = 72
        scene.cycles.use_denoising = True
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    for name, camera in cameras:
        scene.camera = camera
        path = PREVIEW_DIR / f"{name}.png"
        scene.render.filepath = str(path)
        print(f"Rendering {name} -> {path}")
        bpy.ops.render.render(write_still=True)
        outputs.append(path)
    scene.camera = cameras[0][1]
    return outputs


def export_glb() -> Path:
    out_path = OUT_DIR / "scene.glb"
    bpy.ops.object.mode_set(mode="OBJECT")
    deselect_all()
    selected = 0
    for obj in EXPORT_OBJECTS + MARKERS:
        if obj.name not in bpy.context.view_layer.objects:
            continue
        obj.select_set(True)
        selected += 1
    bpy.context.view_layer.objects.active = EXPORT_OBJECTS[0]
    bpy.ops.export_scene.gltf(
        filepath=str(out_path),
        export_format="GLB",
        use_selection=True,
        export_apply=False,
        export_yup=True,
        export_texcoords=True,
        export_normals=True,
        export_tangents=True,
        export_materials="EXPORT",
        export_image_format="AUTO",
        export_image_quality=93,
        export_vertex_color="ACTIVE",
        export_all_vertex_colors=False,
        export_active_vertex_color_when_no_material=False,
        export_cameras=False,
        export_lights=False,
        export_animations=False,
        export_skins=False,
        export_morph=False,
        export_extras=True,
        export_draco_mesh_compression_enable=True,
        export_draco_mesh_compression_level=6,
        export_draco_position_quantization=14,
        export_draco_normal_quantization=10,
        export_draco_texcoord_quantization=12,
        export_draco_color_quantization=10,
    )
    print(f"Exported {selected} nodes to {out_path}")
    return out_path


def measure_scene() -> dict:
    triangles = 0
    vertices = 0
    object_count = 0
    used_materials = set()
    for obj in EXPORT_OBJECTS:
        if obj.type != "MESH":
            continue
        object_count += 1
        vertices += len(obj.data.vertices)
        for polygon in obj.data.polygons:
            triangles += max(0, len(polygon.vertices) - 2)
        for material in obj.data.materials:
            if material:
                used_materials.add(material.name)
    return {
        "meshObjects": object_count,
        "vertices": vertices,
        "triangles": triangles,
        "materials": sorted(used_materials),
        "materialCount": len(used_materials),
        "markers": [marker.name for marker in MARKERS],
    }


def save_stage(args, stats: dict, glb_path: Path | None, previews: list[Path]) -> None:
    # Pack external textures so scene.blend remains portable.
    try:
        bpy.ops.file.pack_all()
    except Exception as exc:
        print(f"WARNING: texture packing failed: {exc}")
    bpy.context.scene.render.filepath = ""
    blend_path = OUT_DIR / "scene.blend"
    bpy.ops.wm.save_as_mainfile(filepath=str(blend_path), compress=True)
    glb_size = glb_path.stat().st_size if glb_path and glb_path.exists() else 0
    stats.update({
        "blendFile": str(blend_path),
        "blendBytes": blend_path.stat().st_size if blend_path.exists() else 0,
        "glbFile": str(glb_path) if glb_path else None,
        "glbBytes": glb_size,
        "glbMiB": round(glb_size / (1024 * 1024), 3),
        "previews": [str(path) for path in previews],
        "cameraInitial": list(CAMERA_POS),
        "cameraTarget": list(CAMERA_TARGET),
        "survivorAnchors": [list(v) for v in zip(SURVIVOR_XS, [SURVIVOR_Y] * 4, [STAGE_TOP] * 4)],
        "hunterAnchor": [HUNTER_X, HUNTER_Y, HUNTER_TOP],
    })
    with (OUT_DIR / "stage_stats.json").open("w", encoding="utf-8") as handle:
        json.dump(stats, handle, indent=2)
    with (PREVIEW_DIR / "stage_stats.json").open("w", encoding="utf-8") as handle:
        json.dump(stats, handle, indent=2)
    print(json.dumps(stats, indent=2))


def main() -> None:
    global TEXTURE_DIR, OUT_DIR, PREVIEW_DIR
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []
    parser = argparse.ArgumentParser()
    parser.add_argument("--textures", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--preview", required=True)
    parser.add_argument("--render", choices=("none", "quick", "final"), default="quick")
    parser.add_argument("--skip-bake", action="store_true")
    parser.add_argument("--skip-export", action="store_true")
    parser.add_argument("--mannequins", action="store_true", default=True)
    parser.add_argument("--no-mannequins", dest="mannequins", action="store_false")
    parser.add_argument("--bake-samples", type=int, default=32)
    args = parser.parse_args(argv)
    TEXTURE_DIR = Path(args.textures).resolve()
    OUT_DIR = Path(args.out).resolve()
    PREVIEW_DIR = Path(args.preview).resolve()
    ensure_dir(OUT_DIR)
    ensure_dir(PREVIEW_DIR)
    build_everything()
    bake_ao(args.bake_samples, args.skip_bake)
    mannequins = create_preview_setup(args)
    exports = export_glb() if not args.skip_export else None
    previews = render_previews(args) if args.render != "none" else []
    for obj in mannequins:
        bpy.data.objects.remove(obj, do_unlink=True)
    bpy.context.scene.camera = bpy.data.objects.get("PreviewCamera")
    stats = measure_scene()
    stats["aoBaked"] = not args.skip_bake
    save_stage(args, stats, exports, previews)


if __name__ == "__main__":
    main()
