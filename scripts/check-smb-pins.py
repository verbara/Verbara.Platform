#!/usr/bin/env python3
"""SMB reference stack pin guard (OpenSpec change bump-smb-reference-stack-pins, design Decision 3).

Usage:
  check-smb-pins.py [--compose PATH] [--template PATH] [--changelog PATH] [--max-lag K] [--web-changelog PATH]
                    [--web-follower PATH ...] [--helm-values PATH] [--shell-follower PATH ...]

Agreement check (always; offline, deterministic — run by CI):
  Every `ghcr.io/verbara/platform/<image>:` reference in the SMB compose must read
  `${PLATFORM_WEB_TAG:-X}` (the `web` image) or `${PLATFORM_API_TAG:-Y}` (every other image) — a hard-coded tag
  or a variable without a default fails. All API defaults must be equal, and equal to the template's
  `PLATFORM_API_TAG`; the Web default must equal the template's `PLATFORM_WEB_TAG`. Each pin must be a release tag
  (`vX.Y.Z` for the API, `vX.Y.Z-web` for the Web console).

Web follower check (always; offline): a stack that builds the API images from the tree but runs the published Web
image (docker-compose.production.yml, the default follower when --compose is not given) must read
`${PLATFORM_WEB_TAG:-X}` with X equal to the template's PLATFORM_WEB_TAG, so the Web pin moves in one step. A
follower with no `ghcr.io/verbara/platform/web` image fails: its gateway proxies to a `web` service. The Kubernetes
chart (`infra/k8s/helm/platform/values.yaml`, the default --helm-values when --compose is not given) follows the same
pin: its `web.image.tag` must equal the template's PLATFORM_WEB_TAG. So does a shell script that pairs a Platform
version with a Web release (`docker/verbara-quickstart.sh`, the default --shell-follower when --compose is not given):
exactly one uncommented `WEB_VERSION_DEFAULT=<tag>` assignment of a literal tag, equal to the template's
PLATFORM_WEB_TAG, and read by at least one other line (`$WEB_VERSION_DEFAULT` or `${WEB_VERSION_DEFAULT}`).

API lag check (always; offline, against this repo's CHANGELOG.md or --changelog): the template's PLATFORM_API_TAG must
have a released `## [X.Y.Z]` heading, and no more than --max-lag K (default 2) released headings may be newer than
it, the newest heading set aside (on a release bump PR it is the release being cut, whose images do not exist yet).
So the pin is one of the newest K + 2 releases, sorted by version number; `## [Unreleased]` never counts (#704).

Floor check (with --web-changelog; run with the sibling Verbara.Platform.Web checkout whenever the pins move):
  Reads the Web CHANGELOG section for the Web pin (`## [X.Y.Z-web]`, or the pre-suffix `## [X.Y.Z]`) and the
  "requires Platform ≥ vA.B.C" (or `>=`) statements inside that section only; the highest one is the floor, and it
  must not exceed the API pin. A missing section, or a section with no such statement ("paired with Platform ...",
  or nothing at all), fails with "floor unknown": an unknown floor never counts as compatible and nothing is
  inherited from an older section. The fix for a missing floor is in the Web CHANGELOG, not here. The same run checks
  the Web pin's lag with the API rule: no more than K released Web headings (`## [X.Y.Z-web]`, or the pre-suffix
  `## [X.Y.Z]`), the newest set aside, are newer than the pin.

Exit codes:
  0  pass
  1  pin drift, a pin that is not a release tag or trails the releases by more than K, a Web floor above the API
     pin, or "floor unknown"
  2  usage error, or an input file that cannot be read or holds no pins, or a CHANGELOG with no released heading
"""
import argparse
import os
import re
import sys

_ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), os.pardir))
_DEFAULT_COMPOSE = os.path.join(_ROOT, "docker", "docker-compose.reference-smb.yml")
_DEFAULT_TEMPLATE = os.path.join(_ROOT, "docker", ".env.reference-smb.example")
_DEFAULT_WEB_FOLLOWERS = [os.path.join(_ROOT, "docker", "docker-compose.production.yml")]
_DEFAULT_HELM_VALUES = os.path.join(_ROOT, "infra", "k8s", "helm", "platform", "values.yaml")
_DEFAULT_SHELL_FOLLOWERS = [os.path.join(_ROOT, "docker", "verbara-quickstart.sh")]
_DEFAULT_CHANGELOG = os.path.join(_ROOT, "CHANGELOG.md")
_DEFAULT_MAX_LAG = 2

_IMAGE_RE = re.compile(r"^\s*image:\s*[\"']?ghcr\.io/verbara/platform/([A-Za-z0-9_.-]+):(\S+?)[\"']?\s*(?:#.*)?$")
_VAR_DEFAULT_RE = re.compile(r"^\$\{(PLATFORM_API_TAG|PLATFORM_WEB_TAG):-([^}]*)\}$")
_API_TAG_RE = re.compile(r"^v(\d+)\.(\d+)\.(\d+)$")
_WEB_TAG_RE = re.compile(r"^v(\d+)\.(\d+)\.(\d+)-web$")
_FLOOR_RE = re.compile(r"requires\s+Platform\s*(?:≥|>=)\s*v?(\d+)\.(\d+)\.(\d+)", re.IGNORECASE)
_SECTION_RE = re.compile(r"^##\s+\[([^\]]+)\]")
_RELEASE_HEADING_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)$")
_WEB_RELEASE_HEADING_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)(?:-web)?$")
_SHELL_CONST = "WEB_VERSION_DEFAULT"
# Any assignment of the constant, so one whose value the guard cannot read still counts (and fails) rather than hiding.
_SHELL_ASSIGN_RE = re.compile(r"^\s*(?:export\s+|readonly\s+)?" + _SHELL_CONST + r"=(.*)$")
# The value forms the guard reads: a literal tag, bare or in matching quotes, optionally followed by a comment.
_SHELL_VALUE_RE = re.compile(r"""^(?:"([A-Za-z0-9_.-]+)"|'([A-Za-z0-9_.-]+)'|([A-Za-z0-9_.-]+))\s*(?:#.*)?$""")
_SHELL_READ_RE = re.compile(r"\$(?:\{" + _SHELL_CONST + r"\}|" + _SHELL_CONST + r"(?![A-Za-z0-9_]))")

_EXIT_FAIL = 1
_EXIT_INPUT = 2


class InputError(Exception):
    pass


def _read(p):
    try:
        with open(p, encoding="utf-8") as fh:
            return fh.read()
    except OSError as e:
        raise InputError(f"cannot read {p}: {e}") from e


def parse_compose(text, where):
    """Returns ({'PLATFORM_API_TAG': [(image, default), ...], 'PLATFORM_WEB_TAG': [...]}, [errors])."""
    pins = {"PLATFORM_API_TAG": [], "PLATFORM_WEB_TAG": []}
    errors = []
    for n, line in enumerate(text.splitlines(), 1):
        m = _IMAGE_RE.match(line)
        if not m:
            continue
        image, tag = m.group(1), m.group(2)
        expected_var = "PLATFORM_WEB_TAG" if image == "web" else "PLATFORM_API_TAG"
        v = _VAR_DEFAULT_RE.match(tag)
        if not v or v.group(1) != expected_var or not v.group(2):
            errors.append(f"{where}:{n}: image '{image}' tag is '{tag}'; expected "
                          f"'${{{expected_var}:-<release tag>}}'")
            continue
        pins[expected_var].append((image, v.group(2)))
    if not pins["PLATFORM_API_TAG"] and not pins["PLATFORM_WEB_TAG"] and not errors:
        raise InputError(f"{where}: no ghcr.io/verbara/platform image found")
    return pins, errors


