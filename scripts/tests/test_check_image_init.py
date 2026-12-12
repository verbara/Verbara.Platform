"""Unit tests for check-image-init.py (the Api, Realtime, Mail and Renderer images start their host under tini).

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

_MAIL_OK = """FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
RUN dotnet publish -o /app
FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update && apt-get install -y --no-install-recommends curl tini && rm -rf /var/lib/apt/lists/*
ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "Verbara.Platform.Mail.dll"]
"""

_RENDERER_OK = _MAIL_OK.replace("Verbara.Platform.Mail.dll", "Verbara.Platform.Renderer.dll")

_RT = os.path.join("src", "Verbara.Platform.Realtime", "Dockerfile.realtime")
_MAIL = os.path.join("src", "Verbara.Platform.Mail", "Dockerfile.mail")
_RENDERER = os.path.join("src", "Verbara.Platform.Renderer", "Dockerfile.renderer")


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

    def _all_four(self, api=_API_OK, rt=_RT_OK, mail=_MAIL_OK, renderer=_RENDERER_OK):
        """Writes all four images, each passing unless overridden."""
        self._write("Dockerfile", api)
        self._write(_RT, rt)
        self._write(_MAIL, mail)
        self._write(_RENDERER, renderer)

    def test_main_ShouldPass_WhenAllFourImagesStartUnderTini(self):
        self._all_four()
        code, out = self._run()
        self.assertEqual(code, 0, out)
        self.assertIn("OK (4 images", out)

    def test_main_ShouldFail_WhenTheMailEntrypointIsDotnet(self):
        self._all_four(mail=_MAIL_OK.replace('"/usr/bin/tini", "--", ', ""))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.mail: ENTRYPOINT", out)
        self.assertNotIn("Dockerfile.renderer", out)

    def test_main_ShouldFail_WhenTheRendererEntrypointIsDotnet(self):
        self._all_four(renderer=_RENDERER_OK.replace('"/usr/bin/tini", "--", ', ""))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.renderer: ENTRYPOINT", out)
        self.assertNotIn("Dockerfile.mail", out)

    def test_main_ShouldFail_WhenTheMailImageDoesNotInstallTini(self):
        self._all_four(mail=_MAIL_OK.replace("curl tini", "curl"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.mail: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldFail_WhenTheRendererImageDoesNotInstallTini(self):
        self._all_four(renderer=_RENDERER_OK.replace("curl tini", "curl"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.renderer: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldExit2_WhenTheRendererDockerfileIsMissing(self):
        self._write("Dockerfile", _API_OK)
        self._write(_RT, _RT_OK)
        self._write(_MAIL, _MAIL_OK)
        code, out = self._run()
        self.assertEqual(code, 2, out)
        self.assertIn("Dockerfile.renderer", out)

    def test_main_ShouldFail_WhenTheEntrypointIsJsonButNotAList(self):
        # Valid JSON, not an array: only the list clause names it as not exec form.
        self._all_four(api=_API_OK.replace('ENTRYPOINT ["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                                       'ENTRYPOINT "/usr/bin/tini -- ./Verbara.Platform.Api"'))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("exec (JSON) form", out)

    def test_main_ShouldFail_WhenAnEntrypointArgumentIsNotAString(self):
        # tini, the separator and three arguments: only the all-strings clause can catch this.
        self._all_four(api=_API_OK.replace('["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                                       '["/usr/bin/tini", "--", 5]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("exec (JSON) form", out)

    def test_main_ShouldNotCountTini_WhenItIsNamedInAnotherCommandOfTheRun(self):
        # `tini` follows `install` in the RUN's text, but in a later command: only the split on && can tell.
        self._all_four(mail=_MAIL_OK.replace("curl tini && rm", "curl && echo tini && rm"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.mail: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldNotCountTini_WhenItFollowsASemicolon(self):
        # `tini` in a later command after `;`: only the `;` alternative of the split can tell.
        self._all_four(mail=_MAIL_OK.replace("curl tini && rm", "curl; echo tini && rm"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.mail: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldNotCountTini_WhenItFollowsAnOrOperator(self):
        # `tini` in a later command after `||`: only the `||` alternative of the split can tell.
        self._all_four(renderer=_RENDERER_OK.replace("curl tini && rm", "curl || echo tini && rm"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.renderer: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldNotCountTini_WhenTheInstallIsNotARunInstruction(self):
        # `ONBUILD RUN apt-get install tini` installs nothing in this image: only the RUN keyword clause can tell.
        mail = _MAIL_OK.replace("curl tini", "curl").replace(
            "ENTRYPOINT", "ONBUILD RUN apt-get install -y tini\nENTRYPOINT")
        self._all_four(mail=mail)
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.mail: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldNotCountTini_WhenTheInstallerIsNotAptGet(self):
        # An `install` command that is not apt-get: only the apt-get clause can tell.
        self._all_four(renderer=_RENDERER_OK.replace("curl tini && rm", "curl && pip install tini && rm"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.renderer: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldNotCountTini_WhenItComesBeforeInstall(self):
        # `tini` in the apt-get command, but as an option value before `install`: only reading the words after
        # `install` can tell.
        self._all_four(mail=_MAIL_OK.replace("apt-get install -y --no-install-recommends curl tini",
                                         "apt-get -t tini install -y --no-install-recommends curl"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.mail: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldNotCountTini_WhenAptGetRemovesIt(self):
        # apt-get without `install`: only the install clause can tell.
        self._all_four(renderer=_RENDERER_OK.replace("curl tini && rm", "curl && apt-get remove -y tini && rm"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.renderer: no RUN in the final stage installs the tini package", out)

    def test_main_ShouldFail_WhenTheApiEntrypointIsTheBareBinary(self):
        self._all_four(api=_API_OK.replace('["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                                       '["./Verbara.Platform.Api"]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile: ENTRYPOINT", out)
        self.assertIn("139", out)

    def test_main_ShouldFail_WhenTheRealtimeEntrypointIsDotnet(self):
        self._all_four(rt=_RT_OK.replace('"/usr/bin/tini", "--", ', ""))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("Dockerfile.realtime: ENTRYPOINT", out)

    def test_main_ShouldFail_WhenTheEntrypointIsShellForm(self):
        self._all_four(rt=_RT_OK.replace('ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "Verbara.Platform.Realtime.dll"]',
                                     "ENTRYPOINT /usr/bin/tini -- dotnet Verbara.Platform.Realtime.dll"))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("exec (JSON) form", out)

    def test_main_ShouldFail_WhenNoCommandFollowsTheSeparator(self):
        self._all_four(api=_API_OK.replace('"--", "./Verbara.Platform.Api"]', '"--"]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldFail_WhenTheSeparatorIsMissing(self):
        self._all_four(api=_API_OK.replace('"--", ', ""))
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldFail_WhenTheInitIsNotUsrBinTini(self):
        # Three arguments and the separator in place: only the argv[0] clause can catch this.
        self._all_four(api=_API_OK.replace('["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                                       '["/sbin/tini", "--", "./Verbara.Platform.Api"]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("does not start the host under tini", out)

    def test_main_ShouldFail_WhenTheSecondArgumentIsNotTheSeparator(self):
        # Three arguments and tini first: only the argv[1] clause can catch this.
        self._all_four(api=_API_OK.replace('["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                                       '["/usr/bin/tini", "-s", "./Verbara.Platform.Api"]'))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("does not start the host under tini", out)

    def test_main_ShouldFail_WhenTiniIsOnlyInTheBuildStage(self):
        api = _API_OK.replace("curl tini", "curl").replace("clang zlib1g-dev", "clang zlib1g-dev tini")
        self._all_four(api=api)
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("installs the tini package", out)

    def test_main_ShouldFail_WhenTiniIsOnlyInTheBuildStageEntrypoint(self):
        # The build stage's tini ENTRYPOINT does not count; the final stage's own one is read.
        api = _API_OK.replace('ENTRYPOINT ["/usr/bin/tini", "--", "./Verbara.Platform.Api"]',
                              'ENTRYPOINT ["./Verbara.Platform.Api"]')
        self._all_four(api=api)
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldReadTheLastEntrypoint_WhenTheFinalStageHasTwo(self):
        api = _API_OK + 'ENTRYPOINT ["./Verbara.Platform.Api"]\n'
        self._all_four(api=api)
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldFail_WhenTheFinalStageHasNoEntrypoint(self):
        self._all_four(rt=_RT_OK.replace('ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "Verbara.Platform.Realtime.dll"]\n', ""))
        code, out = self._run()
        self.assertEqual(code, 1, out)
        self.assertIn("no ENTRYPOINT", out)

    def test_main_ShouldNotCountAPackageNamedLikeTini_WhenItIsNotTini(self):
        self._all_four(api=_API_OK.replace("curl tini", "curl tini-static-not"))
        code, out = self._run()
        self.assertEqual(code, 1, out)

    def test_main_ShouldExit2_WhenADockerfileIsMissing(self):
        self._write("Dockerfile", _API_OK)
        code, out = self._run()
        self.assertEqual(code, 2, out)

    def test_main_ShouldExit2_WhenADockerfileHasNoFrom(self):
        self._all_four(rt="RUN true\n")
        code, out = self._run()
        self.assertEqual(code, 2, out)

    # Parser paths. Each case below passes only through one path of _instructions or _installs_tini, and the
    # file under test is the only place that path is exercised in isolation. Not tested, because no test can tell:
    # the `-`-prefix filter on the words after `install` is an equivalent mutant. It only decides whether the word
    # "tini" is in the list, and a word that starts with `-` is never equal to "tini", so the filtered and the
    # unfiltered lists contain "tini" in exactly the same cases.

    def test_main_ShouldSkipAComment_WhenItSitsInsideAContinuedRun(self):
        # Docker drops a comment line inside a continued instruction. Read as an instruction line, the comment would
        # end the RUN before `curl tini` (it has no trailing backslash), and the package list would lose tini. The
        # comment does not name tini, so its own words cannot stand in for the package.
        mail = _MAIL_OK.replace(
            "RUN apt-get update && apt-get install -y --no-install-recommends curl tini && rm -rf /var/lib/apt/lists/*",
            "RUN apt-get update && apt-get install -y --no-install-recommends \\\n"
            "# the init reaps the host and forwards its stop signal\n"
            "    curl tini && rm -rf /var/lib/apt/lists/*")
        self._all_four(mail=mail)
        code, out = self._run()
        self.assertEqual(code, 0, out)

    def test_main_ShouldJoinContinuationLines_WhenTheInstallSpansThreeLines(self):
        # `tini` is on the third physical line and no backslash has a space before it: the RUN counts only when every
        # line is appended to the pending text and a separator is put where each backslash was.
        mail = _MAIL_OK.replace(
            "RUN apt-get update && apt-get install -y --no-install-recommends curl tini && rm -rf /var/lib/apt/lists/*",
            "RUN apt-get update &&\\\n    apt-get install -y --no-install-recommends curl\\\n    tini")
        self._all_four(mail=mail)
        code, out = self._run()
        self.assertEqual(code, 0, out)

    def test_main_ShouldReadTheLastInstruction_WhenTheFileEndsInAContinuation(self):
        # The last line of the file ends in a backslash: the RUN that installs tini is still pending when the lines
        # run out, and only the end-of-file flush adds it.
        rt = _RT_OK.replace(
            "RUN apt-get update && apt-get install -y --no-install-recommends curl tini && rm -rf /var/lib/apt/lists/*\n",
            "").rstrip("\n") + "\nRUN apt-get update && apt-get install -y --no-install-recommends curl tini \\"
        self._all_four(rt=rt)
        code, out = self._run()
        self.assertEqual(code, 0, out)

    def test_main_ShouldSplitOnWhitespace_WhenTheInstallCommandHasAnUnbalancedQuote(self):
        # shlex cannot split a command with an unterminated quote; the whitespace split still finds tini after
        # `install`.
        rt = _RT_OK.replace("curl tini && rm", "curl tini 'unterminated && rm")
        self._all_four(rt=rt)
        code, out = self._run()
        self.assertEqual(code, 0, out)

    def test_main_ShouldExit2_WhenADockerfileIsNotUtf8(self):
        self._all_four()
        p = os.path.join(self.root, _RENDERER)
        with open(p, "wb") as fh:
            fh.write(_RENDERER_OK.encode("utf-8") + b"# \xff\xfe not UTF-8\n")
        code, out = self._run()
        self.assertEqual(code, 2, out)
        self.assertIn("cannot read", out)
        self.assertIn("Dockerfile.renderer", out)
        self.assertNotIn("Traceback", out)

    def test_main_ShouldPass_WhenRunOnTheRepositorysOwnDockerfiles(self):
        code, out = self._run(root=_REPO)
        self.assertEqual(code, 0, out)


if __name__ == "__main__":
    unittest.main()
