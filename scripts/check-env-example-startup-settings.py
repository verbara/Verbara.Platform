#!/usr/bin/env python3
"""Start-up settings guard: the env file a stack hands its services lists every setting they refuse to start without.

Usage:
  check-env-example-startup-settings.py [--root DIR]

A stack such as docker/docker-compose.production.yml gives its services their settings through `env_file:`
(.env.production, copied by the operator from docker/.env.production.example). A setting the example leaves out
reaches no container, and a service that refuses to start without it restarts in a loop with the reason only in its
log. The settings are not listed here by hand. The script reads them from the code:
  - the Api's production check, the `if (app.Environment.IsProduction())` block of src/Verbara.Platform.Api/Program.cs:
    every configuration key that block reads, directly (`builder.Configuration["Key"]`) or through a variable set from
    one, is required; a key read only as the condition of `if (!string.IsNullOrEmpty(x)) { ... }` is not, and makes
    the keys inside that block required only while it has a value (the service's own settings over the Api's
    appsettings.json, which sets Asterisk:Ami:Hostname);
  - in each service's source folder, a file that names a switch (`const string SwitchKey = "Imap:Enabled"`) and the
    settings the service refuses to start without while that switch is true (`Require(failures, "Key", value)`, a
    `{i}` index read as 0; `RequireEither`, a key that falls back to one required elsewhere, is not one of them).
A required key `A:B` is the environment variable `A__B`.

Every compose file under docker/ and at the repository root is scanned, so a new stack is checked without being listed.
A service is recognised by what it runs: the Api built from the root Dockerfile or an image named `.../api` or
`...-api`; the mail, realtime and renderer services by their Dockerfile.<name> or an image named after them. The Api's
production check counts only when the service's ASPNETCORE_ENVIRONMENT is Production, in any case, or unset (ASP.NET
Core's default). An image given by a variable is read with the stack's example, and a service with `extends:` together
with the service it extends; one that sets a key the production check always needs while its image names no service
fails, because nothing says what it runs. A service with an `env_file:` passes a required key when it is in one of those files
(the operator's file, or its `.example` copy when the operator's own is not in the tree) or in the service's
`environment:`; an empty placeholder is the operator's to fill, but a value the Api's production check refuses fails,
whether it is in the env file (or its `.example`) or set inline in `environment:` (the service key: one of
ServiceKeyPolicy.ShippedKeys, or shorter than ServiceKeyPolicy.MinimumBytes bytes of UTF-8; a list such as
CORS_ORIGINS: one that holds an item the block tests with `x.Contains("*")`).
A setting needed while a switch is true is checked even when the file leaves the switch off: the file must carry a line for the switch and one for each such setting, set or
commented out (`# Key=`), so the operator who turns the switch on finds them next to it; when the file sets the switch
to true, each setting must have a value (an empty `Key=`, or one that interpolates to empty, fails, as the service
refuses it).

A service with no `env_file:` passes its settings inline (`environment:` with `${VAR:-default}`), and the operator
fills the variables from the stack's example: docker-compose.<name>.yml reads .env.<name>.example next to it
(docker-compose.yml and compose.yml read .env.example). Each required key the service sets inline is interpolated with
that example as given. It fails when the value is a default the check refuses besides an empty one (`key ==
"value"` in the production block, alone or together with other keys: `string.Equals(x, "admin", ...) &&
string.Equals(y, "admin", ...)`, or for the service key a key ServiceKeyPolicy refuses, one it lists in ShippedKeys or
one shorter than its MinimumBytes: `${VAR:-default}` falls back to it also when the example leaves VAR empty, so the
stack must refuse to start without VAR, `${VAR:?...}`, instead); when compose refuses
to start without a variable (`${VAR:?...}`) the example has no line for; or when the value is empty and the example
has no line for its variable; or when the value is empty, the check refuses an empty value of that key
(`string.IsNullOrEmpty(x)` in the production block, not as a condition) and only `${VAR:?...}` makes compose refuse
it first (`${VAR}`, `${VAR:-}` and `${VAR?...}` start the service empty when the example leaves VAR empty). Otherwise
a variable the example lists, set, empty or commented out, is the operator's to fill, as an empty `Key=` in an
env_file is.

A key such a service leaves out is not left to the service's own default when the check refuses that default. It fails:
  - when the key is needed whatever else is set, appsettings.json gives it no value the check takes, and the check
    refuses it empty (the service key) or refuses the literal the code falls back to (`?? new[] { "*" }` with
    `x.Contains("*")`: CORS_ORIGINS);
  - when the key is needed only while another has a value (the AMI user and password, while the host is set), and that
    other value comes from appsettings.json or from the file itself. Setting the pair, or the host empty, fixes it;
  - when the file takes that other value from a variable the example leaves empty: each dependent key must come from
    variables the example lists, or an operator who fills the host has nowhere to put the credentials. A host variable
    compose requires (`${VAR?...}`) must be in the example too.
A key with no value (`KEY` alone, passed through from the shell) counts as left out: compose does not stop without it.
Any other required key the service does not set inline, and the switch settings, are left to the service's own defaults.
A service with neither `build:` nor `image:` is an overlay: what it leaves out is left to the file it is layered on, and
a value it does set fails when the check refuses it. It is recognised by its name, which another file gives a service.
Each failure line names the file, the service, the setting, where the code requires it and what to add.

The production block hands the service key to `ServiceKeyPolicy.RefusalFor(x)`; the policy's lists are read from
src/Verbara.Platform.Api/ServiceKeyPolicy.cs (`MinimumBytes = N`, the string literals of `ShippedKeys = [...]`).

Limits: an overlay that names an image is checked as a stack of its own, so it repeats the settings of its base
(docker/docker-compose.soak-aot.yml does); DOTNET_ENVIRONMENT is not read. A code default is seen only as a string literal after `??` in the statement that reads the key. A key is found
only through the `builder.Configuration["Key"]` indexer; a refusal that reads its key with
GetValue, GetConnectionString or GetSection is not seen. Refusals outside the production block (such as the Api's
ConnectionStrings:Postgres) are left to scripts/check-compose-postgres-password.py.

Exit codes:
  0  pass
  1  a service's env file lacks a setting the service refuses to start without
  2  usage error, a file that cannot be read, the production block or a required key not found, or no service checked
"""
import argparse
import glob
import importlib.util
import json
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.normpath(os.path.join(_HERE, os.pardir))

