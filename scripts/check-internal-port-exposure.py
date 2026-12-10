#!/usr/bin/env python3
"""Internal port exposure guard: nothing this repository ships publishes or routes the Api's internal port.

Usage:
  check-internal-port-exposure.py [--root DIR] [--manifest FILE] [--chart DIR] [--values FILE] [--rendered FILE]

The Api serves its service routes only on its internal port (`Services:InternalPort`, the chart's
`api.internalPort`, 5001). That port is meant to be reached only from inside: the compose network, or in a cluster
the ClusterIP Service `platform-api-internal` from same-namespace pods with the service-caller label
(service-routes-listen-inside, design D6 and D10). The shipped files keep it so when:

  1. Compose: no service of any tracked compose file (any service, whatever its name) publishes the internal port as
     a container port: short syntax with or without a host address or host port (`"5001"`, `"5001:5001"`,
     `"127.0.0.1:15001:5001"`, a range that covers it), or long syntax (`target: 5001`). No service that runs the Api
     (found by what it runs, as check-service-caller-routing.py's `api_source` finds it, never by its name) uses
     `network_mode: host`, which puts every port the Api listens on on the host's own interfaces.
  2. Chart: `helm template` of infra/k8s/helm/platform (or --rendered FILE), once with the chart's defaults and once
     per other values*.yaml in the chart:
       - no Gateway API route (`HTTPRoute`, `GRPCRoute`, `TLSRoute`, `TCPRoute`, `UDPRoute`) has a `backendRef` that
         names `platform-api-internal` or the internal port, and no `Ingress` has a backend (`defaultBackend` or a
         rule path's) whose service is `platform-api-internal` or whose port number is the internal port;
       - the Service `platform-api-internal` exists, is `type: ClusterIP` (or no type), carries no `nodePort`,
         `externalIPs`, `loadBalancerIP`, `loadBalancerSourceRanges` or `externalTrafficPolicy`, lists only the
         internal port, and its `targetPort` resolves to the internal port;
       - the Service `platform-api` lists no internal port, and every `targetPort` it has resolves to `api.port`;
       - no other Service resolves a `targetPort` to the internal port on a pod of the Api;
       - the platform-api Deployment declares the internal containerPort, and the platform-realtime Deployment's pod
         template carries the label `verbara.io/service-caller: "true"`.
     A `targetPort` resolves as a number, or as a name looked up in the containerPorts of the workloads whose pod
     template labels the Service's selector matches; with no `targetPort` it is the Service `port`.
  3. NetworkPolicy (--manifest, default infra/k8s/manifests/network-policies.yaml): rule 13c, `allow-api-internal`,
     selects the platform-api pods and admits TCP on the internal port only, and only from `podSelector` peers (no
     `namespaceSelector`, no `ipBlock`: the same namespace) whose `matchLabels` carry
     `verbara.io/service-caller: "true"`. No other NetworkPolicy of that namespace whose `podSelector` selects the
     platform-api pods (or is `{}`) has an ingress rule with no `ports`, or a port entry that covers the internal port
     (its number, an `endPort` range over it, or the name `internal`): policies add up, so one wider rule reopens it.

The ports come from --values (default: the chart's values.yaml; `api.port`, `api.internalPort`); a values*.yaml
render takes them from that file where it sets them.

CHECK_INTERNAL_PORT_EXPOSURE_HELM overrides the helm executable (tests).

Exit codes:
  0  pass
  1  a rule above fails
  2  usage error, no PyYAML, no helm, a render that fails, a file that cannot be read, or a port that is no number
"""
import argparse
import importlib.util
import os
import re
import subprocess
import sys

try:
    import yaml
except ImportError:  # pragma: no cover - exercised only on a host without PyYAML
    print("check-internal-port-exposure: PyYAML is required (pip install pyyaml)", file=sys.stderr)
    sys.exit(2)

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.normpath(os.path.join(_HERE, os.pardir))

# The Api is found in compose by what it runs, the same way the caller-routing guard finds it (one rule, one place).
_spec = importlib.util.spec_from_file_location("check_service_caller_routing",
                                               os.path.join(_HERE, "check-service-caller-routing.py"))