def parse_template(text, where):
    values = {}
    errors = []
    for n, line in enumerate(text.splitlines(), 1):
        s = line.strip()
        if not s or s.startswith("#"):
            continue
        m = re.match(r"^(?:export\s+)?(PLATFORM_API_TAG|PLATFORM_WEB_TAG)\s*=\s*(.*)$", s)
        if not m:
            continue
        val = re.sub(r"\s+#.*$", "", m.group(2)).strip().strip("\"'")
        if m.group(1) in values:
            errors.append(f"{where}:{n}: {m.group(1)} assigned more than once")
        values[m.group(1)] = val
    for var in ("PLATFORM_API_TAG", "PLATFORM_WEB_TAG"):
        if var not in values:
            errors.append(f"{where}: {var} is not set (an uncommented {var}=<tag> line is required)")
    return values, errors


def check_agreement(compose_path, template_path):
    """Returns (api_pin, web_pin, errors). Pins are the template's values (None when absent)."""
    pins, errors = parse_compose(_read(compose_path), compose_path)
    tmpl, terrs = parse_template(_read(template_path), template_path)
    errors += terrs
    for var, tag_re in (("PLATFORM_API_TAG", _API_TAG_RE), ("PLATFORM_WEB_TAG", _WEB_TAG_RE)):
        defaults = pins[var]
        if not defaults:
            errors.append(f"{compose_path}: no image uses ${{{var}:-...}}")
        distinct = sorted({d for _, d in defaults})
        if len(distinct) > 1:
            listing = ", ".join(f"{img}={d}" for img, d in defaults)
            errors.append(f"{compose_path}: {var} defaults disagree: {listing}")
        want = tmpl.get(var)
        if want is not None:
            for img, d in defaults:
                if d != want:
                    errors.append(f"{var}: compose default for '{img}' is {d} but the template "
                                  f"({template_path}) has {want}")
        for tag in sorted(set(distinct) | ({want} if want else set())):
            if not tag_re.match(tag):
                errors.append(f"{var}: '{tag}' is not a release tag "
                              f"({'vX.Y.Z-web' if var == 'PLATFORM_WEB_TAG' else 'vX.Y.Z'})")
    return tmpl.get("PLATFORM_API_TAG"), tmpl.get("PLATFORM_WEB_TAG"), errors


def check_web_follower(follower_path, web_pin):
    """Every Web image in the follower reads ${PLATFORM_WEB_TAG:-<the template's pin>}; at least one exists."""
    errors = []
    found = 0
    for n, line in enumerate(_read(follower_path).splitlines(), 1):
        m = _IMAGE_RE.match(line)
        if not m or m.group(1) != "web":
            continue
        found += 1
        tag = m.group(2)
        v = _VAR_DEFAULT_RE.match(tag)
        if not v or v.group(1) != "PLATFORM_WEB_TAG" or not v.group(2):
            errors.append(f"{follower_path}:{n}: image 'web' tag is '{tag}'; expected '${{PLATFORM_WEB_TAG:-{web_pin}}}'")
        elif web_pin is not None and v.group(2) != web_pin:
            errors.append(f"PLATFORM_WEB_TAG: {follower_path}:{n} default for 'web' is {v.group(2)} but the template "
                          f"has {web_pin}")
    if not found:
        errors.append(f"{follower_path}: no ghcr.io/verbara/platform/web image (its gateway proxies to a 'web' service)")
    return errors


def check_shell_follower(script_path, web_pin):
    """One literal WEB_VERSION_DEFAULT assignment, equal to the template's Web pin, read by another line."""
    errors = []
    values = []
    read = False
    for n, line in enumerate(_read(script_path).splitlines(), 1):
        if line.lstrip().startswith("#"):
            continue
        m = _SHELL_ASSIGN_RE.match(line)
        if m:
            v = _SHELL_VALUE_RE.match(m.group(1).strip())
            if not v:
                errors.append(f"{script_path}:{n}: {_SHELL_CONST} is '{m.group(1).strip()}'; expected a literal "
                              f"release tag ({_SHELL_CONST}=\"{web_pin}\")")
            values.append((n, next(g for g in v.groups() if g) if v else None))
            continue
        if _SHELL_READ_RE.search(line):
            read = True
    if not values:
        errors.append(f"{script_path}: no {_SHELL_CONST}=<Web release tag> assignment (the script's default Web "
                      f"release follows PLATFORM_WEB_TAG)")
    elif len(values) > 1:
        errors.append(f"{script_path}: {_SHELL_CONST} assigned more than once (lines "
                      f"{', '.join(str(n) for n, _ in values)})")
    for n, value in values:
        if value is not None and web_pin is not None and value != web_pin:
            errors.append(f"PLATFORM_WEB_TAG: {script_path}:{n} {_SHELL_CONST} is {value} but the template has {web_pin}")
    if values and not read:
        errors.append(f"{script_path}: {_SHELL_CONST} is never read (no line uses ${_SHELL_CONST}), so it pins nothing")
    return errors


