import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

import history_ci as ci


class HistoryCiTests(unittest.TestCase):
    def pin(self, directory, revision=None):
        path = Path(directory) / "pin.json"
        path.write_text(json.dumps({
            "version": 1, "repository": ci.CORPUS_REPOSITORY,
            "source_repository": ci.SOURCE_REPOSITORY, "directory": "dotnet",
            "revision": revision,
        }))
        return path

    def test_missing_pin_fails_without_a_skip(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(ci, "PIN", self.pin(temporary)):
            with self.assertRaisesRegex(ValueError, "pending publication"):
                ci.read_pin()

    def test_mutable_ref_is_rejected(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(ci, "PIN", self.pin(temporary, "main")):
            with self.assertRaisesRegex(ValueError, "immutable commit"):
                ci.read_pin()

    def test_local_substitution_cannot_be_used_by_github_actions(self):
        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(ci, "PIN", self.pin(temporary)), \
                patch.dict(os.environ, {"GITHUB_ACTIONS": "true"}):
            with self.assertRaisesRegex(ValueError, "prohibited in CI"):
                ci.read_pin("a" * 40)

    def test_local_substitution_is_explicit_and_full_length(self):
        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(ci, "PIN", self.pin(temporary)), \
                patch.dict(os.environ, {"GITHUB_ACTIONS": "false"}):
            self.assertEqual("a" * 40, ci.read_pin("a" * 40)["revision"])
            with self.assertRaises(ValueError):
                ci.read_pin("abcdef")

    def test_validate_needs_only_the_pinned_checkout(self):
        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(ci, "PIN", self.pin(temporary, "a" * 40)), \
                patch.object(sys, "argv", ["history_ci.py", "validate", temporary]), \
                patch.object(ci, "validate_checkout", return_value=(Path(temporary), {"case_count": 1})) as validate, \
                patch.object(ci.subprocess, "run") as run:
            ci.main()
        self.assertEqual("a" * 40, validate.call_args.args[1]["revision"])
        run.assert_not_called()

    def test_source_fetch_is_bound_to_official_repository_and_exact_commit(self):
        with patch.object(ci.subprocess, "run") as run, patch.object(ci, "git", return_value="a" * 40):
            run.return_value.returncode = 1
            ci.fetch_sources({"sources": [{"revision": "a" * 40}]})
        self.assertEqual(
            ["git", "fetch", "--no-tags", ci.SOURCE_REPOSITORY, "a" * 40],
            run.call_args_list[-1].args[0],
        )

    def test_replay_refuses_live_export(self):
        with patch.dict(os.environ, {"TEMPORAL_TEST_HISTORY_DIR": "export"}):
            with self.assertRaisesRegex(ValueError, "disabled"):
                ci.replay(Path("unused"), Path("unused.dll"))

    def test_replay_rejects_a_producing_sdk_substituted_for_the_current_sdk(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            (directory / "Temporalio.dll").write_bytes(b"current SDK")
            with patch.object(ci.history_corpus, "replay", return_value={
                "loaded": [{"sdk_assembly": {"sha256": "not-the-current-sdk"}}],
            }):
                with self.assertRaisesRegex(ValueError, "current SDK under test"):
                    ci.replay(directory, directory / "runner.dll")


if __name__ == "__main__":
    unittest.main()
