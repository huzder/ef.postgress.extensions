import unittest

from render_cte_examples import CASES, SOURCE, expected_executions, validate_capture
from pathlib import Path


class CaptureContractTests(unittest.TestCase):
    def test_real_test_source_declares_all_example_counts(self):
        counts = expected_executions(Path(SOURCE).read_text(), CASES)
        self.assertEqual(4, counts["row-locks"])
        self.assertEqual(3, counts["parameters"])
        self.assertEqual(1, counts["lock-update"])

    def test_missing_duplicate_and_zero_counts_are_rejected(self):
        for source in ('', 'await CaptureAsync(db, "x", 0);',
                       'await CaptureAsync(db, "x", 1); await CaptureAsync(db, "x", 2);'):
            with self.subTest(source=source), self.assertRaises(ValueError):
                expected_executions(source, {"x"})

    def test_multiple_executions_and_strict_capture_validation(self):
        sql = "WITH batch AS (SELECT 1) SELECT * FROM batch"
        entry = {"Sql": sql, "Message": "execute <unnamed>: " + sql}
        capture = {"Id": "row-locks", "Executions": [entry] * 4}
        validate_capture(capture, 9, "row-locks", 4)
        with self.assertRaisesRegex(ValueError, "expected 4, got 3"):
            validate_capture({**capture, "Executions": [entry] * 3}, 9, "row-locks", 4)
        with self.assertRaisesRegex(ValueError, "Missing real WITH"):
            validate_capture({"Id": "row-locks", "Executions": [{"Sql": sql, "Message": "not captured"}]}, 9, "row-locks", 1)


if __name__ == "__main__":
    unittest.main()
