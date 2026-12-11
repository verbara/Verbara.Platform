"""Unit tests for check-compose-redis-wiring.py (the compose Redis wiring guard, evaluation-stacks-share-the-identity-
keyring design D3).

Most cases run the script as a subprocess against rendered compose models (`--rendered RENDER FILE`), or against a
fixture tree (`--root`, a git repository built in a temp directory, with `--registry`) through a stand-in `docker`
(CHECK_COMPOSE_REDIS_WIRING_DOCKER), so every case goes through the production code path. The real-render cases run the
real `docker compose config` and are skipped only where Docker Compose is absent (CI always has it). Stdlib unittest
only, so this runs in the `coverage-scripts` CI job.
"""
import copy
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import textwrap
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_REPO = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-compose-redis-wiring.py")

_FULL = "docker/docker-compose.full.yml"
_VERIFIED = "docker/docker-compose.verified.yml"

_PASSING = {
    "services": {
        "platform-api": {
            "environment": {
                "ConnectionStrings__Postgres": "Host=postgres;Database=verbara",
                "ConnectionStrings__Redis": "redis:6379",
                "ConnectionStrings__IdentityRedis": "redis:6379",
                "Identity__JwtKeyRotation__UseRotationPool": "true",
            },
            "depends_on": {
                "postgres": {"condition": "service_healthy", "required": True},
                "redis": {"condition": "service_healthy", "required": True},
            },
        },
        "realtime": {"environment": {"ConnectionStrings__Redis": "redis:6379",
                                     "ConnectionStrings__IdentityRedis": "redis:6379"}},
        "redis": {"image": "redis:8-alpine",
                  "healthcheck": {"test": ["CMD", "redis-cli", "ping"], "interval": "10s"}},
    }
}


def _model(mutate=None):
    model = copy.deepcopy(_PASSING)
    if mutate:
        mutate(model["services"])
    return model


