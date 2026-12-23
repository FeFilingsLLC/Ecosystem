import json
import tempfile
import unittest
from pathlib import Path

from ecosystem_workflow.config import WorkflowConfig
from ecosystem_workflow.routine import (
    RoutineError,
    _read_key,
    _snapshot,
    extract_tape_value,
    wait_for_run,
)


class RoutineTests(unittest.TestCase):
    def test_tape_key_lookup_is_case_insensitive(self):
        snapshot = _snapshot(
            "run-1",
            {
                "state": "done",
                "tape": {
                    "pairs": [
                        {"key": "IssueNumber", "value": "12"},
                        {"key": "TriageResult", "value": "VERDICT: CONFIRMED\nASSESSMENT:\nok"},
                    ]
                },
            },
        )
        self.assertEqual(snapshot.state, "done")
        self.assertEqual(snapshot.tape_value("issuenumber"), "12")
        self.assertIn("CONFIRMED", extract_tape_value(snapshot, "TriageResult"))

    def test_wait_for_run_reads_done_file(self):
        with tempfile.TemporaryDirectory() as tmp:
            config = WorkflowConfig(
                repo_dir=Path(tmp),
                state_dir=Path(tmp) / "state",
                secrets_dir=Path(tmp) / "secrets",
                runs_dir=Path(tmp) / "runs",
                trigger_key_file=Path(tmp) / "trigger.key",
                run_wait_seconds=30,
            )
            config.runs_dir.mkdir()
            (config.runs_dir / "abc.json").write_text(
                json.dumps({"state": "done", "tape": {"pairs": [{"key": "TriageResult", "value": "ok"}]}}),
                encoding="utf-8",
            )
            snapshot = wait_for_run(config, "abc", sleep_fn=lambda _: None)
            self.assertEqual(snapshot.state, "done")
            self.assertEqual(snapshot.tape_value("TriageResult"), "ok")

    def test_wait_for_run_times_out(self):
        with tempfile.TemporaryDirectory() as tmp:
            config = WorkflowConfig(
                repo_dir=Path(tmp),
                state_dir=Path(tmp) / "state",
                secrets_dir=Path(tmp) / "secrets",
                runs_dir=Path(tmp) / "runs",
                trigger_key_file=Path(tmp) / "trigger.key",
                run_wait_seconds=30,
            )
            ticks = iter([0.0, 31.0])
            with self.assertRaises(RoutineError):
                wait_for_run(config, "missing", sleep_fn=lambda _: None, monotonic=lambda: next(ticks))

    def test_read_key_rejects_missing_or_empty(self):
        with tempfile.TemporaryDirectory() as tmp:
            with self.assertRaises(RoutineError):
                _read_key(Path(tmp) / "missing")
            path = Path(tmp) / "key"
            path.write_text("", encoding="utf-8")
            with self.assertRaises(RoutineError):
                _read_key(path)
            path.write_text("secret\n", encoding="utf-8")
            self.assertEqual(_read_key(path), "secret")


if __name__ == "__main__":
    unittest.main()
