import copy
import hashlib
import json
from pathlib import Path
import tempfile
import unittest

import history_artifacts as artifacts
import history_publication as publication


class HistoryArtifactTests(unittest.TestCase):
    def example(self, root):
        blob = b"\x12\x09untouched"
        digest = hashlib.sha256(blob).hexdigest()
        filename = f"storage/{digest}.payload"
        (root / "storage").mkdir()
        (root / filename).write_bytes(blob)
        index = {
            "version": 1,
            "drivers": [{
                "name": "mem", "type": "test.inmemory", "implementation": "OriginalDriver",
                "claims": [{"key": "original-key", "file": filename, "sha256": digest, "size": len(blob)}],
            }],
        }
        index_file = root / "in-memory-storage.json"
        index_file.write_text(json.dumps(index))
        history = root / "history.json"
        history.write_bytes(b"{}")
        manifest = root / "manifest.json"
        manifest.write_text(json.dumps({
            "history_sha256": artifacts.digest(history),
            "in_memory_storage": {
                "version": 1, "file": index_file.name, "sha256": artifacts.digest(index_file),
            },
        }))
        return manifest, index, filename

    def test_receipt_artifacts_include_exact_index_and_blob(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            manifest, _, filename = self.example(root)
            files = artifacts.case_artifacts(manifest)
            self.assertEqual(4, len(files))
            self.assertEqual(artifacts.digest(root / filename), files[root / filename])

    def test_missing_or_tampered_blob_is_rejected(self):
        for remove in (False, True):
            with self.subTest(remove=remove), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                manifest, _, filename = self.example(root)
                if remove:
                    (root / filename).unlink()
                else:
                    (root / filename).write_bytes(b"changed")
                with self.assertRaises((ValueError, FileNotFoundError)):
                    artifacts.case_artifacts(manifest)

    def test_duplicate_claim_and_escaping_path_are_rejected(self):
        for duplicate in (False, True):
            with self.subTest(duplicate=duplicate), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                manifest, index, _ = self.example(root)
                claims = index["drivers"][0]["claims"]
                if duplicate:
                    claims.append(copy.deepcopy(claims[0]))
                else:
                    claims[0]["file"] = "../outside.payload"
                index_file = root / "in-memory-storage.json"
                index_file.write_text(json.dumps(index))
                data = json.loads(manifest.read_text())
                data["in_memory_storage"]["sha256"] = artifacts.digest(index_file)
                manifest.write_text(json.dumps(data))
                with self.assertRaises(ValueError):
                    artifacts.case_artifacts(manifest)

    def test_storage_snapshot_is_part_of_application_configuration_identity(self):
        manifest = {
            "workflow_type": "Workflow", "workflow_environment": "local", "runtime": ".NET 10",
            "in_memory_storage": {"version": 1, "file": "in-memory-storage.json", "sha256": "a" * 64},
        }
        analysis = {"implementation": "1" * 64, "configuration": "2" * 64}
        before = publication.application_identity(manifest, analysis)[0]
        manifest["in_memory_storage"]["sha256"] = "b" * 64
        self.assertNotEqual(before, publication.application_identity(manifest, analysis)[0])


if __name__ == "__main__":
    unittest.main()
