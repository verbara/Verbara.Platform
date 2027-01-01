"""Tests for docker/verbara-quickstart.sh (the verified docker-compose deploy helper).

Each case copies the script and its template into a temp directory and runs it against local fixtures: a release
ledger and a key served through file:// URLs (VERBARA_DIGESTS_URL, VERBARA_COSIGN_KEY_URL), and stub `cosign` and
`docker` programs first on PATH. The cosign stub checks that it was handed the fixture key, answers like
`cosign verify` (a JSON list carrying critical.image.docker-manifest-digest) and logs every reference it verified,
so the whole path runs in CI without network or registry. Stdlib unittest only; needs sh, curl and jq.
"""
import json
import os
import re
import shutil
import stat
import subprocess
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))
_SCRIPT = os.path.join(_ROOT, "docker", "verbara-quickstart.sh")
_TEMPLATE = os.path.join(_ROOT, "docker", "docker-compose.verified.yml")

_VERSION = "v2.44.0"
_API = "sha256:" + "a" * 64
_RT = "sha256:" + "b" * 64
_WEB = "sha256:" + "c" * 64
_WEB_OTHER = "sha256:" + "d" * 64
_OLD_API = "sha256:" + "e" * 64
_REPO = "ghcr.io/verbara/platform"

_KEY = "-----BEGIN PUBLIC KEY-----\nMFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEfixturefixturefixture\n-----END PUBLIC KEY-----\n"

# Answers like `cosign verify --key K --insecure-ignore-tlog REF`: refuses a key other than the fixture's, refuses a
# reference listed in STUB_UNSIGNED, resolves a tag through STUB_TAGS ("<ref> <digest>" lines), and prints the
# verified digest the way cosign does. Every call is appended to STUB_LOG.
_COSIGN_STUB = r"""#!/bin/sh
echo "$*" >> "$STUB_LOG"
[ "$1" = "verify" ] || exit 64
key=""
ref=""
while [ $# -gt 0 ]; do
  case "$1" in
    --key) key="$2"; shift 2 ;;
    --*) shift ;;
    *) ref="$1"; shift ;;
  esac
done
cmp -s "$key" "$STUB_KEY" || { echo "stub cosign: wrong key '$key'" >&2; exit 1; }
if [ -n "$STUB_UNSIGNED" ] && printf '%s\n' "$STUB_UNSIGNED" | grep -qxF "$ref"; then
  echo "Error: no matching signatures" >&2
  exit 1
fi
case "$ref" in
  *@sha256:*) digest="${ref#*@}" ;;
  *) digest="$(awk -v r="$ref" '$1 == r { print $2 }' "$STUB_TAGS")" ;;
esac
[ -n "$digest" ] || { echo "Error: MANIFEST_UNKNOWN $ref" >&2; exit 1; }
echo "Verification for $ref --" >&2
printf '[{"critical":{"identity":{"docker-reference":"%s"},"image":{"docker-manifest-digest":"%s"},"type":"cosign container image signature"},"optional":{}}]\n' "${ref%@*}" "$digest"
"""

# The script never runs docker itself (it prints the compose commands); any call fails the case.
_DOCKER_STUB = """#!/bin/sh
echo "docker $*" >> "$STUB_LOG"
exit 1
"""


def _entry(image, version, digest):
    return {"platform_version": version, "image_ref": f"{_REPO}/{image}:{version}",
            "manifest_list_digest": digest, "released_at": "2026-12-09T12:51:53Z"}


def _ledger(entries=None):
    if entries is None:
        # Realtime first on purpose: picking the first entry of the version would pin the realtime digest as the Api.
        entries = [_entry("realtime", _VERSION, _RT), _entry("api", _VERSION, _API),
                   _entry("api", "v2.43.0", _OLD_API)]
    return json.dumps({"$schema": "https://verbara.io/schemas/authorized-digests-v1.json", "current": entries,
                       "deprecated": []})


def _default_web_version():
    with open(_SCRIPT, encoding="utf-8") as fh:
        m = re.search(r'^WEB_VERSION_DEFAULT="([^"]+)"$', fh.read(), re.MULTILINE)
    assert m, "WEB_VERSION_DEFAULT not found in verbara-quickstart.sh"
    return m.group(1)


