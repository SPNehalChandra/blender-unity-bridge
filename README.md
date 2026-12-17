# Blender to Unity bridge

**Send greybox levels from Blender to Unity, and keep sending them as the level changes.**

An agent skill for Claude Code, Cursor, Codex and similar tools. Describe how your level should play, and it builds a Unity prefab with the colliders, physics, triggers and tags in place. Early version.

- **Start from plain, untagged shapes.** The agent suggests which objects are floors, walls, props, doors and triggers, and you approve the plan.
- **Re-export without losing work.** Move a wall in Blender and export again. The wall moves, and edits you made to the prefab in Unity stay.
- **Every build is checked.** The saved prefab is compared with the Blender scene, and differences are reported.
- **Your scene stays safe.** Exporting works on temporary copies. Tagging does change your objects, so the agent asks first.

## Is it for you?

**Yes**, if you block out levels in Blender and move them to Unity again and again.

**Probably not**, if you are exporting a finished model once. Dragging an FBX into Unity is easier.

## What you need

- Blender, either through [Blender MCP](https://github.com/ahujasid/blender-mcp) or just a saved `.blend` file
- A Unity project. Unity MCP is optional.

Tested with Blender 4.5 and Unity 6000.3, on the Built-in and Universal render pipelines. Other versions may work but have not been tried.

## Install

Copy this folder to `.claude/skills/blender-unity-bridge/` in your project, or to `~/.claude/skills/` for every project. For Cursor, use `.cursor/skills/`.

The first export adds one editor-only script to your Unity project, in `Assets/Editor/BlenderUnityBridge/`. It is not included in your game's build.

## Try it

> Look at my Blender scene. It's a warehouse where the player can knock over crates, and the doors open when they get close. Plan it, then export it to D:/MyGame.

> I moved some walls. Update the Warehouse prefab.

> Make Chest_01 interactable with my LootChest script and push it to Unity.

You can also tag objects yourself; see [references/tag-schema.md](references/tag-schema.md).

## Limits

- **Not supported yet:** textures, lights, cameras, armatures, animation and collection instances.
- **It sets objects up; it does not design the gameplay.** A door gets its collider and trigger area, but needs a script to open. The agent can attach your script or offer to write one.
- **Shape does not say everything.** A net and a wall can both be a thin box. Check the plan, and say what things are if the names do not.
- **Moving objects are less proven.** Crates, doors and triggers pass the tests, but the agent has only been tried at recognising objects in one real level, and nothing in it moved.

## Tests

Runs the whole route in real Blender and Unity, in a throwaway project:

```
python tests/run_tests.py --blender <blender.exe> --unity <Unity.exe> --project <new folder> [--urp 17.3.0]
```

## Sample scene

`examples/test_room.blend` is a small tagged room with walls, a door, a trigger area and crates that fall when you press Play.

## Licence

MIT. See [LICENSE](LICENSE).
