import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import history_capture_run as capture


class HistoryCaptureRunTests(unittest.TestCase):
    def test_release_discovers_which_tests_to_run_without_requiring_per_test_reports(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            runner = root / "runner.dll"
            runner.write_bytes(b"test assembly")
            (root / "Temporalio.dll").write_bytes(b"release SDK")
            fresh = root / "fresh"

            def run(command, **kwargs):
                if command[2] == "history-discover":
                    Path(command[-1]).write_text(json.dumps({"cases": [
                        {"definition": "Example.Exports", "replay_factory": "Factory"},
                        {"definition": "Example.Exports", "replay_factory": "Factory"},
                        {"definition": "Example.SometimesExports", "replay_factory": "Factory"},
                        {"definition": "Example.Unmarked"},
                    ]}))
                else:
                    self.assertEqual("test", command[1])
                    self.assertEqual(
                        "FullyQualifiedName=Example.Exports|FullyQualifiedName=Example.SometimesExports", command[-1],
                    )
                    self.assertEqual(str(fresh), kwargs["env"]["TEMPORAL_TEST_HISTORY_DIR"])
                    fresh.mkdir()

            with patch.object(capture.subprocess, "run", side_effect=run) as subprocess_run, \
                    patch.object(capture, "strict_replay", return_value={"loaded": [{"cases": 1, "failures": 0}]}) as replay:
                summary = capture.capture_and_replay(runner, root / "tests.csproj", root, root, {})

            self.assertEqual(2, subprocess_run.call_count)
            replay.assert_called_once_with(fresh, runner, runner, validation_directory=root / "validation")
            self.assertFalse((fresh / "reports").exists())
            self.assertEqual(1, summary["replayed"])

    def test_release_rejects_an_empty_export(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            runner = root / "runner.dll"
            (root / "Temporalio.dll").write_bytes(b"release SDK")
            with self.assertRaisesRegex(ValueError, "No history cases"):
                capture.strict_replay(root / "fresh", runner, runner)

    def test_release_does_not_accept_a_replay_failure(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            runner = root / "runner.dll"
            error = subprocess.CalledProcessError(1, "history-replay")
            with patch.object(capture, "capture_release", return_value=root / "fresh"), \
                    patch.object(capture, "strict_replay", side_effect=error):
                with self.assertRaises(subprocess.CalledProcessError):
                    capture.capture_and_replay(runner, root / "tests.csproj", root, root, {})
            self.assertFalse((root / "summary.json").exists())


if __name__ == "__main__":
    unittest.main()
