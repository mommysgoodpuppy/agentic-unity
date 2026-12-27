// Put something on an avatar's head and choose whether the wearer sees it: Tools > Avatar Agent > Head Props.
// VRChat hides the head and everything under it from the wearer; a VRCHeadChop entry brings single parts back. This window
// adds the prop under the Head bone, keeps that entry, and shows a first-person preview with the headset's field of view while you move the prop.
// All entries share one component on the object "First Person Props" (32 per component, 16 components per avatar).
// It can also move the view position back, with the same preview (see AvatarAgentFirstPerson.cs, -back).
// Without the window, on a saved scene:
//   unity_worker.py <proj> run AvatarAgentFirstPerson.cs AvatarAgentHeadProp.cs --call AvatarAgentHeadProp.Headless -- \
//     -avatarScene Assets/....unity [-prop <name or path under the avatar, or Assets/....prefab>] [-visible 1|0] \
//     [-position x,y,z (avatar root space)] [-viewBack <cm>] [-out <picture.png>] [-save 1]
// Without -prop it only lists what is on the head. Nothing is saved without -save 1.
// Lines start with [AvatarAgentHeadProp].
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

public static class AvatarAgentHeadProp
{
    const string Holder = "First Person Props";
    public const int EntriesPerComponent = 32, ComponentsPerAvatar = 16;
    static void Log(string s) => Debug.Log("[AvatarAgentHeadProp] " + s);

    public static GameObject AvatarOf(GameObject any)
    {
        var descriptor = any ? any.GetComponentInParent<VRCAvatarDescriptor>(true) : null;
        return descriptor ? descriptor.gameObject : null;
    }

