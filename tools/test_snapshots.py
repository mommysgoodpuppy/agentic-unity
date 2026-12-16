import argparse
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import snapshots

SCENE = "Assets/VRUnityGenerated/A.unity"


class SnapshotsTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        root = Path(self.tmp.name)
        self.project, self.git_dir = root / "Project", root / "Project.git"
        (self.project / "Assets/VRUnityGenerated").mkdir(parents=True)
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "user.name", "test")
        self.write("version 1")
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "first")
        patcher = mock.patch.object(snapshots, "git_dir_for", lambda project: self.git_dir)
        patcher.start()
        self.addCleanup(patcher.stop)
        self.s = snapshots.Snapshots(self.project)

    def tearDown(self):
        self.tmp.cleanup()

    def git(self, *args):
        return subprocess.run(["git", f"--git-dir={self.git_dir}", f"--work-tree={self.project}", *args],
                              cwd=self.project, check=True, capture_output=True, text=True).stdout.strip()

    def write(self, text):
        (self.project / SCENE).write_text(text)

    def test_checkpoint_resolves_by_label_and_restores(self):
        self.write("version 2")
        snapshots.cmd_checkpoint(self.s, argparse.Namespace(scene=SCENE, label="good-fit"))
        self.write("version 3, broken")
        sha = self.s.resolve("good-fit")
        self.assertEqual(self.s.scene_at(sha, SCENE)[1], b"version 2")
        with mock.patch.object(snapshots, "require_closed", lambda *a: None):
            snapshots.cmd_restore(self.s, argparse.Namespace(ref="good-fit", scene=SCENE))
        self.assertEqual((self.project / SCENE).read_text(), "version 2")
        # The overwritten state stays reachable.
        self.assertEqual(self.git("show", f"HEAD:{SCENE}"), "version 3, broken")

    def test_review_copies_are_excluded_and_cleaned(self):
        first = self.git("rev-parse", "HEAD")
        self.write("version 2")
        snapshots.cmd_open(self.s, argparse.Namespace(ref=first, scene=SCENE))
        review = self.project / snapshots.review_path(SCENE, first)
        self.assertEqual(review.read_text(), "version 1")
        self.assertEqual(self.git("status", "--short", "--", snapshots.REVIEW), "")  # never snapshotted
        # The next open replaces the previous copy rather than adding one.
        self.git("add", "-A"); self.git("commit", "-q", "-m", "second")
        second = self.git("rev-parse", "HEAD")
        with mock.patch.object(snapshots.unity_env, "check_editors", lambda *a, **k: None):
            snapshots.cmd_open(self.s, argparse.Namespace(ref=second, scene=SCENE))
        self.assertFalse(review.exists())
        self.assertEqual(len(snapshots.review_files(self.project)), 1)
        with mock.patch.object(snapshots, "require_closed", lambda *a: None):
            snapshots.cmd_clean(self.s, argparse.Namespace())
        self.assertEqual(snapshots.review_files(self.project), [])

    def test_unknown_ref_and_bad_label(self):
        with self.assertRaises(SystemExit):
            self.s.resolve("no-such-thing")
        with self.assertRaises(SystemExit):
            snapshots.label_ok("has spaces")


if __name__ == "__main__":
    unittest.main()
