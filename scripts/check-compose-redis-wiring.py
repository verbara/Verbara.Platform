#!/usr/bin/env python3
"""Compose Redis wiring guard (evaluation-stacks-share-the-identity-keyring, design D3).

Usage:
  check-compose-redis-wiring.py [--root DIR] [--registry FILE] [--rendered RENDER FILE ...]

Every shipped compose stack that runs `platform-api` and `realtime` gives both hosts one Redis: the same event
backplane, the same signing-key pool and the same identity key prefix, with Redis started with the stack. A stack
that misses one of these starts a console that signs in and then never goes live (the hub refuses the Api's token,
or no Api event reaches it).

Discovery and classification. Every tracked `docker-compose*.yml` under `docker/`, at any depth (`git ls-files`, so
an untracked per-developer override is never scanned), must be registered in exactly one of BASES, OVERLAYS (each
with the bases it is rendered on) or EXEMPT (each with its reason). A file in none fails the guard as unclassified,
even one that renders and meets every rule: rendering alone classifies nothing.

Renders. Each base alone, and each base with each overlay registered on it, through
`docker compose -f <base> [-f <overlay>] config --format json`: the verdicts are the merged model's, not a file's text.

Rules on each render that has both `platform-api` and `realtime`:
  R1 the Api's ConnectionStrings__Redis is non-blank and equal to Realtime's;
  R2 the Api's ConnectionStrings__IdentityRedis is non-blank and equal to Realtime's effective identity Redis
     (its ConnectionStrings__IdentityRedis when the key is present, blank included, else its ConnectionStrings__Redis);
  R3 the Api's Identity__JwtKeyRotation__UseRotationPool is true (case-insensitive);
  R4 the effective Identity__Redis__KeyPrefix of both services is equal (the value when non-blank, else the default
     parsed from src/Verbara.Platform.Identity.Redis/RedisIdentityOptions.cs, so a code edit is seen);
  R5 a `redis` service without profiles and with an enabled healthcheck (present, not `disable: true`, its `test`
     neither ["NONE"] nor NONE), and the Api's depends_on.redis.condition == service_healthy. Compose drops a service
     whose profiles are all inactive before it prints the model, so when the default render has no `redis` the guard
     lists the render's profiles (`config --profiles`), renders again with each, and names the profile that brings
     `redis` back.
Rule on every render, whatever its services:
  R6 no service sets Redis__ConnectionString, and no env example the render reads assigns it (the hosts read
     ConnectionStrings__Redis).

Render environment. The render does not inherit the caller's environment: it gets PATH, HOME and Docker's own
DOCKER_*/COMPOSE_* client variables, every assignment of the env example of each file in the render
(`.env.<name>.example` beside `docker-compose.<name>.yml`; a non-empty value as written, an empty one a placeholder),
and RENDER_ENV's render-only values for a `${VAR:?}` no example supplies. No `.env` file is read (`--env-file` points
at an empty file), and a service's `env_file:` is pointed at the base's example by a temporary override
(`env_file: !override`), so a developer machine renders what CI renders.

--root DIR renders and scans another tree (tests). --registry FILE replaces BASES/OVERLAYS/EXEMPT with a JSON object
{"bases": [...], "overlays": {overlay: [base, ...]}, "exempt": {file: reason}} (tests). --rendered RENDER FILE reads
an already rendered model (JSON) for the render named RENDER (`<base>` or `<base> + <overlay>`), instead of discovery
and docker; repeatable (tests). CHECK_COMPOSE_REDIS_WIRING_DOCKER overrides the docker executable (tests).

Exit codes:
  0  pass
  1  a render fails one of the rules above, or a compose file is unclassified, registered twice or missing
  2  usage error, no docker, a render that fails (a `${VAR:?}` the guard cannot fill included), or a rendering that
     is not a compose model
"""
import argparse
import json
import os
import re
import subprocess
import sys
import tempfile

_ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), os.pardir))
_OPTIONS_FILE = os.path.join(_ROOT, "src", "Verbara.Platform.Identity.Redis", "RedisIdentityOptions.cs")

# Stacks rendered alone. verified.yml and loadtest.yml run no realtime: R1-R5 skip them, R6 still applies.
BASES = [
    "docker/docker-compose.full.yml",
    "docker/demo/docker-compose.demo.yml",
    "docker/docker-compose.reference-smb.yml",
    "docker/docker-compose.verified.yml",
    "docker/docker-compose.loadtest.yml",
    "docker/docker-compose.production.yml",
]

