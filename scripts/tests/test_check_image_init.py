"""Unit tests for check-image-init.py (the Api and Realtime images start their host under tini).

Runs the script as a subprocess against Dockerfiles written to a temp directory, so every case goes through the one
production code path, plus one self-test against the repository's real Dockerfiles. Standard library only.
"""
import os
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-image-init.py")
_REPO = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))

_API_OK = """FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
RUN apt-get update && apt-get install -y --no-install-recommends \\
    clang zlib1g-dev && rm -rf /var/lib/apt/lists/*
ENTRYPOINT ["/usr/bin/tini", "--", "ignored-build-stage"]

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS final
# a comment
RUN apt-get update && apt-get install -y --no-install-recommends curl tini \\
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
ENTRYPOINT ["/usr/bin/tini", "--", "./Verbara.Platform.Api"]
"""

_RT_OK = """FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
RUN dotnet publish -o /app
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
RUN apt-get update && apt-get install -y --no-install-recommends curl tini && rm -rf /var/lib/apt/lists/*
ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "Verbara.Platform.Realtime.dll"]
"""

_RT = os.path.join("src", "Verbara.Platform.Realtime", "Dockerfile.realtime")


class CheckImageInitTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.root = self._tmp.name

    def tearDown(self):
        self._tmp.cleanup()

    def _write(self, rel, text):
        p = os.path.join(self.root, rel)
        os.makedirs(os.path.dirname(p) or self.root, exist_ok=True)
        with open(p, "w", encoding="utf-8") as fh:
            fh.write(text)

    def _run(self, root=None):
        r = subprocess.run([sys.executable, _SCRIPT, "--root", root or self.root],
                           capture_output=True, text=True, check=False)
        return r.returncode, r.stdout + r.stderr

    def _both(self, api=_API_OK, rt=_RT_OK):
        self._write("Dockerfile", api)
        self._write(_RT, rt)

    def test_main_ShouldPass_WhenBothImagesStartUnderTini(self):
        self._both()
        code, out = self._run()
        self.assertEqual(code, 0, out)
        self.assertIn("OK", out)

    def test_main_ShouldFail_WhenTheApiEntrypointIsTheBareBinary(self):
        self._both(api=_API_OK.replace('["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                                       '["./Verbara.Platform.Api"]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile: ENTRYPOINT", out)
        self.assertIn("139", out)

    def test_main_ShouldFail_WhenTheRealtimeEntrypointIsDotnet(self):
        self._both(rt=_RT_OK.replace('"/usr/bin/tini", "--", ', ""))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.realtime: ENTRYPOINT", out)

    def test_main_ShouldFail_WhenTheEntrypointIsShellForm(self):
        self._both(rt=_RT_OK.replace('ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "Verbara.Platform.Realtime.dll"]',
                                     "ENTRYPOINT /usr/bin/tini -- dotnet Verbara.Platform.Realtime.dll"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("exec (JSON) form", out)

    def test_main_ShouldFail_WhenNoCommandFollowsTheSeparator(self):
        self._both(api=_API_OK.replace('"--", "./Verbara.Platform.Api"]', '"--"]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldFail_WhenTheSeparatorIsMissing(self):
        self._both(api=_API_OK.replace('"--", ', ""))
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldFail_WhenTheInitIsNotUsrBinTini(self):
        # Three arguments and the separator in place: only the argv[0] clause can catch this.
        self._both(api=_API_OK.replace('["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                                       '["/sbin/tini", "--", "./Verbara.Platform.Api"]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("does not start the host under tini", out)

    def test_main_ShouldFail_WhenTheSecondArgumentIsNotTheSeparator(self):
        # Three arguments and tini first: only the argv[1] clause can catch this.
        self._both(api=_API_OK.replace('["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                                       '["/usr/bin/tini", "-s", "./Verbara.Platform.Api"]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("does not start the host under tini", out)

    def test_main_ShouldFail_WhenTiniIsOnlyInTheBuildStage(self):
        api = _API_OK.replace("curl tini", "curl").replace("clang zlib1g-dev", "clang zlib1g-dev tini")
        self._both(api=api)
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("installs the tini package", out)

    def test_main_ShouldFail_WhenTiniIsOnlyInTheBuildStageEntrypoint(self):
        # The build stage's tini ENTRYPOINT does not count; the final stage's own one is read.
        api = _API_OK.replace('ENTRYPOINT ["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                              'ENTRYPOINT ["./Verbara.Platform.Api"]')
        self._both(api=api)
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldReadTheLastEntrypoint_WhenTheFinalStageHasTwo(self):
        api = _API_OK + 'ENTRYPOINT ["./Verbara.Platform.Api"]\n'
        self._both(api=api)
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldFail_WhenTheFinalStageHasNoEntrypoint(self):
        self._both(rt=_RT_OK.replace('ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "Verbara.Platform.Realtime.dll"]\n', ""))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("no ENTRYPOINT", out)

    def test_main_ShouldNotCountAPackageNamedLikeTini_WhenItIsNotTini(self):
        self._both(api=_API_OK.replace("curl tini", "curl tini-static-not"))
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldExit2_WhenADockerfileIsMissing(self):
        self._write("Dockerfile", _API_OK)
        code, out = self._run()
        self.assertEqual(code, 2, out)

    def test_main_ShouldExit2_WhenADockerfileHasNoFrom(self):
        self._both(rt="RUN true\n")
        code, out = self._run()
        self.assertEqual(code, 2, out)

    def test_main_ShouldPass_OnTheRepositorysOwnDockerfiles(self):
        code, out = self._run(root=_REPO)
        self.assertEqual(code, 0, out)


if __name__ == "__main__":
    unittest.main()
