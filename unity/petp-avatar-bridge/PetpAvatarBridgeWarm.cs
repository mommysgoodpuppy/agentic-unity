using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Fast warm-worker entrypoints for PetPlay live avatar preview.
// Invoked via AvatarAgentWorker (`unity_worker.py <project> invoke PetpAvatarBridgeWarm.Export --arg '...'`).
public static class PetpAvatarBridgeWarm
{
    [Serializable]
    class ExportArgs
    {
        public string scene = "";
        public string outPath = "";
        public int maxEdge = 512;
        public bool preprocess = true;
        public bool reuseShaders = true;
        public bool keepSeparateParts = true;
        public string reference = ""; // folder for Unity's own pictures of what was exported
    }

    [Serializable]
    class DeltaArgs
    {
        public string scene = "";
        public string outPath = "";
        public string[] parts;
    }

    [Serializable]
    class PartDelta
    {
        public string path;
        public bool visible;
        public float[] matrix, positions, normals;
    }

    [Serializable]
    class DeltaPatch
    {
        public int version = 1;
        public List<PartDelta> parts = new List<PartDelta>();
    }

    [Serializable]
    class PartEdit
    {
        public string path;
        public float[] pivotLocal;
        public float[] position;
        public float[] quaternion;
        public float[] scale;
    }

    [Serializable]
    class ApplyEditsArgs
    {
        public string scene = "";
        public bool save = true;
        public PartEdit[] edits;
    }

#if AGENT_JOB
    // unity_worker.py <project> run petp-avatar-bridge/*.cs --call PetpAvatarBridgeWarm.Run -- -request <file with the JSON arguments>
    // Runs these files as they are here, whatever copy the project has installed (or none).
    public static void Run()
    {
        try { Export(File.ReadAllText(AgentJob.Arg("-request"))); }
        catch (Exception e) { Debug.LogException(e); AgentJob.Exit(1); return; }
        AgentJob.Exit(0);
    }
#endif

    static bool skyInitialized;

    static GameObject EnsureAvatarRoot(string scenePath)
    {
        if (!string.IsNullOrEmpty(scenePath) && EditorSceneManager.GetActiveScene().path != scenePath)
        {
            EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            skyInitialized = false;
        }
        var active = EditorSceneManager.GetActiveScene();
        foreach (var go in active.GetRootGameObjects())
        {
            if (!go.activeSelf) continue;
            if (go.GetComponent("VRCAvatarDescriptor") != null) return go;
        }
        throw new InvalidOperationException("No active VRCAvatarDescriptor root in scene " + active.path);
    }

    static void EnsureDefaultSkyProbe()
    {
        if (skyInitialized) return;
        var sky = AssetDatabase.GetBuiltinExtraResource<Material>("Default-Skybox.mat");
        if (sky)
        {
            RenderSettings.ambientMode = AmbientMode.Skybox;
            RenderSettings.ambientIntensity = 1f;
            RenderSettings.skybox = sky;
            DynamicGI.UpdateEnvironment();
        }
        skyInitialized = true;
    }