def _docker_compose_available():
    if not shutil.which("docker"):
        return False
    try:
        r = subprocess.run(["docker", "compose", "version"], capture_output=True, text=True, check=False, timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        return False
    return r.returncode == 0


_HAS_COMPOSE = _docker_compose_available()


def _load_module():
    spec = importlib.util.spec_from_file_location("check_compose_redis_wiring", _SCRIPT)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


# A compose stack with both hosts that meets every rule; `{redis_extra}` and `{api_extra}` let a case break one.
_FIXTURE_STACK = textwrap.dedent("""\
    services:
      platform-api:
        image: example.invalid/api:render
        environment:
          ConnectionStrings__Redis: redis:6379
          ConnectionStrings__IdentityRedis: redis:6379
    {api_extra}
        depends_on:
          redis:
            condition: service_healthy
      realtime:
        image: example.invalid/realtime:render
        environment:
          ConnectionStrings__Redis: redis:6379
          ConnectionStrings__IdentityRedis: redis:6379
      redis:
        image: redis:8-alpine
        healthcheck:
          test: ["CMD", "redis-cli", "ping"]
    {redis_extra}
    """)
_POOL_LINE = "      Identity__JwtKeyRotation__UseRotationPool: \"true\""


class _Base(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.tmp = self._tmp.name

    def _write(self, rel, text, root=None):
        path = os.path.join(root or self.tmp, rel)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            fh.write(text)
        return path

    def _run(self, *extra, env=None, clean_env=False):
        args = [sys.executable, _SCRIPT, *extra]
        if clean_env:
            full_env = {k: os.environ[k] for k in ("PATH", "HOME") if k in os.environ}
        else:
            full_env = dict(os.environ)
        full_env.update(env or {})
        return subprocess.run(args, capture_output=True, text=True, env=full_env, check=False, cwd=self.tmp)

    def _rendered(self, model, render=_FULL, raw=None, root=None):
        path = os.path.join(self.tmp, f"rendered-{abs(hash(render))}.json")
        with open(path, "w", encoding="utf-8") as fh:
            fh.write(raw if raw is not None else json.dumps(model))
        extra = ["--rendered", render, path]
        if root:
            extra = ["--root", root] + extra
        return self._run(*extra)

    def _git_tree(self, files, registry):
        """A git repository in a temp directory holding `files` (rel -> text), tracked, and a registry file."""
        root = os.path.join(self.tmp, "tree")
        os.makedirs(root, exist_ok=True)
        for rel, text in files.items():
            self._write(rel, text, root=root)
        subprocess.run(["git", "init", "-q", root], check=True)
        subprocess.run(["git", "-C", root, "add", "-A"], check=True)
        reg = self._write("registry.json", json.dumps(registry))
        return root, reg

    def _fake_docker(self, model=None, script=None):
        fake = os.path.join(self.tmp, "fake-docker")
        with open(fake, "w", encoding="utf-8") as fh:
            if script is not None:
                fh.write(script)
            else:
                fh.write("#!/bin/sh\n"
                         "case \"$*\" in *--profiles*) exit 0;; esac\n"
                         f"cat <<'JSON'\n{json.dumps(model or _PASSING)}\nJSON\n")
        os.chmod(fake, 0o755)
        return fake


class RuleTests(_Base):
    """R1-R6 on a rendered model."""

    def test_passes_when_both_hosts_share_one_redis_pool_and_prefix(self):
        r = self._rendered(_model())
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    # R1
    def test_r1_fails_when_the_api_has_no_connectionstrings_redis(self):
        r = self._rendered(_model(lambda s: s["platform-api"]["environment"].pop("ConnectionStrings__Redis")))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn(f"{_FULL}: platform-api has no ConnectionStrings__Redis", r.stdout)

    def test_r1_fails_when_the_value_is_blank(self):
        def blank(s):
            s["platform-api"]["environment"]["ConnectionStrings__Redis"] = "  "
        r = self._rendered(_model(blank))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api has no ConnectionStrings__Redis", r.stdout)

    def test_r1_fails_when_the_value_differs_from_realtimes(self):
        def other(s):
            s["platform-api"]["environment"]["ConnectionStrings__Redis"] = "other-redis:6379"
            s["platform-api"]["environment"]["ConnectionStrings__IdentityRedis"] = "other-redis:6379"
            s["realtime"]["environment"]["ConnectionStrings__IdentityRedis"] = "other-redis:6379"
        r = self._rendered(_model(other))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("environment.ConnectionStrings__Redis is 'other-redis:6379', realtime's is 'redis:6379'",
                      r.stdout)

    def test_r1_fails_when_realtime_has_no_redis_to_compare_with(self):
        r = self._rendered(_model(lambda s: s["realtime"]["environment"].pop("ConnectionStrings__Redis")))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("realtime's is ''", r.stdout)

    # R2
    def test_r2_fails_when_the_api_has_no_identity_redis(self):
        r = self._rendered(_model(lambda s: s["platform-api"]["environment"].pop("ConnectionStrings__IdentityRedis")))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api has no ConnectionStrings__IdentityRedis", r.stdout)

    def test_r2_uses_realtimes_redis_when_realtime_has_no_identity_redis_key(self):
        r = self._rendered(_model(lambda s: s["realtime"]["environment"].pop("ConnectionStrings__IdentityRedis")))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_r2_fails_when_realtimes_identity_redis_is_present_but_blank(self):
        # Realtime's `IdentityRedis ?? Redis` replaces only a missing key: a blank one is a blank effective value.
        def blank(s):
            s["realtime"]["environment"]["ConnectionStrings__IdentityRedis"] = ""
        r = self._rendered(_model(blank))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("realtime's effective identity Redis is ''", r.stdout)

    def test_r2_fails_when_the_identity_redis_differs(self):
        def other(s):
            s["platform-api"]["environment"]["ConnectionStrings__IdentityRedis"] = "identity-redis:6379"
        r = self._rendered(_model(other))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("ConnectionStrings__IdentityRedis is 'identity-redis:6379'", r.stdout)

    # R3
    def test_r3_fails_without_the_rotation_pool(self):
        r = self._rendered(_model(
            lambda s: s["platform-api"]["environment"].pop("Identity__JwtKeyRotation__UseRotationPool")))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("Identity__JwtKeyRotation__UseRotationPool is '', expected 'true'", r.stdout)

    def test_r3_fails_when_the_rotation_pool_is_false(self):
        def off(s):
            s["platform-api"]["environment"]["Identity__JwtKeyRotation__UseRotationPool"] = "false"
        r = self._rendered(_model(off))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("UseRotationPool is 'false'", r.stdout)

    def test_r3_reads_true_case_insensitively(self):
        def upper(s):
            s["platform-api"]["environment"]["Identity__JwtKeyRotation__UseRotationPool"] = "True"
        r = self._rendered(_model(upper))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    # R4
    def test_r4_fails_on_a_one_sided_prefix_and_names_both_services_and_prefixes(self):
        def pin(s):
            s["platform-api"]["environment"]["Identity__Redis__KeyPrefix"] = "verbara:platform:identity:"
        r = self._rendered(_model(pin))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn(f"{_FULL}: platform-api's effective Identity__Redis__KeyPrefix is 'verbara:platform:identity:', "
                      "realtime's is 'asterisk:identity:'", r.stdout)

    def test_r4_fails_on_two_different_pins(self):
        def pin(s):
            s["platform-api"]["environment"]["Identity__Redis__KeyPrefix"] = "a:"
            s["realtime"]["environment"]["Identity__Redis__KeyPrefix"] = "b:"
        r = self._rendered(_model(pin))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("is 'a:', realtime's is 'b:'", r.stdout)

    def test_r4_passes_when_a_one_sided_pin_equals_the_parsed_default(self):
        def pin(s):
            s["realtime"]["environment"]["Identity__Redis__KeyPrefix"] = "asterisk:identity:"
        r = self._rendered(_model(pin))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_r4_counts_a_blank_prefix_as_the_default(self):
        def pin(s):
            s["platform-api"]["environment"]["Identity__Redis__KeyPrefix"] = "   "
            s["realtime"]["environment"]["Identity__Redis__KeyPrefix"] = "asterisk:identity:"
        r = self._rendered(_model(pin))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_r4_passes_when_both_pin_the_same_prefix(self):
        def pin(s):
            s["platform-api"]["environment"]["Identity__Redis__KeyPrefix"] = "tenant-lab:identity:"
            s["realtime"]["environment"]["Identity__Redis__KeyPrefix"] = "tenant-lab:identity:"
        r = self._rendered(_model(pin))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_default_prefix_is_parsed_from_the_options_class(self):
        mod = _load_module()
        self.assertEqual(mod.default_prefix(), "asterisk:identity:")
        src = self._write("Options.cs", 'public const string DefaultKeyPrefix = "edited:identity:";\n')
        self.assertEqual(mod.default_prefix(src), "edited:identity:")
        broken = self._write("Broken.cs", "public string KeyPrefix { get; set; } = \"x\";\n")
        with self.assertRaises(mod.InputError):
            mod.default_prefix(broken)

    # R5
    def test_r5_fails_when_redis_keeps_a_profile(self):
        def gated(s):
            s["redis"]["profiles"] = ["cluster"]
        r = self._rendered(_model(gated))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("redis keeps profiles cluster", r.stdout)

    def test_r5_fails_without_a_redis_service(self):
        r = self._rendered(_model(lambda s: s.pop("redis")))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn(f"{_FULL}: no redis service", r.stdout)

    def test_r5_fails_when_redis_has_no_healthcheck(self):
        r = self._rendered(_model(lambda s: s["redis"].pop("healthcheck")))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("redis no healthcheck (healthcheck)", r.stdout)

    def test_r5_fails_when_the_healthcheck_is_disabled(self):
        def off(s):
            s["redis"]["healthcheck"] = {"disable": True}
        r = self._rendered(_model(off))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("redis healthcheck has disable: true", r.stdout)

    def test_r5_fails_when_the_healthcheck_test_is_none_list(self):
        def none(s):
            s["redis"]["healthcheck"] = {"test": ["NONE"]}
        r = self._rendered(_model(none))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn('healthcheck test is ["NONE"]', r.stdout)

    def test_r5_fails_when_the_healthcheck_test_is_none_string(self):
        def none(s):
            s["redis"]["healthcheck"] = {"test": "NONE"}
        r = self._rendered(_model(none))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn('healthcheck test is "NONE"', r.stdout)

    def test_r5_fails_when_the_redis_dependency_is_removed(self):
        r = self._rendered(_model(lambda s: s["platform-api"]["depends_on"].pop("redis")))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("depends_on.redis.condition is 'absent'", r.stdout)

    def test_r5_fails_when_the_redis_dependency_is_not_healthy(self):
        def started(s):
            s["platform-api"]["depends_on"]["redis"]["condition"] = "service_started"
        r = self._rendered(_model(started))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("depends_on.redis.condition is 'service_started'", r.stdout)

    # R1-R5 scope
    def test_r1_to_r5_skip_a_render_without_realtime(self):
        def no_realtime(s):
            s.pop("realtime")
            s["platform-api"]["environment"] = {"ConnectionStrings__Postgres": "Host=postgres"}
            s.pop("redis")
        r = self._rendered(_model(no_realtime), render=_VERIFIED)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    # R6
    def test_r6_fails_on_the_dead_key_in_a_render_without_realtime(self):
        def dead(s):
            s.pop("realtime")
            s["platform-api"]["environment"]["Redis__ConnectionString"] = "redis:6379"
        r = self._rendered(_model(dead), render=_VERIFIED)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn(f"{_VERIFIED}: platform-api sets Redis__ConnectionString", r.stdout)
        self.assertIn("the hosts read ConnectionStrings__Redis", r.stdout)

    def test_r6_fails_on_the_dead_key_in_the_example_of_a_base_without_realtime(self):
        root = os.path.join(self.tmp, "tree")
        self._write("docker/docker-compose.verified.yml", "services: {}\n", root=root)
        self._write("docker/.env.verified.example", "SERVICE_KEY=\nRedis__ConnectionString=redis:6379\n", root=root)
        no_realtime = _model(lambda s: s.pop("realtime"))
        r = self._rendered(no_realtime, render=_VERIFIED, root=root)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/.env.verified.example: assigns Redis__ConnectionString", r.stdout)
        self.assertIn("ConnectionStrings__Redis", r.stdout)

    def test_reports_every_failure_not_only_the_first(self):
        def broken(s):
            s["platform-api"]["environment"].pop("ConnectionStrings__Redis")
            s["platform-api"]["depends_on"].pop("redis")
        r = self._rendered(_model(broken))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api has no ConnectionStrings__Redis", r.stdout)
        self.assertIn("depends_on.redis.condition", r.stdout)

    def test_exits_2_when_the_rendering_is_not_json(self):
        r = self._rendered(None, raw="services: [not json")
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)

    def test_exits_2_when_the_rendering_has_no_services(self):
        r = self._rendered({"name": "x"})
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)


