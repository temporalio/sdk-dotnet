import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

import history_ci as ci


class HistoryCiTests(unittest.TestCase):
    def test_validate_uses_the_checked_out_snapshot_without_fetching(self):
        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(sys, "argv", ["history_ci.py", "validate", temporary]), \
                patch.object(ci, "validate_checkout", return_value=("a" * 40, Path(temporary), {"case_count": 1})) as validate, \
                patch.object(ci.subprocess, "run") as run:
            ci.main()
        validate.assert_called_once_with(Path(temporary))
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