class _Fixture(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.dir = self._tmp.name
        self.docker_dir = os.path.join(self.dir, "docker")
        os.makedirs(self.docker_dir)
        shutil.copy(_SCRIPT, self.docker_dir)
        shutil.copy(_TEMPLATE, self.docker_dir)
        self.bin = os.path.join(self.dir, "bin")
        os.makedirs(self.bin)
        self._exe("cosign", _COSIGN_STUB)
        self._exe("docker", _DOCKER_STUB)
        self.key = self._write("key.pub", _KEY)
        self.log = os.path.join(self.dir, "calls.log")
        self.web_version = _default_web_version()
        self.tags = {f"{_REPO}/web:{self.web_version}": _WEB}

    def _write(self, name, text):
        p = os.path.join(self.dir, name)
        with open(p, "w", encoding="utf-8") as fh:
            fh.write(text)
        return p

    def _exe(self, name, text):
        p = os.path.join(self.bin, name)
        with open(p, "w", encoding="utf-8") as fh:
            fh.write(text)
        os.chmod(p, os.stat(p).st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)

    def run_quickstart(self, *args, ledger=None, unsigned=(), key_url=None, ledger_url=None):
        ledger_path = self._write("authorized-digests.json", _ledger() if ledger is None else ledger)
        tags = self._write("tags.txt", "".join(f"{r} {d}\n" for r, d in self.tags.items()))
        env = dict(os.environ)
        env.update({
            "PATH": self.bin + os.pathsep + env.get("PATH", ""),
            "VERBARA_DIGESTS_URL": ledger_url or "file://" + ledger_path,
            "VERBARA_COSIGN_KEY_URL": key_url or "file://" + self.key,
            "STUB_KEY": self.key, "STUB_TAGS": tags, "STUB_LOG": self.log,
            "STUB_UNSIGNED": "\n".join(unsigned),
        })
        return subprocess.run(["sh", os.path.join(self.docker_dir, "verbara-quickstart.sh"), *args],
                              capture_output=True, text=True, check=False, env=env, cwd=self.dir)

    def generated(self, version=_VERSION):
        p = os.path.join(self.docker_dir, f"docker-compose.verified.{version}.yml")
        if not os.path.exists(p):
            return None
        with open(p, encoding="utf-8") as fh:
            return fh.read()

    def verified_refs(self):
        if not os.path.exists(self.log):
            return []
        with open(self.log, encoding="utf-8") as fh:
            return [line.split()[-1] for line in fh if line.startswith("verify ")]


class PinTests(_Fixture):
    def test_quickstart_ShouldPinApiAndWebByVerifiedDigest_WhenTheLedgerListsTheVersion(self):
        r = self.run_quickstart(_VERSION)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        out = self.generated()
        self.assertIsNotNone(out)
        self.assertIn(f"image: {_REPO}/api@{_API}", out)
        self.assertIn(f"IMAGE_DIGEST: {_API}", out)
        self.assertIn(f"image: {_REPO}/web@{_WEB}", out)
        live = [line for line in out.splitlines() if not line.lstrip().startswith("#")]
        self.assertFalse([line for line in live if "REPLACE_WITH" in line])

    def test_quickstart_ShouldPinTheApiEntry_WhenTheRealtimeEntryComesFirst(self):
        r = self.run_quickstart(_VERSION)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn(_RT, self.generated())

    def test_quickstart_ShouldVerifyApiRealtimeAndWebByDigest_WhenItResolvesThem(self):
        r = self.run_quickstart(_VERSION)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        refs = self.verified_refs()
        for ref in (f"{_REPO}/api@{_API}", f"{_REPO}/realtime@{_RT}", f"{_REPO}/web@{_WEB}"):
            self.assertIn(ref, refs)
        for digest in (_API, _RT, _WEB):
            self.assertIn(digest, r.stdout)

    def test_quickstart_ShouldNotRunDocker_WhenItGeneratesTheFile(self):
        r = self.run_quickstart(_VERSION)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        with open(self.log, encoding="utf-8") as fh:
            self.assertNotIn("docker ", fh.read())


class SettingsTests(_Fixture):
    """The settings compose refuses to start the verified stack without reach the operator: in the generated file, and
    by name in the printed next steps (the-verified-stack-starts-as-shipped)."""

    def test_quickstart_ShouldKeepTheRequiredVariables_WhenItGeneratesTheFile(self):
        r = self.run_quickstart(_VERSION)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        live = [line.strip() for line in self.generated().splitlines() if not line.lstrip().startswith("#")]
        for start in ("Services__ServiceKey: ${SERVICE_KEY:?", "CORS_ORIGINS: ${CORS_ORIGINS:?",
                      # No colon: an empty host means no telephony, an absent line stops compose.
                      "Asterisk__Ami__Hostname: ${ASTERISK_AMI_HOSTNAME?",
                      "Asterisk__Ami__Username: ${ASTERISK_AMI_USERNAME:-}",
                      "Asterisk__Ami__Password: ${ASTERISK_AMI_PASSWORD:-}"):
            self.assertEqual(len([line for line in live if line.startswith(start)]), 1, start)

    def test_quickstart_ShouldNameEveryVariableComposeRequires_WhenItPrintsTheNextSteps(self):
        r = self.run_quickstart(_VERSION)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        steps = r.stdout.partition("Next steps:")[2]
        required = set(re.findall(r"\$\{([A-Z_]+):?\?", self.generated()))
        self.assertGreaterEqual(required, {"SERVICE_KEY", "CORS_ORIGINS", "ASTERISK_AMI_HOSTNAME"})
        for name in required:
            self.assertIn(name, steps)
        self.assertIn("empty for no telephony", steps)


class WebVersionTests(_Fixture):
    def test_quickstart_ShouldUseTheDefaultWebVersion_WhenNoSecondArgumentIsGiven(self):
        r = self.run_quickstart(_VERSION)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn(f"{_REPO}/web:{self.web_version}", self.verified_refs())
        self.assertNotIn(f"{_REPO}/web:{_VERSION}", self.verified_refs())

    def test_quickstart_ShouldUseTheGivenWebVersion_WhenASecondArgumentIsGiven(self):
        self.tags[f"{_REPO}/web:v3.99.0-web"] = _WEB_OTHER
        r = self.run_quickstart(_VERSION, "v3.99.0-web")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn(f"image: {_REPO}/web@{_WEB_OTHER}", self.generated())

    def test_quickstart_ShouldRefuse_WhenTheWebVersionIsNotAWebReleaseTag(self):
        r = self.run_quickstart(_VERSION, _VERSION)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("-web", r.stderr)
        self.assertIsNone(self.generated())

    def test_quickstart_ShouldRefuse_WhenThePlatformVersionIsAWebTag(self):
        r = self.run_quickstart(self.web_version)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)