    // Puts a prefab or scene object under the Head bone, where it already is unless it is new. Returns the object in the scene.
    public static GameObject Attach(GameObject avatar, GameObject prop)
    {
        var head = AvatarAgentFirstPerson.Head(avatar);
        if (EditorUtility.IsPersistent(prop))
        {
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prop, avatar.scene);
            Undo.RegisterCreatedObjectUndo(instance, "Put on head");
            // A little above and behind the eyes, upright: somewhere visible to start from.
            var view = avatar.GetComponent<VRCAvatarDescriptor>().ViewPosition;
            instance.transform.SetPositionAndRotation(avatar.transform.TransformPoint(view + new Vector3(0, 0.1f, -0.05f)), avatar.transform.rotation);
            prop = instance;
        }
        if (prop == avatar || head.IsChildOf(prop.transform)) throw new ArgumentException("That is the avatar or contains its head");
        if (prop.transform.IsChildOf(head)) return prop;
        if (PrefabUtility.IsPartOfPrefabInstance(prop) && !PrefabUtility.IsOutermostPrefabInstanceRoot(prop))
            throw new ArgumentException($"'{prop.name}' is part of a prefab instance, which Unity does not let move. Pick the whole prefab, or unpack it first.");
        Undo.SetTransformParent(prop.transform, head, "Put on head");
        return prop;
    }

    // What keeps a prop from showing although it has an entry. Empty when all is well.
    public static List<string> Problems(GameObject avatar, GameObject prop)
    {
        var problems = new List<string>();
        var head = AvatarAgentFirstPerson.Head(avatar);
        if (!prop.transform.IsChildOf(head)) problems.Add("Not under the Head bone, so it does not follow the head through this object.");
        if (!prop.GetComponentsInChildren<Renderer>(true).Any()) problems.Add("Has no renderer.");
        foreach (var skin in prop.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => s.sharedMesh))
        {
            var bones = skin.bones;
            var outside = skin.sharedMesh.GetAllBoneWeights().Where(w => w.weight > 0 && w.boneIndex < bones.Length).Select(w => bones[w.boneIndex]).Distinct()
                .Where(b => b && !b.IsChildOf(prop.transform) && b.IsChildOf(head)).ToArray();
            if (outside.Length > 0)
                problems.Add($"'{skin.name}' is skinned to {string.Join(", ", outside.Take(3).Select(b => b.name))} outside the prop. Those parts stay hidden: Modular Avatar's Visible Head Accessory on that bone handles this, or use a mesh with its own bones.");
        }
        return problems;
    }

    static IEnumerable<VRCHeadChop> All(GameObject avatar) => avatar.GetComponentsInChildren<VRCHeadChop>(true);

    static VRCHeadChop.HeadChopBone[] Entries(VRCHeadChop chop) => chop.targetBones ?? Array.Empty<VRCHeadChop.HeadChopBone>();

    // Does the wearer see it? The nearest entry on it or above it decides; without one, whatever is under the head is hidden.
    public static bool Visible(GameObject avatar, Transform prop, bool vr = true)
    {
        var chops = AvatarAgentFirstPerson.Chops(avatar, vr);
        var head = AvatarAgentFirstPerson.Head(avatar);
        for (var t = prop; t && t != avatar.transform; t = t.parent)
        {
            if (chops.TryGetValue(t, out float factor)) return factor > 0;
            if (t == head) return false;
        }
        return true;
    }

    public static void SetVisible(GameObject avatar, GameObject prop, bool visible)
    {
        // Entries elsewhere for this very object would argue with ours, so they go; other objects' entries are left alone.
        foreach (var chop in All(avatar).Where(c => Entries(c).Any(e => e.transform == prop.transform)))
        {
            Undo.RecordObject(chop, "First-person visibility");
            chop.targetBones = Entries(chop).Where(e => e.transform != prop.transform).ToArray();
            Changed(chop);
        }
        if (Visible(avatar, prop.transform) == visible) return;
        var target = All(avatar).FirstOrDefault(c => c.name == Holder && c.enabled && Entries(c).Length < EntriesPerComponent);
        if (!target)
        {
            if (All(avatar).Count() >= ComponentsPerAvatar) throw new InvalidOperationException($"The avatar already has {ComponentsPerAvatar} VRCHeadChop components, VRChat's limit");
            var holder = new GameObject(Holder);
            Undo.RegisterCreatedObjectUndo(holder, "First-person visibility");
            holder.transform.SetParent(avatar.transform, false);
            target = Undo.AddComponent<VRCHeadChop>(holder);
            target.globalScaleFactor = 1;
        }
        Undo.RecordObject(target, "First-person visibility");
        target.targetBones = Entries(target).Append(new VRCHeadChop.HeadChopBone
        {
            transform = prop.transform, scaleFactor = visible ? 1 : 0, applyCondition = VRCHeadChop.HeadChopBone.ApplyCondition.AlwaysApply,
        }).ToArray();
        Changed(target);
    }

    static void Changed(Component c)
    {
        EditorUtility.SetDirty(c);
        if (PrefabUtility.IsPartOfPrefabInstance(c)) PrefabUtility.RecordPrefabInstancePropertyModifications(c);
        if (c.gameObject.scene.IsValid()) EditorSceneManager.MarkSceneDirty(c.gameObject.scene);
    }

    public static void SetViewPosition(GameObject avatar, Vector3 view)
    {
        var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
        Undo.RecordObject(descriptor, "Move view position");
        descriptor.ViewPosition = view;
        Changed(descriptor);
    }

    // Objects directly under the head that draw something. The rig's own bones only count if something other than skin hangs on them.
    public static List<Transform> OnHead(GameObject avatar)
    {
        var found = new List<Transform>();
        foreach (Transform child in AvatarAgentFirstPerson.Head(avatar))
            if (child.GetComponentsInChildren<Renderer>(true).Any()) found.Add(child);
        return found;
    }

    public static void Headless()
    {
        int code = 0;
        try
        {
            string path = AgentJob.Arg("-avatarScene") ?? throw new ArgumentException("Pass -avatarScene");
            var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            var avatar = scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<VRCAvatarDescriptor>(true)).Single().gameObject;
            string name = AgentJob.Arg("-prop");
            if (name != null)
            {
                var prop = name.StartsWith("Assets/") ? AssetDatabase.LoadAssetAtPath<GameObject>(name) : Find(avatar, name);
                if (!prop) throw new ArgumentException("No such prop: " + name);
                prop = Attach(avatar, prop);
                if (AgentJob.Arg("-position") is string where)
                {
                    var n = where.Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                    prop.transform.position = avatar.transform.TransformPoint(new Vector3(n[0], n[1], n[2]));
                }
                SetVisible(avatar, prop, AgentJob.Arg("-visible") != "0");
                foreach (string problem in Problems(avatar, prop)) Log("WARNING: " + problem);
            }
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            if (AgentJob.Arg("-viewBack") is string back)
                SetViewPosition(avatar, descriptor.ViewPosition - Vector3.forward * float.Parse(back, CultureInfo.InvariantCulture) / 100);
            Log("view position " + descriptor.ViewPosition.ToString("F4"));
            foreach (var t in OnHead(avatar)) Log($"{(Visible(avatar, t) ? "seen  " : "hidden")} {t.name}{(t.gameObject.activeInHierarchy ? "" : " (off)")}");
            if (AgentJob.Arg("-out") is string file)
                using (var view = new AvatarAgentFirstPersonPreview(avatar))
                {
                    var picture = view.Picture(descriptor.ViewPosition, 108, 96, 800);
                    File.WriteAllBytes(file, picture.EncodeToPNG());
                    UnityEngine.Object.DestroyImmediate(picture);
                    Log("wrote " + file);
                }
            if (AgentJob.Arg("-save") == "1") { EditorSceneManager.SaveScene(scene); Log("saved " + path); }
        }
        catch (Exception e) { Debug.LogException(e); code = 1; }
        AgentJob.Exit(code);
    }

    static GameObject Find(GameObject avatar, string name)
    {
        var direct = avatar.transform.Find(name);
        if (direct) return direct.gameObject;
        var found = avatar.GetComponentsInChildren<Transform>(true).Where(t => t.name == name).ToArray();
        if (found.Length > 1) throw new ArgumentException($"{found.Length} objects are called '{name}'; give a path");
        return found.Length == 1 ? found[0].gameObject : null;
    }
}

