"""Render presentation previews from the delivered Blender scene.

Run with Blender:
    blender -b scene.blend --python render_previews.py -- \
        --preview <dir> --mode quick

Preview mannequins are temporary; they are not part of scene.blend or
scene.glb. They exist only to demonstrate scale and composition.
"""

from __future__ import annotations

import argparse
import math
import sys
from pathlib import Path

import bpy
from mathutils import Vector

sys.path.insert(0, str(Path(__file__).resolve().parent))
import build_stage as stage  # noqa: E402


def camera(name, location, target, horizontal_fov):
    collection = bpy.data.collections.get("PREVIEW")
    data = bpy.data.cameras.new(name)
    data.sensor_fit = "HORIZONTAL"
    data.angle = math.radians(horizontal_fov)
    obj = bpy.data.objects.get(name)
    if obj is None:
        obj = bpy.data.objects.new(name, data)
        collection.objects.link(obj)
    else:
        obj.data = data
    obj.location = location
    obj.rotation_euler = (Vector(target) - Vector(location)).to_track_quat("-Z", "Y").to_euler()
    return obj


def add_mannequins(stage_module):
    preview_collection = bpy.data.collections.get("PREVIEW")
    if preview_collection is None:
        return []
    stage_module.PREVIEW_COLLECTION = preview_collection
    material = bpy.data.materials.new("Preview_Mannequin")
    material.use_nodes = True
    bsdf = material.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (0.028, 0.034, 0.045, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.84
    created = []
    for index, x in enumerate(stage_module.SURVIVOR_XS):
        created.extend(stage_module.create_preview_mannequin(
            (x, stage_module.SURVIVOR_Y, stage_module.STAGE_TOP), 0.0, 1.7,
            f"Preview_Survivor_{index + 1}", material))
    created.extend(stage_module.create_preview_mannequin(
        (stage_module.HUNTER_X, stage_module.HUNTER_Y, stage_module.HUNTER_TOP),
        math.radians(12.0), 2.35, "Preview_Hunter", material))
    return created


def main():
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []
    parser = argparse.ArgumentParser()
    parser.add_argument("--preview", required=True)
    parser.add_argument("--mode", choices=("quick", "final"), default="quick")
    parser.add_argument("--exposure", type=float, default=0.28)
    parser.add_argument("--samples", type=int, default=None)
    parser.add_argument("--save", default=None,
                        help="Optionally save the editable blend after preview rendering")
    args = parser.parse_args(argv)
    preview_dir = Path(args.preview).resolve()
    preview_dir.mkdir(parents=True, exist_ok=True)
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.view_settings.exposure = args.exposure
    if args.mode == "quick":
        scene.render.resolution_x = 960
        scene.render.resolution_y = 540
        scene.cycles.samples = args.samples or 24
        views = ["wide", "architecture"]
    else:
        scene.render.resolution_x = 1600
        scene.render.resolution_y = 900
        scene.cycles.samples = args.samples or 64
        views = ["wide", "architecture", "threequarter", "hunter"]
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    scene.cycles.use_denoising = True
    created = add_mannequins(stage)
    wide = camera("PreviewCamera", stage.CAMERA_POS, stage.CAMERA_TARGET, 60.0)
    architecture = camera("Preview_Architecture_Camera", (0.4, 7.4, 3.7),
                          (0.2, -4.1, 4.0), 48.0)
    threequarter = camera("Preview_ThreeQuarter_Camera", (-5.8, 7.2, 3.0),
                          (0.5, -0.6, 1.5), 54.0)
    hunter = camera("Preview_Detail_Camera", (2.9, 6.9, 2.65),
                    (4.4, -0.2, 1.55), 46.0)
    cameras = {
        "wide": wide,
        "architecture": architecture,
        "threequarter": threequarter,
        "hunter": hunter,
    }
    for view in views:
        scene.camera = cameras[view]
        path = preview_dir / f"preview_{view}.png"
        scene.render.filepath = str(path)
        print(f"Rendering {view} -> {path}", flush=True)
        bpy.ops.render.render(write_still=True)
    for obj in created:
        bpy.data.objects.remove(obj, do_unlink=True)
    if args.save:
        scene.camera = wide
        scene.view_settings.exposure = args.exposure
        bpy.ops.wm.save_as_mainfile(filepath=str(Path(args.save).resolve()), compress=True)
        print(f"Saved preview-ready blend: {args.save}", flush=True)
    # Preview-only mannequins are removed before the optional save.
    print("preview render complete", flush=True)


if __name__ == "__main__":
    main()
