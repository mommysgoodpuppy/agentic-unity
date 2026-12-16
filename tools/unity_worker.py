#!/usr/bin/env python3
"""Manage and submit jobs to a persistent warm headless Unity worker.

Usage:
    python3 unity_worker.py <project> start
    python3 unity_worker.py <project> status
    python3 unity_worker.py <project> stop
    python3 unity_worker.py <project> refresh
    python3 unity_worker.py <project> upload <Assets/...unity> [--dry]
    python3 unity_worker.py <project> invoke <TypeName.MethodName> [--arg STR]
"""
import argparse
import json
import os
import subprocess
import sys
import time
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import unity_env  # noqa: E402
import updates  # noqa: E402


def display_env():
    return unity_env.display_env()


def editor_for(project: Path) -> Path:
    return unity_env.find_editor(project)


def unity_pids_for_project(project: Path):
    target = project.resolve()
    found = []
    for proc in Path("/proc").glob("[0-9]*/cmdline"):
        try:
            parts = proc.read_bytes().split(b"\0")
            if parts and Path(os.fsdecode(parts[0])).name == "Unity" and b"-projectPath" in parts:
                idx = parts.index(b"-projectPath")
                if idx + 1 < len(parts) and Path(os.fsdecode(parts[idx + 1])).resolve() == target:
                    is_worker = b"AvatarAgentWorker.Start" in parts
                    found.append((int(proc.parent.name), is_worker))
        except (OSError, IndexError, ValueError):
            continue
    return found


def worker_dir(project: Path) -> Path:
    return project.resolve() / "Library" / "VRUnityAgent"


def submit(project: Path, payload: dict, timeout: float = 900.0) -> dict:
    qdir = worker_dir(project) / "worker-queue"
    qdir.mkdir(parents=True, exist_ok=True)
    req_id = f"{time.time_ns()}-{uuid.uuid4().hex[:8]}"
    payload = dict(payload, id=req_id)
    tmp = qdir / f"{req_id}.tmp"
    req = qdir / f"{req_id}.req.json"
    res = qdir / f"{req_id}.res.json"
    tmp.write_text(json.dumps(payload))
    os.replace(tmp, req)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if res.exists():
            data = json.loads(res.read_text())
            try:
                res.unlink()
            except OSError:
                pass
            return data
        # Check worker didn't crash while handling this job
        if not any(is_w for _, is_w in unity_pids_for_project(project)):
            try:
                req.unlink()
            except OSError:
                pass
            raise RuntimeError(f"Warm Unity worker exited unexpectedly; see {worker_dir(project) / 'worker.log'}")
        time.sleep(0.05)
    raise TimeoutError(f"Timed out waiting {timeout}s for worker response to {payload.get('command')}")


def ensure_started(project: Path, startup_timeout: float = 120.0) -> int:
    project = project.resolve()
    pids = unity_pids_for_project(project)
    workers = [pid for pid, is_w in pids if is_w]
    others = [pid for pid, is_w in pids if not is_w]
    if others:
        raise RuntimeError(f"Another Unity editor (pid {others}) is open on {project}; close it before starting the warm worker.")
    if workers:
        # Verify responsive
        res = submit(project, {"command": "ping"}, timeout=30.0)
        if res.get("ok"):
            return res["pid"]
        raise RuntimeError(f"Existing worker (pid {workers}) failed ping: {res}")

    others_projects = [e for e in unity_env.unity_editors() if e[1] != project]
    if others_projects and os.environ.get("AGENTIC_UNITY_ALLOW_OTHER_EDITORS") != "1":
        raise RuntimeError("Other Unity editors are running (" + "; ".join(f"pid {pid} {path}" for pid, path, _ in others_projects)
                           + "). Several editors can block one another; close them or set AGENTIC_UNITY_ALLOW_OTHER_EDITORS=1.")
    # Clean stale flags/queue
    wdir = worker_dir(project)
    wdir.mkdir(parents=True, exist_ok=True)
    for stale in (wdir / "worker.active", wdir / "worker.json"):
        try:
            stale.unlink()
        except FileNotFoundError:
            pass
    qdir = wdir / "worker-queue"
    qdir.mkdir(parents=True, exist_ok=True)
    for f in qdir.glob("*.json"):
        try:
            f.unlink()
        except OSError:
            pass

    editor = editor_for(project)
    log = wdir / "worker.log"
    t0 = time.monotonic()
    print(f"[worker] starting warm headless Unity for {project.name} (log: {log}) ...", flush=True)
    proc = subprocess.Popen(
        [str(editor), "-batchmode", *unity_env.graphics_args(), "-projectPath", str(project),
         "-executeMethod", "AvatarAgentWorker.Start", "-logFile", str(log)],
        env=display_env(),
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        start_new_session=True,
    )
    deadline = time.monotonic() + startup_timeout
    status_path = wdir / "worker.json"
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"Warm Unity worker exited during startup (code {proc.returncode}); see {log}")
        if status_path.exists():
            try:
                st = json.loads(status_path.read_text())
                if st.get("pid") == proc.pid:
                    res = submit(project, {"command": "ping"}, timeout=30.0)
                    if res.get("ok"):
                        print(f"[worker] ready (pid={proc.pid}, boot {time.monotonic() - t0:.1f}s)", flush=True)
                        return proc.pid
            except (json.JSONDecodeError, OSError):
                pass
        time.sleep(0.25)
    raise TimeoutError(f"Warm Unity worker did not become ready within {startup_timeout}s; see {log}")


