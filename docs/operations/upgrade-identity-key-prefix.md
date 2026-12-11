# Upgrading: one identity key prefix, and the evaluation stacks share Redis

What an operator meets when moving a Platform installation to the first release that carries this change (listed under
`CHANGELOG.md` **Fixed** and **Upgrading**). The Api and Realtime keep the signing keys of sign-in tokens, and the
revoked impersonation tokens, in one Redis under one key prefix. Before this release Realtime defaulted to a different
prefix than the Api, and `docker-compose.full.yml` and the demo stack did not put the Api on that Redis at all, so on
those stacks the console signed in but the hub refused every token and no live event reached it.

## 1. Realtime defaults to the Api's key prefix

Both hosts resolve `Identity:Redis:KeyPrefix` the same way: a non-blank value is used as given; unset, empty or
whitespace-only means `asterisk:identity:`, the Api's default.

- **You set no prefix anywhere:** nothing to do. Realtime now reads the Api's keys.
- **You set the same prefix on both hosts** (the Helm chart and `docker-compose.reference-smb.yml` set
  `asterisk:identity:` on Realtime): nothing to do. Keep it while an older Realtime image may run, since images of
  v2.44.0 and older fall back to `verbara:platform:identity:`.
- **You set a prefix on the Api only:** set the same value on Realtime (`Identity__Redis__KeyPrefix`) before you
  upgrade, or Realtime refuses every token after it.
- **An empty or whitespace-only prefix** now counts as unset on both hosts, where Realtime took it as an empty prefix
  before.

Keys Realtime may have created under `verbara:platform:identity:` are read by nothing after the upgrade and hold no
state the Api needs. If no host of yours sets that prefix explicitly, you may delete them.

## 2. `docker-compose.full.yml` and the demo stack put the Api on the shared Redis

`platform-api` gains `ConnectionStrings__Redis`, `ConnectionStrings__IdentityRedis`,
`Identity__JwtKeyRotation__UseRotationPool=true` and a dependency on a healthy `redis`. On its first start after the
upgrade the Api signs from the signing-key pool in Redis instead of a key file. These stacks keep that key file in the
Api container's own filesystem, so it is not carried over: the pool starts with a new key.

What that means for users signed in at the time, measured on `docker-compose.full.yml`:

- An access token issued before the upgrade is refused (401) after it, by the Api and by the hub. The same happens on
  any recreate of the Api container on these stacks, upgrade or not, because the old key file goes with the container.
- The session itself survives: its refresh token lives in Postgres (the `pgdata` volume), and
  `POST /api/v1/auth/refresh` with it returns a new access token, which the Api and the hub accept.
- The console calls that refresh when a request answers 401, so a signed-in user is expected to continue after one
  renewal. A user whose console shows the sign-in page signs in again.

**Demo stack:** `docker/demo/demo-reset.sh` starts with `docker compose down -v`, which deletes the stack's volumes.
A demo reset therefore starts empty: every account and object is created again, and users sign in again with the
accounts the script prints.

The `Redis__ConnectionString` the demo stack used to set on the Api is gone; no host read it. Stacks you derived from
these files should make the same three additions to `platform-api`, with the values Realtime already uses.
`scripts/check-compose-redis-wiring.py` checks every shipped stack this way in CI.

## 3. The demo seed reports what the Api refuses

`docker/demo/demo-reset.sh` sends every Api call through one helper: a call the Api refuses is printed with its method,
path and status, the seed continues, the summary lists the refused calls and the script exits 1 when there is one.
Seeded agents are linked to the users the Api created for them, so each seeded agent can sign in, read its agent and
connect to the hub. The script no longer seeds what the demo stack refuses: objects in the `platform` tenant,
dispositions (they belong to a campaign) and the scheduled report (it needs a licence the demo stack does not mount).
It ends with a notice that the stack runs in community mode.

## 4. Rolling back

Rolling back the images alone is safe. The compose keys are additive and an older Api reads them too. An older Realtime
image falls back to `verbara:platform:identity:` again, so after a rollback of Realtime set
`Identity__Redis__KeyPrefix=asterisk:identity:` on it, or the hub refuses the Api's tokens.
