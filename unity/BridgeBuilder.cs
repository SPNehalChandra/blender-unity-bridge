// Unity side of blender-unity-bridge. Editor only: nothing here ships in a build.
//
// Watches for *.bridge.json files written by scripts/blender_export.py and builds
// the prefabs they describe. On a re-export it changes only what changed in
// Blender, so edits made to the prefab in Unity survive.
//
// Each run writes Library/BlenderUnityBridge/<bundle>.report.json.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;

namespace BlenderUnityBridge
{
    [Serializable] class Node
    {
        public string id, name, parent, mesh, collider, tag, layer, prefab;
        public float[] position, rotation, center, size;
        public bool render, trigger, body, kinematic, isStatic;
        public float mass;
        public string[] materials, scripts, lods;
    }
    [Serializable] class PrefabSpec { public string path; public Node[] nodes; }
    [Serializable] class MaterialSpec { public string name; public float[] color; public float metallic, smoothness; }
    [Serializable] class Manifest
    {
        public int version;
        public string bundle, exportId, fbx;
        public bool reset;
        public MaterialSpec[] materials;
        public PrefabSpec[] prefabs;
    }
    // What the last build produced. Kept beside the prefab; commit it with the prefab.
    [Serializable] class Placed { public string id; public string fileId; public Node node; }
    [Serializable] class State { public string bundle, exportId; public List<Placed> placed = new List<Placed>(); }
    [Serializable] class Report
    {
        public string bundle, exportId, status;
        public List<string> prefabs = new List<string>(), created = new List<string>(), updated = new List<string>(),
            removed = new List<string>(), kept = new List<string>(), warnings = new List<string>(), errors = new List<string>();
        public int objectsChecked;
    }

