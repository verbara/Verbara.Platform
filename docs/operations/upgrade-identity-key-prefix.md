# Upgrading: one identity key prefix, and the evaluation stacks share Redis

What an operator meets when moving a Platform installation to the first release that carries this change (listed under
`CHANGELOG.md` **Fixed** and **Upgrading**). The Api and Realtime keep the signing keys of sign-in tokens, and the
revoked impersonation tokens, in one Redis under one key prefix. Before this release Realtime defaulted to a different
prefix than the Api, and `docker-compose.full.yml` and the demo stack did not put the Api on that Redis at all, so on
those stacks the console signed in but the hub refused every token and no live event reached it. The production
stack had the same fault for another reason (section 3) and needs one edit to `docker/.env.production`.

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

## 3. The production stack starts Redis and puts both hosts on it

`docker/docker-compose.production.yml` used to start `redis` only under the `cluster` profile, and
`docker/.env.production.example` gave the services only `Redis__ConnectionString`, which no host reads. So a production
stack set up from the example ran no Redis, the Api signed with a key Realtime never saw, and the console signed in
but the hub refused every token. Now `redis` starts with the stack, has a `redis-cli ping` health check, keeps its
data in the `redisdata` volume (so the signing keys and the list of ended impersonation sessions outlive a
`docker compose down` and `up`), and platform-api and realtime wait for it to be healthy.

**Your `docker/.env.production` is yours: the upgrade does not change it.** Before you start the new compose file,
edit it as the example now reads:

1. Delete the `Redis__ConnectionString=...` line.
2. Add these three lines:

   ```sh
   ConnectionStrings__Redis=redis:6379
   ConnectionStrings__IdentityRedis=redis:6379
   Identity__JwtKeyRotation__UseRotationPool=true
   ```

3. Leave `Identity__Redis__KeyPrefix` unset: both services then use the same default prefix.

Without step 2 the stack starts as before, Redis included, and the console still never goes live. If you started the
old file with `--profile cluster`, drop the flag; Redis starts without it.

On its first start with these lines the Api signs from the signing-key pool in Redis instead of the key file in its
container, as on `docker-compose.full.yml` (section 2): access tokens issued before are refused, and the refresh token,
kept in Postgres's `pgdata` volume as on that stack, is expected to renew them (measured on
`docker-compose.full.yml`; the production stack keeps refresh tokens the same way).

## 4. The demo seed reports what the Api refuses

`docker/demo/demo-reset.sh` sends every Api call through one helper: a call the Api refuses is printed with its method,
path and status, the seed continues, the summary lists the refused calls and the script exits 1 when there is one.
Seeded agents are linked to the users the Api created for them, so each seeded agent can sign in, read its agent and
connect to the hub. The script no longer seeds what the demo stack refuses: objects in the `platform` tenant,
dispositions (they belong to a campaign) and the scheduled report (it needs a licence the demo stack does not mount).
It ends with a notice that the stack runs in community mode.

## 5. Rolling back

Rolling back the images alone is safe. The compose keys are additive and an older Api reads them too, in
`docker/.env.production` as well. An older Realtime
image falls back to `verbara:platform:identity:` again, so after a rollback of Realtime set
`Identity__Redis__KeyPrefix=asterisk:identity:` on it, or the hub refuses the Api's tokens.

Rolling back `docker/docker-compose.production.yml` is not the same: the older file starts `redis` only under the
`cluster` profile. If you go back to it and keep the three lines of section 3 in `docker/.env.production`, platform-api
and realtime point at a `redis` that does not run, and the Redis client stops them when it cannot connect, so they
restart in a loop. Either remove the three lines, or start the older file with `--profile cluster`. The `redisdata` volume is left unused by the older file; remove
it with `docker volume rm` only when you no longer need its keys.
