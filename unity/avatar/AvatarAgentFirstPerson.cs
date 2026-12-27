// What the wearer sees, approximately: renders from the avatar's view position with the head hidden as VRChat does.
//   unity_worker.py <proj> run AvatarAgentFirstPerson.cs --call AvatarAgentFirstPerson.Render -- \
//     -avatarScene Assets/....unity -out <new directory> [-fovH 108 -fovV 96] [-back 0,2,4,6]
//   (or Unity -batchmode -force-vulkan -projectPath <proj> -executeMethod AvatarAgentFirstPerson.Render ...)
// Render works on a built copy. It writes normal.png, and head-shrunk.png with the head bone scaled down; parts kept by a
// VRCHeadChop stay. It lists the head chops, and any constraint that overrides the head's scale, since those are
// what usually go wrong (a hat the wearer can see inside, for instance).
// -back: view positions to compare, in centimetres behind the current one. Writes back-<cm>.png for each, and prints how much
// of a hand touching the forehead, cheeks, temples and so on would be inside the headset's field of view. A view further
// back sees more of what is near the face; the price is that the avatar's face then lies that much further in front of yours.
// -fovH/-fovV: the headset's total field of view in degrees. -fov: vertical only, 16:9, as before.
// This approximates HeadChop and doesn't emulate the VRChat client: confirm anything important in a headset.
// Nothing is saved. Lines start with [AvatarAgentFirstPerson]; exits 0 when it ran.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDKBase.Editor.BuildPipeline;

public static class AvatarAgentFirstPerson
{
    const float Hidden = 0.0001f;
    static void Log(string s) => Debug.Log("[AvatarAgentFirstPerson] " + s);
    static float Number(string s) => float.Parse(s, CultureInfo.InvariantCulture);

