#!/usr/bin/env python3
"""Image init guard: the Api, Realtime, Mail and Renderer images start their host under tini, never as PID 1.

Usage:
  check-image-init.py [--root DIR]

As PID 1 a host that reaches abort() (an unhandled exception, a crash at stop) is not ended by its own SIGABRT: the
kernel ignores a default-action signal sent to a namespace's init, abort() falls through to its last resort and the
container exits 139, read as a segmentation fault, with a general-protection-fault line in the host's kernel log.
Orphans the host leaves are never reaped either. Under tini the host is an ordinary child: the same crash exits 134,
tini forwards the stop signal and passes the host's exit code through. Measured on v2.45.0 and on the branch that
added tini, for all four images (change api-and-realtime-run-under-tini). Offline and deterministic (run by CI);
standard library only.

Rules, for each image (`Dockerfile` for the Api, `src/Verbara.Platform.Realtime/Dockerfile.realtime`,
`src/Verbara.Platform.Mail/Dockerfile.mail`, `src/Verbara.Platform.Renderer/Dockerfile.renderer`):
  1. The final stage (everything after the last `FROM`) has an `ENTRYPOINT` in exec (JSON) form; the last one is
     `["/usr/bin/tini", "--", <the host's command>...]`, with at least one argument after `--`. A failure names the
     file and the ENTRYPOINT it found.
  2. A `RUN` of the final stage installs the `tini` package with `apt-get install`, so the path in rule 1 exists in
     the image (the package also ships its licence, `/usr/share/doc/tini/copyright`).

Exit codes:
  0  pass
  1  a rule above fails
  2  usage error, or a Dockerfile that is missing, cannot be read, or has no FROM
"""
import argparse
import json
import os
import re
import shlex
import sys

_ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), os.pardir))

# The images whose host must run under tini: every image release.yml publishes from this repository.
IMAGES = (
    "Dockerfile",
    os.path.join("src", "Verbara.Platform.Realtime", "Dockerfile.realtime"),
    os.path.join("src", "Verbara.Platform.Mail", "Dockerfile.mail"),
    os.path.join("src", "Verbara.Platform.Renderer", "Dockerfile.renderer"),
)
TINI = "/usr/bin/tini"

_INSTRUCTION_RE = re.compile(r"^\s*([A-Za-z]+)\s*(.*)$", re.DOTALL)

_EXIT_FAIL = 1
_EXIT_INPUT = 2


class InputError(Exception):
    pass


def _instructions(text):
    """(KEYWORD, arguments) pairs, with comment lines dropped and backslash continuations joined."""
    out = []
    pending = ""
    for raw in text.splitlines():
        stripped = raw.strip()
        if stripped.startswith("#"):
            continue  # a comment line, also inside a continued instruction (Docker drops it there too)
        if stripped.endswith("\\"):
            pending += stripped[:-1] + " "
            continue
        line = pending + stripped
        pending = ""
        if not line.strip():
            continue
        m = _INSTRUCTION_RE.match(line)
        if m:
            out.append((m.group(1).upper(), m.group(2).strip()))
    if pending.strip():
        m = _INSTRUCTION_RE.match(pending)
        if m:
            out.append((m.group(1).upper(), m.group(2).strip()))
    return out


def _final_stage(instructions, rel):
    starts = [i for i, (k, _) in enumerate(instructions) if k == "FROM"]
    if not starts:
        raise InputError(f"{rel}: no FROM instruction")
    return instructions[starts[-1]:]


def _installs_tini(run_args):
    """True when a RUN's shell text has an `apt-get install` whose package list names tini."""
    for command in re.split(r"&&|\|\||;", run_args):
        try:
            words = shlex.split(command)
        except ValueError:
            words = command.split()
        if "apt-get" not in words or "install" not in words:
            continue
        after = words[words.index("install") + 1:]
        if "tini" in [w for w in after if not w.startswith("-")]:
            return True
    return False


def check_image(root, rel):
    """Errors for one Dockerfile (empty when it passes). Raises InputError when the file cannot be checked."""
    path = os.path.join(root, rel)
    try:
        with open(path, encoding="utf-8") as fh:
            text = fh.read()
    except (OSError, UnicodeDecodeError) as e:
        raise InputError(f"cannot read {rel}: {e}") from e
    stage = _final_stage(_instructions(text), rel)
    errors = []

    entrypoints = [args for k, args in stage if k == "ENTRYPOINT"]
    if not entrypoints:
        errors.append(f"{rel}: the final stage has no ENTRYPOINT; it must be "
                      f'["{TINI}", "--", <the host\'s command>]')
    else:
        last = entrypoints[-1]
        try:
            argv = json.loads(last)
        except json.JSONDecodeError:
            argv = None
        if not isinstance(argv, list) or not all(isinstance(a, str) for a in argv):
            errors.append(f"{rel}: ENTRYPOINT {last} is not in exec (JSON) form; it must be "
                          f'["{TINI}", "--", <the host\'s command>]')
        elif len(argv) < 3 or argv[0] != TINI or argv[1] != "--":
            errors.append(f"{rel}: ENTRYPOINT {last} does not start the host under tini; it must be "
                          f'["{TINI}", "--", <the host\'s command>] (as PID 1 a crash exits 139, not 134)')

    if not any(k == "RUN" and _installs_tini(args) for k, args in stage):
        errors.append(f"{rel}: no RUN in the final stage installs the tini package with apt-get install, "
                      f"so {TINI} would not exist in the image")
    return errors


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", default=_ROOT, help="repository root (default: this script's repository)")
    args = parser.parse_args(argv)
    errors = []
    try:
        for rel in IMAGES:
            errors.extend(check_image(args.root, rel))
    except InputError as e:
        print(f"check-image-init: {e}", file=sys.stderr)
        return _EXIT_INPUT
    if errors:
        for e in errors:
            print(f"FAIL {e}", file=sys.stderr)
        return _EXIT_FAIL
    print(f"check-image-init: OK ({len(IMAGES)} images start their host under tini)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
