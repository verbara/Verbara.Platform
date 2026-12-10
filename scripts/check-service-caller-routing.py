#!/usr/bin/env python3
"""Service caller routing guard: Realtime and the mail service call the Api's service routes at its inside address.

Usage:
  check-service-caller-routing.py [--root DIR] [--rendered FILE]

The Api's service routes (/api/<version>/internal/..., /api/<version>/csat/responses/{email,sms}) answer only on the
Api's internal port (`Services:InternalPort`, 5001; 421 on any other port); every front door (nginx-gateway, the
scaling overlay's nginx-lb, the Web image) answers 404 for them.
Two callers reach them: Realtime's `platform-api-internal` client (`Services:PlatformApi:BaseUrl`) and the mail
service's CSAT reply forwarder, HttpCsatEmailCaptureForwarder (`CsatCapture:ApiBaseAddress`). Pointed at a front door,
the call fails; pointed at any other public address, the service key travels outside. So in what this repository ships
each of them is the inside address, and nothing else:

  1. Code: Realtime's fallback when the setting is unset (`builder.Configuration["Services:PlatformApi:BaseUrl"] ??
     "..."`, src/Verbara.Platform.Realtime/Program.cs) is the inside address, and the mail service still names
     `CsatCapture:ApiBaseAddress` (so a renamed setting is seen, not silently unchecked).
  2. Compose: in every compose file under docker/ and at the root, every service that sets one of the two settings
     in `environment:` sets it to the inside address, interpolated with the stack's .env example
     (docker-compose.<name>.yml reads .env.<name>.example next to it) and with no .env at all. A value compose
     refuses to start without (`${VAR:?...}`) fails: the operator would choose the address.
  3. Env files: every tracked `.env*` file (the operator's own `.env` is never read) that carries one of the two
     settings, on a live or a commented line (`# Key=value`, which the operator uncomments), carries the inside
     address or leaves it empty.
  4. Helm: `helm template` of infra/k8s/helm/platform (or --rendered FILE), once with the chart's defaults and once
     per other values*.yaml in the chart: every container env entry with one of the two settings has a literal `value:`
     naming the `platform-api-internal` Service the chart renders, by its single-label name, on that Service's port
     (http://platform-api-internal:<api.internalPort>). `valueFrom:` fails: it cannot be read here.
  5. No dot: every caller address read above (code, compose, env files, chart render) has a host with no dot, or an IP
     literal. The Api reads a tenant from the first label of a dotted Host before X-Tenant-Id, so a dotted address
     such as platform-api-internal.<ns>.svc.cluster.local would file every mail rating under a tenant of that name.
  6. The Api's binding: every service of a compose file that runs the Api (found by what it runs, never by its name:
     an `image:` whose repository is the Api's, such as ghcr.io/verbara/platform/api or verbara-platform-api, or a
     `build:` of the repository's root Dockerfile) binds the internal port in its `ASPNETCORE_URLS`, next to a public
     port, read with no .env and with the stack's .env example, and not on loopback only (localhost, 127.0.0.1,
     [::1]): the callers reach it over the compose network. A pinned image older than the internal port listens
     only where ASPNETCORE_URLS says, so the binding is explicit in every stack. Each file is checked on its own (an
     overlay is not merged with its base); an overlay service with neither `image:` nor `build:` is not checked.

The inside address in Compose is INSIDE below; it is compared exactly, a trailing "/" aside. The guard never widens
it on its own: a new inside address is a change to this file, with a test.

Exit codes:
  0  pass
  1  a caller points anywhere but the inside address
  2  usage error, no PyYAML, no helm, a render that fails, a file that cannot be read, or a code pattern not found
"""
import argparse
import importlib.util
import os
import ipaddress
import re
import subprocess
import sys
from urllib.parse import urlsplit

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.normpath(os.path.join(_HERE, os.pardir))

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

