#!/usr/bin/env python3
"""Fixed container address guard: no service of a stack can take the address another service is pinned to.

Usage:
  check-compose-network-addresses.py [--root DIR]

A service pinned with `ipv4_address` (nginx-gateway, whose address platform-api trusts for X-Forwarded-For; the
scaling overlay's nginx-lb) only starts while no other container holds that address. Docker hands every service
without a fixed address the next free address of the network's `ip_range`, or of the whole subnet when the network
sets none, in the order the services start. Without an `ip_range`, a service started before the pinned one can take
its address, and the pinned service then fails with "Address already in use".

The script finds every compose file under docker/ and at the repository root (so a new stack or overlay is checked
without being listed here). For each network that a service pins an address on, with no variables set (the values
the file ships), it requires:
  - the network declares an ipam subnet, and an `ip_range` inside it;
  - each fixed address lies inside the subnet, is not its network or broadcast address, and lies outside the
    `ip_range`;
  - no two services are pinned to the same address;
  - docker/README.md names every variable the subnet, the `ip_range` and the fixed addresses are read from, so an
    operator who moves the subnet finds the others to move with it.
A file that pins addresses on a network it does not declare is an overlay: it is checked against the network of the
stack it layers on (OVERLAYS); an overlay missing from that list is an input error, not a pass.

Exit codes:
  0  pass
  1  a fixed address that another service can take, or a variable the README does not name
  2  usage error, a file that cannot be read, an overlay with no known base, or no fixed address found to check
"""
import argparse
import glob
import importlib.util
import ipaddress
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.normpath(os.path.join(_HERE, os.pardir))

# Compose loading and interpolation are shared with the Asterisk realtime guard, so every guard reads a stack the same way.
_spec = importlib.util.spec_from_file_location("check_asterisk_realtime", os.path.join(_HERE, "check-asterisk-realtime.py"))
_realtime = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_realtime)
interpolate = _realtime.interpolate
Refused = _realtime.Refused
InputError = _realtime.InputError
yaml = _realtime.yaml
_ComposeLoader = _realtime._ComposeLoader

_EXIT_FAIL = 1
_EXIT_INPUT = 2

# Overlay -> the stack it is layered on (paths relative to the repository root, as the overlay's usage line names).
OVERLAYS = {
    "docker/docker-compose.scale.yml": "docker/docker-compose.full.yml",
}

_README = os.path.join("docker", "README.md")
_VAR_NAME = re.compile(r"\$\{?([A-Za-z_][A-Za-z0-9_]*)")


def load_model(path):
    try:
        with open(path, encoding="utf-8") as fh:
            model = yaml.load(fh, Loader=_ComposeLoader)  # noqa: S506 - a SafeLoader subclass
    except (OSError, yaml.YAMLError) as e:
        raise InputError(f"cannot read {path}: {e}") from e
    return model if isinstance(model, dict) else {}


def fixed_addresses(model):
    """[(service, network, raw ipv4_address)] for every service pinned to an address."""
    found = []
    services = model.get("services")
    for name, service in (services.items() if isinstance(services, dict) else []):
        networks = service.get("networks") if isinstance(service, dict) else None
        if not isinstance(networks, dict):
            continue  # a list form cannot carry an address
        for net, attach in networks.items():
            if isinstance(attach, dict) and attach.get("ipv4_address") is not None:
                found.append((str(name), str(net), str(attach["ipv4_address"])))
    return found


def ipam_configs(model, network):
    networks = model.get("networks")
    net = networks.get(network) if isinstance(networks, dict) else None
    ipam = net.get("ipam") if isinstance(net, dict) else None
    configs = ipam.get("config") if isinstance(ipam, dict) else None
    return [c for c in configs if isinstance(c, dict)] if isinstance(configs, list) else []


def declares(model, network):
    networks = model.get("networks")
    return isinstance(networks, dict) and network in networks


def _parse(kind, raw, parser, rel, failures):
    try:
        value = interpolate(raw, {})
    except Refused as e:
        failures.append(f"{rel}: the {kind} {raw!r} has no value without ${e.args[0]}; give it a default")
        return None
    try:
        return parser(value)
    except ValueError:
        failures.append(f"{rel}: the {kind} {raw!r} reads as {value!r}, which is not a valid {kind}")
        return None


