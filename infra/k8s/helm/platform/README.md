# Verbara Platform Helm Chart

Deploys `platform-api` + `platform-web` to Kubernetes with optional
cosign-based image verification.

## Quick start (ghcr.io defaults)

```sh
helm install platform infra/k8s/helm/platform/
```

The chart's defaults pin the current release (`api` and `realtime`
`v2.44.0` by tag and manifest-list digest, `web` `v3.33.0-web`). To deploy
another release, override the tag **and** the digest of each image you
change, for example
`--set api.image.tag=vX.Y.Z --set api.image.digest=sha256:...`; when a
digest is set, the kubelet pulls by digest and the tag is informational.

The chart defaults `api.image.repository` and `web.image.repository` to
`ghcr.io/verbara/platform/api` and `ghcr.io/verbara/platform/web` per
Pro/ADR-0011. These are the canonical published images signed by the Verbara
cosign keypair.

## Replicas

The chart runs **one Api replica** by default (`api.replicas: 1`), with the
Api's HorizontalPodAutoscaler off (`api.hpa.enabled: false`) and no
PodDisruptionBudget for the Api (a budget of one available pod over one
replica would block every node drain). One replica with one active Asterisk
is the supported production shape today.

The chart replaces Api pods without adding one first, so an upgrade of a
single replica stops the Api until the new pod is ready.

Two or more replicas is the cluster path: set `api.replicas` to 2 or more,
or `api.hpa.enabled=true` with `api.hpa.minReplicas` of 2 or more; the Api's
PodDisruptionBudget then renders again. Know what changes before you do:

- WebChat answers reach the visitor reliably only with one replica
  (`docs/manuales/smb/04-canal-webchat.md`).
- A call in flight when the voice lease moves from one replica to another
  (a rolling deploy, a replica stop) gets a partial call record; see
  `docs/manuales/smb/06-canal-voz-sip.md` §5.1.

An install that ran the former default of two replicas and wants to keep
them sets `--set api.replicas=2 --set api.hpa.enabled=true --set api.hpa.minReplicas=2`.

## Sign-in timeout on the gateway

Both the api and the web HTTPRoute carry a rule for `/api/v1/auth` with a
request timeout of `ingress.authRequestTimeout` (`60s` by default). The web
route needs it too: the console calls the API on its own origin, and the Web
image's nginx forwards `/api/` to the Api (`proxy_read_timeout 3600s`). A burst of sign-ins waits
for a password-hashing slot rather than being refused (about 16 s for the
last of 250 sign-ins at once on one 2-CPU replica). The rule makes the limit
explicit: a sign-in that waits past it gets a 504. With no timeout set,
Cilium 1.19.3 does not cut a request (measured up to 130 s), but another
Cilium version or another gateway may. The rest of both hostnames keeps the
gateway's default. Set the value to `""` to render no timeout. Another
ingress needs the same allowance on the sign-in routes (the compose gateway
reads `/api/` with `proxy_read_timeout 120s`).

## Service key

Realtime calls the Api's service routes with a shared key, read by both
from a Secret the chart does not create. Create it before `helm install` or
`helm upgrade`, with a newly generated key (32 bytes or more):

```sh
kubectl -n <namespace> create secret generic platform-service-key \
  --from-literal=key="$(openssl rand -hex 32)"
```

`api.serviceKeySecret.name` and `api.serviceKeySecret.key` name it. The
former `api.serviceKey` value is no longer read, and a render that still
sets it fails.

## Service routes: inside the cluster only

The Api serves its service routes (`/api/<version>/internal/...` and the
CSAT reply captures) only on its internal port, `api.internalPort` (5001 by
default, `Services__InternalPort`); on `api.port` they answer 421. The chart
puts that port on its own ClusterIP Service, `platform-api-internal`, which
no HTTPRoute references, so neither the api nor the console hostname reaches
the service routes. The render fails when `api.internalPort` equals
`api.port`. This applies from the Api release that ships the internal port;
until the chart's `api.image` pin moves to that release, the pinned Api
still serves the service routes on `api.port` as well.

Realtime calls `http://platform-api-internal:<api.internalPort>` and its
pods carry the label `verbara.io/service-caller: "true"`. When you upgrade,
apply rule 13c (`allow-api-internal`) from
`infra/k8s/manifests/network-policies.yaml` together with the chart: it
admits the internal port only from pods in the Api's namespace with that
label, and the namespace's default-deny drops every other source.

Never route, publish or expose `platform-api-internal` or the internal
port; `scripts/check-internal-port-exposure.py` fails CI on a chart that
does.

### The mail service

