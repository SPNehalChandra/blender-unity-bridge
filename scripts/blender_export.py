"""Blender side of blender-unity-bridge.

Reads a scene, works out what every object should become in Unity, and writes
    <project>/Assets/Models/Exported/<bundle>.fbx          geometry only
    <project>/Assets/Models/Exported/<bundle>.bridge.json  everything else
The Unity side (unity/BridgeBuilder.cs) turns those two files into prefabs.

The user's objects are never edited, renamed or deleted: geometry is copied into
a temporary scene, exported from there, and the temporary data is removed.

Through Blender MCP:
    import runpy; bridge = runpy.run_path(r".../scripts/blender_export.py")
    bridge["plan"](collection="Warehouse")                       # writes nothing
    bridge["export"](r"D:/MyGame", "Warehouse", collection="Warehouse")

Headless:
    blender -b level.blend --python blender_export.py -- \
        --project D:/MyGame --name Warehouse [--collection X | --root X] [--plan]
"""
import argparse
import hashlib
import json
import os
import re
import shutil
import sys
import uuid

import bmesh
import bpy
from mathutils import Matrix

VERSION = 1
HERE = os.path.dirname(os.path.abspath(__file__))
BUILDER_SOURCE = os.path.join(HERE, "..", "unity", "BridgeBuilder.cs")
BUILDER_TARGET = "Assets/Editor/BlenderUnityBridge/BridgeBuilder.cs"

# Longest first, so "_col_only" is never mistaken for "_col" and so on.
SUFFIXES = ("subprefab", "col_only", "noexport", "boxcol", "spawn", "trig",
            "lod0", "lod1", "lod2", "lod3", "rig", "col")
COLLIDERS = ("box", "sphere", "convex", "mesh", "none")
PROPERTIES = ("unity_tag", "unity_layer", "unity_static", "unity_mass", "unity_kinematic",
              "unity_script", "unity_collider", "unity_prefab")
GEOMETRY = ("MESH", "CURVE", "SURFACE", "FONT", "META")

# Blender (right-handed, Z up) to Unity (left-handed, Y up), as Unity's FBX importer does it.
TO_UNITY = Matrix(((-1, 0, 0, 0), (0, 0, 1, 0), (0, -1, 0, 0), (0, 0, 0, 1)))
TO_BLENDER = TO_UNITY.inverted()


def parse_name(name):
    """'Crate_rig.001' -> ('Crate', ['rig'], '.001'). Blender's duplicate number is ignored."""
    duplicate = re.search(r"\.\d{3,}$", name)
    number = duplicate.group(0) if duplicate else ""
    base = name[:len(name) - len(number)]
    found = []
    while True:
        hit = next((s for s in SUFFIXES if base.lower().endswith("_" + s)), None)
        if not hit:
            return base, found, number
        found.append(hit)
        base = base[:-len(hit) - 1]


def _safe(name, limit=48):
    """ASCII name that fits Blender's limit and stays the same from export to export."""
    clean = re.sub(r"[^A-Za-z0-9_.-]", "_", name)
    if clean == name and len(name) <= limit:
        return name
    return clean[:limit - 9] + "_" + hashlib.sha1(name.encode()).hexdigest()[:8]


def _numbers(values):
    return [round(float(v), 6) + 0.0 for v in values]


def _rigid(obj):
    """World position and rotation without scale. Scale and shear go into the mesh instead."""
    location, rotation, _ = obj.matrix_world.decompose()
    return Matrix.Translation(location) @ rotation.to_matrix().to_4x4()


def _truth(value):
    if isinstance(value, str):
        return value.strip().lower() in ("1", "true", "yes", "on")
    return bool(value)


