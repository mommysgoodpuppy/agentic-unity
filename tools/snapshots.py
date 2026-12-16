#!/usr/bin/env python3
"""Browse and use a project's save snapshots instead of keeping copies of scenes in the project.

    uv run tools/snapshots.py PROJECT list [--scene SCENE] [-n 20]
    uv run tools/snapshots.py PROJECT checkpoint SCENE LABEL     # tag the saved state; the open editor: `checkpoint` recipe
    uv run tools/snapshots.py PROJECT diff REF [--scene SCENE]
    uv run tools/snapshots.py PROJECT open REF SCENE             # a review copy, replacing the previous one
    uv run tools/snapshots.py PROJECT restore REF SCENE          # put the scene back as it was at REF (Unity closed)
    uv run tools/snapshots.py PROJECT clean                      # delete review copies (open does this itself)

Snapshots are the separate repository ~/UnitySnapshots/<project>.git that every Unity save commits to (see
tools/init_snapshots.py). A checkpoint is a tag, checkpoint/<date>-<label>, on a snapshot. REF is anything git
understands: a checkpoint name (with or without "checkpoint/"), a commit, HEAD~3, or main@{yesterday}.

Review copies are the only scenes this writes into the project: Unity can only open a scene inside Assets. They
exist only while you look at one. `open` replaces the previous copy (with Unity closed; while it runs, an older
copy may be the open scene, so it's removed by the next `open` or `clean`), and the snapshots skip the folder.
"""
import argparse
import datetime
import re
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import unity_env  # noqa: E402

REVIEW = "Assets/VRUnityGenerated/_Review"
EXCLUDE_LINE = "/" + REVIEW + "/"


def git_dir_for(project):
    return Path.home() / "UnitySnapshots" / (Path(project).name + ".git")


class Snapshots:
    def __init__(self, project):
        self.project = Path(project).resolve()
        self.git_dir = git_dir_for(self.project)
        if not self.git_dir.is_dir():
            raise SystemExit(f"No snapshot repository at {self.git_dir}; create it with tools/init_snapshots.py")
        self.ensure_review_excluded()

    def git(self, *args, check=True, text=True, input=None):
        result = subprocess.run(["git", f"--git-dir={self.git_dir}", f"--work-tree={self.project}", *args],
                                cwd=self.project, capture_output=True, text=text, input=input)
        if check and result.returncode != 0:
            raise SystemExit(f"git {' '.join(args)} failed: {(result.stderr or b'').strip() if text else result.stderr}")
        return result.stdout.strip() if text else result.stdout

    def ok(self, *args):
        """True when the git command succeeds (for checks like `diff --quiet` and `cat-file -e`)."""
        return subprocess.run(["git", f"--git-dir={self.git_dir}", f"--work-tree={self.project}", *args],
                              cwd=self.project, capture_output=True).returncode == 0

    def commit_saved(self, message):
        """Snapshot the files on disk now, if they differ from the latest snapshot."""
        self.git("add", "-A")
        if not self.ok("diff", "--cached", "--quiet"):
            self.git("commit", "-q", "-m", message)

    def ensure_review_excluded(self):
        """Older snapshot repositories predate the review folder; add it to their exclude list."""
        exclude = self.git_dir / "info" / "exclude"
        lines = exclude.read_text().splitlines() if exclude.exists() else []
        if EXCLUDE_LINE not in lines:
            exclude.parent.mkdir(exist_ok=True)
            exclude.write_text("\n".join(lines + ["# Review copies from tools/snapshots.py open", EXCLUDE_LINE]) + "\n")

    def resolve(self, ref):
        """A commit, a git revision, a full checkpoint name, or just its label (the newest checkpoint with it)."""
        for candidate in (ref, "checkpoint/" + ref):
            sha = self.git("rev-parse", "--verify", "--quiet", candidate + "^{commit}", check=False)
            if sha:
                return sha
        named = [t for t in self.git("for-each-ref", "--sort=-creatordate", "--format=%(refname:short)",
                                     "refs/tags/checkpoint/").splitlines() if t.endswith("-" + ref)]
        if named:
            return self.git("rev-parse", named[0] + "^{commit}")
        raise SystemExit(f"No snapshot or checkpoint {ref!r}; see `list`")

    def scene_at(self, ref, scene):
        sha = self.resolve(ref)
        if not self.ok("cat-file", "-e", f"{sha}:{scene}"):
            raise SystemExit(f"{scene} is not in snapshot {sha[:10]}")
        return sha, self.git("cat-file", "blob", f"{sha}:{scene}", text=False)


