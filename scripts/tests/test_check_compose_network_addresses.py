"""Unit tests for check-compose-network-addresses.py (no service can take another one's fixed address).

Runs the script as a subprocess against a small repository tree written to a temp directory (`--root`), and once
against this repository's own tree. Needs PyYAML, which the `coverage-scripts` CI job installs.
"""
import os
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-compose-network-addresses.py")
_REPO = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))

_README = "Set VERBARA_NETWORK_SUBNET, VERBARA_NETWORK_IP_RANGE, VERBARA_GATEWAY_IP and VERBARA_LB_IP together.\n"


def _stack(address="${VERBARA_GATEWAY_IP:-172.31.9.10}", subnet="${VERBARA_NETWORK_SUBNET:-172.31.9.0/24}",
           ip_range="${VERBARA_NETWORK_IP_RANGE:-172.31.9.128/25}", extra=""):
    text = ("services:\n"
            "  web:\n    image: nginx:1.27-alpine\n"
            "  nginx-gateway:\n    image: nginx:1.27-alpine\n"
            f"    networks:\n      default:\n        ipv4_address: {address}\n"
            f"{extra}"
            "networks:\n  default:\n    ipam:\n      config:\n")
    text += f"        - subnet: {subnet}\n" if subnet is not None else "        - {}\n"
    if ip_range is not None:
        text += f"          ip_range: {ip_range}\n"
    return text


def _overlay(address="${VERBARA_LB_IP:-172.31.9.11}"):
    return ("services:\n  nginx-lb:\n    image: nginx:alpine\n"
            f"    networks:\n      default:\n        ipv4_address: {address}\n")


class CheckComposeNetworkAddressesTests(unittest.TestCase):
    def _run(self, files, readme=_README):
        with tempfile.TemporaryDirectory() as root:
            if readme is not None:
                files = dict(files, **{"docker/README.md": readme})
            for rel, text in files.items():
                path = os.path.join(root, rel)
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "w", encoding="utf-8") as fh:
                    fh.write(text)
            return subprocess.run([sys.executable, _SCRIPT, "--root", root], capture_output=True, text=True)

    def test_repository_tree_passes(self):
        r = subprocess.run([sys.executable, _SCRIPT, "--root", _REPO], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        for rel in ("docker/docker-compose.production.yml", "docker/docker-compose.reference-smb.yml",
                    "docker/docker-compose.full.yml", "docker/docker-compose.scale.yml",
                    "docker/demo/docker-compose.demo.yml"):
            self.assertIn(rel, r.stdout)

    def test_address_below_the_range_passes(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack()})
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("1 fixed address(es) in 1 file(s)", r.stdout)

    def test_network_without_ip_range_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(ip_range=None)})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("sets no ip_range", r.stdout)
        self.assertIn("172.31.9.10", r.stdout)

    def test_address_inside_the_range_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(address="${VERBARA_GATEWAY_IP:-172.31.9.200}")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("inside the ip_range 172.31.9.128/25", r.stdout)

    def test_range_equal_to_the_subnet_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(ip_range="172.31.9.0/24")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("inside the ip_range 172.31.9.0/24", r.stdout)

    def test_range_outside_the_subnet_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(ip_range="172.31.8.128/25")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("lies outside its subnet", r.stdout)

    def test_address_outside_the_subnet_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(address="172.31.8.10")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("outside every subnet", r.stdout)

    def test_network_address_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(address="172.31.9.0")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("network or broadcast address", r.stdout)

    def test_network_without_subnet_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(subnet=None, ip_range=None)})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("sets no subnet", r.stdout)

    def test_network_without_ipam_fails(self):
        text = _stack().split("networks:\n  default:\n    ipam")[0] + "networks:\n  default: {}\n"
        r = self._run({"docker/docker-compose.lab.yml": text})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("declares no ipam subnet", r.stdout)

    def test_two_services_on_one_address_fail(self):
        extra = "  other:\n    image: nginx:1.27-alpine\n    networks:\n      default:\n        ipv4_address: 172.31.9.10\n"
        r = self._run({"docker/docker-compose.lab.yml": _stack(extra=extra)})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("are both pinned to 172.31.9.10", r.stdout)

    def test_address_without_default_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(address="${VERBARA_GATEWAY_IP:?set it}")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("give it a default", r.stdout)

    def test_invalid_address_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack(address="${VERBARA_GATEWAY_IP:-gateway}")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("not a valid address", r.stdout)

    def test_overlay_checked_against_its_base_passes(self):
        r = self._run({"docker/docker-compose.full.yml": _stack(), "docker/docker-compose.scale.yml": _overlay()})
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("2 fixed address(es) in 2 file(s)", r.stdout)

    def test_overlay_address_inside_the_base_range_fails(self):
        r = self._run({"docker/docker-compose.full.yml": _stack(),
                       "docker/docker-compose.scale.yml": _overlay("172.31.9.130")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.scale.yml: nginx-lb is pinned to 172.31.9.130", r.stdout)

    def test_overlay_on_the_gateway_address_fails(self):
        r = self._run({"docker/docker-compose.full.yml": _stack(),
                       "docker/docker-compose.scale.yml": _overlay("172.31.9.10")})
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("both pinned to 172.31.9.10", r.stdout)

    def test_overlay_with_no_known_base_is_an_input_error(self):
        r = self._run({"docker/docker-compose.full.yml": _stack(), "docker/docker-compose.extra.yml": _overlay()})
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("OVERLAYS does not name", r.stderr)

    def test_undocumented_variable_fails(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack()}, readme="Set VERBARA_GATEWAY_IP.\n")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("does not name VERBARA_NETWORK_IP_RANGE", r.stdout)
        self.assertIn("does not name VERBARA_NETWORK_SUBNET", r.stdout)

    def test_missing_readme_is_an_input_error(self):
        r = self._run({"docker/docker-compose.lab.yml": _stack()}, readme=None)
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)

    def test_no_fixed_address_is_an_input_error(self):
        r = self._run({"docker/docker-compose.lab.yml": "services:\n  web:\n    image: nginx:1.27-alpine\n"})
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("pins a service to an address", r.stderr)


if __name__ == "__main__":
    unittest.main()
