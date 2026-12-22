using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;

// Editor-only reflection exporter for VRC Constraints, Unity Constraints, and VRC Contacts.
// Avoids hard compile dependencies on VRChat Dynamics assemblies.
public static class PetpDynamicsBridge
{
    [Serializable]
    public class ConstraintSourceData
    {
        public int bone = -1;
        public float weight = 1f;
        public float[] parentPosOffset;
        public float[] parentRotOffset;
    }

    [Serializable]
    public class ConstraintData
    {
        public string kind; // Position | Rotation | Scale | Parent | Aim
        public string type; // Exact C# type name (e.g. VRCRotationConstraint, RotationConstraint)
        public string path;
        public int targetBone = -1;
        public bool enabled = true;
        public bool isActive = true;
        public float weight = 1f;
        public bool freezeToWorld;
        public int axes = 7; // X=1, Y=2, Z=4
        public int rotAxes = 7;
        public float[] positionAtRest;
        public float[] rotationAtRest;
        public float[] scaleAtRest;
        public float[] positionOffset;
        public float[] rotationOffset;
        public float[] scaleOffset;
        public float[] aimAxis;
        public float[] upAxis;
        public List<ConstraintSourceData> sources = new List<ConstraintSourceData>();
    }

    [Serializable]
    public class ContactSenderData
    {
        public string name, path;
        public int bone = -1;
        public int shapeType;
        public float radius = 0.05f, height;
        public float[] position, rotation;
        public string[] collisionTags;
        public bool enabled = true;
    }

    [Serializable]
    public class ContactReceiverData
    {
        public string name, path;
        public int bone = -1;
        public int shapeType;
        public float radius = 0.05f, height;
        public float[] position, rotation;
        public string[] collisionTags;
        public int receiverType; // 0=Constant, 1=OnEnter, 2=Proximity
        public string parameter = "";
        public string shaderParameter = ""; // "Write to Shaders": materials get the contacts as _VRChatContact_*_<name>
        public float minVelocity;
        public bool allowSelf = true, allowOthers = true, localOnly;
        public bool enabled = true;
    }

    static object GetMember(object obj, string name)
    {
        if (obj == null) return null;
        var t = obj.GetType();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var f = t.GetField(name, flags);
        if (f != null) return f.GetValue(obj);
        var p = t.GetProperty(name, flags);
        if (p != null && p.GetIndexParameters().Length == 0)
        {
            try { return p.GetValue(obj); } catch { return null; }
        }
        return null;
    }

    static float GetFloat(object obj, string name, float def = 0f)
    {
        var v = GetMember(obj, name);
        if (v is float f) return f;
        if (v is double d) return (float)d;
        if (v is int i) return i;
        return def;
    }

    static bool GetBool(object obj, string name, bool def = false)
    {
        var v = GetMember(obj, name);
        if (v is bool b) return b;
        return def;
    }

    static float[] Vec3Arr(object v, float dx = 0f, float dy = 0f, float dz = 0f)
    {
        if (v is Vector3 vv) return new[] { vv.x, vv.y, vv.z };
        return new[] { dx, dy, dz };
    }

    static float[] QuatArr(object v)
    {
        if (v is Quaternion q) return new[] { q.x, q.y, q.z, q.w };
        return new[] { 0f, 0f, 0f, 1f };
    }

    static string[] StrList(object v)
    {
        var list = new List<string>();
        if (v is IEnumerable en)
        {
            foreach (var item in en)
            {
                if (item is string s && !string.IsNullOrEmpty(s)) list.Add(s);
            }
        }
        return list.ToArray();
    }

    static int AxesMask(bool x, bool y, bool z) => (x ? 1 : 0) | (y ? 2 : 0) | (z ? 4 : 0);

