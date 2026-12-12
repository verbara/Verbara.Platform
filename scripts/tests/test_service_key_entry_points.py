"""Unit tests: every tracked script that starts a stack whose service key is a required variable supplies the key.

The demo compose file requires `${SERVICE_KEY:?...}`, and Compose interpolates the whole file on every command, so
each script that starts it exports a generated key before its first Compose call: `docker/demo/demo-reset.sh` and
the post-release smoke `docker/verbara-smoke-released.sh` (gating in release.yml); `scripts/load-test.sh` does the
same for `docker/docker-compose.loadtest.yml`. Each script runs bounded and
isolated: a copy in a temp directory, a stub `docker` first on PATH that records every call and fails the first
`up` (so the script ends before any health poll or HTTP call), and a stub `curl` that fails the test if it is ever
called. `scripts/quickstart-smb.sh`, which an operator runs on their own host, is read, never run: it must refuse an
empty SERVICE_KEY before any Compose call that reads the stack file.
"""
import json
import os
import re
import shutil
import subprocess
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_REPO = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))
_HEX64 = re.compile(r"^[0-9a-f]{64}$")

_DOCKER_STUB = """#!/usr/bin/env bash
# The call is recorded before anything can stop it. The smoke bounds its refused-start `docker run` with `timeout`,
# which sends TERM to this stub's whole process group when the bound runs out; a recorder still starting at that
# moment (a slow CPU) would die and the test would read no `run` call. Ignored, not trapped, so the recorder inherits
# it; a TERM that lands here is lost, and a bounded run then ends when its sleep does (the harness allows 30 s).
trap '' TERM
python3 - "$@" <<'PY'
import json, os, sys
with open(os.environ["STUB_LOG"], "a", encoding="utf-8") as fh:
    fh.write(json.dumps({"argv": sys.argv[1:], "service_key": os.environ.get("SERVICE_KEY")}) + "\\n")
PY
trap - TERM
if [ "${1:-}" = "run" ]; then
  if [ -n "${STUB_RUN_SLEEP:-}" ]; then
    # A start that is not refused: the container serves until something stops it. exec, so the smoke's timeout
    # signals the sleep itself and no orphan holds the command substitution's pipe open.
    printf '%s\\n' "Now listening on: http://[::]:5000"
    exec sleep "$STUB_RUN_SLEEP"
  fi
  # The smoke's refused-start cell: a released image that refuses an invalid WhatsApp:BaseUrl, unless a test says otherwise.
  printf '%s\\n' "${STUB_RUN_OUT-Verbara.Platform.Api refused to start: The configuration value 'WhatsApp:BaseUrl' is invalid.}"
  exit "${STUB_RUN_EXIT:-1}"
fi
if [ "${1:-}" = "compose" ]; then
  for a in "$@"; do
    if [ "$a" = "up" ]; then
      echo "stub: up fails on purpose" >&2
      exit 1
    fi
  done
fi
exit 0
"""

_CURL_STUB = """#!/usr/bin/env bash
echo "curl $*" >> "$CURL_MARKER"
exit 7
"""