_routing = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_routing)
api_source = _routing.api_source
_MANIFEST = os.path.join("infra", "k8s", "manifests", "network-policies.yaml")
_CHART = os.path.join("infra", "k8s", "helm", "platform")

API_SERVICE = "platform-api"
INTERNAL_SERVICE = "platform-api-internal"
API_DEPLOYMENT = "platform-api"
REALTIME_DEPLOYMENT = "platform-realtime"
POLICY = "allow-api-internal"
CALLER_LABEL = ("verbara.io/service-caller", "true")
_API_POD_LABEL = ("app.kubernetes.io/name", "platform-api")
_ROUTE_KINDS = {"HTTPRoute", "GRPCRoute", "TLSRoute", "TCPRoute", "UDPRoute"}
_WORKLOAD_KINDS = {"Deployment", "StatefulSet", "DaemonSet", "ReplicaSet", "Job"}
_EXTERNAL_FIELDS = ("externalIPs", "loadBalancerIP", "loadBalancerSourceRanges", "externalTrafficPolicy")
_COMPOSE_NAME = re.compile(r"compose.*\.ya?ml$")

_EXIT_FAIL = 1
_EXIT_INPUT = 2


class InputError(Exception):
    pass


class _ComposeLoader(yaml.SafeLoader):
    """SafeLoader that reads compose's merge tags (`!reset`, `!override`) as plain values."""


def _compose_tag(loader, _suffix, node):
    if isinstance(node, yaml.MappingNode):
        return loader.construct_mapping(node)
    if isinstance(node, yaml.SequenceNode):
        return loader.construct_sequence(node)
    return loader.construct_scalar(node)


_ComposeLoader.add_multi_constructor("!", _compose_tag)


def _read(path):
    try:
        with open(path, encoding="utf-8") as fh:
            return fh.read()
    except (OSError, UnicodeDecodeError) as e:
        raise InputError(f"cannot read {path}: {e}") from e


def _docs(text, where):
    try:
        return [d for d in yaml.safe_load_all(text) if isinstance(d, dict)]
    except yaml.YAMLError as e:
        raise InputError(f"{where}: not YAML: {e}") from e


def _port_number(value, where):
    if isinstance(value, bool):
        raise InputError(f"{where}: {value!r} is not a port number")
    if isinstance(value, int):
        return value
    if isinstance(value, str) and value.strip().isdigit():
        return int(value.strip())
    raise InputError(f"{where}: {value!r} is not a port number")


def ports_from_values(path, base=None):
    """(api.port, api.internalPort) from a values file; a key it does not set keeps `base`'s value."""
    try:
        values = yaml.safe_load(_read(path)) or {}
    except yaml.YAMLError as e:
        raise InputError(f"{path}: not YAML: {e}") from e
    api = (values.get("api") if isinstance(values, dict) else None) or {}
    port, internal = base if base else (None, None)
    if "port" in api:
        port = _port_number(api["port"], f"{path}: api.port")
    if "internalPort" in api:
        internal = _port_number(api["internalPort"], f"{path}: api.internalPort")
    if port is None or internal is None:
        raise InputError(f"{path}: api.port and api.internalPort must both be set")
    return port, internal


# ── Compose ──────────────────────────────────────────────────────────────────────────────────────────────────────


def compose_files(root):
    """Tracked compose files; outside a git work tree (tests), every compose file under root."""
    top = subprocess.run(["git", "-C", root, "rev-parse", "--show-toplevel"], capture_output=True, text=True,
                         check=False)
    if top.returncode == 0 and os.path.realpath(top.stdout.strip()) == os.path.realpath(root):
        r = subprocess.run(["git", "-C", root, "ls-files", "-z"], capture_output=True, text=True, check=False)
        if r.returncode != 0:
            raise InputError(f"git ls-files failed in {root}: {r.stderr.strip()}")
        names = [p for p in r.stdout.split("\0") if p]
        return sorted(os.path.join(root, p) for p in names if _COMPOSE_NAME.search(os.path.basename(p)))
    out = []
    for dirpath, dirs, files in os.walk(root):
        dirs[:] = [d for d in dirs if d not in (".git", "node_modules", "bin", "obj")]
        out += [os.path.join(dirpath, f) for f in files if _COMPOSE_NAME.search(f)]
    return sorted(out)