# Each overlay, rendered on every base it names.
OVERLAYS = {
    "docker/docker-compose.scale.yml": ["docker/docker-compose.full.yml"],
    "docker/docker-compose.smb.yml": ["docker/docker-compose.full.yml"],
    "docker/smoke/docker-compose.smoke-override.yml": ["docker/demo/docker-compose.demo.yml"],
    "docker/docker-compose.coturn.yml": ["docker/docker-compose.reference-smb.yml"],
    "docker/docker-compose.soak-aot.yml": ["docker/docker-compose.loadtest.yml"],
}

# Files the guard does not render, each with its reason.
EXEMPT = {
    "docker/docker-compose.observability.yml": "side stack joining full.yml's network; runs neither platform-api "
                                               "nor realtime",
}

# Render-only values for variables a registered file requires with `${VAR:?}` and no example supplies. A
# syntactically valid reference no registry serves: `config` never pulls.
RENDER_ENV = {
    "docker/smoke/docker-compose.smoke-override.yml": {
        "PLATFORM_API_IMAGE": "render-only.invalid/verbara-platform-api:render",
    },
}

_PLACEHOLDER = "filled-by-check-compose-redis-wiring"
_DEAD_KEY = "Redis__ConnectionString"
_EXIT_FAIL = 1
_EXIT_INPUT = 2
_NAME = "check-compose-redis-wiring"


class InputError(Exception):
    pass


def default_prefix(path=_OPTIONS_FILE):
    try:
        with open(path, encoding="utf-8") as fh:
            text = fh.read()
    except OSError as e:
        raise InputError(f"cannot read the default identity key prefix from {path}: {e}") from e
    m = re.search(r'\bconst\s+string\s+DefaultKeyPrefix\s*=\s*"([^"]*)"\s*;', text)
    if not m or not m.group(1).strip():
        raise InputError(f"{path}: no non-blank `const string DefaultKeyPrefix = \"...\";`")
    return m.group(1)


# ---------------------------------------------------------------------------------------------------------------
# Discovery and classification


def discover(root):
    try:
        r = subprocess.run(["git", "-C", root, "ls-files", "-z", "--", "docker"], capture_output=True, text=True,
                           check=False)
    except OSError as e:
        raise InputError(f"cannot run git to list the tracked compose files: {e}") from e
    if r.returncode != 0:
        raise InputError(f"git ls-files failed in {root}: {r.stderr.strip()}")
    found = []
    for p in r.stdout.split("\0"):
        if p and re.fullmatch(r"docker-compose[^/]*\.ya?ml", os.path.basename(p)):
            found.append(p)
    return sorted(found)


def classify(found, registry):
    """Failure lines for every tracked compose file not registered exactly once, and every registered one missing."""
    failures = []
    bases, overlays, exempt = registry["bases"], registry["overlays"], registry["exempt"]
    for f in found:
        lists = [name for name, members in (("BASES", bases), ("OVERLAYS", overlays), ("EXEMPT", exempt))
                 if f in members]
        if not lists:
            failures.append(f"{f}: unclassified compose file; register it in BASES, OVERLAYS (with the bases it is "
                            f"rendered on) or EXEMPT (with its reason) in scripts/check-compose-redis-wiring.py")
        elif len(lists) > 1:
            failures.append(f"{f}: registered in {' and '.join(lists)}; a file belongs to exactly one list")
    tracked = set(found)
    for f in list(bases) + list(overlays) + list(exempt):
        if f not in tracked:
            failures.append(f"{f}: registered but not a tracked compose file under docker/")
    for overlay, on in overlays.items():
        for b in on:
            if b not in bases:
                failures.append(f"{overlay}: rendered on {b}, which is not in BASES")
    return failures


def renders(registry):
    out = []
    for b in registry["bases"]:
        out.append((b,))
        for overlay, on in registry["overlays"].items():
            if b in on:
                out.append((b, overlay))
    return out


def render_name(files):
    return " + ".join(files)


# ---------------------------------------------------------------------------------------------------------------
# Render environment

_ASSIGN = re.compile(r"^\s*(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$")


def example_of(root, f):
    m = re.match(r"^docker-compose\.(.+)\.ya?ml$", os.path.basename(f))
    if not m:
        return None
    rel = os.path.join(os.path.dirname(f), f".env.{m.group(1)}.example")
    return rel if os.path.isfile(os.path.join(root, rel)) else None


