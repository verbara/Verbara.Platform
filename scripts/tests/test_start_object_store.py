"""Unit tests for docker/start-object-store.sh, the entry point of the bundled object store."""
import os
import subprocess
import tempfile
import unittest

_ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), os.pardir, os.pardir))
_SCRIPT = os.path.join(_ROOT, "docker", "start-object-store.sh")
_PASSWORD = "a-password-of-my-own"


class StartObjectStore(unittest.TestCase):
    def run_script(self, **env):
        """Runs the script with a stub image entry point; returns the result and the bucket directories it made."""
        with tempfile.TemporaryDirectory() as tmp:
            stub, data = os.path.join(tmp, "docker-entrypoint.sh"), os.path.join(tmp, "data")
            with open(stub, "w", encoding="utf-8") as fh:
                fh.write('#!/bin/sh\necho "started: $*"\n')
            os.chmod(stub, 0o755)
            os.makedirs(os.path.join(data, "kept"))
            r = subprocess.run(["/bin/sh", _SCRIPT, "server", data, "--console-address", ":9001"], capture_output=True,
                               text=True, check=False, env={"PATH": f"{tmp}:/usr/bin:/bin", **env})
            return r, sorted(os.listdir(data)), data

    def assert_refused(self, message, **env):
        r, made, _ = self.run_script(**env)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn(message, r.stderr)
        self.assertNotIn("started", r.stdout)
        self.assertEqual(made, ["kept"])
        return r

    def test_creates_the_bucket_and_hands_over_the_command(self):
        r, made, data = self.run_script(MINIO_ROOT_PASSWORD=_PASSWORD, S3_BUCKET="acme-media.1")
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(made, ["acme-media.1", "kept"])
        self.assertEqual(r.stdout.strip(), f"started: server {data} --console-address :9001")

    def test_the_default_bucket_is_media(self):
        for env in ({}, {"S3_BUCKET": ""}):
            _, made, _ = self.run_script(MINIO_ROOT_PASSWORD=_PASSWORD, **env)
            self.assertEqual(made, ["kept", "media"])

    def test_an_existing_bucket_is_left_as_it_is(self):
        r, made, _ = self.run_script(MINIO_ROOT_PASSWORD=_PASSWORD, S3_BUCKET="kept")
        self.assertEqual((r.returncode, made), (0, ["kept"]))

    def test_refuses_a_missing_or_public_password(self):
        self.assert_refused("MINIO_ROOT_PASSWORD is empty")
        self.assert_refused("MINIO_ROOT_PASSWORD is empty", MINIO_ROOT_PASSWORD="")
        self.assert_refused("public default", MINIO_ROOT_PASSWORD="minioadmin")

    def test_refuses_a_short_password_without_printing_it(self):
        r = self.assert_refused("shorter than 8", MINIO_ROOT_PASSWORD="s3cret!")
        self.assertNotIn("s3cret!", r.stdout + r.stderr)

    def test_refuses_what_is_not_a_bucket_name(self):
        for bucket in ("Media", "a/b", "../x", "ab", "-abc", "abc-", "a..b", "a" * 64, "a b c", ".minio.sys"):
            with self.subTest(bucket=bucket):
                self.assert_refused("is not a bucket name", MINIO_ROOT_PASSWORD=_PASSWORD, S3_BUCKET=bucket)


if __name__ == "__main__":
    unittest.main()
