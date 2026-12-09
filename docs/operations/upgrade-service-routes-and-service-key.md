# Upgrading: service routes stay on the internal network, and the service key is generated

What an operator meets when moving a Platform installation to the first release that carries this change (listed under
`CHANGELOG.md` **Changed — BREAKING** and **Upgrading**). Realtime and the mail service call a few Api routes with the
shared service key (`Services:ServiceKey`, sent as `X-Service-Key`): `/api/v1/internal/...` and
`/api/v1/csat/responses/{email,sms}`. After the upgrade those routes are reached only on the stack's internal
network, and the key must be one you generated.

## 1. Generate a service key and set it on every service

Generate one key and give the same value to every service of the stack (the Api, Realtime, the renderer and the mail
service):

```sh
openssl rand -hex 32
```

In Production the Api now refuses to start when the key is empty, shorter than 32 bytes of UTF-8, or equal to any key
this repository has shipped: the Helm chart's former default, the demo and soak stacks' keys, the development key in
`appsettings.Development.json`, the CI keys, and the reference SMB example's `CHANGE_ME_32_CHARS_OF_BASE64_RANDOM`.
Each case has its own start-up message, which names `Services:ServiceKey` and never prints the value.

- **Reference SMB stack:** `SERVICE_KEY` in `docker/.env.reference-smb`. The example now ships `SERVICE_KEY=` empty,
  so Compose and `scripts/quickstart-smb.sh` stop and ask for it. `openssl rand -base64 32` (44 characters) works too.
- **Production stack:** `Services__ServiceKey` in `docker/.env.production`.
- **Full stack:** `SERVICE_KEY` in `docker/.env`.
- **Demo stack:** `docker/demo/demo-reset.sh` generates a key for each run. To start
  `docker/demo/docker-compose.demo.yml` yourself, set `SERVICE_KEY` (see `docker/demo/.env.demo.example`); Compose
  refuses to start without it.
- **AOT soak overlay:** set `SERVICE_KEY` (see `docker/.env.soak-aot.example`).

## 2. Helm: create the Secret before `helm upgrade`

The chart no longer carries a key. The Api and Realtime read `Services__ServiceKey` from a Secret that you create,
named by `api.serviceKeySecret` (`platform-service-key`, key `key`, by default):

```sh
kubectl -n <namespace> create secret generic platform-service-key \
  --from-literal=key="$(openssl rand -hex 32)"
```

Do this **before** `helm upgrade`. Without it the new Api and Realtime pods stay in `CreateContainerConfigError` until
the Secret exists. From the chart's rollout settings (`maxSurge: 0`, `maxUnavailable: 1`; read from the chart, not
measured in an upgrade), expect the single Realtime pod and one of the two Api pods to be replaced first, so Realtime
is down until the Secret exists.

Remove `api.serviceKey` from your values. A render that still sets it fails with a message that names the Secret
settings.

From chart version 0.2.15 the chart pins `v2.44.0`, the first release whose Api refuses every shipped key at start.
With an older chart, override the Api and Realtime images with `v2.44.0`'s tag and digest (`--set api.image.tag=...
--set api.image.digest=...`, and the same for `realtime`).

## 3. Docker stacks: port 5000 answers on the host only

The full, demo and production stacks publish the Api's own port as `127.0.0.1:5000:5000`, and the scaling overlay's
balancer as `127.0.0.1:5000:80`. Tools on the host keep working (`curl http://localhost:5000/...`, the Web dev server's
proxy, Playwright). From another machine the stack is reached through `nginx-gateway` on port 80, which answers 404
for the service routes and forwards every other route as before. Four uses of `host:5000` from elsewhere move:

1. **A TLS proxy or load balancer on another host** that targets `:5000`: point it at the gateway on port 80.
2. **A proxy in another container on the same host** that targets the host's bridge address or
   `host.docker.internal:5000`: point it at the gateway on port 80 too.
3. **A Prometheus on another host** that scrapes `host:5000/metrics`: the gateway does not forward `/metrics`. Scrape
   from the host itself, or from inside the Compose network at `platform-api:5000`, as
   `docker/demo/prometheus/prometheus.yml` does.
4. **A developer opening `http://<devbox>:5000/scalar/v1` from another machine**: use an SSH tunnel
   (`ssh -L 5000:localhost:5000 <devbox>`).

Anyone who must open the port to other hosts writes a Compose override with `ports: !override` (see
`docker/README.md`, "Service routes and the Api's own port") and accepts that the service routes and `/metrics` are
then reachable from those hosts, protected only by the service key.

The gateway also answers 404, before choosing a route, to a request whose path carries a `.` or `..` segment, literal
or percent-encoded. Browsers resolve such segments before they send a request, so no console request has one.

## 4. Helm and the verified stack: the key is the protection

On the Helm chart the service routes stay reachable through the api and console hostnames, and on
`docker/docker-compose.verified.yml` through port 8080 and, in v2.44.0, port 5000. There the service key is the only protection.
Generate a new key; do not copy the chart's former default into the Secret, because until step 2's pin lands the
pinned image still accepts it. In v2.44.0 the verified stack sets no service key of its own: add one to its
`platform-api` service. From the next release the stack reads `SERVICE_KEY` from `docker/.env` and will not start
without it: copy `docker/.env.verified.example` to `docker/.env` and set `SERVICE_KEY` there instead of editing the
service.

From the next release the verified stack also publishes the Api's own port on the host loopback only
(`127.0.0.1:5000:5000`), as the full, demo and production stacks do (section 3). Nothing in the stack uses the
published port: the console reaches the Api over the Compose network, and the healthcheck runs inside the container.
Tools on the host keep working (`curl http://localhost:5000/...`); another machine reaches the stack through the
console on port 8080. To open port 5000 to other hosts anyway, write the `ports: !override` recipe of section 3 and
accept that the service routes are then reachable from those hosts, protected only by the service key. A
`docker-compose.verified.<version>.yml` that `verbara-quickstart.sh` generated earlier keeps the old binding until you
generate it again from the new template.

## Rollback

Revert to the previous release. The previous chart and stacks accept the new key, because any key of 32 bytes or more
was already valid.
