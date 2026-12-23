import unittest

from ecosystem_workflow.implementation import (
    ImplementationError,
    _issue_payload,
    parse_implementation_result,
)


class ImplementationParsingTests(unittest.TestCase):
    def test_ready_for_pr(self):
        decision = parse_implementation_result(
            "IMPLEMENTATION:\nChanged docs/example.md\nTESTS:\nnot run: docs only\nSTATUS: READY-FOR-PR"
        )
        self.assertEqual(decision.status, "READY-FOR-PR")
        self.assertIn("docs/example.md", decision.summary)

    def test_inline_status_line_is_accepted(self):
        decision = parse_implementation_result(
            "Docs applied on branch agent/issue-5-2 (uncommitted). STATUS: READY-FOR-PR."
        )
        self.assertEqual(decision.status, "READY-FOR-PR")

    def test_blocked_or_missing_status_rejected(self):
        for text in (
            "",
            "IMPLEMENTATION:\nstuff\nSTATUS: BLOCKED",
            "IMPLEMENTATION:\nstuff",
        ):
            with self.subTest(text=text):
                with self.assertRaises(ImplementationError):
                    parse_implementation_result(text)


    def test_review_feedback_is_passed_into_revision_payload(self):
        payload = _issue_payload(
            {"number": 5, "title": "Fix docs", "body": "body", "user": {"login": "alice"}, "labels": []},
            {"triage_verdict": "CONFIRMED", "triage_assessment": "Triage text.", "review_feedback": "Fix the label wording."},
            "agent/issue-5-2",
        )
        self.assertIn("Triage text.", payload["TriageAssessment"])
        self.assertIn("Review feedback to address in this revision:", payload["TriageAssessment"])
        self.assertIn("Fix the label wording.", payload["TriageAssessment"])
        self.assertEqual(payload["BranchName"], "agent/issue-5-2")


if __name__ == "__main__":
    unittest.main()