# Compose loading and interpolation are shared with the other compose guards, so all of them read a stack the same way.
_spec = importlib.util.spec_from_file_location("check_asterisk_realtime", os.path.join(_HERE, "check-asterisk-realtime.py"))
_compose = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_compose)
interpolate = _compose.interpolate
Refused = _compose.Refused
InputError = _compose.InputError
load = _compose.load
_env = _compose._env

_EXIT_FAIL = 1
_EXIT_INPUT = 2

API_PROGRAM = os.path.join("src", "Verbara.Platform.Api", "Program.cs")
API_APPSETTINGS = os.path.join("src", "Verbara.Platform.Api", "appsettings.json")
API_SERVICE_KEY_POLICY = os.path.join("src", "Verbara.Platform.Api", "ServiceKeyPolicy.cs")

# Each service the stacks run: its source folder, the Dockerfile it is built from (relative to the repository root)
# and the pattern of its published image name.
SERVICES = {
    "api": (os.path.join("src", "Verbara.Platform.Api"), "Dockerfile", re.compile(r"(?:^|[/-])api(?:[:@]|$)")),
    "mail": (os.path.join("src", "Verbara.Platform.Mail"), os.path.join("src", "Verbara.Platform.Mail", "Dockerfile.mail"),
             re.compile(r"(?:^|[/-])mail(?:[:@]|$)")),
    "realtime": (os.path.join("src", "Verbara.Platform.Realtime"),
                 os.path.join("src", "Verbara.Platform.Realtime", "Dockerfile.realtime"),
                 re.compile(r"(?:^|[/-])realtime(?:[:@]|$)")),
    "renderer": (os.path.join("src", "Verbara.Platform.Renderer"),
                 os.path.join("src", "Verbara.Platform.Renderer", "Dockerfile.renderer"),
                 re.compile(r"(?:^|[/-])renderer(?:[:@]|$)")),
}

_ENV_LINE = re.compile(r"^\s*(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$")
_PRODUCTION_IF = re.compile(r"if\s*\(\s*app\.Environment\.IsProduction\(\)\s*\)\s*\{")
_CONFIG_VAR = re.compile(r"\bvar\s+(\w+)\s*=\s*builder\.Configuration\[\"([^\"]+)\"\]")
_CONFIG_READ = re.compile(r"builder\.Configuration\[\"([^\"]+)\"\]")
_TRIGGER_IF = re.compile(r"if\s*\(\s*!\s*string\.IsNullOr(?:Empty|WhiteSpace)\(\s*(\w+)\s*\)\s*\)\s*\{")
_IDENT = re.compile(r"\b[A-Za-z_]\w*\b")
_LINE_COMMENT = re.compile(r"^[ \t]*//.*$", re.MULTILINE)
_STRING = re.compile(r'"(?:[^"\\\n]|\\.)*"')
_COMMENTED_ENV_LINE = re.compile(r"^\s*#\s*(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*=")
_SWITCH_KEY = re.compile(r"\bconst\s+string\s+SwitchKey\s*=\s*\"([^\"]+)\"")
_REQUIRE = re.compile(r"\bRequire\(\s*\w+\s*,\s*\$?\"([^\"]+)\"")
_INDEX = re.compile(r"\{[^}]*\}")
_REFUSED_LITERAL = re.compile(r"\b(\w+)\s*==\s*\"([^\"]*)\"")
_EQUALS = r'string\.Equals\(\s*(\w+)\s*,\s*"([^"]*)"[^()]*\)'
_EQUALS_CALL = re.compile(_EQUALS)
_REFUSED_TOGETHER = re.compile(rf"if\s*\(\s*({_EQUALS}(?:\s*&&\s*{_EQUALS})*)\s*\)")
_REFUSED_EMPTY = re.compile(r"(!\s*)?\bstring\.IsNullOr(?:Empty|WhiteSpace)\(\s*(\w+)\s*\)")
_REFUSED_ITEM = re.compile(r"(!\s*)?\b(\w+)\.Contains\(\s*\"([^\"]+)\"")
_SPLIT = re.compile(r"\.Split\(\s*(?:'(.)'|\"(.)\")")
_POLICY_CALL = re.compile(r"\bServiceKeyPolicy\.RefusalFor\(\s*(\w+)\s*\)")
_POLICY_MINIMUM = re.compile(r"\bMinimumBytes\s*=\s*(\d+)\s*;")
_POLICY_SHIPPED = re.compile(r"\bShippedKeys\s*=\s*\[(.*?)\]\s*;", re.DOTALL)
_VARIABLE = re.compile(r"\$(?:\{([A-Za-z_][A-Za-z0-9_]*)|([A-Za-z_][A-Za-z0-9_]*))")


