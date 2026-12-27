"""Unit tests for check-compose-object-store.py: each rule fails on a stack that breaks it, and the repository passes.

Stacks are rendered by the real `docker compose config`, which needs no daemon.
"""
import os
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))
_SCRIPT = os.path.join(_ROOT, "scripts", "check-compose-object-store.py")
_START = os.path.join(_ROOT, "docker", "start-object-store.sh")
_IMAGE = "example/store:1.0@sha256:" + "a" * 64

_INLINE = """\
services:
  platform-api:
    image: example/api:1
    volumes:
      - mediadata:/app/media
    environment:
      S3_BUCKET: ${S3_BUCKET:-}
      S3_ENDPOINT: ${S3_ENDPOINT:-http://minio:9000}
      S3_FORCE_PATH_STYLE: ${S3_FORCE_PATH_STYLE:-true}
      AWS_ACCESS_KEY_ID: ${S3_ACCESS_KEY:-${MINIO_ROOT_USER:-minioadmin}}
      AWS_SECRET_ACCESS_KEY: ${S3_SECRET_KEY:-${MINIO_ROOT_PASSWORD:-}}
  minio:
    image: IMAGE
    entrypoint: ["/bin/sh", "/usr/local/bin/start-object-store.sh"]
    command: server /data --console-address ":9001"
    environment:
      MINIO_ROOT_USER: ${MINIO_ROOT_USER:-minioadmin}
      MINIO_ROOT_PASSWORD: ${MINIO_ROOT_PASSWORD:-}
      S3_BUCKET: ${S3_BUCKET:-media}
    volumes:
      - storedata:/data
      - ./start-object-store.sh:/usr/local/bin/start-object-store.sh:ro
    ports:
      - "${MINIO_BIND_ADDRESS:-127.0.0.1}:9000:9000"
    profiles: [s3]
volumes:
  storedata:
  mediadata:
""".replace("IMAGE", _IMAGE)
_INLINE_EXAMPLE = """\
# S3_BUCKET=media
# MINIO_ROOT_PASSWORD=
# MINIO_ROOT_USER=minioadmin
"""

_API_ENV = _INLINE[_INLINE.index("    environment:\n"):_INLINE.index("  minio:\n")]
_FROM_FILE = _INLINE.replace(_API_ENV, "    env_file: [.env.demo]\n", 1)
_FROM_FILE_EXAMPLE = """\
# S3_BUCKET=media
# S3_ENDPOINT=http://minio:9000
# S3_FORCE_PATH_STYLE=true
# AWS_ACCESS_KEY_ID=minioadmin
# AWS_SECRET_ACCESS_KEY=
"""


def _run(root):
    return subprocess.run([sys.executable, _SCRIPT, "--root", root], capture_output=True, text=True, check=False)


