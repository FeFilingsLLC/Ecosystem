import json
import tempfile
import unittest
from pathlib import Path

from ecosystem_workflow.state import StateCorruptError, StateLockError, StateStore


class StateStoreTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.store = StateStore(Path(self.tmp.name) / "state")

    def test_missing_state_loads_empty(self):
        self.assertEqual(self.store.load(), {})

    def test_save_and_load_round_trip(self):
        state = {"active": {"issue": 12}, "attempts": 2}
        self.store.save(state)
        self.assertEqual(self.store.load(), state)
        self.assertEqual(self.store.path.stat().st_mode & 0o777, 0o600)
        leftovers = list(self.store.directory.glob(".state.*.tmp"))
        self.assertEqual(leftovers, [])

    def test_corrupt_state_raises(self):
        self.store._ensure_directory()
        self.store.path.write_text("not json", encoding="utf-8")
        with self.assertRaises(StateCorruptError):
            self.store.load()
        self.store.path.write_text("[1, 2]", encoding="utf-8")
        with self.assertRaises(StateCorruptError):
            self.store.load()

    def test_lock_is_exclusive(self):
        with self.store.lock():
            with self.assertRaises(StateLockError):
                with self.store.lock():
                    pass
        with self.store.lock():
            pass

    def test_state_is_json_object(self):
        self.store.save({"b": 2, "a": 1})
        raw = json.loads(self.store.path.read_text(encoding="utf-8"))
        self.assertEqual(raw, {"a": 1, "b": 2})


if __name__ == "__main__":
    unittest.main()
