"""Unit tests: the post-release smoke's refused-start cell (hosts-refused-start-exit-cleanly).

`docker/verbara-smoke-released.sh` runs the pinned api image on its own with an invalid `WhatsApp:BaseUrl` before the
stack starts, and passes only an exit code of 1 with a log that names the key and holds no `Unhandled exception`.
Each case runs the script in `--local` mode inside the sandbox of `test_service_key_entry_points` (a stub `docker`
that records every call and fails the first `up`), with the stub's `docker run` set to the exit code and log under
test. A cell that passes lets the run reach the stubbed `up`; a cell that fails ends the run with exit 1 before it.
"""
import unittest

import test_service_key_entry_points as harness

_REFUSAL = "Verbara.Platform.Api refused to start: The configuration value 'WhatsApp:BaseUrl' is invalid."
_CONTAINER = "verbara-smoke-refused-start"


class SmokeRefusedStartTest(unittest.TestCase):
    # The sandbox and runner only, not the key tests, which run in their own module.
    _sandbox = harness.ServiceKeyEntryPointsTest._sandbox
    _run = harness.ServiceKeyEntryPointsTest._run

    def _smoke(self, run_exit, run_out, extra_env=None):
        env = {"STUB_RUN_EXIT": str(run_exit), "STUB_RUN_OUT": run_out}
        env.update(extra_env or {})
        result, calls = self._run("verbara-smoke-released.sh", ["--local"], "POSTGRES_PASSWORD=x\n", env)
        runs = [c for c in calls if c["argv"][:1] == ["run"]]
        self.assertEqual(len(runs), 1, f"one refused-start run: {result.stdout}{result.stderr}")
        argv = runs[0]["argv"]
        self.assertIn("WhatsApp__BaseUrl=http://remote-host", argv)
        self.assertIn("ASPNETCORE_ENVIRONMENT=Production", argv)
        self.assertIn(_CONTAINER, argv, "the run is named, so the teardown can remove it")
        reached_up = any(c["argv"][:1] == ["compose"] and "up" in c["argv"] for c in calls)
        return result, calls, reached_up

    def test_cell_passes_when_the_image_refuses_with_exit_one_naming_the_key(self):
        result, _calls, reached_up = self._smoke(1, _REFUSAL)
        self.assertTrue(reached_up, f"a refused start passes the cell: {result.stderr}")
        self.assertIn("Refused start OK", result.stdout)

    def test_cell_fails_when_the_image_ends_by_a_signal(self):
        for code in (139, 134):
            result, calls, reached_up = self._smoke(code, "Unhandled exception. " + _REFUSAL)
            self.assertEqual(result.returncode, 1, result.stderr)
            self.assertFalse(reached_up, "the run ends at the cell")
            self.assertIn(f"exited with {code} on a refused start", result.stderr)
            self.assertIn("down", calls[-1]["argv"], "the EXIT trap still tears the stack down")

    def _assert_container_removed(self, calls):
        run_at = next(i for i, c in enumerate(calls) if c["argv"][:1] == ["run"])
        removals = [i for i, c in enumerate(calls) if c["argv"] == ["rm", "-f", _CONTAINER]]
        self.assertTrue(removals and removals[-1] > run_at,
                        f"the teardown removes the named refused-start container after its run: {calls}")

    def test_cell_fails_when_the_image_does_not_refuse(self):
        result, calls, reached_up = self._smoke(0, "Now listening on: http://[::]:5000")
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertFalse(reached_up)
        self.assertIn("exited with 0 on a refused start", result.stderr)
        self._assert_container_removed(calls)

    def test_cell_fails_and_removes_the_container_when_the_run_reaches_its_bound(self):
        # A start that is not refused and never exits: the stub serves for 10 s; the bound is 1 s.
        result, calls, reached_up = self._smoke(0, "", {"STUB_RUN_SLEEP": "10", "REFUSED_START_TIMEOUT_SECONDS": "1"})
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertFalse(reached_up, "compose up never runs")
        self.assertIn("did not exit within 1s on a refused start", result.stderr)
        self._assert_container_removed(calls)

    def test_cell_fails_when_the_log_does_not_name_the_key(self):
        result, _calls, reached_up = self._smoke(1, "Verbara.Platform.Api refused to start: something else")
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertFalse(reached_up)
        self.assertIn("does not name WhatsApp:BaseUrl", result.stderr)

    def test_cell_fails_when_exit_one_comes_with_an_unhandled_exception(self):
        result, _calls, reached_up = self._smoke(1, "Unhandled exception. " + _REFUSAL)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertFalse(reached_up)
        self.assertIn("logged an unhandled exception", result.stderr)


if __name__ == "__main__":
    unittest.main()
