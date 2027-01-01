"""Unit tests for reseed-rbac.sh: which CONNECTION_STRING reaches the command.

Runs a copy of the script in a temp directory, with a stub `dotnet` first on PATH that prints what it received.
Stdlib unittest only, so this runs in the `coverage-scripts` CI job.
"""
import os
import shutil
import subprocess
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "reseed-rbac.sh")
_STUB = '#!/usr/bin/env bash\necho "connection=${CONNECTION_STRING-unset}"\necho "other=${OTHER_SETTING-unset}"\necho "args=$*"\n'


class ReseedRbacScriptTests(unittest.TestCase):
    def _run(self, *args, dotenv=None, exported=None):
        with tempfile.TemporaryDirectory() as root:
            os.makedirs(os.path.join(root, "scripts"))
            os.makedirs(os.path.join(root, "bin"))
            script = shutil.copy(_SCRIPT, os.path.join(root, "scripts", "reseed-rbac.sh"))
            stub = os.path.join(root, "bin", "dotnet")
            with open(stub, "w", encoding="utf-8") as f:
                f.write(_STUB)
            os.chmod(stub, 0o755)
            if dotenv is not None:
                with open(os.path.join(root, ".env"), "w", encoding="utf-8") as f:
                    f.write(dotenv)
            env = {k: v for k, v in os.environ.items() if k not in ("CONNECTION_STRING", "OTHER_SETTING")}
            env["PATH"] = os.path.join(root, "bin") + os.pathsep + env["PATH"]
            if exported is not None:
                env["CONNECTION_STRING"] = exported
            return subprocess.run(["bash", script, *args], env=env, capture_output=True, text=True, check=False)

    def test_exported_value_is_kept_when_dotenv_has_another(self):
        for prefix in ("", "export "):
            with self.subTest(prefix=prefix):
                run = self._run("--all", dotenv=f"{prefix}CONNECTION_STRING='Host=from-dotenv'\n", exported="Host=from-shell")
                self.assertEqual(run.returncode, 0, run.stderr)
                self.assertIn("connection=Host=from-shell\n", run.stdout)

    def test_dotenv_value_reaches_the_command_with_and_without_export(self):
        for prefix in ("", "export "):
            with self.subTest(prefix=prefix):
                run = self._run("--all", dotenv=f"{prefix}CONNECTION_STRING='Host=from-dotenv'\n")
                self.assertEqual(run.returncode, 0, run.stderr)
                self.assertIn("connection=Host=from-dotenv\n", run.stdout)

    def test_other_dotenv_settings_do_not_reach_the_build(self):
        # `dotnet run` builds first, and MSBuild reads environment variables as properties.
        run = self._run("--all", dotenv="CONNECTION_STRING='Host=from-dotenv'\nOTHER_SETTING=1\n")
        self.assertIn("other=unset\n", run.stdout)

    def test_no_connection_string_is_refused_before_the_command_runs(self):
        run = self._run("--all", dotenv="OTHER_SETTING=1\n")
        self.assertEqual(run.returncode, 1)
        self.assertIn("CONNECTION_STRING env var required", run.stderr)
        self.assertEqual(run.stdout, "")

    def test_arguments_are_passed_on_when_the_connection_is_an_argument(self):
        run = self._run("--tenants", "a,b", "--apply", "--connection", "Host=from-argument")
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertIn("args=run --project tools/RbacReseed -- --tenants a,b --apply --connection Host=from-argument\n", run.stdout)


if __name__ == "__main__":
    unittest.main()
