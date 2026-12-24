import tempfile
import unittest
from pathlib import Path

from ecosystem_workflow.deploy import (
    DeployError,
    issue_matches_release,
    normalize_version,
    parse_version,
    read_release_file,
)


class DeployVersionTests(unittest.TestCase):
    def test_parse_and_normalize_versions(self):
        self.assertEqual(parse_version("v0.1.4"), (0, 1, 4))
        self.assertEqual(parse_version("0.1.5"), (0, 1, 5))
        self.assertEqual(normalize_version("v1.2.3"), "1.2.3")

    def test_rejects_non_semver(self):
        for tag in ("latest", "v0.1.4-rc1", "main", ""):
            with self.subTest(tag=tag):
                with self.assertRaises(DeployError):
                    parse_version(tag)

    def test_release_file_normalizes(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / ".release"
            self.assertEqual(read_release_file(path), "")
            path.write_text("v0.1.5\n", encoding="utf-8")
            self.assertEqual(read_release_file(path), "0.1.5")

    def test_issue_matches_release_tag_comment(self):
        comments = [
            {"body": "Automated review approved and merged PR #65"},
            {"body": "Automated release created tag v0.1.7 on main at abc123; waiting"},
        ]
        self.assertTrue(issue_matches_release(comments, "0.1.7"))
        self.assertTrue(issue_matches_release(comments, "v0.1.7"))
        self.assertFalse(issue_matches_release(comments, "0.1.8"))
        self.assertFalse(issue_matches_release("nope", "0.1.7"))


if __name__ == "__main__":
    unittest.main()
