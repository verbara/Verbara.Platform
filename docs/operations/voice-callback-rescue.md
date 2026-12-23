# Operations — Voice callback rescue

**Scope:** inbound voice (Asterisk + `platform-api`) · **Decision:** Platform/ADR-0054 ·
**Migration:** `040_VoiceCallbackMaxRetries.sql` · **Settings:** two `tenant_auth_config` columns (SQL only) and the
host section `VoiceRescue`.

## What this is

When an agent's leg dies during an answered call (an abnormal hangup cause, or the agent is gone: no heartbeat, or
`Offline`), Platform calls the customer back and puts the answered call at the front of the queue the call came from.
The decision waits a grace after the drop (25 s by default), so a blip that heals itself, or a customer who calls
back on their own, needs no rescue.

A call that ended cleanly while the agent is still there is an ordinary wrap-up. The rescue clears its mark at the
first sweep after the grace and does nothing else.

## The policy

The rescue follows what the customer's phone did, not what Asterisk accepted:

| What the phone did | What the rescue does |
|--------------------|----------------------|
| answered (a voicemail included) | the call enters the origin queue at the front; the original is resolved; audit `conversation.callback.enqueued` |
| busy, no answer (30 s of ringing), congestion | audit `conversation.callback.failed`; the next call is scheduled, or the supervisor gets the original (`max_attempts`) |
| anything else (rejected, invalid or unreachable number) | audit `conversation.callback.failed`; the supervisor gets the original at once (`undialable`) |
| nothing heard by the attempt's deadline (about 1 min) | `no_outcome`: the supervisor gets the original; the attempt is counted |

- **At most 3 calls**: 1 + the tenant's retries (`voice_callback_max_retries`, default 2). Only busy, no answer and
  congestion are retried.
- **Spacing**: 1 minute before call 2 and 5 minutes before call 3 (`VoiceRescue:RetryDelays`). About 8 minutes from
  the drop to the third call's end with the defaults.
- **The customer is back**: before every call, the first one included, a customer who already has another open
  conversation, on any channel, cancels the rescue: no call, the original is resolved, audit
  `conversation.callback.cancelled`. A `Resolved` conversation of the customer does not count as open (every earlier
  rescue that reached the customer leaves one behind), and neither do `Closed` or `Abandoned` ones. A rescue
  conversation of another of the customer's dropped calls does count.
- **Local failures cost no attempt**: while the primary AMI connection is down, or Pro's originate circuit is open, or
  the trunk is unhealthy, nothing is counted and the call waits. A call that has not been sent 10 minutes after it fell
  due (`VoiceRescue:RescueWindow`) goes to the supervisor (`voice_unavailable`).
- **No trunk to dial** (no dialable trunk, no number or no origin queue): the supervisor gets the original at once
  (`no_trunk`, `no_number_or_queue`), with no attempt counted. A dial Asterisk refuses escalates `originate_failed`.

### Voicemail

A voicemail answers the call, so it counts as answered: the agent who takes the queued call hears the voicemail and
typifies it, and no retry follows. This is how Amazon Connect and Genesys Cloud count it. There is no
answering-machine detection. It is added (Asterisk `AMD()` in the rescue dial) when a tenant reports voicemail-handled
rescues as a problem, or when more than 10 % of the answered rescues of a real installation are voicemails.

## Who owns the original

While the rescue evaluates or works a dropped call, the original conversation stays in `WrapUp`:

- **The wrap-up timeout never closes it**: not while the rescue retries, not while it waits for the voice connection,
  and not once it is escalated. The rescue ends it (answered or cancelled: resolved), or a person does.
- **A close ends the rescue**: the agent's close (`POST /api/v1/conversations/{id}/close`, the console's close action)
  or the supervisor close (`POST /api/v1/supervisor/conversations/{id}/close`). Every later rescue step then does
  nothing; a call already ringing that the customer answers still reaches the queue.
- **Typification alone does not end it**: a typified original the rescue owns stays in `WrapUp` until the rescue or a
  close ends it.
- **The former agent is free once the rescue takes the drop**: from the first sweep after the grace that finds the drop
  worth a rescue, the original is no longer the agent's active work, so the agent's pause applies. During the grace
  it still counts, as every ordinary wrap-up does: a pause asked for during the call or during the grace is deferred
  until the wrap-up ends.

### Escalated originals

An escalated original (`callbackStuck`) stays in `WrapUp` and in the supervisor's stuck view
(`GET /api/v1/supervisor/conversations/stuck`) until a supervisor acts; nothing closes it on a timer. The supervisor
either:

