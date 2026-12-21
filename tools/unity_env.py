"""Finding the Unity editor and the environment it needs. Shared by the other tools."""
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path


def installed_packages(project):
    """Package names from the VPM and Unity manifests and from embedded package folders."""
    names = set()
    packages = Path(project) / "Packages"
    for manifest, key in (("vpm-manifest.json", "locked"), ("manifest.json", "dependencies")):
        path = packages / manifest
        if path.exists():
            names.update(json.loads(path.read_text()).get(key, {}))
    if packages.is_dir():
        names.update(p.name for p in packages.iterdir() if p.is_dir())
    return names


def project_version(project):
    text = (Path(project) / "ProjectSettings" / "ProjectVersion.txt").read_text()
    return text.split("m_EditorVersion:")[1].split()[0]


def editor_candidates(version):
    if sys.platform == "win32":
        return [Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Unity/Hub/Editor" / version / "Editor/Unity.exe"]
    if sys.platform == "darwin":
        return [Path("/Applications/Unity/Hub/Editor") / version / "Unity.app/Contents/MacOS/Unity"]
    return [Path.home() / "Unity/Hub/Editor" / version / "Editor/Unity"]


def find_editor(project, override=None):
    """The editor for the project's recorded version: --editor, then $UNITY_EDITOR, then Hub's folder."""
    chosen = override or os.environ.get("UNITY_EDITOR")
    if chosen:
        return Path(chosen)
    version = project_version(project)
    for candidate in editor_candidates(version):
        if candidate.exists():
            return candidate
    raise SystemExit(f"Unity {version} (the project's version) not found; looked in "
                     f"{[str(c) for c in editor_candidates(version)]}. Install it or set UNITY_EDITOR. "
                     "Do not open the project with another version: that can upgrade it.")


def editor_data(editor):
    """The editor's Data folder, which holds Unity's own C# compiler and .NET runtime."""
    editor = Path(editor)
    return editor.parent.parent if sys.platform == "darwin" else editor.parent / "Data"


def graphics_args():
    """Linux's default OpenGL editor misdraws avatar shaders (docs/gotchas.md); elsewhere keep Unity's default."""
    return ["-force-vulkan"] if sys.platform.startswith("linux") else []


def display_env():
    """An agent's shell often has no display variables; graphical batch runs need them on Linux."""
    env = dict(os.environ)
    if sys.platform.startswith("linux") and shutil.which("systemctl"):
        out = subprocess.run(["systemctl", "--user", "show-environment"], capture_output=True, text=True).stdout
        for line in out.splitlines():
            key, _, value = line.partition("=")
            if key in ("DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS"):
                env[key] = value
    return env


def editor_open(project):
    """Whether a running Unity editor has this project open. Other projects' editors don't matter."""
    try:
        listing = subprocess.run(["pgrep", "-a", "-x", "Unity"], capture_output=True, text=True).stdout
    except FileNotFoundError:
        return False  # No pgrep here; Unity itself refuses a project that's open.
    return str(Path(project).resolve()) in listing


def unity_editors(proc=Path("/proc")):
    """Running Unity editor processes as (pid, project path, batch mode). Helper processes
    (shader compiler, ILPP runner, licensing) have other executable names and are not listed."""
    found = []
    for cmdline in Path(proc).glob("[0-9]*/cmdline"):
        try:
            args = [os.fsdecode(a) for a in cmdline.read_bytes().split(b"\0") if a]
        except OSError:
            continue
        if not args or Path(args[0]).name not in ("Unity", "Unity.exe") or "-projectPath" not in args:
            continue
        index = args.index("-projectPath")
        if index + 1 >= len(args):
            continue
        found.append((int(cmdline.parent.name), Path(args[index + 1]).resolve(), "-batchmode" in args))
    return sorted(found)


def check_editors(project, live, allow_other_projects=False, proc=Path("/proc")):
    """Fail early unless the running editors fit the job. Live: exactly one editor, on this project.
    Batch: none on this project. Several editors block one another on some machines, so editors on
    other projects also fail unless allow_other_projects. Returns an error message, or None."""
    project = Path(project).resolve()
    editors = unity_editors(proc)
    mine = [e for e in editors if e[1] == project]
    others = [e for e in editors if e[1] != project]
    describe = lambda es: "; ".join(f"pid {pid} {path}{' (batch)' if batch else ''}" for pid, path, batch in es)
    if live and not mine:
        return f"No Unity editor has {project} open; open it first (or use --batch with Unity closed)"
    if live and len(mine) > 1:
        return f"More than one Unity process has this project open: {describe(mine)}. Close all but one"
    if not live and mine:
        return f"This project already has a Unity editor running ({describe(mine)}); close it or use a separate working copy"
    if others and not allow_other_projects:
        return (f"Other Unity editors are running: {describe(others)}. Several editors can block one another; "
                "close them, or pass --allow-other-editors")
    return None