The mail service forwards CSAT email replies to the Api's service routes
(`CsatCapture__ApiBaseAddress`). Run it in the Api's namespace with the
label `verbara.io/service-caller: "true"` and the address
`http://platform-api-internal:<api.internalPort>`. A mail service that runs
outside the cluster needs `platform-api-internal` exposed by you, limited
to that host by source address (a LoadBalancer with
`loadBalancerSourceRanges`, or a NetworkPolicy rule with an `ipBlock`), and
that exposure is yours to keep. Its address is then an IP literal or a
single-label name, never a dotted name: the Api reads a tenant from the
first label of a dotted host name before `X-Tenant-Id`, so a dotted address
such as `platform-api-internal.<namespace>.svc.cluster.local` files every
rating under the wrong tenant.

## CSAT email reply secret

The Api signs the reply address of each CSAT survey email with a secret it
reads from a Secret the chart does not create. Create it before
`helm install` or `helm upgrade`, in the chart's namespace, with the value of
the mail service's `Imap__TokenSigningSecret` (32 bytes or more), or with a
random one when no mail service runs:

```sh
kubectl -n <namespace> create secret generic csat-email-reply-token-secret \
  --from-literal=key="$(openssl rand -base64 32)"
```

`api.csat.emailReplyTokenSecret.name` and `api.csat.emailReplyTokenSecret.key`
name it. Without it the new Api pods do not start. A value shorter than 32
bytes leaves the Api running with no survey emails.

## Local KVM dev cluster override

The maintainer's k3s/Talos lab pushes images to a local registry on
`192.168.122.1:5050`. To deploy against that registry instead of
`ghcr.io`, override the image repository:

```sh
helm install platform infra/k8s/helm/platform/ \
  --set api.image.repository=192.168.122.1:5050/verbara-platform/api \
  --set web.image.repository=192.168.122.1:5050/verbara-platform/web \
  --set imageVerification.enabled=false
```

The local registry images are not cosign-signed (they're development
artefacts), so `imageVerification.enabled` MUST stay `false` for local
KVM deploys; otherwise admission rejects every pod.

## Verifying image signature (Kyverno)

The chart ships an opt-in Kyverno `ClusterPolicy` that requires every
Pod whose image matches `ghcr.io/verbara/platform/*` to carry a valid
cosign signature from the Verbara cosign keypair.

### Prerequisites

Kyverno 1.11 or later installed in the cluster:

```sh
helm repo add kyverno https://kyverno.github.io/kyverno/
helm repo update
helm install kyverno kyverno/kyverno -n kyverno --create-namespace
```

### Enable verification

```sh
helm install platform infra/k8s/helm/platform/ \
  --set imageVerification.enabled=true \
  --set-file imageVerification.cosignPublicKey=infra/k8s/helm/platform/files/cosign.pub
```

After this, an unsigned image (or one signed by a different cosign key)
is rejected at admission time with:

```
admission webhook "validate.kyverno.svc-fail" denied the request:
  resource Pod/<namespace>/<pod-name> was blocked due to the following policies:
    platform-platform-cosign-verify:
      verify-platform-image: 'failed to verify signature: ...'
```

### Verifying out-of-band (cosign CLI)

```sh
cosign verify \
  --key infra/k8s/helm/platform/files/cosign.pub \
  --insecure-ignore-tlog \
  ghcr.io/verbara/platform/api:v2.44.0
```

This is the same check the admission webhook runs internally. The
`--insecure-ignore-tlog` flag is required because the Verbara release
workflow signs with `--tlog-upload=false` (offline-verifiable signature,
the same key the docker-compose `verbara-verify-image.sh` and
`verbara-quickstart.sh` scripts read from `https://verbara.io/keys/cosign.pub`).

## Image integrity controls

| Control | Where it runs | What it catches |
|---------|---------------|-----------------|
| Cosign signature | Every release image is signed by `.github/workflows/release.yml`; you verify it with this chart's opt-in Kyverno policy (above) or the cosign CLI | Unsigned or tampered images |
| Digest pin | `api.image.digest` / `realtime.image.digest`: the kubelet pulls those exact bytes | A tag that was moved to different content |
| Licence signature | Verbara Pro licensing, inside the api | A licence file that Verbara did not issue |

**A licence is not tied to an image.** Licences issued since 2026-10-03 do not
carry image digests (verbara-meta/PDR-0003, amendment of 2026-10-03), so
upgrading the image never requires a new licence. Image integrity is the
job of the cosign signature and the digest pin. Verbara publishes every
release's `api` + `realtime` digests in the release notes, and each one
is recorded in the release ledger `verbara-website/data/authorized-digests.json`.

**Verifying the signature at admission is an optional operator control.**
The policy is off by default (`imageVerification.enabled: false`). Turn it
on where Kyverno 1.11 or later runs (see *Verifying image signature* above);
where no admission controller is available, verify out of band with the
cosign CLI before you deploy.

Licences issued before 2026-10-03 may still list image digests. The api
keeps checking such a licence against the running image, so with one of
those licences an upgrade to a newer image needs a current licence from
Verbara.

For the docker-compose equivalent of the admission check, see
`docker/verbara-verify-image.sh` and `docker/docker-compose.verified.yml`.