class _Reader:
    def __init__(self, name, collection, root, selected, prefab_dir):
        self.name = name
        self.prefab_dir = prefab_dir.rstrip("/")
        self.warnings = []
        self.errors = []
        self.skipped = []
        self.meshes = {}      # mesh name -> temporary mesh datablock
        self.mesh_info = {}   # mesh name -> (used slots, bounds, closed volume)
        self.materials = {}
        self.depsgraph = bpy.context.evaluated_depsgraph_get()
        self.root = None
        self.scope = self._find_scope(collection, root, selected)

    def warn(self, obj, text):
        self.warnings.append(f"{obj.name}: {text}" if obj else text)

    # ---- which objects -------------------------------------------------

    def _find_scope(self, collection, root, selected):
        if sum(bool(x) for x in (collection, root, selected)) > 1:
            raise ValueError("Use only one of collection, root or selected.")
        if root:
            self.root = bpy.data.objects.get(root)
            if not self.root:
                raise ValueError(f"No object named '{root}'.")
            objects = [self.root, *self.root.children_recursive]
        elif collection:
            source = bpy.data.collections.get(collection)
            if not source:
                raise ValueError(f"No collection named '{collection}'.")
            objects = list(source.all_objects)
        elif selected:
            objects = list(bpy.context.selected_objects)
        else:
            objects = list(bpy.context.scene.objects)

        in_layer = set(bpy.context.view_layer.objects)
        keep = []
        for obj in objects:
            chain = [obj]
            while chain[-1].parent:
                chain.append(chain[-1].parent)
            if any("noexport" in parse_name(o.name)[1] for o in chain):
                self.skipped.append(obj.name)
            elif obj.type not in GEOMETRY and obj.type != "EMPTY":
                self.skipped.append(obj.name)
                if obj.type == "ARMATURE":
                    self.warn(obj, "armatures are not supported; skinned meshes export as static.")
            elif obj not in in_layer or obj.hide_viewport:
                self.skipped.append(obj.name)
                self.warn(obj, "disabled in this view layer, so it was skipped.")
            else:
                keep.append(obj)
                if obj.type == "EMPTY" and obj.instance_type == "COLLECTION":
                    self.warn(obj, "collection instances are not expanded; make it real or use unity_prefab.")
        return sorted(keep, key=lambda o: o.name)

    # ---- geometry ------------------------------------------------------

    def mesh_for(self, obj):
        if obj.type not in GEOMETRY:
            return ""
        residual = _rigid(obj).inverted() @ obj.matrix_world
        stamp = ",".join(f"{v:.5f}" for row in residual for v in row)
        shared = obj.type == "MESH" and not obj.modifiers and not obj.data.shape_keys
        identity = ",".join(f"{v:.5f}" for row in Matrix.Identity(4) for v in row)
        label = ("M_" + obj.data.name) if shared else ("O_" + obj.name)
        if stamp.replace("-0.00000", "0.00000") != identity:
            label += "_" + hashlib.sha1(stamp.encode()).hexdigest()[:6]
        key = _safe(label)
        if key in self.mesh_info:
            return key if self.mesh_info[key] else ""

        if obj.mode == "EDIT":
            obj.update_from_editmode()
        mesh = bpy.data.meshes.new_from_object(
            obj.evaluated_get(self.depsgraph), preserve_all_data_layers=True, depsgraph=self.depsgraph)
        if not mesh.polygons:
            bpy.data.meshes.remove(mesh)
            self.mesh_info[key] = None
            self.warn(obj, "has no faces, so it gets no mesh or collider.")
            return ""
        mesh.transform(residual)
        if residual.determinant() < 0:
            mesh.flip_normals()

        # Unity drops unused slots and numbers the rest by which face uses them first. Do the
        # same here, or materials end up on the wrong faces.
        used = list(dict.fromkeys(p.material_index for p in mesh.polygons))
        remap = {old: new for new, old in enumerate(used)}
        indices = [remap[p.material_index] for p in mesh.polygons]
        mesh.materials.clear()
        for slot in range(len(used)):
            mesh.materials.append(self._slot_material(slot))
        mesh.polygons.foreach_set("material_index", indices)
        mesh.update()

        points = [TO_UNITY @ v.co for v in mesh.vertices]
        low = [min(p[i] for p in points) for i in range(3)]
        high = [max(p[i] for p in points) for i in range(3)]
        bm = bmesh.new()
        bm.from_mesh(mesh)
        closed = all(e.is_manifold for e in bm.edges)
        volume = bm.calc_volume(signed=True) if closed else None
        bm.free()
        mesh.name = key
        self.meshes[key] = mesh
        self.mesh_info[key] = (used, low, high, volume)
        return key

    def _slot_material(self, slot):
        name = f"bridge_slot_{slot}"
        self._slots = getattr(self, "_slots", {})
        if slot not in self._slots:
            self._slots[slot] = bpy.data.materials.new(name)
        return self._slots[slot]

    def materials_for(self, obj, mesh):
        names = []
        for index in self.mesh_info[mesh][0]:
            material = obj.material_slots[index].material if index < len(obj.material_slots) else None
            names.append(material.name if material else "")
            if material and material.name not in self.materials:
                self.materials[material.name] = self._describe_material(material)
        return names

    def _describe_material(self, material):
        color, metallic, roughness = tuple(material.diffuse_color), material.metallic, material.roughness
        tree = material.node_tree
        shader = next((n for n in tree.nodes if n.type == "BSDF_PRINCIPLED"), None) if tree else None
        if shader:
            color = tuple(shader.inputs["Base Color"].default_value)
            metallic = shader.inputs["Metallic"].default_value
            roughness = shader.inputs["Roughness"].default_value
            if any(shader.inputs[k].is_linked for k in ("Base Color", "Metallic", "Roughness", "Normal")):
                self.warn(None, f"Material '{material.name}' uses textures or nodes. Only flat values are "
                                "sent, so make a Unity material with the same name.")
        return {"name": material.name, "color": _numbers(color),
                "metallic": round(metallic, 4), "smoothness": round(1 - roughness, 4)}

    # ---- meaning -------------------------------------------------------

    def describe(self, obj, frame, parent_id):
        _, suffixes, _ = parse_name(obj.name)
        props = {k: obj[k] for k in obj.keys() if k.startswith("unity_")}
        for key in props:
            if key not in PROPERTIES:
                self.warn(obj, f"unknown property '{key}' was ignored.")

        local = TO_UNITY @ (frame.inverted() @ _rigid(obj)) @ TO_BLENDER
        rotation = local.to_quaternion()
        if rotation.w < 0:
            rotation.negate()
        node = {
            "id": obj.name, "name": obj.name, "parent": parent_id,
            "position": _numbers(local.to_translation()),
            "rotation": _numbers((rotation.x, rotation.y, rotation.z, rotation.w)),
            "mesh": "", "render": False, "materials": [], "center": [0, 0, 0], "size": [0, 0, 0],
            "collider": "", "trigger": False, "body": False, "mass": 1.0, "kinematic": False,
            "tag": "", "layer": "", "isStatic": False, "scripts": [], "prefab": "", "lods": [],
        }
        node["tag"] = str(props.get("unity_tag", "SpawnPoint" if "spawn" in suffixes else "")).strip()
        node["layer"] = str(props.get("unity_layer", "")).strip()
        node["isStatic"] = _truth(props.get("unity_static", False))
        node["scripts"] = [s.strip() for s in str(props.get("unity_script", "")).split(",") if s.strip()]
        node["prefab"] = str(props.get("unity_prefab", "")).strip()
        if node["prefab"]:
            return node

        mesh = self.mesh_for(obj)
        kinds = [s for s in suffixes if s in ("col", "col_only", "boxcol", "rig", "trig")]
        if len(kinds) > 1:
            self.warn(obj, f"has several collider suffixes; using _{kinds[0]}.")
        kind = kinds[0] if kinds else ""
        collider = {"col": "mesh", "col_only": "mesh", "boxcol": "box",
                    "rig": "convex", "trig": "convex"}.get(kind, "")
        override = str(props.get("unity_collider", "")).strip().lower()
        if override in COLLIDERS:
            collider = "" if override == "none" else override
        elif override:
            self.errors.append(f"{obj.name}: unity_collider '{override}' is not one of {', '.join(COLLIDERS)}.")

        node["body"] = kind == "rig"
        node["trigger"] = kind == "trig"
        node["kinematic"] = _truth(props.get("unity_kinematic", False))
        try:
            node["mass"] = round(float(props.get("unity_mass", 1.0)), 6)
            if node["mass"] <= 0:
                raise ValueError
        except (TypeError, ValueError):
            self.errors.append(f"{obj.name}: unity_mass must be a number above 0.")
            node["mass"] = 1.0
        if not node["body"] and ("unity_mass" in props or "unity_kinematic" in props):
            self.warn(obj, "has physics properties but no _rig suffix, so they do nothing.")
        if node["body"] and node["isStatic"]:
            self.warn(obj, "is _rig, so unity_static was ignored.")
            node["isStatic"] = False
        if collider == "mesh" and (node["trigger"] or (node["body"] and not node["kinematic"])):
            self.warn(obj, "needs a convex collider here, so 'mesh' was changed to 'convex'.")
            collider = "convex"

        if mesh:
            _, low, high, volume = self.mesh_info[mesh]
            size = [h - l for l, h in zip(low, high)]
            node["mesh"] = mesh
            node["render"] = kind not in ("col_only", "boxcol", "trig")
            node["materials"] = self.materials_for(obj, mesh) if node["render"] else []
            node["center"] = _numbers((l + h) / 2 for l, h in zip(low, high))
            node["size"] = _numbers(size)
            node["collider"] = collider
            if volume is not None and volume < -1e-9:
                self.warn(obj, "faces point inwards; recalculate normals or it will look inside out.")
            if collider == "box" and volume is not None:
                filled = abs(volume) / max(size[0] * size[1] * size[2], 1e-12)
                if filled < 0.6:
                    self.warn(obj, f"fills only {filled:.0%} of its box collider. If its rotation was "
                                   "applied in Blender, the box cannot line up with it.")
            if collider == "convex" and min(size) < 1e-4:
                self.warn(obj, "is flat, which Unity cannot use as a convex collider. Give it thickness.")
        elif collider:
            self.warn(obj, "has a collider rule but no geometry.")
        return node

    # ---- hierarchy -----------------------------------------------------

    def build(self):
        objects = set(self.scope)
        children, tops = {}, []
        for obj in self.scope:
            parent = obj.parent
            while parent and parent not in objects:
                parent = parent.parent
            if parent and obj != self.root:
                children.setdefault(parent, []).append(obj)
            else:
                tops.append(obj)
        if not self.scope:
            raise ValueError("Nothing to export.")

        prefabs = []

        def visit(obj, frame, parent_id, nodes):
            node = self.describe(obj, frame, parent_id)
            nodes.append(node)
            below = children.get(obj, [])
            if node["prefab"]:
                if below:
                    self.warn(obj, "places an existing prefab, so its Blender children were skipped.")
                return
            if "subprefab" in parse_name(obj.name)[1] and parent_id:
                path = f"{self.prefab_dir}/SubPrefabs/{_safe(obj.name)}.prefab"
                inner = []
                self._as_root(obj, children, visit, inner)
                prefabs.append({"path": path, "nodes": inner})
                # The parent only places the nested prefab; its contents live in their own file.
                place = dict(self._blank(obj.name, parent_id), prefab=path,
                             position=node["position"], rotation=node["rotation"])
                nodes[-1] = place
                return
            for child in below:
                visit(child, _rigid(obj), obj.name, nodes)
            self._group_lods(nodes, obj.name, obj.type == "EMPTY")

        nodes = []
        if self.root:
            self._as_root(self.root, children, visit, nodes)
        else:
            nodes.append(self._blank(self.name, "", "__root__"))
            for obj in tops:
                visit(obj, Matrix.Identity(4), "__root__", nodes)
            self._group_lods(nodes, "__root__", False)
        prefabs.append({"path": f"{self.prefab_dir}/{self.name}.prefab", "nodes": nodes})
        return prefabs

    def _as_root(self, obj, children, visit, nodes):
        """Put obj at the origin as the top of its own prefab."""
        nodes.append(self.describe(obj, _rigid(obj), ""))
        for child in children.get(obj, []):
            visit(child, _rigid(obj), obj.name, nodes)
        self._group_lods(nodes, obj.name, obj.type == "EMPTY")

    @staticmethod
    def _blank(name, parent, node_id=None):
        return {"id": node_id or name, "name": name, "parent": parent, "position": [0, 0, 0],
                "rotation": [0, 0, 0, 1], "mesh": "", "render": False, "materials": [],
                "center": [0, 0, 0], "size": [0, 0, 0], "collider": "", "trigger": False, "body": False,
                "mass": 1.0, "kinematic": False, "tag": "", "layer": "", "isStatic": False,
                "scripts": [], "prefab": "", "lods": []}

    def _group_lods(self, nodes, parent_id, parent_is_empty):
        groups = {}
        for node in nodes:
            if node["parent"] != parent_id:
                continue
            base, suffixes, number = parse_name(node["id"])
            level = next((int(s[3]) for s in suffixes if s.startswith("lod")), None)
            if level is not None:
                groups.setdefault(base, []).append((level, number, node))
        split = {}
        for base, members in groups.items():
            levels = [m[0] for m in members]
            for level, number, node in members:
                # Two copies under one parent: keep .001 with .001.
                key = base if len(set(levels)) == len(levels) else base + number
                split.setdefault(key, []).append((level, node))
        for key, members in split.items():
            members.sort(key=lambda m: m[0])
            levels = [m[0] for m in members]
            if levels != list(range(len(levels))) or len(levels) < 2:
                self.warn(None, f"LOD group '{key}' has levels {levels}; expected 0, 1, 2... with no gaps.")
                if len(levels) < 2 or len(set(levels)) != len(levels):
                    continue
            ids = [m[1]["id"] for m in members]
            if parent_is_empty and len(split) == 1:
                next(n for n in nodes if n["id"] == parent_id)["lods"] = ids
                continue
            # Several LOD sets share this parent, so each gets its own group object.
            group = self._blank(key, parent_id, "__lod__" + parent_id + "/" + key)
            group["lods"] = ids
            first = min(nodes.index(m[1]) for m in members)
            nodes.insert(first, group)
            for _, node in members:
                node["parent"] = group["id"]

    def clean_up(self):
        for mesh in self.meshes.values():
            bpy.data.meshes.remove(mesh)
        for material in getattr(self, "_slots", {}).values():
            bpy.data.materials.remove(material)