INSIDE = "http://platform-api:5001"
INTERNAL_PORT = 5001
INTERNAL_SERVICE = "platform-api-internal"
API_DOCKERFILE = "Dockerfile"  # the repository's root Dockerfile builds the Api
_API_IMAGE_REPO = re.compile(r"^(?:verbara[-_])?(?:platform[-_])?api(?:[-_]image)?$")

# The settings each caller reads, as configuration keys (`Section:Key`); compose and env files spell them `Section__Key`.
CALLERS = {
    "Services:PlatformApi:BaseUrl": "Realtime's service client (platform-api-internal)",
    "CsatCapture:ApiBaseAddress": "the mail service's CSAT reply forwarder (HttpCsatEmailCaptureForwarder)",
}
_ENV_NAMES = {k.replace(":", "__").lower(): k for k in CALLERS}

REALTIME_PROGRAM = os.path.join("src", "Verbara.Platform.Realtime", "Program.cs")
MAIL_FOLDER = os.path.join("src", "Verbara.Platform.Mail")
CHART = os.path.join("infra", "k8s", "helm", "platform")

_REALTIME_DEFAULT = re.compile(
    r'builder\.Configuration\[\s*"Services:PlatformApi:BaseUrl"\s*\]\s*\?\?\s*"([^"]*)"')
_ENV_LINE = re.compile(r"^\s*(#\s*)?(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$")


def _read(path):
    try:
        with open(path, encoding="utf-8") as fh:
            return fh.read()
    except (OSError, UnicodeDecodeError) as e:
        raise InputError(f"cannot read {path}: {e}") from e


def _inside(value):
    return value is not None and value.strip().strip("\"'").rstrip("/") == INSIDE


def _dotted(value):
    """True when the address's host has a dot and is no IP literal (the Api would read its first label as a tenant)."""
    text = str(value or "").strip().strip("\"'")
    try:
        host = urlsplit(text if "://" in text else f"http://{text}").hostname or ""
    except ValueError:
        return False
    if "." not in host:
        return False
    try:
        ipaddress.ip_address(host)
        return False
    except ValueError:
        return True


def _why(value):
    if _dotted(value):
        return (" (its host has a dot: the Api reads a tenant from the first label of a dotted Host before "
                "X-Tenant-Id, so use a single-label host)")
    return ""


def check_code(root):
    errors = []
    text = _read(os.path.join(root, REALTIME_PROGRAM))
    m = _REALTIME_DEFAULT.search(text)
    if m is None:
        raise InputError(f"{REALTIME_PROGRAM}: no `builder.Configuration[\"Services:PlatformApi:BaseUrl\"] ?? \"...\"` "
                         "found; the guard reads Realtime's fallback address from it")
    if not _inside(m.group(1)):
        errors.append(f"{REALTIME_PROGRAM.replace(os.sep, '/')}:{text.count(chr(10), 0, m.start()) + 1}: Realtime "
                      f"falls back to {m.group(1)!r} when Services__PlatformApi__BaseUrl is unset; use {INSIDE}"
                      f"{_why(m.group(1))}")
    found = False
    for dirpath, dirs, files in os.walk(os.path.join(root, MAIL_FOLDER)):
        dirs[:] = [d for d in dirs if d not in ("bin", "obj")]
        for name in files:
            if name.endswith(".cs") and '"CsatCapture:ApiBaseAddress"' in _read(os.path.join(dirpath, name)):
                found = True
    if not found:
        raise InputError(f"{MAIL_FOLDER}: no source names \"CsatCapture:ApiBaseAddress\"; the guard checks that "
                         "setting, so a rename needs this script updated")
    return errors


def _stack_example(path):
    m = re.match(r"^(?:docker-)?compose(?:\.(.+))?\.ya?ml$", os.path.basename(path))
    if m is None:
        return None
    example = os.path.join(os.path.dirname(path), f".env.{m.group(1)}.example" if m.group(1) else ".env.example")
    return example if os.path.isfile(example) else None


def _example_values(path):
    values = {}
    for line in _read(path).splitlines():
        m = _ENV_LINE.match(line)
        if m and not m.group(1):
            value = m.group(3).strip()
            if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
                value = value[1:-1]
            values[m.group(2)] = value
    return values


