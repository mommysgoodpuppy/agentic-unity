using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

// Headless warm-worker differential oracle for AV3 Animator evaluation.
// Runs a sequence of parameter sets + Animator.Update(dt) steps on a preprocessed
// temporary copy of the avatar and dumps active flags, renderer enabled flags,
// blendshape weights, and animated material floats for exact comparison with av3.ts.
public static class PetpAnimatorDiffBridge
{
    [Serializable]
    class ParamOp
    {
        public string name;
        public float value;
    }

    [Serializable]
    class DiffStep
    {
        public string label;
        public ParamOp[] setParams;
        public int ticks = 4;
        public float dt = 1f / 60f;
    }

    [Serializable]
    class DiffArgs
    {
        public string scene = "";
        public string outPath = "";
        public bool preprocess = true;
        public bool keepSeparateParts = true;
        public string[] watchMaterials; // optional list of "path|prop" to sample
        public DiffStep[] steps;
    }

    [Serializable]
    class EntryKV
    {
        public string key;
        public float value;
    }

    [Serializable]
    class StepResult
    {
        public string label;
        public List<EntryKV> active = new List<EntryKV>();
        public List<EntryKV> enabled = new List<EntryKV>();
        public List<EntryKV> blendshapes = new List<EntryKV>();
        public List<EntryKV> materials = new List<EntryKV>();
        public List<EntryKV> parameters = new List<EntryKV>();
    }

    [Serializable]
    class DiffOutput
    {
        public int version = 1;
        public string unity = Application.unityVersion;
        public string controller = "";
        public List<StepResult> steps = new List<StepResult>();
    }

    static GameObject EnsureAvatarRoot(string scenePath)
    {
        if (!string.IsNullOrEmpty(scenePath) && EditorSceneManager.GetActiveScene().path != scenePath)
        {
            EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
        }
        var active = EditorSceneManager.GetActiveScene();
        foreach (var go in active.GetRootGameObjects())
        {
            if (!go.activeSelf) continue;
            if (go.GetComponent("VRCAvatarDescriptor") != null) return go;
        }
        throw new InvalidOperationException("No active VRCAvatarDescriptor root in scene " + active.path);
    }

