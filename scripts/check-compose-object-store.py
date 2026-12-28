#!/usr/bin/env python3
"""Bundled object store guard: the store a compose stack ships is the one its Api writes media files to.

Usage:
  check-compose-object-store.py [--root DIR]

A stack that ships an object store behind a profile (service `minio`, profile `s3`) works only when the store's
bucket, address and credentials reach platform-api. Before this guard two stacks started a store nothing used, and no
stack created the bucket or named the Api's credentials.

Discovery. Every tracked `docker-compose*.yml` under `docker/` (git ls-files) with a service that sets
MINIO_ROOT_PASSWORD. Finding none fails (exit 2): the guard would check nothing.

Renders, through `docker compose config --format json`, never from a file's text. The caller's environment and .env
files are not read; a service's `env_file:` is read from the stack's `.env.<name>.example`.
  as shipped   the example as it is, without the profile and with it;
  switched on  the profile on, and the store's lines of the example uncommented with probe values filled in.

Rules:
  R1 as shipped, the stack renders without the profile, the store is not in it, and the Api has no S3_BUCKET;
  R2 as shipped, the store has no root password: one the repository ships is public;
  R3 the store's image is pinned by tag and digest;
  R4 every port the store publishes is bound to 127.0.0.1;
  R5 switched on, the Api's S3_BUCKET is the bucket the store creates, its S3_ENDPOINT is http://<store>:9000, and its
     AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY are the store's root user and password;
  R6 the bucket name the example suggests is the one the store creates by default;
  R7 the store starts through docker/start-object-store.sh, mounted from the tree, and that script, run here with a stub
     image entry point, creates the bucket in the data directory;
  R8 the store's data directory is a named volume;
  R9 the Api does not have S3_FORCE_PATH_STYLE=false: the store answers no <bucket>.<store> address;
  R10 without S3, the Api writes media files to a named volume, so that recreating it keeps them. The full stack, for
     demos and development, is the one exception.

--root DIR checks another tree, which must be a git repository (tests).

Exit codes:
  0  pass
  1  a stack breaks a rule
  2  usage error, no docker, a render that fails, or no stack with an object store
"""
import argparse
import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.normpath(os.path.join(_HERE, os.pardir))

# Discovery, the env examples and the docker call are shared with the Redis wiring guard.
_spec = importlib.util.spec_from_file_location("check_compose_redis_wiring",
                                               os.path.join(_HERE, "check-compose-redis-wiring.py"))
_wiring = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_wiring)
InputError = _wiring.InputError
_env = _wiring._env

_NAME = "check-compose-object-store"
_API = "platform-api"
_BUCKET, _USER, _PASSWORD = "probe-bucket", "probe-user", "probe-password-0123456789"
# What Compose substitutes from the operator's shell or .env.
_STORE_PROBES = {"S3_BUCKET": _BUCKET, "MINIO_ROOT_USER": _USER, "MINIO_ROOT_PASSWORD": _PASSWORD}
# What a stack that hands the Api an env file lists there: a probe, or None for the example's own value.
_API_PROBES = {"S3_BUCKET": _BUCKET, "S3_ENDPOINT": None, "S3_FORCE_PATH_STYLE": None, "AWS_ACCESS_KEY_ID": _USER,
               "AWS_SECRET_ACCESS_KEY": _PASSWORD}
_START = "docker/start-object-store.sh"
_START_IN_STORE = "/usr/local/bin/start-object-store.sh"
# Where the Api writes media files without S3: MediaOptions.BasePath under the image's WORKDIR.
_MEDIA = "/app/media"
# Stacks that keep them inside the Api container, as their env example and the operations guide say.
_MEDIA_IN_CONTAINER = ("docker/docker-compose.full.yml",)
_COMMENTED = re.compile(r"^#\s?([A-Z][A-Z0-9_]*)=(.*)$")
_PINNED = re.compile(r"^[^@\s]+:[^@/\s]+@sha256:[0-9a-f]{64}$")


def example_lines(path):
    if not path:
        return []
    try:
        with open(path, encoding="utf-8") as fh:
            return fh.read().splitlines()
    except OSError as e:
        raise InputError(f"cannot read {path}: {e}") from e


def commented(lines):
    """The first commented assignment of each name: the bundled store's, which the examples list before another S3's."""
    out = {}
    for line in lines:
        m = _COMMENTED.match(line)
        if m:
            out.setdefault(m.group(1), m.group(2).strip())
    return out


