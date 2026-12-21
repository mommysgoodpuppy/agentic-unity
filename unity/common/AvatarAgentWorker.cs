// Persistent warm headless Unity worker for fast agentic Unity workflows.
// Launch without -quit:
//   Unity -batchmode -force-vulkan -projectPath <proj> -executeMethod AvatarAgentWorker.Start \
//     -logFile <proj>/Library/VRUnityAgent/worker.log
// Polls <proj>/Library/VRUnityAgent/worker-queue/*.req.json and writes *.res.json.
// Survives C# domain reloads (e.g. after AssetDatabase.Refresh) via [InitializeOnLoad].
// Needs no VRChat SDK: the optimize, upload and edit jobs find the avatar helpers at runtime.
// `run` jobs load an assembly that tools/unity_worker.py compiled outside the project, so changed editor code
// runs without a domain reload. Such code talks to the worker through AgentJob (end of this file).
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
        public string command;    // ping | sync | refresh | optimize | upload | invoke | run | edit | shutdown
        public string configPath; // optimize / edit (optional JSON file path)
        public string[] stages;   // optimize
        public string scenePath;  // upload
        public bool dryRun;       // upload / optimize+upload
        public string target;     // invoke: "TypeName.MethodName"
        public string arg;        // invoke optional string argument, or inline edit JSON
        public string[] args;     // run / invoke: what AgentJob.Arg reads
        public string assembly;   // run: compiled .dll to load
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
    internal static bool Running => attached;
    static bool busy;
    static string startedAt;
    static readonly List<string> captured = new List<string>();
    static StreamWriter jobLogWriter;
    static Stopwatch jobTimer;
    static Request activeReq;
    static string activeResPath;
    static bool ending, endOk;
    static string endError;
    static DateTime lastJob = DateTime.UtcNow;
    static readonly Dictionary<string, Assembly> loaded = new Dictionary<string, Assembly>();
    static string JobPath => Path.Combine(RootDir, "worker.job"); // the running job's response path: a reload in the middle of a job must not leave the caller waiting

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
        try
        {
            if (File.Exists(JobPath))
            {
                File.WriteAllText(File.ReadAllText(JobPath), JsonUtility.ToJson(new Response { error = "a domain reload ended the job (scripts changed, or play mode reloads the domain in this project)", pid = Process.GetCurrentProcess().Id, lines = new string[0] }));
                File.Delete(JobPath);
            }
        }
        catch (Exception e) { UnityEngine.Debug.LogException(e); }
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
            File.Delete(StatusPath);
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
        if (activeReq != null && activeReq.command == "run")
        {
            if (type != LogType.Warning && captured.Count < 2000) captured.Add($"[+{t,5:0.0}s] {condition}");
        }
        else if (condition.StartsWith("[AvatarAgentBatch]"))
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
        try { File.WriteAllText(JobPath, resPath); } catch { }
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
        try { File.Delete(JobPath); } catch { }
        lastJob = DateTime.UtcNow;
        var finishedCmd = activeReq != null ? activeReq.command : "";
        activeReq = null;
        activeResPath = null;
        busy = false;
        // What one job leaves behind slows the next: undo history, open scenes and their watchers. A slow step of
        // an avatar build took 3 s in a fresh editor and 10 s after a few jobs. Start each job from an empty editor.
        if (finishedCmd != "ping" && finishedCmd != "sync" && finishedCmd != "refresh") Clean();
        WriteStatus("idle", "");
    }

    // Ends a job that was held open (AgentJob.Hold). Play mode is left first.
    internal static void End(bool ok, string error)
    {
        if (ending) return;
        ending = true; endOk = ok; endError = error;
        if (EditorApplication.isPlaying) EditorApplication.isPlaying = false;
    }

    static void Tick()
    {
        if (ending && !EditorApplication.isPlayingOrWillChangePlaymode)
        {
            ending = false;
            if (busy) FinishJob(endOk, endError);
        }
        if (busy || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
        string[] pending;
        try { pending = Directory.GetFiles(QueueDir, "*.req.json"); }
        catch { return; }
        if (pending.Length == 0)
        {
            // An unused editor holds several GB and keeps the project locked: leave after a while.
            if (double.TryParse(Environment.GetEnvironmentVariable("AGENTIC_UNITY_WORKER_IDLE_MINUTES"), out var idle) && idle > 0 && (DateTime.UtcNow - lastJob).TotalMinutes > idle)
                Quit();
            else
                Thread.Sleep(15);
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
            Quit();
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
                case "sync": // import what changed on disk; reloads scripts only if scripts changed
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    FinishJob(true, null);
                    break;
                case "refresh":
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
                    FinishJob(true, null);
                    break;
                case "optimize":
                    Helper("AvatarAgentOptimize", "RunStagesInProcess", req.configPath, req.stages, req.dryRun, (Action<bool, string>)FinishJob);
                    break;
                case "upload":
                    Helper("AvatarAgentBatch", "UploadSceneAsync", req.scenePath, req.dryRun, (Action<bool, string>)FinishJob);
                    break;
                case "invoke":
                case "run":
                    // After a failed compile Unity keeps running the previous scripts: say so instead of reporting old results.
                    if (EditorUtility.scriptCompilationFailed) throw new InvalidOperationException("the project's scripts do not compile; see worker.log");
                    AgentJob.Begin(req.args);
                    if (req.command == "run") InvokeIn(Load(req.assembly), req.target); else InvokeTarget(req.target, req.arg);
                    AgentJob.Returned();
                    break;
                case "edit":
                    Helper("AvatarAgentEdit", "RunJson", !string.IsNullOrEmpty(req.arg) ? req.arg : req.configPath);
                    FinishJob(true, null);
                    break;
                default:
                    FinishJob(false, "Unknown worker command: " + req.command);
                    break;
            }
        }
        catch (Exception e)
        {
            if (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            UnityEngine.Debug.LogException(e);
            if (EditorApplication.isPlaying) End(false, e.Message); else FinishJob(false, e.Message);
        }
    }

    internal static void Clean()
    {
        try
        {
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
                UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single);
            Undo.ClearAll();
            EditorUtility.UnloadUnusedAssetsImmediate();
            GC.Collect();
        }
        catch (Exception e) { UnityEngine.Debug.LogException(e); }
    }

    static void Quit()
    {
        try { if (File.Exists(ActiveFlagPath)) File.Delete(ActiveFlagPath); } catch { }
        try { if (File.Exists(StatusPath)) File.Delete(StatusPath); } catch { }
        EditorApplication.update -= Tick;
        EditorApplication.Exit(0);
    }

    static Assembly Load(string path)
    {
        if (loaded.TryGetValue(path, out var a)) return a; // the file name carries a hash of its sources
        string pdb = Path.ChangeExtension(path, ".pdb");
        return loaded[path] = File.Exists(pdb) ? Assembly.Load(File.ReadAllBytes(path), File.ReadAllBytes(pdb)) : Assembly.Load(File.ReadAllBytes(path));
    }

    static void InvokeIn(Assembly assembly, string target)
    {
        int dot = target.LastIndexOf('.');
        var type = assembly.GetType(target.Substring(0, dot), false) ?? throw new InvalidOperationException("Type not in the compiled files: " + target);
        var m = type.GetMethod(target.Substring(dot + 1), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null)
            ?? throw new MissingMethodException(target);
        m.Invoke(null, null);
    }

    static void Helper(string typeName, string method, params object[] args)
    {
        var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(typeName, false)).FirstOrDefault(t => t != null)
            ?? throw new InvalidOperationException($"{typeName} is not installed in this project (install_helpers.py --kind avatar)");
        var m = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).FirstOrDefault(x => x.Name == method && x.GetParameters().Length == args.Length)
            ?? throw new MissingMethodException(typeName, method);
        m.Invoke(null, args);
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

