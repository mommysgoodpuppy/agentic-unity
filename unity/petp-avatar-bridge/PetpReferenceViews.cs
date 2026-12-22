using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

// Run after preprocessing a disposable avatar in a dedicated batch job.
// This changes the in-memory scene lighting. Never save the job's scene.
public static class PetpReferenceViews
{
    public static void Capture(GameObject copy, string dir)
    {
        if (!Application.isBatchMode) throw new InvalidOperationException("Batch reference job only");
        Directory.CreateDirectory(dir);
        copy.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        foreach (var other in Object.FindObjectsOfType<Renderer>())
            if (!other.transform.IsChildOf(copy.transform)) other.enabled = false;
        foreach (var light in Object.FindObjectsOfType<Light>()) light.enabled = false;
        var sun = new GameObject("Directional Light").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.intensity = 1;
        sun.color = new Color(1, .95686f, .8392f);
        sun.transform.rotation = Quaternion.Euler(50, -30, 0);
        RenderSettings.sun = sun;
        RenderSettings.ambientMode = AmbientMode.Skybox;
        RenderSettings.ambientIntensity = 1;
        RenderSettings.skybox = AssetDatabase.GetBuiltinExtraResource<Material>("Default-Skybox.mat");
        DynamicGI.UpdateEnvironment();
        var cam = new GameObject("Reference").AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.Skybox;
        cam.backgroundColor = Color.gray;
        cam.nearClipPlane = .02f;
        cam.farClipPlane = 50;
        cam.orthographic = true;
        var target = new RenderTexture(1024, 1024, 24);
        var image = new Texture2D(1024, 1024, TextureFormat.RGB24, false);
        var previous = RenderTexture.active;
        cam.targetTexture = target;
        void Shot(string name, float y, float size)
        {
            cam.orthographicSize = size;
            cam.transform.position = new Vector3(0, y, 0) - cam.transform.forward * 2;
            cam.Render();
            RenderTexture.active = target;
            image.ReadPixels(new Rect(0, 0, 1024, 1024), 0, 0);
            File.WriteAllBytes(Path.Combine(dir, name + ".png"), image.EncodeToPNG());
            RenderTexture.active = previous;
        }
        try {
            cam.transform.rotation = Quaternion.Euler(0, 180, 0);
            cam.cullingMask = 0;
            Shot("sky", .8f, .86f);
            cam.cullingMask = ~0;
            Shot("front", .8f, .86f);
            Shot("face", 1.33f, .25f);
            PetpAvatarBridge.Export(copy, Path.Combine(dir, "after.json"), 512, true);
            for (int i = 0; i < 8; i++) {
                cam.transform.rotation = Quaternion.Euler(0, 180 + 45 * i, 0);
                Shot("angle" + i, .8f, .86f);
                Shot("head" + i, 1.33f, .25f);
                cam.transform.rotation = Quaternion.Euler(i < 4 ? 32 : -28, 180 + i % 4 * 90, 0);
                Shot("tilt" + i, .8f, .86f);
                Shot("detail" + i, 1.33f, .32f);
            }
            cam.transform.rotation = Quaternion.Euler(65, 180, 0);
            Shot("top", 1.28f, .5f);
            cam.transform.rotation = Quaternion.Euler(-45, 180, 0);
            Shot("under", 1.28f, .5f);
            // Held out from the color bake.
            cam.transform.rotation = Quaternion.Euler(12, 208, 0);
            Shot("check", .8f, .86f);
            cam.transform.rotation = Quaternion.Euler(-8, 156, 0);
            Shot("checkFace", 1.33f, .25f);
        } finally {
            RenderTexture.active = previous;
            cam.targetTexture = null;
            Object.DestroyImmediate(image);
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(cam.gameObject);
            Object.DestroyImmediate(sun.gameObject);
        }
    }

