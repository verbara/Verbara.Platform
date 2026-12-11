"""Unit tests: the demo stack's seed (`docker/demo/demo-reset.sh`) issues only calls the Api of its own tree accepts,
reports every refused call and fails the run (evaluation-stacks-share-the-identity-keyring, design D4).

Two kinds of test. The contract tests read the script and the Api's source: usage types inside the Api's enum, no
`unit` member in a rate, no `/admin` call under the `platform` tenant, no `userId` literal in a user or agent payload,
every call path mapped by a `Map*` call of the Api (with its verb), every Api call through the one helper and none
followed by `|| true`, and the licence-mode lines (the plan line names no licence-gated feature; the closing notice
names exactly the features the Api's routes gate with `RequireLicenseFeature`). The executable tests run a copy of
the script in a sandbox (the `test_service_key_entry_points.py` pattern): a stub `docker` that lets every Compose
call succeed and answers health polls, and a stub `curl` that records each call and answers from a scripted table.
Stdlib unittest only.
"""
import json
import os
import re
import shutil
import subprocess
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_REPO = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))
_SCRIPT = os.path.join(_REPO, "docker", "demo", "demo-reset.sh")
_API_SRC = os.path.join(_REPO, "src", "Verbara.Platform.Api")
_USAGE_TYPE = os.path.join(_REPO, "src", "Verbara.Platform.Billing", "UsageType.cs")

_VERBS = ("GET", "POST", "PUT", "DELETE", "PATCH")
# One Api call of the seed: `api METHOD PATH TOKEN TENANT [BODY]`, possibly inside `$( ... )`.
_CALL = re.compile(r"(?<![\w-])api\s+(GET|POST|PUT|DELETE|PATCH)\s+\"?([^\s\"]+)\"?\s+(\S+)\s+(\S+)(.*)$")


def _read(path):
    with open(path, encoding="utf-8") as fh:
        return fh.read()


def _script_lines():
    return _read(_SCRIPT).splitlines()


def _helper_bounds(lines):
    """First and last line index of the `api()` helper function, or (None, None)."""
    start = next((i for i, line in enumerate(lines) if re.match(r"^api\(\)\s*\{", line)), None)
    if start is None:
        return None, None
    end = next((i for i in range(start + 1, len(lines)) if lines[i].startswith("}")), None)
    return start, end


def _calls(lines=None):
    out = []
    for i, line in enumerate(_script_lines() if lines is None else lines):
        if line.lstrip().startswith("#"):
            continue
        m = _CALL.search(line)
        if m:
            out.append({"line": i + 1, "method": m.group(1), "path": m.group(2), "token": m.group(3),
                        "tenant": m.group(4).strip("\"'"), "rest": m.group(5), "text": line})
    return out


def _tenant_values(tenant, lines):
    """Every value the tenant argument of a call can take, or None when one of them is not a literal.

    A literal argument is itself. A `$VAR` / `${VAR}` argument takes every value any `VAR=` assignment of the script
    gives it (wherever it sits, so a later reassignment counts); it is unresolved when it has no assignment, when an
    assignment is not a plain literal, or when a `for`/`read` sets it.
    """
    m = re.fullmatch(r"\$\{?(\w+)\}?", tenant)
    if not m:
        return None if "$" in tenant or "`" in tenant else [tenant]
    name, values = m.group(1), []
    for line in lines:
        code = line.strip()
        if code.startswith("#"):
            continue
        if re.search(rf"\bfor\s+{name}\b|\bread\b[^;|&]*\b{name}\b", code):
            return None
        for a in re.finditer(rf"(?:^|[\s;&|(])(?:export\s+|local\s+|readonly\s+)?{name}=(\S*)", code):
            value = a.group(1).strip("\"'")
            if not value or "$" in value or "`" in value or "(" in value:
                return None
            values.append(value)
    return values or None


def _admin_tenant_violations(lines):
    """One message per `/admin` call whose tenant is, or may be, the `platform` tenant (the Api answers 409)."""
    out = []
    for call in _calls(lines):
        if not re.match(r"^(/api/v1)?/admin/", call["path"]):
            continue
        values = _tenant_values(call["tenant"], lines)
        if values is None:
            out.append(f"line {call['line']}: tenant {call['tenant']!r} does not resolve to a literal")
        elif any(v.lower() == "platform" or not v for v in values):
            out.append(f"line {call['line']}: /admin call under tenant {call['tenant']!r} = {values} (409 under platform)")
    return out