/// What editor code needs to run both in the warm worker and in an editor started for one job (-executeMethod).
/// Code compiled by `unity_worker.py run` can use it directly; the symbol AGENT_JOB is defined there.
public static class AgentJob
{
    static string[] args;
    static bool warm, held, exited;
    static int code;

    public static bool Warm => warm;

    /// The value after a name: from the job's arguments in the worker, else from Unity's command line.
    public static string Arg(string name, string fallback = null)
    {
        var a = warm ? args : Environment.GetCommandLineArgs();
        int i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : fallback;
    }

    /// The job goes on after the method returns (play mode, async work) until Exit is called.
    public static void Hold() { held = true; }

    /// Between stages of one job: drop undo history, scenes and unused assets, as the worker does between jobs.
    public static void Clean() { if (warm) AvatarAgentWorker.Clean(); }

    /// Use instead of EditorApplication.Exit, which would end the worker.
    public static void Exit(int exitCode)
    {
        if (!warm)
        {
            // Code from an earlier job can still be hooked into the editor (update callbacks, play-mode objects); it must not end the worker.
            if (AvatarAgentWorker.Running) { UnityEngine.Debug.LogWarning("[AvatarAgentWorker] Exit from outside a job ignored"); return; }
            EditorApplication.Exit(exitCode); return;
        }
        if (exited) return;
        exited = true; code = exitCode;
        if (held) Finish();
    }

    internal static void Begin(string[] a) { args = a ?? new string[0]; warm = true; held = exited = false; code = 0; }
    internal static void Returned() { if (exited || !held) Finish(); }
    static void Finish() { warm = false; AvatarAgentWorker.End(code == 0, code == 0 ? null : "the job reported failure (code " + code + ")"); }
}
