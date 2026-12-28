"""Tests for the project-board CLI.

This module lives here because build.yml's Python unittest discovery only scans
automation/ecosystem-workflow/tests; it exercises docker/skills/project-board by path and never
needs a live board. CI checks out the repository root, where the script is present.
"""

import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import socket
import unittest
import urllib.error
from unittest.mock import patch


REPO_ROOT = Path(__file__).resolve().parents[3]
BOARD_SCRIPT = REPO_ROOT / "docker/skills/project-board/scripts/board.py"
TEST_BOARD_URL = "http://board.test/api/v1"


@unittest.skipUnless(BOARD_SCRIPT.is_file(), "project-board CLI is not present in this checkout")
class BoardCliTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        # BOARD_URL is read when the script is imported, so set it before loading the module.
        cls.previous_board_url = os.environ.get("BOARD_URL")
        os.environ["BOARD_URL"] = TEST_BOARD_URL
        spec = importlib.util.spec_from_file_location("project_board_cli_under_test", BOARD_SCRIPT)
        cls.board = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.board)

    @classmethod
    def tearDownClass(cls):
        if cls.previous_board_url is None:
            os.environ.pop("BOARD_URL", None)
        else:
            os.environ["BOARD_URL"] = cls.previous_board_url

    def setUp(self):
        self.paths = []
        self.requests = []

        def fake_urlopen(request, timeout):
            self.requests.append(request)
            self.paths.append(request.full_url)
            path = request.full_url[len(TEST_BOARD_URL):]
            payload = self.responses[path]
            if callable(payload):
                payload = payload(request)
            if isinstance(payload, Exception):
                raise payload
            return FakeResponse(payload)

        self.responses = {}
        self.urlopen = patch("urllib.request.urlopen", side_effect=fake_urlopen)
        self.urlopen.start()
        self.addCleanup(self.urlopen.stop)

    def run_cli(self, *argv):
        stdout = io.StringIO()
        stderr = io.StringIO()
        with (
            patch.object(self.board.sys, "argv", ["board.py", *argv]),
            contextlib.redirect_stdout(stdout),
            contextlib.redirect_stderr(stderr),
        ):
            with self.assertRaises(SystemExit) as exited:
                self.board.main()
        self.assertEqual(exited.exception.code, 1, stderr.getvalue())
        return stdout.getvalue(), stderr.getvalue()

    def test_one_active_board_is_the_default(self):
        self.responses.update({
            "/boards": [{"slug": "Ecosystem", "archivedAt": None}],
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO", "position": 0}],
            "/boards/Ecosystem/cards": [],
        })
        stdout = io.StringIO()
        with (
            patch.object(self.board.sys, "argv", ["board.py", "board"]),
            contextlib.redirect_stdout(stdout),
        ):
            self.board.main()
        self.assertIn("board 'Ecosystem': 1 column(s), 0 card(s)", stdout.getvalue())

    def test_multiple_active_boards_are_named_and_refused(self):
        self.responses["/boards"] = [
            {"slug": "Aquarium", "archivedAt": None},
            {"slug": "Ecosystem", "archivedAt": None},
        ]
        _, stderr = self.run_cli("board")
        self.assertIn("this stack has 2 boards: Aquarium, Ecosystem. Name one: board.py board <slug>",
                      stderr)
        self.assertNotIn("main", stderr)
        self.assertEqual(self.paths, [TEST_BOARD_URL + "/boards"])

    def test_archived_board_does_not_count_towards_the_default(self):
        self.responses.update({
            "/boards": [
                {"slug": "Old", "archivedAt": "2026-01-01T00:00:00Z"},
                {"slug": "Ecosystem", "archivedAt": None},
            ],
            "/boards/Ecosystem/columns": [],
            "/boards/Ecosystem/cards": [],
        })
        stdout = io.StringIO()
        with (
            patch.object(self.board.sys, "argv", ["board.py", "board"]),
            contextlib.redirect_stdout(stdout),
        ):
            self.board.main()
        self.assertIn("board 'Ecosystem'", stdout.getvalue())

    def test_no_active_board_explains_how_to_create_one(self):
        self.responses["/boards"] = [{"slug": "Old", "archivedAt": "2026-01-01T00:00:00Z"}]
        _, stderr = self.run_cli("board")
        self.assertIn("this stack has no non-archived boards", stderr)
        self.assertIn("board.py new <slug>", stderr)

    def test_unreachable_service_names_url_and_board_url_fix(self):
        self.responses["/boards"] = urllib.error.URLError("Connection refused")
        _, stderr = self.run_cli("board")
        self.assertIn(TEST_BOARD_URL, stderr)
        self.assertIn("BOARD_URL", stderr)
        self.assertIn("http://esprojects:59796/api/v1", stderr)
        self.assertNotIn("Traceback", stderr)

    def test_timeout_uses_the_same_actionable_refusal(self):
        self.responses["/boards"] = socket.timeout("timed out")
        _, stderr = self.run_cli("board")
        self.assertIn(TEST_BOARD_URL, stderr)
        self.assertIn("BOARD_URL=http://esprojects:59796/api/v1", stderr)
        self.assertNotIn("Traceback", stderr)

    def test_explicit_slug_is_untouched_without_a_board_listing(self):
        self.responses.update({
            "/boards/Aquarium/columns": [],
            "/boards/Aquarium/cards": [],
        })
        stdout = io.StringIO()
        with (
            patch.object(self.board.sys, "argv", ["board.py", "board", "Aquarium"]),
            contextlib.redirect_stdout(stdout),
        ):
            self.board.main()
        self.assertIn("board 'Aquarium'", stdout.getvalue())
        self.assertNotIn(TEST_BOARD_URL + "/boards", self.paths)

    def test_explicit_board_option_is_untouched_without_a_board_listing(self):
        self.responses["/boards/Aquarium/columns"] = []
        stdout = io.StringIO()
        with (
            patch.object(self.board.sys, "argv", ["board.py", "columns", "--board", "Aquarium"]),
            contextlib.redirect_stdout(stdout),
        ):
            self.board.main()
        self.assertEqual(self.paths, [TEST_BOARD_URL + "/boards/Aquarium/columns"])

    def test_apply_resolves_an_omitted_default_only_once(self):
        self.responses.update({
            "/boards": [{"slug": "Ecosystem", "archivedAt": None}],
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO"}],
        })
        ops = io.StringIO(json.dumps([
            {"op": "create", "column": "TODO", "title": "One"},
            {"op": "create", "column": "TODO", "title": "Two"},
        ]))
        created = []

        def fake_create(board, column_id, title, *args, **kwargs):
            created.append((board, title))
            return {"id": len(created)}

        with (
            patch.object(self.board.sys, "stdin", ops),
            patch.object(self.board, "_create", side_effect=fake_create),
            patch.object(self.board.sys, "argv", ["board.py", "apply", "-"]),
            contextlib.redirect_stdout(io.StringIO()),
        ):
            self.board.main()
        self.assertEqual(created, [("Ecosystem", "One"), ("Ecosystem", "Two")])
        self.assertEqual(self.paths.count(TEST_BOARD_URL + "/boards"), 1)

    def test_apply_op_board_wins_without_a_default_listing(self):
        self.responses.update({
            "/boards/Aquarium/columns": [{"id": 1, "name": "TODO"}],
        })
        ops = io.StringIO(json.dumps([
            {"op": "create", "board": "Aquarium", "column": "TODO", "title": "Scratch"}
        ]))
        created = {}

        def fake_create(board, column_id, title, *args, **kwargs):
            created.update(board=board, column_id=column_id, title=title)
            return {"id": 99}

        with (
            patch.object(self.board.sys, "stdin", ops),
            patch.object(self.board, "_create", side_effect=fake_create),
            patch.object(self.board.sys, "argv", ["board.py", "apply", "-", "--board", "Ecosystem"]),
            contextlib.redirect_stdout(io.StringIO()),
        ):
            self.board.main()
        self.assertEqual(created, {"board": "Aquarium", "column_id": 1, "title": "Scratch"})
        self.assertNotIn(TEST_BOARD_URL + "/boards", self.paths)

    def run_success(self, argv, stdin=""):
        """Run the argv a whitespace-splitting harness runner would build."""
        stdout = io.StringIO()
        with (
            patch.object(self.board.sys, "argv", ["board.py", *argv]),
            patch.object(self.board.sys, "stdin", io.StringIO(stdin)),
            contextlib.redirect_stdout(stdout),
            contextlib.redirect_stderr(io.StringIO()),
        ):
            self.board.main()
        return stdout.getvalue()

    def request_body(self, method):
        request = next(request for request in self.requests if request.get_method() == method)
        return json.loads(request.data.decode("utf-8"))

    def test_create_title_stdin_survives_harness_whitespace_split(self):
        title = "Fix the multi-word title"
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO"}],
            "/boards/Ecosystem/cards": {"id": 59, "title": title},
        })
        argv = "create --board Ecosystem --column TODO --title-file -".split()

        self.run_success(argv, title)

        self.assertEqual(self.request_body("POST")["title"], title)

    def test_edit_title_stdin_survives_harness_whitespace_split(self):
        title = "A better multi-word title"

        def card_response(request):
            if request.get_method() == "PATCH":
                return {"id": 59, "title": title}
            return {
                "card": {
                    "id": 59,
                    "title": "Old title",
                    "description": "Keep this body",
                    "version": 3,
                },
                "categoryIds": [],
            }

        self.responses["/cards/59"] = card_response
        argv = "edit 59 --title-file -".split()

        self.run_success(argv, title)

        body = self.request_body("PATCH")
        self.assertEqual(body["title"], title)
        self.assertEqual(body["description"], "Keep this body")

    def test_skill_documents_harness_stdin_without_quoting(self):
        skill = (REPO_ROOT / "docker/skills/project-board/SKILL.md").read_text(encoding="utf-8")

        self.assertIn("whitespace-split", skill)
        self.assertIn("cannot carry quoted spaces", skill)
        self.assertIn('run_skill_script(skill="project-board", script="board.py", '
                      'args="create --board Ecosystem --column TODO --title-file -", '
                      'input="Fix the multi-word title")', skill)
        self.assertIn('run_skill_script(skill="project-board", script="board.py", '
                      'args="edit 59 --title-file -", input="A better multi-word title")', skill)
        self.assertIn('args="apply -"', skill)


class FakeResponse:
    def __init__(self, payload):
        self.payload = payload
        self.status = 200

    def __enter__(self):
        return self

    def __exit__(self, *args):
        return False

    def read(self):
        return json.dumps(self.payload).encode("utf-8")


if __name__ == "__main__":
    unittest.main()