_VAR = re.compile(r"\$\{[A-Za-z_][A-Za-z0-9_]*(?::?[-?]([^}]*))?\}")


def _container_ports(text):
    """The container port numbers a short-syntax port entry publishes (a `${VAR:-default}` reads as its default)."""
    text = _VAR.sub(lambda m: m.group(1) or "", str(text)).strip()
    text = text.split("/", 1)[0]
    if text.startswith("[") and "]:" in text:  # an IPv6 host address
        text = text.split("]:", 1)[1]
    container = text.rsplit(":", 1)[-1]
    m = re.fullmatch(r"(\d+)(?:-(\d+))?", container.strip())
    if m is None:
        return None
    start = int(m.group(1))
    end = int(m.group(2)) if m.group(2) else start
    return start, end


def check_compose(root, path, internal):
    rel = os.path.relpath(path, root).replace(os.sep, "/")
    try:
        model = yaml.load(_read(path), Loader=_ComposeLoader)  # noqa: S506 - a SafeLoader subclass
    except yaml.YAMLError as e:
        raise InputError(f"{rel}: not YAML: {e}") from e
    services = model.get("services") if isinstance(model, dict) else None
    errors = []
    for name, service in (services or {}).items():
        if not isinstance(service, dict):
            continue
        if str(service.get("network_mode") or "").strip() == "host":
            how = api_source(root, path, service)
            if how is not None:
                errors.append(f"{rel}: service {name} runs the Api ({how}) with network_mode: host, which puts the "
                              f"internal port {internal} on the host's own interfaces; only the compose network may "
                              "reach it")
        for entry in service.get("ports") or []:
            if isinstance(entry, dict):
                target = entry.get("target")
                hit = target is not None and str(target).strip() == str(internal)
            else:
                span = _container_ports(entry)
                hit = span is not None and span[0] <= internal <= span[1]
            if hit:
                errors.append(f"{rel}: service {name} publishes the internal port {internal} ({entry!r}); the "
                              "Api's service routes answer there, and only the compose network may reach it")
    return errors


# ── Chart ────────────────────────────────────────────────────────────────────────────────────────────────────────


def render(root, chart, values=None):
    helm = os.environ.get("CHECK_INTERNAL_PORT_EXPOSURE_HELM", "helm")
    cmd = [helm, "template", chart] + (["-f", values] if values else [])
    try:
        r = subprocess.run(cmd, capture_output=True, text=True, cwd=root, check=False)
    except OSError as e:
        raise InputError(f"cannot run '{' '.join(cmd)}': {e}") from e
    if r.returncode != 0:
        raise InputError(f"'{' '.join(cmd)}' failed (exit {r.returncode}): {r.stderr.strip()}")
    return r.stdout


def _name(doc):
    return (doc.get("metadata") or {}).get("name")


def _template(doc):
    return (doc.get("spec") or {}).get("template") or {}


def _pod_labels(doc):
    return dict((_template(doc).get("metadata") or {}).get("labels") or {})


def _containers(doc):
    spec = _template(doc).get("spec") or {}
    return list(spec.get("containers") or []) + list(spec.get("initContainers") or [])


def _selects(selector, labels):
    """A Service selector (a plain label map) or a NetworkPolicy podSelector (matchLabels/matchExpressions)."""
    if not isinstance(selector, dict) or not selector:
        return False
    if "matchLabels" in selector or "matchExpressions" in selector:
        for key, value in (selector.get("matchLabels") or {}).items():
            if labels.get(key) != value:
                return False
        for expr in selector.get("matchExpressions") or []:
            key, op, values = expr.get("key"), expr.get("operator"), expr.get("values") or []
            if (op == "In" and labels.get(key) not in values) or (op == "NotIn" and labels.get(key) in values) \
                    or (op == "Exists" and key not in labels) or (op == "DoesNotExist" and key in labels):
                return False
        return True
    return all(labels.get(k) == v for k, v in selector.items())


