using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

// Compiles a preprocessed VRChat avatar's FX/Gesture/Additive AnimatorControllers,
// VRCExpressionParameters, and VRCExpressionsMenu into a flat, engine-independent IR
// (no recursive JsonUtility nesting) for PetPlay's native AV3 runtime VM.
public static class PetpAnimatorBridge
{
    [Serializable]
    public class DefaultPropDef
    {
        public string path;
        public string type;
        public string property;
        public float value;
    }

    [Serializable]
    public class AnimatorIR
    {
        public List<ParamDef> parameters = new List<ParamDef>();
        public List<MenuDef> menus = new List<MenuDef>(); // index 0 = root menu
        public List<MotionDef> motions = new List<MotionDef>();
        public List<LayerDef> layers = new List<LayerDef>();
        public List<DefaultPropDef> defaults = new List<DefaultPropDef>();
    }

    [Serializable]
    public class ParamDef
    {
        public string name;
        public string type; // Bool | Int | Float
        public float defaultValue;
        public bool saved;
        public bool synced;
    }

    [Serializable]
    public class MenuDef
    {
        public string name;
        public List<MenuItemDef> items = new List<MenuItemDef>();
    }

    [Serializable]
    public class MenuItemDef
    {
        public string name;
        public string type; // Button | Toggle | SubMenu | TwoAxisPuppet | FourAxisPuppet | RadialPuppet
        public string parameter;
        public float value;
        public string[] subParameters;
        public int subMenuIndex = -1;
    }

    [Serializable]
    public class LayerDef
    {
        public string playable; // FX | Gesture | Additive
        public string name;
        public float defaultWeight;
        public string blendingMode; // Override | Additive
        public int defaultState = -1;
        public List<StateDef> states = new List<StateDef>();
        public List<TransitionDef> entryTransitions = new List<TransitionDef>();
        public List<TransitionDef> anyStateTransitions = new List<TransitionDef>();
    }

    [Serializable]
    public class StateDef
    {
        public string name;
        public bool writeDefaultValues;
        public float speed = 1f;
        public string speedParameter;
        public string timeParameter;
        public int motionIndex = -1;
        public List<TransitionDef> transitions = new List<TransitionDef>();
        public List<DriverDef> drivers = new List<DriverDef>();
    }

    [Serializable]
    public class TransitionDef
    {
        public int toState = -1; // -1 = exit
        public bool hasExitTime;
        public float exitTime;
        public float duration;
        public List<ConditionDef> conditions = new List<ConditionDef>();
    }

    [Serializable]
    public class ConditionDef
    {
        public string parameter;
        public string mode; // If | IfNot | Greater | Less | Equals | NotEqual
        public float threshold;
    }

    [Serializable]
    public class DriverDef
    {
        public string type; // Set | Add | Random | Copy
        public string name;
        public string source;
        public float value;
        public float minValue;
        public float maxValue;
    }

    [Serializable]
    public class MotionDef
    {
        public string kind; // None | Clip | BlendTree
        public string name;
        public float length;
        public bool loop;
        public List<CurveDef> curves = new List<CurveDef>();
        public string blendType;
        public string blendParameter;
        public string blendParameterY;
        public List<BlendChildDef> children = new List<BlendChildDef>();
    }

    [Serializable]
    public class BlendChildDef
    {
        public float threshold;
        public float posX;
        public float posY;
        public string directBlendParameter;
        public int motionIndex = -1;
    }

    [Serializable]
    public class CurveDef
    {
        public string path;
        public string type;
        public string property;
        public float[] times;
        public float[] values;
        public float[] inTangents;
        public float[] outTangents;
    }

    static object GetFieldOrProp(object obj, string name)
    {
        if (obj == null) return null;
        var t = obj.GetType();
        var f = t.GetField(name);
        if (f != null) return f.GetValue(obj);
        var p = t.GetProperty(name);
        return p != null ? p.GetValue(obj) : null;
    }

