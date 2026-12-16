#!/usr/bin/env python3
"""Find superseded generated scenes and asset folders, and move them out of the project.

    uv run tools/prune_generated.py PROJECT              # report only
    uv run tools/prune_generated.py PROJECT --archive    # move them to ~/UnityAgentReports/archive/ (Unity closed)

For clutter from before optimizer variants were regenerated in place and checkpoints became snapshot tags:

- Dated optimizer variants, Optimized/<scene>-<Rank>-<YYYYMMDD>[-n].unity, without an upload slot, once a newer
  variant of the same scene and rank exists. One that holds a slot is kept unless the stable variant
  (<scene>-<Rank>.unity) already holds the same slot; move a slot with optimize_avatar.py --slot-from.
- Their generated asset folders, once the scene is gone and nothing else references the folder's assets.
- Scene copies under Checkpoints/ and OptimizationBaselines/: the save snapshots keep that history now.
- Review copies under _Review/.

Everything else is left alone. Archiving first takes a save snapshot (if the project has one), then moves each
item with its .meta into a dated folder with a MANIFEST.json, so it can be put back by hand.
"""
import argparse
import datetime
import hashlib
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import unity_env  # noqa: E402

GENERATED = "Assets/VRUnityGenerated"
DATED = re.compile(r"^(?P<base>.+)-(?P<rank>Poor|Medium|Good|Excellent)-(?P<date>\d{8})(?:-(?P<n>\d+))?$")
TEXT_ASSETS = (".unity", ".prefab", ".asset", ".mat", ".controller", ".overrideController", ".anim", ".mask",
               ".playable", ".lighting")
SCENE_COPY_DIRS = ("Checkpoints", "OptimizationBaselines", "_Review")


def blueprint(scene):
    m = re.search(r"blueprintId: (\S+)", scene.read_text(errors="replace"))
    return m.group(1) if m else None


def guids_in(folder):
    found = set()
    for meta in folder.rglob("*.meta"):
        m = re.search(r"^guid: (\w{32})", meta.read_text(errors="replace"), re.M)
        if m:
            found.add(m.group(1))
    return found


def plan(project):
    """Returns (archive, keep) lists of (relative path, reason)."""
    gen = project / GENERATED
    archive, keep = [], []
    optimized = gen / "Optimized"
    groups = {}
    for scene in sorted(optimized.glob("*.unity")) if optimized.is_dir() else []:
        m = DATED.match(scene.stem)
        key = (m["base"], m["rank"]) if m else tuple(scene.stem.rsplit("-", 1)) if scene.stem.endswith(
            ("-Poor", "-Medium", "-Good", "-Excellent")) else None
        if key:
            groups.setdefault(key, []).append((scene, m))
    archived_stems = set()
    for (base, rank), scenes in groups.items():
        stable = next((s for s, m in scenes if m is None), None)
        stable_slot = blueprint(stable) if stable else None
        dated = sorted(((s, m) for s, m in scenes if m), key=lambda sm: (sm[1]["date"], int(sm[1]["n"] or 1)))
        for i, (scene, m) in enumerate(dated):
            rel, slot = scene.relative_to(project), blueprint(scene)
            newer = stable is not None or i < len(dated) - 1
            if slot and slot != stable_slot:
                keep.append((rel, f"holds an upload slot; move it with optimize_avatar.py --slot-from {rel}"))
            elif not newer:
                keep.append((rel, "newest variant of its scene and rank"))
            else:
                archive.append((rel, "superseded by " + (f"{stable.name}" if stable else "a newer dated variant")
                                + (" (same slot)" if slot else "")))
                archived_stems.add(scene.stem)
    # Asset folders of dated variants whose scene is gone (or going).
    remaining_text = None
    for folder in sorted(p for p in optimized.iterdir() if p.is_dir()) if optimized.is_dir() else []:
        if not DATED.match(folder.name):
            continue
        if (optimized / (folder.name + ".unity")).exists() and folder.name not in archived_stems:
            continue
        guids = guids_in(folder)
        if remaining_text is None:  # read once: every text asset outside the candidate folders
            remaining_text = {}
            for path in (project / "Assets").rglob("*"):
                if path.suffix in TEXT_ASSETS and path.is_file():
                    remaining_text[path] = None
        users = []
        for path in remaining_text:
            if folder in path.parents or path.stem in archived_stems:
                continue
            if remaining_text[path] is None:
                remaining_text[path] = path.read_text(errors="replace")
            if any(g in remaining_text[path] for g in guids):
                users.append(path.relative_to(project))
        rel = folder.relative_to(project)
        if users:
            keep.append((rel, f"assets still referenced by {users[0]}" + (f" and {len(users) - 1} more" if len(users) > 1 else "")))
        else:
            archive.append((rel, "generated assets of a variant that no longer exists"))
    for name in SCENE_COPY_DIRS:
        for scene in sorted((gen / name).rglob("*.unity")) if (gen / name).is_dir() else []:
            archive.append((scene.relative_to(project), "scene copy; the save snapshots keep this history"))
    return archive, keep


def snapshot_first(project):
    git_dir = Path.home() / "UnitySnapshots" / (project.name + ".git")
    if not git_dir.is_dir():
        return "no save snapshots for this project"
    git = ["git", f"--git-dir={git_dir}", f"--work-tree={project}"]
    subprocess.run(git + ["add", "-A"], cwd=project, check=True)
    if subprocess.run(git + ["diff", "--cached", "--quiet"], cwd=project).returncode != 0:
        subprocess.run(git + ["commit", "-q", "-m", "Before prune_generated.py archived superseded items"], cwd=project, check=True)
    return "snapshot taken"


def sha256(path):
    if path.is_dir():
        return None
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("project", type=Path)
    ap.add_argument("--archive", action="store_true", help="move the listed items out of the project")
    ap.add_argument("--to", type=Path, help="archive folder (default ~/UnityAgentReports/archive/<project>-<time>)")
    args = ap.parse_args(argv)
    project = args.project.resolve()
    archive, keep = plan(project)
    for rel, why in keep:
        print(f"keep     {rel}  ({why})")
    for rel, why in archive:
        print(f"archive  {rel}  ({why})")
    if not archive:
        print("Nothing to archive.")
        return
    if not args.archive:
        print(f"\n{len(archive)} item(s) would be archived. Run again with --archive (Unity closed) to move them.")
        return
    problem = unity_env.check_editors(project, live=False, allow_other_projects=True)
    if problem:
        raise SystemExit(f"Close Unity first: {problem}")
    note = snapshot_first(project)
    dest = (args.to or Path.home() / "UnityAgentReports" / "archive"
            / f"{project.name}-{datetime.datetime.now():%Y%m%d-%H%M%S}").resolve()
    manifest = []
    for rel, why in archive:
        for item in (project / rel, project / (str(rel) + ".meta")):
            if not item.exists():
                continue
            target = dest / item.relative_to(project)
            target.parent.mkdir(parents=True, exist_ok=True)
            manifest.append({"path": str(item.relative_to(project)), "reason": why, "sha256": sha256(item)})
            shutil.move(str(item), str(target))
    (dest / "MANIFEST.json").write_text(json.dumps({"project": str(project), "items": manifest}, indent=2) + "\n")
    print(f"\nArchived {len(archive)} item(s) to {dest} ({note}). To undo, move them back with their .meta files.")


if __name__ == "__main__":
    main()