def compose_files(root):
    out = []
    for dirpath, _dirs, files in os.walk(os.path.join(root, "docker")):
        out += [os.path.join(dirpath, f) for f in files if f.endswith((".yml", ".yaml"))]
    out += [os.path.join(root, f) for f in os.listdir(root)
            if re.match(r"^(?:docker-)?compose.*\.ya?ml$", f)]
    return sorted(set(out))


def check_compose(root, path):
    rel = os.path.relpath(path, root).replace(os.sep, "/")
    example = _stack_example(path)
    contexts = [("no .env", {})]
    if example:
        contexts.append((os.path.relpath(example, root).replace(os.sep, "/"), _example_values(example)))
    errors, seen = [], 0
    for name, service in load(path).items():
        if not isinstance(service, dict):
            continue
        for key, raw in _env(service).items():
            setting = _ENV_NAMES.get(str(key).lower())
            if setting is None:
                continue
            seen += 1
            if raw is None:
                errors.append(f"{rel}: {name} passes {key} through from the shell; set it to {INSIDE} "
                              f"({CALLERS[setting]})")
                continue
            for where, values in contexts:
                try:
                    value = interpolate(raw, values)
                except Refused as e:
                    errors.append(f"{rel}: {name} reads {key} from {e}, which the operator must supply; set it to "
                                  f"{INSIDE} ({CALLERS[setting]})")
                    break
                if not _inside(value):
                    errors.append(f"{rel}: {name} sets {key} to {value!r} (read with {where}); {CALLERS[setting]} "
                                  f"calls the Api's service routes, which answer only at {INSIDE}{_why(value)}")
                    break
    api_count, api_errors = _check_api_binding(root, path, rel, contexts)
    return seen, errors + api_errors, api_count


def _strip_vars(raw):
    """An image reference with each `${VAR...}` read as its default, or as the variable's name when it has none."""
    def sub(m):
        rest = m.group(2) or ""
        for op in (":-", "-"):
            if rest.startswith(op):
                return rest[len(op):]
        return m.group(1)
    return re.sub(r"\$\{([A-Za-z_][A-Za-z0-9_]*)([^}]*)\}", sub, str(raw))


def api_source(root, path, service):
    """How a compose service runs the Api ('image ...' or 'build of Dockerfile'), or None when it does not."""
    image = service.get("image")
    if isinstance(image, str) and image.strip():
        ref = _strip_vars(image).strip().lower().split("@", 1)[0]
        repo = ref.rsplit("/", 1)[-1].split(":", 1)[0]
        if _API_IMAGE_REPO.match(repo):
            return f"image {image}"
    build = service.get("build")
    if isinstance(build, str) and build.strip():
        context, dockerfile = build, None
    elif isinstance(build, dict) and build:
        context, dockerfile = build.get("context") or ".", build.get("dockerfile")
    else:
        return None
    built = os.path.normpath(os.path.join(os.path.dirname(path), str(context), str(dockerfile or "Dockerfile")))
    if built == os.path.normpath(os.path.join(root, API_DOCKERFILE)):
        return f"a build of {API_DOCKERFILE}"
    return None


def _ports(urls):
    out = []
    for url in str(urls).split(";"):
        m = re.search(r":(\d+)/?\s*$", url.strip())
        out.append(int(m.group(1)) if m else None)
    return out


