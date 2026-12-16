import tempfile
import unittest
from pathlib import Path

import unity_env


def fake_proc(root, processes):
    for pid, args in processes.items():
        (root / str(pid)).mkdir()
        (root / str(pid) / "cmdline").write_bytes(b"\0".join(a.encode() for a in args) + b"\0")


class CheckEditorsTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.proc = Path(self.tmp.name) / "proc"
        self.proc.mkdir()
        self.project = Path(self.tmp.name) / "Project"
        self.other = Path(self.tmp.name) / "Other"

    def tearDown(self):
        self.tmp.cleanup()

    def check(self, processes, live, allow=False):
        fake_proc(self.proc, processes)
        return unity_env.check_editors(self.project, live, allow, proc=self.proc)

    def test_live_needs_an_editor(self):
        self.assertIn("No Unity editor", self.check({}, live=True))

    def test_live_with_one_editor_passes_and_helpers_are_ignored(self):
        self.assertIsNone(self.check({10: ["/u/Unity", "-projectPath", str(self.project)],
                                      11: ["/u/UnityShaderCompiler", "-projectPath", str(self.project)],
                                      12: ["/u/Unity.ILPP.Runner"]}, live=True))

    def test_live_with_editor_and_worker_fails(self):
        message = self.check({10: ["/u/Unity", "-projectPath", str(self.project)],
                              11: ["/u/Unity", "-batchmode", "-projectPath", str(self.project)]}, live=True)
        self.assertIn("More than one", message)

    def test_batch_refuses_open_project(self):
        self.assertIn("already has", self.check({10: ["/u/Unity", "-projectPath", str(self.project)]}, live=False))

    def test_other_project_fails_unless_allowed(self):
        processes = {10: ["/u/Unity", "-projectPath", str(self.project)], 20: ["/u/Unity", "-projectPath", str(self.other)]}
        self.assertIn("Other Unity editors", self.check(processes, live=True))
        self.assertIsNone(unity_env.check_editors(self.project, True, True, proc=self.proc))


if __name__ == "__main__":
    unittest.main()