def _api_routes():
    """(verbs -> templates) and the group prefixes, from every Map* call of the Api's source."""
    routes, groups = [], set()
    for dirpath, _dirs, files in os.walk(_API_SRC):
        if os.sep + "bin" in dirpath or os.sep + "obj" in dirpath:
            continue
        for name in files:
            if not name.endswith(".cs"):
                continue
            text = _read(os.path.join(dirpath, name))
            for m in re.finditer(r"\.Map(Get|Post|Put|Delete|Patch|Group|HealthChecks)\(\s*\"([^\"]*)\"", text):
                kind, template = m.group(1), m.group(2)
                if kind == "Group":
                    groups.add(template)
                elif kind == "HealthChecks":
                    routes.append(("GET", template))
                else:
                    routes.append((kind.upper(), template))
    return routes, groups


def _segments(template):
    return [s for s in template.strip("/").split("/") if s]


def _matches(path_segments, template_segments):
    if len(path_segments) != len(template_segments):
        return False
    return all(t.startswith("{") or t == p for p, t in zip(path_segments, template_segments))


def _mapped(method, path, routes, groups):
    path = path.split("?", 1)[0]
    candidates = [path]
    if path.startswith("/api/v1/"):
        candidates.append(path[len("/api/v1"):])
    prefixes = [""] + sorted(groups) + [a + b for a in groups for b in groups]
    for cand in candidates:
        segs = _segments(cand)
        for verb, template in routes:
            if verb != method:
                continue
            for prefix in prefixes:
                if _matches(segs, _segments(prefix) + _segments(template)):
                    return True
    return False


def _licence_features():
    """Every LicenseFeature a route of the Api gates with RequireLicenseFeature (named constants resolved)."""
    consts, used = {}, set()
    for dirpath, _dirs, files in os.walk(_API_SRC):
        for name in files:
            if name.endswith(".cs"):
                text = _read(os.path.join(dirpath, name))
                for m in re.finditer(r"const\s+LicenseFeature\s+(\w+)\s*=\s*([^;]+);", text):
                    consts[m.group(1)] = set(re.findall(r"LicenseFeature\.(\w+)", m.group(2)))
    for dirpath, _dirs, files in os.walk(_API_SRC):
        for name in files:
            if name.endswith(".cs"):
                text = _read(os.path.join(dirpath, name))
                for m in re.finditer(r"\.RequireLicenseFeature\(([^)]*)\)", text):
                    arg = m.group(1)
                    used |= set(re.findall(r"LicenseFeature\.(\w+)", arg))
                    for ident in re.findall(r"\b(\w+)\b", arg):
                        used |= consts.get(ident, set())
                        used |= consts.get(ident.split(".")[-1], set())
    return used


