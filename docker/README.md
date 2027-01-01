# Verbara Platform — Docker assets

This directory ships docker-compose files for various deployment shapes
(`docker-compose.full.yml`, `docker-compose.production.yml`,
`docker-compose.smb.yml`, `docker-compose.scale.yml`, …) plus the
Asterisk container build (`Dockerfile.asterisk` + `entrypoint-asterisk.sh`)
and observability sidecars (`docker-compose.observability.yml`).

## Verifying image signature (Docker Compose)

Image integrity rests on the cosign signature plus the digest pin
(Pro/ADR-0011): licences issued since 2026-10-03 carry no image digests
(verbara-meta/PDR-0003, amendment of 2026-10-03). The docker-compose tooling
here verifies the cosign signature before the pull and writes a
digest-pinned compose file, so customers catch a tampered image before any
container code runs.

### Quick path: `verbara-quickstart.sh`

One command, end-to-end: look up the digest, verify the signature,
generate a digest-pinned compose file, pull, and bring the stack up.

```sh
cd docker/
./verbara-quickstart.sh v2.0.1
cp .env.verified.example .env   # then fill it in, see below
docker compose -f docker-compose.verified.v2.0.1.yml pull
docker compose -f docker-compose.verified.v2.0.1.yml up -d
```

Requires: `cosign`, `docker`, `curl`, `jq`.