    static bool RunPreprocessIfAvailable(GameObject copy)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks");
            var m = t?.GetMethod("OnPreprocessAvatar", new[] { typeof(GameObject) });
            if (m != null) return (bool)m.Invoke(null, new object[] { copy });
        }
        return true;
    }

    static RuntimeAnimatorController FindFxController(GameObject root)
    {
        var desc = root.GetComponent("VRCAvatarDescriptor");
        if (desc != null)
        {
            var f = desc.GetType().GetField("baseAnimationLayers");
            if (f?.GetValue(desc) is Array arr)
            {
                foreach (var item in arr)
                {
                    if (item == null) continue;
                    var lt = item.GetType().GetField("type")?.GetValue(item)?.ToString() ?? "";
                    if (lt == "FX")
                    {
                        var ctrl = item.GetType().GetField("animatorController")?.GetValue(item) as RuntimeAnimatorController;
                        if (ctrl != null) return ctrl;
                    }
                }
            }
        }
        var anim = root.GetComponent<Animator>();
        return anim ? anim.runtimeAnimatorController : null;
    }

    public static void Evaluate(string argJson)
    {
        var args = JsonUtility.FromJson<DiffArgs>(argJson ?? "{}");
        if (string.IsNullOrEmpty(args.outPath))
            throw new ArgumentException("outPath is required");
        var dir = Path.GetDirectoryName(args.outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var root = EnsureAvatarRoot(args.scene);
        GameObject copy = null;
        bool wasActive = root.activeSelf;
        try
        {
            copy = UnityEngine.Object.Instantiate(root);
            copy.name = root.name;
            if (args.preprocess)
            {
                if (args.keepSeparateParts)
                {
                    foreach (var c in copy.GetComponentsInChildren<Component>(true))
                    {
                        if (!c) continue;
                        var ns = c.GetType().Namespace ?? "";
                        var tn = c.GetType().Name;
                        if (ns.Contains("AvatarOptimizer") || tn == "TraceAndOptimize" || tn == "MergeSkinnedMesh" || tn == "d4rkAvatarOptimizer")
                            UnityEngine.Object.DestroyImmediate(c);
                    }
                }
                if (!RunPreprocessIfAvailable(copy))
                    throw new InvalidOperationException("VRC OnPreprocessAvatar failed");
            }
            root.SetActive(false);

            var fx = FindFxController(copy);
            if (!fx) throw new InvalidOperationException("No FX AnimatorController found on avatar");

            var anim = copy.GetComponent<Animator>() ?? copy.AddComponent<Animator>();
            anim.enabled = true;
            anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            anim.runtimeAnimatorController = null;
            var graph = PlayableGraph.Create("PetpAv3Diff");
            try
            {
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                var acp = AnimatorControllerPlayable.Create(graph, fx);
                var animOut = AnimationPlayableOutput.Create(graph, "AV3", anim);
                animOut.SetSourcePlayable(acp);
                graph.Evaluate(0f);

                var paramTypes = new Dictionary<string, AnimatorControllerParameterType>();
                int pCount = acp.GetParameterCount();
                for (int pi = 0; pi < pCount; pi++)
                {
                    var p = acp.GetParameter(pi);
                    paramTypes[p.name] = p.type;
                }

                // Index renderers by path
                var renderers = new List<(string path, Renderer r)>();
                var rendererByPath = new Dictionary<string, Renderer>();
                foreach (var r in copy.GetComponentsInChildren<Renderer>(true))
                {
                    if (!(r is SkinnedMeshRenderer) && !(r is MeshRenderer)) continue;
                    var p = AnimationUtility.CalculateTransformPath(r.transform, copy.transform);
                    renderers.Add((p, r));
                    if (!rendererByPath.ContainsKey(p)) rendererByPath[p] = r;
                }

                var propBlock = new MaterialPropertyBlock();

                var output = new DiffOutput { controller = fx.name };
                foreach (var step in args.steps ?? Array.Empty<DiffStep>())
                {
                    foreach (var op in step.setParams ?? Array.Empty<ParamOp>())
                    {
                        if (!paramTypes.TryGetValue(op.name, out var pt)) continue;
                        if (pt == AnimatorControllerParameterType.Bool) acp.SetBool(op.name, op.value > 0.5f);
                        else if (pt == AnimatorControllerParameterType.Int) acp.SetInteger(op.name, Mathf.RoundToInt(op.value));
                        else if (pt == AnimatorControllerParameterType.Float) acp.SetFloat(op.name, op.value);
                        else if (pt == AnimatorControllerParameterType.Trigger && op.value > 0.5f) acp.SetTrigger(op.name);
                    }

                    int ticks = Math.Max(1, step.ticks);
                    float dt = step.dt > 0 ? step.dt : 1f / 60f;
                    for (int t = 0; t < ticks; t++) graph.Evaluate(dt);

                    var sr = new StepResult { label = step.label ?? "" };
                    foreach (var (path, r) in renderers)
                    {
                        sr.active.Add(new EntryKV { key = path, value = r.gameObject.activeInHierarchy ? 1f : 0f });
                        sr.enabled.Add(new EntryKV { key = path, value = r.enabled ? 1f : 0f });
                        if (r is SkinnedMeshRenderer sk && sk.sharedMesh)
                        {
                            int bc = sk.sharedMesh.blendShapeCount;
                            for (int bi = 0; bi < bc; bi++)
                            {
                                float w = sk.GetBlendShapeWeight(bi);
                                if (Mathf.Abs(w) > 0.05f)
                                {
                                    sr.blendshapes.Add(new EntryKV { key = path + "|" + sk.sharedMesh.GetBlendShapeName(bi), value = w });
                                }
                            }
                        }
                    }
                    foreach (var wm in args.watchMaterials ?? Array.Empty<string>())
                    {
                        var parts = wm.Split('|');
                        if (parts.Length != 2) continue;
                        if (!rendererByPath.TryGetValue(parts[0], out var r)) continue;
                        r.GetPropertyBlock(propBlock);
                        float val = propBlock.HasFloat(parts[1])
                            ? propBlock.GetFloat(parts[1])
                            : (r.sharedMaterial && r.sharedMaterial.HasFloat(parts[1]) ? r.sharedMaterial.GetFloat(parts[1]) : float.NaN);
                        if (!float.IsNaN(val))
                            sr.materials.Add(new EntryKV { key = wm, value = val });
                    }
                    for (int pi = 0; pi < pCount; pi++)
                    {
                        var p = acp.GetParameter(pi);
                        float pv = 0f;
                        if (p.type == AnimatorControllerParameterType.Bool) pv = acp.GetBool(p.name) ? 1f : 0f;
                        else if (p.type == AnimatorControllerParameterType.Int) pv = acp.GetInteger(p.name);
                        else if (p.type == AnimatorControllerParameterType.Float) pv = acp.GetFloat(p.name);
                        sr.parameters.Add(new EntryKV { key = p.name, value = pv });
                    }
                    output.steps.Add(sr);
                }

                File.WriteAllText(args.outPath, JsonUtility.ToJson(output));
                Debug.Log("[PetpAnimatorDiffBridge] Evaluated " + output.steps.Count + " step(s) -> " + args.outPath);
            }
            finally
            {
                if (graph.IsValid()) graph.Destroy();
            }
        }
        finally
        {
            if (copy) UnityEngine.Object.DestroyImmediate(copy);
            if (root && root.activeSelf != wasActive) root.SetActive(wasActive);
        }
    }
}
