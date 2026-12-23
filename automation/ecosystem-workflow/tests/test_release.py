import unittest

from ecosystem_workflow.release import ReleaseController


class ReleaseVersionTests(unittest.TestCase):
    def test_next_tag(self):
        self.assertEqual(ReleaseController._next_tag(None), "v0.1.0")
        self.assertEqual(ReleaseController._next_tag("v0.1.4"), "v0.1.5")
        self.assertEqual(ReleaseController._next_tag("0.2.9"), "v0.2.10")

    def test_parse_time_handles_github_z_and_iso(self):
        parsed = ReleaseController._parse_time("2026-12-23T18:00:00Z")
        self.assertIsNotNone(parsed)
        self.assertEqual(parsed.year, 2026)
        self.assertIsNone(ReleaseController._parse_time("not a time"))


if __name__ == "__main__":
    unittest.main()
