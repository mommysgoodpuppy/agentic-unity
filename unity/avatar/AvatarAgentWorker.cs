// Persistent warm headless Unity worker for fast agentic Unity workflows.
// Launch without -quit:
//   Unity -batchmode -force-vulkan -projectPath <proj> -executeMethod AvatarAgentWorker.Start \
//     -logFile <proj>/Library/VRUnityAgent/worker.log
// Polls <proj>/Library/VRUnityAgent/worker-queue/*.req.json and writes *.res.json.
// Survives C# domain reloads (e.g. after AssetDatabase.Refresh) via [InitializeOnLoad].
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using UnityEditor;
using UnityEngine;

[InitializeOnLoad]
public static class AvatarAgentWorker
{
    [Serializable]
    class Request
    {
        public string id;
        public string command;    // ping | refresh | optimize | upload | invoke | edit | shutdown
        public string configPath; // optimize / edit (optional JSON file path)
        public string[] stages;   // optimize
        public string scenePath;  // upload
        public bool dryRun;       // upload / optimize+upload
        public string target;     // invoke: "TypeName.MethodName"
        public string arg;        // invoke optional string argument, or inline edit JSON
        public string logFile;    // optional per-job log capture path
    }

    [Serializable]
    class Response
    {
        public string id;
        public bool ok;
        public string error;
        public int pid;
        public double elapsedSec;
        public string[] lines;
    }

    [Serializable]
    class Status
    {
        public int pid;
        public string project;
        public string state;
        public string startedAt;
        public string currentJob;
    }

    static string RootDir => Path.GetFullPath(Path.Combine(Application.dataPath, "../Library/VRUnityAgent"));
    static string QueueDir => Path.Combine(RootDir, "worker-queue");
    static string StatusPath => Path.Combine(RootDir, "worker.json");
    static string ActiveFlagPath => Path.Combine(RootDir, "worker.active");

    static bool attached;
    static bool busy;
    static string startedAt;
    static readonly List<string> captured = new List<string>();
    static StreamWriter jobLogWriter;
    static Stopwatch jobTimer;
    static Request activeReq;
    static string activeResPath;

    static AvatarAgentWorker()
    {
        // Re-attach automatically after domain reload if this batchmode process is an active worker.
        if (Application.isBatchMode && File.Exists(ActiveFlagPath))
        {
            try
            {
                var pidText = File.ReadAllText(ActiveFlagPath).Trim();
                if (pidText == Process.GetCurrentProcess().Id.ToString())
                    Attach();
            }
            catch { }
        }
    }

    public static void Start()
    {
        if (!Application.isBatchMode)
        {
            UnityEngine.Debug.LogError("[AvatarAgentWorker] Must run in -batchmode");
            return;
        }
        Directory.CreateDirectory(QueueDir);
        File.WriteAllText(ActiveFlagPath, Process.GetCurrentProcess().Id.ToString());
        startedAt = DateTime.UtcNow.ToString("O");
        Attach();
        UnityEngine.Debug.Log($"[AvatarAgentWorker] Ready (pid={Process.GetCurrentProcess().Id})");
    }

    static void Attach()
    {
        if (attached) return;
        attached = true;
        if (string.IsNullOrEmpty(startedAt)) startedAt = DateTime.UtcNow.ToString("O");
        Directory.CreateDirectory(QueueDir);
        WriteStatus("idle", "");
        EditorApplication.update += Tick;
    }

    static void WriteStatus(string state, string job)
    {
        try
        {
            var st = new Status
            {
                pid = Process.GetCurrentProcess().Id,
                project = Path.GetFullPath(Path.Combine(Application.dataPath, "..")),
                state = state,
                startedAt = startedAt,
                currentJob = job ?? "",
            };
            var tmp = StatusPath + ".tmp";
            File.WriteAllText(tmp, JsonUtility.ToJson(st, true));
            File.Move(tmp, StatusPath);
        }
        catch { }
    }

    static void OnLog(string condition, string stackTrace, LogType type)
    {
        double t = jobTimer != null ? jobTimer.Elapsed.TotalSeconds : 0.0;
        if (jobLogWriter != null)
        {
            try
            {
                jobLogWriter.WriteLine($"[+{t,6:0.0}s] {condition}");
                if (type == LogType.Exception && !string.IsNullOrEmpty(stackTrace))
                    jobLogWriter.WriteLine(stackTrace);
            }
            catch { }
        }
        if (condition.StartsWith("[AvatarAgentBatch]"))
            captured.Add($"[+{t,5:0.0}s] {condition}");
        else if (condition.StartsWith("[AvatarAgent") || condition.StartsWith("[NDMF]") || condition.StartsWith("VRCFury Finished!"))
            captured.Add(condition);
    }

