// Headless avatar size report: builds the scene's one avatar with the SDK export (no upload),
// recompresses the bundle uncompressed to measure what VRChat calls "uncompressed size", then
// preprocesses a copy (NDMF/MA/VRCFury/AAO) and lists its dependencies by estimated size.
//   Unity -batchmode -force-vulkan -projectPath <proj> -executeMethod AvatarAgentSize.Run \
//     -avatarScene Assets/....unity -logFile <log>
// Nothing is saved. Lines start with [AvatarAgentSize].
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Profiling;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase.Editor;
using VRC.SDKBase.Editor.BuildPipeline;

public static class AvatarAgentSize
{
    static void Log(string s) => Debug.Log("[AvatarAgentSize] " + s);

    static string Arg(string name)
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    static string built, error;
    static void OnProgress(object _, string s) { }
    static void OnError(object _, string s) => error = s;
    static void OnSuccess(object _, (string path, string signature) r) => built = r.path;

    static MethodInfo SdkMethod(string name) =>
        typeof(VRC_SdkBuilder).GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new MissingMethodException("VRC_SdkBuilder." + name);

    static void Register(string name, string handler)
    {
        var method = SdkMethod(name);
        var type = method.GetParameters()[0].ParameterType;
        var target = typeof(AvatarAgentSize).GetMethod(handler, BindingFlags.Static | BindingFlags.NonPublic);
        method.Invoke(null, new object[] { Delegate.CreateDelegate(type, target) });
    }

    static long TextureSize(Texture t)
    {
        var util = typeof(Editor).Assembly.GetType("UnityEditor.TextureUtil");
        var m = util?.GetMethod("GetStorageMemorySizeLong", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        return m != null ? (long)m.Invoke(null, new object[] { t }) : Profiler.GetRuntimeMemorySizeLong(t);
    }

    public static void Run()
    {
        if (!Application.isBatchMode)
            throw new InvalidOperationException("AvatarAgentSize.Run is batch-only; close the project's editor first");
        int code = 1;
        GameObject copy = null;
        string raw = null;
        try
        {
            built = error = null;
            string scenePath = Arg("-avatarScene") ?? throw new ArgumentException("pass -avatarScene");
            var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            var avatar = scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<VRCAvatarDescriptor>(true)).Single().gameObject;

            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-skipBuild") < 0)
            {
                if (!VRCBuildPipelineCallbacks.OnVRCSDKBuildRequested(VRCSDKRequestedBuildType.Avatar))
                    throw new InvalidOperationException("Build was blocked by an SDK callback");
                VRC_SdkBuilder.shouldBuildUnityPackage = false;
                SdkMethod("ClearCallbacks").Invoke(null, null);
                try
                {
                    Register("RegisterBuildProgressCallback", nameof(OnProgress));
                    Register("RegisterBuildErrorCallback", nameof(OnError));
                    Register("RegisterBuildSuccessCallback", nameof(OnSuccess));
                    try { VRC_SdkBuilder.RunExportAvatarBlueprint(avatar); }
                    catch (Exception e) { error ??= e.Message; }
                }
                finally { SdkMethod("ClearCallbacks").Invoke(null, null); }
                if (string.IsNullOrEmpty(built) || !File.Exists(built)) throw new InvalidOperationException("Build failed: " + error);
                raw = built + "." + Guid.NewGuid().ToString("N") + ".uncompressed";
                var op = AssetBundle.RecompressAssetBundleAsync(built, raw, BuildCompression.Uncompressed);
                while (!op.isDone) System.Threading.Thread.Sleep(50);
                if (!op.success) throw new InvalidOperationException("Recompression failed: " + op.humanReadableResult);
                Log($"bundle compressed {new FileInfo(built).Length / 1048576.0:F2} MiB, uncompressed {new FileInfo(raw).Length / 1048576.0:F2} MiB ({op.result})");
                File.Delete(raw);
                raw = null;
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                avatar = scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<VRCAvatarDescriptor>(true)).Single().gameObject;
            }

            copy = UnityEngine.Object.Instantiate(avatar);
            if (!VRCBuildPipelineCallbacks.OnPreprocessAvatar(copy)) throw new InvalidOperationException("Preprocess failed");
            var deps = EditorUtility.CollectDependencies(new UnityEngine.Object[] { copy })
                .Where(o => o != null && !(o is GameObject) && !(o is Component) && !(o is MonoScript))
                .Distinct().ToArray();
            var rows = deps.Select(o => (o, size: o is Texture t ? TextureSize(t) : Profiler.GetRuntimeMemorySizeLong(o))).ToArray();
            foreach (var g in rows.GroupBy(r => r.o.GetType().Name).OrderByDescending(g => g.Sum(r => r.size)))
                Log($"type {g.Key}: {g.Count()} objects, {g.Sum(r => r.size) / 1048576.0:F2} MiB");
            Log($"total estimate {rows.Sum(r => r.size) / 1048576.0:F2} MiB");
            foreach (var r in rows.OrderByDescending(r => r.size).Take(80))
            {
                string path = AssetDatabase.GetAssetPath(r.o);
                string extra = r.o is Texture2D t2 ? $" {t2.width}x{t2.height} {t2.format} mips={t2.mipmapCount}"
                    : r.o is Mesh m ? $" v={m.vertexCount} shapes={m.blendShapeCount}" : "";
                Log($"{r.size / 1048576.0,8:F2} MiB {r.o.GetType().Name} '{r.o.name}'{extra} {(string.IsNullOrEmpty(path) ? "(generated)" : path)}");
            }
            code = 0;
        }
        catch (Exception e) { Debug.LogException(e); Log("FAILED: " + e.Message); }
        finally
        {
            if (copy != null) UnityEngine.Object.DestroyImmediate(copy);
            if (raw != null && File.Exists(raw)) File.Delete(raw);
        }
        EditorApplication.Exit(code);
    }
}
