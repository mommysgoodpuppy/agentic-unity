import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import updates


def git(repo, *args):
    subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True,
                   env={**os.environ, "GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@t", "GIT_COMMITTER_NAME": "t",
                        "GIT_COMMITTER_EMAIL": "t@t"})


class UpdatesTest(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())

    def make_repo(self):
        upstream = self.tmp / "upstream"
        upstream.mkdir()
        git(upstream, "init", "-q", "-b", "main")
        (upstream / "unity/avatar").mkdir(parents=True)
        (upstream / "unity/world").mkdir(parents=True)
        (upstream / "unity/avatar/A.cs").write_text("a1")
        (upstream / "unity/avatar/B.shader").write_text("b1")
        (upstream / "unity/world/W.cs").write_text("w1")
        git(upstream, "add", ".")
        git(upstream, "commit", "-q", "-m", "one")
        clone = self.tmp / "clone"
        git(self.tmp, "clone", "-q", str(upstream), str(clone))
        return upstream, clone

    def test_counts_commits_behind_upstream(self):
        upstream, clone = self.make_repo()
        with mock.patch.object(updates, "REPO", clone):
            self.assertEqual(updates.behind_upstream(force_fetch=True), 0)
            (upstream / "unity/avatar/A.cs").write_text("a2")
            git(upstream, "commit", "-q", "-am", "two")
            self.assertEqual(updates.behind_upstream(), 0)  # fetched less than a day ago
            self.assertEqual(updates.behind_upstream(force_fetch=True), 1)
            self.assertEqual(len(updates.notices()), 1)

    def test_no_upstream_is_quiet(self):
        upstream, _ = self.make_repo()
        with mock.patch.object(updates, "REPO", upstream):
            self.assertIsNone(updates.behind_upstream())

    def test_stale_and_missing_helpers(self):
        _, clone = self.make_repo()
        editor = self.tmp / "project/Assets/VRUnityAgent/Editor"
        editor.mkdir(parents=True)
        (editor / "A.cs").write_text("old")
        with mock.patch.object(updates, "REPO", clone):
            # Only the avatar kind is installed: W.cs (world) isn't reported missing.
            self.assertEqual(updates.stale_helpers(self.tmp / "project"), (["A.cs"], ["B.shader"]))
            (editor / "A.cs").write_text("a1")
            (editor / "B.shader").write_text("b1")
            self.assertEqual(updates.stale_helpers(self.tmp / "project"), ([], []))
            self.assertEqual(updates.stale_helpers(self.tmp / "nothing"), ([], []))

    def test_opt_out_and_failures_stay_silent(self):
        with mock.patch.dict(os.environ, {"AGENTIC_UNITY_NO_UPDATE_CHECK": "1"}), \
                mock.patch.object(updates, "notices", side_effect=AssertionError):
            updates.print_notices()
        with mock.patch.object(updates, "notices", side_effect=RuntimeError):
            updates.print_notices()


if __name__ == "__main__":
    unittest.main()