// The avatar as its wearer sees it, from a copy of the scene object (not built: toggles as they stand in the scene).
public sealed class AvatarAgentFirstPersonPreview : IDisposable
{
    readonly PreviewRenderUtility utility = new PreviewRenderUtility();
    GameObject source, copy;
    Transform[] from, to;

    public AvatarAgentFirstPersonPreview(GameObject avatar) => Refresh(avatar);

    // Copying a whole avatar can take seconds, so that happens only when objects were added or removed. Otherwise the copy takes
    // over the poses. (Not twice in one frame: Unity skins a mesh once a frame, and the picture would show the older pose.)
    public void Refresh(GameObject avatar)
    {
        var now = avatar.GetComponentsInChildren<Transform>(true);
        if (!copy || source != avatar || !now.SequenceEqual(from))
        {
            if (copy) UnityEngine.Object.DestroyImmediate(copy);
            source = avatar; from = now;
            copy = UnityEngine.Object.Instantiate(avatar);
            copy.hideFlags = HideFlags.HideAndDontSave;
            to = copy.GetComponentsInChildren<Transform>(true);
            if (to.Length != from.Length) throw new InvalidOperationException("The avatar's copy differs from it");
            utility.AddSingleGO(copy);
        }
        var partner = new Dictionary<Transform, Transform>();
        for (int i = 0; i < from.Length; i++)
        {
            partner[from[i]] = to[i];
            to[i].localScale = from[i].localScale;
            if (i > 0) { to[i].localPosition = from[i].localPosition; to[i].localRotation = from[i].localRotation; }
            if (to[i].gameObject.activeSelf != (i == 0 || from[i].gameObject.activeSelf)) to[i].gameObject.SetActive(i == 0 || from[i].gameObject.activeSelf);
        }
        AvatarAgentFirstPerson.HideHead(copy, AvatarAgentFirstPerson.Chops(avatar).Where(c => partner.ContainsKey(c.Key)).ToDictionary(c => partner[c.Key], c => c.Value));
    }

    public Texture2D Picture(Vector3 view, float fovH, float fovV, int height) => AvatarAgentFirstPerson.Picture(utility, copy, view, fovH, fovV, height);

    public void Dispose()
    {
        if (copy) UnityEngine.Object.DestroyImmediate(copy);
        utility.Cleanup();
    }
}

public class AvatarAgentHeadPropWindow : EditorWindow
{
    static readonly (string name, float h, float v)[] Headsets =
    {
        // Makers' figures for total horizontal and vertical field of view. What a face really gets depends on its distance to the lenses.
        ("Bigscreen Beyond 2 / 2e", 108, 96), ("Valve Index", 108, 104), ("Meta Quest 3", 110, 96), ("Desktop (60 vertical)", 91, 60),
    };
    GameObject avatar, prop;
    int headset;
    float back;
    AvatarAgentFirstPersonPreview preview;
    Texture2D picture;
    int state;
    string message;
    Vector2 scroll;

    [MenuItem("Tools/Avatar Agent/Head Props")]
    static void Open() => GetWindow<AvatarAgentHeadPropWindow>("Head Props");

    void OnEnable()
    {
        avatar = AvatarAgentHeadProp.AvatarOf(Selection.activeGameObject);
        if (!avatar) avatar = FindObjectsByType<VRCAvatarDescriptor>(FindObjectsSortMode.None).Select(d => d.gameObject).FirstOrDefault();
    }

    void OnDisable()
    {
        preview?.Dispose(); preview = null;
        if (picture) DestroyImmediate(picture);
    }

