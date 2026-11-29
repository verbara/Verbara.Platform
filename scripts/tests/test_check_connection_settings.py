"""Unit tests for docker/check-connection-settings.sh (the stacks refuse a setting their connection strings cannot carry).

Runs the script with `sh` and, where it is installed, with busybox's (the stacks run it on redis:8-alpine, whose `sh` is
busybox), each time with a controlled environment. The characters it refuses are the ones measured to break the
strings (#681): inside Npgsql's double-quoted Database only a `"`; in a StackExchange.Redis `,password=` value a `,`
and a leading or trailing space or tab. Everything else must pass, so an operator's working value is never refused.
"""
import os
import shutil
import subprocess
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir, "docker", "check-connection-settings.sh"))


_SHELLS = [["sh"]] + ([["busybox", "sh"]] if shutil.which("busybox") else [])


class _Results:
    """The script's result under every shell; the same returncode and output are required from each."""

    def __init__(self, env):
        base = {"PATH": os.environ.get("PATH", "/usr/bin:/bin")}
        base.update(env)
        runs = [subprocess.run(shell + [_SCRIPT], env=base, capture_output=True, text=True, check=False)
                for shell in _SHELLS]
        first = runs[0]
        for shell, run in zip(_SHELLS, runs):
            if (run.returncode, run.stdout, run.stderr) != (first.returncode, first.stdout, first.stderr):
                raise AssertionError(f"{' '.join(shell)} disagrees with sh: {run!r} vs {first!r}")
        self.returncode, self.stdout, self.stderr = first.returncode, first.stdout, first.stderr


def _run(**env):
    return _Results(env)


class CheckConnectionSettingsTests(unittest.TestCase):
    def test_the_defaults_pass(self):
        r = _run(POSTGRES_DB="verbara", REDIS_PASSWORD="")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertEqual(r.stderr, "")

    def test_unset_settings_pass(self):
        r = _run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_database_names_the_quoted_string_carries_pass(self):
        for db in ["a;b", "a'b", "'ab", " ab", "ab ", "a b", "a=b;c=d", "a,b", "a$b", "a\\b"]:
            with self.subTest(db=db):
                r = _run(POSTGRES_DB=db)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_double_quote_in_the_database_is_refused(self):
        for db in ['a"b', '"ab', 'ab"']:
            with self.subTest(db=db):
                r = _run(POSTGRES_DB=db)
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(f"POSTGRES_DB '{db}' holds a \"", r.stderr)
                self.assertIn("choose a database name without \"", r.stderr)

    def test_redis_passwords_the_string_carries_pass(self):
        for pw in ["a=b", "a b", "a;b", "a'b", 'a"b', "a#b", "a\\b", "x=y=z"]:
            with self.subTest(pw=pw):
                r = _run(REDIS_PASSWORD=pw)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_comma_in_the_redis_password_is_refused_without_printing_it(self):
        r = _run(REDIS_PASSWORD="secret-part,abortConnect=false")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("REDIS_PASSWORD holds a comma", r.stderr)
        self.assertNotIn("secret-part", r.stdout + r.stderr)

    def test_edge_whitespace_in_the_redis_password_is_refused_without_printing_it(self):
        for pw in [" secret-part", "secret-part ", "\tsecret-part", "secret-part\t"]:
            with self.subTest(pw=repr(pw)):
                r = _run(REDIS_PASSWORD=pw)
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("REDIS_PASSWORD starts or ends with a space or tab", r.stderr)
                self.assertNotIn("secret-part", r.stdout + r.stderr)

    def test_every_refusal_is_reported_at_once(self):
        r = _run(POSTGRES_DB='a"b', REDIS_PASSWORD=" a,b")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertEqual(len(r.stderr.strip().splitlines()), 3, r.stderr)


if __name__ == "__main__":
    unittest.main()