class SeedContractTest(unittest.TestCase):
    def test_the_seed_sends_its_api_calls_through_one_helper(self):
        lines = _script_lines()
        start, end = _helper_bounds(lines)
        self.assertIsNotNone(start, "demo-reset.sh must define the api() helper every Api call goes through")
        self.assertTrue(_calls(), "no `api METHOD PATH ...` call found")
        for i, line in enumerate(lines):
            code = line.split("#", 1)[0] if not line.lstrip().startswith("#") else ""
            if re.search(r"(?<![\w-])curl\b", code):
                self.assertTrue(start < i < end, f"line {i + 1} calls curl outside the api() helper: {line.strip()}")

    def test_no_api_call_is_followed_by_or_true(self):
        for call in _calls():
            self.assertNotRegex(call["text"], r"\|\|\s*true", f"line {call['line']} swallows a refusal")

    def test_every_call_path_is_mapped_by_the_api(self):
        routes, groups = _api_routes()
        self.assertTrue(routes)
        for call in _calls():
            self.assertTrue(_mapped(call["method"], call["path"], routes, groups),
                            f"line {call['line']}: {call['method']} {call['path']} is mapped by no Map* call of the Api")

    def test_no_admin_call_runs_under_the_platform_tenant(self):
        self.assertTrue(any(re.match(r"^(/api/v1)?/admin/", c["path"]) for c in _calls()), "the seed makes no /admin call")
        self.assertEqual(_admin_tenant_violations(_script_lines()), [])

    def test_the_tenant_check_resolves_the_variable_an_admin_call_names(self):
        lines = _script_lines()
        assign = next(i for i, line in enumerate(lines) if re.match(r"^\s*T=demo\s*$", line))
        first_admin = next(c["line"] - 1 for c in _calls() if c["tenant"] == "$T" and "/admin/" in c["path"])
        cases = {
            "T set to platform": lines[:assign] + ["    T=platform"] + lines[assign + 1:],
            "T set to platform, quoted": lines[:assign] + ['    T="platform"'] + lines[assign + 1:],
            "T reassigned to platform after the first call":
                lines[:first_admin + 1] + ["    T=platform"] + lines[first_admin + 1:],
            "T taken from a command": lines[:assign] + ["    T=$(cat tenant)"] + lines[assign + 1:],
            "T never assigned": lines[:assign] + lines[assign + 1:],
            "T read from a loop": lines[:assign] + ["    for T in demo platform; do :; done"] + lines[assign + 1:],
            "literal platform tenant":
                lines[:first_admin] + [lines[first_admin].replace('"$T"', "platform", 1)] + lines[first_admin + 1:],
        }
        for name, mutated in cases.items():
            with self.subTest(name):
                self.assertNotEqual(_admin_tenant_violations(mutated), [], name)

    def test_user_and_agent_payloads_carry_no_user_id_literal(self):
        user_id = re.compile(r"\\?\"userId\\?\"\s*:\s*\\?\"([^\"\\]*)")
        seen_agent = False
        for call in _calls():
            if call["method"] != "POST":
                continue
            if call["path"].endswith("/admin/users"):
                self.assertIsNone(user_id.search(call["rest"]),
                                  f"line {call['line']}: a user payload must not choose its own id")
            elif call["path"].endswith("/admin/agents"):
                seen_agent = True
                m = user_id.search(call["rest"])
                self.assertIsNotNone(m, f"line {call['line']}: an agent payload names its user")
                self.assertTrue(m.group(1).startswith("$"),
                                f"line {call['line']}: userId must be the id the Api returned, not a literal")
        self.assertTrue(seen_agent, "the seed creates no agent")

    def test_rates_use_the_apis_usage_types_and_no_unit(self):
        text = _read(_SCRIPT)
        enum = set(re.findall(r"^\s*(\w+),?\s*$", _read(_USAGE_TYPE).split("{", 1)[1], re.M))
        used = re.findall(r"\\?\"usageType\\?\"\s*:\s*\\?\"(\w+)", text)
        self.assertTrue(used, "the seed's rate card names no usage type")
        for u in used:
            self.assertIn(u, enum, f"usage type {u} is not in the Api's UsageType enum")
        self.assertNotRegex(text, r"\\?\"unit\\?\"\s*:", "a rate has no unit member: the endpoint does not read it")

    def test_the_plan_line_names_no_licence_gated_feature(self):
        gated = _licence_features()
        plan_lines = [line for line in _script_lines() if "demo=Pro" in line and "echo" in line and "OK" in line]
        self.assertTrue(plan_lines, "the step 8.5 OK line is gone")
        for line in plan_lines:
            for f in ("Webhooks", "KnowledgeBase", "Flows"):
                self.assertIn(f, line)
            for word in re.findall(r"\b[A-Z][A-Za-z]+\b", line):
                self.assertNotIn(word, gated | {"ScheduledReports", "AnalyticsExport"},
                                 f"the plan line promises {word}, whose routes need a licence")

    def test_the_closing_notice_names_every_licence_gated_feature(self):
        gated = _licence_features()
        self.assertTrue(gated)
        text = _read(_SCRIPT)
        m = re.search(r"LICENCE_GATED=\"([^\"]*)\"", text)
        self.assertIsNotNone(m, "the community-mode notice lists the licence-gated features in LICENCE_GATED")
        self.assertEqual(set(m.group(1).split()), gated)
        self.assertNotRegex(text, r"https?://[^\s\"]*licen", "the notice names no licence-issuing URL")


_DOCKER_STUB = """#!/usr/bin/env bash
if [ "${1:-}" = "compose" ]; then
  for a in "$@"; do
    if [ "$a" = "ps" ]; then echo healthy; exit 0; fi
  done
fi
exit 0
"""

