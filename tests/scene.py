"""Builds an awkward scene, exports it, and records where every vertex should land in Unity.
Run by run_tests.py:  blender -b --python scene.py -- <project> <first|second|reset>"""
import json, math, os, runpy, sys
import bpy
from mathutils import Matrix

project, step = sys.argv[sys.argv.index("--") + 1:]
here = os.path.dirname(os.path.abspath(__file__))
bridge = runpy.run_path(os.path.join(here, "..", "scripts", "blender_export.py"))
bpy.ops.wm.read_factory_settings(use_empty=True)
link = bpy.context.scene.collection.objects.link
red, blue, unused = (bpy.data.materials.new(n) for n in ("M_Red", "M_Blue", "M_Unused"))
red.diffuse_color = (1, 0, 0, 1)


def wedge(name):
    """Asymmetric on every axis, so any mirrored or swapped axis shows up."""
    mesh = bpy.data.meshes.new(name)
    v = [(0, 0, 0), (3, 0, 0), (0, 2, 0), (0, 0, 1)]
    mesh.from_pydata(v, [], [(0, 2, 1), (0, 1, 3), (0, 3, 2), (1, 2, 3)])
    return mesh


def cube(name):
    mesh = bpy.data.meshes.new(name)
    v = [(x, y, z) for x in (-1, 1) for y in (-1, 1) for z in (-1, 1)]
    mesh.from_pydata(v, [], [(0, 1, 3, 2), (4, 6, 7, 5), (0, 4, 5, 1), (2, 3, 7, 6), (0, 2, 6, 4), (1, 5, 7, 3)])
    return mesh


def add(name, data=None, parent=None, loc=(0, 0, 0), rot=(0, 0, 0), scale=(1, 1, 1), **props):
    obj = bpy.data.objects.new(name, data)
    link(obj)
    obj.location, obj.rotation_euler, obj.scale = loc, [math.radians(r) for r in rot], scale
    obj.parent = parent
    for k, v in props.items():
        obj[k] = v
    return obj


crate = wedge("CrateMesh")
wall_at = (5, 1, 0) if step == "first" else (8, 1, 0)
add("Wall_boxcol", cube("Wall"), loc=wall_at, rot=(0, 0, 45), scale=(4, 0.2, 3), unity_static=1)
add("Crate_rig", crate, loc=(1, 2, 3), rot=(10, 20, 30), unity_mass=15.0)
add("Crate_rig.001", crate, loc=(4, 5, 6), unity_tag="Destructible")
if step == "first":
    add("Crate_rig.002", crate, loc=(-4, 0, 0), rot=(0, 40, 0), scale=(-1, 2, 1))
two = wedge("Two")
for m in (red, unused, blue):
    two.materials.append(m)
two.polygons.foreach_set("material_index", [2, 0, 0, 2])
add("Two_col", two, loc=(0, 9, 0), unity_layer="Nowhere")
skew = add("Skew", wedge("SkewMesh"), rot=(0, 0, 30), scale=(3, 1, 1))
add("SkewChild_col", wedge("SkewChildMesh"), parent=skew, loc=(1, 1, 1), rot=(0, 0, 45))
bevel = add("Bevel_col", cube("BevelMesh"), loc=(0, -5, 0))
bevel.modifiers.new("b", "BEVEL")
rock = add("Rock", loc=(7, 7, 0))
for i in range(3):
    add(f"Rock_lod{i}", wedge(f"R{i}"), parent=rock, scale=(1, 1, 1 + i))
for i in range(2):
    add(f"Tree_lod{i}", wedge(f"T{i}"), loc=(20, 0, 0))
add("Gate_trig", cube("Gate"), loc=(0, 0, 9))
add("Start_spawn", loc=(1, 1, 0), rot=(0, 0, 90))
door = add("Door_subprefab", loc=(3, 3, 0), rot=(0, 0, 60))
add("Panel_rig", wedge("PanelMesh"), parent=door, loc=(1, 0, 0), unity_kinematic=True, unity_script="DoorHinge")
add("Chest_rig", cube("ChestMesh"), loc=(0, 0, -5), unity_collider="box", unity_script="LootChest")
add("Cutter_noexport", cube("Cut"))
if step != "first":
    add("Fresh_col", wedge("FreshMesh"), loc=(-9, 0, 0))
bpy.context.view_layer.update()


def snapshot():
    return {o.name: ([list(r) for r in o.matrix_world], o.data and [list(v.co) for v in o.data.vertices],
                     [s.material and s.material.name for s in o.material_slots])
            for o in bpy.data.objects}, [len(getattr(bpy.data, k)) for k in ("objects", "meshes", "materials", "scenes")]


truth = {}
graph = bpy.context.evaluated_depsgraph_get()
for obj in bpy.data.objects:
    if obj.type == "MESH" and "noexport" not in obj.name:
        points = [obj.matrix_world @ v.co for v in obj.evaluated_get(graph).data.vertices]
        truth[obj.name] = [c for p in points for c in (-p.x, p.z, -p.y)]
before = snapshot()
bridge["plan"](name="Test")
result = bridge["export"](project, "Test", install_builder=True, reset=step == "reset")
assert snapshot() == before, "the export changed the user's scene"
assert result["exported"], result
assert result["skipped"] == ["Cutter_noexport"], result["skipped"]
with open(os.path.join(project, "truth.json"), "w") as f:
    json.dump({"objects": [{"name": k, "points": v} for k, v in truth.items()]}, f)
print("SCENE OK", json.dumps(result["warnings"], indent=1))
