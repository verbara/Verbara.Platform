"""Unit tests for check-service-caller-routing.py (Realtime and the mail service call the Api at its inside address).

Each case writes a small tree (Realtime's Program.cs, a mail source naming its setting, compose files, env files) to a
temp directory and runs the script as a subprocess against it with --rendered (a chart render written by hand), so
every case goes through the one production code path. Two self-tests run against the repository itself, the second
through `helm template` when helm is installed. Needs PyYAML, which the `coverage-scripts` CI job installs.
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
    ?? "http://platform-api:5000";
"""
_MAIL = 'Require(failures, "CsatCapture:ApiBaseAddress", forward.ApiBaseAddress);\n'

_STACK = """services:
  platform-api:
    image: ghcr.io/verbara/platform/api:v1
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

_INSIDE_K8S = 'value: "http://platform-api.r55-platform.svc.cluster.local:5000"'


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

    def _stack(self, realtime="http://platform-api:5000", mail="http://platform-api:5000",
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
        self._stack(realtime="http://platform-api:5000/")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_mail_forwarder_pointed_at_the_gateway_fails(self):
        for gateway in ("http://nginx-gateway", "http://nginx-gateway:80", "http://nginx-lb", "http://localhost:5000",
                        "https://contact.example.com", "http://platform-api:5001", "https://platform-api:5000"):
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
        self._stack(mail="${CSAT_API:-http://platform-api:5000}")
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
                    "# CsatCapture__ApiBaseAddress=http://platform-api:5000\nServices__PlatformApi__BaseUrl=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("2 env file line(s)", r.stdout)

    def test_the_operators_own_env_file_is_not_read(self):
        self._write("docker/.env", "CsatCapture__ApiBaseAddress=http://nginx-gateway\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_realtimes_fallback_is_read_from_the_code(self):
        self._write("src/Verbara.Platform.Realtime/Program.cs", _REALTIME.replace("platform-api:5000", "nginx-gateway"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("Realtime falls back to 'http://nginx-gateway'", r.stdout)

    def test_a_missing_code_pattern_is_an_input_error(self):
        self._write("src/Verbara.Platform.Realtime/Program.cs", "var x = 1;\n")
        self.assertEqual(self._run().returncode, 2)
        self._write("src/Verbara.Platform.Realtime/Program.cs", _REALTIME)
        self._write("src/Verbara.Platform.Mail/Services/Validator.cs", 'Require(failures, "Csat:Other", x);\n')
        self.assertEqual(self._run().returncode, 2)

    def test_helm_service_addresses_pass(self):
        for value in ("http://platform-api:5000", "http://platform-api.r55-platform:5000",
                      "http://platform-api.r55-platform.svc:5000"):
            with self.subTest(value=value):
                self._render(f'value: "{value}"')
                r = self._run()
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_helm_gateway_or_other_port_fails(self):
        for value in ("http://platform-web.r55-platform.svc.cluster.local:80", "https://api.example.com",
                      "http://platform-api.r55-platform.svc.cluster.local:8080",
                      "http://platform-api.other-ns.svc.cluster.local:5000"):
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

    def test_a_render_without_the_api_service_is_an_input_error(self):
        self._write("rendered.yaml", _RENDER.format(entry=_INSIDE_K8S).replace("name: platform-api", "name: other"))
        self.assertEqual(self._run().returncode, 2)

    def test_nothing_found_is_an_input_error(self):
        os.remove(os.path.join(self.root, "docker", "docker-compose.full.yml"))
        r = self._run()
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)

    def test_the_repository_passes_with_a_rendered_chart(self):
        if shutil.which("helm") is None:
            self.skipTest("helm is not installed")
        r = subprocess.run([sys.executable, _SCRIPT], capture_output=True, text=True, timeout=120, check=False)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        # Realtime and the mail service in the reference SMB stack, Realtime in the full and demo stacks.
        self.assertIn("4 compose setting(s)", r.stdout)


if __name__ == "__main__":
    unittest.main()