# Records every call as JSON and answers from $STUB_TABLE ({"METHOD path": status}); every other call 200 with a
# body that carries the ids and tokens the seed reads. Honours -o, -w '%{http_code}' and -f as curl does.
_CURL_STUB = """#!/usr/bin/env python3
import json, os, sys
args = sys.argv[1:]
method, url, out, fmt, fail, data = "GET", None, None, None, False, None
i = 0
while i < len(args):
    a = args[i]
    if a == "-X": method = args[i + 1]; i += 1
    elif a == "-o": out = args[i + 1]; i += 1
    elif a == "-w": fmt = args[i + 1]; i += 1
    elif a in ("-d", "--data", "--data-raw"): data = args[i + 1]; i += 1
    elif a == "-H": i += 1
    elif a.startswith("http"): url = a
    elif a.startswith("-") and not a.startswith("--") and "f" in a[1:]: fail = True
    i += 1
if data is not None and method == "GET": method = "POST"
path = url.split("://", 1)[1].split("/", 1)[1] if url else ""
path = "/" + path.split("?", 1)[0]
table = json.load(open(os.environ["STUB_TABLE"]))
with open(os.environ["STUB_CALLS"], "a") as fh:
    n = sum(1 for _ in open(os.environ["STUB_CALLS"])) if os.path.getsize(os.environ["STUB_CALLS"]) else 0
    fh.write(json.dumps({"method": method, "path": path}) + "\\n")
status = table.get(f"{method} {path}", 200)
body = json.dumps({"id": f"id-{n}", "agentId": f"agent-{n}", "accessToken": "stub-token",
                   "managementApiKey": "stub-management-key", "status": "Healthy"}) if status < 300 else \
    json.dumps({"title": "refused by the stub"})
if out:
    open(out, "w").write(body)
else:
    sys.stdout.write(body)
if fmt:
    sys.stdout.write(fmt.replace("%{http_code}", str(status)))
sys.exit(22 if fail and status >= 400 else 0)
"""

_REFUSED = "PUT /api/v1/admin/channels/webchat"
_LATER = "POST /api/v1/admin/teams"


class SeedRunTest(unittest.TestCase):
    def _run(self, table):
        root = tempfile.mkdtemp(prefix="demo-seed-")
        self.addCleanup(shutil.rmtree, root, True)
        bin_dir = os.path.join(root, "bin")
        os.makedirs(bin_dir)
        for name, body in (("docker", _DOCKER_STUB), ("curl", _CURL_STUB), ("sleep", "#!/bin/sh\nexit 0\n")):
            path = os.path.join(bin_dir, name)
            with open(path, "w", encoding="utf-8") as fh:
                fh.write(body)
            os.chmod(path, 0o755)
        demo = os.path.join(root, "docker", "demo")
        os.makedirs(demo)
        shutil.copy2(_SCRIPT, os.path.join(demo, "demo-reset.sh"))
        shutil.copy2(os.path.join(_REPO, "docker", "demo", "docker-compose.demo.yml"), demo)
        with open(os.path.join(demo, ".env.demo"), "w", encoding="utf-8") as fh:
            fh.write("POSTGRES_PASSWORD=x\n")
        calls = os.path.join(root, "calls.jsonl")
        open(calls, "w").close()
        table_path = os.path.join(root, "table.json")
        with open(table_path, "w", encoding="utf-8") as fh:
            json.dump(table, fh)
        env = {k: v for k, v in os.environ.items() if k != "SERVICE_KEY"}
        env.update(PATH=bin_dir + os.pathsep + env.get("PATH", ""), STUB_TABLE=table_path, STUB_CALLS=calls)
        result = subprocess.run(["bash", os.path.join(demo, "demo-reset.sh")], env=env, capture_output=True,
                                text=True, timeout=120, cwd=root)
        with open(calls, encoding="utf-8") as fh:
            made = [json.loads(line) for line in fh if line.strip()]
        return result, [f"{c['method']} {c['path']}" for c in made]

    def test_a_refused_call_is_printed_the_run_continues_and_exits_non_zero(self):
        result, made = self._run({_REFUSED: 400})
        out = result.stdout + result.stderr
        self.assertIn(_REFUSED, made)
        self.assertGreaterEqual(out.count(f"{_REFUSED} -> 400"), 2,
                                f"the refusal is printed when it happens and again in the summary:\n{out}")
        self.assertIn(_LATER, made[made.index(_REFUSED):], "a call scheduled after the refusal is still made")
        self.assertRegex(out, r"refused: 1\b", out)
        self.assertNotEqual(result.returncode, 0, out)

    def test_a_clean_run_reports_zero_refused_calls_and_exits_0(self):
        result, made = self._run({})
        out = result.stdout + result.stderr
        self.assertTrue(made)
        self.assertRegex(out, r"refused: 0\b", out)
        self.assertEqual(result.returncode, 0, out)
        tail = [line for line in result.stdout.splitlines() if line.strip()]
        self.assertIn("modo comunidad", "\n".join(tail[-4:]).lower(), "the output ends with the community-mode notice")


if __name__ == "__main__":
    unittest.main()
