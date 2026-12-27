import argparse
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from history_artifacts import case_artifacts
import history_release as release
import history_release_prepare as prepare
import publish_history_corpus as publisher


class HistoryReleaseTests(unittest.TestCase):
    def case(self, root, name, content=b"history"):
        directory = root / "1.23.0.0" / name / "history"
        directory.mkdir(parents=True)
        (directory / "history.json").write_bytes(content)
        (directory / "manifest.json").write_text(json.dumps({
            "history_sha256": hashlib.sha256(content).hexdigest(),
        }))
        return directory / "manifest.json"

    def entry(self, root, manifest, decision="retain", representative=None):
        return {
            "case": str(manifest.resolve()), "decision": decision,
            "artifact_files": {p.relative_to(root).as_posix(): d for p, d in case_artifacts(manifest).items()},
            "representative": str(representative.resolve()) if representative else None,
        }

    def test_append_keeps_published_bytes_and_unresolved_cases(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            old = self.case(root / "baseline", "old")
            fresh = self.case(root / "fresh", "new", b"different")
            before = old.read_bytes()
            count = release.append_candidate(
                root / "baseline", root / "fresh",
                {"cases": [self.entry(root / "baseline", old), self.entry(root / "fresh", fresh)]},
                root / "candidate",
            )
            self.assertEqual(1, len(count))
            self.assertEqual(before, (root / "candidate" / old.relative_to(root / "baseline")).read_bytes())

    def test_proven_baseline_duplicate_is_a_no_op(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            old = self.case(root / "baseline", "old")
            fresh = self.case(root / "fresh", "new")
            entries = [self.entry(root / "baseline", old), self.entry(root / "fresh", fresh, "duplicate", old)]
            self.assertEqual([], release.append_candidate(
                root / "baseline", root / "fresh", {"cases": entries}, root / "candidate"))

    def test_changed_representative_is_rejected(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            old = self.case(root / "baseline", "old")
            fresh = self.case(root / "fresh", "new")
            entries = [self.entry(root / "baseline", old), self.entry(root / "fresh", fresh, "duplicate", old)]
            old.write_text(old.read_text() + "\n")
            with self.assertRaisesRegex(ValueError, "representative changed"):
                release.append_candidate(root / "baseline", root / "fresh", {"cases": entries}, root / "candidate")

    def test_conflicting_existing_case_is_never_overwritten(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.case(root / "baseline", "same", b"old")
            fresh = self.case(root / "fresh", "same", b"new")
            with self.assertRaisesRegex(ValueError, "overwrite"):
                release.append_candidate(
                    root / "baseline", root / "fresh",
                    {"cases": [self.entry(root / "fresh", fresh)]}, root / "candidate")

    def test_no_additions_publish_has_no_process_or_git_side_effects(self):
        with patch.object(publisher.subprocess, "run") as run, patch.object(publisher, "source_ref") as source:
            publisher.publish({"additions": 0}, Path("unused"), "")
            run.assert_not_called()
            source.assert_not_called()

    def test_unset_published_comparator_pin_fails_closed(self):
        with tempfile.TemporaryDirectory() as temporary:
            pin = Path(temporary) / "pin.json"
            pin.write_text(json.dumps({"version": 1, "repository": "temporalio/sdk-rust", "source_revision": None}))
            with patch.object(release, "TOOLS", pin):
                with self.assertRaises(ValueError):
                    release.tool_pin()

    def test_strict_replay_checks_the_actual_loaded_sdk(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "Temporalio.dll").write_bytes(b"SDK under test")
            with patch.object(release.corpus, "replay", return_value={
                "loaded": [{"sdk_assembly": {"sha256": "wrong SDK"}}],
            }):
                with self.assertRaisesRegex(ValueError, "requested runner SDK"):
                    release.strict_replay(root, None, root / "runner.dll", "10.0.11")

    def test_local_preview_cannot_be_published(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "validation.json"
            path.write_text(json.dumps({"version": 1, "local_validation": True}))
            with self.assertRaisesRegex(ValueError, "production-pinned"):
                publisher.validated(path)

    def test_candidate_metadata_is_bound_to_validation(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            manifest = self.case(root / "candidate", "case")
            validation = root / "validation.json"
            candidate = root / "candidate"
            validation.write_text(json.dumps({
                "version": 1, "local_validation": False, "source_revision": "a" * 40,
                "release_revision": "b" * 40, "baseline": "c" * 40,
                "candidate": str(candidate), "files": release.snapshot(candidate),
                "candidate_files": {},
            }))
            with self.assertRaisesRegex(ValueError, "metadata or file inventory"):
                publisher.validated(validation)

    def test_release_packages_require_the_exact_release_commit(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            with zipfile.ZipFile(root / "Temporalio.1.23.0.nupkg", "w") as archive:
                archive.writestr("Temporalio.nuspec", """
                    <package><metadata><id>Temporalio</id><version>1.23.0</version>
                    <repository url="https://github.com/temporalio/sdk-dotnet.git" commit="wrong"/>
                    </metadata></package>""")
            with self.assertRaisesRegex(ValueError, "requested release artifact"):
                prepare.package_feed(root, root / "feed", "1.23.0", "a" * 40)

    def test_unmerged_baseline_is_rejected_before_execution(self):
        with tempfile.TemporaryDirectory() as temporary:
            args = argparse.Namespace(
                output=Path(temporary) / "output", local_validation_revision=None, checkout=Path("unused"),
            )
            with patch.object(release.ci, "read_pin", return_value={}), \
                    patch.object(release.ci, "validate_checkout", return_value=(Path("unused"), {})), \
                    patch.object(release.ci, "require_approved", side_effect=ValueError("not merged")), \
                    patch.object(release.corpus, "replay") as replay:
                with self.assertRaisesRegex(ValueError, "not merged"):
                    release.validate(args)
                replay.assert_not_called()


if __name__ == "__main__":
    unittest.main()