    // The avatar as its wearer sees it, cameras running, for comparison with PetPlay's renderer (petp-avatar-runtime tools/avatar-check.ts):
    // light, sky and view parameters are written beside the pictures. Works on a copy; the scene is not saved.
    [Serializable] class Shot { public string name; public float[] position, rotation; public float fov, near, far; }
    [Serializable] class Shots { public System.Collections.Generic.List<Shot> views = new System.Collections.Generic.List<Shot>(); public float[] lightDirection, lightColor; public int px, msaa; }
    public static void CaptureLive(GameObject copy, string dir, int px = 1200, int msaa = 4)
    {
        if (!Application.isBatchMode) throw new InvalidOperationException("Batch reference job only");
        Directory.CreateDirectory(dir);
        var others = new System.Collections.Generic.List<Behaviour>(); var hidden = new System.Collections.Generic.List<Renderer>();
        foreach (var l in Object.FindObjectsOfType<Light>()) if (l.enabled) { l.enabled = false; others.Add(l); }
        foreach (var r in Object.FindObjectsOfType<Renderer>()) if (r.enabled && !r.transform.IsChildOf(copy.transform)) { r.enabled = false; hidden.Add(r); }
        var sun = new GameObject("Reference sun").AddComponent<Light>(); sun.type = LightType.Directional; sun.color = new Color(1, .95686f, .8392f); sun.transform.rotation = Quaternion.Euler(50, -30, 0);
        var cam = new GameObject("Reference camera").AddComponent<Camera>(); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(105 / 255f, 125 / 255f, 155 / 255f); cam.nearClipPlane = .02f; cam.farClipPlane = 50; cam.allowMSAA = true; cam.allowHDR = false;
        var own = copy.GetComponentsInChildren<Camera>().Where(c => c.targetTexture).OrderBy(c => c.depth).ToArray();
        var d = -sun.transform.forward; var lin = (sun.color * sun.intensity).linear; var o = new Shots { px = px, msaa = msaa, lightDirection = new[] { d.x, d.y, d.z }, lightColor = new[] { lin.r, lin.g, lin.b } };
        try
        {
            for (int i = 0; i < 8; i++) foreach (var c in own) c.Render();
            foreach (var (name, yaw, pitch, dist, fov, y) in new[] { ("body", 25f, 5f, 4.5f, 24f, .8f), ("front", 0f, 3f, 1.15f, 24f, 1.3f), ("quarter", 38f, 8f, 1.15f, 24f, 1.3f), ("side", 85f, 5f, 1.15f, 24f, 1.3f), ("back", 180f, 12f, 1.15f, 24f, 1.3f) })
            {
                var at = new Vector3(0, y, 0); cam.fieldOfView = fov; cam.transform.position = at + Quaternion.Euler(-pitch, yaw, 0) * Vector3.forward * dist; cam.transform.LookAt(at);
                foreach (var c in own) c.Render();
                var rt = new RenderTexture(px, px, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = msaa }; cam.targetTexture = rt; cam.Render(); RenderTexture.active = rt;
                var t = new Texture2D(px, px, TextureFormat.RGB24, false); t.ReadPixels(new Rect(0, 0, px, px), 0, 0); t.Apply(); File.WriteAllBytes(Path.Combine(dir, "unity-" + name + ".png"), t.EncodeToPNG());
                cam.targetTexture = null; RenderTexture.active = null; rt.Release(); Object.DestroyImmediate(t);
                var p = cam.transform.position; var q = cam.transform.rotation; o.views.Add(new Shot { name = name, fov = fov, near = cam.nearClipPlane, far = cam.farClipPlane, position = new[] { p.x, p.y, p.z }, rotation = new[] { q.x, q.y, q.z, q.w } });
            }
            File.WriteAllText(Path.Combine(dir, "views.json"), PetpJson.ToJson(o));
        }
        finally { foreach (var l in others) l.enabled = true; foreach (var r in hidden) r.enabled = true; Object.DestroyImmediate(sun.gameObject); Object.DestroyImmediate(cam.gameObject); }
    }
}