class ObjectStoreGuard(unittest.TestCase):
    def check(self, compose, example, extra_files=None, stack="demo"):
        with tempfile.TemporaryDirectory() as root:
            os.makedirs(os.path.join(root, "docker"))
            with open(_START, encoding="utf-8") as fh:
                start = fh.read()
            files = {f"docker-compose.{stack}.yml": compose, f".env.{stack}.example": example,
                     "start-object-store.sh": start, **(extra_files or {})}
            for name, text in files.items():
                with open(os.path.join(root, "docker", name), "w", encoding="utf-8") as fh:
                    fh.write(text)
            subprocess.run(["git", "init", "-q", root], check=True)
            subprocess.run(["git", "-C", root, "add", "-f", f"docker/docker-compose.{stack}.yml"], check=True)
            return _run(root)

    def assert_fails(self, result, *parts):
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        for part in parts:
            self.assertIn(part, result.stdout)

    def broken(self, old, new, *parts, compose=_INLINE, example=_INLINE_EXAMPLE):
        self.assertIn(old, compose)
        self.assert_fails(self.check(compose.replace(old, new), example), *parts)

    def test_repository_tree_passes(self):
        r = _run(_ROOT)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("3 stack(s)", r.stdout)

    def test_good_stacks_pass(self):
        for compose, example in ((_INLINE, _INLINE_EXAMPLE), (_FROM_FILE, _FROM_FILE_EXAMPLE)):
            r = self.check(compose, example)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_operators_own_env_file_is_not_read(self):
        r = self.check(_FROM_FILE, _FROM_FILE_EXAMPLE, {".env.demo": "S3_BUCKET=mine\n", ".env": "MINIO_ROOT_USER=me\n"})
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_fails_when_the_api_misses_a_setting(self):
        for key in ("S3_BUCKET", "S3_ENDPOINT", "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY"):
            with self.subTest(key=key):
                line = next(ln for ln in _API_ENV.splitlines(True) if ln.strip().startswith(key + ":"))
                self.broken(line, "", f"platform-api has {key} ''")

    def test_fails_when_the_api_reads_another_store_name(self):
        self.broken("http://minio:9000", "http://store:9000", "S3_ENDPOINT 'http://store:9000'")

    def test_fails_when_the_example_does_not_list_a_credential(self):
        for key in ("AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY"):
            with self.subTest(key=key):
                example = "".join(ln for ln in _FROM_FILE_EXAMPLE.splitlines(True) if key not in ln)
                self.assert_fails(self.check(_FROM_FILE, example), f"does not list {key}")
        example = _INLINE_EXAMPLE.replace("# MINIO_ROOT_PASSWORD=\n", "")
        self.assert_fails(self.check(_INLINE, example), "does not list MINIO_ROOT_PASSWORD")

    def test_fails_when_the_example_ships_s3_on(self):
        example = _FROM_FILE_EXAMPLE.replace("# S3_BUCKET=media", "# S3_BUCKET=media\nS3_BUCKET=media")
        self.assert_fails(self.check(_FROM_FILE, example), "has S3_BUCKET 'media' as shipped")

    def test_fails_when_the_example_suggests_another_bucket(self):
        example = _INLINE_EXAMPLE.replace("S3_BUCKET=media", "S3_BUCKET=recordings")
        self.assert_fails(self.check(_INLINE, example), "suggests S3_BUCKET 'recordings'", "creates 'media'")

    def test_fails_on_a_shipped_password(self):
        self.broken("MINIO_ROOT_PASSWORD: ${MINIO_ROOT_PASSWORD:-}", "MINIO_ROOT_PASSWORD: ${MINIO_ROOT_PASSWORD:-minioadmin}",
                    "has a root password as shipped")

    def test_fails_on_an_unpinned_image(self):
        for image in ("minio/minio", "minio/minio:latest", _IMAGE.split("@")[0], "example/store@sha256:" + "a" * 64):
            with self.subTest(image=image):
                self.broken(_IMAGE, image, "pin it by tag and digest")

    def test_fails_on_a_port_open_to_every_interface(self):
        self.broken("${MINIO_BIND_ADDRESS:-127.0.0.1}:9000:9000", "9000:9000", "publishes port 9000 on every interface")
        self.broken("${MINIO_BIND_ADDRESS:-127.0.0.1}", "0.0.0.0", "publishes port 9000 on 0.0.0.0")

    def test_fails_when_the_store_has_no_profile(self):
        self.broken("    profiles: [s3]\n", "", "starts without a profile")

    def test_fails_when_the_store_does_not_start_through_the_script(self):
        entrypoint = '    entrypoint: ["/bin/sh", "/usr/local/bin/start-object-store.sh"]\n'
        for new in ("", '    entrypoint: ["docker-entrypoint.sh"]\n'):
            with self.subTest(entrypoint=new):
                self.broken(entrypoint, new, "has entrypoint")

    def test_fails_when_the_start_script_is_not_mounted(self):
        mount = "      - ./start-object-store.sh:/usr/local/bin/start-object-store.sh:ro\n"
        self.broken(mount, "", "mounts ''")
        self.broken(mount, mount.replace("./start", "./other"), "other-object-store.sh' at")

    def test_fails_when_the_bucket_is_not_created(self):
        with open(_START, encoding="utf-8") as fh:
            start = fh.read()
        make = 'mkdir -p "$2/$bucket"\n'
        self.assertIn(make, start)
        for new in ("", 'mkdir -p "$2/other"\n', make + "exit 1\n"):
            with self.subTest(script=new):
                r = self.check(_INLINE, _INLINE_EXAMPLE, {"start-object-store.sh": start.replace(make, new)})
                self.assert_fails(r, "does not create its bucket")
        self.broken("    command: server /data --console-address \":9001\"\n", "", "does not create its bucket")
        self.broken("      S3_BUCKET: ${S3_BUCKET:-media}\n", "", "does not create its bucket")

    def test_fails_when_the_data_volume_is_missing(self):
        self.broken("      - storedata:/data\n", "", "keeps no named volume")
        self.broken("storedata:/data", "storedata:/elsewhere", "keeps no named volume")
        self.broken("      - storedata:/data\n", "      - /data\n", "keeps no named volume")
        self.broken("      - storedata:/data\n", "      - ./data:/data\n", "keeps no named volume")

    def test_fails_when_recreating_the_api_would_lose_media_files(self):
        mount = "      - mediadata:/app/media\n"
        for new in ("      - mediadata:/elsewhere\n", "      - /app/media\n", "      - ./media:/app/media\n",
                    "      - mediadata:/app/media:ro\n", "      - {type: tmpfs, target: /app/media}\n"):
            with self.subTest(volume=new):
                self.broken(mount, new, "platform-api keeps no named volume at /app/media")
        self.broken("    volumes:\n" + mount, "", "platform-api keeps no named volume at /app/media")

    def test_only_the_full_stack_may_keep_media_files_in_the_container(self):
        compose = _INLINE.replace("    volumes:\n      - mediadata:/app/media\n", "")
        r = self.check(compose, _INLINE_EXAMPLE, stack="full")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        for stack in ("production", "reference-smb"):
            with self.subTest(stack=stack):
                self.assert_fails(self.check(compose, _INLINE_EXAMPLE, stack=stack), "at /app/media")

    def test_fails_when_path_style_is_off(self):
        self.broken("S3_FORCE_PATH_STYLE:-true", "S3_FORCE_PATH_STYLE:-false", "S3_FORCE_PATH_STYLE 'false'")
        example = _FROM_FILE_EXAMPLE.replace("PATH_STYLE=true", "PATH_STYLE=False")
        self.assert_fails(self.check(_FROM_FILE, example), "S3_FORCE_PATH_STYLE 'false'")

    def test_a_required_password_that_stops_the_stack_without_the_store_is_an_error(self):
        compose = _INLINE.replace("MINIO_ROOT_PASSWORD: ${MINIO_ROOT_PASSWORD:-}",
                                  "MINIO_ROOT_PASSWORD: ${MINIO_ROOT_PASSWORD:?set it}")
        r = self.check(compose, "")
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("MINIO_ROOT_PASSWORD", r.stderr)

    def test_no_store_at_all_is_an_error(self):
        r = self.check("services:\n  platform-api:\n    image: example/api:1\n", "")
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("nothing was checked", r.stderr)


if __name__ == "__main__":
    unittest.main()
