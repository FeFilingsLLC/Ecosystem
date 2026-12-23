import unittest

from ecosystem_workflow.policy import evaluate_paths


class PolicyTests(unittest.TestCase):
    def test_src_tests_and_docs_allowed(self):
        decision = evaluate_paths(
            ["src/ES.Engine/Foo.cs", "tests/some_test.py", "docs/automation.md"]
        )
        self.assertTrue(decision.allowed)
        self.assertEqual(decision.violations, ())

    def test_protected_paths_rejected(self):
        for path in (
            ".github/workflows/build.yml",
            "docker/Dockerfile",
            "packaging/debian/control",
            "automation/ecosystem-workflow/README.md",
        ):
            with self.subTest(path=path):
                decision = evaluate_paths([path])
                self.assertFalse(decision.allowed)
                self.assertTrue(any("protected" in item for item in decision.violations))

    def test_outside_allowlist_rejected(self):
        decision = evaluate_paths(["README.md"])
        self.assertFalse(decision.allowed)
        self.assertTrue(any("outside" in item for item in decision.violations))

    def test_mixed_paths_reject_whole_pr(self):
        decision = evaluate_paths(["src/ES.Engine/Foo.cs", ".github/CODEOWNERS"])
        self.assertFalse(decision.allowed)
        self.assertIn("src/ES.Engine/Foo.cs", decision.allowed_paths)
        self.assertEqual(len(decision.violations), 1)

    def test_empty_and_unsafe_paths_rejected(self):
        self.assertFalse(evaluate_paths([]).allowed)
        for path in ("", "/etc/passwd", "src/../.github/workflows/build.yml", "src\\foo.cs"):
            with self.subTest(path=path):
                self.assertFalse(evaluate_paths([path]).allowed)

    def test_custom_allow_and_deny(self):
        decision = evaluate_paths(
            ["src/foo.cs"],
            allowlist=["src/**"],
            protected=["src/secret/**"],
        )
        self.assertTrue(decision.allowed)
        secret = evaluate_paths(
            ["src/secret/key.cs"],
            allowlist=["src/**"],
            protected=["src/secret/**"],
        )
        self.assertFalse(secret.allowed)


if __name__ == "__main__":
    unittest.main()