class Requirement:
    """One setting a service refuses to start without; `when` is a key that must have a value for it to apply, and
    `switch` a key whose true value it applies under (the env file must still list it while the switch is off)."""

    def __init__(self, key, where, when=None, production=False, switch=None, refused=(), refuses_empty=False,
                 shipped=(), min_bytes=0, refused_items=(), separator=None, fallbacks=()):
        self.key = key
        self.where = where
        self.when = when
        self.production = production
        self.switch = switch
        self.refused = frozenset(refused)  # values the check refuses besides an empty one (a built-in default)
        self.refuses_empty = refuses_empty  # the check tests it with string.IsNullOrEmpty (not as a condition)
        self.shipped = frozenset(shipped)  # keys ServiceKeyPolicy refuses as shipped by this repository
        self.min_bytes = min_bytes  # ServiceKeyPolicy's minimum length in UTF-8 bytes, 0 when no policy applies
        self.refused_items = tuple(refused_items)  # texts the check refuses the value to contain (`x.Contains("*")`)
        self.separator = separator  # the code splits the value on it, so Contains compares whole items
        self.refused_together = []  # {key: value} sets the check refuses when every key has its value
        # The code falls back to a literal (`?? "literal"`) the check refuses: leaving the key out stops the service.
        self.default_refused = any(f and self.refusal(f) for f in fallbacks)

    def refusal(self, value):
        """Why the production check refuses this non-empty value, as words after the setting's name, or None. The
        value itself is never part of the answer."""
        if value in self.refused:
            return "at the built-in default"
        if value in self.shipped:
            return "set to a key this repository has shipped"
        if self.min_bytes and len(value.encode("utf-8")) < self.min_bytes:
            return f"shorter than {self.min_bytes} bytes"
        held = value.split(self.separator) if self.separator else value
        for item in self.refused_items:
            if item in held:
                return f"containing '{item}'"
        return None

    @property
    def filled_with(self):
        """What the operator fills the key with, as words in a fix."""
        return "a generated key (openssl rand -hex 32)" if self.shipped or self.min_bytes else "a value it accepts"

    @property
    def env_name(self):
        return self.key.replace(":", "__")


def _read(path):
    try:
        with open(path, encoding="utf-8") as fh:
            return fh.read()
    except OSError as e:
        raise InputError(f"cannot read {path}: {e}") from e


def _block(text, brace):
    """Returns (start, end) of the body of the `{` at index `brace`."""
    depth = 0
    for i in range(brace, len(text)):
        if text[i] == "{":
            depth += 1
        elif text[i] == "}":
            depth -= 1
            if depth == 0:
                return brace + 1, i
    raise InputError(f"unbalanced braces after offset {brace}")


def _line_of(text, index):
    return text.count("\n", 0, index) + 1


def _statement(text, start):
    """The statement at `start`, up to its `;` outside a string."""
    masked = _STRING.sub(lambda m: " " * len(m.group(0)), text[start:])
    end = masked.find(";")
    return text[start:start + end] if end >= 0 else text[start:]