class RefusalTests(_Fixture):
    def test_quickstart_ShouldFailWithoutAFile_WhenTheApiSignatureDoesNotVerify(self):
        r = self.run_quickstart(_VERSION, unsigned=(f"{_REPO}/api@{_API}",))
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIsNone(self.generated())

    def test_quickstart_ShouldFailWithoutAFile_WhenTheRealtimeSignatureDoesNotVerify(self):
        r = self.run_quickstart(_VERSION, unsigned=(f"{_REPO}/realtime@{_RT}",))
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIsNone(self.generated())

    def test_quickstart_ShouldFailWithoutAFile_WhenTheWebSignatureDoesNotVerify(self):
        r = self.run_quickstart(_VERSION, unsigned=(f"{_REPO}/web:{self.web_version}",))
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIsNone(self.generated())

    def test_quickstart_ShouldFailWithoutAFile_WhenTheWebTagDoesNotExist(self):
        self.tags.clear()
        r = self.run_quickstart(_VERSION)
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIsNone(self.generated())

    def test_quickstart_ShouldFailNamingTheImage_WhenTheLedgerHasNoApiEntryForTheVersion(self):
        r = self.run_quickstart(_VERSION, ledger=_ledger([_entry("realtime", _VERSION, _RT)]))
        self.assertEqual(r.returncode, 4, r.stdout + r.stderr)
        self.assertIn(f"{_REPO}/api:{_VERSION}", r.stderr)
        self.assertIsNone(self.generated())

    def test_quickstart_ShouldFail_WhenTheLedgerListsTwoApiDigestsForTheVersion(self):
        entries = [_entry("api", _VERSION, _API), _entry("api", _VERSION, _OLD_API), _entry("realtime", _VERSION, _RT)]
        r = self.run_quickstart(_VERSION, ledger=_ledger(entries))
        self.assertEqual(r.returncode, 4, r.stdout + r.stderr)
        self.assertIsNone(self.generated())

    def test_quickstart_ShouldFail_WhenTheLedgerCannotBeFetched(self):
        r = self.run_quickstart(_VERSION, ledger_url="file://" + os.path.join(self.dir, "missing.json"))
        self.assertEqual(r.returncode, 5, r.stdout + r.stderr)
        self.assertIsNone(self.generated())

    def test_quickstart_ShouldFail_WhenTheKeyIsNotAPublicKey(self):
        page = self._write("404.html", "<html><body>404 Not Found</body></html>\n")
        r = self.run_quickstart(_VERSION, key_url="file://" + page)
        self.assertEqual(r.returncode, 5, r.stdout + r.stderr)
        self.assertIsNone(self.generated())


class LiveSourceTests(unittest.TestCase):
    """Without overrides the script reads the sources that answer today (both measured 200 on 2026-12-10); the
    verbara.io ledger path and the /.well-known key path answer 404."""

    def test_quickstart_ShouldReadTheLiveLedgerAndKey_WhenNoOverrideIsSet(self):
        with open(_SCRIPT, encoding="utf-8") as fh:
            text = fh.read()
        self.assertIn("https://raw.githubusercontent.com/verbara/verbara-website/main/data/authorized-digests.json", text)
        self.assertIn("https://verbara.io/keys/cosign.pub", text)
        self.assertNotIn("verbara.io/data/authorized-digests.json", text)
        self.assertNotIn(".well-known/cosign.pub", text)


if __name__ == "__main__":
    unittest.main()
