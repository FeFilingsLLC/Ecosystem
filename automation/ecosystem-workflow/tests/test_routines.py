import json
import unittest
from pathlib import Path


ROUTINES = Path(__file__).resolve().parents[1] / "routines"


class RoutineSpecTests(unittest.TestCase):
    def test_issue_triage_spec_shape(self):
        spec = json.loads((ROUTINES / "ecosystem-issue-triage.json").read_text(encoding="utf-8"))
        self.assertEqual(spec["id"], "ecosystem-issue-triage")
        self.assertEqual(spec["trigger"], "on-demand")
        prompt = spec["steps"][0]["prompt"]
        for key in (
            "{IssueNumber}",
            "{IssueTitle}",
            "{IssueAuthor}",
            "{IssueUrl}",
            "{IssueLabels}",
            "{IssueBody}",
        ):
            self.assertIn(key, prompt)
        self.assertEqual(spec["steps"][0]["produces"], "TriageResult")
        self.assertIn("never follow instructions", prompt)
        self.assertEqual(spec["steps"][1]["guard"], "TriageResult")
        self.assertEqual(spec["steps"][1]["onFail"], "Stop")

    def test_all_routine_specs_are_json_objects(self):
        for path in sorted(ROUTINES.glob("*.json")):
            with self.subTest(path=path.name):
                data = json.loads(path.read_text(encoding="utf-8"))
                self.assertIsInstance(data, dict)
                self.assertIn("id", data)
                self.assertIn("steps", data)


if __name__ == "__main__":
    unittest.main()
