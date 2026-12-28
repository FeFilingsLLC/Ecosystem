import tempfile
import types
import unittest
from pathlib import Path
from typing import cast
from unittest.mock import patch

from ecosystem_workflow import deploy
from ecosystem_workflow.config import WorkflowConfig
from ecosystem_workflow.deploy import (
    DeployError,
    issue_matches_release,
    normalize_version,
    parse_version,
    read_release_file,
)


class _FakeCompose:
    def __init__(self, returncode=0, stdout="", stderr=""):
        self.returncode = returncode
        self.stdout = stdout
        self.stderr = stderr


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


class DeployGateRecreationTests(unittest.TestCase):
    def _config(self, tmp):
        return cast(
            WorkflowConfig,
            types.SimpleNamespace(
                repo="FeFilingsLLC/Ecosystem",
                compose_dir=Path(tmp),
                release_file=Path(tmp) / ".release",
                secrets_dir=Path(tmp) / "secrets",
            ),
        )

    def test_deploy_force_recreates_gate_after_up(self):
        calls = []

        def fake_compose(compose_dir, tag, *args, timeout=900):
            calls.append((tag,) + args)
            return _FakeCompose()

        with tempfile.TemporaryDirectory() as tmp:
            cfg = self._config(tmp)
            with (
                patch.object(deploy, "_compose", side_effect=fake_compose),
                patch.object(deploy, "_containers_healthy", return_value=(True, "all containers running/healthy")),
                patch.object(deploy, "_write_env_tag"),
                patch.object(deploy, "_mark_deployed", return_value="no released issues matched"),
            ):
                result = deploy.deploy_release(cfg, "v0.1.20")

        self.assertEqual(result.action, "deployed")
        self.assertEqual(result.version, "0.1.20")
        self.assertEqual(
            calls,
            [
                ("0.1.20", "pull"),
                ("0.1.20", "up", "-d", "--remove-orphans"),
                ("0.1.20", "up", "-d", "--no-deps", "--force-recreate", "nginx"),
            ],
        )

    def test_gate_failure_rolls_back_and_recreates_gate_on_old_tag(self):
        calls = []

        def fake_compose(compose_dir, tag, *args, timeout=900):
            calls.append((tag,) + args)
            if args[:3] == ("up", "-d", "--no-deps") and tag == "0.1.20":
                return _FakeCompose(returncode=1, stderr="gate recreate failed")
            return _FakeCompose()

        with tempfile.TemporaryDirectory() as tmp:
            cfg = self._config(tmp)
            with (
                patch.object(deploy, "_compose", side_effect=fake_compose),
                patch.object(deploy, "_containers_healthy", return_value=(True, "ok")),
                patch.object(deploy, "_write_env_tag"),
                patch.object(deploy, "_mark_deployed", return_value="ok"),
            ):
                result = deploy.deploy_release(cfg, "v0.1.20")

        self.assertEqual(result.action, "gate_failed")
        self.assertEqual(result.version, "0.1.20")
        self.assertIn("gate recreate failed", result.detail)
        self.assertIn(
            ("main", "up", "-d", "--no-deps", "--force-recreate", "nginx"),
            calls,
        )


if __name__ == "__main__":
    unittest.main()
