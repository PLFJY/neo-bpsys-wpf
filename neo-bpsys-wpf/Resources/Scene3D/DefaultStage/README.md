# Default Stage — The Mourning Theatre

`scene.glb` is the self-contained default 3D stage for neo-bpsys-wpf.
It contains five character anchors, `_CAMERA_INITIAL`, `_CAMERA_TARGET`,
baked AO, PBR materials and all texture data embedded in the GLB.

The editable Blender source and the procedural build scripts are in
`tools/Scene3DStage/`. See that directory's README for the layout table,
budgets, rebuild commands and licensing/attribution notes.

The stage is original work made for this repository. No third-party art
assets are included. The scene contains no character models; characters are
loaded by the application at runtime.

If `scene.blend` appears grey/white after opening, the viewport is in Solid
mode; switch to Material Preview (`Z` → `M`). The delivered file opens in
Material Preview automatically. The GLB embeds all base color, normal, AO and
emissive images and uses Draco compression, so use a viewer (or the built-in
Scene3D renderer) that supports `KHR_draco_mesh_compression`.
