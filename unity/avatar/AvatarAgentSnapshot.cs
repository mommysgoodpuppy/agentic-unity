// Commits a snapshot of the project's Unity text data after every save, so a crash can't
// cost more than unsaved work. The snapshots go to a separate repository,
// ~/UnitySnapshots/<project>.git (made by tools/init_snapshots.py), whose work tree is this project and whose
// info/exclude allowlists text assets only. The project's own Git repository is never
// touched. Nothing happens if that snapshot repository doesn't exist.
//
// git runs in the background; the editor doesn't wait for it. Output of the last run goes
// to Library/VRUnityAgent/Snapshot/last.log.
//
// Checkpoint() tags the open scene's current state, unsaved edits included, as checkpoint/<date>-<label>:
// a commit on top of the latest snapshot that changes only that scene, made without saving the scene or
// touching the snapshot branch. tools/snapshots.py lists, diffs, opens and restores them.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public class AvatarAgentSnapshot : AssetModificationProcessor
{
    static string Project => Path.GetDirectoryName(Application.dataPath);
    static string GitDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "UnitySnapshots", Path.GetFileName(Project) + ".git");
    static string Work => Path.Combine(Project, "Library/VRUnityAgent/Snapshot");

    static volatile bool running, pending, retried;

    public static bool Available => Directory.Exists(GitDir);

    public static string Checkpoint(Scene scene, string label)
    {
        if (!Available) throw new InvalidOperationException($"No snapshot repository at {GitDir}. Create it with tools/init_snapshots.py, or pass outputScene for a scene copy");
        if (string.IsNullOrEmpty(label)) label = "checkpoint";
        if (!System.Text.RegularExpressions.Regex.IsMatch(label, "^[A-Za-z0-9][A-Za-z0-9._-]{0,60}$"))
            throw new ArgumentException("Checkpoint label: letters, digits, '.', '_' or '-'");
        Directory.CreateDirectory(Work);
        // Repositories made before the review folder existed: keep its disposable scenes out of the snapshots.
        string exclude = Path.Combine(GitDir, "info", "exclude"), reviewLine = "/Assets/VRUnityGenerated/_Review/";
        if (!File.Exists(exclude) || !File.ReadAllLines(exclude).Contains(reviewLine))
        { Directory.CreateDirectory(Path.GetDirectoryName(exclude)); File.AppendAllText(exclude, "\n# Review copies are disposable\n" + reviewLine + "\n"); }
        string content = Path.Combine(Work, "checkpoint.unity");
        if (scene.isDirty)
        {
            // A copy of the in-memory scene; the open scene keeps its path and stays unsaved.
            string temp = "Assets/VRUnityGenerated/_Review/checkpoint-in-progress.unity";
            Directory.CreateDirectory(Path.GetDirectoryName(temp));
            if (!EditorSceneManager.SaveScene(scene, temp, true)) throw new IOException("Could not write the checkpoint copy");
            try { File.Copy(temp, content, true); }
            finally { AssetDatabase.DeleteAsset(temp); }
        }
        else File.Copy(scene.path, content, true);
        string index = Path.Combine(Work, "checkpoint.index");
        try
        {
            string blob = Git(index, "hash-object", "-w", content);
            Git(index, "read-tree", "HEAD");
            Git(index, "update-index", "--add", "--cacheinfo", $"100644,{blob},{scene.path}");
            string tree = Git(index, "write-tree");
            string commit = Git(index, "commit-tree", tree, "-p", "HEAD", "-m", $"Checkpoint: {label} ({scene.path}{(scene.isDirty ? ", unsaved edits" : "")})");
            string tag = $"checkpoint/{DateTime.Now:yyyyMMdd-HHmmss}-{label}";
            Git(index, "tag", "-a", tag, "-m", $"{label} ({scene.path})", commit);
            return tag;
        }
        finally { File.Delete(index); File.Delete(content); }
    }

    static string Git(string indexFile, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            Arguments = string.Join(" ", args.Select(a => "\"" + a.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"")),
            WorkingDirectory = Project, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.EnvironmentVariables["GIT_DIR"] = GitDir;
        start.EnvironmentVariables["GIT_WORK_TREE"] = Project;
        start.EnvironmentVariables["GIT_INDEX_FILE"] = indexFile;
        using (var p = Process.Start(start))
        {
            string output = p.StandardOutput.ReadToEnd(), error = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(30000) || p.ExitCode != 0) throw new IOException($"git {args[0]} failed: {error.Trim()}");
            return output.Trim();
        }
    }
    static string[] lastSaved = new string[0];

    static string[] OnWillSaveAssets(string[] paths)
    {
        if (Directory.Exists(GitDir) && paths.Length > 0)
        {
            lastSaved = paths;
            // After the save has been written.
            EditorApplication.delayCall += Request;
        }
        return paths;
    }

    [InitializeOnLoadMethod]
    static void Init() => EditorApplication.update += () =>
    {
        // A save arrived while git was busy: snapshot again once it's done.
        if (pending && !running) { pending = false; Request(); }
    };

    static void Request()
    {
        if (running) { pending = true; return; }
        running = true;
        try
        {
            Directory.CreateDirectory(Work);
            var shown = lastSaved.Take(5).ToArray();
            string message = "Unity save: " + string.Join(", ", shown.Select(Path.GetFileName))
                + (lastSaved.Length > shown.Length ? $" (+{lastSaved.Length - shown.Length} more)" : "")
                + "\n\n" + string.Join("\n", lastSaved) + "\n";
            string messageFile = Path.Combine(Work, "message.txt");
            File.WriteAllText(messageFile, message);
            var start = new ProcessStartInfo("/bin/sh")
            {
                // Commit only when the allowlisted files actually changed.
                Arguments = "-c \"git add -A && (git diff --cached --quiet || git commit -q -F \\\"$SNAPSHOT_MESSAGE\\\") >\\\"$SNAPSHOT_LOG\\\" 2>&1\"",
                WorkingDirectory = Project,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.EnvironmentVariables["GIT_DIR"] = GitDir;
            start.EnvironmentVariables["GIT_WORK_TREE"] = Project;
            start.EnvironmentVariables["SNAPSHOT_MESSAGE"] = messageFile;
            start.EnvironmentVariables["SNAPSHOT_LOG"] = Path.Combine(Work, "last.log");
            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            process.Exited += (_, __) =>
            {
                int code = process.ExitCode;
                process.Dispose();
                // A run interrupted by a domain reload can leave index.lock briefly; retry once.
                if (code != 0 && !retried) { retried = true; pending = true; }
                else retried = false;
                running = false;
            };
            process.Start();
        }
        catch (Exception e)
        {
            running = false;
            UnityEngine.Debug.LogWarning("[Snapshot] " + e.Message);
        }
    }
}
