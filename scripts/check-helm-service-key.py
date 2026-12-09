#!/usr/bin/env python3
"""Helm chart secret guard: the chart reads the service key and the CSAT email reply secret from Secrets, never values.

Usage:
  check-helm-service-key.py [--chart DIR]

The chart (default `infra/k8s/helm/platform`) is what a cluster runs when deployed as shipped. A secret written in the
chart is a secret every reader of this repository knows, so the Api and Realtime read the service key
(`Services__ServiceKey`), and the Api the CSAT email reply secret that signs each survey email's reply address
(`Csat__Email__TokenSigningSecret`), from Secrets (`valueFrom.secretKeyRef`) the operator creates. Offline and
deterministic (run by CI); needs PyYAML. `check-helm-image-pins.py` sets the shape this script follows.

Rules:
  1. In every file under `templates/`, an env entry named `Services__ServiceKey` or `Csat__Email__TokenSigningSecret`
     sets no `value:`; it reads the secret through `valueFrom:`. A failure names the template and the line of the
     `value:`.
  2. No `values*.yaml` in the chart directory carries a `serviceKey:`, `emailReplyTokenSecret:` or
     `tokenSigningSecret:` key whose value is a scalar (the former `api.serviceKey`; a secret pasted where the chart
     expects a Secret's name and key). A failure names the file and the key path, never the value.
  3. The template that renders the `platform-api` Deployment has an env entry for each of the two settings that reads
     it through `valueFrom.secretKeyRef`, so removing the entry or switching it to a ConfigMap fails too.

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

# Each setting the chart reads from a Secret, with the values entry that names the Secret.
SECRET_ENVS = {
    "Services__ServiceKey": "api.serviceKeySecret",
    "Csat__Email__TokenSigningSecret": "api.csat.emailReplyTokenSecret",
}
_SCALAR_KEYS = ("serviceKey", "emailReplyTokenSecret", "tokenSigningSecret")
_ENV_NAME_RE = re.compile(r"""^(?P<indent>\s*)-\s*name:\s*["']?(?P<name>Services__ServiceKey|Csat__Email__TokenSigningSecret)["']?\s*(#.*)?$""")
_API_DEPLOYMENT_RE = re.compile(r"^kind:\s*Deployment\s*$.*?^metadata:\s*$\s*^\s+name:\s*platform-api\s*$",
                                re.MULTILINE | re.DOTALL)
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


def _entries(lines):
    """(env name, [(line index, key, indent)]) for each env entry of a secret setting."""
    for i, line in enumerate(lines):
        m = _ENV_NAME_RE.match(line)
        if not m:
            continue
        # The entry's other keys sit deeper than its `-`; the entry ends at the next line that is not deeper.
        item_indent = len(m.group("indent"))
        keys = []
        for j in range(i + 1, len(lines)):
            nxt = lines[j]
            if not nxt.strip() or nxt.lstrip().startswith("#"):
                continue
            if len(nxt) - len(nxt.lstrip()) <= item_indent:
                break
            k = _KEY_RE.match(nxt)
            if k:
                keys.append((j, k.group("key"), len(k.group("indent"))))
        yield m.group("name"), keys


def template_violations(path, rel):
    """Each `value:` set on a secret setting's env entry, as '<rel>:<line>: ...'."""
    errors = []
    for name, keys in _entries(_read(path).splitlines()):
        for j, key, _indent in keys:
            if key == "value":
                errors.append(f"{rel}:{j + 1}: {name} is set with `value:`; read it from a Secret with "
                              f"`valueFrom.secretKeyRef` ({SECRET_ENVS[name]})")
    return errors


def api_deployment_violations(templates, chart):
    """Rule 3: the platform-api Deployment template reads each secret setting through valueFrom.secretKeyRef."""
    found = []
    for dirpath, _dirs, files in os.walk(templates):
        for fname in sorted(files):
            path = os.path.join(dirpath, fname)
            text = _read(path)
            if _API_DEPLOYMENT_RE.search(text):
                found.append((os.path.relpath(path, chart), text))
    if not found:
        return ["templates/: no template renders the platform-api Deployment (kind: Deployment, name: platform-api)"]
    errors = []
    for rel, text in found:
        read = {}
        for name, keys in _entries(text.splitlines()):
            names = [k for _j, k, _i in keys]
            # valueFrom: followed, deeper, by secretKeyRef:
            ok = False
            for idx, (_j, key, indent) in enumerate(keys):
                if key == "valueFrom":
                    ok = any(k2 == "secretKeyRef" and i2 > indent for _j2, k2, i2 in keys[idx + 1:])
            read[name] = read.get(name, False) or (ok and "value" not in names)
        for name, values_entry in SECRET_ENVS.items():
            if name not in read:
                errors.append(f"{rel}: the platform-api Deployment sets no {name}; read it with "
                              f"`valueFrom.secretKeyRef` from the Secret named by {values_entry}")
            elif not read[name]:
                errors.append(f"{rel}: the platform-api Deployment reads {name} other than through "
                              f"`valueFrom.secretKeyRef`; read it from the Secret named by {values_entry}")
    return errors


def _scalar_service_keys(node, path=""):
    if isinstance(node, dict):
        for key, value in node.items():
            here = f"{path}.{key}" if path else str(key)
            if key in _SCALAR_KEYS and not isinstance(value, dict):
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
    return [f"{rel}: `{key}` carries a secret in the chart; remove it and create the Secret the chart names "
            "(api.serviceKeySecret, api.csat.emailReplyTokenSecret) instead"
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
    errors.extend(api_deployment_violations(templates, chart))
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
    print("check-helm-service-key: OK (the chart reads Services__ServiceKey and Csat__Email__TokenSigningSecret from "
          "Secrets)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