    public static Transform Head(GameObject avatar)
    {
        var animator = avatar.GetComponent<Animator>();
        var head = animator && animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Head) : null;
        return head ? head : throw new InvalidOperationException("Avatar has no humanoid Head");
    }

    // Transforms a head chop sets, with the resulting factor (0 hidden, 1 as authored). One listed twice gets the last.
    public static Dictionary<Transform, float> Chops(GameObject avatar, bool vr = true)
    {
        var result = new Dictionary<Transform, float>();
        foreach (var chop in avatar.GetComponentsInChildren<VRCHeadChop>(true).Where(c => c.enabled && c.gameObject.activeInHierarchy && c.targetBones != null))
            foreach (var bone in chop.targetBones)
            {
                if (!bone.transform) continue;
                if (bone.applyCondition != VRCHeadChop.HeadChopBone.ApplyCondition.AlwaysApply
                    && (bone.applyCondition == VRCHeadChop.HeadChopBone.ApplyCondition.VrOnly) != vr) continue;
                result[bone.transform] = bone.scaleFactor * chop.globalScaleFactor;
            }
        return result;
    }

    // Changes the given avatar: call it on a copy. Kept parts keep their place as well as their size.
    public static void HideHead(GameObject copy, bool vr = true) => HideHead(copy, Chops(copy, vr));

    public static void HideHead(GameObject copy, Dictionary<Transform, float> chops)
    {
        var head = Head(copy);
        if (!chops.ContainsKey(head)) chops[head] = 0;
        int Depth(Transform t) { int n = 0; while (t = t.parent) n++; return n; }
        var before = chops.Select(c => (bone: c.Key, factor: Mathf.Max(c.Value, Hidden), size: c.Key.lossyScale, position: c.Key.position))
            .OrderBy(c => Depth(c.bone)).ToArray();
        foreach (var c in before)
        {
            var now = c.bone.lossyScale;
            c.bone.localScale = Vector3.Scale(c.bone.localScale, new Vector3(Ratio(c.size.x, now.x), Ratio(c.size.y, now.y), Ratio(c.size.z, now.z)) * c.factor);
            c.bone.position = c.position;
        }
        float Ratio(float a, float b) => Mathf.Abs(b) < 1e-12f ? 1 : a / b;
    }

    public static Texture2D Picture(PreviewRenderUtility utility, GameObject avatar, Vector3 view, float fovH, float fovV, int height)
    {
        var camera = utility.camera;
        camera.fieldOfView = fovV;
        camera.nearClipPlane = 0.01f; camera.farClipPlane = 100;
        camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.gray;
        camera.transform.position = avatar.transform.TransformPoint(view);
        camera.transform.rotation = avatar.transform.rotation;
        Shader.SetGlobalFloat("_VRChatMirrorMode", 0);
        Shader.SetGlobalFloat("_VRChatCameraMode", 0);
        int width = Mathf.RoundToInt(height * Mathf.Tan(fovH * Mathf.Deg2Rad / 2) / Mathf.Tan(fovV * Mathf.Deg2Rad / 2));
        utility.BeginStaticPreview(new Rect(0, 0, width, height));
        utility.Render(true);
        return utility.EndStaticPreview();
    }

    public class Hand { public string place; public Vector3 centre; }
    static readonly (string, float yaw, float pitch)[] Places =
    {
        ("nose", 0, -10), ("forehead", 0, 40), ("chin", 0, -55), ("cheek", 40, -25), ("temple", 60, 10), ("jaw", 65, -40), ("ear", 90, -5), ("top of head", 0, 80),
    };
    public const float HandRadius = 0.04f;

    // Where the middle of a hand is that touches the face, in the avatar root's space. From the lip sync mesh, so hair and hats
    // don't count. Sides are taken on the avatar's left.
    public static List<Hand> Hands(GameObject avatar)
    {
        var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
        var face = descriptor.VisemeSkinnedMesh ? descriptor.VisemeSkinnedMesh : descriptor.customEyeLookSettings.eyelidsSkinnedMesh;
        if (!face) throw new InvalidOperationException("The descriptor names no face mesh (lip sync or eyelids)");
        var baked = new Mesh();
        face.BakeMesh(baked, true);
        var toRoot = avatar.transform.worldToLocalMatrix * face.transform.localToWorldMatrix;
        var vertices = baked.vertices.Select(v => toRoot.MultiplyPoint3x4(v)).ToArray();
        var triangles = baked.triangles;
        UnityEngine.Object.DestroyImmediate(baked);
        var animator = avatar.GetComponent<Animator>();
        var eyes = new[] { HumanBodyBones.LeftEye, HumanBodyBones.RightEye }.Select(animator.GetBoneTransform).Where(t => t).Select(t => avatar.transform.InverseTransformPoint(t.position)).ToArray();
        var centre = eyes.Length == 2 ? (eyes[0] + eyes[1]) / 2 : avatar.transform.InverseTransformPoint(Head(avatar).position);
        centre.x = 0;
        var hands = new List<Hand>();
        foreach (var (name, yaw, pitch) in Places)
        {
            var direction = Quaternion.Euler(-pitch, -yaw, 0) * Vector3.forward;
            float far = -1;
            for (int i = 0; i < triangles.Length; i += 3)
                if (Hit(centre, direction, vertices[triangles[i]], vertices[triangles[i + 1]], vertices[triangles[i + 2]], out float t) && t > far && t < 0.3f) far = t;
            if (far > 0) hands.Add(new Hand { place = name, centre = centre + direction * (far + HandRadius * 0.75f) });
        }
        return hands;
    }

    static bool Hit(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c, out float t)
    {
        t = 0;
        Vector3 e1 = b - a, e2 = c - a, p = Vector3.Cross(direction, e2);
        float det = Vector3.Dot(e1, p);
        if (Mathf.Abs(det) < 1e-14f) return false;
        var s = origin - a; float u = Vector3.Dot(s, p) / det;
        if (u < 0 || u > 1) return false;
        var q = Vector3.Cross(s, e1); float v = Vector3.Dot(direction, q) / det;
        if (v < 0 || u + v > 1) return false;
        t = Vector3.Dot(e2, q) / det;
        return t > 0;
    }

    // Share of a hand-sized ball inside the field of view of either eye. Both eyes get the total horizontal angle: whatever lies
    // too far across for one is seen by the other. Nothing covers anything here.
    public static float Seen(Vector3 hand, Vector3 view, float fovH, float fovV, float eyeDistance)
    {
        const int n = 400; int seen = 0;
        float h = Mathf.Tan(fovH * Mathf.Deg2Rad / 2), v = Mathf.Tan(fovV * Mathf.Deg2Rad / 2);
        for (int i = 0; i < n; i++)
        {
            float y = 1 - 2 * (i + 0.5f) / n, r = Mathf.Sqrt(1 - y * y), a = i * 2.39996323f;
            var p = hand + new Vector3(r * Mathf.Cos(a), y, r * Mathf.Sin(a)) * HandRadius - view;
            if (p.z > 0.01f && Mathf.Abs(p.y) < p.z * v
                && (Mathf.Abs(p.x - eyeDistance / 2) < p.z * h || Mathf.Abs(p.x + eyeDistance / 2) < p.z * h)) seen++;
        }
        return (float)seen / n;
    }

    public static float EyeDistance(GameObject avatar)
    {
        // Head tracking scales the wearer's own eye distance to the avatar's height; 63 mm at 1.6 m eye height.
        return 0.063f * avatar.GetComponent<VRCAvatarDescriptor>().ViewPosition.y / 1.6f;
    }

    public static void Render()
    {
        int code = 0;
        GameObject copy = null;
        var utility = new PreviewRenderUtility();
        try
        {
            string output = AgentJob.Arg("-out") ?? throw new ArgumentException("Pass -out <new directory>");
            if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any()) throw new IOException("Not empty: " + output);
            Directory.CreateDirectory(output);
            float fovV = Number(AgentJob.Arg("-fovV") ?? AgentJob.Arg("-fov") ?? "70");
            float fovH = AgentJob.Arg("-fovH") is string wide ? Number(wide) : 2 * Mathf.Rad2Deg * Mathf.Atan(Mathf.Tan(fovV * Mathf.Deg2Rad / 2) * 16 / 9);
            var steps = (AgentJob.Arg("-back") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(Number).ToArray();
            var scene = EditorSceneManager.OpenScene(AgentJob.Arg("-avatarScene") ?? throw new ArgumentException("Pass -avatarScene"), OpenSceneMode.Single);
            var source = scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<VRCAvatarDescriptor>(true)).Single().gameObject;
            copy = UnityEngine.Object.Instantiate(source);
            if (!VRCBuildPipelineCallbacks.OnPreprocessAvatar(copy)) throw new InvalidOperationException("The avatar's build callbacks failed");
            var root = copy.transform;
            var descriptor = copy.GetComponent<VRCAvatarDescriptor>();
            var head = Head(copy);
            foreach (var c in Chops(copy)) Log($"head chop {c.Value:0.##} on {AnimationUtility.CalculateTransformPath(c.Key, root)}");
            foreach (var c in copy.GetComponentsInChildren<VRCScaleConstraint>(true))
                if (c.TargetTransform == head) Log("WARNING: scale constraint on the head: " + AnimationUtility.CalculateTransformPath(c.transform, root));

            var view = descriptor.ViewPosition;
            if (steps.Length > 0)
            {
                Log($"view position {view.ToString("F4")}, field of view {fovH:0} x {fovV:0}, eyes {EyeDistance(copy) * 1000:0} mm apart");
                var animator = copy.GetComponent<Animator>();
                var eye = animator.GetBoneTransform(HumanBodyBones.LeftEye);
                if (eye) Log($"view is {(view.z - root.InverseTransformPoint(eye.position).z) * 100:0.0} cm in front of the eye bones");
                var hands = Hands(copy);
                foreach (var hand in hands) Log($"hand on {hand.place}: middle at {hand.centre.ToString("F3")}");
                Log("part of the hand in view, %: back cm | " + string.Join(" | ", hands.Select(h => h.place)));
                foreach (float step in steps)
                    Log($"{step.ToString("0.#", CultureInfo.InvariantCulture)} | " + string.Join(" | ", hands.Select(h => $"{Seen(h.centre, view - Vector3.forward * step / 100, fovH, fovV, EyeDistance(copy)) * 100:0}")));
            }

            utility.AddSingleGO(copy);
            Save(Picture(utility, copy, view, fovH, fovV, 540), Path.Combine(output, "normal.png"));
            // A fresh copy: Unity does not skin a mesh again that it has drawn in this frame, so the head would stay.
            var drawn = copy;
            copy = UnityEngine.Object.Instantiate(drawn);
            UnityEngine.Object.DestroyImmediate(drawn);
            HideHead(copy);
            utility.AddSingleGO(copy);
            Save(Picture(utility, copy, view, fovH, fovV, 540), Path.Combine(output, "head-shrunk.png"));
            foreach (float step in steps)
                Save(Picture(utility, copy, view - Vector3.forward * step / 100, fovH, fovV, 1000), Path.Combine(output, $"back-{step.ToString("0.#", CultureInfo.InvariantCulture)}.png"));
            Log("wrote " + output);
        }
        catch (Exception e) { Debug.LogException(e); code = 1; }
        finally
        {
            utility.Cleanup();
            if (copy != null) UnityEngine.Object.DestroyImmediate(copy);
        }
        AgentJob.Exit(code);
    }

    static void Save(Texture2D texture, string path)
    {
        File.WriteAllBytes(path, texture.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(texture);
    }
}