def _write_fbx(path, meshes):
    """Every mesh goes out unparented at the origin; the manifest holds the hierarchy."""
    scene = bpy.data.scenes.new("bridge_export")
    objects = []
    try:
        for key, mesh in meshes.items():
            obj = bpy.data.objects.new(key, mesh)
            scene.collection.objects.link(obj)
            objects.append(obj)
        layer = scene.view_layers[0]
        layer.update()
        for obj in objects:
            obj.select_set(True, view_layer=layer)
        with bpy.context.temp_override(scene=scene, view_layer=layer, active_object=None,
                                       object=None, selected_objects=objects):
            bpy.ops.export_scene.fbx(
                filepath=path, use_selection=True, object_types={"MESH"}, axis_forward="-Z", axis_up="Y",
                apply_scale_options="FBX_SCALE_ALL", bake_space_transform=True, use_mesh_modifiers=False,
                mesh_smooth_type="FACE", bake_anim=False, path_mode="STRIP")
    finally:
        for obj in objects:
            bpy.data.objects.remove(obj)
        bpy.data.scenes.remove(scene)


def _summary(reader, prefabs):
    rows = []
    for prefab in prefabs:
        for n in prefab["nodes"]:
            does = [n["collider"] + (" trigger" if n["trigger"] else " collider")] if n["collider"] else []
            if n["body"]:
                does.append(f"rigidbody {n['mass']}kg" + (" kinematic" if n["kinematic"] else ""))
            if n["mesh"] and not n["render"]:
                does.append("invisible")
            does += [f"{k}={n[k]}" for k in ("tag", "layer", "prefab") if n[k]]
            if n["isStatic"]:
                does.append("static")
            if n["scripts"]:
                does.append("scripts=" + ",".join(n["scripts"]))
            if n["lods"]:
                does.append(f"{len(n['lods'])} LODs")
            rows.append({"prefab": prefab["path"], "object": n["name"], "becomes": "; ".join(does) or "plain"})
    return {"objects": rows, "skipped": reader.skipped,
            "warnings": list(dict.fromkeys(reader.warnings)), "errors": list(dict.fromkeys(reader.errors))}