def _resolve(port, workloads, where):
    """The container port numbers a Service port reaches on `workloads` (an empty set when a name resolves nowhere)."""
    target = port.get("targetPort", port.get("port"))
    if isinstance(target, int) and not isinstance(target, bool):
        return {target}
    if isinstance(target, str) and target.strip().isdigit():
        return {int(target)}
    if not isinstance(target, str):
        raise InputError(f"{where}: targetPort {target!r} is neither a number nor a name")
    found = set()
    for w in workloads:
        for c in _containers(w):
            for p in c.get("ports") or []:
                if str(p.get("name")) == target and p.get("containerPort") is not None:
                    found.add(_port_number(p.get("containerPort"), f"{where}: containerPort of {target}"))
    return found


def check_rendered(docs, where, api_port, internal):
    errors = []
    workloads = [d for d in docs if d.get("kind") in _WORKLOAD_KINDS]
    api = next((d for d in workloads if d.get("kind") == "Deployment" and _name(d) == API_DEPLOYMENT), None)
    if api is None:
        raise InputError(f"{where}: renders no Deployment named {API_DEPLOYMENT}")
    api_labels = _pod_labels(api)

    # Routes
    for d in docs:
        if d.get("kind") == "Ingress":
            spec = d.get("spec") or {}
            backends = [spec.get("defaultBackend")] + [
                (path or {}).get("backend") for rule in spec.get("rules") or []
                for path in ((rule or {}).get("http") or {}).get("paths") or []]
            for backend in backends:
                service = (backend or {}).get("service") if isinstance(backend, dict) else None
                if not isinstance(service, dict):
                    continue
                number = (service.get("port") or {}).get("number")
                if service.get("name") == INTERNAL_SERVICE or (number is not None and str(number) == str(internal)):
                    errors.append(f"{where}: Ingress/{_name(d)} routes to {service.get('name')} port {number}; no "
                                  f"route may reach {INTERNAL_SERVICE} or the internal port {internal}")
            continue
        if d.get("kind") not in _ROUTE_KINDS:
            continue
        for rule in (d.get("spec") or {}).get("rules") or []:
            for ref in (rule or {}).get("backendRefs") or []:
                if not isinstance(ref, dict):
                    continue
                ref_port = ref.get("port")
                if ref.get("name") == INTERNAL_SERVICE or (ref_port is not None and str(ref_port) == str(internal)):
                    errors.append(f"{where}: {d.get('kind')}/{_name(d)} routes to {ref.get('name')} port {ref_port}; "
                                  f"no route may reach {INTERNAL_SERVICE} or the internal port {internal}")

    # Services
    internal_service = None
    for d in docs:
        if d.get("kind") != "Service":
            continue
        name = _name(d)
        label = f"{where}: Service/{name}"
        spec = d.get("spec") or {}
        selector = spec.get("selector") or {}
        selected = [w for w in workloads if _selects(selector, _pod_labels(w))]
        reaches_api = _selects(selector, api_labels)
        ports = [p for p in spec.get("ports") or [] if isinstance(p, dict)]
        if name == INTERNAL_SERVICE:
            internal_service = d
            kind = spec.get("type") or "ClusterIP"
            if kind != "ClusterIP":
                errors.append(f"{label} is type {kind}; it must stay ClusterIP (the internal port {internal} is "
                              "reached only inside the cluster)")
            for field in _EXTERNAL_FIELDS:
                if spec.get(field):
                    errors.append(f"{label} sets {field}; it must stay reachable only inside the cluster")
            if not ports:
                errors.append(f"{label} lists no port; it must list the internal port {internal}")
            for p in ports:
                if p.get("nodePort"):
                    errors.append(f"{label} port {p.get('port')} sets nodePort {p.get('nodePort')}; it must stay "
                                  "reachable only inside the cluster")
                if str(p.get("port")) != str(internal):
                    errors.append(f"{label} lists port {p.get('port')}; it must list only the internal port {internal}")
                    continue
                resolved = _resolve(p, selected, label)
                if resolved != {internal}:
                    errors.append(f"{label} port {p.get('port')} targetPort {p.get('targetPort')!r} resolves to "
                                  f"{sorted(resolved) or 'nothing'}; it must resolve to the internal port {internal}")
            continue
        for p in ports:
            resolved = _resolve(p, selected, label) if reaches_api else set()
            if name == API_SERVICE:
                if str(p.get("port")) == str(internal):
                    errors.append(f"{label} lists the internal port {internal}; only {INTERNAL_SERVICE} may")
                    continue
                if resolved != {api_port}:
                    errors.append(f"{label} port {p.get('port')} targetPort {p.get('targetPort')!r} resolves to "
                                  f"{sorted(resolved) or 'nothing'}; it must resolve to api.port {api_port}")
            elif internal in resolved:
                errors.append(f"{label} port {p.get('port')} targetPort {p.get('targetPort')!r} resolves to the "
                              f"internal port {internal} on the Api's pods; only {INTERNAL_SERVICE} may")
    if internal_service is None:
        errors.append(f"{where}: renders no Service named {INTERNAL_SERVICE}; the Api's internal port needs it")

    # Workloads
    declared = {str(p.get("containerPort")) for c in _containers(api) for p in c.get("ports") or []}
    if str(internal) not in declared:
        errors.append(f"{where}: Deployment/{API_DEPLOYMENT} declares no containerPort {internal} (api.internalPort)")
    realtime = next((d for d in workloads if d.get("kind") == "Deployment" and _name(d) == REALTIME_DEPLOYMENT), None)
    if realtime is None:
        raise InputError(f"{where}: renders no Deployment named {REALTIME_DEPLOYMENT}")
    if str(_pod_labels(realtime).get(CALLER_LABEL[0])) != CALLER_LABEL[1]:
        errors.append(f"{where}: Deployment/{REALTIME_DEPLOYMENT} pod template lacks the label "
                      f"{CALLER_LABEL[0]}: \"{CALLER_LABEL[1]}\"; NetworkPolicy {POLICY} admits only labelled callers")
    return errors