    static bool RunPreprocessIfAvailable(GameObject copy)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks");
            var m = t?.GetMethod("OnPreprocessAvatar", new[] { typeof(GameObject) });
            if (m != null)
            {
                Debug.Log("[PetpAvatarBridgeWarm] Running OnPreprocessAvatar from " + asm.GetName().Name);
                return (bool)m.Invoke(null, new object[] { copy });
            }
        }
        Debug.LogWarning("[PetpAvatarBridgeWarm] VRCBuildPipelineCallbacks not found");
        return true;
    }

    public static void Export(string argJson)
    {
        var args = JsonUtility.FromJson<ExportArgs>(argJson ?? "{}");
        if (string.IsNullOrEmpty(args.outPath))
            throw new ArgumentException("outPath is required");
        var dir = Path.GetDirectoryName(args.outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var root = EnsureAvatarRoot(args.scene);
        EnsureDefaultSkyProbe();
        GameObject copy = null;
        bool wasActive = root.activeSelf;
        try
        {
            var target = root;
            if (args.preprocess)
            {
                copy = UnityEngine.Object.Instantiate(root);
                copy.name = root.name;
                if (args.keepSeparateParts)
                {
                    // Strip Avatar Optimizer mesh-merging components on the temporary preview copy
                    // so Modular Avatar still binds outfits/accessories while every piece stays
                    // individually selectable in PetPlay.
                    int stripped = 0;
                    foreach (var c in copy.GetComponentsInChildren<Component>(true))
                    {
                        if (!c) continue;
                        var ns = c.GetType().Namespace ?? "";
                        var tn = c.GetType().Name;
                        if (ns.Contains("AvatarOptimizer") || tn == "TraceAndOptimize" || tn == "MergeSkinnedMesh" || tn == "d4rkAvatarOptimizer")
                        {
                            UnityEngine.Object.DestroyImmediate(c);
                            stripped++;
                        }
                    }
                    if (stripped > 0) Debug.Log("[PetpAvatarBridgeWarm] Stripped " + stripped + " optimizer component(s) on preview copy to keep parts selectable");
                }
                if (!RunPreprocessIfAvailable(copy))
                    throw new InvalidOperationException("VRC OnPreprocessAvatar failed");
                root.SetActive(false);
                target = copy;
            }
            PetpAvatarBridge.Export(target, args.outPath, args.maxEdge, false, true, args.reuseShaders);
            if (!string.IsNullOrEmpty(args.reference)) PetpReferenceViews.CaptureLive(target, args.reference);
            Debug.Log("[PetpAvatarBridgeWarm] Exported " + target.name + " -> " + args.outPath);
        }
        finally
        {
            if (copy) UnityEngine.Object.DestroyImmediate(copy);
            if (root && root.activeSelf != wasActive) root.SetActive(wasActive);
        }
    }

    public static void ExportDelta(string argJson)
    {
        var args = JsonUtility.FromJson<DeltaArgs>(argJson ?? "{}");
        if (string.IsNullOrEmpty(args.outPath))
            throw new ArgumentException("outPath is required");
        var root = EnsureAvatarRoot(args.scene);
        var filter = args.parts != null && args.parts.Length > 0
            ? new HashSet<string>(args.parts, StringComparer.Ordinal)
            : null;
        var patch = new DeltaPatch();
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            var path = AnimationUtility.CalculateTransformPath(r.transform, root.transform);
            if (filter != null && !filter.Contains(path)) continue;
            Mesh baked = null;
            try
            {
                Mesh mesh;
                if (r is SkinnedMeshRenderer sk && sk.sharedMesh)
                {
                    baked = mesh = new Mesh();
                    sk.BakeMesh(mesh, false);
                }
                else if (r is MeshRenderer) mesh = r.GetComponent<MeshFilter>()?.sharedMesh;
                else continue;
                if (!mesh) continue;
                var localToWorld = baked
                    ? Matrix4x4.TRS(r.transform.position, r.transform.rotation, Vector3.one)
                    : r.transform.localToWorldMatrix;
                var m = root.transform.worldToLocalMatrix * localToWorld;
                var vertices = mesh.vertices;
                for (int i = 0; i < vertices.Length; i++)
                {
                    var v = vertices[i];
                    if (!float.IsFinite(v.x) || !float.IsFinite(v.y) || !float.IsFinite(v.z))
                        vertices[i] = Vector3.zero;
                }
                patch.parts.Add(new PartDelta
                {
                    path = path,
                    visible = r.enabled && r.gameObject.activeInHierarchy,
                    matrix = Enumerable.Range(0, 16).Select(i => m[i]).ToArray(),
                    positions = vertices.SelectMany(v => new[] { v.x, v.y, v.z }).ToArray(),
                    normals = mesh.normals.SelectMany(v => new[] { v.x, v.y, v.z }).ToArray(),
                });
            }
            finally { if (baked) UnityEngine.Object.DestroyImmediate(baked); }
        }
        var temp = args.outPath + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllText(temp, PetpJson.ToJson(patch));
            if (File.Exists(args.outPath)) File.Replace(temp, args.outPath, null);
            else File.Move(temp, args.outPath);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        Debug.Log("[PetpAvatarBridgeWarm] Exported delta (" + patch.parts.Count + " parts) -> " + args.outPath);
    }

    static Transform ResolveEditableTransform(Transform root, Transform tr)
    {
        if (!tr || !tr.parent || tr.parent == root) return tr;
        var sk = tr.GetComponent<SkinnedMeshRenderer>();
        if (sk && tr.parent.name.IndexOf("pose me", StringComparison.OrdinalIgnoreCase) >= 0)
            return tr.parent;
        if (sk && sk.bones != null && sk.bones.Length > 0)
        {
            // If all bones of this skinned accessory live under tr.parent, move tr.parent so rig + mesh move together.
            bool allUnderParent = true;
            foreach (var b in sk.bones)
            {
                if (b && !b.IsChildOf(tr.parent)) { allUnderParent = false; break; }
            }
            if (allUnderParent) return tr.parent;
        }
        return tr;
    }

    public static void ApplyEdits(string argJson)
    {
        var args = JsonUtility.FromJson<ApplyEditsArgs>(argJson ?? "{}");
        if (args.edits == null || args.edits.Length == 0)
            throw new ArgumentException("No edits provided");
        var root = EnsureAvatarRoot(args.scene);
        int applied = 0;
        foreach (var e in args.edits)
        {
            if (string.IsNullOrEmpty(e.path)) continue;
            var found = root.transform.Find(e.path);
            if (!found)
            {
                Debug.LogWarning("[PetpAvatarBridgeWarm] Transform not found: " + e.path);
                continue;
            }
            var target = ResolveEditableTransform(root.transform, found);
            var pivot = e.pivotLocal != null && e.pivotLocal.Length == 3
                ? new Vector3(e.pivotLocal[0], e.pivotLocal[1], e.pivotLocal[2]) : Vector3.zero;
            var pos = e.position != null && e.position.Length == 3
                ? new Vector3(e.position[0], e.position[1], e.position[2]) : Vector3.zero;
            var rot = e.quaternion != null && e.quaternion.Length == 4
                ? new Quaternion(e.quaternion[0], e.quaternion[1], e.quaternion[2], e.quaternion[3]) : Quaternion.identity;
            var sc = e.scale != null && e.scale.Length == 3
                ? new Vector3(e.scale[0], e.scale[1], e.scale[2]) : Vector3.one;

            var deltaRoot = Matrix4x4.Translate(pivot + pos)
                * Matrix4x4.Rotate(rot)
                * Matrix4x4.Scale(sc)
                * Matrix4x4.Translate(-pivot);

            var beforePos = target.localPosition;
            var beforeRot = target.localEulerAngles;
            var newWorld = root.transform.localToWorldMatrix * deltaRoot * root.transform.worldToLocalMatrix * target.localToWorldMatrix;
            var parentInv = target.parent ? target.parent.worldToLocalMatrix : Matrix4x4.identity;
            var newLocal = parentInv * newWorld;

            Undo.RecordObject(target, "PetPlay Live Edit");
            target.localPosition = newLocal.GetColumn(3);
            target.localRotation = newLocal.rotation;
            target.localScale = new Vector3(
                newLocal.GetColumn(0).magnitude,
                newLocal.GetColumn(1).magnitude,
                newLocal.GetColumn(2).magnitude
            );
            EditorUtility.SetDirty(target);
            applied++;
            Debug.Log($"[PetpAvatarBridgeWarm] Applied edit to {target.name} (from {e.path}): pos {beforePos:F4} -> {target.localPosition:F4}, rot {beforeRot:F2} -> {target.localEulerAngles:F2}");
        }
        if (applied > 0 && args.save)
        {
            var scene = EditorSceneManager.GetActiveScene();
            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene))
                throw new InvalidOperationException("Failed to save scene " + scene.path);
            Debug.Log("[PetpAvatarBridgeWarm] Saved scene " + scene.path);
        }
    }
}