def api_production_requirements(root):
    """The keys the Api's production check refuses to start without, read from Program.cs."""
    path = os.path.join(root, API_PROGRAM)
    raw = _read(path)
    text = _LINE_COMMENT.sub(lambda m: " " * len(m.group(0)), raw)  # keeps offsets, so line numbers stay true
    m = _PRODUCTION_IF.search(text)
    if m is None:
        raise InputError(f"{API_PROGRAM}: no `if (app.Environment.IsProduction())` block found")
    start, end = _block(text, m.end() - 1)
    body = text[start:end]
    # A variable set from one configuration key: inside the block first, then anywhere in the file before it.
    var_keys = {}
    for vm in _CONFIG_VAR.finditer(text[:end]):
        var_keys.setdefault(vm.group(1), (vm.group(2), vm.start()))
    for vm in _CONFIG_VAR.finditer(body):
        var_keys[vm.group(1)] = (vm.group(2), start + vm.start())
    # `if (!string.IsNullOrEmpty(x)) { ... }`: x is a condition, the block's keys apply only while x has a value.
    triggers = []
    for tm in _TRIGGER_IF.finditer(body):
        var = tm.group(1)
        if var in var_keys:
            t_start, t_end = _block(body, tm.end() - 1)
            triggers.append((var_keys[var][0], start + t_start, start + t_end))
    trigger_keys = {t[0] for t in triggers}

    def condition(offset):
        return next((key for key, s, e in triggers if s <= offset < e), None)

    found = {}
    code = _STRING.sub(lambda s_: " " * len(s_.group(0)), body)  # a word inside a message is not a variable
    for im in _IDENT.finditer(code):
        var = im.group(0)
        if var not in var_keys:
            continue
        key, defined_at = var_keys[var]
        if key in trigger_keys:
            continue
        offset = start + im.start()
        found.setdefault(key, (condition(offset), _line_of(raw, defined_at)))
    for cm in _CONFIG_READ.finditer(body):
        key = cm.group(1)
        if key not in trigger_keys and key not in found:
            offset = start + cm.start()
            found[key] = (condition(offset), _line_of(raw, offset))
    if not found:
        raise InputError(f"{API_PROGRAM}: the production block reads no configuration key")
    # `x == "value"`: the check refuses that value of x's key as it refuses an empty one (the built-in default).
    refused = {}
    for lm in _REFUSED_LITERAL.finditer(body):
        if lm.group(1) in var_keys:
            refused.setdefault(var_keys[lm.group(1)][0], set()).add(lm.group(2))
    # `x.Contains("value")`: the check refuses a value that holds it, as one whole item when the code splits the value.
    refused_items = {}
    for cm in _REFUSED_ITEM.finditer(body):
        if not cm.group(1) and cm.group(2) in var_keys:
            refused_items.setdefault(var_keys[cm.group(2)][0], []).append(cm.group(3))
    separators, fallbacks = {}, {}
    for key, defined_at in var_keys.values():
        statement = _statement(text, defined_at)
        split = _SPLIT.search(statement)
        separators[key] = (split.group(1) or split.group(2)) if split else None
        fallbacks[key] = [m_.group(0)[1:-1] for m_ in _STRING.finditer(statement.partition("??")[2])]
    # `string.IsNullOrEmpty(x)` (not negated, so not a condition): the check refuses an empty value of x's key.
    refuses_empty = {var_keys[em.group(2)][0] for em in _REFUSED_EMPTY.finditer(body)
                     if not em.group(1) and em.group(2) in var_keys}
    # `ServiceKeyPolicy.RefusalFor(x)`: the check also refuses x's key when the policy lists it or it is too short.
    policy = {}
    for pm in _POLICY_CALL.finditer(body):
        if pm.group(1) in var_keys:
            policy[var_keys[pm.group(1)][0]] = service_key_policy(root)
    requirements = [Requirement(key, f"the production check, {API_PROGRAM.replace(os.sep, '/')}:{line}", when, production=True,
                                refused=refused.get(key, ()), refuses_empty=key in refuses_empty,
                                shipped=policy.get(key, ((), 0))[0], min_bytes=policy.get(key, ((), 0))[1],
                                refused_items=refused_items.get(key, ()), separator=separators.get(key),
                                fallbacks=fallbacks.get(key, ()))
                    for key, (when, line) in sorted(found.items())]
    # `if (string.Equals(x, "admin", ...) && string.Equals(y, "admin", ...))`: refused only together. Judged once, with
    # the first key.
    for tm in _REFUSED_TOGETHER.finditer(body):
        together = {var_keys[var][0]: value for var, value in _EQUALS_CALL.findall(tm.group(1)) if var in var_keys}
        first = next((req for req in requirements if req.key in together), None)
        if first is not None and len(together) == len(_EQUALS_CALL.findall(tm.group(1))):
            first.refused_together.append(together)
    return requirements


def service_key_policy(root):
    """(shipped keys, minimum bytes) read from ServiceKeyPolicy.cs."""
    raw = _read(os.path.join(root, API_SERVICE_KEY_POLICY))
    text = _LINE_COMMENT.sub("", raw)
    minimum = _POLICY_MINIMUM.search(text)
    shipped = _POLICY_SHIPPED.search(text)
    if minimum is None or shipped is None:
        raise InputError(f"{API_SERVICE_KEY_POLICY}: no `MinimumBytes = N;` or `ShippedKeys = [...];` found")
    keys = [m.group(0)[1:-1] for m in _STRING.finditer(shipped.group(1))]
    return keys, int(minimum.group(1))


def switch_requirements(root, folder):
    """Settings a service refuses to start without while a switch is true, as `Section:Property` keys."""
    out = []
    files = sorted(glob.glob(os.path.join(root, folder, "**", "*.cs"), recursive=True))
    files = [f for f in files if os.sep + "obj" + os.sep not in f and os.sep + "bin" + os.sep not in f]
    for path in files:
        raw = _read(path)
        text = _LINE_COMMENT.sub(lambda m: " " * len(m.group(0)), raw)
        requires = list(_REQUIRE.finditer(text))
        if not requires:
            continue
        rel = os.path.relpath(path, root).replace(os.sep, "/")
        switch = _SWITCH_KEY.search(text)
        if switch is None:
            raise InputError(f"{rel}:{_line_of(text, requires[0].start())}: Require(...) names a setting, and the file "
                             f"has no `const string SwitchKey` saying which switch it is required under")
        for rm in requires:
            key = _INDEX.sub("0", rm.group(1))
            out.append(Requirement(key, f"{rel}:{_line_of(text, rm.start())}", switch=switch.group(1)))
    return out


def _appsettings_value(root, key):
    try:
        model = json.loads(_read(os.path.join(root, API_APPSETTINGS)))
    except ValueError as e:
        raise InputError(f"{API_APPSETTINGS}: {e}") from e
    node = model
    for part in key.split(":"):
        if not isinstance(node, dict):
            return None
        node = next((v for k, v in node.items() if k.lower() == part.lower()), None)
    return None if node is None or isinstance(node, (dict, list)) else str(node)


