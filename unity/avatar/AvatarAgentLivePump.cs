// Wake the live file queue without bringing Unity to the foreground.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using UnityEditor;

internal sealed class AvatarAgentLivePump : IDisposable
{
    readonly string queue;
    readonly Func<bool> busy;
    readonly Action poll;
    readonly SynchronizationContext context;
    readonly Action signalTick;
    readonly Timer timer;
    int posted, stopped;

    internal AvatarAgentLivePump(string queue, Func<bool> busy, Action poll)
    {
        this.queue = queue;
        this.busy = busy;
        this.poll = poll;
        // Constructed on Unity's main thread. No Unity APIs run in the timer callback.
        context = SynchronizationContext.Current;
        signalTick = FindSignalTick();
        AssemblyReloadEvents.beforeAssemblyReload += Dispose;
        EditorApplication.quitting += Dispose;
        if (context != null)
            timer = new Timer(CheckQueue, null, 500, 500);
    }

    static Action FindSignalTick()
    {
        // Unity 2022.3 marks this internal native binding [ThreadSafe]. Unlike
        // QueuePlayerLoopUpdate, it can wake the editor from a worker thread.
        // It is optional: keep the ordinary update hook on other Unity versions.
        var method = typeof(EditorApplication).GetMethod("SignalTick", BindingFlags.Static | BindingFlags.NonPublic,
            null, Type.EmptyTypes, null);
        if (method == null || method.ReturnType != typeof(void) ||
            !method.GetCustomAttributes(false).Any(a => a.GetType().Name == "ThreadSafeAttribute"))
            return null;
        try { return (Action)Delegate.CreateDelegate(typeof(Action), method); }
        catch (ArgumentException) { return null; }
        catch (MemberAccessException) { return null; }
    }

    void CheckQueue(object state)
    {
        if (Volatile.Read(ref stopped) != 0) return;
        try
        {
            if (!busy() && (!Directory.Exists(queue) ||
                !Directory.EnumerateFiles(queue, "*.request.json").Any())) return;
            // A sleeping main thread must not accumulate callbacks every half second.
            if (Interlocked.CompareExchange(ref posted, 1, 0) == 0)
                context.Post(_ => Pump(), null);
            signalTick?.Invoke();
        }
        catch (IOException) { } // The queue may be removed while closing the editor.
        catch (UnauthorizedAccessException) { }
    }

    void Pump()
    {
        Interlocked.Exchange(ref posted, 0);
        if (Volatile.Read(ref stopped) != 0) return;
        EditorApplication.QueuePlayerLoopUpdate();
        poll(); // Retains the queue's compilation, import, Play mode and busy guards.
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        timer?.Dispose();
        AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
        EditorApplication.quitting -= Dispose;
    }
}
