using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Generic, lossless Unity object & SerializedProperty bridge for the warm worker.
// Lets PetPlay and agents inspect any GameObject/Component on the avatar and read/write
// arbitrary serialized properties by path + type + propertyPath without custom C# per component.
public static class PetpObjectBridge
{
    [Serializable]
    class InspectArgs
    {
        public string scene = "";
        public string outPath = "";
        public string path = ""; // relative to avatar root; "" = root
        public string query = ""; // optional substring search across hierarchy
        public string componentType = ""; // optional filter
        public bool includeProperties = true;
        public int maxPropsPerComponent = 120;
    }

    [Serializable]
    class PropEntry
    {
        public string path;
        public string type;
        public string value;
    }

    [Serializable]
    class ComponentEntry
    {
        public string type;
        public string fullType;
        public int index;
        public string globalId;
        public bool enabled = true;
        public List<PropEntry> properties = new List<PropEntry>();
    }

    [Serializable]
    class ObjectEntry
    {
        public string name;
        public string path;
        public string globalId;
        public bool activeSelf;
        public bool activeInHierarchy;
        public List<string> children = new List<string>();
        public List<ComponentEntry> components = new List<ComponentEntry>();
    }

    [Serializable]
    class InspectOutput
    {
        public int version = 1;
        public string scene;
        public string root;
        public List<ObjectEntry> objects = new List<ObjectEntry>();
    }

    [Serializable]
    class PropertyEdit
    {
        public string path;
        public string componentType; // "GameObject" for m_IsActive, else component class name
        public int componentIndex = 0;
        public string propertyPath;
        public string value; // JSON-encoded or scalar string (e.g. "0.5", "true", "[1,2,3]", "hello")
    }

    [Serializable]
    class WriteArgs
    {
        public string scene = "";
        public string outPath = "";
        public bool save = false;
        public PropertyEdit[] edits;
    }

    [Serializable]
    class EditResult
    {
        public string path;
        public string componentType;
        public string propertyPath;
        public bool ok;
        public string before;
        public string after;
        public string error;
    }

    [Serializable]
    class WriteOutput
    {
        public int version = 1;
        public bool saved;
        public List<EditResult> results = new List<EditResult>();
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

    static Transform ResolvePath(GameObject root, string relPath)
    {
        if (string.IsNullOrEmpty(relPath)) return root.transform;
        return root.transform.Find(relPath);
    }

    static string FormatProp(SerializedProperty p)
    {
        switch (p.propertyType)
        {
            case SerializedPropertyType.Integer: return p.intValue.ToString();
            case SerializedPropertyType.Boolean: return p.boolValue ? "true" : "false";
            case SerializedPropertyType.Float: return p.floatValue.ToString("G7");
            case SerializedPropertyType.String: return p.stringValue ?? "";
            case SerializedPropertyType.Enum:
                return (p.enumValueIndex >= 0 && p.enumValueIndex < p.enumDisplayNames.Length)
                    ? $"{p.enumValueIndex}:{p.enumDisplayNames[p.enumValueIndex]}"
                    : p.enumValueIndex.ToString();
            case SerializedPropertyType.Color:
                var c = p.colorValue;
                return $"[{c.r:G6},{c.g:G6},{c.b:G6},{c.a:G6}]";
            case SerializedPropertyType.Vector2:
                var v2 = p.vector2Value;
                return $"[{v2.x:G6},{v2.y:G6}]";
            case SerializedPropertyType.Vector3:
                var v3 = p.vector3Value;
                return $"[{v3.x:G6},{v3.y:G6},{v3.z:G6}]";
            case SerializedPropertyType.Vector4:
                var v4 = p.vector4Value;
                return $"[{v4.x:G6},{v4.y:G6},{v4.z:G6},{v4.w:G6}]";
            case SerializedPropertyType.Quaternion:
                var q = p.quaternionValue;
                return $"[{q.x:G6},{q.y:G6},{q.z:G6},{q.w:G6}]";
            case SerializedPropertyType.ObjectReference:
                return p.objectReferenceValue
                    ? $"{p.objectReferenceValue.GetType().Name}:{p.objectReferenceValue.name}"
                    : "null";
            case SerializedPropertyType.LayerMask: return p.intValue.ToString();
            case SerializedPropertyType.ArraySize: return p.intValue.ToString();
            default: return p.propertyType.ToString();
        }
    }