def _resolve(services, name, path, seen=()):
    """The service with what it `extends:` merged under it. Only what this check reads is merged."""
    service = services.get(name)
    if not isinstance(service, dict) or not service.get("extends"):
        return service
    ref = service["extends"]
    base_name = ref if isinstance(ref, str) else str(ref.get("service") or name)
    base_file = None if isinstance(ref, str) else ref.get("file")
    base_path = os.path.normpath(os.path.join(os.path.dirname(path), str(base_file))) if base_file else path
    seen = seen + ((path, name),)
    if os.path.dirname(base_path) != os.path.dirname(path) or (base_path, base_name) in seen:
        raise InputError(f"{path}: {name} extends {base_name} of {base_path}; a loop, or a file in another directory, "
                         f"is not read")
    base_services = services if base_path == path else load(base_path)
    if not isinstance(base_services.get(base_name), dict):
        raise InputError(f"{path}: {name} extends {base_name}, which {base_path} does not have")
    base = _resolve(base_services, base_name, base_path, seen)
    merged = {**base, **service, "environment": {**_env(base), **_env(service)}}
    merged["env_file"] = list(_env_file_paths(base)) + list(_env_file_paths(service))
    return merged


def _is_overlay(service):
    return not service.get("build") and not service.get("image")


def _in_production(environment):
    return (environment or "production").lower() == "production"  # IsProduction() ignores the case


def _kind(service, compose_dir, root, variables=None):
    build = service.get("build")
    if build is not None and not isinstance(build, (str, dict)):
        build = None  # `build: !reset []` in an overlay: the image below decides
    if build is not None:
        context = build if isinstance(build, str) else str(build.get("context") or ".")
        dockerfile = "Dockerfile" if isinstance(build, str) else str(build.get("dockerfile") or "Dockerfile")
        built = os.path.normpath(os.path.join(compose_dir, context, dockerfile))
        for kind, (_, dockerfile_rel, _) in SERVICES.items():
            if built == os.path.normpath(os.path.join(root, dockerfile_rel)):
                return kind
        return None
    try:
        image = interpolate(service.get("image"), variables or {}) or ""
    except Refused:
        image = ""  # only whoever runs compose knows it
    for kind, (_, _, pattern) in SERVICES.items():
        if pattern.search(image):
            return kind
    return None


def _env_file_paths(service):
    entries = service.get("env_file") or []
    if not isinstance(entries, list):
        entries = [entries]
    for entry in entries:
        yield str(entry.get("path", "")) if isinstance(entry, dict) else str(entry)


def _read_env_file(path):
    keys = {}
    for line in _read(path).splitlines():
        m = _ENV_LINE.match(line)
        if m:
            keys[m.group(1).lower()] = m.group(2).strip()
    return keys


def _read_commented_keys(path):
    keys = set()
    for line in _read(path).splitlines():
        m = _COMMENTED_ENV_LINE.match(line)
        if m:
            keys.add(m.group(1).lower())
    return keys


def stack_example(path):
    """The `.env` example of a stack that passes its settings inline: docker-compose.<name>.yml reads
    .env.<name>.example next to it (docker-compose.yml and compose.yml read .env.example), or None."""
    base = os.path.basename(path)
    m = re.match(r"^(?:docker-)?compose(?:\.(.+))?\.ya?ml$", base)
    if m is None:
        return None
    example = os.path.join(os.path.dirname(path), f".env.{m.group(1)}.example" if m.group(1) else ".env.example")
    return example if os.path.isfile(example) else None


def _read_variables(path):
    """(values, listed) of an env file as compose interpolates it: names keep their case; `listed` also holds the
    names on a commented line (`# NAME=`)."""
    values, listed = {}, set()
    for line in _read(path).splitlines():
        m = _ENV_LINE.match(line)
        if m:
            value = m.group(2).strip()
            if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
                value = value[1:-1]
            values[m.group(1)] = value
            listed.add(m.group(1))
            continue
        m = _COMMENTED_ENV_LINE.match(line)
        if m:
            listed.add(m.group(1))
    return values, listed


