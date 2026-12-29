import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import history_capture_run as capture
import history_fresh
import history_release
import history_release_prepare


class FreshHistoryTests(unittest.TestCase):
    def case(self, name="producer"):
        return {
            "test_id": name, "test_name": name, "definition": "Example." + name, "arguments": [],
            "replay_factory": "Factory", "deferred_theory": False, "skip_reason": None,
        }

    def policy(self, non_producers=None):
        return {"version": 1, "minimum_definitions": 1, "minimum_instances": 1, "non_producers": non_producers or []}

    def fixture(self, root):
        runner = root / "runner.dll"
        runner.write_bytes(b"original tests")
        (root / "Temporalio.dll").write_bytes(b"SDK under test")
        fresh = root / "fresh"
        folder = fresh / "1.23.0.0" / "recipe" / "history"
        folder.mkdir(parents=True)
        history = folder / "history.json"
        history.write_bytes(b"original history")
        (folder / "manifest.json").write_text(json.dumps({
            "test_id": "producer", "workflow_environment": "local", "run_id": "run",
            "source_revision": "a" * 40, "history_sha256": hashlib.sha256(history.read_bytes()).hexdigest(),
            "test_assembly": {"sha256": capture.digest(runner)},
            "sdk_assembly": {"sha256": capture.digest(root / "Temporalio.dll")},
            "runtime": ".NET 10.0.11",
        }))
        (fresh / "reports").mkdir()
        self.report(fresh, "producer", 1, 1, 0)
        return fresh, runner

    def report(self, fresh, name, candidates, retained, omitted):
        (fresh / "reports" / f"{name}.json").write_text(json.dumps({
            "test_id": name, "source_revision": "a" * 40, "candidates": candidates,
            "retained": retained, "no_completed_workflow_task": omitted, "exact_duplicates": 0,
            "executions": [
                {"namespace": "default", "workflow_id": f"{name}-{i}", "run_id": f"run-{i}",
                 "replayable": i < retained} for i in range(candidates)
            ],
        }))

    def test_full_enrollment_has_no_case_cap(self):
        cases = [self.case(str(i)) for i in range(500)]
        self.assertEqual(cases, capture.enroll({"cases": cases}, self.policy()))

    def test_deferred_skipped_empty_and_reduced_enrollment_fail(self):
        with self.assertRaises(ValueError):
            capture.enroll({"cases": []}, self.policy())
        for field, value in (("deferred_theory", True), ("skip_reason", "skipped")):
            case = self.case()
            case[field] = value
            with self.assertRaisesRegex(ValueError, "non-skipped"):
                capture.enroll({"cases": [case]}, self.policy())
        policy = self.policy()
        policy["minimum_instances"] = 2
        with self.assertRaisesRegex(ValueError, "decreased"):
            capture.enroll({"cases": [self.case()]}, policy)

    def test_complete_capture_is_bound_to_test_and_sdk_builds(self):
        with tempfile.TemporaryDirectory() as temporary:
            fresh, runner = self.fixture(Path(temporary))
            result = capture.verify_capture([self.case()], self.policy(), fresh, runner)
            self.assertEqual(1, result["histories"])
            (runner.parent / "Temporalio.dll").write_bytes(b"different SDK")
            with self.assertRaisesRegex(ValueError, "this test/SDK build"):
                capture.verify_capture([self.case()], self.policy(), fresh, runner)

    def test_missing_report_is_not_a_non_producer(self):
        with tempfile.TemporaryDirectory() as temporary:
            fresh, runner = self.fixture(Path(temporary))
            (fresh / "reports/producer.json").unlink()
            with self.assertRaisesRegex(ValueError, "Incomplete capture"):
                capture.verify_capture([self.case()], self.policy(), fresh, runner)

    def test_empty_capture_fails_even_with_explicit_non_producer(self):
        with tempfile.TemporaryDirectory() as temporary:
            fresh = Path(temporary)
            (fresh / "reports").mkdir()
            self.report(fresh, "producer", 0, 0, 0)
            rule = {**self.case(), "candidates": 0, "reason": "No execution"}
            with self.assertRaisesRegex(ValueError, "Empty fresh"):
                capture.verify_capture([self.case()], self.policy([rule]), fresh, fresh / "unused.dll")

    def test_zero_history_needs_an_exact_concrete_non_producer_rule(self):
        with tempfile.TemporaryDirectory() as temporary:
            fresh, runner = self.fixture(Path(temporary))
            absent = self.case("non-producer")
            self.report(fresh, "non-producer", 1, 0, 1)
            cases = [self.case(), absent]
            with self.assertRaisesRegex(ValueError, "Producer emitted no"):
                capture.verify_capture(cases, self.policy(), fresh, runner)
            policy = self.policy([{**absent, "candidates": 1, "reason": "An unpolled prefix"}])
            result = capture.verify_capture(cases, policy, fresh, runner)
            self.assertEqual(1, len(result["non_producers"]))
            policy["non_producers"][0]["arguments"] = [{"type": "System.Boolean", "value": "True"}]
            with self.assertRaisesRegex(ValueError, "Producer emitted no"):
                capture.verify_capture(cases, policy, fresh, runner)

    def test_accounting_cannot_omit_recorded_executions(self):
        with tempfile.TemporaryDirectory() as temporary:
            fresh, runner = self.fixture(Path(temporary))
            self.report(fresh, "producer", 2, 1, 0)
            with self.assertRaisesRegex(ValueError, "accounting"):
                capture.verify_capture([self.case()], self.policy(), fresh, runner)

    def test_release_and_pr_share_enrollment_and_strict_replay_functions(self):
        self.assertIs(history_release_prepare.capture_and_replay, capture.capture_and_replay)
        self.assertIs(history_fresh.discover_enrollment, capture.discover_enrollment)
        self.assertIs(history_fresh.replay_capture, capture.replay_capture)
        self.assertIs(history_release.strict_replay, capture.strict_replay)

    def test_pr_replays_existing_capture_without_rerunning_tests(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            fresh, runner = self.fixture(root)
            policy = root / "policy.json"
            policy.write_text(json.dumps(self.policy()))
            argv = ["history_fresh.py", "--runner", str(runner), "--output", str(root)]

            def discover(command, **kwargs):
                self.assertEqual(["dotnet", str(runner), "history-discover"], command[:3])
                Path(command[-1]).write_text(json.dumps({"cases": [self.case()]}))

            with patch.object(sys, "argv", argv), patch.object(history_fresh, "POLICY", policy), \
                    patch.object(capture.subprocess, "run", side_effect=discover) as run, \
                    patch.object(capture, "strict_replay", return_value={"loaded": [{"cases": 1, "failures": 0}]}) as replay:
                history_fresh.main()

            run.assert_called_once()
            replay.assert_called_once_with(fresh, runner, runner, validation_directory=root / "validation")
            self.assertEqual(1, json.loads((root / "summary.json").read_text())["replayed"])

    def test_replay_failure_is_never_deduplicated_or_accepted(self):
        with tempfile.TemporaryDirectory() as temporary:
            runner = Path(temporary) / "runner.dll"
            (runner.parent / "Temporalio.dll").write_bytes(b"SDK")
            with patch.object(capture.corpus, "replay", side_effect=subprocess.CalledProcessError(1, "replay")):
                with self.assertRaises(subprocess.CalledProcessError):
                    capture.strict_replay(runner.parent, runner, runner)

    def test_common_finalizer_propagates_raw_failure_without_success_summary(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            error = subprocess.CalledProcessError(1, "strict replay")
            with patch.object(capture, "capture_full", return_value={"directory": str(root / "fresh")}), \
                    patch.object(capture, "strict_replay", side_effect=error):
                with self.assertRaises(subprocess.CalledProcessError):
                    capture.capture_and_replay(root / "runner.dll", Path("tests.csproj"), root, root, {})
            self.assertFalse((root / "summary.json").exists())

    def test_gate_is_before_pins_and_aggregate_rejects_skipped_required_build(self):
        workflow = (capture.corpus.ROOT / ".github/workflows/ci.yml").read_text()
        self.assertLess(workflow.index("scripts/history_fresh.py"),
                        workflow.index("name: Read approved .NET history corpus pin"))
        self.assertIn("needs.build-lint-test.result != 'success'", workflow)
        self.assertIn('os: [ubuntu-latest,', workflow)
        test_step = workflow.split("name: Test\n", 1)[1].split("\n      - name:", 1)[0]
        self.assertIn("TEMPORAL_TEST_HISTORY_DIR:", test_step)
        self.assertIn("dotnet test --no-build", test_step)
        self.assertNotIn("history_fresh.py", test_step)
        step = workflow.split("name: Strictly replay fresh PR histories", 1)[1].split("\n      - name:", 1)[0]
        self.assertIn("scripts/history_fresh.py", step)
        self.assertNotIn("secrets.", step)
        self.assertNotIn("upload-artifact", step)
        self.assertNotIn("core-history", step)


if __name__ == "__main__":
    unittest.main()