class DiscoveryTests(_Base):
    """Scanning, classification and the render environment, through a stand-in docker."""

    def test_an_unregistered_standalone_stack_fails_as_unclassified(self):
        # A standalone stack copied from a compliant base renders and meets every rule, and still fails.
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="")
        root, reg = self._git_tree(
            {"docker/docker-compose.full.yml": stack, "docker/docker-compose.edge.yml": stack},
            {"bases": ["docker/docker-compose.full.yml"], "overlays": {}, "exempt": {}})
        r = self._run("--root", root, "--registry", reg, env={"CHECK_COMPOSE_REDIS_WIRING_DOCKER": self._fake_docker()})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.edge.yml: unclassified compose file", r.stdout)
        self.assertNotIn("docker/docker-compose.full.yml:", r.stdout)

    def test_an_untracked_compose_file_is_not_scanned(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="")
        root, reg = self._git_tree({"docker/docker-compose.full.yml": stack},
                                   {"bases": ["docker/docker-compose.full.yml"], "overlays": {}, "exempt": {}})
        self._write("docker/docker-compose.override.yml", stack, root=root)  # untracked, as the gitignored one
        r = self._run("--root", root, "--registry", reg, env={"CHECK_COMPOSE_REDIS_WIRING_DOCKER": self._fake_docker()})
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_file_registered_twice_or_missing_fails(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="")
        root, reg = self._git_tree(
            {"docker/docker-compose.full.yml": stack},
            {"bases": ["docker/docker-compose.full.yml", "docker/docker-compose.gone.yml"], "overlays": {},
             "exempt": {"docker/docker-compose.full.yml": "test"}})
        r = self._run("--root", root, "--registry", reg, env={"CHECK_COMPOSE_REDIS_WIRING_DOCKER": self._fake_docker()})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.full.yml: registered in BASES and EXEMPT", r.stdout)
        self.assertIn("docker/docker-compose.gone.yml: registered but not a tracked compose file", r.stdout)

    def test_an_exempt_file_is_not_rendered(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="")
        root, reg = self._git_tree(
            {"docker/docker-compose.full.yml": stack, "docker/docker-compose.side.yml": "services: {}\n"},
            {"bases": ["docker/docker-compose.full.yml"], "overlays": {},
             "exempt": {"docker/docker-compose.side.yml": "side stack"}})
        log = os.path.join(self.tmp, "calls.log")
        fake = self._fake_docker(script="#!/bin/sh\n"
                                        f"echo \"$*\" >> '{log}'\n"
                                        "case \"$*\" in *--profiles*) exit 0;; esac\n"
                                        f"cat <<'JSON'\n{json.dumps(_PASSING)}\nJSON\n")
        r = self._run("--root", root, "--registry", reg, env={"CHECK_COMPOSE_REDIS_WIRING_DOCKER": fake})
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        with open(log, encoding="utf-8") as fh:
            calls = fh.read()
        self.assertNotIn("docker-compose.side.yml", calls)
        self.assertIn("docker-compose.full.yml", calls)

    def test_the_render_environment_drops_the_callers_and_fills_the_examples(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="")
        root, reg = self._git_tree(
            {"docker/docker-compose.full.yml": stack,
             "docker/.env.full.example": "# comment\nSERVICE_KEY=\nAMI_PASSWORD=CHANGE_ME_AMI\nQUOTED=\"q v\"\n"},
            {"bases": ["docker/docker-compose.full.yml"], "overlays": {}, "exempt": {}})
        dump = os.path.join(self.tmp, "env.dump")
        fake = self._fake_docker(script="#!/bin/sh\n"
                                        f"env > '{dump}'\n"
                                        "case \"$*\" in *--profiles*) exit 0;; esac\n"
                                        f"cat <<'JSON'\n{json.dumps(_PASSING)}\nJSON\n")
        r = self._run("--root", root, "--registry", reg,
                      env={"CHECK_COMPOSE_REDIS_WIRING_DOCKER": fake, "INHERITED_ONLY": "leaks",
                           "SERVICE_KEY": "from-the-caller"})
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        with open(dump, encoding="utf-8") as fh:
            seen = dict(line.rstrip("\n").split("=", 1) for line in fh if "=" in line)
        self.assertNotIn("INHERITED_ONLY", seen)
        self.assertEqual(seen.get("SERVICE_KEY"), "filled-by-check-compose-redis-wiring")
        self.assertEqual(seen.get("AMI_PASSWORD"), "CHANGE_ME_AMI")
        self.assertEqual(seen.get("QUOTED"), "q v")

    def test_render_env_carries_the_render_only_values(self):
        mod = _load_module()
        env = mod.render_env(_REPO, ["docker/demo/docker-compose.demo.yml",
                                     "docker/smoke/docker-compose.smoke-override.yml"])
        self.assertEqual(env["PLATFORM_API_IMAGE"], "render-only.invalid/verbara-platform-api:render")

    def test_exits_2_when_docker_compose_fails_to_render(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="")
        root, reg = self._git_tree({"docker/docker-compose.full.yml": stack},
                                   {"bases": ["docker/docker-compose.full.yml"], "overlays": {}, "exempt": {}})
        r = self._run("--root", root, "--registry", reg, env={"CHECK_COMPOSE_REDIS_WIRING_DOCKER": "false"})
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("failed to render", r.stderr)

    def test_exits_2_when_docker_is_missing(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="")
        root, reg = self._git_tree({"docker/docker-compose.full.yml": stack},
                                   {"bases": ["docker/docker-compose.full.yml"], "overlays": {}, "exempt": {}})
        r = self._run("--root", root, "--registry", reg,
                      env={"CHECK_COMPOSE_REDIS_WIRING_DOCKER": os.path.join(self.tmp, "no-such-docker")})
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)

    def test_the_registry_holds_every_tracked_compose_file_of_this_repository(self):
        mod = _load_module()
        registry = mod.load_registry(None)
        self.assertEqual(mod.classify(mod.discover(_REPO), registry), [])