def plan(name="Scene", collection=None, root=None, selected=False, prefab_dir="Assets/Prefabs"):
    """Say what an export would do, without writing anything."""
    reader = _Reader(name, collection, root, selected, prefab_dir)
    try:
        return _summary(reader, reader.build())
    finally:
        reader.clean_up()


def export(project, name, collection=None, root=None, selected=False, prefab_dir="Assets/Prefabs",
           model_dir="Assets/Models/Exported", install_builder=False, reset=False):
    """Export to a Unity project. reset=True discards edits made to the prefabs in Unity."""
    if not (os.path.isdir(os.path.join(project, "Assets"))
            and os.path.isdir(os.path.join(project, "ProjectSettings"))):
        raise ValueError(f"'{project}' is not a Unity project (no Assets and ProjectSettings folders).")
    if not re.fullmatch(r"[A-Za-z0-9_-]+", name):
        raise ValueError("Use only letters, digits, _ and - in the name.")
    target = os.path.join(project, BUILDER_TARGET)
    with open(BUILDER_SOURCE, encoding="utf-8") as f:
        wanted = f.read()
    current = None
    if os.path.exists(target):
        with open(target, encoding="utf-8") as f:
            current = f.read()
    if current != wanted:
        if not install_builder:
            raise RuntimeError(f"{BUILDER_TARGET} is missing or out of date in the Unity project. "
                               "Pass install_builder=True to install it.")
        os.makedirs(os.path.dirname(target), exist_ok=True)
        shutil.copyfile(BUILDER_SOURCE, target)

    reader = _Reader(name, collection, root, selected, prefab_dir)
    try:
        prefabs = reader.build()
        result = _summary(reader, prefabs)
        if reader.errors:
            result["exported"] = False
            return result
        folder = os.path.join(project, model_dir)
        os.makedirs(folder, exist_ok=True)
        fbx = f"{model_dir}/{name}.fbx" if reader.meshes else ""
        if fbx:
            partial = os.path.join(folder, name + ".fbx~")
            _write_fbx(partial, reader.meshes)
            os.replace(partial, os.path.join(project, fbx))
        manifest = {"version": VERSION, "bundle": name, "exportId": uuid.uuid4().hex, "reset": reset,
                    "fbx": fbx, "materials": list(reader.materials.values()), "prefabs": prefabs}
        # The manifest goes last: its arrival is what starts the Unity build.
        path = os.path.join(folder, name + ".bridge.json")
        with open(path + "~", "w", encoding="utf-8") as f:
            json.dump(manifest, f, indent=1, ensure_ascii=False)
        os.replace(path + "~", path)
    finally:
        reader.clean_up()
    result.update(exported=True, exportId=manifest["exportId"], manifest=path,
                  report=os.path.join(project, "Library", "BlenderUnityBridge", name + ".report.json"))
    return result


def _main(argv):
    parser = argparse.ArgumentParser(prog="blender_export.py")
    parser.add_argument("--project")
    parser.add_argument("--name", default="Scene")
    parser.add_argument("--collection")
    parser.add_argument("--root")
    parser.add_argument("--prefab-dir", default="Assets/Prefabs")
    parser.add_argument("--plan", action="store_true")
    parser.add_argument("--install-builder", action="store_true")
    parser.add_argument("--reset", action="store_true")
    a = parser.parse_args(argv)
    if a.plan:
        result = plan(a.name, a.collection, a.root, prefab_dir=a.prefab_dir)
    elif not a.project:
        parser.error("--project is required unless --plan is used")
    else:
        result = export(a.project, a.name, a.collection, a.root, prefab_dir=a.prefab_dir,
                        install_builder=a.install_builder, reset=a.reset)
    print(json.dumps(result, indent=1, ensure_ascii=False))
    if result["errors"]:
        sys.exit(1)


if __name__ == "__main__" and "--" in sys.argv:
    _main(sys.argv[sys.argv.index("--") + 1:])
