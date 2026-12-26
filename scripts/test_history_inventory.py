import unittest

import history_inventory as inventory


class HistoryInventoryTests(unittest.TestCase):
    def case(self, classification="history-generating-or-attempting"):
        return {
            "classification": classification,
            "test": {"test_id": "case-id", "definition": "Example.Test", "replay_factory": None},
        }

    def test_missing_factory_is_not_an_exclusion(self):
        result = inventory.account(self.case(), {}, {}, {})
        self.assertEqual("unreviewed", result["status"])

    def test_blocker_requires_test_specific_evidence(self):
        with self.assertRaisesRegex(ValueError, "concrete evidence"):
            inventory.account(self.case(), {}, {}, {"Example.Test": {"reason": "missing factory"}})

    def test_empty_successful_export_is_distinct_from_missing_capture(self):
        result = inventory.account(self.case(), {"case-id": [{"candidates": 0}]}, {}, {})
        self.assertEqual("passed-without-replayable-history", result["status"])

    def test_evidence_does_not_claim_replay_validation(self):
        result = inventory.account(
            self.case(), {"case-id": [{"candidates": 1}]}, {"case-id": [{"run_id": "run"}]}, {},
        )
        self.assertEqual("exported", result["status"])
        self.assertNotIn("replay_validated", result)


if __name__ == "__main__":
    unittest.main()