def check_network(rel, net_rel, network, configs, pins):
    """Failure lines for the services `pins` [(rel, service, raw address)] pinned on one network."""
    failures = []
    where = f"network {network!r} of {net_rel}"
    if not configs:
        return [f"{rel}: {', '.join(s for _, s, _ in pins)} pins an address on {where}, which declares no ipam "
                f"subnet; give the network a subnet and an ip_range for the services without a fixed address"]
    ranges = []
    for config in configs:
        subnet = _parse("subnet", config.get("subnet"), lambda v: ipaddress.ip_network(v, strict=True), net_rel,
                        failures) if config.get("subnet") is not None else None
        if subnet is None:
            if config.get("subnet") is None:
                failures.append(f"{net_rel}: an ipam config of {where} sets no subnet")
            continue
        if config.get("ip_range") is None:
            ranges.append((subnet, None))
            continue
        ip_range = _parse("ip_range", config.get("ip_range"), lambda v: ipaddress.ip_network(v, strict=True), net_rel,
                          failures)
        if ip_range is None:
            continue
        if ip_range.version != subnet.version or not ip_range.subnet_of(subnet):
            failures.append(f"{net_rel}: the ip_range {ip_range} of {where} lies outside its subnet {subnet}, so "
                            f"docker refuses to create the network")
            continue
        ranges.append((subnet, ip_range))
    seen = {}
    for pin_rel, service, raw in pins:
        address = _parse("address", raw, ipaddress.ip_address, pin_rel, failures)
        if address is None:
            continue
        if address in seen:
            failures.append(f"{pin_rel}: {service} and {seen[address]} are both pinned to {address} on {where}, so "
                            f"the second one to start fails")
            continue
        seen[address] = service
        home = next(((s, r) for s, r in ranges if address.version == s.version and address in s), None)
        if home is None:
            failures.append(f"{pin_rel}: {service} is pinned to {address}, outside every subnet of {where}")
            continue
        subnet, ip_range = home
        if address in (subnet.network_address, subnet.broadcast_address):
            failures.append(f"{pin_rel}: {service} is pinned to {address}, the network or broadcast address of "
                            f"{subnet} on {where}")
        elif ip_range is None:
            failures.append(f"{pin_rel}: {service} is pinned to {address} and {where} sets no ip_range, so docker "
                            f"hands the services that start before {service} addresses from all of {subnet}, {address} "
                            f"included; add an ip_range inside {subnet} that leaves {address} out")
        elif address in ip_range:
            failures.append(f"{pin_rel}: {service} is pinned to {address}, inside the ip_range {ip_range} that docker "
                            f"hands to the other services of {where}; move the address or the range")
    return failures


def _variables(*raws):
    return {m.group(1) for raw in raws if raw is not None for m in _VAR_NAME.finditer(str(raw))}


def compose_files(root):
    return sorted(set(
        glob.glob(os.path.join(root, "docker", "**", "*.yml"), recursive=True)
        + glob.glob(os.path.join(root, "docker", "**", "*.yaml"), recursive=True)
        + glob.glob(os.path.join(root, "docker-compose*.yml"))
        + glob.glob(os.path.join(root, "docker-compose*.yaml"))
        + glob.glob(os.path.join(root, "compose*.yml"))
        + glob.glob(os.path.join(root, "compose*.yaml"))))


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=_ROOT, help="repository root (tests)")
    args = ap.parse_args(argv)
    root = os.path.abspath(args.root)
    failures = []
    checked = []
    total = 0
    variables = {}
    try:
        models = {os.path.relpath(p, root).replace(os.sep, "/"): load_model(p) for p in compose_files(root)}
        for rel in sorted(models):
            model = models[rel]
            pins = fixed_addresses(model)
            if not pins:
                continue
            for network in sorted({net for _, net, _ in pins}):
                net_pins = [(rel, s, a) for s, net, a in pins if net == network]
                if declares(model, network):
                    base_rel, base = rel, model
                    # The overlays layered on this stack pin addresses on the same network.
                    for overlay, target in OVERLAYS.items():
                        if target == rel and overlay in models:
                            net_pins += [(overlay, s, a) for s, net, a in fixed_addresses(models[overlay])
                                         if net == network]
                elif rel in OVERLAYS:
                    base_rel = OVERLAYS[rel]
                    if base_rel not in models:
                        raise InputError(f"{rel} layers on {base_rel}, which does not exist")
                    if declares(models[base_rel], network):
                        continue  # checked with its base, next to the base's own fixed addresses
                    base = models[base_rel]
                else:
                    raise InputError(f"{rel} pins an address on network {network!r} without declaring it, and "
                                     f"OVERLAYS does not name the stack it layers on")
                configs = ipam_configs(base, network)
                failures += check_network(rel, base_rel, network, configs, net_pins)
                total += len(net_pins)
                for name in _variables(*[c.get(k) for c in configs for k in ("subnet", "ip_range")]):
                    variables.setdefault(name, set()).add(base_rel)
                for pin_rel, _, raw in net_pins:
                    for name in _variables(raw):
                        variables.setdefault(name, set()).add(pin_rel)
            checked.append(rel)
        try:
            with open(os.path.join(root, _README), encoding="utf-8") as fh:
                readme = fh.read()
        except OSError as e:
            raise InputError(f"cannot read {_README}: {e}") from e
    except InputError as e:
        print(f"check-compose-network-addresses: {e}", file=sys.stderr)
        return _EXIT_INPUT
    if not checked:
        print("check-compose-network-addresses: no compose file under docker/ pins a service to an address",
              file=sys.stderr)
        return _EXIT_INPUT
    for name in sorted(variables):
        if not re.search(rf"\b{re.escape(name)}\b", readme):
            failures.append(f"{_README} does not name {name}, which {', '.join(sorted(variables[name]))} reads a "
                            f"network address from; document it with the variables it moves with")
    for line in failures:
        print(line)
    if failures:
        return _EXIT_FAIL
    print(f"check-compose-network-addresses: {total} fixed address(es) in {len(checked)} file(s) lie outside their "
          "network's dynamic range: " + ", ".join(checked))
    return 0


if __name__ == "__main__":
    sys.exit(main())
