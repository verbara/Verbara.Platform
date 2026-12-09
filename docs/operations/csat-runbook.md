# Operations — CSAT Runner (customer-satisfaction capture)

**Shipped:** Platform `v2.18.0` (csat-runner, ADR-0020) · **Pro engine:** `Verbara.Sdk.Pro.CsatRunner` `2.9.0-pro` ·
**License gate:** `LicenseFeature.CsatRunner` (HTTP 402 when absent) ·
**Migration:** `016_SurveyCsatExtensions.sql` · **Scope:** webchat / email / sms, and voice since `v2.43.0` (keypad
rating after the agent hangs up; see [Voice prompt](#3-voice-prompt)).

## What this is

Verbara.Platform hosts Pro's CSAT orchestrator in-process and persists customer-satisfaction
responses as an additive extension of the existing Surveys domain (**not** a parallel table).
When a conversation from a **CSAT-enabled queue** ends, the orchestrator solicits a rating on the
configured channel; the customer's reply is captured, scored `1..5`, stored on `survey_responses`,
pushed to supervisors, and readable through the per-queue analytics endpoint.

Channels reach the customer differently:

| Channel | Solicit | Capture path |
|--|--|--|
| `webchat` | `csat_requested` system message in the live conversation | `POST /api/v1/csat/responses/webchat` (anonymous, session-token-verified) |
| `email` | dispatch email with a `Reply-To: csat@…` + signed token | `ImapInboundPoller` drains `csat@…`, parses the digit, forwards to `POST /api/v1/csat/responses/email` (internal `X-Service-Key`) |
| `sms` | dispatch SMS + write a `csat_pending_dispatches` row | `CsatSmsCorrelator` matches the inbound reply, forwards to `POST /api/v1/csat/responses/sms` (internal `X-Service-Key`) |
| `voice` | when the agent hangs up, Platform plays the recorded question `csat/rate` to the caller over ARI | the caller's first keypad digit `1`..`5` (see [Voice prompt](#3-voice-prompt)) |

Analytics: `GET /api/v1/analytics/csat/queues/{queueId}` (`SupervisorPlus`). Real-time: a
`CsatResponseRecordedEvent` fans out to the `supervisor:{tenantId}` SignalR group on the
`OnCsatResponseRecorded` client method.

> **License.** Every CSAT endpoint (capture + analytics) is gated on `LicenseFeature.CsatRunner`
> and the orchestrator self-gates at runtime. Without the feature, captures return **HTTP 402** +
> RFC 9457 ProblemDetails and no orchestration runs. This is expected on a tenant without the CSAT
> entitlement — it is not an error.

---

## 1. Enable CSAT per queue

CSAT is **off by default** — a queue whose `csat_enabled` is `false` is never solicited. Enabling
is a per-queue config change on `queue_configs` (4 CSAT columns added by migration 016):

| Column | `CsatConfig` property | Meaning |
|--|--|--|
| `csat_enabled` | `Enabled` | Master switch for the queue (default `false`). |
| `csat_channel` | `PreferredChannel` | Preferred capture channel — `voice` / `webchat` / `email` / `sms`; **leave null** to let the engine pick by conversation channel. `email` and `sms` apply when the contact has an address on that channel; `voice` and `webchat` only to a conversation of that channel. Otherwise the conversation is surveyed on its own channel. |
| `csat_prompt_id` | `PromptTemplateId` | Optional `csat_templates.template_id` for the prompt; null falls through the provider chain. |
| `csat_sampling_rate` | `SamplingRatePercent` | Percentage `0..100` of eligible conversations to solicit (CHECK-constrained). Null / 100 = every eligible conversation. |

Set these through the queue admin surface (the queue editor persists `CsatConfig`), or directly:

```sql
UPDATE queue_configs
SET csat_enabled       = true,
    csat_channel       = NULL,   -- engine picks by conversation channel (recommended)
    csat_prompt_id     = NULL,   -- fall through the template provider chain
    csat_sampling_rate = 25      -- solicit 25% of eligible conversations
WHERE tenant_id = :tenant
  AND queue_id  = :queue;
```

**Sampling.** Start low (`10`–`25`) on high-volume queues to avoid survey fatigue, then tune. `0`
disables solicitation without flipping `csat_enabled` off (useful to pause without losing config).

**Eligibility.** Conversations on webchat, email, SMS and voice are solicited. Email/SMS solicitation
requires the customer's address to be resolvable (from the conversation → contact); webchat needs a
live conversation to post the `csat_requested` system message into. A call is surveyed when the caller
is still on the line after the agent hangs up; it is not surveyed when the caller hangs up first, when
it was abandoned or transferred, when the sampling rate does not pick it, or when the agent's
connection fails during the call. With no active CSAT survey for the tenant, the caller is let go at
once.

---

## 2. Configure prompt templates

Per-tenant prompt copy lives in `csat_templates`, keyed `(tenant_id, template_id)`, one row per
`(channel, locale)`. Default templates (en-US / es-419 / pt-BR × email / sms / voice) are seeded on
tenant create; overriding is optional. The provider resolves a prompt through the fallback chain
**tenant-locale → tenant-default-locale → global-default-locale → global-default-en-US**, so a
missing locale/channel never fails — it degrades to a default.

Admin CRUD (all `AdminOnly`, all write a `csat`-category audit row):

| Verb | Route | Purpose |
|--|--|--|
| `GET` | `/api/v1/admin/csat/templates/` | List the tenant's templates. |
| `GET` | `/api/v1/admin/csat/templates/{id}` | Fetch one. |
| `PUT` | `/api/v1/admin/csat/templates/{id}` | Upsert (`channel`, `locale`, `subject`, `body`). |
| `DELETE` | `/api/v1/admin/csat/templates/{id}` | Delete (falls back to defaults). |
| `POST` | `/api/v1/admin/csat/templates/{id}/preview-voice` | Synthesizes the template `body` with the registered speech synthesizer and answers 200 with `audio/L16; rate=8000; channels=1` (signed 16-bit, 8 kHz, mono); 400 for a malformed id, 404 when the tenant has no such template. Platform registers only a silence synthesizer, so on a shipped build the answer is silence sized to the text (about 12 characters per second, at most 60 s); a real voice needs a speech provider registered in code. It never plays `csat/rate`, so it is **not** what a caller hears (see [Voice prompt](#3-voice-prompt)). |

Notes:
- `channel` must be one of `voice` / `email` / `sms` (CHECK-constrained). **Webchat uses i18n
  strings, not a per-tenant template** — there is no `webchat` template row.
- `subject` is nullable (SMS has no subject); `body` is required.
- Point a queue at a specific template with `queue_configs.csat_prompt_id = <template_id>`.
- Voice templates are not used for the call's audio: a caller hears the recording `csat/rate` of the
  Asterisk image (next section).

---

## 3. Voice prompt

**How it works.** When the agent hangs up on a call that is surveyed (see *Eligibility* above), Platform
plays the recording `sound:csat/rate` to the caller over ARI, with the language taken from the contact's
preferred language: `es-*` → `es`, `pt-*` → `pt`, anything else (including `en-US`, an unknown or no
language) → `en`. The first keypad digit `1`..`5` the caller presses, during or after the prompt, is the
rating. The call ends after the rating, after the digit window with no digit (Pro's
`Voice.DtmfCollectionTimeout`, 10 s by default, counted from the end of the prompt), or at once when the
playback fails. Voice templates (section 2) are not used for this audio.

### The shipped recordings

The Asterisk image of the Docker stacks (`docker/Dockerfile.asterisk`) ships one recording per language:

```text
/var/lib/asterisk/sounds/en/csat/rate.{sln16,ulaw,alaw}
/var/lib/asterisk/sounds/es/csat/rate.{sln16,ulaw,alaw}
/var/lib/asterisk/sounds/pt/csat/rate.{sln16,ulaw,alaw}
```

Asterisk picks the file whose format suits the caller's codec. The texts are in
`docker/gen-csat-prompts.sh`.

**Where the recordings come from.** They are synthesized when the image is built, by Piper
(`piper-tts` 1.9.0, GPL-3.0-or-later). Piper, its Python packages and the voice models run only in the
build stage `csat-prompts`, which is discarded; the image ships only the generated audio. The voices
are `en_US-joe-medium`, `es_ES-davefx-medium` (a Spain accent) and `pt_BR-cadu-medium`, from Hugging
Face `rhasspy/piper-voices` at commit `7e394cbe8861b97c4b4bccbae60f2ce57dcd916f`, checked by sha256
(`docker/csat-prompts.voices.sha256`). Their model cards say the training recordings are the
`OHF-Voice/voice-datasets` recordings under CC0, fine-tuned from the CC0 `rdh` base voice, and Piper's
`docs/COMMERCIAL_USE.md` (piper1-gpl, commit `190dc401`) lists all three as CC0 lineage. Nobody states
a licence for the trained voice weights themselves, and the Piper project takes no position on whether
a trained voice is a derivative work. What ships is audio generated from Platform's own prompt text. CC0
asks for no attribution; the dataset is named here as a courtesy. This note describes its sources and is
not legal advice. If the accent or the voice does not suit your callers, replace the recordings (below).

**Getting the recordings after an upgrade (Docker Compose).** The Asterisk base image keeps
`/var/lib/asterisk/sounds` in a volume, and Compose carries a container's unnamed volumes over to the
container that replaces it. So after a rebuild, a plain `up -d` keeps the **old** recordings. Rebuild
and recreate the container with fresh unnamed volumes:

```bash
docker compose -f docker/docker-compose.full.yml build asterisk
docker compose -f docker/docker-compose.full.yml up -d --renew-anon-volumes asterisk
```

`--renew-anon-volumes` also starts Asterisk's other unnamed volumes empty (logs, the spool outside the
named `recordings` volume, and a TLS certificate the entrypoint generated under `/var/lib/asterisk/keys`,
which it generates again). Use the same commands with your stack's compose file (`reference-smb`,
`demo`); only `docker-compose.full.yml` was checked.

**Which languages must exist.** `en` is the fallback. When a language has no `csat/rate`, Asterisk plays
the English recording and the rating is still stored. When no language has it, the playback fails and
the call ends at once with no rating.

### Replacing the recording with your own

Replace a language by mounting a directory that holds all three files over
`/var/lib/asterisk/sounds/<lang>/csat/`. Mount the **whole directory**, never a single file: Asterisk
picks among the formats present, so a replaced `rate.ulaw` next to the shipped `rate.alaw` and
`rate.sln16` would still play the shipped voice to an alaw or wideband caller. Languages you do not
replace keep the shipped voice.

1. Make the three files from your recording (`my-rate.wav`, any rate, ideally mono) with `sox`. These
   are the lines the image build uses; `gain -n -3` sets the peak to -3 dBFS, the level of the shipped
   prompts (whose RMS is about -20 to -22 dBFS):

   ```bash
   mkdir -p docker/csat-prompts/es
   d=docker/csat-prompts/es
   sox my-rate.wav -r 16000 -c 1 -b 16 -e signed-integer -t raw "$d/rate.sln16" gain -n -3   # 16 kHz, s16le, mono, raw
   sox my-rate.wav -r 8000 -c 1 -e u-law -t raw "$d/rate.ulaw" gain -n -3                     # 8 kHz, mono, raw
   sox my-rate.wav -r 8000 -c 1 -e a-law -t raw "$d/rate.alaw" gain -n -3                     # 8 kHz, mono, raw
   chmod 0755 "$d" && chmod 0644 "$d"/rate.*
   ```

   The files must be readable by the `asterisk` user inside the container (mode `0644` files in a
   `0755` directory are).

2. Add a Compose override next to the stack's file, for example `docker/docker-compose.csat-prompts.yml`:

   ```yaml
   services:
     asterisk:
       volumes:
         - ./csat-prompts/es:/var/lib/asterisk/sounds/es/csat:ro
   ```

3. Recreate the Asterisk container with the override (Platform's services need no restart and no
   setting; the Api reconnects to Asterisk on its own):

   ```bash
   docker compose -f docker/docker-compose.full.yml -f docker/docker-compose.csat-prompts.yml up -d asterisk
   ```

   Keep the override in every later `up` command. To go back to the shipped voice, run `up -d asterisk`
   without it. After changing the files, recreate the container again (`--force-recreate`); a change
   under a running container was not checked.

4. Check what Asterisk will play:

   ```bash
   docker compose -f docker/docker-compose.full.yml -f docker/docker-compose.csat-prompts.yml exec asterisk \
     asterisk -rx 'core show sound csat/rate'
   docker compose -f docker/docker-compose.full.yml -f docker/docker-compose.csat-prompts.yml exec asterisk \
     sha256sum /var/lib/asterisk/sounds/es/csat/rate.ulaw
   ```

   `core show sound` lists each language with `ulaw`, `alaw` and `slin16`; the sha256 inside the
   container equals that of your file.

**The Helm chart and your own Asterisk.** The chart's Asterisk runs the upstream `andrius/asterisk`
image, which has no `csat/rate`: without the files every voice survey ends at once with no rating. Put
the same three files per language at the same path (`/var/lib/asterisk/sounds/<lang>/csat/`), at least
for `en`, for example from a volume or your own image built on `docker/Dockerfile.asterisk`.

**What was measured.** Measured on a Docker Compose stack, with a ulaw caller: the directory mount plus a
recreate of the Asterisk container makes the caller hear the operator's recording and the rating is
stored; a missing language plays English; no recording at all ends the call with no rating; a plain
`up -d` after a rebuild keeps the old recordings and `--renew-anon-volumes` replaces them. Not measured,
inferred from Asterisk's documented format selection and file lookup: the `alaw` and `sln16` files (alaw
and wideband callers), the same path in the Helm chart or in your own Asterisk, a single-file mount, and a
change to the files under a running container.

---

## 4. Troubleshoot inbound Email (IMAP gap-fill)

The `ImapInboundPoller` (`IHostedService`) drains each configured `csat@…` mailbox on a
~30s `PeriodicTimer`, tracking the **last processed UID per mailbox** so a message is never
double-captured. `CsatReplyMailHandler` parses the rating and forwards it to the internal email
endpoint. Config binds the `Imap` section (`ImapPollerOptions`):

```jsonc
"Imap": {
  "Enabled": true,                 // false ⇒ poller is a no-op
  "PollInterval": "00:00:30",
  "TokenTtl": "7.00:00:00",        // reply-token TTL, must match Pro's dispatcher
  "TokenSigningSecret": "…",       // the Api's Csat:Email:TokenSigningSecret value (32+ bytes); read only while Enabled
  "AutoReplyEnabled": false,
  "Mailboxes": [
    { "TenantId": "…", "Host": "imap.example.com", "Port": 993, "UseTls": true,
      "Username": "csat@example.com", "Password": "…", "Folder": "INBOX" }
  ]
}
```

**The reply secret on the Api.** The Api signs the reply address of each survey email with
`Csat:Email:TokenSigningSecret` (`Csat__Email__TokenSigningSecret`), and the mail service checks each reply
with `Imap:TokenSigningSecret`. The two must hold the **same** value, at least 32 bytes of UTF-8
(`openssl rand -base64 32`). The Api reads the setting the first time a conversation would be surveyed by
email, not when it starts. While it is unset, empty or shorter than 32 bytes, the Api still starts, logs one
warning naming `Csat:Email:TokenSigningSecret`, and sends no survey email: a conversation that would be
surveyed by email is surveyed on its own channel instead (webchat, SMS, voice), and an email conversation with
no other channel gets no survey. No other setting stands in for it: not `Csat:WebChatTokenSecret`, not a
value derived from the licence path. Replacing the mail service's value stops every reply signed with the old
one from verifying, for up to `TokenTtl` (7 days).

Symptom → cause → fix:

| Symptom | Likely cause | Fix |
|--|--|--|
| No survey emails sent, and one warning naming `Csat:Email:TokenSigningSecret` | The Api's secret is unset, empty or shorter than 32 bytes | Set `Csat__Email__TokenSigningSecret` to the mail service's `Imap__TokenSigningSecret` value (32 bytes or more) and restart the Api. |
| No email captures at all | `Imap.Enabled = false`, or no `Mailboxes` configured | Enable + add a per-tenant mailbox. |
| Poller connects but nothing forwards (`TokenInvalid`) | The Api's `Csat:Email:TokenSigningSecret` and the mail service's `Imap:TokenSigningSecret` differ (token verify fails) | Set the **same** secret on both sides; check `TokenTtl` = 7 days. The `In-Reply-To` fallback does not rescue these replies today (#741). |
| Replies past 7 days ignored | Token expired (7-day TTL) | Expected — late replies are not captured. |
| Rating not found in a reply | Digit not in subject or first 200 chars of body (parser scans subject then first 200 body chars for `[1-5]`) | Ask customers to lead with the digit. |
| Duplicate captures after a restart | Last-UID tracking reset | UID dedup is per-mailbox in-memory; a cold start re-scans above the persisted dispatch window — the `csat_pending_dispatches` consume-once + rating idempotency bound the blast radius. |
| TLS handshake failures | `UseTls`/`Port` mismatch (993 = IMAPS) | `UseTls: true` + `Port: 993` for production; MailHog test brokers use `UseTls: false`. |

The mail service also tries to match a reply's `In-Reply-To` header against an open
`csat_pending_dispatches` row for the tenant, but that match cannot succeed today: the row's id is never the
sent message's `Message-Id` (#741). A reply whose token does not verify is lost.

---

## 5. Troubleshoot inbound SMS (correlator)

`CsatSmsCorrelator` runs **after** `SmsWebhookHandler`. On a bare `[1-5]` reply it looks up an open
dispatch and forwards the rating; on **any other body it returns false and the message falls through
to normal routing** — so a genuine customer message is never eaten by CSAT.

Lookup (the exact predicate):

```sql
SELECT … FROM csat_pending_dispatches
WHERE tenant_id = :tenant
  AND channel   = 'sms'
  AND correlator = :from_number       -- the sender's phone number
  AND consumed_at IS NULL
  AND sent_at > now() - interval '24 hours'
ORDER BY sent_at DESC;                 -- collision ⇒ most-recent wins
```

Symptom → cause → fix:

| Symptom | Likely cause | Fix |
|--|--|--|
| SMS rating not captured, message routed as normal | No open dispatch within the 24h window for that number | Confirm the dispatcher wrote a `csat_pending_dispatches` row at solicit time (`channel='sms'`, `correlator` = the destination phone in E.164). |
| Rating ignored though a dispatch exists | Reply not a **bare** `1..5` (extra text, or out of range) | Correlator only matches `^\s*[1-5]\s*$`; anything else falls through by design. |
| Wrong survey correlated | Multiple open dispatches to the same number | Most-recent `sent_at` wins; older opens are marked expired without capture. Reduce overlap by lowering `csat_sampling_rate` or the resolicit cadence. |
| Correlator errors on send | `csat_pending_dispatches` params bound without an explicit `NpgsqlDbType` on a nullable/timestamp column | The shipped path sets `NpgsqlDbType.Text`/`.TimestampTz` explicitly — a 42P08 here means a config/DDL drift; re-verify migration 016 applied. |

Number format matters: the `correlator` stored at dispatch and the inbound sender number must match
(normalize both to E.164).

---

## 6. Large-table migration — `CREATE INDEX CONCURRENTLY`

Migration 016 adds two **partial** indexes on `survey_responses`:

```sql
CREATE INDEX idx_survey_resp_queue_captured
    ON survey_responses (tenant_id, queue_name, captured_at DESC)
    WHERE channel IS NOT NULL;

CREATE INDEX idx_survey_resp_agent_captured
    ON survey_responses (tenant_id, agent_id, captured_at DESC)
    WHERE channel IS NOT NULL;
```

The migration runner wraps each file in a **transaction**, and `CREATE INDEX CONCURRENTLY` **cannot
run inside a transaction** — so the migration uses plain `CREATE INDEX`, which takes an
`ACCESS EXCLUSIVE`-blocking `SHARE` lock on `survey_responses` for the duration of the build. On a
small/fresh table this is instant. **On a large existing `survey_responses` (established tenants),
a plain `CREATE INDEX` blocks writes for the whole build** and can stall CSAT capture and survey
inserts.

**Guidance for large tables:** build the two indexes **out-of-band, concurrently, before or
independently of running migration 016** (the migration's `CREATE INDEX IF NOT EXISTS` then becomes
a no-op because the index already exists):

```sql
-- Run OUTSIDE any transaction (psql: not inside BEGIN; not in a transaction-wrapped tool).
-- CONCURRENTLY builds without blocking writes; it is slower and can leave an INVALID index if it fails.
CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_survey_resp_queue_captured
    ON survey_responses (tenant_id, queue_name, captured_at DESC)
    WHERE channel IS NOT NULL;

CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_survey_resp_agent_captured
    ON survey_responses (tenant_id, agent_id, captured_at DESC)
    WHERE channel IS NOT NULL;
```

Then apply migration 016 normally — the column adds are metadata-only (nullable `ADD COLUMN` in
Postgres 11+ does not rewrite the table) and the `CREATE INDEX IF NOT EXISTS` statements no-op.

If a `CONCURRENTLY` build is interrupted it can leave an **`INVALID`** index — check and repair:

```sql
SELECT indexrelid::regclass, indisvalid
FROM pg_index
WHERE NOT indisvalid;
-- If invalid:
DROP INDEX CONCURRENTLY idx_survey_resp_queue_captured;   -- then re-create CONCURRENTLY
```

The other new objects (`csat_pending_dispatches`, `csat_templates`, their indexes, the
`queue_configs` columns) are on new/small tables and need no special handling.

---

## Related

- **Migration:** `src/Verbara.Platform.Storage.Postgres/Migrations/016_SurveyCsatExtensions.sql`
- **Voice prompt:** `docker/Dockerfile.asterisk` (stage `csat-prompts`), `docker/gen-csat-prompts.sh`,
  `docker/csat-prompts.requirements.lock`, `docker/csat-prompts.voices.sha256`
- **Decision:** ADR-0020 (brownfield CSAT extension of the Surveys domain)
- **CHANGELOG:** `[2.18.0]` — full seam + endpoint inventory
- **Pro engine:** `Verbara.Sdk.Pro.CsatRunner` `2.9.0-pro` (orchestrator + the 5 seam contracts + `LicenseFeature.CsatRunner`)