def find_section(text, web_pin):
    """Returns (heading_looked_for, section_body or None). Only the pinned section, never a neighbour."""
    version = web_pin[1:] if web_pin.startswith("v") else web_pin
    names = {version}
    if version.endswith("-web"):
        names.add(version[: -len("-web")])
    lines = text.splitlines()
    for i, line in enumerate(lines):
        m = _SECTION_RE.match(line)
        if m and m.group(1).strip() in names:
            body = []
            for nxt in lines[i + 1:]:
                if re.match(r"^##\s", nxt):
                    break
                body.append(nxt)
            return f"## [{version}]", "\n".join(body)
    return f"## [{version}]", None


def released_versions(changelog_path, heading_re):
    """Released headings that `heading_re` accepts, as version tuples, newest first by version number."""
    versions = set()
    for line in _read(changelog_path).splitlines():
        m = _SECTION_RE.match(line)
        if not m:
            continue
        # [Unreleased] (and any other heading that is not a version) never counts.
        v = heading_re.match(m.group(1).strip())
        if v:
            versions.add(tuple(int(g) for g in v.groups()))
    if not versions:
        raise InputError(f"{changelog_path}: no released version heading")
    return sorted(versions, reverse=True)


def check_lag(changelog_path, pin, tag_re, heading_re, max_lag, what, fmt):
    """The pin is a released heading with no more than max_lag released headings newer than it, the newest set aside."""
    m = tag_re.match(pin or "")
    if not m:
        return []  # reported by the agreement check
    version = tuple(int(g) for g in m.groups())
    headings = released_versions(changelog_path, heading_re)
    if version not in headings:
        return [f"{what} pin {pin} has no '## [{fmt.format(*version)}]' heading in {changelog_path} (not a release)"]
    behind = headings.index(version)
    if behind - 1 > max_lag:
        return [f"{what} pin {pin} trails {changelog_path} by {behind} releases (newest released heading "
                f"## [{fmt.format(*headings[0])}]); allowed: at most {max_lag + 1} behind (--max-lag {max_lag}, plus "
                f"the newest heading, which may be the release being cut). Move the pin to a newer release"]
    return []


def read_helm_web_tag(values_path):
    """`web.image.tag` of a Helm values file, read by indentation (stdlib only), or None when it has none."""
    path = []
    for line in _read(values_path).splitlines():
        s = line.split(" #", 1)[0].rstrip()
        if not s.strip() or s.lstrip().startswith("#"):
            continue
        m = re.match(r"^( *)([A-Za-z0-9_.-]+):\s*(.*)$", s)
        if not m:
            continue
        indent, key, value = len(m.group(1)), m.group(2), m.group(3).strip()
        while path and path[-1][0] >= indent:
            path.pop()
        if [k for _, k in path] == ["web", "image"] and key == "tag":
            return value.strip("\"'")
        if not value:
            path.append((indent, key))
    return None


def check_helm_follower(values_path, web_pin):
    tag = read_helm_web_tag(values_path)
    if tag is None:
        return [f"{values_path}: no web.image.tag (the chart's Web image follows PLATFORM_WEB_TAG)"]
    if web_pin is not None and tag != web_pin:
        return [f"PLATFORM_WEB_TAG: {values_path} web.image.tag is {tag} but the template has {web_pin}"]
    return []