def render(root, compose, base_env, env_file_lines, profile, tmp):
    """The merged model's services, every `env_file:` pointed at a file holding `env_file_lines`; and whether the Api
    reads one."""
    empty = os.path.join(tmp, "empty.env")
    open(empty, "w", encoding="utf-8").close()
    files = [compose]
    probe = _wiring._compose(root, files, base_env,
                             ["--profile", "*", "config", "--format", "json", "--no-env-resolution"], empty)
    if probe.returncode != 0:
        raise InputError(f"{compose}: 'docker compose config' failed (exit {probe.returncode}): {probe.stderr.strip()}")
    readers = [n for n, s in _wiring.parse(probe.stdout, compose).items() if isinstance(s, dict) and s.get("env_file")]
    if readers:
        settings = os.path.join(tmp, "settings.env")
        with open(settings, "w", encoding="utf-8") as fh:
            fh.write("\n".join(env_file_lines) + "\n")
        override = os.path.join(tmp, "override.yml")
        with open(override, "w", encoding="utf-8") as fh:
            fh.write("services:\n" + "".join(
                f"  {json.dumps(n)}:\n    env_file: !override\n      - {json.dumps(settings)}\n" for n in readers))
        files.append(override)
    args = (["--profile", profile] if profile else []) + ["config", "--format", "json"]
    r = _wiring._compose(root, files, base_env, args, empty)
    if r.returncode != 0:
        raise InputError(f"{compose}{' --profile ' + profile if profile else ''}: 'docker compose config' failed "
                         f"(exit {r.returncode}): {r.stderr.strip()}")
    return _wiring.parse(r.stdout, compose), _API in readers


def store_of(services):
    for name, svc in sorted(services.items()):
        if isinstance(svc, dict) and "MINIO_ROOT_PASSWORD" in _env(svc):
            return name, svc
    return None, None


def creates_bucket(script, command, env, tmp):
    """Whether the start script, given the store's command and settings, makes the bucket and hands over."""
    data, stub = os.path.join(tmp, "data"), os.path.join(tmp, "docker-entrypoint.sh")
    os.mkdir(data)
    with open(stub, "w", encoding="utf-8") as fh:
        fh.write("#!/bin/sh\nexit 0\n")
    os.chmod(stub, 0o755)
    r = subprocess.run(["/bin/sh", script, command[0], data, *command[2:]], capture_output=True, check=False,
                       env={"S3_BUCKET": env["S3_BUCKET"], "MINIO_ROOT_PASSWORD": env["MINIO_ROOT_PASSWORD"],
                            "PATH": f"{tmp}:/usr/bin:/bin"})
    return r.returncode == 0 and os.path.isdir(os.path.join(data, env["S3_BUCKET"]))


def named_volume(svc, target):
    """Whether the service mounts a writable named volume at `target`."""
    return any(v.get("target") == target and v.get("type") == "volume" and v.get("source") and not v.get("read_only")
               for v in svc.get("volumes") or [])


def check_store_start(root, compose, name, store, tmp):
    """Failure lines for R7 and R8, on the store as rendered with the profile on."""
    failures = []
    volumes = {v.get("target"): v for v in store.get("volumes") or []}
    command = store.get("command") or []
    script = os.path.join(root, _START)
    mounted = volumes.get(_START_IN_STORE, {}).get("source") or ""
    if store.get("entrypoint") != ["/bin/sh", _START_IN_STORE]:
        failures.append(f"{compose}: {name} has entrypoint {store.get('entrypoint')}, not /bin/sh {_START_IN_STORE}; "
                        "nothing would refuse a public password or create the bucket")
    if os.path.realpath(mounted) != os.path.realpath(script) or not os.path.isfile(script):
        failures.append(f"{compose}: {name} mounts '{mounted}' at {_START_IN_STORE}, not {_START}")
    elif len(command) < 2 or not _env(store).get("S3_BUCKET") or not creates_bucket(script, command, _env(store), tmp):
        failures.append(f"{compose}: {name} does not create its bucket at start ({_START} with command {command})")
    if len(command) < 2 or not named_volume(store, command[1]):
        failures.append(f"{compose}: {name} keeps no named volume at its data directory; recreating it loses the files")
    return failures


