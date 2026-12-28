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
import tempfile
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
        # BOARD_URL and BOARD_TOKEN_FILE are read when the script is imported, so set them first.
        cls.previous_board_url = os.environ.get("BOARD_URL")
        cls.previous_token_file = os.environ.get("BOARD_TOKEN_FILE")
        cls.temp_dir = tempfile.TemporaryDirectory()
        token_file = Path(cls.temp_dir.name) / "token"
        token_file.write_text("test-token", encoding="utf-8")
        os.environ["BOARD_URL"] = TEST_BOARD_URL
        os.environ["BOARD_TOKEN_FILE"] = str(token_file)
        spec = importlib.util.spec_from_file_location("project_board_cli_under_test", BOARD_SCRIPT)
        cls.board = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.board)

    @classmethod
    def tearDownClass(cls):
        if cls.previous_board_url is None:
            os.environ.pop("BOARD_URL", None)
        else:
            os.environ["BOARD_URL"] = cls.previous_board_url
        if cls.previous_token_file is None:
            os.environ.pop("BOARD_TOKEN_FILE", None)
        else:
            os.environ["BOARD_TOKEN_FILE"] = cls.previous_token_file
        cls.temp_dir.cleanup()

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

        # Listing metadata is optional; older listing tests need not stub routes they do not assert.
        self.responses = {
            "/engines": [{"id": "default", "isDefault": True}],
            "/boards/Ecosystem/categories?includeArchived=true": [],
            "/boards/Ecosystem/card-categories": {},
            "/boards/Aquarium/categories?includeArchived=true": [],
            "/boards/Aquarium/card-categories": {},
        }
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
            "/boards/Ecosystem/cards?includeArchived=false": [],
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
            "/boards/Ecosystem/cards?includeArchived=false": [],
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
            "/boards/Aquarium/cards?includeArchived=false": [],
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

    def run_board(self, cards, include_all=False, extra_argv=(), engines=None,
                  categories=None, category_map=None):
        """Stub a board listing, retaining the old URL so regressions fail on their assertions."""
        query = "true" if include_all else "false"
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO", "position": 0}],
            "/boards/Ecosystem/cards": cards,
            "/boards/Ecosystem/cards?includeArchived=" + query: cards,
            "/engines": engines if engines is not None else [{"id": "default", "isDefault": True}],
            "/boards/Ecosystem/categories?includeArchived=true": categories or [],
            "/boards/Ecosystem/card-categories": category_map or {},
        })
        argv = ["board", "Ecosystem", *extra_argv]
        if include_all:
            argv.append("--all")
        return self.run_success(argv)

    def test_board_lists_tier_and_dash_for_missing_tier(self):
        stdout = self.run_board([
            {"id": 1, "columnId": 4, "title": "Mechanical work", "tier": "mechanical"},
            {"id": 2, "columnId": 4, "title": "Unlabelled work", "tier": None},
        ])

        self.assertRegex(stdout, r"#1\s+\(unassigned\)\s+mechanical\s+Mechanical work")
        self.assertRegex(stdout, r"#2\s+\(unassigned\)\s+-\s+Unlabelled work")

    def test_board_prints_only_non_default_engine_ids(self):
        stdout = self.run_board([
            {"id": 1, "columnId": 4, "title": "Default engine", "engineId": "default"},
            {"id": 2, "columnId": 4, "title": "Remote engine", "engineId": "engine-west"},
            {"id": 3, "columnId": 4, "title": "Blank engine", "engineId": ""},
        ])

        default_line = next(line for line in stdout.splitlines() if "Default engine" in line)
        remote_line = next(line for line in stdout.splitlines() if "Remote engine" in line)
        blank_line = next(line for line in stdout.splitlines() if "Blank engine" in line)
        self.assertNotIn("default", default_line.split("Default engine")[0])
        self.assertIn("engine-west", remote_line)
        self.assertNotIn("engine-west", default_line)
        self.assertNotIn("engine-west", blank_line)

    def test_board_uses_the_default_engine_reported_by_the_service(self):
        stdout = self.run_board([
            {"id": 1, "columnId": 4, "title": "Service default", "engineId": "service-default"},
            {"id": 2, "columnId": 4, "title": "Literal default", "engineId": "default"},
        ], engines=[{"id": "service-default", "isDefault": True}])

        service_line = next(line for line in stdout.splitlines() if "Service default" in line)
        literal_line = next(line for line in stdout.splitlines() if "Literal default" in line)
        self.assertNotIn("service-default", service_line.split("Service default")[0])
        self.assertIn("default", literal_line.split("Literal default")[0])

    def test_board_falls_back_to_literal_default_when_engines_fail(self):
        stdout = self.run_board([
            {"id": 1, "columnId": 4, "title": "Default engine", "engineId": "default"},
            {"id": 2, "columnId": 4, "title": "Other engine", "engineId": "other"},
        ], engines=urllib.error.URLError("engines unavailable"))

        default_line = next(line for line in stdout.splitlines() if "Default engine" in line)
        other_line = next(line for line in stdout.splitlines() if "Other engine" in line)
        self.assertNotIn("default", default_line.split("Default engine")[0])
        self.assertIn("other", other_line)

    def test_board_resolves_category_ids_to_names_once_per_listing(self):
        cards = [
            {"id": 1, "columnId": 4, "title": "Categorised"},
            {"id": 2, "columnId": 4, "title": "Unknown category"},
        ]
        query = "/boards/Ecosystem/cards?includeArchived=false"
        stdout = self.run_board(
            cards,
            categories=[
                {"id": 901, "name": "Needs review"},
                {"id": 902, "name": "Archived label", "archivedAt": "2026-01-01T00:00:00Z"},
            ],
            category_map={"1": [901, 902], "2": [404]},
        )

        self.assertIn("Needs review, Archived label", stdout)
        self.assertNotIn("901", stdout)
        self.assertNotIn("902", stdout)
        self.assertNotIn("404", stdout)
        self.assertNotIn("categoryIds", stdout)
        for path in ("/engines", "/boards/Ecosystem/categories?includeArchived=true",
                     "/boards/Ecosystem/card-categories", query):
            self.assertEqual(self.paths.count(TEST_BOARD_URL + path), 1, path)

    def test_board_prints_a_title_longer_than_100_characters_in_full(self):
        title = ("This title deliberately continues well beyond the old one hundred character limit "
                 "so the complete ending must remain visible") + " WITHOUT CLIPPING"
        self.assertGreater(len(title), 100)

        stdout = self.run_board([{"id": 52, "columnId": 4, "title": title}])

        self.assertIn(title, stdout)

    def test_board_all_fetches_and_marks_archived_cards(self):
        active = {"id": 1, "columnId": 4, "title": "Active card", "archivedAt": None}
        archived = {"id": 56, "columnId": 4, "title": "Archived card",
                    "archivedAt": "2026-01-01T00:00:00Z"}
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO", "position": 0}],
            "/boards/Ecosystem/cards?includeArchived=false": [active],
            "/boards/Ecosystem/cards?includeArchived=true": [active, archived],
            "/engines": [{"id": "default", "isDefault": True}],
            "/boards/Ecosystem/categories?includeArchived=true": [],
            "/boards/Ecosystem/card-categories": {},
        })

        ordinary = self.run_success(["board", "Ecosystem"])
        self.assertIn("Active card", ordinary)
        self.assertNotIn("Archived card", ordinary)
        self.assertIn(TEST_BOARD_URL + "/boards/Ecosystem/cards?includeArchived=false", self.paths)
        self.paths.clear()

        everything = self.run_success(["board", "Ecosystem", "--all"])
        self.assertIn("board 'Ecosystem': 1 column(s), 2 card(s)", everything)
        self.assertIn("[4] TODO (2 cards)", everything)
        archived_line = next(line for line in everything.splitlines() if "Archived card" in line)
        self.assertTrue(archived_line.endswith("(archived)"), archived_line)
        self.assertIn(TEST_BOARD_URL + "/boards/Ecosystem/cards?includeArchived=true", self.paths)
        self.assertNotIn(TEST_BOARD_URL + "/boards/Ecosystem/cards?includeArchived=false", self.paths)

    def test_board_json_all_contains_the_archived_inclusive_fetch(self):
        active = {"id": 1, "columnId": 4, "title": "Active card"}
        archived = {"id": 78, "columnId": 4, "title": "Archived card",
                    "archivedAt": "2026-01-01T00:00:00Z"}
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO", "position": 0}],
            "/boards/Ecosystem/cards?includeArchived=false": [active],
            "/boards/Ecosystem/cards?includeArchived=true": [active, archived],
        })

        ordinary = json.loads(self.run_success(["board", "Ecosystem", "--json"]))
        everything = json.loads(self.run_success(["board", "Ecosystem", "--all", "--json"]))

        self.assertEqual([card["id"] for card in ordinary["cards"]], [1])
        self.assertEqual([card["id"] for card in everything["cards"]], [1, 78])
        self.assertIn(TEST_BOARD_URL + "/boards/Ecosystem/cards?includeArchived=false", self.paths)
        self.assertIn(TEST_BOARD_URL + "/boards/Ecosystem/cards?includeArchived=true", self.paths)
        self.assertNotIn(TEST_BOARD_URL + "/engines", self.paths)

    def test_board_optional_lookup_failures_still_produce_a_listing(self):
        not_found = urllib.error.HTTPError(
            TEST_BOARD_URL + "/optional", 404, "not found", {}, io.BytesIO(b"missing"))
        cases = (
            ("http 404", not_found),
            ("connection", urllib.error.URLError("connection refused")),
            ("unexpected shape", {"unexpected": "shape"}),
        )
        for name, failure in cases:
            with self.subTest(name=name):
                self.responses.update({
                    "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO", "position": 0}],
                    "/boards/Ecosystem/cards?includeArchived=false": [
                        {"id": 1, "columnId": 4, "title": "Still listed", "engineId": "default"},
                    ],
                    "/engines": failure,
                    "/boards/Ecosystem/categories?includeArchived=true": failure,
                    "/boards/Ecosystem/card-categories": failure,
                })
                self.paths.clear()

                stdout = self.run_success(["board", "Ecosystem"])

                self.assertIn("board 'Ecosystem': 1 column(s), 1 card(s)", stdout)
                self.assertIn("Still listed", stdout)

    def test_board_cards_failure_keeps_the_existing_error_behaviour(self):
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO", "position": 0}],
            "/boards/Ecosystem/cards?includeArchived=false": urllib.error.URLError("cards unavailable"),
        })

        stdout, stderr = self.run_cli("board", "Ecosystem")

        self.assertEqual(stdout, "")
        self.assertIn("cannot reach the board", stderr)
        self.assertIn("BOARD_URL=http://esprojects:59796/api/v1", stderr)
        self.assertNotIn(TEST_BOARD_URL + "/engines", self.paths)

    def test_board_without_categories_keeps_a_readable_listing(self):
        stdout = self.run_board([
            {"id": 1, "columnId": 4, "title": "Plain title", "tier": "standard"},
            {"id": 2, "columnId": 4, "title": "Another plain title", "tier": None},
        ])

        self.assertIn("board 'Ecosystem': 1 column(s), 2 card(s)", stdout)
        self.assertIn("Plain title", stdout)
        self.assertIn("Another plain title", stdout)
        self.assertNotIn("category", stdout.lower())
        card_lines = [line for line in stdout.splitlines() if line.lstrip().startswith("#")]
        self.assertEqual(len(card_lines), 2)
        self.assertEqual(len({line.index("Plain title") if "Plain title" in line
                              else line.index("Another plain title") for line in card_lines}), 1)

    def request_body(self, method):
        request = next(request for request in self.requests if request.get_method() == method)
        return json.loads(request.data.decode("utf-8"))

    def request_bodies(self, method, path):
        url = TEST_BOARD_URL + path
        return [json.loads(request.data.decode("utf-8")) for request in self.requests
                if request.get_method() == method and request.full_url == url]

    def run_apply(self, ops, dry_run=True):
        argv = ["apply", "-", "--board", "Ecosystem"]
        if dry_run:
            argv.append("--dry-run")
        return self.run_success(argv, json.dumps(ops))

    def run_apply_failure(self, ops):
        with patch.object(self.board.sys, "stdin", io.StringIO(json.dumps(ops))):
            return self.run_cli("apply", "-", "--board", "Ecosystem", "--dry-run")

    def assert_no_writes(self):
        writes = [request.get_method() for request in self.requests
                  if request.get_method() in ("POST", "PATCH", "PUT", "DELETE")]
        self.assertEqual(writes, [])

    def validation_responses(self):
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO"}],
            "/tiers": {"vocabulary": ["mechanical", "standard", "design"], "tiers": {}},
            "/agents": {"available": True, "agents": ["software-1"]},
            "/boards/Ecosystem/categories": [
                {"id": 1, "boardId": 9, "name": "Bug", "colour": "red", "version": 3},
                {"id": 2, "boardId": 9, "name": "Docs", "colour": "blue", "version": 4},
            ],
            "/cards/7": {
                "card": {"id": 7, "columnId": 4, "title": "Parent", "version": 2},
                "categoryIds": [],
            },
        })

    def test_apply_dry_run_rejects_unknown_create_column_without_writes(self):
        self.validation_responses()

        stdout, stderr = self.run_apply_failure([
            {"op": "create", "column": "NoSuchColumn", "title": "x"},
        ])

        self.assertIn("op 1 create FAILED: no column named 'NoSuchColumn'", stdout)
        self.assertIn("stopped at op 1 of 1; nothing was applied.", stderr)
        self.assert_no_writes()

    def test_apply_dry_run_failure_preserves_op_index_and_wording(self):
        self.validation_responses()

        stdout, stderr = self.run_apply_failure([
            {"op": "note", "id": 7, "text": "checked"},
            {"op": "create", "column": "NoSuchColumn", "title": "x"},
        ])

        self.assertIn("op 1 note #7: would note", stdout)
        self.assertIn("op 2 create FAILED:", stdout)
        self.assertIn("stopped at op 2 of 2; the ops before it were applied.", stderr)
        self.assert_no_writes()

    def test_apply_valid_create_passes_dry_run_then_real_run(self):
        self.validation_responses()
        self.responses["/boards/Ecosystem/cards"] = {"id": 41, "title": "x"}
        ops = [{
            "op": "create", "column": "TODO", "title": "x",
            "tier": " DESIGN ", "assignee": "software-1",
        }]

        rehearsal = self.run_apply(ops)
        self.assertIn("op 1 create 'x': would create", rehearsal)
        self.assert_no_writes()

        self.requests.clear()
        self.paths.clear()
        real = self.run_apply(ops, dry_run=False)
        self.assertIn("op 1 create 'x': card 41", real)
        body = self.request_body("POST")
        self.assertEqual(body["tier"], "design")
        self.assertEqual(body["assignedAgentId"], "software-1")

    def test_apply_create_category_ids_pass_dry_run_then_real_run(self):
        self.validation_responses()
        self.responses["/boards/Ecosystem/cards"] = {"id": 42, "title": "x"}
        ops = [{"op": "create", "column": "TODO", "title": "x", "categoryIds": [1, 2]}]

        rehearsal = self.run_apply(ops)

        self.assertIn("would create", rehearsal)
        self.assertEqual(self.paths.count(TEST_BOARD_URL + "/boards/Ecosystem/categories"), 1)
        self.assert_no_writes()

        self.requests.clear()
        self.paths.clear()
        real = self.run_apply(ops, dry_run=False)

        self.assertIn("card 42", real)
        self.assertEqual(self.request_body("POST")["categoryIds"], [1, 2])

    def test_apply_create_category_names_pass_dry_run_then_real_run_and_cache(self):
        self.validation_responses()
        self.responses["/boards/Ecosystem/cards"] = {"id": 43, "title": "x"}
        ops = [
            {"op": "create", "column": "TODO", "title": "One", "categories": ["Bug", "docs"]},
            {"op": "create", "column": "TODO", "title": "Two", "categories": ["Docs"]},
        ]

        self.run_apply(ops)
        self.assertEqual(self.paths.count(TEST_BOARD_URL + "/boards/Ecosystem/categories"), 1)
        self.assert_no_writes()

        self.requests.clear()
        self.paths.clear()
        self.run_apply(ops, dry_run=False)
        bodies = self.request_bodies("POST", "/boards/Ecosystem/cards")
        self.assertEqual([body["categoryIds"] for body in bodies], [[1, 2], [2]])
        self.assertEqual(self.paths.count(TEST_BOARD_URL + "/boards/Ecosystem/categories"), 1)

    def test_apply_dry_run_rejects_unknown_create_category_id_and_name(self):
        cases = (
            ({"categoryIds": [999]}, "no category with id 999"),
            ({"categories": ["Missing"]}, "no category named 'Missing'"),
        )
        for category_op, message in cases:
            with self.subTest(category_op=category_op):
                self.validation_responses()
                self.requests.clear()
                self.paths.clear()
                op = {"op": "create", "column": "TODO", "title": "x", **category_op}

                stdout, stderr = self.run_apply_failure([op])

                self.assertIn("op 1 create FAILED: " + message, stdout)
                self.assertIn("'Bug', 'Docs'", stdout)
                self.assertIn("stopped at op 1 of 1; nothing was applied.", stderr)
                self.assert_no_writes()

    def test_apply_dry_run_rejects_unknown_edit_category(self):
        self.validation_responses()

        stdout, _ = self.run_apply_failure([
            {"op": "edit", "id": 7, "categories": ["Missing"]},
        ])

        self.assertIn("op 1 edit FAILED: no category named 'Missing'", stdout)
        self.assertIn("'Bug', 'Docs'", stdout)
        self.assert_no_writes()

    def test_apply_category_lookup_failure_is_cached_without_a_traceback(self):
        self.validation_responses()
        self.responses["/boards/Ecosystem/categories"] = urllib.error.URLError("categories unavailable")
        ops = [
            {"op": "create", "column": "TODO", "title": "One", "categoryIds": [1]},
            {"op": "create", "column": "TODO", "title": "Two", "categoryIds": [2]},
        ]

        stdout = self.run_apply(ops)

        self.assertEqual(stdout.count("would create"), 2)
        self.assertEqual(self.paths.count(TEST_BOARD_URL + "/boards/Ecosystem/categories"), 1)
        self.assert_no_writes()

    def test_apply_dry_run_rejects_unknown_create_tier(self):
        self.validation_responses()

        stdout, stderr = self.run_apply_failure([
            {"op": "create", "column": "TODO", "title": "x", "tier": "urgent"},
        ])

        self.assertIn("op 1 create FAILED: [urgent] is not a tier", stdout)
        self.assertIn("mechanical, standard, design", stdout)
        self.assertIn("stopped at op 1 of 1; nothing was applied.", stderr)
        self.assert_no_writes()

    def test_apply_dry_run_allows_clear_tier_and_assignee_without_lookup(self):
        self.validation_responses()
        ops = [
            {"op": "create", "column": "TODO", "title": "One", "tier": "none",
             "assignee": "clear"},
            {"op": "create", "column": "TODO", "title": "Two", "tier": "",
             "assignee": "NONE"},
        ]

        stdout = self.run_apply(ops)

        self.assertEqual(stdout.count("would create"), 2)
        self.assertNotIn(TEST_BOARD_URL + "/tiers", self.paths)
        self.assertNotIn(TEST_BOARD_URL + "/agents", self.paths)
        self.assert_no_writes()

    def test_apply_dry_run_rejects_unknown_create_assignee(self):
        self.validation_responses()

        stdout, stderr = self.run_apply_failure([
            {"op": "create", "column": "TODO", "title": "x", "assignee": "missing"},
        ])

        self.assertIn("op 1 create FAILED: the engine has no agent [missing]", stdout)
        self.assertIn("stopped at op 1 of 1; nothing was applied.", stderr)
        self.assert_no_writes()

    def test_apply_dry_run_skips_assignee_check_when_roster_is_unavailable(self):
        for response in ({"available": False, "agents": []},
                         urllib.error.URLError("roster unavailable")):
            with self.subTest(response=response):
                self.validation_responses()
                self.responses["/agents"] = response
                self.requests.clear()
                self.paths.clear()

                stdout = self.run_apply([
                    {"op": "create", "column": "TODO", "title": "x", "assignee": "unverified"},
                ])

                self.assertIn("would create", stdout)
                self.assert_no_writes()

    def test_apply_dry_run_caches_lookups_and_falls_back_for_tiers(self):
        self.validation_responses()
        self.responses["/tiers"] = urllib.error.URLError("tiers unavailable")
        ops = [
            {"op": "create", "column": "TODO", "title": "One", "tier": "mechanical",
             "assignee": "software-1"},
            {"op": "create", "column": "TODO", "title": "Two", "tier": "design",
             "assignee": "software-1"},
        ]

        stdout = self.run_apply(ops)

        self.assertEqual(stdout.count("would create"), 2)
        for path in ("/boards/Ecosystem/columns", "/tiers", "/agents"):
            self.assertEqual(self.paths.count(TEST_BOARD_URL + path), 1, path)
        self.assert_no_writes()

    def test_apply_dry_run_rejects_invalid_edit_tier_and_assignee(self):
        cases = (
            ({"op": "edit", "id": 7, "tier": "urgent"}, "[urgent] is not a tier"),
            ({"op": "edit", "id": 7, "assignedAgentId": "missing"},
             "the engine has no agent [missing]"),
        )
        for op, message in cases:
            with self.subTest(op=op):
                self.validation_responses()
                self.requests.clear()
                self.paths.clear()

                stdout, stderr = self.run_apply_failure([op])

                self.assertIn("op 1 edit FAILED: " + message, stdout)
                self.assertIn("stopped at op 1 of 1; nothing was applied.", stderr)
                self.assert_no_writes()

    def test_apply_edit_tier_passes_dry_run_then_real_run_applies_it(self):
        self.validation_responses()

        card_view = self.responses["/cards/7"]

        def card_response(request):
            if request.get_method() == "PATCH":
                return {"id": 7, "tier": "design"}
            return card_view

        self.responses["/cards/7"] = card_response
        ops = [{"op": "edit", "id": 7, "tier": " DESIGN ",
                "assignedAgentId": "software-1"}]

        rehearsal = self.run_apply(ops)
        self.assertIn("op 1 edit #7 (assignedAgentId,tier): would edit", rehearsal)
        self.assert_no_writes()

        self.requests.clear()
        self.paths.clear()
        real = self.run_apply(ops, dry_run=False)
        self.assertIn("op 1 edit #7 (assignedAgentId,tier): ok", real)
        body = self.request_body("PATCH")
        self.assertEqual(body["tier"], "design")
        self.assertEqual(body["assignedAgentId"], "software-1")

    def card_patch_response(self, category_ids):
        card_view = {
            "card": {
                "id": 7,
                "columnId": 4,
                "title": "Parent",
                "description": "Keep this body",
                "version": 2,
                "tier": "standard",
            },
            "categoryIds": category_ids,
        }

        def response(request):
            if request.get_method() == "PATCH":
                return {"id": 7}
            return card_view

        return response

    def test_apply_edit_category_ids_replaces_the_set(self):
        self.validation_responses()
        self.responses["/cards/7"] = self.card_patch_response([1])
        ops = [{"op": "edit", "id": 7, "categoryIds": [2]}]

        rehearsal = self.run_apply(ops)
        self.assertIn("edit #7 (categoryIds): would edit", rehearsal)
        self.assert_no_writes()

        self.requests.clear()
        self.paths.clear()
        real = self.run_apply(ops, dry_run=False)

        self.assertIn("edit #7 (categoryIds): ok", real)
        self.assertEqual(self.request_body("PATCH")["categoryIds"], [2])

    def test_apply_edit_category_names_replace_and_empty_list_clears(self):
        cases = ((["Bug", "Docs"], [1, 2]), ([], []))
        for categories, expected in cases:
            with self.subTest(categories=categories):
                self.validation_responses()
                self.responses["/cards/7"] = self.card_patch_response([1])
                self.requests.clear()
                self.paths.clear()

                self.run_apply([{"op": "edit", "id": 7, "categories": categories}], dry_run=False)

                self.assertEqual(self.request_body("PATCH")["categoryIds"], expected)

    def test_apply_tier_only_edit_resends_stored_category_ids(self):
        self.validation_responses()
        self.responses["/cards/7"] = self.card_patch_response([1, 2])

        self.run_apply([{"op": "edit", "id": 7, "tier": "design"}], dry_run=False)

        body = self.request_body("PATCH")
        self.assertEqual(body["tier"], "design")
        self.assertEqual(body["categoryIds"], [1, 2])

    def test_direct_title_edit_resends_stored_category_ids(self):
        self.responses["/cards/7"] = self.card_patch_response([1, 2])

        self.run_success(["edit", "7", "--title", "New title"])

        body = self.request_body("PATCH")
        self.assertEqual(body["title"], "New title")
        self.assertEqual(body["categoryIds"], [1, 2])
        self.assertNotIn(TEST_BOARD_URL + "/boards", self.paths)

    def test_apply_dry_run_move_resolves_card_and_column(self):
        cases = (
            ({"op": "move", "id": 7, "column": "NoSuchColumn"}, "no column named"),
            ({"op": "move", "id": 999, "column": "TODO"}, "card 999 not found"),
        )
        for op, message in cases:
            with self.subTest(op=op):
                self.validation_responses()
                self.responses["/cards/999"] = self.board.BoardError("card 999 not found")
                self.requests.clear()
                self.paths.clear()

                stdout, _ = self.run_apply_failure([op])

                self.assertIn("op 1 move FAILED: " + message, stdout)
                self.assert_no_writes()

    def test_apply_dry_run_note_resolves_card(self):
        self.validation_responses()
        self.responses["/cards/999"] = self.board.BoardError("card 999 not found")

        stdout, _ = self.run_apply_failure([{"op": "note", "id": 999, "text": "checked"}])

        self.assertIn("op 1 note FAILED: card 999 not found", stdout)
        self.assert_no_writes()

    def test_apply_dry_run_break_validates_titles_card_and_column(self):
        cases = (
            ({"op": "break", "id": 7, "into": ["only"]},
             'break needs "into" with at least two titles'),
            ({"op": "break", "id": 999, "into": ["one", "two"]}, "card 999 not found"),
            ({"op": "break", "id": 7, "into": ["one", "two"], "column": "NoSuchColumn"},
             "no column named"),
        )
        for op, message in cases:
            with self.subTest(op=op):
                self.validation_responses()
                self.responses["/cards/999"] = self.board.BoardError("card 999 not found")
                self.requests.clear()
                self.paths.clear()

                stdout, _ = self.run_apply_failure([op])

                self.assertIn("op 1 break FAILED: " + message, stdout)
                self.assert_no_writes()

    def test_apply_break_inherits_parent_tier_and_honours_explicit_override(self):
        cases = ((None, "design"), ("mechanical", "mechanical"), ("none", None))
        for override, expected in cases:
            with self.subTest(override=override, expected=expected):
                self.validation_responses()
                card_view = self.responses["/cards/7"]
                card_view["card"].update({"tier": "design", "description": "Parent body"})

                def response(request):
                    return {"id": 7} if request.get_method() == "POST" else card_view

                self.responses["/cards/7"] = response
                self.responses["/cards/7/notes"] = {"id": 90}
                self.responses["/boards/Ecosystem/cards"] = {"id": 41}
                self.requests.clear()
                self.paths.clear()
                op = {"op": "break", "id": 7, "into": ["one", "two"]}
                if override is not None:
                    op["tier"] = override

                self.run_apply([op], dry_run=False)

                bodies = self.request_bodies("POST", "/boards/Ecosystem/cards")
                self.assertEqual(len(bodies), 2)
                for body in bodies:
                    if expected is None:
                        self.assertNotIn("tier", body)
                    else:
                        self.assertEqual(body["tier"], expected)

    def test_apply_break_dry_run_rejects_unknown_explicit_tier(self):
        self.validation_responses()

        stdout, _ = self.run_apply_failure([
            {"op": "break", "id": 7, "into": ["one", "two"], "tier": "urgent"},
        ])

        self.assertIn("op 1 break FAILED: [urgent] is not a tier", stdout)
        self.assert_no_writes()

    def test_apply_dry_run_still_rejects_unknown_op(self):
        stdout, stderr = self.run_apply_failure([{"op": "dance"}])

        self.assertIn("op 1 dance FAILED: unknown op 'dance' at position 1", stdout)
        self.assertIn("stopped at op 1 of 1; nothing was applied.", stderr)
        self.assert_no_writes()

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

    def test_category_verbs_use_the_service_routes_and_versions(self):
        category = {"id": 1, "boardId": 9, "name": "Bug", "colour": "red",
                    "archivedAt": None, "version": 7}
        cases = (
            (["categories", "--board", "Ecosystem", "--json"],
             "GET", "/boards/Ecosystem/categories", None, None),
            (["categories", "--board", "Ecosystem", "--all", "--json"],
             "GET", "/boards/Ecosystem/categories?includeArchived=true", None, None),
            (["category-create", "--board", "Ecosystem", "--name", "Bug", "--colour", "red"],
             "POST", "/boards/Ecosystem/categories", {"name": "Bug", "colour": "red"}, None),
            (["category-edit", "1", "--board", "Ecosystem", "--name", "Defect", "--colour", "orange"],
             "PATCH", "/categories/1", {"name": "Defect", "colour": "orange"}, "7"),
            (["category-archive", "1", "--board", "Ecosystem"],
             "POST", "/categories/1/archive", {}, "7"),
            (["category-restore", "1", "--board", "Ecosystem"],
             "POST", "/categories/1/restore", {}, "7"),
        )
        for argv, method, path, body, version in cases:
            with self.subTest(argv=argv):
                self.responses = {
                    "/boards/Ecosystem/categories": [category],
                    "/boards/Ecosystem/categories?includeArchived=true": [category],
                    path: [category] if method == "GET" else category,
                }
                self.requests.clear()
                self.paths.clear()

                self.run_success(argv)

                request = next(request for request in self.requests
                               if request.get_method() == method and
                               request.full_url == TEST_BOARD_URL + path)
                if body is not None:
                    self.assertEqual(json.loads(request.data.decode("utf-8")), body)
                if version is not None:
                    self.assertEqual(request.get_header("If-match"), version)
                    self.assertIn(TEST_BOARD_URL +
                                  "/boards/Ecosystem/categories?includeArchived=true", self.paths)

    def test_category_create_and_edit_parse_repeatable_category_flags(self):
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO"}],
            "/boards/Ecosystem/categories": [
                {"id": 1, "name": "Bug", "version": 3},
                {"id": 2, "name": "Docs", "version": 4},
            ],
            "/boards/Ecosystem/cards": {"id": 59, "title": "x"},
            "/cards/7": self.card_patch_response([1]),
        })

        self.run_success(["create", "--board", "Ecosystem", "--column", "TODO", "--title", "x",
                          "--category", "Bug", "--category", "2"])
        self.assertEqual(self.request_body("POST")["categoryIds"], [1, 2])

        self.requests.clear()
        self.paths.clear()
        self.run_success(["edit", "7", "--board", "Ecosystem",
                          "--category", "Docs", "--category", "1"])
        self.assertEqual(self.request_body("PATCH")["categoryIds"], [2, 1])

        self.requests.clear()
        self.paths.clear()
        self.run_success(["edit", "7", "--board", "Ecosystem", "--category", "none"])
        self.assertEqual(self.request_body("PATCH")["categoryIds"], [])

    def test_category_flag_refuses_an_unknown_name_with_the_vocabulary(self):
        self.responses["/boards/Ecosystem/categories"] = [
            {"id": 1, "name": "Bug"}, {"id": 2, "name": "Docs"},
        ]

        _, stderr = self.run_cli("edit", "7", "--board", "Ecosystem", "--category", "Missing")

        self.assertIn("no category named 'Missing'", stderr)
        self.assertIn("'Bug', 'Docs'", stderr)
        self.assertNotIn("Traceback", stderr)
        self.assert_no_writes()

    def test_create_helper_distinguishes_absent_categories_from_an_empty_set(self):
        with patch.object(self.board, "_call", return_value={"id": 59}) as call:
            self.board._create("Ecosystem", 4, "x")
            self.assertNotIn("categoryIds", call.call_args.args[2])

            self.board._create("Ecosystem", 4, "x", category_ids=[])
            self.assertEqual(call.call_args.args[2]["categoryIds"], [])

    def test_plain_create_keeps_the_empty_category_default(self):
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO"}],
            "/boards/Ecosystem/cards": {"id": 59, "title": "x"},
        })

        self.run_success(["create", "--board", "Ecosystem", "--column", "TODO", "--title", "x"])

        self.assertEqual(self.request_body("POST")["categoryIds"], [])
        self.assertNotIn(TEST_BOARD_URL + "/boards/Ecosystem/categories", self.paths)
    # ---------------------------------------------------------------- idempotency (card #62)

    def request_headers(self, method):
        return [request for request in self.requests if request.get_method() == method]

    def create_responses(self):
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO"}, {"id": 5, "name": "Completed"}],
            "/boards/Ecosystem/cards": {"id": 60, "title": "placeholder"},
        })

    def test_create_sends_a_derived_idempotency_key_and_is_stable(self):
        self.create_responses()
        argv = "create --board Ecosystem --column TODO --title x".split()

        self.run_success(argv)
        self.run_success(argv)

        keys = [request.get_header("Idempotency-key") for request in self.request_headers("POST")]
        self.assertEqual(len(keys), 2)
        self.assertTrue(all(key and len(key) == 64 for key in keys), keys)
        self.assertEqual(keys[0], keys[1], "the same logical create must derive the same key")

    def test_a_different_title_column_or_actor_derives_a_different_key(self):
        self.create_responses()
        base = self.board._derive_idempotency_key("Ecosystem", 4, "Fix X")

        self.assertNotEqual(base, self.board._derive_idempotency_key("Ecosystem", 4, "Fix Y"))
        self.assertNotEqual(base, self.board._derive_idempotency_key("Ecosystem", 5, "Fix X"))
        self.assertNotEqual(base, self.board._derive_idempotency_key("Ecosystem", 4, "Fix X", "software-2"))

    def test_an_explicit_idempotency_key_wins_on_create(self):
        self.create_responses()

        self.run_success("create --board Ecosystem --column TODO --title x --idempotency K".split())

        self.assertEqual(self.request_headers("POST")[0].get_header("Idempotency-key"), "K")

    def test_an_explicit_idempotency_key_wins_in_an_apply_op(self):
        self.validation_responses()
        self.responses["/boards/Ecosystem/cards"] = {"id": 41, "title": "x"}

        self.run_apply([{"op": "create", "column": "TODO", "title": "x", "idempotency": "K"}],
                       dry_run=False)

        self.assertEqual(self.request_headers("POST")[0].get_header("Idempotency-key"), "K")

    def test_a_replayed_ops_file_reports_the_existing_card(self):
        self.validation_responses()
        # First run: the column is empty and the POST makes card 41. Second run: the same card is
        # returned (what the service does for a known key) and the column now holds 41.
        # The create POST and the column snapshot share the same path, so the fake answers the GET
        # with the ids the column held and the POST with the card the service makes.
        snapshots = {"GET": lambda: [], "POST": lambda: {"id": 41, "title": "x"}}

        def cards(request):
            return snapshots[request.get_method()]()

        self.responses["/boards/Ecosystem/cards"] = cards
        ops = [{"op": "create", "column": "TODO", "title": "x"}]

        first = self.run_apply(ops, dry_run=False)
        self.assertIn("op 1 create 'x': card 41\n", first)
        self.assertNotIn("already existed", first)
        first_keys = [r.get_header("Idempotency-key") for r in self.request_headers("POST")]

        self.requests.clear()
        self.paths.clear()
        snapshots["GET"] = lambda: [{"id": 41, "columnId": 4}]
        second = self.run_apply(ops, dry_run=False)
        self.assertIn("op 1 create 'x': card 41 (already existed)", second)
        second_keys = [r.get_header("Idempotency-key") for r in self.request_headers("POST")]

        self.assertEqual(len(first_keys), 1)
        self.assertEqual(first_keys, second_keys, "the replay must carry the same key")

    def test_dry_run_prints_the_key_it_would_derive_and_writes_nothing(self):
        self.validation_responses()

        rehearsal = self.run_apply([{"op": "create", "column": "TODO", "title": "x"}], dry_run=True)
        key = self.board._derive_idempotency_key("Ecosystem", 4, "x")

        self.assertIn("would create (idempotency-key %s)" % key, rehearsal)
        self.assert_no_writes()

    def test_break_children_carry_keys_and_equal_titles_do_not_collapse(self):
        self.responses.update({
            "/boards/Ecosystem/columns": [{"id": 4, "name": "TODO"}],
            "/boards/Ecosystem/cards": [{"id": 70, "columnId": 4}],
            "/cards/7": {"card": {"id": 7, "columnId": 4, "title": "Parent", "version": 2},
                         "categoryIds": []},
            "/cards/7/notes": {"id": 1},
        })
        made = iter([{"id": 71}, {"id": 72}, {"id": 73}])

        def create_child(request):
            return next(made)

        self.responses["/boards/Ecosystem/cards"] = create_child
        self.responses["/cards/7/notes"] = {"id": 1}

        out = self.run_success("break 7 --board Ecosystem --into same same other".split())

        keys = [r.get_header("Idempotency-key") for r in self.request_headers("POST")
                if r.get_header("Idempotency-key")]
        self.assertEqual(len(keys), 3, out)
        self.assertEqual(len(set(keys)), 3, "two parts with the same title must still be two cards")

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
        self.assertIn("`--dry-run` validates every op as the real run would", skill)
        self.assertIn("passing rehearsal means the real run will not refuse for those reasons", skill)
        self.assertIn("an edit that\ndoes not mention categories leaves the card's category set alone", skill)
        self.assertIn('"categories": ["Bug","Docs"]', skill)
        for verb in ("categories", "category-create", "category-edit",
                     "category-archive", "category-restore"):
            self.assertIn(verb, skill)
            self.assertIn(verb, self.board.build_parser().format_help())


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