def read_example(path):
    """The example's assignments, in order: (name, value), the value unquoted when wrapped in matching quotes."""
    out = []
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            if line.lstrip().startswith("#"):
                continue
            m = _ASSIGN.match(line.rstrip("\n"))
            if not m:
                continue
            value = m.group(2).strip()
            if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
                value = value[1:-1]
            out.append((m.group(1), value))
    return out


def render_env(root, files):
    env = {k: v for k, v in os.environ.items()
           if k in ("PATH", "HOME") or k.startswith("DOCKER_") or k.startswith("COMPOSE_")}
    for f in files:
        ex = example_of(root, f)
        if ex:
            for name, value in read_example(os.path.join(root, ex)):
                env[name] = value if value.strip() else _PLACEHOLDER
        env.update(RENDER_ENV.get(f, {}))
    return env


# ---------------------------------------------------------------------------------------------------------------
# Rendering


def _compose(root, files, env, extra, empty_env_file):
    docker = os.environ.get("CHECK_COMPOSE_REDIS_WIRING_DOCKER", "docker")
    cmd = [docker, "compose", "--env-file", empty_env_file]
    for f in files:
        cmd += ["-f", os.path.join(root, f)]
    cmd += extra
    try:
        return subprocess.run(cmd, capture_output=True, text=True, cwd=root, env=env, check=False)
    except OSError as e:
        raise InputError(f"{render_name(files)}: cannot run '{docker} compose' to render: {e}") from e


def env_file_override(root, files, env, empty_env_file, override_path):
    """Write a Compose override pointing every service's `env_file` at the base's example; return its path, or None.

    A service that reads `env_file:` (production's `.env.production`) is rendered from what an operator who copied the
    example gets, never from a file on the caller's machine (gitignored, absent in CI). The services are listed by a
    render that does not read env files (`--no-env-resolution`), with every profile on; when that render fails, its
    error is the guard's (exit 2): rendering on without the override would read the caller's own env file."""
    where = render_name(files)
    probe = _compose(root, files, env, ["--profile", "*", "config", "--format", "json", "--no-env-resolution"],
                     empty_env_file)
    if probe.returncode != 0:
        raise InputError(f"{where}: 'docker compose --profile * config --no-env-resolution' failed to render "
                         f"(exit {probe.returncode}): {probe.stderr.strip()}")
    readers = sorted(name for name, svc in parse(probe.stdout, where).items()
                     if isinstance(svc, dict) and svc.get("env_file"))
    if not readers:
        return None
    base = files[0]
    ex = example_of(root, base)
    if not ex:
        raise InputError(f"{where}: {', '.join(readers)} read env_file and {base} has no "
                         f"{os.path.dirname(base) or '.'}/.env.<name>.example to render them with")
    example = json.dumps(os.path.join(root, ex))
    lines = ["services:"]
    for name in readers:
        lines += [f"  {json.dumps(name)}:", "    env_file: !override", f"      - {example}"]
    with open(override_path, "w", encoding="utf-8") as fh:
        fh.write("\n".join(lines) + "\n")
    return override_path


def render(root, files, empty_env_file):
    """The rendered services, and the profiles that bring `redis` back when the default render has none.

    A default render without `redis`, or one that Compose refuses because a service depends on a `redis` kept behind
    a profile, is rendered again with each profile the files declare (`--profile '*' config --profiles`); the first
    such render that holds `redis` supplies the model when the default render was refused. Every `env_file` is read
    from the base's example (env_file_override)."""
    env = render_env(root, files)
    where = render_name(files)
    with tempfile.TemporaryDirectory(prefix="compose-env-file-") as tmp:
        override = env_file_override(root, files, env, empty_env_file, os.path.join(tmp, "env-file.override.yml"))
        return _render(root, tuple(files) + ((override,) if override else ()), env, where, empty_env_file)


