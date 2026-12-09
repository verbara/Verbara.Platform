"""Unit tests for check-helm-service-key.py (the Helm chart reads the service key and the CSAT email reply secret
from Secrets).

Runs the script as a subprocess against a chart directory written to a temp directory, so every case goes through
the one production code path, plus one self-test against the repository's real chart.
Needs PyYAML (the script parses the values files), which the `coverage-scripts` CI job installs before the suite.
"""
import os
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-helm-service-key.py")
_REAL_CHART = os.path.join(_HERE, os.pardir, os.pardir, "infra", "k8s", "helm", "platform")

_HEAD = """apiVersion: apps/v1
kind: Deployment
metadata:
  name: platform-api
spec:
  template:
    spec:
      containers:
        - name: api
"""

_CSAT_REF = """            - name: Csat__Email__TokenSigningSecret
              valueFrom:
                secretKeyRef:
                  name: {{ .Values.api.csat.emailReplyTokenSecret.name }}
                  key: {{ .Values.api.csat.emailReplyTokenSecret.key }}
"""

_SECRET_REF = _HEAD + """          env:
            - name: ASPNETCORE_ENVIRONMENT
              value: Production
            - name: Services__ServiceKey
              valueFrom:
                secretKeyRef:
                  name: {{ .Values.api.serviceKeySecret.name }}
                  key: {{ .Values.api.serviceKeySecret.key }}
            - name: Other__Setting
              value: plain
""" + _CSAT_REF

_PLAIN_VALUE = _HEAD + """          env:
            - name: ASPNETCORE_ENVIRONMENT
              value: Production
            - name: Services__ServiceKey
              value: {{ .Values.api.serviceKey }}
""" + _CSAT_REF

_VALUES_SECRET = """api:
  serviceKeySecret:
    # kubectl create secret generic platform-service-key --from-literal=key="$(openssl rand -hex 32)"
    name: platform-service-key
    key: key
"""

_VALUES_SCALAR = """api:
  serviceKey: some-key-value
"""


def _run(*args):
    return subprocess.run([sys.executable, _SCRIPT, *args], capture_output=True, text=True, timeout=60)


class CheckHelmServiceKeyTest(unittest.TestCase):
    def _chart(self, template, values=_VALUES_SECRET, extra_values=None):
        root = tempfile.mkdtemp()
        os.makedirs(os.path.join(root, "templates"))
        with open(os.path.join(root, "templates", "api-deployment.yaml"), "w", encoding="utf-8") as fh:
            fh.write(template)
        with open(os.path.join(root, "values.yaml"), "w", encoding="utf-8") as fh:
            fh.write(values)
        for name, text in (extra_values or {}).items():
            with open(os.path.join(root, name), "w", encoding="utf-8") as fh:
                fh.write(text)
        return root

    def test_value_key_in_a_template_fails_naming_the_template_and_line(self):
        result = _run("--chart", self._chart(_PLAIN_VALUE))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("templates/api-deployment.yaml:14", result.stdout)
        self.assertIn("Services__ServiceKey", result.stdout)

    def test_secret_key_ref_passes(self):
        result = _run("--chart", self._chart(_SECRET_REF))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_service_key_scalar_in_values_fails(self):
        result = _run("--chart", self._chart(_SECRET_REF, values=_VALUES_SCALAR))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("values.yaml", result.stdout)
        self.assertIn("api.serviceKey", result.stdout)
        self.assertNotIn("some-key-value", result.stdout + result.stderr, "the key's value must never be printed")

    def test_service_key_scalar_in_another_values_file_fails(self):
        chart = self._chart(_SECRET_REF, extra_values={"values-preview.yaml": _VALUES_SCALAR})
        result = _run("--chart", chart)
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("values-preview.yaml", result.stdout)

    def test_a_template_reading_another_setting_with_value_passes(self):
        template = _SECRET_REF + "            - name: Services__ServiceKeyHint\n              value: x\n"
        result = _run("--chart", self._chart(template))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_an_inlined_csat_email_reply_secret_fails_naming_the_template_and_line(self):
        template = _SECRET_REF.replace(_CSAT_REF, "            - name: Csat__Email__TokenSigningSecret\n"
                                                  "              value: {{ .Values.api.csat.emailReplySecret }}\n")
        result = _run("--chart", self._chart(template))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("templates/api-deployment.yaml:21: Csat__Email__TokenSigningSecret is set with `value:`",
                      result.stdout)

    def test_a_csat_email_reply_secret_from_a_config_map_fails(self):
        template = _SECRET_REF.replace("                secretKeyRef:\n                  name: {{ .Values.api.csat",
                                       "                configMapKeyRef:\n                  name: {{ .Values.api.csat")
        self.assertNotEqual(template, _SECRET_REF)
        result = _run("--chart", self._chart(template))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("reads Csat__Email__TokenSigningSecret other than through `valueFrom.secretKeyRef`", result.stdout)

    def test_an_api_deployment_without_the_csat_email_reply_secret_fails(self):
        result = _run("--chart", self._chart(_SECRET_REF.replace(_CSAT_REF, "")))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("the platform-api Deployment sets no Csat__Email__TokenSigningSecret", result.stdout)

    def test_an_api_deployment_without_the_service_key_fails(self):
        template = _HEAD + "          env:\n" + _CSAT_REF
        result = _run("--chart", self._chart(template))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("the platform-api Deployment sets no Services__ServiceKey", result.stdout)

    def test_a_chart_without_the_api_deployment_fails(self):
        template = _SECRET_REF.replace("name: platform-api", "name: platform-realtime")
        result = _run("--chart", self._chart(template))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("no template renders the platform-api Deployment", result.stdout)

    def test_a_csat_secret_scalar_in_values_fails_without_printing_it(self):
        values = _VALUES_SECRET + "  csat:\n    emailReplyTokenSecret: pasted-secret-value\n"
        result = _run("--chart", self._chart(_SECRET_REF, values=values))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("api.csat.emailReplyTokenSecret", result.stdout)
        self.assertNotIn("pasted-secret-value", result.stdout + result.stderr)

    def test_a_chart_without_templates_is_an_input_error(self):
        result = _run("--chart", tempfile.mkdtemp())
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)

    def test_the_real_chart_reads_the_service_key_from_a_secret(self):
        result = _run("--chart", _REAL_CHART)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_the_default_chart_is_the_real_one(self):
        result = _run()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
