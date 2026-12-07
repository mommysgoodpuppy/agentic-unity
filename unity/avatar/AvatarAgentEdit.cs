// Generic JSON-driven scene & asset editor for the persistent warm Unity worker.
// Runs routine avatar edits (materials, toggles, blendshapes, MA sync/shape-changers,
// PhysBone colliders, serialized properties, read-only inspection) WITHOUT editing C#
// or triggering a Unity domain reload — keeping in-memory editor caches warm.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using nadena.dev.modular_avatar.core;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

public static class AvatarAgentEdit
{
    [Serializable]
    public class EditBatch
    {
        public string scene = "";
        public bool save = true;
        public EditOp[] ops = new EditOp[0];
    }

    [Serializable]
    public class EditOp
    {
        public string op = "";          // set-material | set-mat-prop | set-active | set-blendshape | set-prop | add-blendshape-sync | add-shape-changer | ensure-collider | inspect | import-asset
        public string path = "";        // relative to avatar root ("" = avatar root)
        public string refPath = "";     // reference object path (e.g. "Sotai")
        public string component = "";   // component type name for set-prop
        public string name = "";        // blendshape name, collider child name, or material match substring
        public string prop = "";        // shader property or SerializedProperty path
        public string asset = "";       // asset path (Assets/...)
        public string shape = "Capsule";// collider shape: Capsule | Sphere | Plane
        public string valueType = "";   // bool | int | float | string | vec3 | color | tex
        public int slot = -1;           // material slot index (-1 = match by `name`)
        public bool boolVal = false;
        public int intVal = 0;
        public float floatVal = 0f;
        public string strVal = "";
        public float[] vec = new float[0]; // [x,y,z] or [r,g,b,a]
        public float[] worldPos = new float[0];
        public float[] worldEuler = new float[0];
        public float radius = 0.05f;
        public float height = 0.15f;
        public bool insideBounds = false;
        public string[] linkPhysBones = new string[0];
    }

    static void Log(string s) => Debug.Log("[AvatarAgentEdit] " + s);

