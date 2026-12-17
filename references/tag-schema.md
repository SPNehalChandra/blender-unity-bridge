# Tags

Suffixes go on the object name. Properties are Blender custom properties on the object, and win over
suffixes. Case does not matter in suffixes, and Blender's duplicate numbers are ignored, so
`Crate_rig.001` behaves like `Crate_rig`.

## Suffixes

| Suffix | Result in Unity |
| :--- | :--- |
| `_col` | Visible, `MeshCollider` |
| `_col_only` | Invisible, `MeshCollider` |
| `_boxcol` | Invisible, `BoxCollider` |
| `_rig` | Visible, convex `MeshCollider`, `Rigidbody` |
| `_trig` | Invisible, convex `MeshCollider` set as a trigger |
| `_spawn` | Tagged `SpawnPoint`; use on an Empty |
| `_lod0` to `_lod3` | Levels of a `LODGroup`. Names must match apart from the number |
| `_subprefab` | The object and its children become their own prefab, nested in the main one |
| `_noexport` | Skipped, with everything parented to it |

Suffixes can be combined: `Rock_col_lod0`. With two collider suffixes, the one furthest right wins.

## Properties

| Property | Example | Result |
| :--- | :--- | :--- |
| `unity_collider` | `"box"` | `box`, `sphere`, `convex`, `mesh` or `none`, replacing the suffix's choice |
| `unity_mass` | `25.5` | `Rigidbody.mass` in kg; `_rig` only |
| `unity_kinematic` | `True` | `Rigidbody.isKinematic`; `_rig` only |
| `unity_tag` | `"Enemy"` | Sets the tag, creating it if needed |
| `unity_layer` | `"Ground"` | Sets the layer. Warns if it does not exist |
| `unity_static` | `True` | Static flags for lighting, occlusion and batching. Ignored on `_rig` |
| `unity_script` | `"Health, LootDropper"` | Adds these scripts. Use the full name if two classes share one |
| `unity_prefab` | `"Assets/Prefabs/Door.prefab"` | Places that existing prefab here instead of this object |

Unknown `unity_*` properties are reported, which catches typos.

## How objects arrive

- **Transforms:** position and rotation match Blender. Scale is built into the mesh, so everything in Unity has
  scale 1, including mirrored and skewed objects.
- **Box colliders** follow the object's rotation. If rotation was applied in Blender, that information is
  gone and the box will be too big; the plan warns about this.
- **Modifiers** are applied in the export only.
- **Copies** that share a mesh in Blender share it in Unity, unless they have modifiers or different scales.
- **LODs:** an Empty holding one LOD set becomes the `LODGroup`. Otherwise a group object is created.
- **Materials:** a Unity material with the same name is used if there is one. If not, one is created in
  `Assets/Materials` with the project's own shader and Blender's colour, metallic and roughness values.

## Re-exporting

Each value is compared with the previous export, and only values that changed **in Blender** are written.

| What happened | Result |
| :--- | :--- |
| Value edited in Unity, unchanged in Blender | Unity's is kept |
| Value changed in both | Blender's is used |
| Object, component or child added in Unity | Kept |
| Object renamed or moved in the hierarchy in Unity | Still recognised |
| Object deleted in Unity | Stays deleted |
| Object deleted in Blender | Deleted in Unity, unless something was added to it there |
| Object renamed in Blender | Treated as a new object; the old one is removed |

This history is in `<prefab>.bridge-state.json` beside each prefab. Commit it with the prefab. A prefab
without that file is never overwritten.

## Example

```text
Warehouse (collection)
├── Floor_col                [unity_static, unity_collider="box"]
├── Crate_rig                [unity_mass=15, unity_tag="Destructible"]
├── Crate_rig.001            [unity_mass=15, unity_tag="Destructible"]
├── Door_subprefab (Empty)
│   ├── Frame_col            [unity_static]
│   └── Panel_rig            [unity_kinematic, unity_script="DoorHinge"]
├── DoorZone_trig            [unity_collider="box"]
├── PlayerStart_spawn (Empty)
└── Cutter_noexport
```