    // Ten times a second: draw again if something the picture depends on has moved.
    void OnInspectorUpdate()
    {
        if (!avatar || EditorApplication.isPlayingOrWillChangePlaymode) return;
        int now = 17;
        void Add(int h) => now = unchecked(now * 31 + h);
        Add(headset); Add(back.GetHashCode()); Add(avatar.GetInstanceID());
        Add(avatar.GetComponent<VRCAvatarDescriptor>().ViewPosition.GetHashCode());
        try
        {
            foreach (var t in AvatarAgentFirstPerson.Head(avatar).GetComponentsInChildren<Transform>(true))
            { Add(t.localToWorldMatrix.GetHashCode()); Add(t.gameObject.activeInHierarchy ? 1 : 0); }
            foreach (var c in AvatarAgentFirstPerson.Chops(avatar)) { Add(c.Key.GetInstanceID()); Add(c.Value.GetHashCode()); }
            if (now == state && picture) return;
            state = now;
            if (preview == null) preview = new AvatarAgentFirstPersonPreview(avatar); else preview.Refresh(avatar);
            if (picture) DestroyImmediate(picture);
            var (_, h, v) = Headsets[headset];
            picture = preview.Picture(View, h, v, 600);
        }
        catch (Exception e) { message = e.Message; state = now; }
        Repaint();
    }

    Vector3 View => avatar.GetComponent<VRCAvatarDescriptor>().ViewPosition - Vector3.forward * back / 100;

    void OnGUI()
    {
        scroll = EditorGUILayout.BeginScrollView(scroll);
        avatar = (GameObject)EditorGUILayout.ObjectField("Avatar", avatar, typeof(GameObject), true);
        if (!avatar || !avatar.GetComponent<VRCAvatarDescriptor>())
        {
            EditorGUILayout.HelpBox("Pick an avatar in the open scene.", MessageType.Info);
            EditorGUILayout.EndScrollView();
            return;
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            prop = (GameObject)EditorGUILayout.ObjectField("Prop", prop, typeof(GameObject), true);
            using (new EditorGUI.DisabledScope(!prop))
                if (GUILayout.Button("Put on head", GUILayout.Width(100))) Try(() =>
                {
                    prop = AvatarAgentHeadProp.Attach(avatar, prop);
                    AvatarAgentHeadProp.SetVisible(avatar, prop, true);
                    message = string.Join("\n", AvatarAgentHeadProp.Problems(avatar, prop));
                    Selection.activeGameObject = prop;
                });
        }
        EditorGUILayout.LabelField("Drop a prefab or an object from the scene, then move it in the Scene view.", EditorStyles.miniLabel);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("On the head: ticked parts are seen by the wearer", EditorStyles.boldLabel);
        var parts = new List<Transform>();
        try { parts = AvatarAgentHeadProp.OnHead(avatar); }
        catch (InvalidOperationException e) { EditorGUILayout.HelpBox(e.Message, MessageType.Error); }
        foreach (var part in parts)
            using (new EditorGUILayout.HorizontalScope())
            {
                bool seen = AvatarAgentHeadProp.Visible(avatar, part);
                bool wanted = EditorGUILayout.ToggleLeft(part.name + (part.gameObject.activeInHierarchy ? "" : " (off)"), seen);
                if (wanted != seen) Try(() => AvatarAgentHeadProp.SetVisible(avatar, part.gameObject, wanted));
                if (GUILayout.Button("Select", GUILayout.Width(60))) Selection.activeGameObject = part.gameObject;
            }

        EditorGUILayout.Space();
        headset = EditorGUILayout.Popup("Headset", headset, Headsets.Select(h => h.name).ToArray());
        using (new EditorGUILayout.HorizontalScope())
        {
            back = EditorGUILayout.Slider("Try view further back (cm)", back, -3, 10);
            using (new EditorGUI.DisabledScope(back == 0))
                if (GUILayout.Button("Apply", GUILayout.Width(60))) Try(() => { AvatarAgentHeadProp.SetViewPosition(avatar, View); back = 0; });
        }
        if (!string.IsNullOrEmpty(message)) EditorGUILayout.HelpBox(message, MessageType.Warning);
        if (picture)
        {
            var area = GUILayoutUtility.GetAspectRect((float)picture.width / picture.height);
            GUI.DrawTexture(area, picture, ScaleMode.ScaleToFit, false);
        }
        EditorGUILayout.LabelField("An approximation from the unbuilt avatar. Check in a headset.", EditorStyles.miniLabel);
        EditorGUILayout.EndScrollView();
    }

    void Try(Action action)
    {
        try { message = null; action(); }
        catch (Exception e) when (!(e is ExitGUIException)) { message = e.Message; }
    }
}
