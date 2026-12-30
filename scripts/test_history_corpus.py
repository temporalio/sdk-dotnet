"""Source-identity regression checks for the .NET corpus launcher."""

from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import history_corpus as corpus


class HistoryCorpusTests(unittest.TestCase):
    def test_package_environment_initializes_clean_checkout_temporary_directory(self):
        with tempfile.TemporaryDirectory() as temporary:
            staging = Path(temporary) / "not-created"
            with patch.object(corpus, "STAGING", staging):
                environment = corpus.package_environment()
            self.assertTrue(Path(environment["TMPDIR"]).is_dir())

    def test_archive_requires_immutable_commit_identity(self):
        with tempfile.TemporaryDirectory() as temporary:
            destination = Path(temporary) / "sources"
            with self.assertRaisesRegex(ValueError, "full SDK commit"):
                corpus.extract("HEAD", destination)
            self.assertFalse(destination.exists())


if __name__ == "__main__":
    unittest.main()