In `.env`, fill in `SERVICE_KEY` (`openssl rand -hex 32`), the three connection
settings and `CORS_ORIGINS`, and say where your Asterisk is, or leave
`ASTERISK_AMI_HOSTNAME=` empty for no telephony
([settings of the verified stack](#settings-of-the-verified-stack)).

### Power-user path: manual

If you prefer to run each step by hand, or want to verify a specific
image without touching the registry:

```sh
# 1. Verify the cosign signature
./verbara-verify-image.sh ghcr.io/verbara/platform/api:v2.0.1
# (prints the resolved manifest-list digest on success)

# 2. Edit docker-compose.verified.yml — replace
#    sha256:REPLACE_WITH_MANIFEST_LIST_DIGEST with the digest from step 1.

# 3. Copy .env.verified.example to .env and fill it in. Compose refuses to start
#    without SERVICE_KEY (openssl rand -hex 32), CORS_ORIGINS and the
#    ASTERISK_AMI_HOSTNAME line, which may be empty (no telephony).
cp .env.verified.example .env

# 4. Bring up the stack
docker compose -f docker-compose.verified.yml pull
docker compose -f docker-compose.verified.yml up -d
```

### Settings of the verified stack

The stack runs the Api and the console; PostgreSQL 18, Redis and Asterisk are yours. It reads these settings from `.env`:

| Setting | Value |
|---|---|
| `SERVICE_KEY` | `openssl rand -hex 32`. Compose refuses to start while it is empty. |
| `PG_CONNECTION_STRING`, `REDIS_CONNECTION_STRING` | Your PostgreSQL and Redis. |
| `PUBLIC_BASE_URL` | The console's address, for the links the Api builds ([public address](#public-address-of-the-console-platform__publicbaseurl)). |
| `CORS_ORIGINS` | The console's origin: scheme, host and port, with no path and no final slash, such as `https://contact.example.com`. Separate several with commas, without spaces. Compose refuses to start while it is empty, and the Api refuses `*`. |
| `ASTERISK_AMI_HOSTNAME` | Your Asterisk's host, as the Api's container reaches it: not `localhost`, see below. Empty means no telephony. Compose refuses to start if the line is missing, so telephony never turns off because of a forgotten line. |
| `ASTERISK_AMI_USERNAME`, `ASTERISK_AMI_PASSWORD` | A manager account from your Asterisk's `manager.conf`. Required with a host: the Api does not start without them. |

**Values with `$` or `#`.** Put them in single quotes in `.env`: `ASTERISK_AMI_PASSWORD='pa$word'`. Without the quotes Compose
reads `$word` as a variable and hands the Api `pa`, with only a warning; it also drops a `#` that follows a space, and the rest.
In `.env`, write one `$`, not the `$$` of a compose file. This holds for a whole connection string too.

**An Asterisk on the same machine.** The Api runs in a container on a bridge network, where `localhost` is the container itself:
with `ASTERISK_AMI_HOSTNAME=localhost` the Api starts healthy and never reaches your Asterisk. Give the machine's LAN address,
or `host.docker.internal` with this in the override:

```yaml
services:
  platform-api:
    extra_hosts: ["host.docker.internal:host-gateway"]
```

Asterisk must listen on that address and its `manager.conf` must permit the container's. `localhost` is right only when an
override puts the Api on the host network.

**Telephony.** The Api does not wait for Asterisk to start. `/health/voice` on the console's port says whether it is connected;
with an empty host it reports `NotConfigured`. Calls also need the Asterisk REST interface (ARI), which you add in an override:

```yaml
# docker/docker-compose.override.yml, passed with a second -f
services:
  platform-api:
    environment:
      Asterisk__Ari__BaseUrl: http://pbx.example.com:8088
      Asterisk__Ari__Username: verbara
      Asterisk__Ari__Password: ${ASTERISK_ARI_PASSWORD:?set ASTERISK_ARI_PASSWORD in .env}
      Asterisk__Ari__Application: verbara
      Asterisk__Ari__NodeApplication: verbara-node
```

Use `environment:` in the override, not `env_file:`, for a key the stack already sets (`CORS_ORIGINS`, `Asterisk__Ami__*`):
the stack's `environment:` wins over any `env_file:`, while the override's `environment:` wins over the stack's.

**The licence file.** Put it at `docker/license.lic` before the first start. If the file is missing, Docker creates an empty
directory with that name, owned by root, and the stack still starts. To put the file in place afterwards, take the stack down
(`docker compose -f <file> down`), remove the directory (`sudo rmdir license.lic`), copy the file and start the stack again; a `cp`
over the directory would put the file inside it.

**A file you generated earlier.** `docker-compose.verified.<version>.yml` keeps working as it is; nothing changes it until you run
`verbara-quickstart.sh` again. A file generated from the release after v2.45.0 also asks for `CORS_ORIGINS` and
`ASTERISK_AMI_HOSTNAME`: with your old `.env`, Compose stops, names the setting and leaves the running containers alone. Add to
`.env`:

- `CORS_ORIGINS`, the value your override sets today;
- `ASTERISK_AMI_HOSTNAME`, `ASTERISK_AMI_USERNAME` and `ASTERISK_AMI_PASSWORD`. If your override sets the
  `Asterisk__Ami__*` keys under `environment:`, it still wins, and an empty `ASTERISK_AMI_HOSTNAME=` line is enough. If
  it reads them from an `env_file:`, move the values to `.env`, in single quotes if they hold `$` or `#`. If it sets
  only the user and the password, it used the Api's default host: write `localhost` if the override also puts the Api on
  the host network, and your Asterisk's address if it does not. An empty host with none of these means no telephony,
  also when you replace `.env` with a fresh copy of the example.

Running `verbara-quickstart.sh` again for the same version overwrites that version's file: keep your changes in an override.

### Why this matters

Licences issued since 2026-10-03 do not name the image, so the cosign
signature and the digest pin are what tie a deployment to a Verbara release. `verbara-verify-image.sh` (or the
`quickstart` wrapper) checks the cosign signature before the pull, and the
`@sha256:` pin keeps docker running exactly the bytes you verified.

The Kyverno admission policy that K8s customers get via the Helm chart
(`infra/k8s/helm/platform/templates/cosign-admission-policy.yaml`)
enforces the equivalent guarantee — a tampered image is rejected at Pod
admission, before kubelet pulls the layers. This script provides the
docker-compose equivalent.

### Image integrity controls (Pro/ADR-0011)

| Control | Where it runs | What it catches |
|---------|---------------|-----------------|
| Cosign signature | `verbara-verify-image.sh` (or the Helm chart's optional Kyverno policy on K8s) | Unsigned or tampered images, before the pull or at admission |
| Digest pin | `image: ...@sha256:` in the compose file | A tag that was moved to different content |
| Licence signature | Verbara Pro licensing, inside the api | A licence file that Verbara did not issue |

A licence issued before 2026-10-03 may still list image digests; the api
keeps checking such a licence against the running image (`IMAGE_DIGEST`), so
with one of those licences an upgrade needs a current licence from Verbara.

### Files

| File | Purpose |
|------|---------|
| `verbara-verify-image.sh` | Pre-flight cosign verify for a single image ref. |
| `verbara-smoke-released.sh` | Post-release FUNCTIONAL smoke: composes the released (digest-pinned) images and runs one end-to-end journey (`/health/ready` binary polling + setup→login), then stops the API and requires its container to exit 0. `--local` builds the demo images instead — dev-only, does NOT verify the actually-released artifact. |
| `verbara-quickstart.sh` | End-to-end wrapper: lookup -> verify -> generate -> pull -> up. |
| `docker-compose.verified.yml` | Template — operators substitute their resolved digest. It reads `.env`: copy `.env.verified.example` to `.env` and fill in `SERVICE_KEY` (`openssl rand -hex 32`), `CORS_ORIGINS` and the connection settings; compose does not start it while either of the first two is empty or the `ASTERISK_AMI_HOSTNAME` line is missing ([its settings](#settings-of-the-verified-stack)). From the release after v2.44.0, the Api answers on the host's loopback only (`127.0.0.1:5000`); other hosts reach the console on `:8080`. |
| `docker-compose.full.yml` | Existing dev/demo full-stack compose (Asterisk + API + Web + storage). It reads `.env`: copy `.env.full.example` to `.env` and fill in `SERVICE_KEY` first ([Step 2 of getting-started.md](../docs/getting-started.md#step-2--start-the-full-stack)); compose does not start it while `SERVICE_KEY` is empty. |
| `docker-compose.production.yml` | Existing production compose (no dev seeds, external storage assumed). Builds the Platform services from this tree and runs the published Web image at `PLATFORM_WEB_TAG` (the reference SMB stack's release). |

### Object store (`--profile s3`)

The full, production and reference SMB stacks ship an optional S3-compatible store for media files. Turning it on,
upgrading a MinIO volume and rolling back:
[`docs/operations/bundled-object-store.md`](../docs/operations/bundled-object-store.md).

### Operator runbook

After every Verbara Platform tagged release, the maintainer must update
the digest registry that powers `verbara-quickstart.sh`. See
[`docs/operations/2026-05-10-update-authorized-digests-after-release.md`](../docs/operations/2026-05-10-update-authorized-digests-after-release.md).

## Request logs and query strings

A browser `EventSource` or `WebSocket` cannot send an `Authorization` header, so the
SSE event stream (`/api/v1/events/stream?token=…`) and the SignalR hub
(`/hubs/platform?…&access_token=…`) carry the user's access token in the query
string. The OIDC callback (`?code=…`) and the password-reset link
(`/reset-password?token=…`, which a browser may later send on as a `Referer`) do the
same. The shipped services therefore keep query strings out of their logs:

- **The .NET services write no per-request lines.** Platform.Api, Platform.Realtime
  and Platform.Mail set the `Microsoft.AspNetCore.Hosting.Diagnostics` category
  (the "Request starting …" / "Request finished …" lines) to `Warning` in code, so a
  `Logging__LogLevel__*` variable cannot turn those lines back on. A provider-specific
  key such as `Logging__Console__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics`
  can, and would write every request's full URL, token included: do not set one
  in production.
- **The gateway logs paths, not queries.** `nginx-gateway.conf` writes its access log
  in the `verbara_noquery` format: client address, time, method, path, protocol,
  status, size, the path part of the Referer, and the User-Agent. That is where
  per-request records come from, failed requests included: a 502 or 504 there names
  the path, and the path names the service (`/api/` and `/health` platform-api,
  `/hubs/` realtime, anything else web).
- **The gateway's error log records no requests.** nginx adds the request line, the
  upstream URL and the Referer, query strings included, to every message it logs
  while it handles a request, at every level (a failed proxied request, a response
  buffered to a temporary file, a temporary file it cannot write), and no setting
  changes that text. The gateway's server block therefore sends its error log to
  `/dev/null`. `docker logs` still shows the messages of nginx's master process
  (start-up, configuration errors, reloads, a worker that exits), but none about
  connections or requests, `worker_connections are not enough` included. To find out
  why requests fail, read the failing service's own log. If you turn the error log
  back on to troubleshoot (`error_log /var/log/nginx/error.log;` in the server
  block), it writes the token of every failing request: turn it off again afterwards
  and recreate the container (last point below), which also discards its log.
  `nginx-loadbalancer.conf`, the benchmark balancer of `docker-compose.scale.yml`,
  discards its error log the same way.
- **The web image gets no query.** The gateway passes `/api/` and `/hubs/` requests on
  with their query (the event stream and the hub authenticate with it), but sends
  requests for the console to the web image without the query and with only the
  scheme, host and path of the Referer: the web image's nginx logs the raw request
  line and Referer, and the console reads the reset link's token in the browser.
  Where the web image is reached without this gateway (the Helm chart routes `/`
  straight to it), its log receives each reset link's token: restrict access to it.
- **Your own proxy must do the same.** If another reverse proxy, a Kubernetes
  ingress, a load balancer, an APM agent or a log shipper records these requests,
  configure it to drop query strings (and the query part of the Referer) from what
  it keeps. A server block you add to `nginx-gateway.conf` (for TLS on port 443, say)
  needs the same `access_log … verbara_noquery;` and `error_log /dev/null;` lines.
- **Changes to `nginx-gateway.conf` need a recreated container.** A running container
  keeps reading the file it started with, and `docker compose up -d` does not
  recreate the gateway when only that file changed: run
  `docker compose -f <compose file> up -d --force-recreate nginx-gateway`.

## Service routes and the Api's own port

Realtime and the mail service call a few Api routes with the shared service key
(`Services__ServiceKey`): `/api/v1/internal/...` and `/api/v1/csat/responses/{email,sms}`.
They call them on the stack's internal network, at the Api's internal port
`http://platform-api:5001`, never through a front door. So:

- **The service routes answer only on the internal port.** The Api listens on 5000 (the
  public routes) and 5001 (`Services__InternalPort`); a service route reached on any other
  port answers 421 Misdirected Request. Every stack sets
  `ASPNETCORE_URLS=http://+:5000;http://+:5001` on the Api explicitly (the load-test and
  soak stacks `http://+:8080;http://+:5001`), and in Production the Api refuses to start
  when its addresses do not bind the internal port next to a public one. Nothing publishes
  5001 to the host, and no front door routes to it; never publish or route it yourself
  (`scripts/check-internal-port-exposure.py` fails CI if a tracked compose file does).
- **The callers' address has no dot.** The Api reads a tenant from the first label of a
  dotted Host before `X-Tenant-Id`, so `Services__PlatformApi__BaseUrl` and
  `CsatCapture__ApiBaseAddress` use the single-label `platform-api` (or an IP literal).

- **The gateway answers 404 for the service routes.** `nginx-gateway.conf` and
  `nginx-loadbalancer.conf` refuse `/api/<version>/internal/...` and
  `/api/<version>/csat/responses/{email,sms}`, with or without the version segment and in
  any letter case. Every other `/api/` route is forwarded as before.
- **They also answer 404 to a path with a `.` or `..` segment**, literal or
  percent-encoded (`/a/../b`, `/a/%2e%2e/b`), before any location is chosen. Browsers
  resolve such segments before they send a request, so the console never sends one.
- **The Api's own port is published on the host loopback only** in the full, demo,
  production and verified stacks (`127.0.0.1:5000:5000`), and so is the scaling overlay's
  balancer (`127.0.0.1:5000:80`). Tools on the host itself (`curl http://localhost:5000/...`,
  the Web dev server's proxy, Playwright) keep working; another machine reaches the stack
  through the gateway on port 80, or, in the verified stack, through the console on port
  8080. The verified stack does so from the release after v2.44.0; a
  `docker-compose.verified.<version>.yml` generated before then keeps the old binding until
  you generate it again. The gateway does not forward `/metrics`: scrape it from
  the host or from inside the Compose network (`platform-api:5000`).
- **To open the port to other hosts anyway**, write a Compose override and accept that
  `/metrics` is then reachable from those hosts. The service routes are not: they answer 421
  on port 5000, so the override opens 5000 only, never 5001:

  ```yaml
  # docker/docker-compose.override.yml, passed with a second -f
  services:
    platform-api:
      ports: !override
        - "5000:5000"
  ```

- **The service key must be generated.** In Production the Api refuses to start with a key
  shorter than 32 bytes or one this repository has shipped. Generate it with
  `openssl rand -hex 32` and set the same value on every service of the stack. The demo
  stack's `demo-reset.sh` and the post-release smoke generate one for each run.
- **Development binds both ports too.** The Api does not refuse to start in Development,
  but a `dotnet run` bound to one address answers 421 on every service route. To run
  Realtime or the mail service against it, bind both:
  `ASPNETCORE_URLS="http://localhost:5000;http://localhost:5001"`.

## Gateway connections to the services

`nginx-gateway.conf` reuses its connections to platform-api, realtime and web: each
`upstream` block keeps a pool (`keepalive 64;`), and every location speaks HTTP/1.1 and
sends an empty `Connection` header, or `upgrade` only when the client asks for a WebSocket
(the `$connection_upgrade` map). Without that, every proxied request opens a new connection,
each closed one holds one of the gateway's ephemeral ports (about 28,000) for about 60 s, and
under sustained load the ports run out: the gateway answers 502 for tens of seconds at a
time, and only the access log shows it (the error log is discarded, see above). A location
you add, or a proxy of your own in front of the services, needs the same three settings.

## Stack network and the gateway's fixed address

platform-api trusts `X-Forwarded-For` only from the gateway's address
(`ForwardedHeaders__TrustedProxies__0`), so `nginx-gateway` has a fixed address in a
network with a fixed subnet. Every other service gets an address from the network's
`ip_range`, the upper half of the subnet, which leaves the gateway's address out: the
gateway gets its address whatever order the services start in, and however many other
containers join the network.

| Stack | `VERBARA_NETWORK_SUBNET` | `VERBARA_NETWORK_IP_RANGE` | `VERBARA_GATEWAY_IP` |
|-------|--------------------------|----------------------------|----------------------|
| `docker-compose.full.yml` | `172.31.250.0/24` | `172.31.250.128/25` | `172.31.250.10` |
| `docker-compose.production.yml` | `172.31.251.0/24` | `172.31.251.128/25` | `172.31.251.10` |
| `docker-compose.reference-smb.yml` | `172.31.252.0/24` | `172.31.252.128/25` | `172.31.252.10` |
| `demo/docker-compose.demo.yml` | `172.31.253.0/24` | `172.31.253.128/25` | `172.31.253.10` |

The scaling overlay (`docker-compose.scale.yml`) adds `nginx-lb` at `VERBARA_LB_IP`
(`172.31.250.11`), also below the range.

If the subnet collides with a network on your host, set the variables **together**, in
the shell or the stack's `.env`: a new `VERBARA_NETWORK_SUBNET`, a
`VERBARA_NETWORK_IP_RANGE` inside it, and a `VERBARA_GATEWAY_IP` (and `VERBARA_LB_IP`
with the scaling overlay) inside the subnet and outside the range. For
`VERBARA_NETWORK_SUBNET=10.20.0.0/24`: `VERBARA_NETWORK_IP_RANGE=10.20.0.128/25`,
`VERBARA_GATEWAY_IP=10.20.0.10`. Setting the subnet without the range does not start the
stack: Docker refuses to create the network (`invalid ip-range ...: parent subnet ...
doesn't contain ip-range`). If you already moved the subnet and the gateway's address, add
`VERBARA_NETWORK_IP_RANGE` before you update.

The range leaves 126 addresses for the other services and for any container you attach;
the 127th container on the network does not start (`no available IPv4 addresses`). For
more, use a larger subnet and a larger range inside it.

Updating a stack created before the range existed recreates its network. On the next
`docker compose up -d`, Compose (v5.8.1 in our test) removes the network and creates it
again with the range, and recreates the stack's own containers on it. Docker removes a
network only when no container is attached, so containers from outside the stack must
leave it first, for example the observability stack (`docker-compose.observability.yml`
joins `docker_default`) or a container you attached yourself. Otherwise the update stops
`nginx-gateway`, cannot remove the network (`has active endpoints`), and leaves the stack
with no gateway. The order is:

1. Take the outside containers off the network: `docker compose -f
   docker-compose.observability.yml down` for that stack, or `docker network disconnect
   <network> <container>` for a container of your own.
2. Update the stack: `docker compose up -d`.
3. Bring them back: `docker compose -f docker-compose.observability.yml up -d`, or
   `docker network connect <network> <container>`.

If an update already stopped the gateway this way, do step 1, then `docker compose down`
(without `-v`, which would delete the volumes) and `docker compose up -d`, then step 3.
The same `down` and `up -d` apply if your Compose reports that the network must be
recreated. `scripts/check-compose-network-addresses.py` keeps the shipped files this way.

## Public address of the console (`Platform__PublicBaseUrl`)

Platform.Api builds the links that bring a user back to the console from configuration, never
from the request: the password-reset link it mails (`<address>/reset-password?token=…`) and the
OIDC `redirect_uri` (the callback at the address's origin, `<scheme>://<host>[:<port>]/api/auth/oidc/callback`).
A sign-in's `return_url` is honoured only on that origin, or as a path; anything else sends the
browser to `/`. A request's `Host` header, and `X-Forwarded-Host`, are whatever the client sends.
The address is, in order:

1. `Platform__PublicBaseUrl` (`Platform:PublicBaseUrl`): the absolute `http` or `https` address
   users open the console at, such as `https://contact.example.com`, or
   `https://example.com/console` when the console is served under a path (the reset link keeps the
   path; the OIDC callback stays at the host's root, where `/api/` is routed). A trailing `/` is
   ignored; a query, a fragment or user information makes the value unusable. When each tenant opens
   the console at its own host, write it with `{tenant}`, as in `https://{tenant}.example.com`: each
   link fills it with the label its tenant is reached at, the tenant's branding subdomain or else its
   id, which must be a lowercase DNS label. The tenant is the user's for a reset and the sign-in's for
   OIDC, never the request's `Host`.
2. Otherwise, the origin `CORS_ORIGINS` names, when it names exactly one.

With neither, or with an unusable `Platform__PublicBaseUrl` (which is never replaced by
`CORS_ORIGINS`), the API sends no reset email — `POST /api/v1/auth/forgot-password` still answers
200 — and answers OIDC sign-in with 500. It logs a warning naming the setting once at startup, with
the reason (event id 7522), and on each refused request (7520 and 7521).

| Reference | Where to set it |
|---|---|
| `docker-compose.full.yml`, `docker-compose.scale.yml` | `PUBLIC_BASE_URL`; unset, `CORS_ORIGINS=http://localhost` is used |
| `docker-compose.reference-smb.yml` | `PUBLIC_BASE_URL` in `.env.reference-smb`; needed unless `CORS_ORIGINS` names one origin (its default names two) |
| `docker-compose.production.yml` | `Platform__PublicBaseUrl` in `.env.production`; unset, the single `CORS_ORIGINS` origin is used |
| `docker-compose.verified.yml` | `PUBLIC_BASE_URL` |
| Helm chart | `api.publicBaseUrl`; empty, it is derived from `ingress.hostnameWeb` and `ingress.tlsEnabled` while the ingress is enabled |

For OIDC single sign-on, the redirect URI registered with each identity provider must be exactly
the callback at the address's origin (with `{tenant}`, at the tenant's host), and users must start
sign-in from the console at that address: the sign-in state cookie belongs to the host the sign-in
started on.

### Optional: refuse unknown Host headers

Platform.Api honours ASP.NET Core's `AllowedHosts` setting (host names separated by `;`, without
ports). No shipped reference sets it, so every `Host` is admitted. Setting it makes the API answer
any other `Host` with 400; the links above do not depend on it. If you set it, list every name the
API is reached by, not only the public one:

- the public host name(s);
- `localhost`: the compose health checks (`curl http://localhost:5000/health`) and the examples in
  [`docs/operations/first-deploy.md`](../docs/operations/first-deploy.md);
- `platform-api` (on Kubernetes, `platform-api.<namespace>.svc.cluster.local`): Platform.Realtime's
  calls to `Services__PlatformApi__BaseUrl`;
- on Kubernetes, the `httpGet` probes send the pod IP as `Host`, which cannot be listed: give them
  `httpHeaders: [{ name: Host, value: localhost }]` first.

The reference gateway (`nginx-gateway.conf`) passes the `Host` header through unchanged: the API
resolves a tenant from the first label of a subdomain host.