def _loopback(url):
    """Whether a listener address binds only the loopback interface (localhost, 127.x.y.z, [::1])."""
    host = urlsplit(url.strip()).hostname or ""
    if host.lower() == "localhost":
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def _check_api_binding(root, path, rel, contexts):
    errors, count = [], 0
    want = f"bind the internal port explicitly, e.g. ASPNETCORE_URLS=http://+:5000;http://+:{INTERNAL_PORT}"
    for name, service in load(path).items():
        if not isinstance(service, dict):
            continue
        how = api_source(root, path, service)
        if how is None:
            continue
        count += 1
        env = {str(k).lower(): v for k, v in _env(service).items()}
        if "aspnetcore_urls" not in env:
            errors.append(f"{rel}: {name} runs the Api ({how}) and sets no ASPNETCORE_URLS; an image older than the "
                          f"internal port listens only where it says, so {want}")
            continue
        raw = env["aspnetcore_urls"]
        if raw is None:
            errors.append(f"{rel}: {name} passes ASPNETCORE_URLS through from the shell; {want}")
            continue
        for where, values in contexts:
            try:
                value = interpolate(raw, values).strip().strip("\"'")
            except Refused as e:
                errors.append(f"{rel}: {name} reads ASPNETCORE_URLS from {e}, which the operator must supply; {want}")
                break
            ports = _ports(value)
            if INTERNAL_PORT not in ports or not any(p not in (None, INTERNAL_PORT) for p in ports):
                errors.append(f"{rel}: {name} runs the Api ({how}) with ASPNETCORE_URLS {value!r} (read with {where}), "
                              f"which does not bind both a public port and the internal port {INTERNAL_PORT}; {want}")
                break
            inner = [u for u, p in zip(value.split(";"), ports) if p == INTERNAL_PORT]
            if all(_loopback(u) for u in inner):
                errors.append(f"{rel}: {name} runs the Api ({how}) with ASPNETCORE_URLS {value!r} (read with {where}), "
                              f"which binds the internal port {INTERNAL_PORT} on loopback only, where no caller on the "
                              f"compose network reaches it; {want}")
                break
    return count, errors


def env_files(root):
    """Tracked `.env*` files; outside a git work tree (tests), every `.env*` file but a bare `.env`."""
    top = subprocess.run(["git", "-C", root, "rev-parse", "--show-toplevel"], capture_output=True, text=True,
                         check=False)
    if top.returncode == 0 and os.path.realpath(top.stdout.strip()) == os.path.realpath(root):
        r = subprocess.run(["git", "-C", root, "ls-files", "-z"], capture_output=True, text=True, check=False)
        if r.returncode != 0:
            raise InputError(f"git ls-files failed in {root}: {r.stderr.strip()}")
        names = [p for p in r.stdout.split("\0") if p]
        return sorted(os.path.join(root, p) for p in names if os.path.basename(p).startswith(".env"))
    out = []
    for dirpath, dirs, files in os.walk(root):
        dirs[:] = [d for d in dirs if d not in (".git", "node_modules", "bin", "obj")]
        out += [os.path.join(dirpath, f) for f in files if f.startswith(".env") and f != ".env"]
    return sorted(out)


def check_env_file(root, path):
    rel = os.path.relpath(path, root).replace(os.sep, "/")
    errors, seen = [], 0
    for number, line in enumerate(_read(path).splitlines(), 1):
        m = _ENV_LINE.match(line)
        if not m:
            continue
        setting = _ENV_NAMES.get(m.group(2).lower())
        if setting is None:
            continue
        seen += 1
        value = m.group(3).strip()
        if value and not _inside(value):
            state = "a commented line the operator uncomments" if m.group(1) else "a live line"
            errors.append(f"{rel}:{number}: {m.group(2)} is {value!r} on {state}; {CALLERS[setting]} calls the Api's "
                          f"service routes, which answer only at {INSIDE}{_why(value)}")
    return seen, errors


def render(root, chart, values=None):
    helm = os.environ.get("CHECK_SERVICE_CALLER_ROUTING_HELM", "helm")
    cmd = [helm, "template", chart] + (["-f", values] if values else [])
    try:
        r = subprocess.run(cmd, capture_output=True, text=True, cwd=root, check=False)
    except OSError as e:
        raise InputError(f"cannot run '{' '.join(cmd)}': {e}") from e
    if r.returncode != 0:
        raise InputError(f"'{' '.join(cmd)}' failed (exit {r.returncode}): {r.stderr.strip()}")
    return r.stdout


def _docs(text, where):
    try:
        import yaml
    except ImportError as e:
        raise InputError("PyYAML is not installed (pip install pyyaml)") from e
    try:
        return [d for d in yaml.safe_load_all(text) if isinstance(d, dict)]
    except yaml.YAMLError as e:
        raise InputError(f"{where}: not YAML: {e}") from e