    class Watcher : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            if (imported.Any(p => p.EndsWith(Builder.Extension))) EditorApplication.delayCall += Builder.BuildChanged;
        }

        // Covers a manifest that arrived in the same refresh as this script.
        [InitializeOnLoadMethod]
        static void OnLoad() { EditorApplication.delayCall += Builder.BuildChanged; }
    }

    public static class Builder
    {
        internal const string Extension = ".bridge.json";
        const string GeneratedMaterials = "Assets/Materials";

        static Report report;
        // Left out of the saved state, so they are tried again once the class exists.
        static readonly HashSet<string> unattached = new HashSet<string>();

        [MenuItem("Tools/Blender Bridge/Build Changed")]
        public static void BuildChanged()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            foreach (var guid in AssetDatabase.FindAssets("bridge t:TextAsset"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (path.EndsWith(Extension)) Build(path);
            }
        }

        static void Build(string manifestPath)
        {
            report = new Report { bundle = Path.GetFileName(manifestPath).Replace(Extension, "") };
            unattached.Clear();
            try
            {
                var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(manifestPath));
                report.exportId = manifest.exportId;
                if (manifest.version != 1) throw new Exception("Manifest version " + manifest.version + " needs a newer BridgeBuilder.cs.");
                if (manifest.prefabs.All(p => LoadState(p.path)?.exportId == manifest.exportId && File.Exists(p.path))) return;

                var meshes = LoadMeshes(manifest);
                var materials = LoadMaterials(manifest);
                foreach (var prefab in manifest.prefabs) BuildPrefab(manifest, prefab, meshes, materials);
            }
            catch (Exception e)
            {
                report.errors.Add(e.Message);
                Debug.LogException(e);
            }
            report.status = report.errors.Count > 0 ? "failed" : report.warnings.Count > 0 ? "ok with warnings" : "ok";
            Directory.CreateDirectory("Library/BlenderUnityBridge");
            File.WriteAllText("Library/BlenderUnityBridge/" + report.bundle + ".report.json", JsonUtility.ToJson(report, true));
            Debug.Log("[Blender Bridge] " + report.bundle + ": " + report.status + ", " + report.created.Count + " created, "
                + report.updated.Count + " updated, " + report.removed.Count + " removed, " + report.kept.Count + " Unity edits kept.");
        }

        // ---- assets ----------------------------------------------------

        static Dictionary<string, Mesh> LoadMeshes(Manifest manifest)
        {
            var found = new Dictionary<string, Mesh>();
            if (string.IsNullOrEmpty(manifest.fbx)) return found;
            AssetDatabase.ImportAsset(manifest.fbx);
            var importer = AssetImporter.GetAtPath(manifest.fbx) as ModelImporter;
            if (importer == null) throw new Exception("Model not found: " + manifest.fbx);
            bool lightmapped = manifest.prefabs.Any(p => p.nodes.Any(n => n.isStatic && n.render));
            if (importer.materialImportMode != ModelImporterMaterialImportMode.None || importer.importAnimation
                || (lightmapped && !importer.generateSecondaryUV))
            {
                importer.materialImportMode = ModelImporterMaterialImportMode.None;
                importer.importAnimation = false;
                importer.animationType = ModelImporterAnimationType.None;
                if (lightmapped) importer.generateSecondaryUV = true;
                importer.SaveAndReimport();
            }
            foreach (var mesh in AssetDatabase.LoadAllAssetsAtPath(manifest.fbx).OfType<Mesh>()) found[mesh.name] = mesh;
            return found;
        }

        static Dictionary<string, Material> LoadMaterials(Manifest manifest)
        {
            var found = new Dictionary<string, Material>();
            foreach (var spec in manifest.materials)
            {
                var matches = AssetDatabase.FindAssets("t:Material", new[] { "Assets" })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .Where(p => p.EndsWith(".mat") && Path.GetFileNameWithoutExtension(p) == spec.name)
                    .OrderBy(p => p.StartsWith(GeneratedMaterials + "/") ? 0 : 1).ThenBy(p => p).ToArray();
                if (matches.Length > 1) report.warnings.Add("Several materials are named '" + spec.name + "'; used " + matches[0]);
                if (matches.Length > 0)
                {
                    found[spec.name] = AssetDatabase.LoadAssetAtPath<Material>(matches[0]);
                    continue;
                }
                // The pipeline's own default shader is right for URP, HDRP and Built-in alike.
                var pipeline = GraphicsSettings.currentRenderPipeline;
                var shader = pipeline != null && pipeline.defaultMaterial != null ? pipeline.defaultMaterial.shader : Shader.Find("Standard");
                var material = new Material(shader);
                // Blender stores linear colour; Unity colour properties are sRGB.
                var color = new Color(spec.color[0], spec.color[1], spec.color[2], spec.color[3]).gamma;
                foreach (var key in new[] { "_BaseColor", "_Color" }) if (material.HasProperty(key)) material.SetColor(key, color);
                if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", spec.metallic);
                foreach (var key in new[] { "_Smoothness", "_Glossiness" }) if (material.HasProperty(key)) material.SetFloat(key, spec.smoothness);
                MakeFolder(GeneratedMaterials);
                var file = string.Concat(spec.name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                AssetDatabase.CreateAsset(material, AssetDatabase.GenerateUniqueAssetPath(GeneratedMaterials + "/" + file + ".mat"));
                found[spec.name] = material;
            }
            return found;
        }

        static void MakeFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            var parent = Path.GetDirectoryName(path).Replace('\\', '/');
            MakeFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }

        // ---- prefab ----------------------------------------------------

        static string StatePath(string prefab) { return Path.ChangeExtension(prefab, null) + ".bridge-state.json"; }

        static State LoadState(string prefab)
        {
            var path = StatePath(prefab);
            return File.Exists(path) ? JsonUtility.FromJson<State>(File.ReadAllText(path)) : null;
        }

        static void BuildPrefab(Manifest manifest, PrefabSpec spec, Dictionary<string, Mesh> meshes, Dictionary<string, Material> materials)
        {
            var state = LoadState(spec.path);
            bool exists = AssetDatabase.LoadAssetAtPath<GameObject>(spec.path) != null;
            if (exists && state == null) throw new Exception(spec.path + " already exists and was not made by this bridge. Export under another name.");
            if (exists && state.bundle != manifest.bundle) throw new Exception(spec.path + " belongs to the export '" + state.bundle + "'.");
            if (!exists)
            {
                state = new State();
                MakeFolder(Path.GetDirectoryName(spec.path).Replace('\\', '/'));
                var preview = EditorSceneManager.NewPreviewScene();
                try
                {
                    var empty = new GameObject(spec.nodes[0].name);
                    EditorSceneManager.MoveGameObjectToScene(empty, preview);
                    PrefabUtility.SaveAsPrefabAsset(empty, spec.path);
                }
                finally { EditorSceneManager.ClosePreviewScene(preview); }
            }

            var root = PrefabUtility.LoadPrefabContents(spec.path);
            bool finished = false;
            try
            {
                var objects = FindPlaced(root, spec.path, state);
                objects[spec.nodes[0].id] = root;
                var before = state.placed.ToDictionary(p => p.id, p => p.node);
                var wanted = new HashSet<string>(spec.nodes.Select(n => n.id));
                var deletedInUnity = new HashSet<string>();

                foreach (var node in spec.nodes)
                {
                    before.TryGetValue(node.id, out var old);
                    objects.TryGetValue(node.id, out var go);
                    if (go == null && !manifest.reset && (old != null || deletedInUnity.Contains(node.parent)))
                    {
                        deletedInUnity.Add(node.id);
                        report.kept.Add(node.id + ": deleted in Unity, so not added back");
                        continue;
                    }
                    if (go != null && old != null && old.prefab != node.prefab)
                    {
                        UnityEngine.Object.DestroyImmediate(go);
                        go = null;
                    }
                    bool isNew = go == null || old == null;
                    if (go == null)
                    {
                        go = Create(node, root.scene);
                        objects[node.id] = go;
                        old = null;
                    }
                    if (manifest.reset) old = null;
                    bool changed = Apply(go, node, old, objects, meshes, materials);
                    if (isNew) report.created.Add(node.id);
                    else if (changed) report.updated.Add(node.id);
                }
                foreach (var node in spec.nodes)
                {
                    if (deletedInUnity.Contains(node.id)) continue;
                    before.TryGetValue(node.id, out var old);
                    ApplyLods(objects[node.id], node, manifest.reset ? null : old, objects);
                }
                Remove(before, wanted, objects);

                PrefabUtility.SaveAsPrefabAsset(root, spec.path, out bool saved);
                if (!saved) throw new Exception("Unity could not save " + spec.path);

                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(spec.path);
                Verify(spec, asset, root, objects, before, deletedInUnity);
                SaveState(manifest, spec, asset, root, objects);
                report.prefabs.Add(spec.path);
                finished = true;
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
                if (!finished && !exists) AssetDatabase.DeleteAsset(spec.path);
            }
        }

        // Objects are tracked by file ID, so renaming or reparenting them in Unity is safe.
        static Dictionary<string, GameObject> FindPlaced(GameObject root, string path, State state)
        {
            var byFile = new Dictionary<string, GameObject>();
            Walk(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform, root.transform,
                (asset, loaded) => byFile[FileId(asset.gameObject)] = loaded.gameObject);
            var found = new Dictionary<string, GameObject>();
            foreach (var placed in state.placed)
                if (byFile.TryGetValue(placed.fileId, out var go)) found[placed.id] = go;
            return found;
        }

        static void Walk(Transform a, Transform b, Action<Transform, Transform> visit)
        {
            visit(a, b);
            for (int i = 0; i < a.childCount && i < b.childCount; i++) Walk(a.GetChild(i), b.GetChild(i), visit);
        }

        static string FileId(UnityEngine.Object o)
        {
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string _, out long id);
            return id.ToString();
        }

        static GameObject Create(Node node, UnityEngine.SceneManagement.Scene scene)
        {
            GameObject go;
            if (string.IsNullOrEmpty(node.prefab))
            {
                go = new GameObject(node.name);
                EditorSceneManager.MoveGameObjectToScene(go, scene);
                return go;
            }
            var source = AssetDatabase.LoadAssetAtPath<GameObject>(node.prefab);
            if (source == null) throw new Exception(node.id + ": no prefab at '" + node.prefab + "'.");
            go = (GameObject)PrefabUtility.InstantiatePrefab(source, scene);
            go.name = node.name;
            return go;
        }

        // Writes only the fields that differ from the last export (old). Anything else is the user's.
        static bool Apply(GameObject go, Node node, Node old, Dictionary<string, GameObject> objects,
            Dictionary<string, Mesh> meshes, Dictionary<string, Material> materials)
        {
            bool changed = false;
            bool Differs(bool different) { changed |= old == null || different; return old == null || different; }

            if (!string.IsNullOrEmpty(node.parent) && Differs(old?.parent != node.parent))
            {
                if (objects.TryGetValue(node.parent, out var parent) && parent != null) go.transform.SetParent(parent.transform, false);
            }
            if (!string.IsNullOrEmpty(node.parent) && Differs(!Same(old?.position, node.position))) go.transform.localPosition = Vector(node.position);
            if (!string.IsNullOrEmpty(node.parent) && Differs(!Same(old?.rotation, node.rotation)))
                go.transform.localRotation = new Quaternion(node.rotation[0], node.rotation[1], node.rotation[2], node.rotation[3]);
            if (Differs(old?.name != node.name)) go.name = node.name;
            if (!string.IsNullOrEmpty(node.prefab) && old == null && string.IsNullOrEmpty(node.tag + node.layer) && !node.isStatic && node.scripts.Length == 0)
                return changed;

            Mesh mesh = null;
            if (!string.IsNullOrEmpty(node.mesh) && !meshes.TryGetValue(node.mesh, out mesh))
                throw new Exception(node.id + ": mesh '" + node.mesh + "' is missing from the FBX.");

            if (Differs(old == null || old.mesh != node.mesh || old.render != node.render))
            {
                if (node.render)
                {
                    Ensure<MeshFilter>(go).sharedMesh = mesh;
                    Ensure<MeshRenderer>(go);
                }
                else if (old != null && old.render)
                {
                    Drop(go.GetComponent<MeshRenderer>());
                    Drop(go.GetComponent<MeshFilter>());
                }
            }
            if (node.render && Differs(old == null || !old.render || !old.materials.SequenceEqual(node.materials)))
            {
                var fallback = GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.defaultMaterial
                    : AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
                go.GetComponent<MeshRenderer>().sharedMaterials =
                    node.materials.Select(m => materials.TryGetValue(m, out var found) ? found : fallback).ToArray();
            }

            bool shape = old == null || old.collider != node.collider || old.trigger != node.trigger || old.mesh != node.mesh;
            bool fitted = node.collider == "box" || node.collider == "sphere";
            if (Differs(shape || (fitted && !(Same(old.center, node.center) && Same(old.size, node.size))))) ApplyCollider(go, node, old, mesh);

            if (Differs(old?.body != node.body))
            {
                if (node.body) Ensure<Rigidbody>(go);
                else if (old != null && old.body) Drop(go.GetComponent<Rigidbody>());
            }
            if (node.body && go.TryGetComponent<Rigidbody>(out var body))
            {
                if (Differs(old == null || !old.body || !Mathf.Approximately(old.mass, node.mass))) body.mass = node.mass;
                if (Differs(old == null || !old.body || old.kinematic != node.kinematic)) body.isKinematic = node.kinematic;
            }

            if (Differs(old?.tag != node.tag) && (old != null || node.tag != ""))
            {
                var tag = node.tag == "" ? "Untagged" : node.tag;
                if (!InternalEditorUtility.tags.Contains(tag)) InternalEditorUtility.AddTag(tag);
                go.tag = tag;
            }
            if (Differs(old?.layer != node.layer) && (old != null || node.layer != ""))
            {
                int layer = node.layer == "" ? 0 : LayerMask.NameToLayer(node.layer);
                if (layer >= 0) go.layer = layer;
            }
            if (node.layer != "" && LayerMask.NameToLayer(node.layer) < 0)
                report.warnings.Add(node.id + ": layer '" + node.layer + "' does not exist. Add it in Project Settings > Tags and Layers.");
            if (Differs(old?.isStatic != node.isStatic) && (old != null || node.isStatic))
                GameObjectUtility.SetStaticEditorFlags(go, node.isStatic
                    ? StaticEditorFlags.ContributeGI | StaticEditorFlags.OccluderStatic | StaticEditorFlags.OccludeeStatic | StaticEditorFlags.BatchingStatic
                    : 0);

            var oldScripts = old?.scripts ?? new string[0];
            foreach (var name in node.scripts.Except(oldScripts))
            {
                changed = true;
                var type = FindScript(node.id, name);
                if (type == null) unattached.Add(node.id + "/" + name);
                else if (go.GetComponent(type) == null && go.AddComponent(type) == null)
                    report.errors.Add(node.id + ": Unity refused to add script '" + name + "'.");
            }
            foreach (var name in oldScripts.Except(node.scripts))
            {
                changed = true;
                var type = FindScript(node.id, name);
                if (type != null) Drop(go.GetComponent(type));
            }
            return changed;
        }

        static void ApplyCollider(GameObject go, Node node, Node old, Mesh mesh)
        {
            Type wanted = ColliderType(node.collider), previous = old == null ? null : ColliderType(old.collider);
            if (previous != null && previous != wanted) Drop(go.GetComponent(previous));
            if (wanted == null) return;
            var collider = go.GetComponent(wanted) as Collider;
            if (collider == null) collider = (Collider)go.AddComponent(wanted);
            if (collider is MeshCollider hull)
            {
                hull.convex = node.collider == "convex";
                hull.sharedMesh = mesh;
            }
            else if (collider is BoxCollider box)
            {
                box.center = Vector(node.center);
                box.size = Vector(node.size);
            }
            else if (collider is SphereCollider sphere)
            {
                sphere.center = Vector(node.center);
                sphere.radius = node.size.Max() / 2;
            }
            collider.isTrigger = node.trigger;
        }

        static Type ColliderType(string kind)
        {
            switch (kind)
            {
                case "box": return typeof(BoxCollider);
                case "sphere": return typeof(SphereCollider);
                case "mesh": case "convex": return typeof(MeshCollider);
                default: return null;
            }
        }

        static Type FindScript(string id, string name)
        {
            var types = TypeCache.GetTypesDerivedFrom<MonoBehaviour>()
                .Where(t => !t.IsAbstract && !t.IsGenericType && (t.Name == name || t.FullName == name)).ToArray();
            if (types.Length == 1) return types[0];
            report.errors.Add(types.Length == 0
                ? id + ": no script class named '" + name + "'."
                : id + ": script '" + name + "' is ambiguous; use one of " + string.Join(", ", types.Select(t => t.FullName)));
            return null;
        }

        static void ApplyLods(GameObject go, Node node, Node old, Dictionary<string, GameObject> objects)
        {
            var before = old?.lods ?? new string[0];
            if (before.SequenceEqual(node.lods)) return;
            if (node.lods.Length == 0) { Drop(go.GetComponent<LODGroup>()); return; }
            var group = Ensure<LODGroup>(go);
            int count = node.lods.Length;
            group.SetLODs(node.lods.Select((id, i) => new LOD(
                i == count - 1 ? 0.02f : Mathf.Pow(0.5f, i + 1),
                objects.TryGetValue(id, out var level) && level != null && level.TryGetComponent<Renderer>(out var r) ? new[] { r } : new Renderer[0])).ToArray());
            group.RecalculateBounds();
        }

        static void Remove(Dictionary<string, Node> before, HashSet<string> wanted, Dictionary<string, GameObject> objects)
        {
            var ours = new HashSet<GameObject>(objects.Values.Where(o => o != null));
            var gone = before.Keys.Where(id => !wanted.Contains(id) && objects.TryGetValue(id, out var o) && o != null)
                .OrderByDescending(id => Depth(objects[id].transform)).ToArray();
            foreach (var id in gone)
            {
                var go = objects[id];
                bool isPrefab = !string.IsNullOrEmpty(before[id].prefab);
                bool extra = !isPrefab && (go.transform.childCount > 0 || go.GetComponents<Component>().Any(c => !IsOurs(c, before[id])));
                if (extra)
                {
                    report.warnings.Add(id + ": removed in Blender, but kept because it has children or components added in Unity.");
                    continue;
                }
                UnityEngine.Object.DestroyImmediate(go);
                report.removed.Add(id);
            }
        }

        static int Depth(Transform t) { return t.parent == null ? 0 : 1 + Depth(t.parent); }

        static bool IsOurs(Component c, Node node)
        {
            return c is Transform || c is MeshFilter || c is MeshRenderer || c is LODGroup
                || (c is Collider && c.GetType() == ColliderType(node.collider)) || (c is Rigidbody && node.body)
                || (c != null && (node.scripts.Contains(c.GetType().Name) || node.scripts.Contains(c.GetType().FullName)));
        }

        // ---- check the saved file, not what we meant to save ------------

        static void Verify(PrefabSpec spec, GameObject asset, GameObject root, Dictionary<string, GameObject> objects,
            Dictionary<string, Node> before, HashSet<string> deleted)
        {
            var saved = new Dictionary<GameObject, GameObject>();
            Walk(asset.transform, root.transform, (a, b) => saved[b.gameObject] = a.gameObject);
            foreach (var node in spec.nodes)
            {
                if (deleted.Contains(node.id)) continue;
                if (!objects.TryGetValue(node.id, out var loaded) || !saved.TryGetValue(loaded, out var go))
                {
                    report.errors.Add(node.id + ": missing from the saved prefab.");
                    continue;
                }
                report.objectsChecked++;
                if (!string.IsNullOrEmpty(node.prefab)) continue;

                var problems = new List<string>();
                var mesh = go.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : null;
                if (node.render && mesh == null) problems.Add("mesh");
                if (node.render && mesh != null && mesh.name == node.mesh)
                {
                    float slack = 0.001f + 0.001f * Vector(node.size).magnitude;
                    if ((mesh.bounds.center - Vector(node.center)).magnitude > slack || (mesh.bounds.size - Vector(node.size)).magnitude > slack)
                        report.errors.Add(node.id + ": mesh size or orientation differs from Blender.");
                    if (mesh.subMeshCount != node.materials.Length) report.errors.Add(node.id + ": material slots differ from Blender.");
                }
                var kind = ColliderType(node.collider);
                if (kind != null && go.GetComponent(kind) == null) problems.Add("collider");
                if (node.body && go.GetComponent<Rigidbody>() == null) problems.Add("rigidbody");
                if (node.lods.Length > 0 && go.GetComponent<LODGroup>() == null) problems.Add("LOD group");
                if (node.tag != "" && go.tag != node.tag) problems.Add("tag");
                // Absent or different on a re-export means somebody changed it in Unity on purpose.
                foreach (var problem in problems)
                    (before.ContainsKey(node.id) ? report.kept : report.errors).Add(node.id + ": " + problem + " differs from Blender");
            }
        }

        static void SaveState(Manifest manifest, PrefabSpec spec, GameObject asset, GameObject root, Dictionary<string, GameObject> objects)
        {
            var ids = new Dictionary<GameObject, string>();
            Walk(asset.transform, root.transform, (a, b) => ids[b.gameObject] = FileId(a.gameObject));
            var state = new State { bundle = manifest.bundle, exportId = report.errors.Count == 0 ? manifest.exportId : "" };
            foreach (var node in spec.nodes)
            {
                string fileId = objects.TryGetValue(node.id, out var go) && go != null && ids.TryGetValue(go, out var id) ? id : "deleted";
                node.scripts = node.scripts.Where(s => !unattached.Contains(node.id + "/" + s)).ToArray();
                if (node.layer != "" && LayerMask.NameToLayer(node.layer) < 0) node.layer = "";
                state.placed.Add(new Placed { id = node.id, fileId = fileId, node = node });
            }
            File.WriteAllText(StatePath(spec.path), JsonUtility.ToJson(state, true));
            AssetDatabase.ImportAsset(StatePath(spec.path));
        }

        // ---- small helpers ---------------------------------------------

        static T Ensure<T>(GameObject go) where T : Component { return go.TryGetComponent<T>(out var c) ? c : go.AddComponent<T>(); }
        static void Drop(Component c) { if (c != null) UnityEngine.Object.DestroyImmediate(c); }
        static Vector3 Vector(float[] v) { return new Vector3(v[0], v[1], v[2]); }
        static bool Same(float[] a, float[] b)
        {
            return a != null && a.Length == b.Length && !a.Where((v, i) => Mathf.Abs(v - b[i]) > 0.00001f).Any();
        }
    }
}