def check_inline(rel, name, kind, service, root, requirements, example):
    """A service that passes its settings inline (`environment:` with `${VAR:-default}`), interpolated with the stack's
    example as an operator copies it. Returns (checked, failure lines); a setting the service does not set inline is
    left to its own default unless the production check refuses that default."""
    env = {str(k).lower(): (str(k), None if v is None else str(v)) for k, v in _env(service).items()}
    values, listed = _read_variables(example) if example else ({}, set())
    shown = os.path.relpath(example, root).replace(os.sep, "/") if example else None
    example_name = shown or f"the stack's .env example (.env.<name>.example next to {rel})"

    def value_of(raw):
        try:
            return interpolate(raw, values)
        except Refused:
            return None  # compose refuses to start without it, so it has a value whenever the service runs

    def effective(key):
        name_ = key.replace(":", "__").lower()
        return value_of(env[name_][1]) if name_ in env else _appsettings_value(root, key) if kind == "api" else None

    environment = value_of(env.get("aspnetcore_environment", (None, ""))[1] or "")
    checked = False
    failures = []
    for req in requirements.get(kind, []):
        if req.switch is not None:
            continue
        if req.production and not _in_production(environment):
            continue
        default = _appsettings_value(root, req.key) if kind == "api" else None
        if req.when is not None:
            applies, found = check_condition(rel, name, req, env, values, listed, example_name, default,
                                             _appsettings_value(root, req.when) if kind == "api" else None)
            checked = checked or applies or bool(found)
            failures += [line for line in found if line not in failures]  # one host, several dependent keys
            if not applies or found:
                continue
        elif env.get(req.env_name.lower(), (None, None))[1] is None:
            # Not set inline (or passed through from a shell that may not have it) and no env_file: the service starts on appsettings' value, else on the code's default.
            if req.refusal(default) if default else req.refuses_empty or (default is None and req.default_refused):
                checked = True
                why = ", whose own default it refuses" if req.default_refused else ""
                failures.append(f"{rel}: {name} refuses to start without {req.env_name}{why} ({req.where}), and {rel} "
                                f"does not set it{' to a value' if req.env_name.lower() in env else ''}; set it inline from a variable compose refuses to start without "
                                f"(${{VAR:?...}}) and list that variable in {example_name}")
            continue
        checked = True
        raw = env[req.env_name.lower()][1]
        if raw is None:
            continue  # `KEY` with no value: passed through from the shell that runs compose
        failures += _check_together(rel, name, req, effective)
        names = [a or b for a, b in _VARIABLE.findall(raw)]
        unlisted = [n for n in names if n not in listed]
        where = shown or f"no .env example next to {rel}"
        try:
            value = interpolate(raw, values)
        except Refused as e:
            if str(e) not in listed:
                failures.append(f"{rel}: {name} sets {req.env_name} from {e} ({req.where}), compose refuses to start "
                                f"without {e}, and {where} has no {e} line; add {e}= to "
                                f"{shown or 'the stack' + chr(39) + 's .env example'} with a comment on what it is")
            continue
        bare = value.strip().strip("\"'")
        refusal = req.refusal(bare) if bare else None
        if refusal is not None and bare not in req.refused:
            if not names:
                fix = "set it from a variable the stack's .env example names, ${VAR:?...}"
            elif re.search(r"\$\{" + re.escape(names[0]) + r":\?", raw):
                fix = (f"leave {names[0]}= empty in {example_name} for the operator to fill with "
                       f"{req.filled_with}")
            else:
                fix = (f"make compose refuse to start without {names[0]} (${{{names[0]}:?...}}), list {names[0]}= in "
                       f"{example_name} and fill it with {req.filled_with}")
            failures.append(f"{rel}: {name} refuses to start with {req.env_name} {refusal} ({req.where}), and {rel} "
                            f"sets it that way (read with {where}); {fix}")
        elif value in req.refused:
            fix = (f"make compose refuse to start without {names[0]} (${{{names[0]}:?...}}) and add {names[0]}= to "
                   f"{shown or 'the stack' + chr(39) + 's .env example'}, with a comment on what it is") if names \
                else f"set {req.env_name} from a variable the stack's .env example names"
            failures.append(f"{rel}: {name} refuses to start with {req.env_name} at the built-in default "
                            f"({req.where}), and {rel} sets it to that default from {where}; {fix}")
        elif not value.strip().strip("\"'") and names and not unlisted and req.refuses_empty:
            # The example lists the variable and leaves it empty: copied unchanged, it starts the service with the
            # setting empty, which the check refuses. Only `${VAR:?...}` makes compose refuse an empty VAR first.
            empty = ", ".join(names)
            failures.append(f"{rel}: {name} refuses to start with {req.env_name} empty ({req.where}), and {where} "
                            f"leaves {empty} empty, so the example copied unchanged starts it empty; make compose "
                            f"refuse to start without {names[0]} (${{{names[0]}:?...}})")
        elif not value.strip().strip("\"'") and (not names or unlisted):
            missing = ", ".join(unlisted) or req.env_name
            failures.append(f"{rel}: {name} refuses to start without {req.env_name} ({req.where}), {rel} sets it "
                            f"empty, and {where} has no {missing} line; add {missing}= to it with a comment on what "
                            f"it is")
    return checked, failures


def _check_together(rel, name, req, effective):
    """Values the check refuses only together (the development AMI credentials). `effective` gives a key's value."""
    return [f"{rel}: {name} refuses to start with {' and '.join(k.replace(':', '__') for k in together)} at the values "
            f"the production check refuses together ({req.where}); set them from variables the operator fills"
            for together in req.refused_together if all(effective(k) == v for k, v in together.items())]


def check_overlay(rel, name, kind, service, requirements):
    """An overlay (neither `build:` nor `image:`): only the values it sets are judged, its base carries the rest."""
    env = {str(k).lower(): None if v is None else str(v) for k, v in _env(service).items()}
    failures = []

    def value_of(raw):
        try:
            return interpolate(raw, {})
        except Refused:
            return None

    if not _in_production(value_of(env.get("aspnetcore_environment"))):
        return failures
    for req in requirements.get(kind, []):
        raw = env.get(req.env_name.lower())
        value = value_of(raw)
        if value is None or not req.production:
            continue
        bare = value.strip().strip("\"'")
        # An empty value is refused whatever the base sets only when the key has no condition; one from a variable is
        # the operator's to fill.
        refusal = req.refusal(bare) if bare else \
            "empty" if req.refuses_empty and req.when is None and not _VARIABLE.search(raw) else None
        if refusal:
            failures.append(f"{rel}: {name} refuses to start with {req.env_name} {refusal} ({req.where}), and {rel} "
                            f"sets it that way over the stack it is layered on; leave it out, or set {req.filled_with}")
    return failures


