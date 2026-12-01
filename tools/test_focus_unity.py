import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import focus_unity


class FocusFallbackChecks(unittest.TestCase):
    def test_exact_project_and_no_batch_or_ambiguous_process(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            project = root / "Project"
            paths = []
            for pid, args in enumerate([
                ["/editor/Unity", "-projectPath", str(root / "Project-other")],
                ["/editor/Unity", "-projectPath", str(project), "-batchmode"],
                ["/editor/Unity", "-projectPath", str(project)],
            ], 1):
                path = root / str(pid) / "cmdline"
                path.parent.mkdir()
                path.write_bytes(b"\0".join(os.fsencode(a) for a in args))
                paths.append(path)
            with patch.object(Path, "glob", return_value=paths):
                self.assertEqual(focus_unity.editor_pid(project), 3)
                paths.append(paths[-1])
                self.assertIsNone(focus_unity.editor_pid(project))

    def test_disabled_never_touches_desktop(self):
        with patch.dict(os.environ, {"AGENTIC_UNITY_DISABLE_FOCUS_NUDGE": "true"}), patch.object(focus_unity, "editor_pid") as pid:
            self.assertFalse(focus_unity.nudge("/project"))
            pid.assert_not_called()

    def test_missing_backend_never_touches_desktop(self):
        with patch.object(focus_unity.shutil, "which", return_value=None), patch.object(focus_unity.subprocess, "run") as run:
            self.assertFalse(focus_unity.nudge("/project"))
            run.assert_not_called()

    def run_nudge(self, fail_run=False, interrupt=False):
        calls = []

        def run(args, **kwargs):
            calls.append(args)
            if args[-1] == "org.kde.kwin.Script.run" and fail_run:
                raise subprocess.CalledProcessError(1, args)
            return subprocess.CompletedProcess(args, 0, stdout="7" if "loadDeclarativeScript" in args[-3] else "true")

        with patch.object(focus_unity.sys, "platform", "linux"), \
             patch.dict(os.environ, {"AGENTIC_UNITY_DISABLE_FOCUS_NUDGE": "0"}), \
             patch.object(focus_unity.shutil, "which", return_value="qdbus6"), \
             patch.object(focus_unity, "editor_pid", return_value=123), \
             patch.object(focus_unity.unity_env, "display_env", return_value={}), \
             patch.object(focus_unity.subprocess, "run", side_effect=run), \
             patch.object(focus_unity.time, "sleep", side_effect=KeyboardInterrupt if interrupt else None):
            if interrupt:
                with self.assertRaises(KeyboardInterrupt):
                    focus_unity.nudge("/project")
            else:
                self.assertEqual(focus_unity.nudge("/project"), not fail_run)
        self.assertIn("org.kde.kwin.Scripting.unloadScript", calls[-1])
        self.assertEqual(calls[0][-1], calls[-1][-1])

    def test_success_unloads_script(self):
        self.run_nudge()

    def test_failed_activation_unloads_script(self):
        self.run_nudge(fail_run=True)

    def test_interruption_unloads_script_for_restoration(self):
        self.run_nudge(interrupt=True)