    static int ExportMenu(object vrcMenu, AnimatorIR ir, Dictionary<object, int> menuMap)
    {
        if (vrcMenu == null) return -1;
        if (menuMap.TryGetValue(vrcMenu, out int existing)) return existing;
        int idx = ir.menus.Count;
        var md = new MenuDef { name = (vrcMenu as UnityEngine.Object)?.name ?? "Menu" };
        ir.menus.Add(md);
        menuMap[vrcMenu] = idx;

        var controls = GetFieldOrProp(vrcMenu, "controls") as System.Collections.IEnumerable;
        if (controls == null) return idx;
        foreach (var ctrl in controls)
        {
            if (ctrl == null) continue;
            var name = GetFieldOrProp(ctrl, "name") as string ?? "";
            var typeObj = GetFieldOrProp(ctrl, "type");
            var typeName = typeObj != null ? typeObj.ToString() : "Toggle";
            var paramObj = GetFieldOrProp(ctrl, "parameter");
            var paramName = GetFieldOrProp(paramObj, "name") as string ?? "";
            var valObj = GetFieldOrProp(ctrl, "value");
            float val = valObj is float vf ? vf : 1f;
            var subParams = new List<string>();
            if (GetFieldOrProp(ctrl, "subParameters") is System.Collections.IEnumerable spList)
            {
                foreach (var sp in spList)
                    subParams.Add(GetFieldOrProp(sp, "name") as string ?? "");
            }
            var subMenuObj = GetFieldOrProp(ctrl, "subMenu");
            int subIdx = subMenuObj != null ? ExportMenu(subMenuObj, ir, menuMap) : -1;
            md.items.Add(new MenuItemDef
            {
                name = name,
                type = typeName,
                parameter = paramName,
                value = val,
                subParameters = subParams.ToArray(),
                subMenuIndex = subIdx,
            });
        }
        return idx;
    }