class ServiceKeyEntryPointsTest(unittest.TestCase):
    def _sandbox(self):
        root = tempfile.mkdtemp(prefix="sri-entry-")
        self.addCleanup(shutil.rmtree, root, True)
        bin_dir = os.path.join(root, "bin")
        os.makedirs(bin_dir)
        for name, body in (("docker", _DOCKER_STUB), ("curl", _CURL_STUB)):
            path = os.path.join(bin_dir, name)
            with open(path, "w", encoding="utf-8") as fh:
                fh.write(body)
            os.chmod(path, 0o755)
        tree = os.path.join(root, "docker")
        os.makedirs(os.path.join(tree, "demo"))
        os.makedirs(os.path.join(tree, "smoke"))
        for rel in ("demo/demo-reset.sh", "demo/docker-compose.demo.yml", "verbara-smoke-released.sh",
                    "smoke/docker-compose.smoke-override.yml"):
            shutil.copy2(os.path.join(_REPO, "docker", rel), os.path.join(tree, rel))
        return root, bin_dir, tree

    def _run(self, script, args, env_demo, extra_env=None):
        root, bin_dir, tree = self._sandbox()
        with open(os.path.join(tree, "demo", ".env.demo"), "w", encoding="utf-8") as fh:
            fh.write(env_demo)
        log = os.path.join(root, "docker.log")
        marker = os.path.join(root, "curl.log")
        env = {k: v for k, v in os.environ.items() if k != "SERVICE_KEY"}
        env.update(PATH=bin_dir + os.pathsep + env.get("PATH", ""), STUB_LOG=log, CURL_MARKER=marker)
        env.update(extra_env or {})
        result = subprocess.run(["bash", os.path.join(tree, script), *args], env=env, capture_output=True,
                                text=True, timeout=30, cwd=root)
        calls = []
        if os.path.exists(log):
            with open(log, encoding="utf-8") as fh:
                calls = [json.loads(line) for line in fh if line.strip()]
        self.assertFalse(os.path.exists(marker), "the script must end before it makes any HTTP call")
        return result, calls

    def _assert_one_generated_key(self, result, calls):
        self.assertNotEqual(result.returncode, 0, "the stubbed `up` fails, so the script must exit non-zero")
        compose = [c for c in calls if c["argv"][:1] == ["compose"]]
        self.assertTrue(compose, f"the script made no Compose call: {result.stdout}{result.stderr}")
        keys = {c["service_key"] for c in compose}
        self.assertEqual(len(keys), 1, "every Compose call, the first included, sees one and the same key")
        key = keys.pop()
        self.assertIsNotNone(key, "the first Compose call already needs SERVICE_KEY")
        self.assertRegex(key, _HEX64, "a key generated with openssl rand -hex 32")
        self.assertTrue(any("up" in c["argv"] for c in compose), "the run reaches the stubbed `up`")

    def test_demo_reset_generates_the_key_when_it_is_absent(self):
        result, calls = self._run("demo/demo-reset.sh", [], "POSTGRES_PASSWORD=x\n")
        self._assert_one_generated_key(result, calls)

    def test_demo_reset_generates_the_key_when_the_env_file_leaves_it_empty(self):
        result, calls = self._run("demo/demo-reset.sh", [], "POSTGRES_PASSWORD=x\nSERVICE_KEY=\n")
        self._assert_one_generated_key(result, calls)

    def test_smoke_local_generates_the_key_when_it_is_absent(self):
        result, calls = self._run("verbara-smoke-released.sh", ["--local"], "POSTGRES_PASSWORD=x\n")
        self._assert_one_generated_key(result, calls)
        self.assertIn("down", calls[-1]["argv"], "the EXIT trap still tears the stack down, with the same key")

    def test_smoke_local_generates_the_key_when_the_env_file_leaves_it_empty(self):
        result, calls = self._run("verbara-smoke-released.sh", ["--local"], "POSTGRES_PASSWORD=x\nSERVICE_KEY=\n")
        self._assert_one_generated_key(result, calls)

    def test_load_test_fixture_generates_the_key_when_it_is_absent(self):
        # scripts/load-test.sh starts docker/docker-compose.loadtest.yml, which requires SERVICE_KEY as well.
        root, bin_dir, _tree = self._sandbox()
        os.makedirs(os.path.join(root, "scripts"))
        shutil.copy2(os.path.join(_REPO, "scripts", "load-test.sh"), os.path.join(root, "scripts", "load-test.sh"))
        shutil.copy2(os.path.join(_REPO, "docker", "docker-compose.loadtest.yml"),
                     os.path.join(root, "docker", "docker-compose.loadtest.yml"))
        log = os.path.join(root, "docker.log")
        marker = os.path.join(root, "curl.log")
        for empty in (False, True):
            with self.subTest(empty=empty):
                if os.path.exists(log):
                    os.remove(log)
                env = {k: v for k, v in os.environ.items() if k not in ("SERVICE_KEY", "LOADTEST_PROFILE")}
                if empty:
                    env["SERVICE_KEY"] = ""
                env.update(PATH=bin_dir + os.pathsep + env.get("PATH", ""), STUB_LOG=log, CURL_MARKER=marker)
                result = subprocess.run(["bash", os.path.join(root, "scripts", "load-test.sh")], env=env,
                                        capture_output=True, text=True, timeout=30, cwd=root)
                with open(log, encoding="utf-8") as fh:
                    calls = [json.loads(line) for line in fh if line.strip()]
                self.assertFalse(os.path.exists(marker), "the script must end before it makes any HTTP call")
                self._assert_one_generated_key(result, calls)
                self.assertIn("down", calls[-1]["argv"], "the EXIT trap tears the stack down, with the same key")

    @unittest.skipUnless(shutil.which("docker") and subprocess.run(
        ["docker", "compose", "version"], capture_output=True, check=False).returncode == 0,
        "docker compose is not available on this host")
    def test_the_smoke_file_set_resolves_with_a_key_and_refuses_without_one(self):
        args = ["docker", "compose", "-f", "docker/demo/docker-compose.demo.yml",
                "-f", "docker/smoke/docker-compose.smoke-override.yml", "--env-file", "docker/demo/.env.demo", "config"]
        env = {k: v for k, v in os.environ.items() if k != "SERVICE_KEY"}
        env["PLATFORM_API_IMAGE"] = "example.invalid/api@sha256:" + "0" * 64
        missing = subprocess.run(args, cwd=_REPO, env=env, capture_output=True, text=True, timeout=60)
        self.assertNotEqual(missing.returncode, 0)
        self.assertIn("SERVICE_KEY", missing.stderr)
        env["SERVICE_KEY"] = "0" * 64
        ok = subprocess.run(args, cwd=_REPO, env=env, capture_output=True, text=True, timeout=60)
        self.assertEqual(ok.returncode, 0, ok.stderr)