def check_condition(rel, name, req, env, values, listed, example_name, default, when_default):
    """A key needed only while another (`req.when`, the AMI host) has a value. Returns (applies, failure lines): applies
    when the key is set inline and the other one has a value in the file as copied, so its own value must be judged."""
    when_name = req.when.replace(":", "__")
    when = env.get(when_name.lower())
    needs = f"{rel}: {name} refuses to start without {req.env_name} while {when_name} is set ({req.where})"
    variables = []
    if when is None:
        when_set = bool(when_default)
    else:
        variables = [a or b for a, b in _VARIABLE.findall(when[1] or "")]
        try:
            when_set = when[1] is None or bool(interpolate(when[1], values))
        except Refused as e:
            when_set = True
            if str(e) not in listed:
                return False, [f"{rel}: {name} sets {when_name} from {e}, compose refuses to start without {e}, and "
                               f"{example_name} has no {e} line; add {e}= to it with a comment on what it is"]
    if not when_set and not variables:
        return False, []
    nowhere = (f"{when_name} comes from {', '.join(variables)}, so an operator who fills it must find this one next to "
               f"it; set it from a variable and list that variable in {example_name}")
    if req.env_name.lower() not in env:
        if default:
            return False, []
        if variables:
            fix = nowhere
        else:
            source = f"{API_APPSETTINGS.replace(os.sep, '/')} sets {when_name}; " if when is None else ""
            fix = (f"{source}set {req.env_name} from a variable listed in {example_name}, or set {when_name} empty to "
                   f"run without it")
        return False, [f"{needs}, and {rel} does not set it; {fix}"]
    if when_set:
        return True, []
    raw = env[req.env_name.lower()][1]
    if raw is None:
        return False, []  # `KEY` with no value: passed through from the shell that runs compose
    names = [a or b for a, b in _VARIABLE.findall(raw)]
    unlisted = [n for n in names if n not in listed]
    if names and not unlisted:
        return False, []
    got = f"takes it from {', '.join(unlisted)}, which {example_name} does not list" if unlisted else "fixes its value"
    return False, [f"{needs}, and {rel} {got}; {nowhere}"]


def check_service(rel, name, service, compose_dir, root, requirements, example=None, kinds=None):
    """Returns (checked, failure lines) for one service. `kinds` names what a service of each name runs elsewhere."""
    kind = _kind(service, compose_dir, root, _read_variables(example)[0] if example else {})
    files = list(_env_file_paths(service))
    if kind is None and _is_overlay(service):
        return False, check_overlay(rel, name, (kinds or {}).get(name), service, requirements)
    if kind is None:
        if service.get("build"):
            return False, []
        keys = {str(k).lower() for k in _env(service)}
        named = [r.env_name for r in requirements["api"] if r.production and r.when is None and r.env_name.lower() in keys]
        if not named or not _VARIABLE.search(str(service.get("image"))):
            return False, []
        return False, [f"{rel}: {name} sets {named[0]}, and its image {service['image']} does not say which service it "
                       f"runs, so its start-up settings cannot be checked; give the variable a default that names the "
                       f"image (${{VAR:-ghcr.io/verbara/platform/api:<tag>}})"]
    if not files:
        return check_inline(rel, name, kind, service, root, requirements, example)
    seen = {}
    commented = set()
    shown = []
    missing = []
    for entry in files:
        path = os.path.normpath(os.path.join(compose_dir, entry))
        found = next((p for p in (path, path + ".example") if os.path.isfile(p)), None)
        if found is None:
            missing.append(os.path.relpath(path, root).replace(os.sep, "/"))
            continue
        shown.append(os.path.relpath(found, root).replace(os.sep, "/"))
        seen.update(_read_env_file(found))
        commented |= _read_commented_keys(found)
    from_file = dict(seen)
    inline = {str(k).lower(): None if v is None else str(v) for k, v in _env(service).items()}
    seen.update(inline)
    if missing and not shown:
        return True, [f"{rel}: {name} reads its settings from {', '.join(missing)}, which is not in the tree, nor its "
                      f".example, so nothing shows the operator what {name} needs to start"]
    try:
        environment = interpolate(seen.get("aspnetcore_environment") or "", {})
    except Refused:
        environment = ""

    def effective(key):
        raw = seen.get(key.replace(":", "__").lower())
        try:
            value = interpolate(raw, {}) if raw is not None else _appsettings_value(root, key) if kind == "api" else None
        except Refused:
            return None
        return value.strip().strip("\"'") if value else value

    failures = []
    switches_reported = set()
    for req in requirements.get(kind, []):
        if req.switch is not None:
            failures += _check_switched(rel, name, req, seen, commented, shown, switches_reported)
            continue
        if req.production and not _in_production(environment):
            continue
        if req.when is not None:
            value = seen.get(req.when.replace(":", "__").lower())
            if value is None:
                value = _appsettings_value(root, req.when) if kind == "api" else None
            if not value:
                continue
        if req.env_name.lower() in seen:
            failures += _check_env_file_value(rel, name, req, inline, from_file, shown)
            failures += _check_together(rel, name, req, effective)
            continue
        cond = f" while {req.when.replace(':', '__')} is set" if req.when else ""
        failures.append(f"{rel}: {name} refuses to start without {req.env_name}{cond} ({req.where}), and "
                        f"{', '.join(shown)} has no {req.env_name} line; add {req.env_name}= to it with a comment "
                        f"on what it is")
    return True, failures