    static void BeginCapture(Request req, string resPath)
    {
        busy = true;
        activeReq = req;
        activeResPath = resPath;
        captured.Clear();
        jobTimer = Stopwatch.StartNew();
        if (!string.IsNullOrEmpty(req.logFile))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(req.logFile));
            jobLogWriter = new StreamWriter(req.logFile, false) { AutoFlush = true };
        }
        Application.logMessageReceived += OnLog;
        WriteStatus("busy", $"{req.command}:{req.id}");
    }

    static void FinishJob(bool ok, string error)
    {
        Application.logMessageReceived -= OnLog;
        if (jobLogWriter != null)
        {
            try { jobLogWriter.Dispose(); } catch { }
            jobLogWriter = null;
        }
        double elapsed = jobTimer != null ? jobTimer.Elapsed.TotalSeconds : 0;
        var res = new Response
        {
            id = activeReq != null ? activeReq.id : "",
            ok = ok,
            error = error ?? "",
            pid = Process.GetCurrentProcess().Id,
            elapsedSec = Math.Round(elapsed, 3),
            lines = captured.ToArray(),
        };
        try
        {
            var tmp = activeResPath + ".tmp";
            File.WriteAllText(tmp, JsonUtility.ToJson(res, true));
            File.Move(tmp, activeResPath);
        }
        catch (Exception e) { UnityEngine.Debug.LogException(e); }
        var finishedCmd = activeReq != null ? activeReq.command : "";
        activeReq = null;
        activeResPath = null;
        busy = false;
        if (finishedCmd == "optimize" || finishedCmd == "upload")
        {
            try { EditorUtility.UnloadUnusedAssetsImmediate(); GC.Collect(); } catch { }
        }
        WriteStatus("idle", "");
    }

    static void Tick()
    {
        if (busy || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
        string[] pending;
        try { pending = Directory.GetFiles(QueueDir, "*.req.json"); }
        catch { return; }
        if (pending.Length == 0)
        {
            Thread.Sleep(40);
            return;
        }
        Array.Sort(pending, StringComparer.Ordinal);
        string reqPath = pending[0];
        string resPath = reqPath.Substring(0, reqPath.Length - ".req.json".Length) + ".res.json";
        Request req;
        try
        {
            req = JsonUtility.FromJson<Request>(File.ReadAllText(reqPath));
            File.Delete(reqPath);
        }
        catch (Exception e)
        {
            UnityEngine.Debug.LogException(e);
            try { File.Delete(reqPath); } catch { }
            return;
        }

        if (req.command == "shutdown")
        {
            BeginCapture(req, resPath);
            FinishJob(true, null);
            try { if (File.Exists(ActiveFlagPath)) File.Delete(ActiveFlagPath); } catch { }
            try { if (File.Exists(StatusPath)) File.Delete(StatusPath); } catch { }
            EditorApplication.update -= Tick;
            EditorApplication.Exit(0);
            return;
        }

        BeginCapture(req, resPath);
        try
        {
            switch (req.command)
            {
                case "ping":
                    FinishJob(true, null);
                    break;
                case "refresh":
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
                    FinishJob(true, null);
                    break;
                case "optimize":
                    AvatarAgentOptimize.RunStagesInProcess(req.configPath, req.stages, req.dryRun, (ok, err) => FinishJob(ok, err));
                    break;
                case "upload":
                    AvatarAgentBatch.UploadSceneAsync(req.scenePath, req.dryRun, (ok, err) => FinishJob(ok, err));
                    break;
                case "invoke":
                    InvokeTarget(req.target, req.arg);
                    FinishJob(true, null);
                    break;
                case "edit":
                    AvatarAgentEdit.RunJson(!string.IsNullOrEmpty(req.arg) ? req.arg : req.configPath);
                    FinishJob(true, null);
                    break;
                default:
                    FinishJob(false, "Unknown worker command: " + req.command);
                    break;
            }
        }
        catch (Exception e)
        {
            UnityEngine.Debug.LogException(e);
            FinishJob(false, e.Message);
        }
    }

    static void InvokeTarget(string target, string arg)
    {
        if (string.IsNullOrEmpty(target) || !target.Contains("."))
            throw new ArgumentException("invoke target must be TypeName.MethodName");
        int dot = target.LastIndexOf('.');
        string typeName = target.Substring(0, dot), methodName = target.Substring(dot + 1);
        var type = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType(typeName, false)).FirstOrDefault(t => t != null)
            ?? throw new InvalidOperationException("Type not found: " + typeName);
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var m1 = !string.IsNullOrEmpty(arg) ? type.GetMethod(methodName, flags, null, new[] { typeof(string) }, null) : null;
        if (m1 != null) { m1.Invoke(null, new object[] { arg }); return; }
        var m0 = type.GetMethod(methodName, flags, null, Type.EmptyTypes, null)
            ?? throw new MissingMethodException(typeName, methodName);
        m0.Invoke(null, null);
    }
}