    static GameObject FindAvatar(Scene scene) =>
        scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<VRCAvatarDescriptor>(true)).Single().gameObject;

    static Transform Find(Transform root, string path)
    {
        if (string.IsNullOrEmpty(path)) return root;
        var t = root.Find(path);
        if (t == null) throw new InvalidOperationException("Object not found under avatar: " + path);
        return t;
    }

    static Color ToColor(float[] v) => v != null && v.Length >= 3
        ? new Color(v[0], v[1], v[2], v.Length >= 4 ? v[3] : 1f)
        : Color.white;

    static Vector3 ToVec3(float[] v) => v != null && v.Length >= 3
        ? new Vector3(v[0], v[1], v[2])
        : Vector3.zero;

    public static void RunJson(string jsonOrPath)
    {
        string json = (!string.IsNullOrEmpty(jsonOrPath) && File.Exists(jsonOrPath))
            ? File.ReadAllText(jsonOrPath)
            : jsonOrPath;
        var batch = JsonUtility.FromJson<EditBatch>(json) ?? throw new ArgumentException("Invalid edit JSON");
        bool hasScene = !string.IsNullOrEmpty(batch.scene);
        Scene scene = default;
        Transform root = null;
        if (hasScene)
        {
            scene = EditorSceneManager.OpenScene(batch.scene, OpenSceneMode.Single);
            root = FindAvatar(scene).transform;
        }

        bool dirtyScene = false;
        bool dirtyAssets = false;
        foreach (var op in batch.ops ?? Array.Empty<EditOp>())
        {
            if (op == null || string.IsNullOrEmpty(op.op)) continue;
            switch (op.op)
            {
                case "import-asset":
                    AssetDatabase.ImportAsset(op.asset, ImportAssetOptions.ForceSynchronousImport);
                    Log("Imported asset: " + op.asset);
                    break;

                case "set-mat-prop":
                {
                    var m = AssetDatabase.LoadAssetAtPath<Material>(op.asset)
                        ?? throw new InvalidOperationException("Material not found: " + op.asset);
                    switch (op.valueType)
                    {
                        case "float": m.SetFloat(op.prop, op.floatVal); break;
                        case "int": m.SetInt(op.prop, op.intVal); break;
                        case "color": m.SetColor(op.prop, ToColor(op.vec)); break;
                        case "tex":
                            var tex = string.IsNullOrEmpty(op.strVal) ? null : AssetDatabase.LoadAssetAtPath<Texture>(op.strVal);
                            m.SetTexture(op.prop, tex);
                            break;
                        default: throw new ArgumentException("Unsupported set-mat-prop valueType: " + op.valueType);
                    }
                    EditorUtility.SetDirty(m);
                    dirtyAssets = true;
                    Log($"Updated {op.asset}.{op.prop}");
                    break;
                }

                case "set-material":
                {
                    var r = Find(root, op.path).GetComponent<Renderer>()
                        ?? throw new InvalidOperationException("No Renderer on " + op.path);
                    var mat = AssetDatabase.LoadAssetAtPath<Material>(op.asset)
                        ?? throw new InvalidOperationException("Material not found: " + op.asset);
                    var mats = r.sharedMaterials;
                    int changed = 0;
                    if (op.slot >= 0)
                    {
                        if (op.slot >= mats.Length) throw new ArgumentOutOfRangeException("slot");
                        mats[op.slot] = mat;
                        changed = 1;
                    }
                    else
                    {
                        for (int i = 0; i < mats.Length; i++)
                        {
                            var mp = mats[i] != null ? AssetDatabase.GetAssetPath(mats[i]) : "";
                            if (string.IsNullOrEmpty(op.name) ||
                                (mats[i] != null && (mats[i].name.IndexOf(op.name, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                     mp.IndexOf(op.name, StringComparison.OrdinalIgnoreCase) >= 0)))
                            {
                                mats[i] = mat;
                                changed++;
                            }
                        }
                    }
                    if (changed == 0) throw new InvalidOperationException($"No material slots matched '{op.name}' on {op.path}");
                    r.sharedMaterials = mats;
                    EditorUtility.SetDirty(r);
                    dirtyScene = true;
                    Log($"Set {changed} material slot(s) on {op.path} -> {op.asset}");
                    break;
                }

                case "set-active":
                {
                    var go = Find(root, op.path).gameObject;
                    go.SetActive(op.boolVal);
                    EditorUtility.SetDirty(go);
                    dirtyScene = true;
                    Log($"SetActive({op.boolVal}) on {op.path}");
                    break;
                }

                case "set-blendshape":
                {
                    var smr = Find(root, op.path).GetComponent<SkinnedMeshRenderer>()
                        ?? throw new InvalidOperationException("No SkinnedMeshRenderer on " + op.path);
                    int idx = smr.sharedMesh.GetBlendShapeIndex(op.name);
                    if (idx < 0) throw new InvalidOperationException($"Blendshape '{op.name}' not found on {op.path}");
                    smr.SetBlendShapeWeight(idx, op.floatVal);
                    EditorUtility.SetDirty(smr);
                    dirtyScene = true;
                    Log($"SetBlendShape {op.path}.{op.name} = {op.floatVal}");
                    break;
                }

                case "set-prop":
                {
                    var go = Find(root, op.path).gameObject;
                    var comp = go.GetComponents<Component>()
                        .FirstOrDefault(c => c != null && (c.GetType().Name == op.component || c.GetType().FullName == op.component))
                        ?? throw new InvalidOperationException($"Component '{op.component}' not found on {op.path}");
                    var so = new SerializedObject(comp);
                    var p = so.FindProperty(op.prop)
                        ?? throw new InvalidOperationException($"Property '{op.prop}' not found on {op.component}");
                    switch (op.valueType)
                    {
                        case "bool": p.boolValue = op.boolVal; break;
                        case "int": p.intValue = op.intVal; break;
                        case "float": p.floatValue = op.floatVal; break;
                        case "string": p.stringValue = op.strVal; break;
                        case "vec3": p.vector3Value = ToVec3(op.vec); break;
                        case "color": p.colorValue = ToColor(op.vec); break;
                        default: throw new ArgumentException("Unsupported set-prop valueType: " + op.valueType);
                    }
                    so.ApplyModifiedPropertiesWithoutUndo();
                    EditorUtility.SetDirty(comp);
                    dirtyScene = true;
                    Log($"Set {op.path}.{op.component}.{op.prop}");
                    break;
                }

                case "add-blendshape-sync":
                {
                    var target = Find(root, op.path).gameObject;
                    var refGo = Find(root, string.IsNullOrEmpty(op.refPath) ? "Sotai" : op.refPath).gameObject;
                    var sync = target.GetComponent<ModularAvatarBlendshapeSync>() ?? target.AddComponent<ModularAvatarBlendshapeSync>();
                    if (sync.Bindings == null) sync.Bindings = new List<BlendshapeBinding>();
                    if (!sync.Bindings.Any(b => b.Blendshape == op.name && (string.IsNullOrEmpty(b.LocalBlendshape) || b.LocalBlendshape == op.name)))
                    {
                        var r = new AvatarObjectReference(); r.Set(refGo);
                        sync.Bindings.Add(new BlendshapeBinding { ReferenceMesh = r, Blendshape = op.name, LocalBlendshape = op.name });
                        EditorUtility.SetDirty(sync);
                        dirtyScene = true;
                        Log($"Added BlendshapeSync on {op.path}: {refGo.name}.{op.name}");
                    }
                    else Log($"Already synced {op.path}: {op.name}");
                    break;
                }

                case "add-shape-changer":
                {
                    var target = Find(root, op.path).gameObject;
                    var refGo = Find(root, string.IsNullOrEmpty(op.refPath) ? "Sotai" : op.refPath).gameObject;
                    var sc = target.GetComponent<ModularAvatarShapeChanger>() ?? target.AddComponent<ModularAvatarShapeChanger>();
                    if (sc.Shapes == null) sc.Shapes = new List<ChangedShape>();
                    var existing = sc.Shapes.FirstOrDefault(s => s.ShapeName == op.name && s.Object?.Get(sc) == refGo);
                    if (existing != null) existing.Value = op.floatVal;
                    else
                    {
                        var r = new AvatarObjectReference(); r.Set(refGo);
                        sc.Shapes.Add(new ChangedShape { Object = r, ShapeName = op.name, ChangeType = ShapeChangeType.Set, Value = op.floatVal });
                    }
                    EditorUtility.SetDirty(sc);
                    dirtyScene = true;
                    Log($"Set ShapeChanger on {op.path}: {refGo.name}.{op.name}={op.floatVal}");
                    break;
                }

                case "ensure-collider":
                {
                    var parent = Find(root, op.path);
                    var existingTr = parent.Find(op.name);
                    var colGo = existingTr != null ? existingTr.gameObject : new GameObject(op.name);
                    if (existingTr == null) colGo.transform.SetParent(parent, false);
                    if (op.worldPos != null && op.worldPos.Length >= 3) colGo.transform.position = ToVec3(op.worldPos);
                    if (op.worldEuler != null && op.worldEuler.Length >= 3) colGo.transform.rotation = Quaternion.Euler(ToVec3(op.worldEuler));
                    var col = colGo.GetComponent<VRCPhysBoneCollider>() ?? colGo.AddComponent<VRCPhysBoneCollider>();
                    col.rootTransform = colGo.transform;
                    col.shapeType = (VRCPhysBoneColliderBase.ShapeType)Enum.Parse(typeof(VRCPhysBoneColliderBase.ShapeType), op.shape, true);
                    col.radius = op.radius;
                    col.height = op.height;
                    col.position = Vector3.zero;
                    col.rotation = Quaternion.identity;
                    col.insideBounds = op.insideBounds;
                    EditorUtility.SetDirty(col);
                    foreach (var pbPath in op.linkPhysBones ?? Array.Empty<string>())
                    {
                        var pb = Find(root, pbPath).GetComponent<VRCPhysBoneBase>()
                            ?? throw new InvalidOperationException("No PhysBone on " + pbPath);
                        if (pb.colliders == null) pb.colliders = new List<VRCPhysBoneColliderBase>();
                        pb.colliders.RemoveAll(c => c == null);
                        if (!pb.colliders.Contains(col)) pb.colliders.Add(col);
                        EditorUtility.SetDirty(pb);
                    }
                    dirtyScene = true;
                    Log($"Ensured collider {op.path}/{op.name} ({op.shape}, r={op.radius}, h={op.height})");
                    break;
                }

                case "inspect":
                {
                    var tr = Find(root, op.path);
                    var comps = tr.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name).ToArray();
                    Log($"Inspect '{op.path}' activeSelf={tr.gameObject.activeSelf} activeInHierarchy={tr.gameObject.activeInHierarchy} comps=[{string.Join(", ", comps)}]");
                    var r = tr.GetComponent<Renderer>();
                    if (r != null)
                    {
                        for (int i = 0; i < r.sharedMaterials.Length; i++)
                        {
                            var m = r.sharedMaterials[i];
                            Log($"  mat[{i}]: '{(m ? m.name : "null")}' ({(m ? AssetDatabase.GetAssetPath(m) : "")}) shader='{(m && m.shader ? m.shader.name : "")}'");
                        }
                    }
                    var smr = tr.GetComponent<SkinnedMeshRenderer>();
                    if (smr != null && smr.sharedMesh != null)
                    {
                        var nz = Enumerable.Range(0, smr.sharedMesh.blendShapeCount)
                            .Select(i => (n: smr.sharedMesh.GetBlendShapeName(i), w: smr.GetBlendShapeWeight(i)))
                            .Where(x => Math.Abs(x.w) > 1e-4f).Select(x => $"{x.n}={x.w:0.#}").ToArray();
                        Log($"  mesh='{smr.sharedMesh.name}' tris={smr.sharedMesh.triangles.Length / 3} shapes={smr.sharedMesh.blendShapeCount} nonZero=[{string.Join(", ", nz)}]");
                    }
                    break;
                }

                default:
                    throw new ArgumentException("Unknown edit op: " + op.op);
            }
        }

        if (dirtyAssets) AssetDatabase.SaveAssets();
        if (hasScene && batch.save && dirtyScene)
        {
            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene)) throw new IOException("Save failed: " + batch.scene);
            Log("Saved " + batch.scene);
        }
        Log("DONE edit");
    }
}