def stop_worker(project: Path) -> bool:
    project = project.resolve()
    workers = [pid for pid, is_w in unity_pids_for_project(project) if is_w]
    if not workers:
        print("[worker] not running")
        return False
    try:
        submit(project, {"command": "shutdown"}, timeout=30.0)
    except Exception:
        pass
    deadline = time.monotonic() + 15.0
    while time.monotonic() < deadline:
        if not any(is_w for _, is_w in unity_pids_for_project(project)):
            print(f"[worker] stopped (pid {workers})")
            return True
        time.sleep(0.2)
    raise RuntimeError(f"Worker pid {workers} did not exit cleanly")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("project", type=Path)
    sub = ap.add_subparsers(dest="action", required=True)
    sub.add_parser("start")
    sub.add_parser("status")
    sub.add_parser("stop")
    sub.add_parser("refresh")
    p_up = sub.add_parser("upload")
    p_up.add_argument("scene")
    p_up.add_argument("--dry", action="store_true")
    p_up.add_argument("--log", default="")
    p_inv = sub.add_parser("invoke")
    p_inv.add_argument("target", help="TypeName.MethodName")
    p_inv.add_argument("--arg", default="")
    p_inv.add_argument("--log", default="")
    p_edit = sub.add_parser("edit", help="run zero-domain-reload JSON scene/asset edits")
    p_edit.add_argument("spec", help="inline JSON string or path to a JSON file")
    p_edit.add_argument("--log", default="")
    args = ap.parse_args()

    project = args.project.resolve()
    if args.action == "start":
        updates.print_notices(project)
        ensure_started(project)
    elif args.action == "status":
        pids = unity_pids_for_project(project)
        workers = [pid for pid, is_w in pids if is_w]
        if not workers:
            print(json.dumps({"running": False, "otherUnityPids": [p for p, is_w in pids if not is_w]}))
            return
        res = submit(project, {"command": "ping"}, timeout=15.0)
        st = json.loads((worker_dir(project) / "worker.json").read_text()) if (worker_dir(project) / "worker.json").exists() else {}
        print(json.dumps({"running": True, "ping": res.get("ok"), "status": st}, indent=2))
    elif args.action == "stop":
        stop_worker(project)
    elif args.action == "refresh":
        ensure_started(project)
        res = submit(project, {"command": "refresh"}, timeout=180.0)
        print(json.dumps(res, indent=2))
        if not res.get("ok"):
            sys.exit(1)
    elif args.action == "upload":
        ensure_started(project)
        res = submit(project, {"command": "upload", "scenePath": args.scene, "dryRun": args.dry, "logFile": args.log}, timeout=900.0)
        for l in res.get("lines", []):
            print(l)
        print(f"({res.get('elapsedSec', 0):.1f}s)")
        if not res.get("ok"):
            raise SystemExit(res.get("error", "upload failed"))
    elif args.action == "invoke":
        ensure_started(project)
        res = submit(project, {"command": "invoke", "target": args.target, "arg": args.arg, "logFile": args.log}, timeout=600.0)
        for l in res.get("lines", []):
            print(l)
        print(f"({res.get('elapsedSec', 0):.1f}s)")
        if not res.get("ok"):
            raise SystemExit(res.get("error", "invoke failed"))
    elif args.action == "edit":
        ensure_started(project)
        res = submit(project, {"command": "edit", "arg": args.spec, "logFile": args.log}, timeout=300.0)
        for l in res.get("lines", []):
            print(l)
        print(f"({res.get('elapsedSec', 0):.1f}s)")
        if not res.get("ok"):
            raise SystemExit(res.get("error", "edit failed"))


if __name__ == "__main__":
    main()