def _render(root, files, env, where, empty_env_file):
    r = _compose(root, files, env, ["config", "--format", "json"], empty_env_file)
    default_error = None
    services = None
    if r.returncode == 0:
        services = parse(r.stdout, where)
    else:
        default_error = f"{where}: 'docker compose config' failed to render (exit {r.returncode}): {r.stderr.strip()}"
    redis_profiles = []
    if services is None or "redis" not in services:
        p = _compose(root, files, env, ["--profile", "*", "config", "--profiles"], empty_env_file)
        if p.returncode != 0:
            raise InputError(default_error or f"{where}: 'docker compose config --profiles' failed "
                                              f"(exit {p.returncode}): {p.stderr.strip()}")
        for profile in [line.strip() for line in p.stdout.splitlines() if line.strip()]:
            q = _compose(root, files, env, ["--profile", profile, "config", "--format", "json"], empty_env_file)
            if q.returncode != 0:
                continue
            profiled = parse(q.stdout, f"{where} --profile {profile}")
            if "redis" in profiled:
                redis_profiles.append(profile)
                if services is None:
                    services = profiled
                elif "redis" not in services:
                    # R5 still reads the profiled redis's healthcheck.
                    services = dict(services, redis=profiled["redis"])
    if services is None:
        raise InputError(default_error)
    return services, redis_profiles


def parse(text, where):
    try:
        model = json.loads(text)
    except ValueError as e:
        raise InputError(f"{where}: the rendering is not JSON: {e}") from e
    services = model.get("services") if isinstance(model, dict) else None
    if not isinstance(services, dict):
        raise InputError(f"{where}: the rendering is not a compose model (no services map)")
    return services


# ---------------------------------------------------------------------------------------------------------------
# Rules


def _env(service):
    env = (service or {}).get("environment") or {}
    if isinstance(env, list):  # compose renders a map; accept the list form too
        env = dict(item.split("=", 1) if "=" in item else (item, None) for item in env)
    return env


def _blank(value):
    return value is None or not str(value).strip()


def _healthcheck_disabled(hc):
    if not isinstance(hc, dict):
        return "no healthcheck"
    if hc.get("disable") is True:
        return "healthcheck has disable: true"
    test = hc.get("test")
    if test is None:
        return "healthcheck has no test"
    if test == "NONE" or test == ["NONE"] or (isinstance(test, list) and test[:1] == ["NONE"]):
        return f"healthcheck test is {json.dumps(test)}, which disables the check"
    return None


def check_render(services, where, redis_profiles, prefix_default):
    failures = []
    for name, svc in sorted(services.items()):
        if _DEAD_KEY in _env(svc):
            failures.append(f"{where}: {name} sets {_DEAD_KEY} (environment.{_DEAD_KEY}), which no host reads; "
                            "the hosts read ConnectionStrings__Redis")
    api, rt = services.get("platform-api"), services.get("realtime")
    if not isinstance(api, dict) or not isinstance(rt, dict):
        return failures
    a, r = _env(api), _env(rt)

    # R1 event backplane
    api_redis, rt_redis = a.get("ConnectionStrings__Redis"), r.get("ConnectionStrings__Redis")
    if _blank(api_redis):
        failures.append(f"{where}: platform-api has no ConnectionStrings__Redis "
                        "(environment.ConnectionStrings__Redis); no Api event reaches realtime")
    elif str(api_redis).strip() != str(rt_redis or "").strip():
        failures.append(f"{where}: platform-api environment.ConnectionStrings__Redis is '{api_redis}', realtime's is "
                        f"'{rt_redis if rt_redis is not None else ''}'; both must name the same Redis")

    # R2 signing-key pool Redis
    api_idr = a.get("ConnectionStrings__IdentityRedis")
    rt_idr = r["ConnectionStrings__IdentityRedis"] if "ConnectionStrings__IdentityRedis" in r else rt_redis
    if _blank(api_idr):
        failures.append(f"{where}: platform-api has no ConnectionStrings__IdentityRedis "
                        "(environment.ConnectionStrings__IdentityRedis); its signing keys are not in the pool "
                        "realtime reads")
    elif _blank(rt_idr) or str(api_idr).strip() != str(rt_idr).strip():
        failures.append(f"{where}: platform-api environment.ConnectionStrings__IdentityRedis is '{api_idr}', "
                        f"realtime's effective identity Redis is '{rt_idr if rt_idr is not None else ''}' "
                        "(its ConnectionStrings__IdentityRedis, else its ConnectionStrings__Redis); both must name "
                        "the same Redis")

    # R3 the Api signs from the pool
    pool = a.get("Identity__JwtKeyRotation__UseRotationPool")
    if str(pool).strip().lower() != "true":
        failures.append(f"{where}: platform-api environment.Identity__JwtKeyRotation__UseRotationPool is "
                        f"'{pool if pool is not None else ''}', expected 'true'; the Api signs with a key realtime "
                        "never sees")

    # R4 one effective prefix
    def effective(env):
        v = env.get("Identity__Redis__KeyPrefix")
        return prefix_default if _blank(v) else str(v)
    api_p, rt_p = effective(a), effective(r)
    if api_p != rt_p:
        failures.append(f"{where}: platform-api's effective Identity__Redis__KeyPrefix is '{api_p}', realtime's is "
                        f"'{rt_p}' (unset or blank means '{prefix_default}'); both must be equal")

    # R5 Redis starts with the stack and the Api waits for it
    redis = services.get("redis")
    if redis_profiles:
        failures.append(f"{where}: redis runs only under profile(s) {', '.join(redis_profiles)}; it must start "
                        "with the stack (no profiles)")
    if not isinstance(redis, dict):
        if not redis_profiles:
            failures.append(f"{where}: no redis service")
    else:
        if redis.get("profiles") and not redis_profiles:
            failures.append(f"{where}: redis keeps profiles {', '.join(map(str, redis['profiles']))}; it must start "
                            "with the stack (no profiles)")
        why = _healthcheck_disabled(redis.get("healthcheck"))
        if why:
            failures.append(f"{where}: redis {why} (healthcheck); platform-api waits for it to be healthy")
    condition = (((api.get("depends_on") or {}).get("redis")) or {}).get("condition")
    if condition != "service_healthy":
        failures.append(f"{where}: platform-api depends_on.redis.condition is "
                        f"'{condition if condition is not None else 'absent'}', expected 'service_healthy'")
    return failures