def check_stack(root, compose, tmp):
    """Failure lines for one compose file, or None when it ships no object store."""
    env = _wiring.render_env(root, (compose,))
    example = _wiring.example_of(root, compose)
    lines = example_lines(os.path.join(root, example) if example else None)
    with_all, api_reads_file = render(root, compose, env, lines, "*", tmp)
    name, store = store_of(with_all)
    if store is None:
        return None
    failures = []

    # R1
    plain, _ = render(root, compose, env, lines, None, tmp)
    if name in plain:
        failures.append(f"{compose}: {name} starts without a profile; the bundled store is opt-in")
    api = plain.get(_API)
    if not isinstance(api, dict):
        return failures + [f"{compose}: ships the object store {name} and no {_API} to use it"]
    if _env(api).get("S3_BUCKET"):
        failures.append(f"{compose}: {_API} has S3_BUCKET '{_env(api)['S3_BUCKET']}' as shipped, with the store off; "
                        "every upload would fail")
    # R10
    if compose not in _MEDIA_IN_CONTAINER and not named_volume(api, _MEDIA):
        failures.append(f"{compose}: {_API} keeps no named volume at {_MEDIA}; recreating it loses the media files")
    # R2
    if _env(store).get("MINIO_ROOT_PASSWORD"):
        failures.append(f"{compose}: {name} has a root password as shipped (MINIO_ROOT_PASSWORD), which is public")
    # R3
    if not _PINNED.match(str(store.get("image") or "")):
        failures.append(f"{compose}: {name} runs '{store.get('image')}'; pin it by tag and digest")
    # R4
    for port in store.get("ports") or []:
        if port.get("host_ip") != "127.0.0.1":
            failures.append(f"{compose}: {name} publishes port {port.get('target')} on "
                            f"{port.get('host_ip') or 'every interface'}; bind it to 127.0.0.1")
    # R6
    suggested, created = commented(lines).get("S3_BUCKET"), _env(store).get("S3_BUCKET")
    if suggested != created:
        failures.append(f"{compose}: {example} suggests S3_BUCKET '{suggested}', {name} creates '{created}'")

    # R5
    listed = commented(lines)
    needed = _API_PROBES if api_reads_file else _STORE_PROBES
    missing = [k for k in needed if k not in listed]
    if missing:
        failures.append(f"{compose}: {example} does not list {', '.join(missing)}, which the store needs")
    on_lines = lines
    if api_reads_file:
        on_lines = lines + [f"{k}={v or listed[k]}" for k, v in _API_PROBES.items() if k in listed]
    on_env = dict(env, **_STORE_PROBES)
    on, _ = render(root, compose, on_env, on_lines, "*", tmp)
    api_env, store_env = _env(on[_API]), _env(on[name])
    for key, want in (("S3_BUCKET", store_env.get("S3_BUCKET")), ("S3_ENDPOINT", f"http://{name}:9000"),
                      ("AWS_ACCESS_KEY_ID", store_env.get("MINIO_ROOT_USER")),
                      ("AWS_SECRET_ACCESS_KEY", store_env.get("MINIO_ROOT_PASSWORD"))):
        got = api_env.get(key)
        if not want or got != want:
            failures.append(f"{compose}: with the store on, {_API} has {key} '{got if got is not None else ''}', "
                            f"{name} needs '{want or ''}'")
    # R9: Program.cs turns path style off on this one value.
    if (api_env.get("S3_FORCE_PATH_STYLE") or "").lower() == "false":
        failures.append(f"{compose}: with the store on, {_API} has S3_FORCE_PATH_STYLE 'false'; every upload would fail")
    return failures + check_store_start(root, compose, name, on[name], tmp)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=_ROOT, help="the tree to check (default: this repository)")
    root = os.path.abspath(ap.parse_args(argv).root)
    failures, stacks = [], []
    try:
        for compose in _wiring.discover(root):
            with open(os.path.join(root, compose), encoding="utf-8") as fh:
                if "MINIO_ROOT_PASSWORD" not in fh.read():
                    continue
            with tempfile.TemporaryDirectory(prefix="compose-object-store-") as tmp:
                found = check_stack(root, compose, tmp)
            if found is not None:
                stacks.append(compose)
                failures += found
        if not stacks:
            raise InputError("no compose file under docker/ ships an object store; nothing was checked")
    except (InputError, OSError) as e:
        print(f"{_NAME}: {e}", file=sys.stderr)
        return 2
    for line in failures:
        print(line)
    if failures:
        return 1
    print(f"{_NAME}: {len(stacks)} stack(s) give the Api the bucket, address and credentials of the store they ship, and "
          "the store creates the bucket")
    return 0


if __name__ == "__main__":
    sys.exit(main())