    static int ExportMotion(Motion m, AnimatorIR ir, Dictionary<Motion, int> motionMap)
    {
        if (!m) return -1;
        if (motionMap.TryGetValue(m, out int existing)) return existing;
        int idx = ir.motions.Count;
        var md = new MotionDef { kind = "None", name = m.name ?? "" };
        ir.motions.Add(md);
        motionMap[m] = idx;

        if (m is AnimationClip clip)
        {
            md.kind = "Clip";
            md.length = clip.length;
            md.loop = clip.isLooping;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                if (curve == null || curve.length == 0) continue;
                var keys = curve.keys;
                var times = new float[keys.Length];
                var values = new float[keys.Length];
                var inTan = new float[keys.Length];
                var outTan = new float[keys.Length];
                for (int i = 0; i < keys.Length; i++)
                {
                    times[i] = keys[i].time;
                    values[i] = keys[i].value;
                    inTan[i] = float.IsInfinity(keys[i].inTangent) || float.IsNaN(keys[i].inTangent) ? 1e9f : keys[i].inTangent;
                    outTan[i] = float.IsInfinity(keys[i].outTangent) || float.IsNaN(keys[i].outTangent) ? 1e9f : keys[i].outTangent;
                }
                md.curves.Add(new CurveDef
                {
                    path = binding.path ?? "",
                    type = binding.type != null ? binding.type.Name : "",
                    property = binding.propertyName ?? "",
                    times = times,
                    values = values,
                    inTangents = inTan,
                    outTangents = outTan,
                });
            }
        }
        else if (m is BlendTree bt)
        {
            md.kind = "BlendTree";
            md.blendType = bt.blendType.ToString();
            md.blendParameter = bt.blendParameter ?? "";
            md.blendParameterY = bt.blendParameterY ?? "";
            foreach (var ch in bt.children)
            {
                md.children.Add(new BlendChildDef
                {
                    threshold = ch.threshold,
                    posX = ch.position.x,
                    posY = ch.position.y,
                    directBlendParameter = ch.directBlendParameter ?? "",
                    motionIndex = ExportMotion(ch.motion, ir, motionMap),
                });
            }
        }
        return idx;
    }

    static List<DriverDef> ExportDrivers(AnimatorState state)
    {
        var list = new List<DriverDef>();
        if (state.behaviours == null) return list;
        foreach (var bh in state.behaviours)
        {
            if (!bh || bh.GetType().Name != "VRCAvatarParameterDriver") continue;
            var ps = GetFieldOrProp(bh, "parameters") as System.Collections.IEnumerable;
            if (ps == null) continue;
            foreach (var p in ps)
            {
                if (p == null) continue;
                list.Add(new DriverDef
                {
                    type = GetFieldOrProp(p, "type")?.ToString() ?? "Set",
                    name = GetFieldOrProp(p, "name") as string ?? "",
                    source = GetFieldOrProp(p, "source") as string ?? "",
                    value = GetFieldOrProp(p, "value") is float vf ? vf : 0f,
                    minValue = GetFieldOrProp(p, "valueMin") is float mn ? mn : 0f,
                    maxValue = GetFieldOrProp(p, "valueMax") is float mx ? mx : 1f,
                });
            }
        }
        return list;
    }

    static void CollectStates(AnimatorStateMachine sm, List<AnimatorState> all, Dictionary<AnimatorState, int> index)
    {
        if (!sm) return;
        foreach (var cs in sm.states)
        {
            if (cs.state && !index.ContainsKey(cs.state))
            {
                index[cs.state] = all.Count;
                all.Add(cs.state);
            }
        }
        foreach (var sub in sm.stateMachines)
            CollectStates(sub.stateMachine, all, index);
    }

    static TransitionDef ExportBaseTransition(AnimatorTransitionBase tr, Dictionary<AnimatorState, int> index)
    {
        int toIdx = tr.destinationState != null && index.TryGetValue(tr.destinationState, out int i) ? i : -1;
        bool hasExit = tr is AnimatorStateTransition st && st.hasExitTime;
        float exitT = tr is AnimatorStateTransition st2 ? st2.exitTime : 0f;
        float dur = tr is AnimatorStateTransition st3 ? st3.duration : 0f;
        var td = new TransitionDef
        {
            toState = toIdx,
            hasExitTime = hasExit,
            exitTime = exitT,
            duration = dur,
        };
        foreach (var c in tr.conditions)
        {
            td.conditions.Add(new ConditionDef
            {
                parameter = c.parameter ?? "",
                mode = c.mode.ToString(),
                threshold = c.threshold,
            });
        }
        return td;
    }

    static void ExportController(
        AnimatorController ctrl,
        string playableName,
        AnimatorIR ir,
        Dictionary<string, ParamDef> paramMap,
        Dictionary<Motion, int> motionMap)
    {
        if (!ctrl) return;
        foreach (var p in ctrl.parameters)
        {
            if (paramMap.ContainsKey(p.name)) continue;
            float defVal = p.type == AnimatorControllerParameterType.Bool ? (p.defaultBool ? 1f : 0f)
                : p.type == AnimatorControllerParameterType.Int ? p.defaultInt
                : p.defaultFloat;
            var pd = new ParamDef
            {
                name = p.name,
                type = p.type.ToString(),
                defaultValue = defVal,
                saved = false,
                synced = false,
            };
            paramMap[p.name] = pd;
            ir.parameters.Add(pd);
        }

        foreach (var layer in ctrl.layers)
        {
            if (layer.stateMachine == null) continue;
            var allStates = new List<AnimatorState>();
            var index = new Dictionary<AnimatorState, int>();
            CollectStates(layer.stateMachine, allStates, index);
            if (allStates.Count == 0) continue;

            int defIdx = layer.stateMachine.defaultState != null && index.TryGetValue(layer.stateMachine.defaultState, out int di)
                ? di : 0;
            var ld = new LayerDef
            {
                playable = playableName,
                name = layer.name ?? "",
                defaultWeight = layer.defaultWeight,
                blendingMode = layer.blendingMode.ToString(),
                defaultState = defIdx,
            };
            foreach (var st in allStates)
            {
                var sd = new StateDef
                {
                    name = st.name ?? "",
                    writeDefaultValues = st.writeDefaultValues,
                    speed = st.speed,
                    speedParameter = st.speedParameterActive ? (st.speedParameter ?? "") : "",
                    timeParameter = st.timeParameterActive ? (st.timeParameter ?? "") : "",
                    motionIndex = ExportMotion(st.motion, ir, motionMap),
                    drivers = ExportDrivers(st),
                };
                foreach (var tr in st.transitions)
                    sd.transitions.Add(ExportBaseTransition(tr, index));
                ld.states.Add(sd);
            }
            foreach (var tr in layer.stateMachine.entryTransitions)
                ld.entryTransitions.Add(ExportBaseTransition(tr, index));
            foreach (var tr in layer.stateMachine.anyStateTransitions)
                ld.anyStateTransitions.Add(ExportBaseTransition(tr, index));
            ir.layers.Add(ld);
        }
    }

    public static AnimatorIR Export(GameObject root)
    {
        var ir = new AnimatorIR();
        var desc = root.GetComponent("VRCAvatarDescriptor");
        if (!desc) return ir;
        var paramMap = new Dictionary<string, ParamDef>(StringComparer.Ordinal);
        var menuMap = new Dictionary<object, int>();
        var motionMap = new Dictionary<Motion, int>();

        var exprParams = GetFieldOrProp(desc, "expressionParameters");
        if (GetFieldOrProp(exprParams, "parameters") is System.Collections.IEnumerable epList)
        {
            foreach (var ep in epList)
            {
                var name = GetFieldOrProp(ep, "name") as string;
                if (string.IsNullOrEmpty(name) || paramMap.ContainsKey(name)) continue;
                var pd = new ParamDef
                {
                    name = name,
                    type = GetFieldOrProp(ep, "valueType")?.ToString() ?? "Float",
                    defaultValue = GetFieldOrProp(ep, "defaultValue") is float dv ? dv : 0f,
                    saved = GetFieldOrProp(ep, "saved") is bool sv && sv,
                    synced = GetFieldOrProp(ep, "networkSynced") is bool ns && ns,
                };
                paramMap[name] = pd;
                ir.parameters.Add(pd);
            }
        }

        var exprMenu = GetFieldOrProp(desc, "expressionsMenu");
        if (exprMenu != null) ExportMenu(exprMenu, ir, menuMap);

        var baseLayers = GetFieldOrProp(desc, "baseAnimationLayers") as System.Collections.IEnumerable;
        if (baseLayers != null)
        {
            foreach (var bl in baseLayers)
            {
                var layerType = GetFieldOrProp(bl, "type")?.ToString() ?? "";
                if (layerType != "FX" && layerType != "Gesture" && layerType != "Additive") continue;
                var isDefault = GetFieldOrProp(bl, "isDefault") is bool id && id;
                if (isDefault) continue;
                var ctrl = GetFieldOrProp(bl, "animatorController") as AnimatorController;
                if (ctrl) ExportController(ctrl, layerType, ir, paramMap, motionMap);
            }
        }

        // Record actual rest defaults from the preprocessed hierarchy for every animated m_IsActive path
        // so Write Defaults restores Modular Avatar toggles accurately.
        var seenDefaults = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in ir.motions)
        {
            if (m.curves == null) continue;
            foreach (var c in m.curves)
            {
                if (c.property != "m_IsActive" || string.IsNullOrEmpty(c.path)) continue;
                var key = c.path + "|GameObject|m_IsActive";
                if (!seenDefaults.Add(key)) continue;
                var tr = root.transform.Find(c.path);
                if (tr)
                {
                    ir.defaults.Add(new DefaultPropDef
                    {
                        path = c.path,
                        type = "GameObject",
                        property = "m_IsActive",
                        value = tr.gameObject.activeSelf ? 1f : 0f,
                    });
                }
            }
        }

        Debug.Log($"[PetpAnimatorBridge] Exported AV3 IR: {ir.parameters.Count} params, {ir.menus.Count} menus, {ir.motions.Count} motions, {ir.layers.Count} layers, {ir.defaults.Count} defaults");
        return ir;
    }
}
