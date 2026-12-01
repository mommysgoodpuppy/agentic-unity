"""Briefly focus the requested editor on KDE Plasma 6, then restore focus.

Optional fallback for the live queue; uses KWin on both Wayland and X11.
No windows are selected by title alone, and unavailable backends are a no-op.
"""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import uuid

import unity_env


def editor_pid(project):
    """Require exactly one Unity process with this exact -projectPath."""
    matches = []
    for path in Path("/proc").glob("[0-9]*/cmdline"):
        try:
            args = [os.fsdecode(a) for a in path.read_bytes().split(b"\0") if a]
            if not args or Path(args[0]).name != "Unity" or "-batchmode" in args:
                continue
            index = args.index("-projectPath")
            if Path(args[index + 1]).resolve() == Path(project).resolve():
                matches.append(int(path.parent.name))
        except (OSError, ValueError, IndexError):
            continue
    return matches[0] if len(matches) == 1 else None


def script(pid, project_name, duration):
    # Keep restoration inside KWin: it still runs if the Python client is interrupted.
    # Destroying/unloading the script also restores focus. Respect a user's own switch
    # to another app during the hold instead of taking focus back from that app.
    return """
import QtQuick
import org.kde.kwin
Item {
    property var original: null
    property var target: null
    property bool wasMinimized: false
    function restore() {
        const windows = Workspace.stackingOrder;
        if (target && Workspace.activeWindow === target &&
            original && windows.indexOf(original) >= 0) {
            Workspace.activeWindow = original;
            if (windows.indexOf(target) >= 0) target.minimized = wasMinimized;
        }
        target = null;
    }
    Component.onCompleted: {
        const windows = Workspace.stackingOrder;
        const matches = windows.filter(w => w.normalWindow && w.pid === %d &&
            String(w.resourceClass).toLowerCase().indexOf("unity") >= 0 &&
            String(w.caption).split(" - ").indexOf(%s) >= 0);
        if (matches.length !== 1 || !Workspace.activeWindow ||
            Workspace.activeWindow === matches[0]) return;
        original = Workspace.activeWindow;
        target = matches[0];
        wasMinimized = target.minimized;
        target.minimized = false;
        Workspace.activeWindow = target;
        hold.start();
    }
    Timer { id: hold; interval: %d; onTriggered: restore() }
    Component.onDestruction: restore()
}
""" % (pid, json.dumps(project_name), round(duration * 1000))


def nudge(project, duration=3):
    """Attempt a bounded focus nudge. Return whether KWin accepted the script.

    A successful submission is not proof that a matching window was activated.
    KWin independently checks window identity and skips ambiguous/absent targets.
    """
    if not sys.platform.startswith("linux") or os.environ.get("AGENTIC_UNITY_DISABLE_FOCUS_NUDGE", "").lower() in ("1", "true", "yes", "on"):
        return False
    qdbus = shutil.which("qdbus6") or shutil.which("qdbus-qt6")
    pid = editor_pid(project) if qdbus else None
    if pid is None:
        return False
    env = unity_env.display_env()
    plugin = "agentic-unity-focus-" + uuid.uuid4().hex

    def call(*args):
        return subprocess.run([qdbus, "org.kde.KWin", *args], env=env,
                              capture_output=True, text=True, timeout=5, check=True).stdout.strip()

    loaded = False
    try:
        with tempfile.TemporaryDirectory(prefix="agentic-unity-focus-") as directory:
            path = Path(directory) / "focus.qml"
            path.write_text(script(pid, Path(project).resolve().name, duration))
            try:
                script_id = call("/Scripting", "org.kde.kwin.Scripting.loadDeclarativeScript", str(path), plugin)
                if not script_id.isdecimal():
                    return False
                loaded = True
                call("/Scripting/Script" + script_id, "org.kde.kwin.Script.run")
                time.sleep(duration + 0.25)
                return True
            finally:
                if loaded:
                    call("/Scripting", "org.kde.kwin.Scripting.unloadScript", plugin)
    except (OSError, subprocess.SubprocessError):
        return False
