"""Source-identity regression checks for the .NET corpus launcher."""

from pathlib import Path
import re
import tempfile
import unittest

import history_corpus as corpus


class HistoryCorpusTests(unittest.TestCase):
    def test_backports_preserve_original_test_and_workflow_bodies(self):
        for version in corpus.RELEASES:
            for name in ("WorkflowWorkerTests.cs", "WorkflowReplayerTests.cs"):
                with self.subTest(version=version, file=name):
                    path = corpus.TESTS / "Worker" / name
                    original = corpus.run("git", "show", f"{version}:{path}") + "\n"
                    current = (corpus.ROOT / path).read_text()
                    backport, definitions = corpus.backport_test_file(current, original)
                    self.assertEqual(23 if name == "WorkflowWorkerTests.cs" else 3, definitions)
                    restored = re.sub(
                        r"\n    public static WorkflowReplayer CreateHistoryReplayer\(\) =>\n.*?;\n",
                        "", backport, flags=re.S,
                    )
                    restored = re.sub(
                        r"\[History\.History(Fact|Theory)\(nameof\(CreateHistoryReplayer\)\)\]",
                        r"[\1]", restored,
                    ).replace("\nusing History = Temporalio.Tests.History;", "")
                    self.assertEqual(original, restored)

    def test_missing_historical_case_fails_instead_of_silently_reducing_coverage(self):
        path = corpus.TESTS / "Worker/WorkflowReplayerTests.cs"
        current = (corpus.ROOT / path).read_text()
        original = corpus.run("git", "show", f"1.10.0:{path}").replace(
            "ReplayWorkflowAsync_SimpleRun_Succeeds",
            "ReplayWorkflowAsync_DifferentTest",
        )
        with self.assertRaisesRegex(ValueError, "not found uniquely"):
            corpus.backport_test_file(current, original)

    def test_archive_requires_immutable_commit_identity(self):
        with tempfile.TemporaryDirectory() as temporary:
            destination = Path(temporary) / "sources"
            with self.assertRaisesRegex(ValueError, "full SDK commit"):
                corpus.extract("HEAD", destination)
            self.assertFalse(destination.exists())


if __name__ == "__main__":
    unittest.main()
