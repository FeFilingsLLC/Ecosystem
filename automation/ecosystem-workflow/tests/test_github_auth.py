import base64
import json
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

from ecosystem_workflow.github_auth import (
    SecretError,
    load_app_metadata,
    load_reviewer_token,
    make_app_jwt,
    private_key_path,
)


class CredentialFileTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)

    def test_reviewer_token_accepts_single_line_and_trailing_newline(self):
        (self.dir / "reviewer.token").write_text("ghp_example\n", encoding="utf-8")
        self.assertEqual(load_reviewer_token(self.dir), "ghp_example")

    def test_reviewer_token_rejects_empty_or_multiline(self):
        (self.dir / "reviewer.token").write_text("", encoding="utf-8")
        with self.assertRaises(SecretError):
            load_reviewer_token(self.dir)
        (self.dir / "reviewer.token").write_text("a\nb\n", encoding="utf-8")
        with self.assertRaises(SecretError):
            load_reviewer_token(self.dir)

    def test_app_metadata(self):
        (self.dir / "lander-app.json").write_text(
            json.dumps({"app_id": 123, "slug": "my-app", "installation_id": 456}),
            encoding="utf-8",
        )
        meta = load_app_metadata(self.dir)
        self.assertEqual(meta.app_id, 123)
        self.assertEqual(meta.slug, "my-app")
        self.assertEqual(meta.installation_id, 456)
        self.assertEqual(private_key_path(self.dir), self.dir / "lander-app.pem")

    def test_app_metadata_rejects_bad_shape(self):
        (self.dir / "lander-app.json").write_text("{}", encoding="utf-8")
        with self.assertRaises(SecretError):
            load_app_metadata(self.dir)
        (self.dir / "lander-app.json").write_text("{bad", encoding="utf-8")
        with self.assertRaises(SecretError):
            load_app_metadata(self.dir)


class AppJwtTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.key = Path(self.tmp.name) / "lander-app.pem"

    def test_jwt_claims_and_signature_shape(self):
        if shutil.which("openssl") is None:
            self.skipTest("openssl not installed")
        subprocess.run(
            ["openssl", "genrsa", "-out", str(self.key), "2048"],
            check=True,
            capture_output=True,
        )
        jwt = make_app_jwt(6365115, self.key, now=1_700_000_000, lifetime=540)
        parts = jwt.split(".")
        self.assertEqual(len(parts), 3)
        header = json.loads(base64.urlsafe_b64decode(parts[0] + "=="))
        payload = json.loads(base64.urlsafe_b64decode(parts[1] + "=="))
        self.assertEqual(header, {"alg": "RS256", "typ": "JWT"})
        self.assertEqual(payload["iss"], "6365115")
        self.assertEqual(payload["iat"], 1_700_000_000 - 60)
        self.assertEqual(payload["exp"], 1_700_000_000 + 540)

    def test_missing_or_invalid_key_rejected(self):
        with self.assertRaises(SecretError):
            make_app_jwt(1, self.key)
        self.key.write_text("not a key", encoding="utf-8")
        with self.assertRaises(SecretError):
            make_app_jwt(1, self.key)


if __name__ == "__main__":
    unittest.main()
