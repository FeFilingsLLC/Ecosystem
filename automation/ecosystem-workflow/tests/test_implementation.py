import unittest

from ecosystem_workflow.implementation import (
    ImplementationError,
    parse_implementation_result,
)


class ImplementationParsingTests(unittest.TestCase):
    def test_ready_for_pr(self):
        decision = parse_implementation_result(
            "IMPLEMENTATION:\nChanged docs/example.md\nTESTS:\nnot run: docs only\nSTATUS: READY-FOR-PR"
        )
        self.assertEqual(decision.status, "READY-FOR-PR")
        self.assertIn("docs/example.md", decision.summary)

    def test_blocked_or_missing_status_rejected(self):
        for text in (
            "",
            "IMPLEMENTATION:\nstuff\nSTATUS: BLOCKED",
            "IMPLEMENTATION:\nstuff",
        ):
            with self.subTest(text=text):
                with self.assertRaises(ImplementationError):
                    parse_implementation_result(text)


if __name__ == "__main__":
    unittest.main()
