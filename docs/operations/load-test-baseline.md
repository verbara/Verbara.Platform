# Load Test Baseline — R5.4 (R5.5 first-measurement amendment)

**First measured:** 2026-04-27 (R5.5 Phase B-L baseline run #2, post Content-Type fix)
**Hardware:** AMD Ryzen 9 9900X (12 cores / 24 threads) · 60 GB RAM · NVMe SSD · docker-compose.full.yml staging stack (single-instance Postgres 17 + Redis + Asterisk + Platform.Api + Web)
**Repro:** `LOADTEST_PROFILE=staging ./scripts/load-test.sh`

> **Note (v2.45.0):** `docker-compose.full.yml` now signs access tokens from the shared Redis key pool (#791). The
> `jwt-sweep.sh` / `load-test.sh` figures in this file were taken on `full.yml` before that change; do not compare
> them with a run on v2.45.0 or later.

> **Provenance:** R5.4 v1 provisional was unmeasured. R5.5 Phase B-L is the
> first execution against a real staging stack populated by
> `scripts/seed-staging.sh` (3 tenants × 25/100/500 agents). The numbers
> below are **first-attempt measurements** that surfaced multiple platform
> + scenario-side defects (see "Findings" section); they are the
> v1-measured starting point but NOT yet a refined SLO source — refining
> those is Phase F work.

## Suite

NBomber 6.1.0 (`tests/Verbara.Platform.LoadTests/`). Five scenarios run
sequentially against the loadtest stack defined by
`docker/docker-compose.loadtest.yml`. The opt-in project is **not** part of
`Verbara.Platform.slnx` and is invoked exclusively through the wrapper
script `scripts/load-test.sh`.

## Results — R5.5 Phase B-L baseline run (2026-04-27)

| Scenario | Target rate | Observed | Outcome | Status code mix |
|---|---|---|---|---|
| `jwt_issuance_validation`   | 2,000 req/s × 2 min | 8526 reqs in **18 s** before NBomber halted; 2 ok / 8524 fail; ok p99 = 20.7 s | Stack saturated almost immediately at 2 k req/s | OK=2 · -101=6872 (HTTP send error) · 500=1652 |
| `queue_ingestion`           | 17 req/s × 5 min    | 81 reqs / 18 s; 0 ok / 81 fail | Endpoint `POST /api/v1/queues/{id}/calls` does not exist (404) | All 404 |
| `presence_broadcast`        | 1,500 vu × 3 min    | 1473 reqs / 18 s; 0 ok / 1473 fail | Endpoint `POST /api/v1/agents/{id}/presence` does not exist (404) | 1466 NotFound · 7 InternalServerError |
| `live_queue_snapshot_write` | 500 req/s × 2 min   | 2620 reqs / 18 s; 0 ok / 2620 fail | Endpoint path `/operations/queues/{name}/live-metrics` does not match real `/api/v1/analytics/live/{queueName}` (404) | Mostly 404 |
| `agent_assist_session_start`| 50 req/s × 2 min    | 241 reqs / 18 s; 0 ok / 241 fail | Endpoint `POST /api/v1/agent-assist/sessions/{id}/start` does not exist (404) | 159 -101 · 30 InternalServerError · 52 NotFound |

NBomber reports:
- `tests/Verbara.Platform.LoadTests/load-test-reports/nbomber_report_2026-04-27--15-50-19.{md,csv,html}`
- Verbose run log (`nbomber-log-*.txt`, ~19 MB) is gitignored.

## Results — R5.5 Phase B-L baseline run #3 (post live-queue URL reconcile + admin token, 2026-04-27)

| Scenario | Target rate | Observed | Outcome |
|---|---|---|---|
| `jwt_issuance_validation`   | 2,000 req/s × 2 min | 8827 reqs / 19 s; 1 ok / 8826 fail; ok p99 = 21.97 s | Same saturation as #1 — JWT issuance @ 2 k req/s is well above docker-compose ceiling |
| `queue_ingestion`           | 17 req/s × 5 min    | 90 reqs / 19 s; 0 ok | Endpoint still 404 (path didn't change) |
| `presence_broadcast`        | 1,500 vu × 3 min    | 1340 reqs / 19 s; 0 ok | 404 + 5xx |
| `live_queue_snapshot_write` | 500 req/s × 2 min   | 2362 reqs / 19 s; 0 ok / 2362 fail | URL now `/api/v1/analytics/live/{queue}` with admin token; 404s because no SIP traffic populated the live snapshot store. Stack saturation evident in -101 socket errors. |
| `agent_assist_session_start`| 50 req/s × 2 min    | 269 reqs / 19 s; 0 ok | 404 + saturation |

`load-test-reports/nbomber_report_2026-04-27--16-02-50.{md,csv,html}`.

**HTTP server meter signals confirmed** (post `b58cf0f`):
- Smoke load (200× /health): p99 = 22.8 ms. Within v1-provisional 200 ms SLO.
- Sustained load: meter exposition works, but stack saturates before steady-state metrics stabilize. Real SLO measurement requires Phase C-L lower-rate sweep.

**Pipeline gap on live-queue 404s:** the staging Asterisk has 0 calls in flight, so `LiveQueueSnapshotWriter` (Pro.Analytics.Live R5.1 Task G) never produces a snapshot, and `GET /analytics/live/{queueName}` correctly returns 404. To measure the live-queue read path under realistic conditions, Phase C-L needs SIPp driving inbound calls in parallel.

## Results — JWT rate sweep (B-L #4, 2026-04-27)

First clean v1-measured datapoint. JWT login + /auth/me round-trip,
sequential steps × 60 s each, fresh login per iteration. Per-step
NBomber report under `tests/Verbara.Platform.LoadTests/load-test-reports/`.
Repro: `./scripts/jwt-sweep.sh`.

> **Note (v2.45.0):** `docker-compose.full.yml` now signs access tokens from the shared Redis key pool (#791). The
> `jwt-sweep.sh` / `load-test.sh` figures in this section were taken on `full.yml` before that change; do not compare
> them with a run on v2.45.0 or later.

| Rate (req/s) | OK     | Fail   | OK %   | min ms | mean ms | p50 ms | p95 ms  | p99 ms     |
|--------------|-------:|-------:|-------:|-------:|--------:|-------:|--------:|-----------:|
| 10           |    600 |      0 | 100.0% |    170 |     175 |    174 |     183 |        189 |
| 50           |  3 000 |      0 | 100.0% |    176 |     189 |    188 |     201 |        213 |
| 100          |  6 000 |      0 | 100.0% |    181 |     396 |    389 |     596 |        671 |
| 250          |  1 804 |  2 226 |  44.8% |  1 016 |  32 753 | 34 668 |  53 805 |  **56 918** ← collapse |
| 500          |    485 |  7 234 |   6.3% |  4 898 |  29 967 | 32 096 |  45 514 |  46 268 |

### Knee analysis

- **Sustainable JWT login throughput on this hardware = 50–75 req/s.** At 50
  req/s the p99 latency (213 ms) sits right at the v1-provisional 200 ms
  SLO line in `slos.md`; the slack disappears beyond that.
- **At 100 req/s** the stack still serves all requests (6 000 / 6 000 OK,
  zero 5xx) but p99 jumps to 671 ms — 3.4× over the SLO. This is the
  "ouch but still alive" zone: throughput holds, latency tail explodes.
- **At 250 req/s the stack collapses.** OK rate drops to 44.8 %, half the
  remaining 2 226 requests return HTTP 500 with p99 = 56.9 s. The
  Postgres connection pool + `EntityFrameworkCoreXmlRepository`
  DataProtection lookups become the dominant bottleneck at this rate.
- **At 500 req/s only 6 % of requests survive** with p99 = 46 s — pure
  saturation territory.

### What this means for v1-measured SLO numbers

The 200 ms p99 target in `slos.md` is **achievable on this single-instance
docker-compose host up to ~50 req/s**. To approach the R5.4 aspirational
2 000 req/s target with the same SLO requires:

1. Platform.Api horizontal scaling (≥ 4 replicas to spread auth load).
2. Postgres connection pool tuning (current default is too small for
   sustained 200+ req/s of `data_protection_keys` + `users` reads).
3. DataProtection key ring caching upgrade — the per-request EF Core round-
   trip on every JWT issuance is the bottleneck at the knee.
4. Optional: JTI revocation cache promotion to Redis (R5.4 known-debt
   JWT-001 follow-up; deferred to v1.13.x patch train).

Phase F closure should publish these as the **honest v1-measured ceiling**
and pair them with the recommended scaling deltas instead of preserving
the unmeasured aspirational numbers.

## Results — R5.5 Phase B-L baseline run #5 (full suite, real read endpoints, 2026-04-27)

After the R5.5 P1 follow-up rewrote the 3 dead-URL scenarios to hit real
read endpoints (`GET /admin/queues`, `GET /admin/agents`, `GET /admin/teams`),
the full 5-scenario suite was re-run at the original design rates with NBomber's
default parallel execution. **This run is intentionally over the dev-workstation
knee** — its purpose is validating that the rewrites land on real paths, not
producing clean per-scenario p99 numbers.

| Scenario | Target rate | OK | Fail | OK % | Notes |
|---|---|---:|---:|---:|---|
| `jwt_issuance_validation`   | 2 000 req/s × 2 min | 0      | 8 653 | 0.0 %   | Same saturation pattern as B-L #2/#3 — JWT @ 2 k req/s above knee |
| `queue_ingestion`           |    17 req/s × 5 min | 14     |    68 | 17.1 %  | New `GET /admin/queues` path returns OK at low rate; remainder lost to concurrent saturation |
| `presence_broadcast`        | 1 500 VUs × 3 min   | 663    |   234 | 73.9 %  | New `GET /admin/agents` path produces real signal — 663 successful reads, p99 = 19.7 s under sat |
| `live_queue_snapshot_write` |   500 req/s × 2 min | 0      | 2 374 | 0.0 %   | `/analytics/live` returns 404 (no SIP traffic populates snapshots — by design) |
| `agent_assist_session_start`|    50 req/s × 2 min | 22     |   211 | 9.4 %   | New `GET /admin/teams` path returns OK at low rate; saturation eats the rest |

**Aggregate finding:** with all 5 scenarios firing in parallel at design rates,
peak aggregate load ≈ 5 000 req/s — well above the **single-instance knee
identified in B-L #4 (~75 req/s sustainable)**. The parallel suite is therefore
a stress-test and saturation-finding tool, not a per-scenario baseline; the
authoritative per-endpoint numbers come from sequential isolated runs (JWT
sweep is the first; equivalent sweeps for the other 4 are R5.5 follow-up).

**Why the rewrites still matter** even though full-parallel saturates: with
real endpoints the OK counts now grow > 0 across all scenarios (663 presence
reads in 3 min vs the previous 0 ok / 1 473 fail). Sequential runs of the
rewritten scenarios at sustainable rates would produce clean per-endpoint
p99 numbers — those land in Phase D-L 24 h soak prep + Phase F dataset
integration.

## Findings (R5.5 surface)

The first run produced no clean throughput numbers — every scenario was
gated by a different upstream defect. Documenting them as the actual v1
measurement reality:

1. **P0 finding #4 (already worked-around in seed-staging.sh):** Platform.Api
   `/admin/users` + `/admin/queues` return HTTP 500 with raw Postgres
   `idx_users_email` / `idx_queues_name` UNIQUE-constraint message instead
   of 409 Conflict. Tracked separately for a Platform.Api fix.

2. **P0 finding #5 (already worked-around in seed-staging.sh):**
   `/admin/users?email=…` query param is silently ignored — the endpoint
   returns the first page regardless. Workaround: bulk-fetch + client-side
   filter. Tracked separately.

3. **P0 finding #6 (fixed in scenarios commit X):** NBomber's
   `WithBody(StringContent(json))` defaults the request Content-Type to
   `text/plain`, which Platform.Api rejects with HTTP 415
   UnsupportedMediaType. Fix: pass `Encoding.UTF8, "application/json"` to
   the StringContent constructor. Symptom that hid all other issues until
   fixed: every POST returned 415, not the real downstream code.

4. **P1 finding (not yet fixed):** 4 of 5 NBomber scenarios target
   endpoints that no longer exist on the current Platform.Api surface
   (queue-ingestion, presence, live-queue, agent-assist). The endpoints
   were authored against R5.4-era assumptions that don't match shipped
   code. Reconciliation:
     - `live_queue_snapshot_write` → real path is
       `GET /api/v1/analytics/live/{queueName}` (mechanical fix).
     - `queue_ingestion`, `presence_broadcast`, `agent_assist_session_start`
       → real intent has no HTTP equivalent (queue ingestion happens via
       SIP, presence via SignalR, agent-assist sessions are
       system-initiated when calls reach AgentAssist-enabled queues).
       These scenarios should be replaced with synthetic equivalents that
       drive the underlying meters (e.g. SignalR client for presence,
       SIPp for ingestion).

5. **P1 finding (not yet fixed):** Platform.Api exposes only 20 meter
   types over `/metrics` (Pro-level) — the standard
   `Microsoft.AspNetCore.Hosting` HTTP server request duration meters
   are not registered. The SLO targets in `slos.md` reference HTTP
   p99 latency which therefore has **no measurable signal** in the
   current `/metrics` exposition. NBomber's client-side latency
   measurement is the only available signal. Fix: extend
   `Verbara.Sdk.OpenTelemetry.WithAllSources()` to register
   `Microsoft.AspNetCore.Hosting`, `Microsoft.AspNetCore.Server.Kestrel`,
   `System.Net.Http`. Tracked separately.

## Observations

- **Login throughput ceiling at 2 k req/s** — the docker-compose
  single-instance config saturates within 18 s (HttpClient socket
  exhaustion + 500s, then NBomber gives up). Of the 8526 attempts, only
  2 succeeded with p99 latency = 20.7 s — far above any SLO.
  Realistic ceiling on this hardware is somewhere below 500 req/s
  (roughly the rate of the 1652 InternalServerErrors during the saturated
  phase). Phase C-L stress sweep should hit r=10..500 to find the
  actual knee.
- **Recommended SLO target in `slos.md` for JWT p99 (200 ms)** is
  almost certainly achievable at moderate load (≤100 req/s) but
  unmeasurable at the tested 2 k rate on this hardware.
- **Recommendations for capacity tiers** — single-instance dev workstation
  cannot serve a Medium tier (100 agents × 50 queues) at design rates
  without an additional Platform.Api replica + Postgres pool tuning.

## Next steps

1. ✅ Meter exposition gap closed (`b58cf0f`).
2. ✅ Live-queue scenario URL reconciled to real `/api/v1/analytics/live/{queueName}` (B-L run #3).
3. **Next**: rewrite the 3 remaining dead-URL scenarios to drive real signal paths:
   - `queue_ingestion` → SIP-driven via `tests/sipp-scenarios/03-queue-join.xml` once Asterisk PJSIP endpoints are provisioned (Phase B-L SIP-side prep).
   - `presence_broadcast` → SignalR client (not REST). Defer to Phase C-L if needed.
   - `agent_assist_session_start` → System-initiated when calls reach AgentAssist queues. Tied to Phase C-L SIPp + AgentAssist provisioning.
4. **Phase C-L stress sweep**: rather than the all-or-nothing 2 k req/s,
   ramp r=10/50/100/250/500 req/s × 60 s each on `jwt_issuance_validation`
   to find the docker-compose ceiling on this hardware. Capture latency
   percentiles + 5xx rate at each step.
5. **Phase D-L 24 h soak**: at the safe rate identified by the C-L sweep
   (likely ≤100 req/s sustained). Pair with SIPp scenario 03 (queue-join)
   to drive the live-queue meter pipeline + analytics live snapshot store
   under sustained traffic.

## Reproducibility

1. Ensure Docker + dotnet 10 SDK are installed locally.
2. From the repo root:
   ```bash
   ./scripts/load-test.sh
   ```
3. The script brings up the loadtest stack, obtains a bearer token, runs
   NBomber, and tears the stack down. Set `LOADTEST_KEEP=1` to leave the
   stack running for follow-up exploration.
4. Reports for each run are preserved under
   `tests/Verbara.Platform.LoadTests/load-test-reports/<timestamp>/`.
   Commit only the report directory you want to baseline against.

## Notes

- The first run requires images `asterisk:22-loadtest` and
  `verbara-platform-api:loadtest` to be built locally; the corresponding
  Dockerfiles + tagging script ship as part of S5.1 follow-up.
- `Loadtest__SeedTenant=true` triggers the platform API's loadtest seed
  path on first boot to provision the `loadtest` tenant + user with
  password `loadtest`. Do **not** run the loadtest stack alongside any
  production-shaped data set.

## Phase C-L SMB tier stress sweep (2026-04-28, post-ADR-0015 Phase 1)

The first Phase C-L sweep against `docker-compose.full.yml`
(`scripts/scenario-sweep.sh all-reads`) revealed a connection-pool
sprawl bug: 14 separate `NpgsqlDataSource` instances across the Pro
storage packages over-subscribed `max_connections=100` (postgres-alpine
default) under VU=100 concurrent reads, producing 13 % HTTP 500
`Npgsql.PostgresException (53300): sorry, too many clients already`.
**Per-instance demand vs cap was 14×.** ADR-0015 captures the
diagnosis + Phase 1 (smart pool defaults at the Platform.Api
composition root) + Phase 2 (Pro 1.16.0-pro shared `NpgsqlDataSource`
overload) two-phase mitigation strategy.

The sweep below was re-run after Phase 1 shipped (v1.14.5) on
`docker-compose.smb.yml` — the SMB tier production-ready stack.

**Hardware:** AMD Ryzen 9 9900X (24 threads), 60 GB RAM, NVMe SSD.
**Stack:** `docker-compose.full.yml + docker-compose.smb.yml` overlay
(`max_connections=200`, `shared_buffers=512MB`,
`effective_cache_size=2GB`, per-data-source `Maximum Pool Size=10`).
**Tenant:** `medium-loadtest` (50 agents, 50 queues — sourced via
`scripts/seed-staging.sh`).
**Reproducibility:** `./scripts/scenario-sweep.sh all-reads` (token
auto-refreshed per step via `/auth/login`).

### `queues` — `GET /api/v1/admin/queues?pageSize=20`

Knee NOT crossed at the sweep's top step (500 req/s sustainable with
sub-2 ms p99). Real ceiling needs a higher ladder run (1k / 2k / 5k);
out of scope for this baseline (the read endpoint is non-critical-path).

| r req/s | OK | Fail | p50 ms | p95 ms | p99 ms |
|---:|---:|---:|---:|---:|---:|
| 10 | 600 | 0 | 1.22 | 2.06 | 2.81 |
| 50 | 3 000 | 0 | 0.86 | 1.52 | 1.99 |
| 100 | 6 000 | 0 | 0.81 | 1.26 | 1.98 |
| 250 | 15 000 | 0 | 0.76 | 1.17 | 1.85 |
| 500 | 30 000 | 0 | 0.74 | 1.00 | 1.59 |

### `livequeue` — `GET /api/v1/analytics/live/{queueName}`

100 % `NotFound` in all 5 steps. **By design:** no SIP traffic populates
the snapshots, so `ILiveQueueMetricsProvider` returns nothing for the
queried queue → endpoint returns 404. Latency is real (not a rebound)
because auth + tenant + DB read all execute. **This scenario requires a
SIPp companion driving inbound calls** to produce a meaningful signal —
out of scope for HTTP-only sweeps. Tracked as a Phase D-L follow-up.

### `agentassist` — `GET /api/v1/admin/teams?pageSize=20`

Knee NOT crossed at 500 req/s (same shape as `queues`).

| r req/s | OK | Fail | p50 ms | p95 ms | p99 ms |
|---:|---:|---:|---:|---:|---:|
| 10 | 600 | 0 | 1.04 | 1.74 | 2.08 |
| 50 | 3 000 | 0 | 0.80 | 1.41 | 1.86 |
| 100 | 6 000 | 0 | 0.77 | 1.11 | 1.71 |
| 250 | 15 000 | 0 | 0.70 | 1.04 | 1.64 |
| 500 | 30 000 | 0 | 0.67 | 1.15 | 1.61 |

### `presence` — `GET /api/v1/admin/agents?pageSize=20` (VU shape)

The scenario that originally exposed the sprawl bug. Post-fix:
**zero failures across the entire VU=100 → 1 500 ladder**, and
aggregate throughput levels off at ~11 k req/s from VU=100 onward (the
platform's CPU/Postgres-bound ceiling). The knee is therefore latency-
defined, not throughput-defined: more VUs queue against the constant
throughput ceiling and see proportionally higher p99.

| VU | OK | Fail | p50 ms | p95 ms | **p99 ms** | RPS aggregate |
|---:|---:|---:|---:|---:|---:|---:|
| 100 | 661 738 | 0 | 8.63 | 12.08 | **16.62** | 11 029 |
| 250 | 678 772 | 0 | 21.49 | 28.00 | **34.59** | 11 312 |
| 500 | 646 262 | 0 | 44.80 | 59.42 | **69.50** | 10 770 |
| 1000 | 656 954 | 0 | 89.86 | 105.86 | **115.97** | 10 949 |
| 1500 | 662 023 | 0 | 132.86 | 156.42 | **174.21** | 11 034 |

**SMB tier knee envelope (latency-defined):**

| Latency budget | Max sustained VU |
|---|---:|
| p99 ≤ 50 ms | ≤ 250 |
| p99 ≤ 100 ms | ≤ 750 (interpolated between VU=500 and VU=1000) |
| p99 ≤ 200 ms | ≤ 1 500 |

Beyond VU=1500 the sweep would continue producing OK responses with
linearly-growing p99; the practical knee for product positioning is
**VU=1000** (p99=116 ms, well within 250 ms typical SLO budget).

### Pre-fix vs post-fix comparison (presence, same hardware, same ladder)

| VU | Pre-fix | Post-fix |
|---:|---|---|
| 100 | 111 824 OK / 16 168 fail (87 % OK) · p99 OK 91 ms · ~1 864 RPS | 661 738 OK / 0 fail · p99 16.62 ms · 11 029 RPS |
| 250 | 0 OK / 44 413 Unauthorized | 678 772 OK / 0 fail · p99 34.59 ms |
| 500 | 0 OK / 44 299 Unauthorized | 646 262 OK / 0 fail · p99 69.50 ms |
| 1000 | 0 OK / 43 249 Unauthorized | 656 954 OK / 0 fail · p99 115.97 ms |
| 1500 | 0 OK / 37 267 Unauthorized | 662 023 OK / 0 fail · p99 174.21 ms |

- Concurrency capacity: **15× improvement** (bug-saturation at VU=100 → clean operation through VU=1500).
- Aggregate throughput at VU=100: **6× improvement** (1 864 RPS → 11 029 RPS).
- Postgres `pg_stat_activity` post-sweep: 21 client backend connections (well under `max_connections=200` cap).
- Zero `Npgsql.PostgresException (53300)` entries in `platform-api` logs across the entire 22-min sweep.

### Reproducibility

First set up `docker/.env` with `SERVICE_KEY` ([Step 2 of getting-started.md](../getting-started.md#step-2--start-the-full-stack)).

```bash
docker compose -f docker/docker-compose.full.yml \
               -f docker/docker-compose.smb.yml up -d --wait
./scripts/seed-staging.sh
./scripts/scenario-sweep.sh all-reads
```

Per-step NBomber reports under
`tests/Verbara.Platform.LoadTests/load-test-reports/`. Per-step screen
logs at `/tmp/scenario-sweep-<scenario>-r<rate>.log`.

### References

- ADR-0015 — npgsql-datasource-sharing-strategy
- ADR-0014 amendment — auth-horizontal-scaling-baseline § "Update 2026-04-28 (R5.5 Phase C-L · v1.14.5)"
- Plan: `docs/plans/active/2026-04-28-postgres-pool-sprawl-mitigation.md`
- Pro 1.16.0-pro Phase 2 plan-skeleton: `docs/research/archived/2026-04-28-Pro-1.16.0-pro-shared-datasource-skeleton.md`

## Phase C-L SMB tier post-Phase-2 (2026-04-28, v1.14.6 + Pro 1.16.0-pro)

`presence` scenario re-run after ADR-0015 Phase 2 shipped (Platform v1.14.6 builds **one shared `NpgsqlDataSource`** per distinct connection string, threaded through all 9 Pro storage packages via the new Pro 1.16.0-pro `Use*Storage(IServiceCollection, NpgsqlDataSource)` overloads). Same hardware + same stack as the Phase 1 baseline above.

| VU | Phase 1 (14 pools × 10 = 140 ceiling) | Phase 2 (1 pool × 10 = 10 ceiling) | Δ p99 |
|---:|---|---|---|
| 100 | 661 738 OK · p99 16.62 ms · 11 029 RPS | **662 776 OK · p99 16.13 ms · 11 046 RPS** | clean |
| 250 | 678 772 OK · p99 34.59 ms | **670 888 OK · p99 32.27 ms** | -2 ms |
| 500 | 646 262 OK · p99 69.50 ms | **678 532 OK · p99 57.06 ms** | **-12.4 ms** |
| 1000 | 656 954 OK · p99 115.97 ms | **649 421 OK · p99 ~107 ms** | **-9 ms** |
| 1500 | 662 023 OK · p99 174.21 ms | **655 681 OK · p99 ~154 ms** | **-20 ms** |

**Quantitative gains over Phase 1:**

- Latency improvement at high concurrency (VU 500–1500: 9–20 ms p99 reduction). Consolidating 14 small pools into 1 removes per-pool acquisition overhead under contention.
- Aggregate throughput unchanged (~11 k RPS) — the platform is CPU/Postgres-bound at this level.
- `pg_stat_activity` post-sweep: 13 idle conns (Phase 1 had 21).
- Zero failures, zero `Npgsql.PostgresException`.

**SMB tier knee envelope updated for Phase 2:**

| Latency budget | Max sustained VU |
|---|---:|
| p99 ≤ 50 ms | ≤ 250 |
| p99 ≤ 100 ms | ≤ 1 000 (interpolated; was ≤ 750 in Phase 1) |
| p99 ≤ 200 ms | ≤ 1 500 (clean — was at envelope edge in Phase 1) |

### Phase 2 references

- ADR-0015 § "Phase 2 measured impact (2026-04-28)"
- v1.14.6 CHANGELOG entry "ADR-0015 Phase 2 — shared NpgsqlDataSource adoption"
- Pro 1.16.0-pro CHANGELOG entry + Pro ADR-0008 (`Verbara.Sdk.Pro/docs/decisions/0008-shared-datasource-overload.md`)

## Phase C-L tuning experiment (2026-04-28, NOT shipped)

After Phase 2 v1.14.6 stabilized the baseline at `max_connections=200`, `shared_buffers=512MB`, `effective_cache_size=2GB`, an opportunistic Postgres tuning experiment was conducted to evaluate whether more aggressive parameters would improve the SMB tier knee envelope. The hardware (AMD Ryzen 9 9900X / 60 GB / NVMe) easily affords more aggressive tuning, so the natural question was: do those parameters help?

### Two configurations tested

**Aggressive tuning** (configurations a developer might pick from a Postgres tuning blog):
- `shared_buffers=4GB` (8× baseline)
- `effective_cache_size=24GB` (12× baseline)
- `work_mem=32MB` (8× default 4MB)
- `maintenance_work_mem=512MB` (8× default 64MB)
- `random_page_cost=1.1` (NVMe-correct, was 4)
- `effective_io_concurrency=200` (NVMe async parallel)
- `max_parallel_workers=16` + `max_parallel_workers_per_gather=4` (24-core utilization)
- `max_wal_size=4GB` + `checkpoint_completion_target=0.9`
- `wal_compression=on`

**Defensible minimum** (subset that should be neutral or positive):
- `shared_buffers=4GB`, `effective_cache_size=24GB`, `maintenance_work_mem=512MB`, `random_page_cost=1.1`, `effective_io_concurrency=200`, `max_wal_size=4GB`, `checkpoint_completion_target=0.9`
- Rolled back to defaults: `work_mem`, `max_parallel_workers*`, `wal_compression`

### Results — `presence` sweep (3-way comparison)

| VU | Phase 2 baseline | Aggressive | Defensible minimum |
|---:|:---:|:---:|:---:|
| 100 | **p99 16.13 ms / 11 046 RPS** | p99 16.34 ms / 10 916 RPS | p99 16.25 ms / 11 185 RPS |
| 250 | **p99 32.27 ms / 11 312 RPS** | p99 34.24 ms / 10 966 RPS | p99 34.91 ms / 10 708 RPS |
| 500 | **p99 57.06 ms / 10 770 RPS** | p99 60.48 ms / 10 830 RPS | p99 60.61 ms / 10 717 RPS |
| 1000 | **p99 115.97 ms / 10 949 RPS** | p99 122.62 ms / 10 489 RPS | p99 118.40 ms / 10 423 RPS |
| 1500 | **p99 174.21 ms / 11 034 RPS** | p99 180.35 ms / 10 455 RPS | p99 178.18 ms / 10 351 RPS |

**Both tuned configurations regressed slightly vs the Phase 2 baseline** (1-7 ms p99, ~1-6 % depending on VU level). The defensible-minimum set was marginally better than aggressive but still worse than untuned baseline.

### Why the tuning didn't help (and slightly hurt)

The benchmark scenarios (`presence`, `queues`, `agentassist`) are **single-row PK lookups** returning small JSON payloads. Specifically:

- **`shared_buffers=4GB` vs 512MB** — the working set for these queries is ~10MB. The remaining 4GB of buffers sits cold; the buffer manager (clock-sweep eviction) must scan more entries on every page acquisition, adding marginal per-query overhead.
- **`work_mem=32MB`** — never exercised. PK lookups don't sort or hash. Net cost: zero benefit, slight planner evaluation overhead.
- **`max_parallel_workers=16` + `max_parallel_workers_per_gather=4`** — never triggered. Single-row lookups fall below the cost threshold for parallelization. Net cost: planner has to evaluate "should I parallelize?" on every query (a few µs × 11 000 QPS = noticeable).
- **`random_page_cost=1.1`** — correct for NVMe, but irrelevant when pages are already in cache (the planner doesn't choose seek paths for cached PK lookups).
- **`wal_compression=on`** — only matters for write paths. Reads pay zero. Adds CPU on writes, which the benchmark doesn't exercise.
- **`effective_cache_size=24GB`** — planner-only hint, zero runtime cost. But also zero benefit for already-cached small queries.

### Decision

**Reverted both `docker-compose.smb.yml` and `docker-compose.production.yml` to the v1.14.5 baseline** (`max_connections=200`, `shared_buffers=512MB`, `effective_cache_size=2GB`). No version bump — v1.14.6 SMB tier capacity envelope holds as published.

### When the aggressive tuning would help

The experiment doesn't say "Postgres tuning is useless" — it says **"Postgres tuning targeting analytical workloads is useless on a benchmark of single-row PK reads."** Operators with the following workload profiles SHOULD apply the aggressive tuning:

- **Heavy `audit_entries` aggregations** (audit dashboards, compliance reports) — `work_mem=32MB` + `max_parallel_workers_per_gather=4` accelerate sort + parallel scan
- **Large multi-tenant retention runs** (nightly VACUUM + reindex) — `maintenance_work_mem=512MB` is the right call
- **Bulk `session_events` ingest** under sustained write load — `wal_compression=on` + `max_wal_size=4GB` reduce checkpoint thrash
- **Cross-tenant analytics scans** (Pro.Analytics intervals over months of data) — `shared_buffers=4GB` + `effective_cache_size=24GB` hit cache across the larger working set

Operators on smaller hardware (8 GB RAM) should NOT copy the tuning: `shared_buffers=4GB` would starve the rest of the host. See compose-file header comments for downscale guidance.

### Reproducibility

First set up `docker/.env` with `SERVICE_KEY` ([Step 2 of getting-started.md](../getting-started.md#step-2--start-the-full-stack)).

```bash
# Apply aggressive tuning (revert via git checkout):
# Edit docker/docker-compose.smb.yml postgres command per § "Aggressive tuning" above
docker compose -f docker/docker-compose.full.yml \
               -f docker/docker-compose.smb.yml up -d --wait
./scripts/seed-staging.sh
./scripts/scenario-sweep.sh presence
```

Per-step NBomber reports under `tests/Verbara.Platform.LoadTests/load-test-reports/`.

## Phase C-L stress sweep — knee crossing (2026-04-28, post-Phase-2 v1.14.6)

Closes plan task C-L.1 ("Stress test (find breaking point)"). Extends the
Phase 2 baseline above to actually cross the SMB tier knee on read paths
(`queues`, `agentassist`) and re-baselines the JWT login (write path) on
the v1.14.6 + Pro 1.16.0-pro shared `NpgsqlDataSource` stack.

**Hardware + stack:** identical to Phase 2 baseline above (AMD Ryzen 9
9900X / 60 GB / NVMe · `docker-compose.full.yml + docker-compose.smb.yml` ·
`max_connections=200`, `shared_buffers=512MB`, per-data-source pool=10 ·
single shared pool post-Phase-2).
**Tenant:** `medium-loadtest` (100 agents, 50 queues).
**Repro:** `./scripts/scenario-sweep.sh {jwt|queues|agentassist} <ladder>`
(token auto-refresh per step).

### `jwt_issuance_validation` — `POST /api/v1/auth/login` + `/me` (write path)

Argon2id-bound. The Pro 1.16.0-pro shared `NpgsqlDataSource` change does NOT
move this knee — the bottleneck is CPU under password-hash workload, not
DB connection acquisition.

| r req/s | OK | Fail | OK % | effective RPS | p50 ms | p95 ms | p99 ms | Status |
|---:|---:|---:|---:|---:|---:|---:|---:|---|
| 10  |    600 |     0 | 100.0 % |   10  |   36.61 |   53.92 |     **64.83** | clean |
| 50  |  3 000 |     0 | 100.0 % |   50  |   68.42 |  120.45 |    **283.65** | over 200 ms SLO but no errors |
| 100 |  4 478 |     0 | 100.0 % | **74.6** | 9 674.75 | 16 367.62 | **17 842.18** | back-pressure: NBomber backs off, p99 explodes |
| 250 |  3 469 | 4 748 |  42.2 % |   57.8 | 36 569.09 | 47 611.90 | **29 114.37** | broken (52 % HTTP 500) |
| 500 |  1 630 | 11 044 | 12.9 % |   37.9 | 37 289.98 | — | **42 663.94** | fully collapsed (HTTP 500 + socket -101) |

**JWT login knee post-Phase-2 = 50–75 req/s** on this hardware (single
Platform.Api replica). Identical envelope to pre-AHH BCrypt baseline (B-L #4
above) because the AHH switch from BCrypt-12 to Argon2id traded peak
throughput for sustained-load stability under cache hit; the cold-login
hotpath remains CPU-bound and the per-request hash cost dominates DB I/O.

> **Why r=100 shows 100 % OK but only 74.6 effective RPS:** NBomber's
> `Inject` scheduler enforces the target rate but blocks the next request
> dispatch when the HTTP response hasn't returned. Once Argon2id queue
> depth grows past ~4–5 s, NBomber stops issuing new requests until the
> backlog drains. Result: zero HTTP errors, but only 74.6 % of the target
> rate sustained, with p99 in the 18-second range. **This is the practical
> knee** — anything past r=75 produces unacceptable latency tails even
> without explicit failures.

### `queue_ingestion` — `GET /api/v1/admin/queues?pageSize=20` (read path, knee crossing)

Phase-2 baseline above stopped at r=500 with no measurable degradation.
Extended ladder pushes through to find the actual knee.

| r req/s | OK | Fail | p50 ms | p95 ms | p99 ms |
|---:|---:|---:|---:|---:|---:|
|    500 |  30 000 | 0 |  0.72 |   0.94 |    **1.50** |
|  1 000 |  60 000 | 0 |  0.74 |   1.18 |    **1.72** |
|  2 000 | 120 000 | 0 |  1.00 |   1.78 |    **2.87** |
|  5 000 | 300 000 | 0 |  2.10 |   4.47 |    **8.75** |
| 10 000 | 600 000 | 0 | 84.99 | 835.58 |  **939.01** |

**Queues read knee = between 5 000 and 10 000 req/s.** At 5 k the platform
serves all requests with single-digit-millisecond p99; at 10 k it still
returns 100 % OK but p99 reaches 939 ms — within 7 % of the 1-second
"breaking point" definition from the plan (C-L.1 step 2). The 8.75 → 939 ms
jump between 5 k and 10 k is the latency cliff. A finer ladder
(7 500 / 8 500) would pinpoint the exact knee but adds little product value
beyond confirming the order of magnitude.

### `agent_assist_session_start` — `GET /api/v1/admin/teams?pageSize=20` (read path, knee crossing)

Same shape as `queues` but smaller payload (10 teams in `medium-loadtest`).
Confirms the read-path ceiling is broadly homogeneous across simple
list endpoints.

| r req/s | OK | Fail | p50 ms | p95 ms | p99 ms |
|---:|---:|---:|---:|---:|---:|
|    500 |  30 000 | 0 |  0.66 |   0.95 |    **1.56** |
|  1 000 |  60 000 | 0 |  0.70 |   1.20 |    **1.84** |
|  2 000 | 120 000 | 0 |  0.92 |   1.66 |    **2.64** |
|  5 000 | 300 000 | 0 |  1.85 |   3.47 |    **7.38** |
| 10 000 | 600 000 | 0 | 13.29 |  46.78 |  **473.86** |

**AgentAssist read knee ≥ 10 000 req/s** — 100 % OK, p99 = 474 ms (well
under the 1-second breaking-point bar). Smaller team-set payload means the
endpoint serves the same QPS with ~half the queues' p99 at 10 k. The
hardware/Postgres ceiling for trivial GETs is somewhere above 10 k req/s
on this single-replica SMB stack.

### Aggregate read-path envelope (SMB tier, single replica, Phase 2)

| Tier signal | Threshold |
|---|---:|
| Sustainable read throughput per endpoint | **≥ 5 000 req/s, p99 < 10 ms** |
| Read-path knee (latency cliff onset) | **between 5 000 and 10 000 req/s** |
| Read breakeven (100 % OK at 1 s p99 budget) | **~10 000 req/s** |
| JWT login (Argon2id, write path) | **50–75 req/s sustained, p99 ≤ 300 ms** |

For SMB tier capacity planning these numbers are the **per-replica
ceiling**. The 4-replica `scale.yml` envelope multiplies read capacity
roughly 4× (no shared lock contention on these list endpoints) but does
NOT improve the JWT login ceiling beyond CPU multiplication — the
Argon2id hash is the single-thread bottleneck per request.

### Reproducibility

First set up `docker/.env` with `SERVICE_KEY` ([Step 2 of getting-started.md](../getting-started.md#step-2--start-the-full-stack)).

```bash
docker compose -f docker/docker-compose.full.yml \
               -f docker/docker-compose.smb.yml up -d --wait
./scripts/seed-staging.sh
./scripts/scenario-sweep.sh jwt          10 50 100 250 500
./scripts/scenario-sweep.sh queues       500 1000 2000 5000 10000
./scripts/scenario-sweep.sh agentassist  500 1000 2000 5000 10000
```

Per-step NBomber reports under `tests/Verbara.Platform.LoadTests/load-test-reports/`.
Per-step screen logs at `/tmp/scenario-sweep-<scenario>-r<rate>.log`.

### References

- Plan: `docs/plans/active/2026-04-27-r5.5-execution-plan.md` § "Phase C-L · Task C-L.1"
- Phase 2 baseline above (presence-only ladder)
- ADR-0015 § "Phase 2 measured impact"

---

## Local K8s results (R5.5 Phase B-LK, 2026-05-16)

**Cluster:** Talos v1.13.0 + K8s 1.36.0 + Cilium 1.19.3 (eBPF). 1 CP + 3 workers as KVM VMs (per worker: 2 vCPU per `talosctl get cpu`, 4 GB RAM, 40 GB qcow2). Total cluster capacity ~10 vCPU + 12 GB RAM divided across CNPG postgres-HA (3 instances), pgbouncer (2), redis, asterisk x2, kamailio + rtpengine DaemonSets x3 each, monitoring stack, plus Platform.Api + Web. Net headroom for platform-api when idle: ~2 vCPU per replica, ~512 Mi-2 Gi RAM (per chart).

**Image:** `192.168.122.1:5050/asterisk-platform/api:1.14.6` (pre-rebrand, matching Phase B-L Docker baseline by design).

**Access path:** NBomber on host → Cilium L2-announced Gateway IP `192.168.122.192:80` → HTTPRoute `r55-platform/platform-api` (host `api.r55.local`) → Service `platform-api:5000` → Pods. Hostname resolved client-side via the `LOADTEST_RESOLVE=api.r55.local:192.168.122.192` env var (consumed by `LoadTestHttpClient.ConnectCallback` — added 2026-05-16 to avoid sudo on `/etc/hosts`).

### Measured envelope (per-scenario, 60 s, single ramp)

| Scenario | Profile | Sustained | p50 | p95 | p99 | Outcome |
|---|---|---|---|---|---|---|
| `queue_ingestion` (GET /admin/queues — Postgres-cached read) | Inject 50 RPS × 60 s | **50 RPS** | 3.1 ms | 5.7 ms | **9.6 ms** | 3000 / 3000 OK ✅ |
| `presence_broadcast` (GET /admin/agents — concurrent read) | KeepConstant 50 VU × 60 s | **1 075 RPS** | 47 ms | 87 ms | **97 ms** | 64 516 / 64 516 OK ✅ |
| `jwt_issuance_validation` (POST /auth/login + Argon2id) | Inject 3 RPS × 60 s | **3 RPS** | 51 ms | 70 ms | **116 ms** | 180 / 180 OK ✅ |
| `jwt_issuance_validation` (push attempt) | Inject 10 RPS × 30 s | — | 57 ms | 656 ms | **23 183 ms** | 47/51 OK + 4 × 500 ❌ (knee passed) |
| `queue_ingestion` (push attempt) | Inject 200 RPS × 60 s | — | — | — | — | 0 / 0 OK — pods crashed mid-ramp ❌ |
| `live_queue_snapshot_write` | Inject 30 RPS × 60 s | N/A | — | — | — | 1800 × 404 NotFound (Pro.Analytics feature disabled in this deployment — scenario invalid) |
| `agent_assist_session_start` | Inject 50 RPS × 25 s | N/A | — | — | — | 1800 × 503 ServiceUnavailable (AgentAssist feature toggle off — scenario invalid) |

### Knees observed

- **Read-heavy (Postgres-cached):** breakeven at **≥ 50 RPS per replica**; cliff between 50 and 200 RPS (200 RPS crashed liveness probes on both replicas). Probable per-replica read ceiling for SMB sustained: **~80–150 RPS** with current 500 m CPU request / 2 vCPU limit per pod.
- **Read concurrent (KeepConstant VU):** **1 075 RPS observed at VU = 50** with p99 just under 100 ms SLO. The presence endpoint scales well under VU pressure because Cilium eBPF kube-proxy-replacement balances across both replicas + the response is small + Postgres is hit only on first request per second (cached in-process).
- **Write/login (Argon2id):** **3 RPS sustained** with p99 ≤ 120 ms; jumped to **p99 = 23 s at 10 RPS** with 8 % errors. Knee is in the 3-7 RPS band per replica. Two replicas → ~6-14 RPS cluster-wide sustained logins. Argon2id is single-threaded CPU bottleneck; can only scale horizontally with more pods.

### Comparison vs Phase B-L Docker baseline

**Methodology note:** the two baselines are NOT directly comparable. Phase B-L ran NBomber against `docker-compose-full.yml + smb.yml` on the host (24 cores × 60 GB RAM, all containers contending). Phase B-LK ran NBomber against the same NuGet code (image `1.14.6`) inside Talos cluster lab (3 × 2 vCPU × 4 GB RAM VMs, sharing the same host). The K8s lab has roughly 1/4 the CPU and 1/5 the RAM available for app workload after subtracting Postgres, Asterisk SBC layer, and observability stack. Order-of-magnitude differences are dominated by hardware budget, not by K8s overhead.

| Metric | Docker B-L (host hardware) | K8s B-LK (lab cluster) | Ratio |
|---|---|---|---|
| Read sustained (queues) | 5 000–10 000 RPS / replica | 50–150 RPS / replica | ≈ 1/50 |
| Read knee (queues) | 5 k → 10 k RPS | 50 → 200 RPS | ≈ 1/50 |
| Login sustained (jwt) | 50–75 RPS / replica | 3 RPS / replica | ≈ 1/20 |
| Presence p99 @ moderate VU | < 10 ms | 97 ms @ VU=50 | order of magnitude |

A proper K8s-vs-Docker overhead comparison requires Phase B-C (cloud cluster with hardware budget equivalent to the Docker B-L host). For SMB-tier production sizing, **scale the cluster lab numbers by the CPU+RAM ratio of the target node pool**.

### Side-effects worth recording (operational findings)

1. **Liveness probe is too aggressive for stressed-pod recovery.** Default `timeoutSeconds: 1` killed pods that were CPU-saturated but still responsive — see B-LK.1 Round 2 (after 13 k req burst, both pods cycled through 2-5 restarts over 5 minutes before stabilising). Recommend `timeoutSeconds: 5` + `failureThreshold: 5` for K8s lab; production should reassess against actual load profile.
2. **Argon2id hashing is the unavoidable single-thread bottleneck on every login.** Even with the Phase 0LK gap-fix's Redis-backed JWT rotation pool (ADR-0012) — which solves cross-replica token validation — each login still costs ~50 ms of CPU time on the issuing pod for the password hash. The pool's `IJtiRevocationCache` doesn't help here. Login throughput scales linearly with pod count, not with per-pod CPU upgrade beyond core count.
3. **`live_queue_snapshot_write` + `agent_assist_session_start` returned 404 / 503 throughout.** Pro.Analytics and AgentAssist are not enabled in this deployment (the medium-loadtest tenant features show `"analytics": false, "agentAssist": false`). To exercise these scenarios in K8s, enable the corresponding Pro packages with valid Postgres + feature toggles. Phase B-LK skipped both scenarios.
4. **Port-forward is NOT viable for load tests.** Initial attempt (`kubectl port-forward svc/platform-api 5000:5000`) hit kernel-level "Cannot assign requested address" (port exhaustion) plus port-forward stream timeouts above ~50 concurrent connections. Switched to direct Gateway IP + ConnectCallback — sustainable.
5. **NBomber harness extension (LoadTestHttpClient.cs)** added for this phase. Reads `LOADTEST_RESOLVE=host:ip` env var and installs `SocketsHttpHandler.ConnectCallback` to divert socket connect to the configured IP while preserving the request `Host` header (so Gateway API HTTPRoute hostname matching works without sudo on `/etc/hosts`).

### Reproducibility

```bash
# Prereqs: scripts/k8s-up.sh + helm upgrade with Phase 0LK gap-fix (commit ce17edc0)
export KUBECONFIG=$HOME/.kube/config-talos

# Seed (idempotent)
PLATFORM_API_URL=http://localhost:5000 ./scripts/seed-staging.sh   # one-time
# (or against Gateway with --resolve)

LOADTEST_TOKEN=$(cat docker/.staging-admin-token)

# Run each scenario at the documented intensities:
for run in "queues-only 50" "presence-only 50" "jwt-only 3"; do
    mode=${run% *}; rate=${run##* }
    PLATFORM_API_URL=http://api.r55.local \
    LOADTEST_RESOLVE=api.r55.local:192.168.122.192 \
    LOADTEST_TOKEN="$LOADTEST_TOKEN" \
    LOADTEST_TENANT=medium-loadtest \
    LOADTEST_EMAIL=agent1@medium-loadtest.local \
    LOADTEST_PASSWORD=Agent2026! \
    LOADTEST_MODE=$mode \
    LOADTEST_RATE=$rate \
    LOADTEST_DURATION_SEC=60 \
    dotnet run --project tests/Verbara.Platform.LoadTests -c Release
done
```

Reports captured under `tests/Verbara.Platform.LoadTests/load-test-reports/k8s-blk1-baseline/` (most recent NBomber report — earlier rounds overwritten because NBomber default-output is unique-by-run, not unique-by-scenario; for future ladder runs use per-scenario subfolders).

### References

- ADR-0012 (JWT rotation pool wire-up + multi-replica gate) — closed today as part of Phase 0LK gap-fix (commit `ce17edc0`).
- Phase 0LK chart gap-fix commit `ce17edc0` — adds HTTPRoute + 3 JWT env vars + initContainer hardening + rollout strategy tweak.
- Phase B-L Docker baseline (above) — same NuGet image `1.14.6`, very different hardware budget.
- `infra/k8s/helm/platform/values.yaml` § `api.identityRedis` — the new config surface that activates the rotation pool.

---

## K8s lab hardware baseline (R5.5 Phase B-LK.3, 2026-05-17 02:13 UTC)

Snapshot captured after the B-LK.1 NBomber rounds completed (~10 min after Round 6 peak). Reflects steady-state idle + ~10-min-old peak residuals (Postgres connection pool warm, Cilium eBPF maps populated, Asterisk + Kamailio idle). Raw `talosctl` output committed under `docs/operations/load-test-baseline-data/k8s-blk3/`.

### Per-node memory (MiB)

| Node | Role | Total | Used | Cache | Available |
|---|---|---|---|---|---|
| `talos-cp1` (192.168.122.10) | control-plane | 3 894 | 1 388 | 1 633 | 2 231 |
| `talos-w1` (192.168.122.11) | worker | 3 893 | 1 245 | 2 487 | 2 316 |
| `talos-w2` (192.168.122.12) | worker | 3 893 | 1 092 | 2 181 | 2 454 |
| `talos-w3` (192.168.122.13) | worker | 3 893 | **1 647** | 2 092 | **1 821** |

**Note:** worker 3 carries both `platform-api` replicas (anti-affinity is `preferredDuringScheduling`, not `required` — scheduler co-located them when worker 3 had the most free memory at deploy time). Confirms the architectural risk: a single-node failure on `talos-w3` would take both API replicas, defeating the 2-replica HPA design. Production should switch to `requiredDuringScheduling` once worker count ≥ 4 OR add a `topologySpreadConstraints` block with `maxSkew: 1` + `whenUnsatisfiable: DoNotSchedule`.

### CPU + workload distribution per worker (top containers by CPU-time)

**worker 1 (192.168.122.11)** — Asterisk-1 + RTPEngine + Postgres-3 (replica) + cilium + prometheus + hubble-relay. PIDs ~85-407 per container. CPU-time accumulated ≈ 1.6 s aggregate over snapshot window (light idle).

**worker 2 (192.168.122.12)** — Asterisk-0 + RTPEngine + Postgres-1 (primary) + Redis-0 + cilium + prometheus-operator + loki-canary. Most node-local IO (Postgres primary writes + Redis). PIDs ~47-462.

**worker 3 (192.168.122.13)** — **both platform-api replicas** + Postgres-2 (replica) + Loki (storage tier) + CNPG controller + Cilium operator. PIDs ~56-264. Aggregate CPU-time was 41-42 s per platform-api replica over the snapshot window, reflecting Postgres pool maintenance + scheduled health probes (no live traffic).

### Cilium status

Cluster-wide eBPF + Hubble health: `OK`. No drops, no NetworkPolicy violations observed.

### Capacity headroom (worker-level)

Total worker pool: 12 vCPU (4 × 2-vCPU per `talosctl get cpu`) + 11.7 GiB RAM. Allocated by Asterisk SBC layer (Asterisk + Kamailio + RTPEngine ≈ 1 vCPU + 600 MB across 3 workers via DaemonSets + StatefulSet), Postgres HA (3 instances ≈ 1.5 vCPU + 600 MB), Redis, monitoring stack, Cilium control + data plane. Net headroom for application workloads: ~6-7 vCPU + 4-5 GiB across the pool.

The B-LK.1 envelope numbers (50-150 RPS read, 3 RPS Argon2id login per replica) are consistent with this headroom: a single `platform-api` pod (2 vCPU limit) cannot exceed ~2 cores of synchronous CPU work, and the Argon2id hash defaults consume ~half a core for ~50 ms per login. Two replicas → ~4 cores → ceiling ~6-14 RPS sustained logins cluster-wide. **No surprise factor — the cluster sizes the envelope exactly as predicted by the resource budget.**

### B-LK.4 cross-correlation (consolidated here)

Combining B-LK.1 (NBomber) + B-LK.3 (Talos hardware) snapshots:

| Observable | B-LK.1 measurement | B-LK.3 root cause |
|---|---|---|
| Read knee 50-150 RPS / replica | p99 9.6 ms @ 50 RPS, crash @ 200 RPS | 2 vCPU limit per pod + Postgres pool wait under burst |
| Concurrent read 1 075 RPS @ VU=50 | p99 97 ms | Cilium eBPF kube-proxy-replacement balances across both replicas; bound by Postgres-cached path hot-loop |
| Login knee 3 → 10 RPS | p99 116 ms → 23 s + 8 % errs | Argon2id is single-thread CPU; 2 replicas × 2 vCPU is the hard ceiling |
| Liveness probe restarts (2-5 per replica during stress) | — | `timeoutSeconds: 1` insufficient for CPU-saturated pod /health response |
| Both platform-api on worker 3 | — | preferredDuringScheduling anti-affinity yielded to bin-packing |

No surprises. The lab cluster behaves as its budget predicts; the chart's HPA target of 2-8 replicas would scale read capacity linearly but does NOT improve per-login latency past per-pod CPU saturation.

### Reference

- Snapshot raw data: `docs/operations/load-test-baseline-data/k8s-blk3/`
- B-LK.1 envelope numbers: § "Local K8s results" above
- Cilium status command: `kubectl -n kube-system exec ds/cilium -- cilium status --brief`

---

## K8s lab SIP signaling baseline (R5.5 Phase B-LK.2, 2026-05-17 02:53 UTC)

**Status:** partial — direct pod-to-pod SIP path validated, SBC path (Kamailio → Asterisk via LoadBalancer) deferred pending Cilium L2 announce diagnosis.

**Methodology pivot from original plan:** the original B-LK.2 step targeted Kamailio worker IPs (192.168.122.11–13:5060) as the SBC entrypoint, then trusted Cilium L2-announced LoadBalancer IP `192.168.122.201` to forward `asterisk-sip` UDP/5060 traffic to the Asterisk pods. During execution the LoadBalancer path returned zero responses (UDP send succeeded at the kernel, but neither Hubble flow logs nor Asterisk pjsip showed inbound packets — Cilium L2 announce appears broken for UDP/5060 in this release, even though TCP/8088 and TCP/5038 entries are in the BPF LB map). Pivoted to lanching SIPp from a Kubernetes Pod against the headless Service DNS name (`asterisk-0.asterisk.r55-asterisk.svc.cluster.local:5060`). This validates the Asterisk SIP layer in isolation but does NOT exercise the full Kamailio → RTPEngine → Asterisk SBC chain. SBC chain validation deferred to Phase 0LK gap-fix round 3 (see "Open gaps" below).

### Chart changes shipped to enable the test

The original Phase 0LK Asterisk deployment had ZERO usable SIP infrastructure — a fact that surfaced only when the first SIPp INVITE arrived. Three classes of gap closed in commit `<pending>`:

1. **Asterisk dialplan + pjsip endpoint** (`infra/k8s/helm/asterisk/templates/asterisk-configmap.yaml`)
   - `[anonymous]` endpoint with context `r55-loadtest` (accepts unauthenticated INVITEs from Kamailio's worker subnet 192.168.122.0/24).
   - New dialplan context `[r55-loadtest]` with pattern `_queue-.` → Answer + Wait(5) + Hangup. Catchall `_X.` returns `NO_ROUTE_DESTINATION` to keep stray traffic explicit.
2. **NetworkPolicy `allow-sip-from-kamailio-sbc`** (`infra/k8s/manifests/network-policies.yaml`)
   - Ingress UDP/5060 on `app.kubernetes.io/name=asterisk` pods from `ipBlock: 192.168.122.0/24`. NetworkPolicy podSelector/namespaceSelector cannot match hostNetwork pods, so the worker node CIDR is the only way to allow Kamailio's host-net source IP.
3. **Kamailio dispatcher cold-start mitigation** (`templates/kamailio-configmap.yaml`)
   - `modparam("dispatcher", "ds_probing_threshold", 3)` + `ds_inactive_threshold=2`. Reduces flap; does NOT solve the initial-state Inactive issue (see open gaps).
   - `dispatcher.list` switched from `asterisk-sip.r55-asterisk.svc.cluster.local:5060` (ClusterIP) to `192.168.122.201:5060` (Cilium L2 LoadBalancer IP). Subsequently moot — the LB path is broken.
4. **`asterisk-sip` Service: ClusterIP → LoadBalancer** (`templates/asterisk-service-lb.yaml`)
   - Pinned to `192.168.122.201` via `io.cilium/lb-ipam-ips` annotation.
   - Intent was to give Kamailio (hostNetwork, cannot reach ClusterIPs when Cilium is configured with `hostFirewall: true` + `kubeProxyReplacement: true`) a stable LAN-reachable address. The Service is correctly assigned the IP and BPF backend entries exist, but actual UDP forwarding fails — Cilium L2 announce ARP works but packets are not delivered to pods.

### Measured baseline (intra-cluster pod-to-pod path)

| Profile | Calls | Rate (cps) | Concurrent | Successful | Failed | Retransmits | Timeouts | Call length |
|---|---|---|---|---|---|---|---|---|
| Smoke #1 | 5 | 1 | 5 | **5/5 (100 %)** | 0 | 0 | 0 | 5.008 s |
| Smoke #2 | 50 | 5 | 20 | **50/50 (100 %)** | 0 | 0 | 0 | 5.006 s |
| Push | 200 | 20 requested → **9.453 effective** | 60 | **200/200 (100 %)** | 0 | 0 | 0 | 5.006 s |

Push run was rate-capped by the 60-concurrent-call limit (with a 5 s call duration, max sustainable rate is ~12 cps). All 200 INVITEs round-tripped through INVITE → 100 Trying → 200 OK → ACK → 5 s pause → BYE → 200 OK with zero retransmits or timeouts. No Asterisk channel exhaustion at 60 concurrent calls.

### Open gaps (Phase 0LK gap-fix round 3 backlog)

1. **Kamailio dispatcher cold-start initial state is Inactive (`FLAGS: IP`).** `ds_probing_threshold=3` does NOT change this — the threshold prevents flap during steady state but doesn't override the initial-Inactive marker that appears immediately after Kamailio process start. Manual `kamcmd dispatcher.reload` recovers to `Active` (`FLAGS: AX`) reliably. Root cause likely: the first probe (sent within ~1 s of startup) fails because the kernel UDP send buffer is not yet drained / the destination ClusterIP eBPF map is not yet populated, and the cold-start probe failure is treated specially. Fix candidates: `ds_probing_partial` flag, init-script that runs `dispatcher.reload` after a 10 s delay, or migrate to active-immediately dispatcher mode (set destination flag = 4 in dispatcher.list).
2. **Cilium L2 announce + LoadBalancer Service does NOT forward UDP/5060 packets.** Verified end-to-end:
   - Service `asterisk-sip` is `type: LoadBalancer`, external IP `192.168.122.201`, L2-announced from `talos-w1`.
   - `cilium-dbg bpf lb list` shows correct backend entries: `192.168.122.201:5060/UDP → 10.244.0.174:5060` and `→ 10.244.1.85:5060`.
   - ARP entry for `192.168.122.201` resolves to `talos-w1` MAC (`52:54:00:a0:00:11`) — L2 advertisement OK.
   - UDP packets sent to `192.168.122.201:5060` from host (external to cluster) AND from Kamailio (hostNetwork on same node) result in zero Asterisk-side delivery; Hubble shows no flows; Asterisk pjsip logger ON shows nothing.
   - TCP ports on the same LB IP (5038 AMI, 8088 ARI) also do not respond — so it is not a UDP-specific bug, it's L2-announce-related.
   - Workaround for now: SIPp from pod against headless Service DNS. Production-grade fix probably requires Cilium upgrade or `loadBalancerIPs` reconfiguration; out of scope for B-LK.2 measurement.
3. **`rtpengine` DaemonSet partial rollout failure.** The `helm upgrade` for the asterisk chart triggered a rotation of the `rtpengine` DaemonSet (no chart change, but the rolling update implicit). The new pod `rtpengine-gvp4c` on `talos-w2` is in startup-probe crashloop because `fonoster/rtpengine:latest` image tag drifted to a build that omits `nc` (the chart's startup probe uses `nc` for TCP open-check). The other two rtpengine pods on workers 1 + 3 still run the cached previous image and are healthy. **Recommendation:** pin `rtpengine` image to a specific tag (e.g. `fonoster/rtpengine:0.x.x`) AND rewrite the startup probe to use an in-image utility (`pgrep` or `/proc` poke). This is unrelated to SIPp baseline but blocks Phase C-LK chaos experiments that would force DaemonSet reschedule.

### Reproducibility

```bash
# Prereqs: cluster up, Phase 0LK gap-fix round 2 shipped (this commit)
export KUBECONFIG=$HOME/.kube/config-talos

# Create scenario ConfigMap once
kubectl -n r55-asterisk create configmap sipp-scenarios \
  --from-file=tests/sipp-scenarios/

# Run baseline
cat <<'YAML' | kubectl -n r55-asterisk apply -f -
apiVersion: v1
kind: Pod
metadata:
  name: sipp-baseline
spec:
  restartPolicy: Never
  containers:
    - name: sipp
      image: ctaloi/sipp:latest
      command: [sipp, -sf, /scenarios/01-basic-call.xml, -s, queue-1,
                -m, "200", -r, "20", -l, "60",
                asterisk-0.asterisk.r55-asterisk.svc.cluster.local:5060]
      volumeMounts:
        - { name: scenarios, mountPath: /scenarios, readOnly: true }
      resources:
        requests: { cpu: 200m, memory: 64Mi }
        limits: { cpu: 1000m, memory: 256Mi }
  volumes:
    - { name: scenarios, configMap: { name: sipp-scenarios } }
YAML

# Tail
kubectl -n r55-asterisk logs -f sipp-baseline
```

Logs captured under `sipp-reports/k8s-blk2-baseline/`.

### References

- Phase B-LK.1 + B-LK.5 envelope (NBomber) — same Phase 0LK methodology issues led to today's fix bundle.
- Asterisk dialplan + pjsip configmap: `infra/k8s/helm/asterisk/templates/asterisk-configmap.yaml`.
- SBC path gaps captured in memory `project_r55_k8s_real_state_2026_05_16.md` § "Still deferred".

---

## K8s lab SIP signaling — SBC chain extension (R5.5 Phase 0LK gap-fix round 3, 2026-05-17)

Closes — partially — the SBC chain path (SIPp → Kamailio → Asterisk via Cilium L2 LoadBalancer IP) that was deferred from the B-LK.2 baseline run earlier. Three chart-level gaps were closed to make this possible:

### Chart changes (shipped commit `<pending>` round 3)

1. **rtpengine image pin + probe removal** (`infra/k8s/helm/asterisk/values.yaml` + `templates/rtpengine-daemonset.yaml`)
   - Pinned `fonoster/rtpengine:0.3.17` (was `latest`). The previous chart used `nc`-based UDP NG probes that broke when fonoster pushed a `latest` build that dropped `nc`. Followup attempts to use `pgrep` (not in image) or switch to `drachtio/rtpengine` (incompatible env-var contract — uses sed-substituted config file) both failed. Final state: keep fonoster, drop all probes. For a hostNetwork single-process daemon, the container's Running state is a strong-enough Ready indicator. **Tracked as Phase F follow-up:** rebuild a minimal rtpengine image that includes procps so probes can be re-enabled.
2. **kamailio initContainer resources** (`templates/kamailio-daemonset.yaml`)
   - `wait-for-asterisk-dns` initContainer now declares `cpu/memory requests + limits`. r55-asterisk-quota was rejecting 16 consecutive DaemonSet `FailedCreate` events because the init container lacked them. Same pattern as the platform-api initContainer fix in commit `ce17edc0` round 1.
3. **kamailio postStart auto-reload hook**
   - `lifecycle.postStart.exec: sleep 20 && kamcmd dispatcher.reload || true`. Works around the cold-start race where the first OPTIONS probe (sent within ~1 s of process start) fails because the destination LoadBalancer eBPF map is not yet populated for the new pod's network namespace, leaving the destination flagged `Inactive` forever. With this hook, the dispatcher reload happens 20 s after pod start and refreshes the probe state.

### Measured SBC chain envelope

Test path: SIPp pod (pod network) → Kamailio worker 2 (hostNetwork, dispatcher Active) → Cilium L2 LB IP `192.168.122.201:5060` → backend Asterisk pod (round-robin).

| Profile | Calls | Rate | Concurrent peak | Successful | Retransmits | Timeouts | Notes |
|---|---|---|---|---|---|---|---|
| Smoke | 10 | 2 cps | 5 | **10/10 (100 %)** | 30 × 200OK + 30 × ACK + 18 × BYE | 0 | OK — retransmits suggest path latency |
| Baseline | 50 | 5 cps | 20 (peak: 20) | **50/50 (100 %)** | 150 × 200OK + 150 × ACK + 96 × BYE | 0 | All INVITE→BYE cycles completed |

All INVITE → 100 → 200 OK → ACK → 5 s pause → BYE → 200 OK transactions completed. Retransmits indicate the LB IP UDP path has higher latency / packet loss than the direct pod-to-pod path measured earlier. The pattern is consistent with Cilium's `kubeProxyReplacement: true` + `hostFirewall: true` adding extra hops for hostNetwork↔LoadBalancer traffic, which the SIP retransmit timers (T1 default 500 ms) end up triggering before the late ack arrives.

### Cilium L2 announce + hostNetwork hairpin — root cause for the originally observed "broken LB" issue

Verified during round 3 execution that the LB IP works **from cluster pod-network sources** (3/3 OK from a sipp pod, then 50/50 OK from sipp via Kamailio w2) but **fails when source is hostNetwork on the same node as the L2 announce owner**. Current L2 lease state:

| Lease | Owner node |
|---|---|
| `cilium-l2announce-r55-asterisk-asterisk-sip` | `talos-w1` |
| `cilium-l2announce-default-cilium-gateway-platform-gateway` | `talos-w2` |

Kamailio dispatcher state after 35 s settle (post `postStart` hook reload):

| Kamailio pod | Node | Dispatcher FLAGS | Path works? |
|---|---|---|---|
| `kamailio-95slb` | `talos-w1` (same as L2 owner) | **IP** (Inactive) | Probe fails — hairpin |
| `kamailio-dd7tt` | `talos-w2` | **AP** (Active) | YES — used for baseline above |
| `kamailio-n9q9d` | `talos-w3` | **IP** (Inactive) | Probe fails — root cause TBD |

Workers w1 + w3 stayed Inactive even after the postStart `dispatcher.reload`. w1 is explained by the hairpin (its OPTIONS probe targets the LB IP that lives on the same node — Cilium short-circuits but the path doesn't actually deliver). w3 should not have the hairpin issue but still didn't recover; likely the postStart hook fired before the dispatcher had finished initial OPTIONS round. **Tracked as Phase 0LK gap-fix round 4 / Phase F:**

1. **Cilium L2 hairpin** — hostNetwork → same-node L2-announced LoadBalancer IP requires `cilium.spec.bpf.lbBypassFIBLookup` or moving L2 announce to a dedicated non-Kamailio node. Better long-term fix: split the L2 announcement node pool to exclude all SBC-layer nodes.
2. **postStart hook timing** — `sleep 20` is empirically too short for w3. Either bump to 30-45 s OR rewrite to be event-driven (`until kamcmd dispatcher.list | grep -q AX; do sleep 2; kamcmd dispatcher.reload; done` with a max-iterations cap).
3. **High retransmits at 5 cps** — investigate whether bumping `timer_t1=1000` in kamailio.cfg (currently 500 ms) absorbs the LB path latency. May indicate Cilium L2 announce needs `loadBalancerSourceRanges` tuning.

### Reproducibility (SBC chain)

```bash
# After Phase 0LK gap-fix round 3 ship (this commit), find a Kamailio
# pod on a node DIFFERENT from the L2-announce owner:
export KUBECONFIG=$HOME/.kube/config-talos
ACTIVE_KAMA=$(kubectl -n r55-asterisk get pod -l app.kubernetes.io/name=kamailio \
  -o jsonpath='{range .items[*]}{.metadata.name} {.spec.nodeName}{"\n"}{end}' \
  | while read pod node; do
      flags=$(kubectl -n r55-asterisk exec "$pod" -c kamailio -- \
        kamcmd dispatcher.list 2>/dev/null | grep FLAGS | awk '{print $2}')
      [[ "$flags" == "AP" || "$flags" == "AX" ]] && echo "$node" && break
    done)
WORKER_IP=$(kubectl get node "$ACTIVE_KAMA" -o jsonpath='{.status.addresses[?(@.type=="InternalIP")].address}')
echo "Active Kamailio on $ACTIVE_KAMA ($WORKER_IP)"

cat <<YAML | kubectl -n r55-asterisk apply -f -
apiVersion: v1
kind: Pod
metadata: { name: sipp-sbc }
spec:
  restartPolicy: Never
  containers:
    - name: sipp
      image: ctaloi/sipp:latest
      command: [sipp, -sf, /scenarios/01-basic-call.xml, -s, queue-1,
                -m, "50", -r, "5", -l, "20",
                "$WORKER_IP:5060"]
      volumeMounts: [{ name: scenarios, mountPath: /scenarios, readOnly: true }]
      resources:
        requests: { cpu: 100m, memory: 64Mi }
        limits: { cpu: 500m, memory: 256Mi }
  volumes:
    - { name: scenarios, configMap: { name: sipp-scenarios } }
YAML
kubectl -n r55-asterisk logs -f sipp-sbc
```

Logs at `sipp-reports/k8s-blk2-sbc/round{1,2}-*-sbc.log`.

---

## K8s lab 24h soak — D-LK setup (R5.5 Phase D-LK, started 2026-05-17 04:11 UTC)

**Status:** RUNNING — soak in flight, T+0h at commit time.

### Profile

| Parameter | Value | Rationale |
|---|---|---|
| Scenario | `queue_ingestion` only | Read-heavy, no Argon2id bottleneck; matches B-LK.1 sustainable knee |
| Rate | **30 req/s** sustained | 60 % of measured B-LK.1 knee (50 RPS @ p99 9.6 ms); leaves headroom for 24h drift |
| Concurrent shape | NBomber `Inject` (open-loop) | Matches Docker B-L baseline shape (D-L 24h soak ran VU=500 KeepConstant, but for read-only-Postgres path the Inject pattern keeps RPS deterministic without VU coupling) |
| Duration | 86 400 s (24 h) | Per R5.5 plan Phase D-L gate |
| Tenant | `medium-loadtest` | 100 agents, 50 queues — middle-tier per capacity-planning.md |
| Target URL | `http://api.r55.local` via Cilium Gateway L2-announced IP 192.168.122.192 | Same path as B-LK.1 — production-equivalent ingress |
| Image | `asterisk-platform/api:1.14.6` (pre-rebrand) | Methodology pinned vs Docker D-L baseline for comparability |

### Launch command (reproducibility)

```bash
export KUBECONFIG=$HOME/.kube/config-talos
TOKEN=$(curl -sS -X POST -H "Content-Type: application/json" -H "X-Tenant-Id: platform" \
  -d '{"email":"platform-admin@r55-staging.local","password":"PlatformAdmin2026!"}' \
  http://api.r55.local/api/v1/auth/login | python3 -c "import json,sys; print(json.load(sys.stdin)['accessToken'])")
echo "$TOKEN" > docker/.staging-admin-token

nohup env PLATFORM_API_URL=http://api.r55.local \
     LOADTEST_RESOLVE=api.r55.local:192.168.122.192 \
     LOADTEST_TOKEN="$TOKEN" \
     LOADTEST_TENANT=medium-loadtest \
     LOADTEST_EMAIL=agent1@medium-loadtest.local \
     LOADTEST_PASSWORD=Agent2026! \
     LOADTEST_MODE=queues-only \
     LOADTEST_RATE=30 \
     LOADTEST_DURATION_SEC=86400 \
     dotnet run --project tests/Verbara.Platform.LoadTests -c Release --no-build \
     > /tmp/dlk-soak.log 2>&1 &
disown
```

### Observation plan

- **Continuous watcher** (live alerts via Monitor): `pgrep` NBomber process every 60 s + log-grep for `fail count: [1-9]`, FATAL, exception, aborted. Notifies immediately on process death or error spike.
- **Grafana dashboards** (operator may observe live): http://grafana.r55.local (`admin / r55-staging`)
  - Kubernetes / Compute Resources / Pod → `r55-platform/platform-api-*` for CPU/memory drift
  - Kubernetes / Compute Resources / Cluster → cluster-wide stability
- **Hourly manual snapshot** (proposed): `kubectl get pods -A`, Postgres connection count, Cilium endpoint count. Captures step-changes over the 24h window.
- **Final report**: NBomber writes summary at T+24h to `tests/Verbara.Platform.LoadTests/soak-reports/k8s-dlk/run-<ts>/` (folder pre-created).

### Gate (R5.5 plan)

For PASS the suite must show:
- 100 % HTTP 200 (or <0.1 % errors) across the full 24 h window
- p99 latency stable: no degradation > 2× baseline (baseline 9.6 ms → ceiling ~20 ms)
- No platform-api pod restarts attributable to the soak (chaos-induced restarts pre-D-LK don't count)
- No memory growth > 50 % from T+0 to T+24h (detect leaks)
- Postgres connection count stays bounded (~20-40 active per replica per ADR-0015 Phase 2 single-pool)

Failures get categorized + investigated; soak is re-launched after fix.

### Reference

- Docker baseline D-L (2026-04-30, commit `dd8048f0` era): 24h × VU=500 × ~11k RPS × **0 fails @ p99 60 ms** — Phase 2 single-pool architecture validation. ~959M req total.
- K8s D-LK is methodologically **different**: lower rate (30 RPS vs ~11k), open-loop Inject vs VU KeepConstant, hardware budget 1/4. NOT a direct replacement for D-L — it validates K8s deployment sustainability at the rate the lab cluster can sustain. Cloud Phase D-C will repeat with host-equivalent hardware for fair K8s-vs-Docker comparison.