@unittest.skipUnless(_HAS_COMPOSE, "needs Docker Compose (CI always has it)")
class RealRenderTests(_Base):
    """The real `docker compose config`."""

    def test_r5_names_the_profile_that_holds_redis(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="    profiles: [cluster]")
        root, reg = self._git_tree({"docker/docker-compose.fixture.yml": stack},
                                   {"bases": ["docker/docker-compose.fixture.yml"], "overlays": {}, "exempt": {}})
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.fixture.yml: redis runs only under profile(s) cluster", r.stdout)
        self.assertNotIn("no redis service", r.stdout)

    def test_r5_names_the_profile_when_nothing_depends_on_redis(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="    profiles: [cluster]")
        stack = stack.replace("    depends_on:\n      redis:\n        condition: service_healthy\n", "")
        root, reg = self._git_tree({"docker/docker-compose.fixture.yml": stack},
                                   {"bases": ["docker/docker-compose.fixture.yml"], "overlays": {}, "exempt": {}})
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.fixture.yml: redis runs only under profile(s) cluster", r.stdout)
        self.assertIn("depends_on.redis.condition is 'absent'", r.stdout)
        self.assertNotIn("no redis service", r.stdout)

    def test_an_overlay_edit_is_seen_through_the_render(self):
        base = _FIXTURE_STACK.format(api_extra="", redis_extra="")
        sets = "services:\n  platform-api:\n    environment:\n" + _POOL_LINE + "\n"
        other = "services:\n  platform-api:\n    environment:\n      Something__Else: \"1\"\n"
        root, reg = self._git_tree(
            {"docker/docker-compose.full.yml": base, "docker/docker-compose.scale.yml": sets,
             "docker/docker-compose.smb.yml": other},
            {"bases": ["docker/docker-compose.full.yml"],
             "overlays": {"docker/docker-compose.scale.yml": ["docker/docker-compose.full.yml"],
                          "docker/docker-compose.smb.yml": ["docker/docker-compose.full.yml"]},
             "exempt": {}})
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        lines = r.stdout.splitlines()
        self.assertTrue(any(line.startswith("docker/docker-compose.full.yml: platform-api environment."
                                            "Identity__JwtKeyRotation__UseRotationPool") for line in lines), r.stdout)
        self.assertTrue(any(line.startswith("docker/docker-compose.full.yml + docker/docker-compose.smb.yml: ")
                            for line in lines), r.stdout)
        self.assertFalse(any("docker-compose.scale.yml" in line for line in lines), r.stdout)

    def test_exits_2_naming_the_file_and_the_variable_it_cannot_fill(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE + "\n      Needed: ${NEEDED_VALUE:?set it}",
                                      redis_extra="")
        root, reg = self._git_tree({"docker/docker-compose.fixture.yml": stack},
                                   {"bases": ["docker/docker-compose.fixture.yml"], "overlays": {}, "exempt": {}})
        r = self._run("--root", root, "--registry", reg, env={"NEEDED_VALUE": "inherited-is-not-used"})
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.fixture.yml", r.stderr)
        self.assertIn("NEEDED_VALUE", r.stderr)

    # A stack whose hosts read their settings from `env_file:`, as production does: the guard renders it from the
    # base's example, never from the file on the caller's machine.
    _ENV_FILE_STACK = textwrap.dedent("""\
        services:
          platform-api:
            image: example.invalid/api:render
            env_file:
              - .env.fixture
            depends_on:
              redis:
                condition: service_healthy
          realtime:
            image: example.invalid/realtime:render
            env_file:
              - .env.fixture
          redis:
            image: redis:8-alpine
            healthcheck:
              test: ["CMD", "redis-cli", "ping"]
        """)
    _ENV_FILE_EXAMPLE = ("ConnectionStrings__Redis=redis:6379\nConnectionStrings__IdentityRedis=redis:6379\n"
                         "Identity__JwtKeyRotation__UseRotationPool=true\nServices__ServiceKey=\n")

    def _env_file_tree(self, example=_ENV_FILE_EXAMPLE, with_example=True):
        files = {"docker/docker-compose.fixture.yml": self._ENV_FILE_STACK}
        if with_example:
            files["docker/.env.fixture.example"] = example
        return self._git_tree(files, {"bases": ["docker/docker-compose.fixture.yml"], "overlays": {}, "exempt": {}})

    def test_env_file_is_read_from_the_bases_example(self):
        root, reg = self._env_file_tree()
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_env_file_ignores_the_file_on_the_callers_machine(self):
        # The operator's own .env.fixture (gitignored, absent in CI) would fail R1-R3 and R6; the example passes.
        root, reg = self._env_file_tree()
        self._write("docker/.env.fixture", "Redis__ConnectionString=redis:6379\n", root=root)
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_env_file_rules_read_what_the_example_gives(self):
        root, reg = self._env_file_tree(example="Redis__ConnectionString=redis:6379\nServices__ServiceKey=\n")
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.fixture.yml: platform-api sets Redis__ConnectionString", r.stdout)
        self.assertIn("docker/docker-compose.fixture.yml: realtime sets Redis__ConnectionString", r.stdout)
        self.assertIn("docker/docker-compose.fixture.yml: platform-api has no ConnectionStrings__Redis", r.stdout)
        self.assertIn("docker/docker-compose.fixture.yml: platform-api environment."
                      "Identity__JwtKeyRotation__UseRotationPool is ''", r.stdout)
        self.assertIn("docker/.env.fixture.example: assigns Redis__ConnectionString", r.stdout)

    def test_env_file_without_an_example_exits_2_naming_the_services(self):
        root, reg = self._env_file_tree(with_example=False)
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.fixture.yml: platform-api, realtime read env_file", r.stderr)

    def test_env_file_probe_failure_exits_2_with_its_error_not_the_callers_file(self):
        # A render with every profile on fails (a profiled service depends on an undefined one) while the default
        # render works: the guard reports that error instead of rendering from the operator's own .env.fixture.
        stack = self._ENV_FILE_STACK + ("  extra:\n    image: example.invalid/extra:render\n    profiles: [extra]\n"
                                        "    depends_on: [ghost]\n")
        root, reg = self._git_tree({"docker/docker-compose.fixture.yml": stack,
                                    "docker/.env.fixture.example": self._ENV_FILE_EXAMPLE},
                                   {"bases": ["docker/docker-compose.fixture.yml"], "overlays": {}, "exempt": {}})
        self._write("docker/.env.fixture", self._ENV_FILE_EXAMPLE, root=root)
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.fixture.yml", r.stderr)
        self.assertIn("ghost", r.stderr)

    def test_r5_reads_the_healthcheck_of_a_profiled_redis(self):
        stack = _FIXTURE_STACK.format(api_extra=_POOL_LINE, redis_extra="    profiles: [cluster]")
        stack = stack.replace("    depends_on:\n      redis:\n        condition: service_healthy\n", "")
        stack = stack.replace("    healthcheck:\n      test: [\"CMD\", \"redis-cli\", \"ping\"]\n", "")
        root, reg = self._git_tree({"docker/docker-compose.fixture.yml": stack},
                                   {"bases": ["docker/docker-compose.fixture.yml"], "overlays": {}, "exempt": {}})
        r = self._run("--root", root, "--registry", reg)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("redis runs only under profile(s) cluster", r.stdout)
        self.assertIn("docker/docker-compose.fixture.yml: redis no healthcheck", r.stdout)

    def test_demo_with_smoke_override_renders_without_platform_api_image(self):
        mod = _load_module()
        saved = os.environ.pop("PLATFORM_API_IMAGE", None)
        try:
            with tempfile.NamedTemporaryFile("w", suffix=".env") as empty:
                services, _ = mod.render(_REPO, ("docker/demo/docker-compose.demo.yml",
                                                 "docker/smoke/docker-compose.smoke-override.yml"), empty.name)
        finally:
            if saved is not None:
                os.environ["PLATFORM_API_IMAGE"] = saved
        self.assertEqual(services["platform-api"]["image"], "render-only.invalid/verbara-platform-api:render")

    def test_production_redis_keeps_its_data_in_a_named_volume(self):
        # The Api's signing keys live in this Redis: a `down` and `up` without a volume would refuse every token issued.
        mod = _load_module()
        with tempfile.NamedTemporaryFile("w", suffix=".env") as empty:
            services, _ = mod.render(_REPO, ("docker/docker-compose.production.yml",), empty.name)
        mounts = [(v.get("type"), v.get("target")) for v in services["redis"].get("volumes", [])]
        self.assertIn(("volume", "/data"), mounts)

    def test_every_registered_render_renders_in_a_clean_environment(self):
        # Only PATH and HOME inherited, as on a CI runner without docker/.env*: no render may stop on a variable.
        r = self._run(clean_env=True)
        self.assertNotEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertEqual(r.stderr, "", r.stderr)


if __name__ == "__main__":
    unittest.main()