def _check_env_file_value(rel, name, req, inline, from_file, shown):
    """A value set for a required key in a service with an env_file: inline in `environment:` (it wins) or in the env
    file. An empty one is the operator's placeholder in the env file, and hides the operator's value inline; a value the
    production check refuses fails."""
    key = req.env_name.lower()
    if key in inline:
        raw = inline[key]
        if raw is None:
            return []  # passed through from the shell that runs compose
        try:
            value = interpolate(raw, {})
        except Refused:
            return []  # compose refuses to start without the variable, so the operator supplies it
        source = f"{rel} sets it inline in {name}'s environment"
        if not raw.strip() and req.refuses_empty:
            return [f"{rel}: {name} refuses to start with {req.env_name} empty ({req.where}), and {source} that way, "
                    f"which wins over {', '.join(shown)}; remove the line"]
    else:
        value = from_file.get(key) or ""
        source = f"{', '.join(shown)} sets it"
    value = value.strip().strip("\"'")
    refusal = req.refusal(value) if value else None
    if refusal is None:
        return []
    return [f"{rel}: {name} refuses to start with {req.env_name} {refusal} ({req.where}), and {source} that way; "
            f"leave {req.env_name}= empty in the tracked file for the operator to fill with {req.filled_with}"]


def _has_value(seen, key):
    """A key with a non-empty value once interpolated. `KEY` with no `=` in `environment:` (None, passed through from
    the shell) and a `${X:?...}` that compose itself refuses to leave empty both count as set."""
    if key not in seen:
        return False
    raw = seen[key]
    if raw is None:
        return True
    try:
        value = interpolate(raw, {})
    except Refused:
        return True
    return value.strip().strip("\"'") != ""


def _check_switched(rel, name, req, seen, commented, shown, switches_reported):
    """A setting needed while a switch is true: listed (set or commented) next to the switch, set when it is on."""
    switch_env = req.switch.replace(":", "__")
    files = ", ".join(shown) or "the service's environment"
    out = []
    raw = seen.get(switch_env.lower())
    try:
        value = interpolate(raw, {}) if raw is not None else None
    except Refused:
        value = raw
    on = value is not None and value.strip().strip("\"'").lower() == "true"
    if raw is None and switch_env.lower() not in commented and switch_env not in switches_reported:
        switches_reported.add(switch_env)
        out.append(f"{rel}: {name} reads {switch_env}, and {files} has no {switch_env} line; add # {switch_env}=true "
                   f"to it, with the settings it needs (the first: {req.env_name}, {req.where})")
    key = req.env_name.lower()
    if on and not _has_value(seen, key):
        out.append(f"{rel}: {name} needs {req.env_name} while {switch_env} is true ({req.where}), and {files} sets "
                   f"{switch_env}=true with no {req.env_name} value; give {req.env_name} a value in it")
    elif not on and key not in seen and key not in commented:
        out.append(f"{rel}: {name} needs {req.env_name} while {switch_env} is true ({req.where}), and {files} has no "
                   f"{req.env_name} line; add # {req.env_name}= next to {switch_env} with a comment on what it is")
    return out


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=_ROOT, help="repository root (tests)")
    args = ap.parse_args(argv)
    root = os.path.abspath(args.root)
    failures = []
    checked = []
    try:
        requirements = {"api": api_production_requirements(root)}
        for kind, (folder, _, _) in SERVICES.items():
            requirements.setdefault(kind, [])
            requirements[kind] += switch_requirements(root, folder)
        files = sorted(set(
            glob.glob(os.path.join(root, "docker", "**", "*.yml"), recursive=True)
            + glob.glob(os.path.join(root, "docker", "**", "*.yaml"), recursive=True)
            + glob.glob(os.path.join(root, "docker-compose*.yml"))
            + glob.glob(os.path.join(root, "docker-compose*.yaml"))
            + glob.glob(os.path.join(root, "compose*.yml"))
            + glob.glob(os.path.join(root, "compose*.yaml"))))
        # What a service of each name runs, for the overlays, which do not say it.
        models, kinds = {}, {}
        for path in files:
            services = load(path)
            models[path] = {name: _resolve(services, name, path) for name in services}
            for name, service in models[path].items():
                if isinstance(service, dict):
                    kind = _kind(service, os.path.dirname(path), root)
                    if kind is not None:
                        kinds.setdefault(name, kind)
        for path in files:
            rel = os.path.relpath(path, root).replace(os.sep, "/")
            compose_dir = os.path.dirname(path)
            example = stack_example(path)
            for name, service in models[path].items():
                if not isinstance(service, dict):
                    continue
                was_checked, found = check_service(rel, name, service, compose_dir, root, requirements, example,
                                                   kinds)
                if was_checked:
                    checked.append(f"{rel}:{name}")
                failures += found
    except InputError as e:
        print(f"check-env-example-startup-settings: {e}", file=sys.stderr)
        return _EXIT_INPUT
    if not checked:
        print("check-env-example-startup-settings: no compose service under docker/ reads its settings from an "
              "env_file or sets a start-up setting inline", file=sys.stderr)
        return _EXIT_INPUT
    for line in failures:
        print(line)
    if failures:
        return _EXIT_FAIL
    def label(r):
        if r.switch:
            return f" (while {r.switch.replace(':', '__')} is true)"
        return f" (while {r.when.replace(':', '__')} is set)" if r.when else ""
    keys = sorted({r.env_name + label(r) for reqs in requirements.values() for r in reqs})
    print(f"check-env-example-startup-settings: {len(checked)} service(s) list every start-up setting ("
          + ", ".join(keys) + "): " + ", ".join(checked))
    return 0


if __name__ == "__main__":
    sys.exit(main())
