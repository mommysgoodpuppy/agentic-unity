#!/usr/bin/env python3
"""Tell the user when this checkout or a project's installed helpers are out of date.

    uv run tools/updates.py [PROJECT]

The main tools (avatar_agent.py, optimize_avatar.py, unity_worker.py) print the same notices when they start.
That check fetches from the checkout's upstream at most once a day, with a short timeout, and never stops the
tool. Set AGENTIC_UNITY_NO_UPDATE_CHECK=1 to turn it off.
"""
import os
import subprocess
import sys
import time
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
FETCH_EVERY = 24 * 3600


def _git(*args, timeout=10):
    return subprocess.run(["git", "-C", str(REPO), *args], capture_output=True, text=True, timeout=timeout)


def behind_upstream(fetch=True, force_fetch=False):
    """Commits on this branch's upstream that the checkout lacks, or None if unknown."""
    try:
        if _git("rev-parse", "--abbrev-ref", "@{upstream}").returncode != 0:
            return None
        stamp = Path(_git("rev-parse", "--git-dir").stdout.strip())
        stamp = (stamp if stamp.is_absolute() else REPO / stamp) / "agentic-unity-last-fetch"
        due = force_fetch or not stamp.exists() or time.time() - stamp.stat().st_mtime > FETCH_EVERY
        if fetch and due:
            stamp.touch()  # even when the fetch fails (offline), so it isn't retried on every run
            _git("fetch", "--quiet", timeout=8)
        count = _git("rev-list", "--count", "HEAD..@{upstream}")
        return int(count.stdout.strip()) if count.returncode == 0 else None
    except (OSError, ValueError, subprocess.TimeoutExpired):
        return None


def stale_helpers(project):
    """Installed helper files that differ from this checkout's, and helpers the checkout has that aren't installed."""
    target = Path(project) / "Assets/VRUnityAgent/Editor"
    if not target.is_dir():
        return [], []
    differ, missing = [], []
    for kind in ("common", "avatar", "world"):
        if not (REPO / "unity" / kind).is_dir():
            continue
        sources = [p for p in (REPO / "unity" / kind).iterdir() if p.suffix in (".cs", ".shader")]
        installed = [p for p in sources if (target / p.name).exists()]
        if not installed:
            continue  # this kind isn't installed in the project
        differ += [p.name for p in installed if (target / p.name).read_bytes() != p.read_bytes()]
        missing += [p.name for p in sources if not (target / p.name).exists()]
    return sorted(differ), sorted(missing)


def notices(project=None, fetch=True, force_fetch=False):
    found = []
    behind = behind_upstream(fetch, force_fetch)
    if behind:
        found.append(f"agentic-unity is {behind} commit(s) behind its upstream. Update with `git -C {REPO} pull`, "
                     "then reinstall the helpers in each project (tools/install_helpers.py).")
    if project:
        differ, missing = stale_helpers(project)
        if differ or missing:
            parts = ([f"{len(differ)} differ from this checkout ({', '.join(differ[:3])}{', ...' if len(differ) > 3 else ''})"]
                     if differ else []) + ([f"{len(missing)} new ones aren't installed"] if missing else [])
            found.append(f"Helpers in {project}: {'; '.join(parts)}. Reinstall with tools/install_helpers.py "
                         "(a deliberately customised installed copy would be overwritten).")
    return found


def print_notices(project=None):
    """For the start of a tool: print notices to stderr, never fail."""
    if os.environ.get("AGENTIC_UNITY_NO_UPDATE_CHECK") == "1":
        return
    try:
        for line in notices(project):
            print(f"[update] {line}", file=sys.stderr, flush=True)
    except Exception:  # an update check must never break the tool
        pass


def main():
    project = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else None
    found = notices(project, force_fetch=True)
    print("\n".join(found) if found else "Up to date.")


if __name__ == "__main__":
    main()
