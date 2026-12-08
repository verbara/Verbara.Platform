#!/usr/bin/env python3
"""Helm chart service key guard: the chart reads Services__ServiceKey from a Secret and carries no key value.

Usage:
  check-helm-service-key.py [--chart DIR]

The chart (default `infra/k8s/helm/platform`) is what a cluster runs when deployed as shipped. A key written in the
chart is a key every reader of this repository knows, so the Api and Realtime read it from a Secret
(`valueFrom.secretKeyRef`), and the operator creates that Secret. Offline and deterministic (run by CI); needs PyYAML.
`check-helm-image-pins.py` sets the shape this script follows.

Rules:
  1. In every file under `templates/`, an env entry named `Services__ServiceKey` sets no `value:`; it reads the
     key through `valueFrom:`. A failure names the template and the line of the `value:`.
  2. No `values*.yaml` in the chart directory carries a `serviceKey:` key whose value is a scalar (the former
     `api.serviceKey`). A failure names the file and the key path, never the value.

Exit codes:
  0  pass
  1  a rule above fails
  2  usage error, or a chart with no templates directory, or a file that cannot be read or parsed
"""
import argparse
import os
import re
import sys

_ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), os.pardir))
_DEFAULT_CHART = os.path.join(_ROOT, "infra", "k8s", "helm", "platform")

_ENV_NAME_RE = re.compile(r"""^(?P<indent>\s*)-\s*name:\s*["']?Services__ServiceKey["']?\s*(#.*)?$""")
_KEY_RE = re.compile(r"^(?P<indent>\s*)(?P<key>[A-Za-z_][A-Za-z0-9_]*):")
_VALUES_RE = re.compile(r"^values.*\.ya?ml$")

_EXIT_FAIL = 1
_EXIT_INPUT = 2


class InputError(Exception):
    pass


def _read(p):
    try:
        with open(p, encoding="utf-8") as fh:
            return fh.read()
    except (OSError, UnicodeDecodeError) as e:
        raise InputError(f"cannot read {p}: {e}") from e


def template_violations(path, rel):
    """Each `value:` set on a Services__ServiceKey env entry, as '<rel>:<line>: ...'."""
    errors = []
    lines = _read(path).splitlines()
    for i, line in enumerate(lines):
        m = _ENV_NAME_RE.match(line)
        if not m:
            continue
        # The entry's other keys sit deeper than its `-`; the entry ends at the next line that is not deeper.
        item_indent = len(m.group("indent"))
        for j in range(i + 1, len(lines)):
            nxt = lines[j]
            if not nxt.strip() or nxt.lstrip().startswith("#"):
                continue
            if len(nxt) - len(nxt.lstrip()) <= item_indent:
                break
            k = _KEY_RE.match(nxt)
            if k and k.group("key") == "value":
                errors.append(f"{rel}:{j + 1}: Services__ServiceKey is set with `value:`; read it from a Secret "
                              "with `valueFrom.secretKeyRef` (api.serviceKeySecret)")
    return errors


def _scalar_service_keys(node, path=""):
    if isinstance(node, dict):
        for key, value in node.items():
            here = f"{path}.{key}" if path else str(key)
            if key == "serviceKey" and not isinstance(value, dict):
                yield here
            yield from _scalar_service_keys(value, here)
    elif isinstance(node, list):
        for index, item in enumerate(node):
            yield from _scalar_service_keys(item, f"{path}[{index}]")


def values_violations(path, rel):
    try:
        import yaml
    except ImportError as e:
        raise InputError("PyYAML is not installed (pip install pyyaml)") from e
    try:
        docs = list(yaml.safe_load_all(_read(path)))
    except yaml.YAMLError as e:
        raise InputError(f"cannot parse {path}: {e}") from e
    return [f"{rel}: `{key}` carries a service key in the chart; remove it and create the Secret named by "
            "api.serviceKeySecret instead"
            for doc in docs for key in _scalar_service_keys(doc)]


def check(chart):
    templates = os.path.join(chart, "templates")
    if not os.path.isdir(templates):
        raise InputError(f"{chart}: no templates/ directory")
    errors = []
    for dirpath, _dirs, files in os.walk(templates):
        for name in sorted(files):
            path = os.path.join(dirpath, name)
            errors.extend(template_violations(path, os.path.relpath(path, chart)))
    for name in sorted(os.listdir(chart)):
        if _VALUES_RE.match(name):
            errors.extend(values_violations(os.path.join(chart, name), name))
    return errors


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--chart", default=_DEFAULT_CHART, help="chart directory (default: the platform chart)")
    args = parser.parse_args(argv)
    try:
        errors = check(args.chart)
    except InputError as e:
        print(f"check-helm-service-key: {e}", file=sys.stderr)
        return _EXIT_INPUT
    if errors:
        print("check-helm-service-key: FAIL")
        for e in errors:
            print(f"  {e}")
        return _EXIT_FAIL
    print("check-helm-service-key: OK (the chart reads Services__ServiceKey from a Secret)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