    static float[] ParseFloatArray(string raw)
    {
        var s = (raw ?? "").Trim().Trim('[', ']');
        if (string.IsNullOrEmpty(s)) return Array.Empty<float>();
        var parts = s.Split(',');
        var res = new float[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            res[i] = float.Parse(parts[i].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        return res;
    }

    static bool ApplyPropValue(SerializedProperty p, string raw, out string error)
    {
        error = "";
        try
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.LayerMask:
                    p.intValue = int.Parse(raw.Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                case SerializedPropertyType.Boolean:
                    var lo = raw.Trim().ToLowerInvariant();
                    p.boolValue = lo == "true" || lo == "1";
                    return true;
                case SerializedPropertyType.Float:
                    p.floatValue = float.Parse(raw.Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                case SerializedPropertyType.String:
                    p.stringValue = raw;
                    return true;
                case SerializedPropertyType.Enum:
                    if (int.TryParse(raw.Trim(), out int ei))
                    {
                        p.enumValueIndex = ei;
                        return true;
                    }
                    for (int i = 0; i < p.enumNames.Length; i++)
                    {
                        if (string.Equals(p.enumNames[i], raw.Trim(), StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.enumDisplayNames[i], raw.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            p.enumValueIndex = i;
                            return true;
                        }
                    }
                    error = "Unknown enum value: " + raw;
                    return false;
                case SerializedPropertyType.Color:
                    var cf = ParseFloatArray(raw);
                    if (cf.Length < 3) { error = "Color needs [r,g,b(,a)]"; return false; }
                    p.colorValue = new Color(cf[0], cf[1], cf[2], cf.Length > 3 ? cf[3] : 1f);
                    return true;
                case SerializedPropertyType.Vector2:
                    var v2 = ParseFloatArray(raw);
                    if (v2.Length < 2) { error = "Vector2 needs [x,y]"; return false; }
                    p.vector2Value = new Vector2(v2[0], v2[1]);
                    return true;
                case SerializedPropertyType.Vector3:
                    var v3 = ParseFloatArray(raw);
                    if (v3.Length < 3) { error = "Vector3 needs [x,y,z]"; return false; }
                    p.vector3Value = new Vector3(v3[0], v3[1], v3[2]);
                    return true;
                case SerializedPropertyType.Vector4:
                    var v4 = ParseFloatArray(raw);
                    if (v4.Length < 4) { error = "Vector4 needs [x,y,z,w]"; return false; }
                    p.vector4Value = new Vector4(v4[0], v4[1], v4[2], v4[3]);
                    return true;
                case SerializedPropertyType.Quaternion:
                    var qf = ParseFloatArray(raw);
                    if (qf.Length < 4) { error = "Quaternion needs [x,y,z,w]"; return false; }
                    p.quaternionValue = new Quaternion(qf[0], qf[1], qf[2], qf[3]);
                    return true;
                default:
                    error = "Unsupported SerializedPropertyType: " + p.propertyType;
                    return false;
            }
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    static ObjectEntry DumpObject(Transform tr, Transform root, InspectArgs args)
    {
        var go = tr.gameObject;
        var entry = new ObjectEntry
        {
            name = go.name,
            path = tr == root ? "" : AnimationUtility.CalculateTransformPath(tr, root),
            globalId = GlobalObjectId.GetGlobalObjectIdSlow(go).ToString(),
            activeSelf = go.activeSelf,
            activeInHierarchy = go.activeInHierarchy,
        };
        for (int i = 0; i < tr.childCount; i++)
            entry.children.Add(AnimationUtility.CalculateTransformPath(tr.GetChild(i), root));

        var typeCounts = new Dictionary<string, int>();
        foreach (var comp in go.GetComponents<Component>())
        {
            if (!comp) continue;
            var tn = comp.GetType().Name;
            typeCounts.TryGetValue(tn, out int idx);
            typeCounts[tn] = idx + 1;
            if (!string.IsNullOrEmpty(args.componentType) &&
                !tn.Equals(args.componentType, StringComparison.OrdinalIgnoreCase))
                continue;

            var ce = new ComponentEntry
            {
                type = tn,
                fullType = comp.GetType().FullName ?? tn,
                index = idx,
                globalId = GlobalObjectId.GetGlobalObjectIdSlow(comp).ToString(),
                enabled = !(comp is Behaviour bh) || bh.enabled,
            };

            if (args.includeProperties)
            {
                var so = new SerializedObject(comp);
                var it = so.GetIterator();
                bool enterChildren = true;
                int count = 0;
                int maxProps = args.maxPropsPerComponent > 0 ? args.maxPropsPerComponent : 120;
                while (it.NextVisible(enterChildren) && count < maxProps)
                {
                    // Skip huge arrays (e.g. mesh weights/vertices) while still reporting ArraySize
                    if (it.isArray && it.propertyType != SerializedPropertyType.String && it.arraySize > 32)
                    {
                        ce.properties.Add(new PropEntry
                        {
                            path = it.propertyPath,
                            type = $"Array[{it.arraySize}]",
                            value = $"<{it.arraySize} elements>",
                        });
                        enterChildren = false;
                        count++;
                        continue;
                    }
                    enterChildren = true;
                    if (it.propertyType == SerializedPropertyType.Generic) continue;
                    ce.properties.Add(new PropEntry
                    {
                        path = it.propertyPath,
                        type = it.propertyType.ToString(),
                        value = FormatProp(it),
                    });
                    count++;
                }
            }
            entry.components.Add(ce);
        }
        return entry;
    }

    public static void Inspect(string argJson)
    {
        var args = JsonUtility.FromJson<InspectArgs>(argJson ?? "{}");
        if (string.IsNullOrEmpty(args.outPath))
            throw new ArgumentException("outPath is required");
        var dir = Path.GetDirectoryName(args.outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var root = EnsureAvatarRoot(args.scene);
        var output = new InspectOutput
        {
            scene = EditorSceneManager.GetActiveScene().path,
            root = root.name,
        };

        if (!string.IsNullOrEmpty(args.query))
        {
            var q = args.query.ToLowerInvariant();
            foreach (var tr in root.GetComponentsInChildren<Transform>(true))
            {
                var rel = tr == root.transform ? "" : AnimationUtility.CalculateTransformPath(tr, root.transform);
                bool nameHit = tr.name.ToLowerInvariant().Contains(q) || rel.ToLowerInvariant().Contains(q);
                bool compHit = false;
                if (!nameHit && !string.IsNullOrEmpty(args.componentType))
                {
                    foreach (var c in tr.GetComponents<Component>())
                    {
                        if (c && c.GetType().Name.Equals(args.componentType, StringComparison.OrdinalIgnoreCase))
                        {
                            compHit = true;
                            break;
                        }
                    }
                }
                if (nameHit || compHit)
                {
                    output.objects.Add(DumpObject(tr, root.transform, args));
                    if (output.objects.Count >= 32) break;
                }
            }
        }
        else
        {
            var tr = ResolvePath(root, args.path);
            if (!tr) throw new InvalidOperationException("Transform not found: " + args.path);
            output.objects.Add(DumpObject(tr, root.transform, args));
        }

        File.WriteAllText(args.outPath, JsonUtility.ToJson(output));
        Debug.Log("[PetpObjectBridge] Inspected " + output.objects.Count + " object(s) -> " + args.outPath);
    }

    public static void WriteProperties(string argJson)
    {
        var args = JsonUtility.FromJson<WriteArgs>(argJson ?? "{}");
        if (string.IsNullOrEmpty(args.outPath))
            throw new ArgumentException("outPath is required");
        var dir = Path.GetDirectoryName(args.outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var root = EnsureAvatarRoot(args.scene);
        var output = new WriteOutput();
        bool anyChanged = false;

        foreach (var edit in args.edits ?? Array.Empty<PropertyEdit>())
        {
            var res = new EditResult
            {
                path = edit.path ?? "",
                componentType = edit.componentType ?? "",
                propertyPath = edit.propertyPath ?? "",
            };
            var tr = ResolvePath(root, edit.path);
            if (!tr)
            {
                res.error = "Transform not found: " + edit.path;
                output.results.Add(res);
                continue;
            }

            if (string.Equals(edit.componentType, "GameObject", StringComparison.OrdinalIgnoreCase) &&
                edit.propertyPath == "m_IsActive")
            {
                res.before = tr.gameObject.activeSelf ? "true" : "false";
                bool next = edit.value == "1" || string.Equals(edit.value, "true", StringComparison.OrdinalIgnoreCase);
                tr.gameObject.SetActive(next);
                EditorUtility.SetDirty(tr.gameObject);
                res.after = tr.gameObject.activeSelf ? "true" : "false";
                res.ok = true;
                anyChanged = true;
                output.results.Add(res);
                continue;
            }

            Component target = null;
            int seen = 0;
            foreach (var c in tr.GetComponents<Component>())
            {
                if (!c) continue;
                if (c.GetType().Name.Equals(edit.componentType, StringComparison.OrdinalIgnoreCase))
                {
                    if (seen == edit.componentIndex) { target = c; break; }
                    seen++;
                }
            }
            if (!target)
            {
                res.error = $"Component {edit.componentType}[{edit.componentIndex}] not found on {edit.path}";
                output.results.Add(res);
                continue;
            }

            var so = new SerializedObject(target);
            var prop = so.FindProperty(edit.propertyPath);
            if (prop == null)
            {
                res.error = $"Property '{edit.propertyPath}' not found on {edit.componentType}";
                output.results.Add(res);
                continue;
            }
            res.before = FormatProp(prop);
            if (!ApplyPropValue(prop, edit.value ?? "", out string err))
            {
                res.error = err;
                output.results.Add(res);
                continue;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(target);
            so.Update();
            res.after = FormatProp(so.FindProperty(edit.propertyPath));
            res.ok = true;
            anyChanged = true;
            output.results.Add(res);
        }

        if (args.save && anyChanged)
        {
            var scene = EditorSceneManager.GetActiveScene();
            EditorSceneManager.MarkSceneDirty(scene);
            output.saved = EditorSceneManager.SaveScene(scene);
        }

        File.WriteAllText(args.outPath, JsonUtility.ToJson(output));
        Debug.Log("[PetpObjectBridge] Applied " + output.results.Count + " edit(s), saved=" + output.saved);
    }
}