- **re-arms it** with `POST /api/v1/supervisor/conversations/{id}/retry-callback`: the rescue starts over with a fresh
  attempt count and a fresh window, the first call a grace after the re-arm. A re-arm that races another re-arm or a
  close answers **409** and changes nothing;
- **closes it** with the supervisor close, or the agent closes it.

A voice `WrapUp` original cannot be reassigned (`POST /api/v1/supervisor/conversations/{id}/reassign` answers 400): use
the re-arm or the close.

## Tenant settings

Two columns of `tenant_auth_config`, per tenant. They are set by SQL only: no API or screen writes them, and the
auth-settings save leaves them as they are. The Api caches a tenant's row for 60 s, so a change applies within a
minute.

| Column | Default | Range | Meaning |
|--------|---------|-------|---------|
| `voice_callback_grace_seconds` | 25 | seconds | Seconds after the drop before the rescue decides. `0` switches the rescue off for the tenant. |
| `voice_callback_max_retries` | 2 | 0..2 | Calls after the first one, so 1 to 3 calls in all. A value outside 0..2 is refused by the database. |

```sql
-- the grace (0 switches the rescue off; 25 is the default)
INSERT INTO tenant_auth_config (tenant_id, voice_callback_grace_seconds) VALUES ('<tenant_id>', 25)
ON CONFLICT (tenant_id) DO UPDATE SET voice_callback_grace_seconds = EXCLUDED.voice_callback_grace_seconds;

-- the retries (0, 1 or 2; 2 is the default)
INSERT INTO tenant_auth_config (tenant_id, voice_callback_max_retries) VALUES ('<tenant_id>', 1)
ON CONFLICT (tenant_id) DO UPDATE SET voice_callback_max_retries = EXCLUDED.voice_callback_max_retries;

-- read both
SELECT tenant_id, voice_callback_grace_seconds, voice_callback_max_retries FROM tenant_auth_config
WHERE tenant_id = '<tenant_id>';
```

### Collection tenants

A tenant that makes collection calls sets `voice_callback_max_retries` to `0` or `1`. Under US Regulation F a call
that rings unanswered or reaches voicemail counts toward the seven-calls-in-seven-days presumption; a busy signal
does not. This is not legal advice: check the rules of the tenant's own market.

### Switching the rescue off

Set `voice_callback_grace_seconds` to `0` for the tenant (first statement above). The rescue then clears the mark of
every drop and calls nobody; the dropped call is an ordinary wrap-up. Set it back to `25` to switch the rescue on.

## Host options (`VoiceRescue`)

One section for the whole Api, validated at start-up: an out-of-range or unparsable value stops the Api with a line
naming the key.

| Key | Default | Range | Meaning |
|-----|---------|-------|---------|
| `VoiceRescue:RetryDelays:0`, `VoiceRescue:RetryDelays:1` | `00:01:00`, `00:05:00` | 30 s to 30 min each, exactly two | The wait before call 2 and before call 3. |
| `VoiceRescue:OutcomeMargin` | `00:00:30` | 1 s to 5 min | Added to the 2 s action timeout and the 30 s ring to give an attempt's deadline. |
| `VoiceRescue:RescueWindow` | `00:10:00` | 1 min to 2 h | How long past its due time a call that cannot be sent waits before `voice_unavailable`. |
| `VoiceRescue:HangupCauseWait` | `00:00:02` | 1 s to 10 s | How long a failed dial waits for the dialed leg's hangup cause. |
| `VoiceRescue:RowSettle` | `00:00:05` | 1 s to 30 s | The delay before a failed call's rescue conversation is removed a second time. |

**Write every duration as `hh:mm:ss`.** A bare number is read as days: `VoiceRescue__OutcomeMargin=2` means 2 days and
the Api refuses to start; 2 seconds is `00:00:02`. As environment variables:

```bash
VoiceRescue__RetryDelays__0=00:02:00
VoiceRescue__RetryDelays__1=00:10:00
VoiceRescue__RescueWindow=00:15:00
```

The two retry delays go together: setting one replaces both defaults, and a single delay is refused, so set both.

## Audit

| Action | Severity | When |
|--------|----------|------|
| `conversation.callback.enqueued` | info | the customer answered and the call was queued |
| `conversation.callback.failed` | warning | one call failed: `attempt`, `outcome_class`, `reason` and, when read, `cause` (the dialed leg's Q.850 cause) |
| `conversation.callback.cancelled` | info | the customer was back in another open conversation |
| `conversation.callback.escalated` | warning | the supervisor got the original: `reason` is `max_attempts`, `undialable`, `no_trunk`, `no_number_or_queue`, `no_outcome`, `voice_unavailable` or `originate_failed` |
| `conversation.callback.retry_requested` | info | a supervisor re-armed the rescue |