def _containers(doc):
    spec = ((doc.get("spec") or {}).get("template") or {}).get("spec") or {}
    if doc.get("kind") == "CronJob":
        spec = ((((doc.get("spec") or {}).get("jobTemplate") or {}).get("spec") or {}).get("template") or {}) \
            .get("spec") or {}
    return list(spec.get("containers") or []) + list(spec.get("initContainers") or [])


def check_rendered(docs, where):
    service = next((d for d in docs if d.get("kind") == "Service"
                    and (d.get("metadata") or {}).get("name") == INTERNAL_SERVICE), None)
    if service is None:
        raise InputError(f"{where}: renders no Service named {INTERNAL_SERVICE}")
    ports = [str(p.get("port")) for p in (service.get("spec") or {}).get("ports") or []]
    allowed = {f"http://{INTERNAL_SERVICE}:{p}" for p in ports}
    errors, seen = [], 0
    for doc in docs:
        workload = f"{doc.get('kind')}/{(doc.get('metadata') or {}).get('name')}"
        for container in _containers(doc):
            for entry in container.get("env") or []:
                setting = _ENV_NAMES.get(str(entry.get("name", "")).lower())
                if setting is None:
                    continue
                seen += 1
                label = f"{where}: {workload} container {container.get('name')} {entry.get('name')}"
                if "value" not in entry:
                    errors.append(f"{label} is not a literal value; set `value:` to the {INTERNAL_SERVICE} Service "
                                  f"address ({CALLERS[setting]})")
                    continue
                value = str(entry.get("value") or "").strip().rstrip("/")
                if value not in allowed:
                    errors.append(f"{label} is {value!r}; {CALLERS[setting]} calls the Api's service routes, which "
                                  f"answer only at the {INTERNAL_SERVICE} Service ({', '.join(sorted(allowed))})"
                                  f"{_why(value)}")
    return seen, errors


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=_ROOT, help="repository root (tests)")
    ap.add_argument("--rendered", help="an already rendered chart (helm template output), instead of helm")
    args = ap.parse_args(argv)
    root = os.path.abspath(args.root)
    errors, counts = [], {"compose": 0, "env": 0, "helm": 0, "api": 0}
    try:
        errors += check_code(root)
        for path in compose_files(root):
            n, e, a = check_compose(root, path)
            counts["compose"] += n
            counts["api"] += a
            errors += e
        for path in env_files(root):
            n, e = check_env_file(root, path)
            counts["env"] += n
            errors += e
        if args.rendered:
            renders = [(args.rendered, _read(args.rendered))]
        else:
            chart = os.path.join(root, CHART)
            extra = sorted(f for f in os.listdir(chart) if re.match(r"^values.+\.ya?ml$", f))
            renders = [(f"helm template {CHART}", render(root, chart))]
            renders += [(f"helm template {CHART} -f {f}", render(root, chart, os.path.join(chart, f))) for f in extra]
        for where, text in renders:
            n, e = check_rendered(_docs(text, where), where)
            counts["helm"] += n
            errors += e
    except InputError as e:
        print(f"check-service-caller-routing: {e}", file=sys.stderr)
        return _EXIT_INPUT
    if errors:
        print("check-service-caller-routing: FAIL")
        for e in errors:
            print(f"  {e}")
        return _EXIT_FAIL
    if not counts["compose"] or not counts["helm"]:
        print("check-service-caller-routing: no compose service or Helm container sets a caller's address; the scan "
              "is broken", file=sys.stderr)
        return _EXIT_INPUT
    print(f"check-service-caller-routing: OK (Realtime and the mail service call {INSIDE}: "
          f"{counts['compose']} compose setting(s), {counts['env']} env file line(s), {counts['helm']} Helm env "
          f"entr(ies), and Realtime's fallback; {counts['api']} compose Api service(s) bind the internal port "
          f"{INTERNAL_PORT})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
