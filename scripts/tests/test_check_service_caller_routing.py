"""Unit tests for check-service-caller-routing.py (Realtime and the mail service call the Api at its inside address).

Each case writes a small tree (Realtime's Program.cs, a mail source naming its setting, compose files, env files) to a
temp directory and runs the script as a subprocess against it with --rendered (a chart render written by hand), so
every case goes through the one production code path. Two self-tests run against the repository itself, the second
through `helm template` when helm is installed. Needs PyYAML, which the `coverage-scripts` CI job installs.

service-routes-listen-inside (task 1.6): the service routes answer only on the Api's internal port, so the inside
address is `http://platform-api:5001` in Compose and `http://platform-api-internal:<api.internalPort>` in the chart;
a caller on `:5000` or with a dotted host fails, and every compose Api service (found by its image or by a build of
the Api's Dockerfile, never by its name) binds the internal port in its `ASPNETCORE_URLS`.
"""
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-service-caller-routing.py")
_REPO = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))

_REALTIME = """
var platformApiBaseUrl = builder.Configuration["Services:PlatformApi:BaseUrl"]
    ?? "http://platform-api:5001";
"""
_MAIL = 'Require(failures, "CsatCapture:ApiBaseAddress", forward.ApiBaseAddress);\n'

_STACK = """services:
  platform-api:
    image: ghcr.io/verbara/platform/api:v1
    environment:
      ASPNETCORE_URLS: "http://+:5000;http://+:5001"
  realtime:
    image: ghcr.io/verbara/platform/realtime:v1
    environment:
      Services__PlatformApi__BaseUrl: {realtime}
  mail:
    image: ghcr.io/verbara/platform/mail:v1
    environment:
      CsatCapture__ApiBaseAddress: {mail}
"""

_RENDER = """---
apiVersion: v1
kind: Service
metadata:
  name: platform-api
  namespace: r55-platform
spec:
  ports:
    - name: http
      port: 5000
---
apiVersion: v1
kind: Service
metadata:
  name: platform-api-internal
  namespace: r55-platform
spec:
  ports:
    - name: internal
      port: 5001
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: realtime
spec:
  template:
    spec:
      containers:
        - name: realtime
          env:
            - name: Services__PlatformApi__BaseUrl
              {entry}
"""

_INSIDE_K8S = 'value: "http://platform-api-internal:5001"'


class CheckServiceCallerRoutingTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="caller-routing-")
        self.addCleanup(shutil.rmtree, self.root, True)
        self._write("src/Verbara.Platform.Realtime/Program.cs", _REALTIME)
        self._write("src/Verbara.Platform.Mail/Services/Validator.cs", _MAIL)
        self._stack()
        self._render()

    def _write(self, rel, text):
        path = os.path.join(self.root, rel)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            fh.write(text)

    def _stack(self, realtime="http://platform-api:5001", mail="http://platform-api:5001",
               rel="docker/docker-compose.full.yml"):
        self._write(rel, _STACK.format(realtime=realtime, mail=mail))

    def _render(self, entry=_INSIDE_K8S):
        self._write("rendered.yaml", _RENDER.format(entry=entry))

    def _run(self):
        return subprocess.run([sys.executable, _SCRIPT, "--root", self.root, "--rendered",
                               os.path.join(self.root, "rendered.yaml")],
                              capture_output=True, text=True, timeout=60, check=False)

    def test_passes_when_every_caller_uses_the_inside_address(self):
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("2 compose setting(s)", r.stdout)

    def test_a_trailing_slash_is_the_same_address(self):
        self._stack(realtime="http://platform-api:5001/")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_mail_forwarder_pointed_at_the_gateway_fails(self):
        for gateway in ("http://nginx-gateway", "http://nginx-gateway:80", "http://nginx-lb", "http://localhost:5001",
                        "https://contact.example.com", "http://platform-api:5000", "https://platform-api:5001"):
            with self.subTest(gateway=gateway):
                self._stack(mail=gateway)
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("docker/docker-compose.full.yml: mail sets CsatCapture__ApiBaseAddress", r.stdout)
                self.assertIn("HttpCsatEmailCaptureForwarder", r.stdout)

    def test_realtime_pointed_at_the_gateway_fails(self):
        self._stack(realtime="http://nginx-gateway")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("realtime sets Services__PlatformApi__BaseUrl to 'http://nginx-gateway'", r.stdout)

    def test_a_default_is_read_with_and_without_the_stack_example(self):
        self._stack(mail="${CSAT_API:-http://platform-api:5001}")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self._write("docker/.env.full.example", "CSAT_API=http://nginx-gateway\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("read with docker/.env.full.example", r.stdout)

    def test_a_default_that_is_the_gateway_fails_without_an_example(self):
        self._stack(mail="${CSAT_API:-http://nginx-gateway}")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("read with no .env", r.stdout)

    def test_a_required_variable_fails_because_the_operator_would_choose_the_address(self):
        self._stack(mail="${CSAT_API:?set CSAT_API}")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("reads CsatCapture__ApiBaseAddress from CSAT_API", r.stdout)

    def test_a_list_style_environment_and_any_key_case_are_read(self):
        self._write("docker/docker-compose.full.yml",
                    "services:\n  mail:\n    image: m\n    environment:\n"
                    "      - csatcapture__apibaseaddress=http://nginx-gateway\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)

    def test_a_commented_env_example_line_is_checked(self):
        self._write("docker/.env.production.example", "# CsatCapture__ApiBaseAddress=http://nginx-gateway\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/.env.production.example:1: CsatCapture__ApiBaseAddress is 'http://nginx-gateway' on a "
                      "commented line", r.stdout)

    def test_an_env_example_with_the_inside_address_or_empty_passes(self):
        self._write("docker/.env.production.example",
                    "# CsatCapture__ApiBaseAddress=http://platform-api:5001\nServices__PlatformApi__BaseUrl=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("2 env file line(s)", r.stdout)

    def test_the_operators_own_env_file_is_not_read(self):
        self._write("docker/.env", "CsatCapture__ApiBaseAddress=http://nginx-gateway\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_realtimes_fallback_is_read_from_the_code(self):
        self._write("src/Verbara.Platform.Realtime/Program.cs", _REALTIME.replace("platform-api:5001", "nginx-gateway"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("Realtime falls back to 'http://nginx-gateway'", r.stdout)

    def test_a_missing_code_pattern_is_an_input_error(self):
        self._write("src/Verbara.Platform.Realtime/Program.cs", "var x = 1;\n")
        self.assertEqual(self._run().returncode, 2)
        self._write("src/Verbara.Platform.Realtime/Program.cs", _REALTIME)
        self._write("src/Verbara.Platform.Mail/Services/Validator.cs", 'Require(failures, "Csat:Other", x);\n')
        self.assertEqual(self._run().returncode, 2)

    def test_helm_internal_service_address_passes(self):
        for value in ("http://platform-api-internal:5001", "http://platform-api-internal:5001/"):
            with self.subTest(value=value):
                self._render(f'value: "{value}"')
                r = self._run()
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_helm_internal_port_follows_the_rendered_internal_service(self):
        self._write("rendered.yaml", _RENDER.format(entry='value: "http://platform-api-internal:6001"')
                    .replace("port: 5001", "port: 6001"))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_helm_gateway_public_port_or_other_port_fails(self):
        for value in ("http://platform-web.r55-platform.svc.cluster.local:80", "https://api.example.com",
                      "http://platform-api:5000", "http://platform-api-internal:5000",
                      "http://platform-api-internal:8080", "http://platform-api:5001",
                      "http://platform-api.r55-platform.svc.cluster.local:5000"):
            with self.subTest(value=value):
                self._render(f'value: "{value}"')
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("Deployment/realtime container realtime Services__PlatformApi__BaseUrl", r.stdout)

    def test_helm_value_from_fails(self):
        self._render("valueFrom:\n                configMapKeyRef:\n                  name: x\n                  key: y")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("is not a literal value", r.stdout)

    def test_a_render_without_the_internal_service_is_an_input_error(self):
        self._write("rendered.yaml", _RENDER.format(entry=_INSIDE_K8S).replace("name: platform-api-internal",
                                                                               "name: other"))
        self.assertEqual(self._run().returncode, 2)

    # ── The caller host has no dot (design D11: a dotted Host's first label is read as the tenant) ──

    def test_a_dotted_caller_host_fails_in_compose(self):
        for value in ("http://platform-api.r55-platform:5001", "http://platform-api.local:5001"):
            with self.subTest(value=value):
                self._stack(mail=value)
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("mail sets CsatCapture__ApiBaseAddress", r.stdout)

    def test_a_dotted_caller_host_fails_in_helm(self):
        for value in ("http://platform-api-internal.r55-platform.svc.cluster.local:5001",
                      "http://platform-api-internal.r55-platform:5001", "http://platform-api-internal.r55-platform.svc:5001"):
            with self.subTest(value=value):
                self._render(f'value: "{value}"')
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("Deployment/realtime container realtime Services__PlatformApi__BaseUrl", r.stdout)
                self.assertIn("dot", r.stdout)

    def test_a_dotted_caller_host_fails_in_an_env_file_and_in_realtimes_fallback(self):
        self._write("docker/.env.production.example",
                    "# CsatCapture__ApiBaseAddress=http://platform-api-internal.r55-platform.svc.cluster.local:5001\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/.env.production.example:1", r.stdout)
        os.remove(os.path.join(self.root, "docker", ".env.production.example"))
        self._write("src/Verbara.Platform.Realtime/Program.cs",
                    _REALTIME.replace("platform-api:5001", "platform-api.r55-platform:5001"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("Realtime falls back to", r.stdout)

    def test_the_public_port_fails_everywhere_a_caller_reads_it(self):
        self._stack(realtime="http://platform-api:5000")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("realtime sets Services__PlatformApi__BaseUrl to 'http://platform-api:5000'", r.stdout)
        self._stack()
        self._write("docker/.env.production.example", "Services__PlatformApi__BaseUrl=http://platform-api:5000\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/.env.production.example:1", r.stdout)
        os.remove(os.path.join(self.root, "docker", ".env.production.example"))
        self._write("src/Verbara.Platform.Realtime/Program.cs", _REALTIME.replace("5001", "5000"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("Realtime falls back to 'http://platform-api:5000'", r.stdout)

    # ── Every compose Api service binds the internal port (design D5; audit round 6, F1) ──

    _API_IMAGE = "    image: ghcr.io/verbara/platform/api:${PLATFORM_API_TAG:-v2.44.0}\n"
    _API_BUILD = "    build:\n      context: ..\n      dockerfile: Dockerfile\n"

    def _api_stack(self, source, urls, name="platform-api", rel="docker/docker-compose.verified.yml"):
        env = "" if urls is None else f'    environment:\n      ASPNETCORE_URLS: "{urls}"\n'
        self._write(rel, f"services:\n  {name}:\n{source}{env}")

    def test_an_api_service_that_binds_both_ports_passes(self):
        for source in (self._API_IMAGE, self._API_BUILD):
            for urls in ("http://+:5000;http://+:5001", "http://+:8080;http://+:5001"):
                with self.subTest(source=source, urls=urls):
                    self._api_stack(source, urls)
                    r = self._run()
                    self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_api_service_that_does_not_bind_the_internal_port_fails(self):
        for source in (self._API_IMAGE, self._API_BUILD):
            for urls in ("http://+:5000", "http://+:8080", "http://+:5001", None):
                with self.subTest(source=source, urls=urls):
                    self._api_stack(source, urls)
                    r = self._run()
                    self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                    self.assertIn("docker/docker-compose.verified.yml: platform-api", r.stdout)
                    self.assertIn("ASPNETCORE_URLS", r.stdout)
                    self.assertIn("5001", r.stdout)

    def test_an_api_service_that_binds_the_internal_port_on_loopback_only_fails(self):
        for host in ("localhost", "127.0.0.1", "[::1]"):
            with self.subTest(host=host):
                self._api_stack(self._API_BUILD, f"http://+:5000;http://{host}:5001")
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("docker/docker-compose.verified.yml: platform-api", r.stdout)
                self.assertIn("loopback", r.stdout)
        self._api_stack(self._API_BUILD, "http://+:5000;http://localhost:5001;http://0.0.0.0:5001")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_api_service_is_found_by_what_it_runs_not_by_its_name(self):
        # The root docker-compose.yml runs the Api as `platform` with `build: .` (audit round 6, F1).
        self._write("docker-compose.yml", "services:\n  platform:\n    build: .\n    ports:\n      - \"5000:5000\"\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker-compose.yml: platform", r.stdout)
        self.assertIn("ASPNETCORE_URLS", r.stdout)
        self._write("docker-compose.yml", "services:\n  platform:\n    build: .\n    environment:\n"
                    "      ASPNETCORE_URLS: \"http://+:5000;http://+:5001\"\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        for name in ("api", "backend"):
            with self.subTest(name=name):
                self._api_stack(self._API_IMAGE, "http://+:5000", name=name)
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(f"docker/docker-compose.verified.yml: {name}", r.stdout)
        self._api_stack("    image: verbara-platform-api:loadtest\n", None, name="api", rel="docker/docker-compose.loadtest.yml")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.loadtest.yml: api", r.stdout)

    def test_other_services_and_an_overlay_without_image_or_build_are_not_api_services(self):
        self._write("docker/docker-compose.verified.yml",
                    "services:\n"
                    "  realtime:\n    build:\n      context: ..\n      dockerfile: src/Verbara.Platform.Realtime/Dockerfile.realtime\n"
                    "  mail:\n    image: ghcr.io/verbara/platform/mail:v1\n"
                    "  web:\n    build:\n      context: ../../Verbara.Platform.Web\n      dockerfile: Dockerfile\n"
                    "  platform-api:\n    environment:\n      Services__ServiceKey: x\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_nothing_found_is_an_input_error(self):
        os.remove(os.path.join(self.root, "docker", "docker-compose.full.yml"))
        r = self._run()
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)

    def test_the_repository_passes_with_a_rendered_chart(self):
        if shutil.which("helm") is None:
            self.skipTest("helm is not installed")
        r = subprocess.run([sys.executable, _SCRIPT], capture_output=True, text=True, timeout=120, check=False)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        # Realtime and the mail service in the reference SMB stack, Realtime in the full, demo and production stacks.
        self.assertIn("5 compose setting(s)", r.stdout)


if __name__ == "__main__":
    unittest.main()
