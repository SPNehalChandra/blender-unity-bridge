// Copied into a throwaway project by run_tests.py. Checks prefabs against Blender's own vertex positions.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

public static class BridgeTest
{
    [Serializable] class Item { public string name; public float[] points; }
    [Serializable] class Truth { public Item[] objects; }
    const string Main = "Assets/Prefabs/Test.prefab";
    static readonly List<string> failures = new List<string>();

    static void Check(bool ok, string what) { if (!ok) failures.Add(what); }
    static void Finish()
    {
        foreach (var f in failures) Debug.Log("TEST FAILED: " + f);
        Debug.Log(failures.Count == 0 ? "ALL TESTS PASSED" : "TESTS FAILED");
        EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
    }
    static Transform Find(GameObject root, string name) { return root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == name); }

    static void Geometry(GameObject root, params string[] ignore)
    {
        var truth = JsonUtility.FromJson<Truth>(File.ReadAllText("truth.json"));
        foreach (var item in truth.objects.Where(i => !ignore.Contains(i.name)))
        {
            var t = Find(root, item.name);
            if (t == null) { failures.Add(item.name + " missing"); continue; }
            var mesh = t.TryGetComponent<MeshFilter>(out var f) ? f.sharedMesh : t.TryGetComponent<MeshCollider>(out var c) ? c.sharedMesh : null;
            var want = Enumerable.Range(0, item.points.Length / 3).Select(i => new Vector3(item.points[i * 3], item.points[i * 3 + 1], item.points[i * 3 + 2])).ToArray();
            if (mesh != null)
            {
                var got = mesh.vertices.Select(v => t.TransformPoint(v)).ToArray();
                float worst = Mathf.Max(want.Max(w => got.Min(g => (g - w).magnitude)), got.Max(g => want.Min(w => (g - w).magnitude)));
                Check(worst < 0.002f, item.name + " vertices off by " + worst);
                Check(Volume(mesh) > 0, item.name + " is inside out");
            }
            else if (t.TryGetComponent<BoxCollider>(out var box))
            {
                var corners = new List<Vector3>();
                for (int i = 0; i < 8; i++)
                    corners.Add(t.TransformPoint(box.center + Vector3.Scale(box.size, new Vector3((i & 1) - .5f, (i >> 1 & 1) - .5f, (i >> 2 & 1) - .5f))));
                float worst = want.Max(w => corners.Min(g => (g - w).magnitude));
                Check(worst < 0.002f, item.name + " box corners off by " + worst);
            }
            else failures.Add(item.name + " has no geometry");
            Check((t.lossyScale - Vector3.one).magnitude < 0.0001f, item.name + " scale is " + t.lossyScale);
        }
    }

    static float Volume(Mesh m)
    {
        float sum = 0; var v = m.vertices; var t = m.triangles;
        for (int i = 0; i < t.Length; i += 3) sum += Vector3.Dot(v[t[i]], Vector3.Cross(v[t[i + 1]], v[t[i + 2]]));
        return sum;
    }

    public static void Pipeline()
    {
#if TEST_URP
        var data = ScriptableObject.CreateInstance<UnityEngine.Rendering.Universal.UniversalRendererData>();
        AssetDatabase.CreateAsset(data, "Assets/R.asset");
        var urp = UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset.Create(data);
        AssetDatabase.CreateAsset(urp, "Assets/URP.asset");
        UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline = urp;
        AssetDatabase.SaveAssets();
#endif
        Finish();
    }

    public static void First()
    {
        BlenderUnityBridge.Builder.BuildChanged();
        var p = AssetDatabase.LoadAssetAtPath<GameObject>(Main);
        Check(p != null, "prefab exists");
        if (p == null) { Finish(); return; }
        Geometry(p);
        foreach (var n in new[] { "Crate_rig", "Crate_rig.001", "Crate_rig.002" })
            Check(Find(p, n).GetComponent<Rigidbody>() != null && Find(p, n).GetComponent<MeshCollider>().convex, n + " physics");
        Check(Find(p, "Crate_rig").GetComponent<Rigidbody>().mass == 15, "mass");
        Check(Find(p, "Crate_rig").GetComponent<MeshFilter>().sharedMesh == Find(p, "Crate_rig.001").GetComponent<MeshFilter>().sharedMesh, "copies share a mesh");
        Check(Find(p, "Crate_rig.001").CompareTag("Destructible"), "tag");
        Check(GameObjectUtility.GetStaticEditorFlags(Find(p, "Wall_boxcol").gameObject) != 0, "static");
        Check(Find(p, "Wall_boxcol").GetComponent<MeshRenderer>() == null, "boxcol invisible");
        var mats = Find(p, "Two_col").GetComponent<MeshRenderer>().sharedMaterials;
        var two = Find(p, "Two_col").GetComponent<MeshFilter>().sharedMesh;
        int bottom = Enumerable.Range(0, two.subMeshCount).First(i => two.GetTriangles(i).Any(v => two.normals[v].y < -0.99f));
        Check(mats.Length == 2 && mats[bottom].name == "M_Blue" && mats[1 - bottom].name == "M_Red", "materials on the right faces");
        Check(mats[0].shader.name == (UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline ? "Universal Render Pipeline/Lit" : "Standard"), "shader " + mats[0].shader.name);
        Check(Find(p, "Rock").GetComponent<LODGroup>().lodCount == 3, "rock LODs");
        Check(Find(p, "Tree").GetComponent<LODGroup>().lodCount == 2, "tree LODs");
        Check(Find(p, "Gate_trig").GetComponent<Collider>().isTrigger, "trigger");
        Check(Find(p, "Start_spawn").CompareTag("SpawnPoint"), "spawn");
        Check(PrefabUtility.GetCorrespondingObjectFromSource(Find(p, "Door_subprefab").gameObject) != null, "nested prefab");
        Check(Find(p, "Panel_rig").GetComponent<Rigidbody>().isKinematic && Find(p, "Panel_rig").GetComponent("DoorHinge") != null, "panel");
        Check(Find(p, "Chest_rig").GetComponent<BoxCollider>() != null, "collider override");
        var report = File.ReadAllText("Library/BlenderUnityBridge/Test.report.json");
        Check(report.Contains("no script class named 'LootChest'") && report.Contains("Nowhere"), "missing script and layer are reported");
        Finish();
    }

    // What a designer does to the prefab between two exports. LootChest.cs now exists too.
    public static void Edit()
    {
        BlenderUnityBridge.Builder.BuildChanged();
        var root = PrefabUtility.LoadPrefabContents(Main);
        Check(Find(root, "Chest_rig").GetComponent("LootChest") != null, "late script attached");
        Find(root, "Crate_rig").GetComponent<Rigidbody>().mass = 99;
        Find(root, "Crate_rig").name = "Renamed";
        Find(root, "Wall_boxcol").gameObject.AddComponent<AudioSource>();
        new GameObject("Torch").transform.SetParent(Find(root, "Wall_boxcol"), false);
        Find(root, "Torch").SetAsFirstSibling();
        UnityEngine.Object.DestroyImmediate(Find(root, "Gate_trig").gameObject);
        PrefabUtility.SaveAsPrefabAsset(root, Main);
        PrefabUtility.UnloadPrefabContents(root);
        File.WriteAllText("guid.txt", AssetDatabase.AssetPathToGUID(Main));
        Finish();
    }

    public static void Second()
    {
        BlenderUnityBridge.Builder.BuildChanged();
        var p = AssetDatabase.LoadAssetAtPath<GameObject>(Main);
        Geometry(p, "Crate_rig", "Gate_trig");
        Check(AssetDatabase.AssetPathToGUID(Main) == File.ReadAllText("guid.txt"), "prefab GUID kept");
        Check(Find(p, "Renamed") != null && Find(p, "Renamed").GetComponent<Rigidbody>().mass == 99, "Unity mass and rename kept");
        Check(Find(p, "Crate_rig") == null, "no second crate");
        Check(Find(p, "Wall_boxcol").GetComponent<AudioSource>() != null && Find(p, "Torch") != null, "additions kept");
        Check(Find(p, "Gate_trig") == null, "deletion respected");
        Check(Find(p, "Crate_rig.002") == null, "deleted in Blender, deleted in Unity");
        Check(Find(p, "Fresh_col") != null, "new object added");
        Finish();
    }

    public static void Reset()
    {
        BlenderUnityBridge.Builder.BuildChanged();
        var p = AssetDatabase.LoadAssetAtPath<GameObject>(Main);
        Geometry(p);
        Check(Find(p, "Crate_rig").GetComponent<Rigidbody>().mass == 15, "reset restores mass");
        Check(Find(p, "Gate_trig") != null, "reset restores object");
        Finish();
    }
}
