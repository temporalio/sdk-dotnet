"""Publication protocol and conservative source/configuration identity checks."""

import copy
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import history_corpus as corpus
import history_publication as publication


class HistoryPublicationTests(unittest.TestCase):
    def test_core_errors_and_unproven_source_pairs_are_retained(self):
        entries = [
            {"case": "a", "core_fingerprint": "core:match", "source_configuration_key": "same"},
            {"case": "b", "core_fingerprint": "core:match", "source_configuration_key": "same"},
            {"case": "c", "core_fingerprint": "core:match", "source_configuration_key": "different"},
            {"case": "d", "core_fingerprint": "core:match", "source_identity_reason": "missing source"},
            {"case": "e", "core_error": "unknown control data"},
        ]
        publication.retain_decisions(entries)
        self.assertEqual(["retain", "duplicate", "retain", "retain", "retain"],
                         [entry["decision"] for entry in entries])
        self.assertEqual("a", entries[1]["representative"])
        self.assertIn("missing source", entries[3]["reason"])
        self.assertIn("unknown control data", entries[4]["reason"])

    def test_application_identity_does_not_use_sdk_assembly_or_unrelated_source_identity(self):
        manifest = {
            "source_revision": corpus.run("git", "rev-parse", "HEAD"),
            "test_assembly": {"full_name": "Tests, Version=1.0.0.0", "sha256": "a" * 64},
            "replay_factory": "Tests:Create", "workflow_type": "Workflow",
            "workflow_environment": "local", "runtime": ".NET 10.0.11",
            "sdk_version": "1.0.0", "test_id": "one",
        }
        analysis = {"implementation": "1" * 64, "configuration": "2" * 64}
        first, _ = publication.application_identity(manifest, analysis)
        self.assertIsNotNone(first)
        other = copy.deepcopy(manifest)
        other.update(sdk_version="99.0.0", test_id="unrelated")
        self.assertEqual(first, publication.application_identity(other, analysis)[0])
        other["test_assembly"]["sha256"] = "b" * 64
        other["test_assembly"]["full_name"] = "Unrelated assembly identity"
        other["source_revision"] = "f" * 40
        self.assertEqual(first, publication.application_identity(other, analysis)[0])
        self.assertNotEqual(first, publication.application_identity(other, {
            **analysis, "configuration": "3" * 64,
        })[0])
        self.assertIsNone(publication.application_identity(other, {"error": "dynamic reachability"})[0])

    def test_core_jsonl_errors_are_explicit_and_protocol_paths_are_checked(self):
        paths = [Path("/history-one.json"), Path("/history-two.json")]
        process = SimpleNamespace(
            stdout=json.dumps({"path": str(paths[0]), "fingerprint": "core:one"}) + "\n" +
                   json.dumps({"path": str(paths[1]), "error": "unsupported marker"}) + "\n",
            stderr="", returncode=1,
        )
        with patch.object(publication.subprocess, "run", return_value=process) as run:
            results, diagnostics = publication.core_fingerprints(Path("/explicit/core-history"), paths)
        self.assertEqual("unsupported marker", results[str(paths[1])]["error"])
        self.assertEqual(1, diagnostics[0]["exit_code"])
        self.assertEqual("/explicit/core-history", run.call_args.args[0][0])
        process.stdout = json.dumps({"path": "/unrequested.json", "fingerprint": "core:one"})
        with patch.object(publication.subprocess, "run", return_value=process):
            with self.assertRaisesRegex(ValueError, "unexpected"):
                publication.core_fingerprints(Path("/explicit/core-history"), paths)

    def test_publication_requires_both_hash_bound_sdk_checks(self):
        case = {
            "case": "case", "relative_manifest": "sdk/recipe/history/manifest.json",
            "manifest_sha256": "manifest", "history_sha256": "history",
            "manifest": {
                "source_revision": "a" * 40,
                "test_assembly": {"full_name": "Tests"},
                "sdk_assembly": {"sha256": "producing"},
            },
        }
        def result(sdk):
            return {
                "cases": 1, "failures": 0, "sdk_assembly": {"sha256": sdk},
                "test_assembly": {"full_name": "Tests", "informational_version": "1.0+" + "a" * 40},
            }

        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            files = {
                case["relative_manifest"]: "manifest",
                "sdk/recipe/history/history.json": "history",
            }
            receipt = {"version": 1, "files": files, "loaded": [result("producing")]}
            path = directory / "receipt.json"
            path.write_text(json.dumps(receipt))
            publication.validation_evidence([case], directory, "producing")
            self.assertEqual({"producing": [str(path)], "current": [str(path)]}, case["validation"])
            with self.assertRaisesRegex(ValueError, "Missing hash-bound"):
                publication.validation_evidence([case], directory, "current")
            (directory / "current.json").write_text(json.dumps({
                "version": 1, "files": files, "loaded": [result("current")],
            }))
            publication.validation_evidence([case], directory, "current")
            case["artifact_files"] = {"sdk/recipe/history/storage/blob.payload": "blob"}
            with self.assertRaisesRegex(ValueError, "Missing hash-bound"):
                publication.validation_evidence([case], directory, "current")
            self.assertTrue(all(case["validation"].values()))
            case["history_sha256"] = "tampered"
            with self.assertRaisesRegex(ValueError, "Missing hash-bound"):
                publication.validation_evidence([case], directory, "current")


if __name__ == "__main__":
    unittest.main()
