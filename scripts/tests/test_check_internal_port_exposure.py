"""Unit tests for check-internal-port-exposure.py (service-routes-listen-inside, design D6 and D10, task 1.6).

Nothing this repository ships publishes or routes the Api's internal port: no tracked compose file publishes it (any
service, whatever its name), the chart carries it only on the ClusterIP Service `platform-api-internal`, which no
HTTPRoute references, no other Service resolves a `targetPort` to it, and the NetworkPolicy manifest admits it only
from same-namespace pods with the service-caller label, which the chart puts on Realtime's pods.

Each case writes a small tree (a compose file, the NetworkPolicy manifest, the chart's values and a chart render
written by hand) to a temp directory and runs the script as a subprocess against it (`--root`, `--manifest`,
`--values`, `--rendered`), so every case goes through the one production code path. One self-test runs against the
repository itself through `helm template` when helm is installed. Needs PyYAML, which the `coverage-scripts` CI job
installs.
"""
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-internal-port-exposure.py")

_VALUES = """\
api:
  port: 5000
  internalPort: 5001
"""

_COMPOSE = """\
services:
  platform-api:
    build:
      context: ..
      dockerfile: Dockerfile
    environment:
      ASPNETCORE_URLS: "http://+:5000;http://+:5001"
    ports:
      - "127.0.0.1:5000:5000"
  realtime:
    image: ghcr.io/verbara/platform/realtime:v1
    ports:
      - "5002:5002"
"""

_POLICY = """\
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: default-deny-ingress
  namespace: r55-platform
spec:
  podSelector: {}
  policyTypes:
    - Ingress
---
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: allow-api-ingress
  namespace: r55-platform
spec:
  podSelector:
    matchLabels:
      app.kubernetes.io/name: platform-api
  policyTypes:
    - Ingress
  ingress:
    - ports:
        - protocol: TCP
          port: 5000
---
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: allow-api-internal
  namespace: r55-platform
spec:
  podSelector:
    matchLabels:
      app.kubernetes.io/name: platform-api
  policyTypes:
    - Ingress
  ingress:
    - from:
        - podSelector:
            matchLabels:
              verbara.io/service-caller: "true"
      ports:
        - protocol: TCP
          port: 5001
"""

_RENDERED = """\
---
apiVersion: v1
kind: Service
metadata:
  name: platform-api
spec:
  type: ClusterIP
  selector:
    app.kubernetes.io/name: platform-api
  ports:
    - name: http
      port: 5000
      targetPort: http
---
apiVersion: v1
kind: Service
metadata:
  name: platform-api-internal
spec:
  type: ClusterIP
  selector:
    app.kubernetes.io/name: platform-api
  ports:
    - name: internal
      port: 5001
      targetPort: internal
---
apiVersion: v1
kind: Service
metadata:
  name: platform-realtime
spec:
  type: ClusterIP
  selector:
    app.kubernetes.io/name: platform-realtime
  ports:
    - name: http
      port: 5002
      targetPort: http
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: platform-api
spec:
  template:
    metadata:
      labels:
        app.kubernetes.io/name: platform-api
    spec:
      containers:
        - name: api
          ports:
            - name: http
              containerPort: 5000
            - name: internal
              containerPort: 5001
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: platform-realtime
spec:
  template:
    metadata:
      labels:
        app.kubernetes.io/name: platform-realtime
        verbara.io/service-caller: "true"
    spec:
      containers:
        - name: realtime
          ports:
            - name: http
              containerPort: 5002
---
apiVersion: gateway.networking.k8s.io/v1
kind: HTTPRoute
metadata:
  name: platform-api
spec:
  rules:
    - matches:
        - path:
            type: PathPrefix
            value: /
      backendRefs:
        - name: platform-api
          port: 5000
"""


class CheckInternalPortExposureTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="internal-port-exposure-")
        self.addCleanup(shutil.rmtree, self.root, True)
        self._write("docker/docker-compose.full.yml", _COMPOSE)
        self._write("network-policies.yaml", _POLICY)
        self._write("values.yaml", _VALUES)
        self._write("rendered.yaml", _RENDERED)

    def _write(self, rel, text):
        path = os.path.join(self.root, rel)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            fh.write(text)

    def _edit(self, rel, old, new):
        path = os.path.join(self.root, rel)
        with open(path, encoding="utf-8") as fh:
            text = fh.read()
        self.assertIn(old, text, "the fixture changed; the edit would be a no-op")
        self._write(rel, text.replace(old, new, 1))

    def _run(self):
        return subprocess.run([sys.executable, _SCRIPT, "--root", self.root,
                               "--manifest", os.path.join(self.root, "network-policies.yaml"),
                               "--values", os.path.join(self.root, "values.yaml"),
                               "--rendered", os.path.join(self.root, "rendered.yaml")],
                              capture_output=True, text=True, timeout=60, check=False)

    def _assert_fails(self, *needles):
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        for needle in needles:
            self.assertIn(needle, r.stdout)

    def test_passes_when_nothing_publishes_or_routes_the_internal_port(self):
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    # ── Compose: no service publishes the internal port, whatever its name ──

    def test_a_published_internal_port_fails_in_every_form_on_any_service(self):
        forms = ('"5001:5001"', '"127.0.0.1:5001:5001"', '"0.0.0.0:15001:5001"', '"5001"')
        for service in ("platform-api", "realtime"):
            for form in forms:
                with self.subTest(service=service, form=form):
                    ports = '      - "127.0.0.1:5000:5000"' if service == "platform-api" else '      - "5002:5002"'
                    self._write("docker/docker-compose.full.yml", _COMPOSE.replace(ports, f"{ports}\n      - {form}", 1))
                    self._assert_fails("docker/docker-compose.full.yml", service, "5001")

    def test_a_long_syntax_target_on_the_internal_port_fails(self):
        self._write("docker/docker-compose.full.yml", _COMPOSE.replace(
            '      - "127.0.0.1:5000:5000"\n',
            '      - "127.0.0.1:5000:5000"\n      - target: 5001\n        published: "5001"\n        host_ip: 127.0.0.1\n', 1))
        self._assert_fails("docker/docker-compose.full.yml", "platform-api", "5001")

    def test_the_root_compose_files_api_service_named_platform_is_scanned(self):
        # Audit round 6, missed P3: the root docker-compose.yml runs the Api as `platform`.
        self._write("docker-compose.yml",
                    'services:\n  platform:\n    build: .\n    ports:\n      - "5000:5000"\n      - "5001:5001"\n')
        self._assert_fails("docker-compose.yml", "platform", "5001")

    def test_a_published_public_port_alone_passes(self):
        self._write("docker-compose.yml", 'services:\n  platform:\n    build: .\n    ports:\n      - "5000:5000"\n')
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    # ── Chart: HTTPRoutes ──

    def test_an_httproute_to_the_internal_service_fails(self):
        self._edit("rendered.yaml", "        - name: platform-api\n          port: 5000\n",
                   "        - name: platform-api-internal\n          port: 5001\n")
        self._assert_fails("HTTPRoute/platform-api", "platform-api-internal")

    def test_an_httproute_to_the_internal_port_fails(self):
        self._edit("rendered.yaml", "        - name: platform-api\n          port: 5000\n",
                   "        - name: platform-api\n          port: 5001\n")
        self._assert_fails("HTTPRoute/platform-api", "5001")

    # ── Chart: Services ──

    def test_the_public_service_listing_the_internal_port_fails(self):
        self._edit("rendered.yaml", "      port: 5000\n      targetPort: http\n",
                   "      port: 5000\n      targetPort: http\n    - name: internal\n      port: 5001\n      targetPort: internal\n")
        self._assert_fails("Service/platform-api", "5001")

    def test_the_internal_service_listing_the_public_port_fails(self):
        self._edit("rendered.yaml", "      port: 5001\n      targetPort: internal\n",
                   "      port: 5001\n      targetPort: internal\n    - name: http\n      port: 5000\n      targetPort: http\n")
        self._assert_fails("Service/platform-api-internal", "5000")

    def test_the_public_service_targeting_the_internal_port_fails(self):
        for target in ("5001", "internal"):
            with self.subTest(target=target):
                self._write("rendered.yaml", _RENDERED.replace(
                    "      port: 5000\n      targetPort: http\n", f"      port: 5000\n      targetPort: {target}\n", 1))
                self._assert_fails("Service/platform-api", "targetPort")

    def test_another_service_resolving_to_the_internal_port_fails(self):
        self._write("rendered.yaml", _RENDERED + """\
---
apiVersion: v1
kind: Service
metadata:
  name: platform-api-debug
spec:
  selector:
    app.kubernetes.io/name: platform-api
  ports:
    - name: debug
      port: 8080
      targetPort: internal
""")
        self._assert_fails("Service/platform-api-debug", "targetPort")

    def test_the_internal_service_exposed_outside_the_cluster_fails(self):
        cases = {
            "type NodePort": ("  type: ClusterIP\n  selector:\n    app.kubernetes.io/name: platform-api\n  ports:\n"
                              "    - name: internal", "  type: NodePort\n  selector:\n    app.kubernetes.io/name: "
                              "platform-api\n  ports:\n    - name: internal"),
            "type LoadBalancer": ("  type: ClusterIP\n  selector:\n    app.kubernetes.io/name: platform-api\n  ports:\n"
                                  "    - name: internal", "  type: LoadBalancer\n  selector:\n    "
                                  "app.kubernetes.io/name: platform-api\n  ports:\n    - name: internal"),
            "nodePort": ("      port: 5001\n      targetPort: internal\n",
                         "      port: 5001\n      targetPort: internal\n      nodePort: 30501\n"),
            "externalIPs": ("  name: platform-api-internal\nspec:\n",
                            "  name: platform-api-internal\nspec:\n  externalIPs:\n    - 192.0.2.10\n"),
            "loadBalancerIP": ("  name: platform-api-internal\nspec:\n",
                               "  name: platform-api-internal\nspec:\n  loadBalancerIP: 192.0.2.11\n"),
        }
        for label, (old, new) in cases.items():
            with self.subTest(case=label):
                self.assertIn(old, _RENDERED)
                self._write("rendered.yaml", _RENDERED.replace(old, new, 1))
                self._assert_fails("Service/platform-api-internal")

    def test_the_internal_port_follows_the_values(self):
        self._write("values.yaml", _VALUES.replace("internalPort: 5001", "internalPort: 6001"))
        self._write("rendered.yaml", _RENDERED.replace("port: 5001", "port: 6001").replace("containerPort: 5001",
                                                                                            "containerPort: 6001"))
        self._write("network-policies.yaml", _POLICY.replace("port: 5001", "port: 6001"))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    # ── NetworkPolicy rule 13c and the caller label ──

    def test_rule_13c_on_another_port_fails(self):
        self._edit("network-policies.yaml", "          port: 5001\n", "          port: 5002\n")
        self._assert_fails("allow-api-internal", "5002")

    def test_rule_13c_on_another_label_fails(self):
        self._edit("network-policies.yaml", '              verbara.io/service-caller: "true"\n',
                   '              app.kubernetes.io/name: platform-realtime\n')
        self._assert_fails("allow-api-internal")

    def test_rule_13c_missing_fails(self):
        self._write("network-policies.yaml", _POLICY.split("---\napiVersion: networking.k8s.io/v1\nkind: NetworkPolicy\n"
                                                           "metadata:\n  name: allow-api-internal")[0])
        self._assert_fails("allow-api-internal")

    def test_realtime_without_the_caller_label_fails(self):
        self._edit("rendered.yaml", '        verbara.io/service-caller: "true"\n', "")
        self._assert_fails("Deployment/platform-realtime", "verbara.io/service-caller")

    # ── The shipped tree ──

    def test_the_repository_passes_with_a_rendered_chart(self):
        if shutil.which("helm") is None:
            self.skipTest("helm is not installed")
        r = subprocess.run([sys.executable, _SCRIPT], capture_output=True, text=True, timeout=120, check=False)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)


if __name__ == "__main__":
    unittest.main()