def check_floor(changelog_path, api_pin, web_pin):
    text = _read(changelog_path)
    heading, body = find_section(text, web_pin)
    if body is None:
        return [f"floor unknown: no section '{heading}' for the Web pin {web_pin} in {changelog_path}"]
    floors = [tuple(int(g) for g in m.groups()) for m in _FLOOR_RE.finditer(body)]
    if not floors:
        return [f"floor unknown: section '{heading}' in {changelog_path} states no 'requires Platform ≥ vX.Y.Z' "
                f"(nothing is inherited from older sections; add the floor to the Web CHANGELOG)"]
    floor = max(floors)
    api = _API_TAG_RE.match(api_pin or "")
    if not api:
        return [f"cannot compare the Web floor: API pin '{api_pin}' is not a release tag"]
    if floor > tuple(int(g) for g in api.groups()):
        f = "v{}.{}.{}".format(*floor)
        return [f"Web {web_pin} requires Platform ≥ {f} ({changelog_path} '{heading}') but the API pin is {api_pin}"]
    return []


def main(argv=None):
    ap = argparse.ArgumentParser(description="SMB reference stack pin guard.")
    ap.add_argument("--compose", default=_DEFAULT_COMPOSE)
    ap.add_argument("--template", default=_DEFAULT_TEMPLATE)
    ap.add_argument("--web-changelog", default=None)
    ap.add_argument("--web-follower", action="append", default=None)
    ap.add_argument("--helm-values", default=None)
    ap.add_argument("--shell-follower", action="append", default=None)
    ap.add_argument("--changelog", default=_DEFAULT_CHANGELOG)
    ap.add_argument("--max-lag", type=int, default=_DEFAULT_MAX_LAG)
    args = ap.parse_args(argv)
    if args.max_lag < 0:
        ap.error("--max-lag must be 0 or more")
    is_default = os.path.abspath(args.compose) == _DEFAULT_COMPOSE
    followers = args.web_follower
    if followers is None:
        followers = _DEFAULT_WEB_FOLLOWERS if is_default else []
    followers = [os.path.relpath(f) for f in followers]
    helm_values = args.helm_values
    if helm_values is None and is_default:
        helm_values = _DEFAULT_HELM_VALUES
    helm_values = os.path.relpath(helm_values) if helm_values is not None else None
    shell_followers = args.shell_follower
    if shell_followers is None:
        shell_followers = _DEFAULT_SHELL_FOLLOWERS if is_default else []
    shell_followers = [os.path.relpath(f) for f in shell_followers]
    args.compose, args.template = os.path.relpath(args.compose), os.path.relpath(args.template)
    changelog = os.path.relpath(args.changelog)
    try:
        api_pin, web_pin, errors = check_agreement(args.compose, args.template)
        for follower in followers:
            errors += check_web_follower(follower, web_pin)
        if helm_values is not None:
            errors += check_helm_follower(helm_values, web_pin)
            followers.append(f"{helm_values} (web.image.tag)")
        for script in shell_followers:
            errors += check_shell_follower(script, web_pin)
            followers.append(f"{script} ({_SHELL_CONST})")
        errors += check_lag(changelog, api_pin, _API_TAG_RE, _RELEASE_HEADING_RE, args.max_lag, "PLATFORM_API_TAG",
                            "{}.{}.{}")
        if args.web_changelog is not None:
            if web_pin is None:
                errors.append("floor unknown: the template names no PLATFORM_WEB_TAG")
            else:
                errors += check_floor(args.web_changelog, api_pin, web_pin)
                errors += check_lag(args.web_changelog, web_pin, _WEB_TAG_RE, _WEB_RELEASE_HEADING_RE, args.max_lag,
                                    "PLATFORM_WEB_TAG", "{}.{}.{}-web")
    except InputError as e:
        print(f"check-smb-pins: ERROR: {e}", file=sys.stderr)
        return _EXIT_INPUT
    if errors:
        for e in errors:
            print(f"check-smb-pins: FAIL: {e}", file=sys.stderr)
        return _EXIT_FAIL
    checked = "agreement + API lag + Web floor and lag" if args.web_changelog else "agreement + API lag"
    also = f"; Web pin followed by {', '.join(followers)}" if followers else ""
    print(f"check-smb-pins: OK ({checked}): PLATFORM_API_TAG={api_pin} PLATFORM_WEB_TAG={web_pin}{also}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