    public static void Export(
        GameObject root,
        Func<Transform, int> registerBone,
        List<ConstraintData> constraints,
        List<ContactSenderData> senders,
        List<ContactReceiverData> receivers
    )
    {
        foreach (var comp in root.GetComponentsInChildren<Component>(true))
        {
            if (!comp) continue;
            var tn = comp.GetType().Name;
            var path = AnimationUtility.CalculateTransformPath(comp.transform, root.transform);
            bool compEnabled = !(comp is Behaviour bh) || bh.enabled;

            // --- VRChat & Unity Constraints ---
            string kind = null;
            bool isVrc = false;
            if (tn == "VRCPositionConstraint") { kind = "Position"; isVrc = true; }
            else if (tn == "VRCRotationConstraint") { kind = "Rotation"; isVrc = true; }
            else if (tn == "VRCScaleConstraint") { kind = "Scale"; isVrc = true; }
            else if (tn == "VRCParentConstraint") { kind = "Parent"; isVrc = true; }
            else if (tn == "VRCAimConstraint") { kind = "Aim"; isVrc = true; }
            else if (tn == "PositionConstraint") kind = "Position";
            else if (tn == "RotationConstraint") kind = "Rotation";
            else if (tn == "ScaleConstraint") kind = "Scale";
            else if (tn == "ParentConstraint") kind = "Parent";
            else if (tn == "AimConstraint") kind = "Aim";

            if (kind != null)
            {
                var targetTr = isVrc ? GetMember(comp, "TargetTransform") as Transform : null;
                if (!targetTr) targetTr = comp.transform;
                var cd = new ConstraintData
                {
                    kind = kind,
                    type = tn,
                    path = path,
                    targetBone = registerBone(targetTr),
                    enabled = compEnabled,
                    isActive = isVrc ? GetBool(comp, "IsActive", true) : GetBool(comp, "constraintActive", true),
                    weight = isVrc ? GetFloat(comp, "GlobalWeight", 1f) : GetFloat(comp, "weight", 1f),
                    freezeToWorld = isVrc && GetBool(comp, "FreezeToWorld", false),
                    positionAtRest = Vec3Arr(GetMember(comp, isVrc ? "PositionAtRest" : "translationAtRest")),
                    rotationAtRest = Vec3Arr(GetMember(comp, isVrc ? "RotationAtRest" : "rotationAtRest")),
                    scaleAtRest = Vec3Arr(GetMember(comp, isVrc ? "ScaleAtRest" : "scaleAtRest"), 1f, 1f, 1f),
                    positionOffset = Vec3Arr(GetMember(comp, isVrc ? "PositionOffset" : "translationOffset")),
                    rotationOffset = Vec3Arr(GetMember(comp, isVrc ? "RotationOffset" : "rotationOffset")),
                    scaleOffset = Vec3Arr(GetMember(comp, isVrc ? "ScaleOffset" : "scaleOffset"), 1f, 1f, 1f),
                    aimAxis = Vec3Arr(GetMember(comp, isVrc ? "AimAxis" : "aimVector"), 0f, 0f, 1f),
                    upAxis = Vec3Arr(GetMember(comp, isVrc ? "UpAxis" : "upVector"), 0f, 1f, 0f),
                };

                if (isVrc)
                {
                    if (kind == "Position")
                        cd.axes = AxesMask(GetBool(comp, "AffectsPositionX", true), GetBool(comp, "AffectsPositionY", true), GetBool(comp, "AffectsPositionZ", true));
                    else if (kind == "Rotation" || kind == "Aim")
                        cd.axes = AxesMask(GetBool(comp, "AffectsRotationX", true), GetBool(comp, "AffectsRotationY", true), GetBool(comp, "AffectsRotationZ", true));
                    else if (kind == "Scale")
                        cd.axes = AxesMask(GetBool(comp, "AffectsScaleX", true), GetBool(comp, "AffectsScaleY", true), GetBool(comp, "AffectsScaleZ", true));
                    else if (kind == "Parent")
                    {
                        cd.axes = AxesMask(GetBool(comp, "AffectsPositionX", true), GetBool(comp, "AffectsPositionY", true), GetBool(comp, "AffectsPositionZ", true));
                        cd.rotAxes = AxesMask(GetBool(comp, "AffectsRotationX", true), GetBool(comp, "AffectsRotationY", true), GetBool(comp, "AffectsRotationZ", true));
                    }

                    var sourcesObj = GetMember(comp, "Sources");
                    if (sourcesObj is IEnumerable sList)
                    {
                        foreach (var src in sList)
                        {
                            if (src == null) continue;
                            var st = GetMember(src, "SourceTransform") as Transform;
                            cd.sources.Add(new ConstraintSourceData
                            {
                                bone = st ? registerBone(st) : -1,
                                weight = GetFloat(src, "Weight", 1f),
                                parentPosOffset = Vec3Arr(GetMember(src, "ParentPositionOffset")),
                                parentRotOffset = Vec3Arr(GetMember(src, "ParentRotationOffset")),
                            });
                        }
                    }
                }
                else
                {
                    // UnityEngine.Animations.IConstraint
                    if (kind == "Position" || kind == "Parent")
                    {
                        var axObj = GetMember(comp, "translationAxis");
                        if (axObj != null) cd.axes = Convert.ToInt32(axObj);
                    }
                    if (kind == "Rotation" || kind == "Aim")
                    {
                        var axObj = GetMember(comp, "rotationAxis");
                        if (axObj != null) cd.axes = Convert.ToInt32(axObj);
                    }
                    if (kind == "Parent")
                    {
                        var axObj = GetMember(comp, "rotationAxis");
                        if (axObj != null) cd.rotAxes = Convert.ToInt32(axObj);
                    }
                    if (kind == "Scale")
                    {
                        var axObj = GetMember(comp, "scalingAxis");
                        if (axObj != null) cd.axes = Convert.ToInt32(axObj);
                    }
                    int count = (int)GetFloat(comp, "sourceCount", 0f);
                    var getSrc = comp.GetType().GetMethod("GetSource", new[] { typeof(int) });
                    var getPosOff = comp.GetType().GetMethod("GetTranslationOffset", new[] { typeof(int) });
                    var getRotOff = comp.GetType().GetMethod("GetRotationOffset", new[] { typeof(int) });
                    for (int si = 0; si < count && getSrc != null; si++)
                    {
                        var src = getSrc.Invoke(comp, new object[] { si });
                        var st = GetMember(src, "sourceTransform") as Transform;
                        cd.sources.Add(new ConstraintSourceData
                        {
                            bone = st ? registerBone(st) : -1,
                            weight = GetFloat(src, "weight", 1f),
                            parentPosOffset = getPosOff != null ? Vec3Arr(getPosOff.Invoke(comp, new object[] { si })) : new[] { 0f, 0f, 0f },
                            parentRotOffset = getRotOff != null ? Vec3Arr(getRotOff.Invoke(comp, new object[] { si })) : new[] { 0f, 0f, 0f },
                        });
                    }
                }

                constraints.Add(cd);
                continue;
            }

            // --- VRC Contact Sender ---
            if (tn == "VRCContactSender")
            {
                var rootTr = GetMember(comp, "rootTransform") as Transform;
                if (!rootTr) rootTr = comp.transform;
                senders.Add(new ContactSenderData
                {
                    name = comp.gameObject.name,
                    path = path,
                    bone = registerBone(rootTr),
                    shapeType = GetMember(comp, "shapeType") != null ? Convert.ToInt32(GetMember(comp, "shapeType")) : 0,
                    radius = GetFloat(comp, "radius", 0.05f),
                    height = GetFloat(comp, "height", 0f),
                    position = Vec3Arr(GetMember(comp, "position")),
                    rotation = QuatArr(GetMember(comp, "rotation")),
                    collisionTags = StrList(GetMember(comp, "collisionTags")),
                    enabled = compEnabled,
                });
                continue;
            }

            // --- VRC Contact Receiver ---
            if (tn == "VRCContactReceiver")
            {
                var rootTr = GetMember(comp, "rootTransform") as Transform;
                if (!rootTr) rootTr = comp.transform;
                receivers.Add(new ContactReceiverData
                {
                    name = comp.gameObject.name,
                    path = path,
                    bone = registerBone(rootTr),
                    shapeType = GetMember(comp, "shapeType") != null ? Convert.ToInt32(GetMember(comp, "shapeType")) : 0,
                    radius = GetFloat(comp, "radius", 0.05f),
                    height = GetFloat(comp, "height", 0f),
                    position = Vec3Arr(GetMember(comp, "position")),
                    rotation = QuatArr(GetMember(comp, "rotation")),
                    collisionTags = StrList(GetMember(comp, "collisionTags")),
                    receiverType = GetMember(comp, "receiverType") != null ? Convert.ToInt32(GetMember(comp, "receiverType")) : 0,
                    parameter = (GetMember(comp, "parameter") as string) ?? "",
                    shaderParameter = GetBool(comp, "writeToMaterials", false) ? (GetMember(comp, "separateShaderParameter") as string) ?? "" : "",
                    minVelocity = GetFloat(comp, "minVelocity", 0f),
                    allowSelf = GetBool(comp, "allowSelf", true),
                    allowOthers = GetBool(comp, "allowOthers", true),
                    localOnly = GetBool(comp, "localOnly", false),
                    enabled = compEnabled,
                });
            }
        }
    }
}