# ── NetworkPolicy ────────────────────────────────────────────────────────────────────────────────────────────────


def _caller_peer(peer):
    if not isinstance(peer, dict) or set(peer) != {"podSelector"}:
        return False
    selector = peer.get("podSelector") or {}
    return isinstance(selector, dict) and \
        str((selector.get("matchLabels") or {}).get(CALLER_LABEL[0])) == CALLER_LABEL[1]


def _covers(port, internal, named):
    """Whether a NetworkPolicy port entry admits the internal port: its number, an `endPort` range over it, or a
    name that one of the Api's containerPorts carries on the internal port (`internal` always counts)."""
    if not isinstance(port, dict):
        return True
    if (port.get("protocol") or "TCP") != "TCP":
        return False
    value = port.get("port")
    if value is None:
        return True  # every port
    if isinstance(value, str) and not value.strip().isdigit():
        return value.strip() in named
    start = _port_number(value, "NetworkPolicy port")
    end = port.get("endPort")
    end = _port_number(end, "NetworkPolicy endPort") if end is not None else start
    return start <= internal <= end


def check_policy(docs, where, internal, named=frozenset({"internal"})):
    label = f"{where}: NetworkPolicy {POLICY}"
    policies = [d for d in docs if d.get("kind") == "NetworkPolicy"]
    policy = next((d for d in policies if _name(d) == POLICY), None)
    if policy is None:
        return [f"{label} is missing; it admits the internal port {internal} from labelled same-namespace callers"]
    spec = policy.get("spec") or {}
    errors = []
    api_pods = {_API_POD_LABEL[0]: _API_POD_LABEL[1]}
    if not _selects(spec.get("podSelector"), api_pods):
        errors.append(f"{label} does not select the {_API_POD_LABEL[0]}={_API_POD_LABEL[1]} pods")
    rules = [r for r in spec.get("ingress") or [] if isinstance(r, dict)]
    if not rules:
        errors.append(f"{label} has no ingress rule")
    for rule in rules:
        ports = rule.get("ports") or []
        if not ports:
            errors.append(f"{label} has a rule with no ports (every port); it must admit only TCP {internal}")
        for p in ports:
            if not isinstance(p, dict) or (p.get("protocol") or "TCP") != "TCP" or str(p.get("port")) != str(internal) \
                    or p.get("endPort") is not None:
                errors.append(f"{label} admits {p!r}; it must admit only TCP {internal} (api.internalPort)")
        peers = rule.get("from") or []
        if not peers:
            errors.append(f"{label} has a rule with no 'from' (every source)")
        for peer in peers:
            if not _caller_peer(peer):
                errors.append(f"{label} admits {peer!r}; it must admit only a podSelector on "
                              f"{CALLER_LABEL[0]}: \"{CALLER_LABEL[1]}\" (same namespace)")

    # Every other policy in the Api's namespace that selects the Api's pods (or every pod) admits no ingress on the
    # internal port: NetworkPolicies add up, so one wider rule anywhere reopens it.
    namespace = (policy.get("metadata") or {}).get("namespace")
    for other in policies:
        if other is policy or (other.get("metadata") or {}).get("namespace") != namespace:
            continue
        other_spec = other.get("spec") or {}
        selector = other_spec.get("podSelector")
        if not (selector == {} or (isinstance(selector, dict) and _selects(selector, api_pods))):
            continue
        for rule in other_spec.get("ingress") or []:
            if not isinstance(rule, dict):
                continue
            ports = rule.get("ports") or []
            if not ports:
                errors.append(f"{where}: NetworkPolicy {_name(other)} has an ingress rule on the Api's pods with no "
                              f"ports (every port, the internal port {internal} too); only {POLICY} may admit it")
                continue
            for p in ports:
                if _covers(p, internal, named):
                    errors.append(f"{where}: NetworkPolicy {_name(other)} admits {p!r} on the Api's pods, which "
                                  f"covers the internal port {internal}; only {POLICY} may admit it")
    return errors


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=_ROOT, help="repository root (tests)")
    ap.add_argument("--manifest", help="the NetworkPolicy manifest (default <root>/" + _MANIFEST + ")")
    ap.add_argument("--chart", help="the chart (default <root>/" + _CHART + ")")
    ap.add_argument("--values", help="the chart's values file (default <chart>/values.yaml)")
    ap.add_argument("--rendered", help="an already rendered chart (helm template output), instead of helm")
    args = ap.parse_args(argv)
    root = os.path.abspath(args.root)
    chart = args.chart or os.path.join(root, _CHART)
    manifest = args.manifest or os.path.join(root, _MANIFEST)
    errors, scanned = [], {"compose": 0, "renders": 0}
    try:
        api_port, internal = ports_from_values(args.values or os.path.join(chart, "values.yaml"))
        if api_port == internal:
            errors.append(f"api.internalPort ({internal}) equals api.port ({api_port}); they must differ")
        for path in compose_files(root):
            scanned["compose"] += 1
            errors += check_compose(root, path, internal)
        if args.rendered:
            renders = [(args.rendered, _read(args.rendered), (api_port, internal))]
        else:
            rel = os.path.relpath(chart, root)
            extra = sorted(f for f in os.listdir(chart) if re.match(r"^values.+\.ya?ml$", f))
            renders = [(f"helm template {rel}", render(root, chart), (api_port, internal))]
            for f in extra:
                path = os.path.join(chart, f)
                renders.append((f"helm template {rel} -f {f}", render(root, chart, path),
                                ports_from_values(path, (api_port, internal))))
        for where, text, (port, inner) in renders:
            scanned["renders"] += 1
            errors += check_rendered(_docs(text, where), where, port, inner)
        errors += check_policy(_docs(_read(manifest), manifest), os.path.relpath(manifest, root), internal)
    except InputError as e:
        print(f"check-internal-port-exposure: {e}", file=sys.stderr)
        return _EXIT_INPUT
    if errors:
        print("check-internal-port-exposure: FAIL")
        for e in errors:
            print(f"  {e}")
        return _EXIT_FAIL
    if not scanned["compose"]:
        print("check-internal-port-exposure: no compose file found; the scan is broken", file=sys.stderr)
        return _EXIT_INPUT
    print(f"check-internal-port-exposure: OK (the internal port {internal} is published by none of "
          f"{scanned['compose']} compose file(s), routed by no route and exposed by no Service in "
          f"{scanned['renders']} render(s), and admitted by no NetworkPolicy on the Api's pods but {POLICY}, from "
          "labelled callers)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