def check_examples(root, files):
    failures = []
    for f in files:
        ex = example_of(root, f)
        if ex and any(name == _DEAD_KEY for name, _ in read_example(os.path.join(root, ex))):
            failures.append(f"{ex}: assigns {_DEAD_KEY}, which no host reads; the hosts read ConnectionStrings__Redis")
    return failures


# ---------------------------------------------------------------------------------------------------------------


def load_registry(path):
    if not path:
        return {"bases": list(BASES), "overlays": dict(OVERLAYS), "exempt": dict(EXEMPT)}
    try:
        with open(path, encoding="utf-8") as fh:
            data = json.load(fh)
        return {"bases": list(data.get("bases", [])), "overlays": dict(data.get("overlays", {})),
                "exempt": dict(data.get("exempt", {}))}
    except (OSError, ValueError, AttributeError, TypeError) as e:
        raise InputError(f"cannot read the registry {path}: {e}") from e


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=_ROOT, help="the tree to scan and render (default: this repository)")
    ap.add_argument("--registry", help="a JSON registry replacing BASES/OVERLAYS/EXEMPT")
    ap.add_argument("--rendered", nargs=2, action="append", metavar=("RENDER", "FILE"),
                    help="a rendered compose model (JSON) for RENDER, instead of discovery and docker; repeatable")
    args = ap.parse_args(argv)
    root = os.path.abspath(args.root)
    failures = []
    count = 0
    try:
        prefix_default = default_prefix()
        if args.rendered:
            for name, path in args.rendered:
                try:
                    with open(path, encoding="utf-8") as fh:
                        services = parse(fh.read(), name)
                except OSError as e:
                    raise InputError(f"cannot read {path}: {e}") from e
                files = [p.strip() for p in name.split("+")]
                failures += check_render(services, name, [], prefix_default)
                failures += check_examples(root, files)
                count += 1
        else:
            registry = load_registry(args.registry)
            failures += classify(discover(root), registry)
            found = set(discover(root))
            seen_examples = set()
            with tempfile.NamedTemporaryFile("w", prefix="compose-empty-env-", suffix=".env") as empty:
                for files in renders(registry):
                    if any(f not in found for f in files):
                        continue  # reported by classify()
                    where = render_name(files)
                    services, redis_profiles = render(root, files, empty.name)
                    failures += check_render(services, where, redis_profiles, prefix_default)
                    for line in check_examples(root, files):
                        if line not in seen_examples:
                            seen_examples.add(line)
                            failures.append(line)
                    count += 1
    except InputError as e:
        print(f"{_NAME}: {e}", file=sys.stderr)
        return _EXIT_INPUT
    for line in failures:
        print(line)
    if failures:
        return _EXIT_FAIL
    print(f"{_NAME}: {count} render(s) give platform-api and realtime one Redis, one signing-key pool and one "
          "identity key prefix")
    return 0


if __name__ == "__main__":
    sys.exit(main())
