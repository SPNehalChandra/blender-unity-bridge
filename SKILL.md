---
name: blender-unity-bridge
description: Turns Blender scenes into gameplay-ready Unity prefabs with colliders, rigidbodies, triggers, LOD groups, materials, tags, layers, nested prefabs and scripts. Works out what each object is for, shows a plan, then exports and builds with tested scripts. Re-exports keep edits made in Unity. Use when the user wants to send, export, sync or update a Blender scene, level, kit or prop in Unity, or to tag a Blender scene for Unity.
---

# Blender to Unity bridge

You decide what each object should be. The scripts do the export and build.
Never hand-write FBX export code or wire components one by one: the scripts handle
axis conversion, duplicates, scale, material order and re-exports, which are easy to get wrong.

- `scripts/blender_export.py`: reads the scene, writes an FBX and a manifest into the Unity project
- `unity/BridgeBuilder.cs`: editor script that builds the prefabs when the manifest arrives
- `references/tag-schema.md`: every suffix and property. Read it before tagging anything.

## 1. Connect

- **Blender:** use Blender MCP if it is connected. Otherwise, with a saved `.blend`, run Blender headless (below).
- **Unity:** you need the project folder. Unity MCP is optional.

## 2. Work out what the objects are

If the scene is already tagged, go to step 3. Otherwise look at names, sizes, positions, hierarchy and
a viewport render, along with what the user said about how the scene plays, and choose a role for each object.

- Scenery that never moves: `_col` plus `unity_static`. Use `unity_collider = "box"` for box-shaped things.
- Things the player can knock around: `_rig` with a believable `unity_mass` in kg.
- Doors, lifts, platforms: `_rig` with `unity_kinematic`.
- Areas that detect the player: `_trig`. Create the volume if there isn't one.
- Boolean cutters and reference objects: `_noexport`.
- Only name a `unity_script` that exists in the project (search `Assets/**/*.cs`), or offer to write it.

Show the choices as a short table and ask about the ones you are unsure of. Tagging renames objects
or adds properties in the user's scene, so get a yes before doing it.

## 3. Plan

```python
import runpy
bridge = runpy.run_path(r"<this skill's folder>/scripts/blender_export.py")
result = bridge["plan"](name="Warehouse", collection="Warehouse")
```

This writes nothing. Choose what to export with one of `collection=`, `root=` (an object that becomes the
prefab root) or `selected=True`; with none, it takes the whole scene. Fix every error, and fix or explain
each warning.

## 4. Export

```python
result = bridge["export"](r"<Unity project>", "Warehouse", collection="Warehouse")
```

- **First export to a project:** it stops until you pass `install_builder=True`, which adds
  `Assets/Editor/BlenderUnityBridge/BridgeBuilder.cs`. Tell the user before you do. It is editor-only
  and never ships in their game.
- **Keep the same name and the same scope** for every re-export, so the existing prefab is updated.
- `reset=True` discards edits made to the prefab's bridge-managed values in Unity. Only use it if the user asks.

Headless equivalent:

```
blender -b level.blend --python scripts/blender_export.py -- --project <path> --name Warehouse --collection Warehouse [--plan] [--install-builder] [--reset]
```

## 5. Build and check

Unity builds when it next refreshes. With Unity MCP, refresh the asset database; without it, ask the user to
click on the Unity window. The menu item `Tools/Blender Bridge/Build Changed` does it by hand.

Then read the `report` path that the export returned. Its `exportId` must match the export's, or you
are looking at an old report. Do not say it worked until you have seen that.

- `errors`: fix and export again. A missing script is attached by itself once its class compiles.
- `warnings`: pass on the ones that matter.
- `kept`: edits made in Unity that were left alone. Mention these.

Finish with what was built, where the prefabs are, and what still needs the user.

## Limits

Say so up front if the user needs any of these: armatures and animation, textures (colour, metallic and
roughness values transfer, images do not), lights, cameras, and collection instances.
