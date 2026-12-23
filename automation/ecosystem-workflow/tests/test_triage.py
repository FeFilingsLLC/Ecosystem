import tempfile
import unittest
from pathlib import Path

from ecosystem_workflow.config import WorkflowConfig
from ecosystem_workflow.github_auth import ApiResponse
from ecosystem_workflow.labels import LABEL_CONFIRMED, LABEL_TRIAGED
from ecosystem_workflow.routine import RoutineError, RunSnapshot, TriggerReply
from ecosystem_workflow.triage import (
    TriageController,
    TriageError,
    build_issue_payload,
    parse_triage_result,
)


class TriageParsingTests(unittest.TestCase):
    def test_parse_verdict_and_assessment(self):
        decision = parse_triage_result(
            "VERDICT: CONFIRMED\nASSESSMENT:\nThe setting is ignored at src/foo.cs:12."
        )
        self.assertEqual(decision.verdict, "CONFIRMED")
        self.assertIn("src/foo.cs:12", decision.assessment)

    def test_parse_rejects_missing_or_empty(self):
        for text in ("", "no verdict here", "VERDICT: INVALID\nASSESSMENT:\n", "ASSESSMENT:\nsomething"):
            with self.subTest(text=text):
                with self.assertRaises(TriageError):
                    parse_triage_result(text)

    def test_build_payload(self):
        payload = build_issue_payload(
            {
                "number": 7,
                "title": "Broken thing",
                "body": "steps",
                "html_url": "https://github.com/o/r/issues/7",
                "user": {"login": "alice"},
                "labels": [{"name": "bug"}, {"name": "agent/ready"}],
            }
        )
        self.assertEqual(payload["IssueNumber"], "7")
        self.assertEqual(payload["IssueAuthor"], "alice")
        self.assertEqual(payload["IssueLabels"], "bug, agent/ready")
        self.assertEqual(payload["IssueBody"], "steps")


class FakeResponse:
    def __init__(self, status, data=None, error=None):
        self.status = status
        self.data = data
        self.headers = {}
        self.error = error


class FakeApi:
    def __init__(self):
        self.calls = []
        self.issues = [
            {
                "number": 12,
                "title": "Setting has no effect",
                "body": "It does nothing",
                "html_url": "https://github.com/FeFilingsLLC/Ecosystem/issues/12",
                "user": {"login": "alice"},
                "labels": [],
                "state": "open",
            }
        ]

    def __call__(self, token, method, path, body=None, timeout=25):
        self.calls.append((method, path, body))
        if method == "GET" and path.startswith("/repos/FeFilingsLLC/Ecosystem/issues?"):
            return FakeResponse(200, self.issues)
        if method == "POST" and path.endswith("/labels") and "/issues/" not in path:
            return FakeResponse(201, {"name": body.get("name")})
        if method == "POST" and "/issues/12/comments" in path:
            return FakeResponse(201, {"id": 99})
        if method == "POST" and "/issues/12/labels" in path:
            self.issues[0]["labels"] = [{"name": name} for name in body.get("labels", [])]
            return FakeResponse(200, [])
        return FakeResponse(500, error="unexpected call")


class TriageControllerTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        base = Path(self.tmp.name)
        (base / "secrets").mkdir()
        (base / "secrets" / "reviewer.token").write_text("ghp_test\n", encoding="utf-8")
        (base / "trigger.key").write_text("trigger", encoding="utf-8")
        self.config = WorkflowConfig(
            repo="FeFilingsLLC/Ecosystem",
            repo_dir=base / "repo",
            state_dir=base / "state",
            secrets_dir=base / "secrets",
            runs_dir=base / "runs",
            trigger_key_file=base / "trigger.key",
            dry_run=False,
            triage_max_attempts=1,
        )

    def test_happy_path_posts_comment_and_labels_once(self):
        api = FakeApi()
        triggers = []

        def fake_trigger(config, routine_id, payload, dedupe):
            triggers.append((routine_id, payload, dedupe))
            return TriggerReply(run_id="run-1", duplicate=False, raw={})

        def fake_wait(config, run_id):
            return RunSnapshot(
                run_id=run_id,
                state="done",
                tape={"TriageResult": "VERDICT: CONFIRMED\nASSESSMENT:\nVerified in source."},
                messages=(),
                raw={},
            )

        controller = TriageController(self.config, api=api, trigger=fake_trigger, wait=fake_wait, sync=lambda _: None)
        summary = controller.run()
        self.assertEqual(summary["open_issues"], 1)
        self.assertEqual(summary["processed"][0]["action"], "triaged")
        self.assertEqual(summary["processed"][0]["verdict"], "CONFIRMED")
        self.assertEqual(len(triggers), 1)
        self.assertEqual(triggers[0][2], "triage-issue-12-attempt-1")
        self.assertTrue(any(c[0] == "POST" and "/comments" in c[1] for c in api.calls))
        label_calls = [c[2]["labels"] for c in api.calls if c[0] == "POST" and "/issues/12/labels" in c[1]]
        self.assertEqual(label_calls, [[LABEL_TRIAGED, LABEL_CONFIRMED]])

        summary2 = controller.run()
        self.assertEqual(summary2["processed"], [])
        self.assertEqual(len(triggers), 1)

    def test_failure_labels_after_last_attempt(self):
        api = FakeApi()

        def fake_trigger(config, routine_id, payload, dedupe):
            return TriggerReply(run_id="run-1", duplicate=False, raw={})

        def fake_wait(config, run_id):
            raise RoutineError("run failed")

        controller = TriageController(self.config, api=api, trigger=fake_trigger, wait=fake_wait, sync=lambda _: None)
        summary = controller.run()
        self.assertEqual(summary["processed"][0]["action"], "triage_failed")
        self.assertTrue(any(c[0] == "POST" and "/issues/12/labels" in c[1] for c in api.calls))

    def test_syncs_repository_before_triage(self):
        api = FakeApi()
        events = []

        def fake_sync(path):
            events.append("sync")

        def fake_trigger(*args, **kwargs):
            events.append("trigger")
            return TriggerReply(run_id="run-1", duplicate=False, raw={})

        def fake_wait(config, run_id):
            return RunSnapshot(
                run_id=run_id,
                state="done",
                tape={"TriageResult": "VERDICT: CONFIRMED\nASSESSMENT:\nVerified."},
                messages=(),
                raw={},
            )

        controller = TriageController(self.config, api=api, trigger=fake_trigger, wait=fake_wait, sync=fake_sync)
        controller.run()
        self.assertEqual(events, ["sync", "trigger"])

    def test_dry_run_writes_nothing(self):
        api = FakeApi()
        called = []

        def fake_trigger(*args, **kwargs):
            called.append(True)
            raise AssertionError("must not trigger in dry run")

        controller = TriageController(self.config, api=api, trigger=fake_trigger, wait=lambda *a, **k: None, sync=lambda _: None)
        summary = controller.run(dry_run=True)
        self.assertEqual(summary["processed"], [{"issue": "12", "action": "would_triage"}])
        self.assertEqual(called, [])
        self.assertEqual([c for c in api.calls if c[0] != "GET"], [])


if __name__ == "__main__":
    unittest.main()
