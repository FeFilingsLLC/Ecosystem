import json
import tempfile
import unittest
from pathlib import Path

from ecosystem_workflow.config import ConfigError, WorkflowConfig, load_config


class ConfigTests(unittest.TestCase):
    def test_defaults(self):
        config = WorkflowConfig()
        self.assertEqual(config.repo, "FeFilingsLLC/Ecosystem")
        self.assertIn("src/**", config.auto_merge_allowlist)
        self.assertIn(".github/**", config.protected_paths)
        self.assertFalse(config.allow_merge)
        self.assertFalse(config.allow_deploy)
        self.assertTrue(config.dry_run)

    def test_from_mapping_converts_types(self):
        config = WorkflowConfig.from_mapping(
            {
                "repo": "owner/name",
                "repo_dir": "/srv/repo",
                "auto_merge_allowlist": ["src/**"],
                "protected_paths": [".github/**"],
                "max_implementation_rounds": 3,
                "poll_interval_seconds": 30,
            }
        )
        self.assertIsInstance(config.repo_dir, Path)
        self.assertEqual(config.auto_merge_allowlist, ("src/**",))
        self.assertEqual(config.protected_paths, (".github/**",))

    def test_file_round_trip(self):
        example = Path(__file__).resolve().parents[1] / "config.example.json"
        config = load_config(example)
        self.assertEqual(config.repo, "FeFilingsLLC/Ecosystem")
        self.assertFalse(config.allow_merge)

    def test_rejects_bad_values(self):
        cases = [
            {"repo": "not-a-repo"},
            {"repo": "owner/name/extra"},
            {"trigger_url": "http://example.com:59798"},
            {"trigger_url": "https://127.0.0.1:59798"},
            {"auto_merge_allowlist": []},
            {"auto_merge_allowlist": [""]},
            {"max_implementation_rounds": 0},
            {"poll_interval_seconds": 5},
            {"allow_merge": "yes"},
            {"unknown_key": True},
        ]
        for mapping in cases:
            with self.subTest(mapping=mapping):
                with self.assertRaises(ConfigError):
                    WorkflowConfig.from_mapping(mapping)

    def test_missing_or_invalid_file(self):
        with tempfile.TemporaryDirectory() as tmp:
            with self.assertRaises(ConfigError):
                load_config(Path(tmp) / "missing.json")
            bad = Path(tmp) / "bad.json"
            bad.write_text("{not json", encoding="utf-8")
            with self.assertRaises(ConfigError):
                load_config(bad)


if __name__ == "__main__":
    unittest.main()