def require_closed(project, what):
    problem = unity_env.check_editors(project, live=False, allow_other_projects=True)
    if problem:
        raise SystemExit(f"{what} needs Unity closed on this project: {problem}")


def label_ok(label):
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]{0,60}", label):
        raise SystemExit("Use a short label of letters, digits, '.', '_' or '-'")
    return label


def cmd_list(s, args):
    tags = s.git("for-each-ref", "--sort=-creatordate", "--format=%(refname:short)\t%(creatordate:short)\t%(subject)",
                 "refs/tags/checkpoint/")
    print("Checkpoints:" if tags else "No checkpoints yet.")
    for line in tags.splitlines()[:args.n]:
        print("  " + line.replace("\t", "  "))
    path = ["--", args.scene] if args.scene else []
    log = s.git("log", f"-{args.n}", "--format=%h  %ad  %s", "--date=format:%Y-%m-%d %H:%M", *path)
    print(f"\nRecent snapshots{' of ' + args.scene if args.scene else ''}:")
    print("\n".join("  " + line for line in log.splitlines()) or "  (none)")


def cmd_checkpoint(s, args):
    if not (s.project / args.scene).is_file():
        raise SystemExit(f"No scene {args.scene}")
    s.commit_saved(f"Checkpoint: {args.label}")  # so the tag points at exactly the files on disk
    tag = f"checkpoint/{datetime.datetime.now():%Y%m%d-%H%M%S}-{label_ok(args.label)}"
    s.git("tag", "-a", tag, "-m", f"{args.label} ({args.scene})", "HEAD")
    print(f"{tag} -> {s.git('rev-parse', '--short', 'HEAD')} (saved state of {args.scene})")


def cmd_diff(s, args):
    sha = s.resolve(args.ref)
    path = ["--", args.scene] if args.scene else []
    print(s.git("diff", "--stat", sha, *path) or "No differences from the files on disk.")


def review_path(scene, sha):
    return f"{REVIEW}/{Path(scene).stem}@{sha[:10]}.unity"


def review_files(project):
    review = project / REVIEW
    return sorted(review.glob("*")) if review.is_dir() else []


def remove_review_copies(project, keep=None):
    """Delete review copies (and their .meta files), except `keep`. Returns how many files went."""
    gone = [f for f in review_files(project) if keep is None or f.name not in (keep.name, keep.name + ".meta")]
    for f in gone:
        f.unlink()
    return len(gone)


def cmd_open(s, args):
    sha, data = s.scene_at(args.ref, args.scene)
    target = s.project / review_path(args.scene, sha)
    if unity_env.check_editors(s.project, live=False, allow_other_projects=True) is None:
        remove_review_copies(s.project, keep=target)
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_bytes(data)
    print(f"Review copy: {review_path(args.scene, sha)}")
    print("Unity imports it on its next refresh (focus the editor, or send the `refresh` recipe). "
          "Asset references point at today's assets, which may differ from that snapshot's.")


def cmd_restore(s, args):
    require_closed(s.project, "restore")
    sha, data = s.scene_at(args.ref, args.scene)
    target = s.project / args.scene
    if target.exists() and target.read_bytes() == data:
        print(f"{args.scene} already matches {sha[:10]}")
        return
    s.commit_saved(f"Before restoring {args.scene} to {sha[:10]}")  # keep the current state reachable
    target.write_bytes(data)
    print(f"Restored {args.scene} to snapshot {sha[:10]}. The state before is the latest snapshot.")


def cmd_clean(s, args):
    if not review_files(s.project):
        print("No review copies.")
        return
    require_closed(s.project, "clean")
    print(f"Removed {remove_review_copies(s.project)} files from {REVIEW}")


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("project", type=Path)
    sub = ap.add_subparsers(dest="command", required=True)
    p = sub.add_parser("list"); p.add_argument("--scene"); p.add_argument("-n", type=int, default=20)
    p = sub.add_parser("checkpoint"); p.add_argument("scene"); p.add_argument("label")
    p = sub.add_parser("diff"); p.add_argument("ref"); p.add_argument("--scene")
    p = sub.add_parser("open"); p.add_argument("ref"); p.add_argument("scene")
    p = sub.add_parser("restore"); p.add_argument("ref"); p.add_argument("scene")
    sub.add_parser("clean")
    args = ap.parse_args(argv)
    s = Snapshots(args.project)
    {"list": cmd_list, "checkpoint": cmd_checkpoint, "diff": cmd_diff, "open": cmd_open,
     "restore": cmd_restore, "clean": cmd_clean}[args.command](s, args)


if __name__ == "__main__":
    main()
