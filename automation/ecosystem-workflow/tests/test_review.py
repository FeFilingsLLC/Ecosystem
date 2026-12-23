import unittest

from ecosystem_workflow.review import ReviewError, parse_review_result


class ReviewParsingTests(unittest.TestCase):
    def test_approved(self):
        decision = parse_review_result(
            "VERDICT: APPROVED\nREVIEW:\nDiff is limited to docs and matches the issue."
        )
        self.assertEqual(decision.verdict, "APPROVED")
        self.assertIn("matches the issue", decision.review)

    def test_changes(self):
        decision = parse_review_result("VERDICT: CHANGES\nREVIEW:\nNeeds a test for the new branch.")
        self.assertEqual(decision.verdict, "CHANGES")

    def test_rejects_missing_or_empty(self):
        for text in ("", "VERDICT: APPROVED", "REVIEW:\nreview only", "VERDICT: APPROVED\nREVIEW:\n"):
            with self.subTest(text=text):
                with self.assertRaises(ReviewError):
                    parse_review_result(text)


if __name__ == "__main__":
    unittest.main()