class QuickstartSmbRefusesAMissingKeyTest(unittest.TestCase):
    """quickstart-smb.sh probes and configures the operator's host, so it is read, never run."""

    def setUp(self):
        with open(os.path.join(_REPO, "scripts", "quickstart-smb.sh"), encoding="utf-8") as fh:
            self.lines = fh.read().splitlines()

    def _first(self, pattern):
        rx = re.compile(pattern)
        return next((i for i, line in enumerate(self.lines) if rx.search(line) and not line.lstrip().startswith("#")),
                    None)

    def test_service_key_stays_a_required_variable(self):
        decl = self._first(r"^REQUIRED_VARS=\(")
        self.assertIsNotNone(decl, "quickstart-smb.sh must keep its REQUIRED_VARS list")
        self.assertIn("SERVICE_KEY", self.lines[decl].split("(", 1)[1].split(")")[0].split())

    def test_an_empty_required_variable_fails_before_any_compose_call_that_reads_the_stack_file(self):
        empty_check = self._first(r'fail "\.env: \$var está vacío"')
        abort = self._first(r'if \[ "\$FATAL_COUNT" -gt 0 \]')
        first_stack_call = self._first(r'docker compose\b.*-f "\$COMPOSE_FILE"')
        self.assertIsNotNone(empty_check)
        self.assertIsNotNone(abort)
        self.assertIsNotNone(first_stack_call)
        self.assertLess(empty_check, abort)
        self.assertLess(abort, first_stack_call,
                        "the pre-flight abort must come before the first Compose call that reads the stack file")
        self.assertIn("exit 1", "\n".join(self.lines[abort:abort + 4]))


if __name__ == "__main__":
    unittest.main()
