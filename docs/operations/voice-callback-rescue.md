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
| nothing heard by the attempt's deadline (about 1 min) | Platform asks Asterisk about the call: answered counts as answered; still ringing waits up to one more minute; otherwise `no_outcome`: the supervisor gets the original; the attempt is counted (see [below](#when-no-outcome-is-applied-by-the-deadline)) |

- **At most 3 calls per drop**: 1 + the tenant's retries (`voice_callback_max_retries`, default 2). Only busy, no
  answer and congestion are retried. Each drop has its own count: when a rescue call is answered and its agent's leg
  then dies too, that new drop starts at 0, so a tenant with 0 retries still calls the customer back once for it.
- **A dropped rescue call is called back on the number the rescue dialed** (`rescueDialedNumber` in the rescue
  conversation's metadata), never on the caller id its leg announced, which can be the tenant's own number.
- **Spacing**: 1 minute before call 2 and 5 minutes before call 3 (`VoiceRescue:RetryDelays`). About 8 minutes from
  the drop to the third call's end with the defaults.
- **The customer is back**: before every call, the first one included, the rescue looks for another conversation of
  the customer started at or after the drop, and cancels when it finds a return (see
  [When the customer is back](#when-the-customer-is-back)).
- **Local failures cost no attempt**: while the primary AMI connection is down, or Pro's originate circuit is open, or
  the trunk is unhealthy, nothing is counted and the call waits. A call that has not been sent 10 minutes after it fell
  due (`VoiceRescue:RescueWindow`) goes to the supervisor (`voice_unavailable`).
- **No trunk to dial** (no dialable trunk, no number or no origin queue): the supervisor gets the original at once
  (`no_trunk`, `no_number_or_queue`), with no attempt counted. A dial Asterisk refuses escalates `originate_failed`.

### When the customer is back

Only conversations of the same contact that **started at or after the drop** are looked at, on any channel. A chat
opened an hour earlier, or the wrap-up of the customer's previous call, never cancels a rescue. A supervisor's re-arm
keeps the instant of the drop.

| The customer's newer conversation | What the older rescue does |
|-----------------------------------|----------------------------|
| open and being worked or waited on (an ordinary wrap-up whose grace ended included) | cancelled, `reason` = `returned` |
| a wrap-up still in its grace, ordinary or after an abnormal drop | waits: no call and no cancel; the next sweeps ask again. The wait does not count toward `voice_unavailable` |
| another drop that the rescue took or escalated, whatever its state now | cancelled, `reason` = `superseded`: the customer gets one rescue, the newer one |
| a rescue conversation of another drop that no agent has taken yet | nothing: it decides nothing by itself |
| `Resolved`, `Closed`, `Abandoned`, `Merged` or `Spam`, and not a drop the rescue took or escalated | nothing |

The first row wins over the second, and the second over the third. A cancelled rescue places no call, resolves the
original and is audited `conversation.callback.cancelled`, with the newer conversation in `other_conversation`.

A newer drop that a person closes during its grace gets no rescue of its own; the older drop's rescue then places its call.

**A re-arm can end in `superseded`.** When a supervisor re-arms an original whose customer had a newer drop that the
rescue took, the original is cancelled with no call, also when that newer drop is already resolved or closed: it was
answered, cancelled or handled by a person. If a call is still wanted, call the customer directly.

**Withheld numbers.** Every caller with a withheld number shares one contact, so another caller's conversation says
nothing about this customer. A drop with no usable number is never cancelled: it goes to the supervisor
(`no_number_or_queue`).

### When the outcome cannot be saved

The outcome of a call is kept in the memory of the replica that heard it until it is written on the original. When
that write fails, the replica tries again after each delay of `VoiceRescue:OutcomeApplyRetryDelays` (1 s, 3 s and
10 s), and every sweep from the attempt's deadline until one minute past it applies the outcome too, even if tries are
left. An answered call is first linked to its rescue conversation, and a link that fails is tried again the same way:
the original is not resolved before the call is linked. The rescue conversation of a failed call is removed only after
the write, or once a person closed the original.

How long the tries last depends on how the database fails. The times below were measured with the defaults:

- **It refuses connections at once** (the server is down): the tries end about 14 s after the outcome. If the database
  comes back after that but before the deadline, nothing is written until the first sweep after the deadline.
- **The network to it is cut**: the first try can wait about a minute and each later one 15 s for a connection, so the
  tries go on for about two minutes and overlap the sweeps. Whichever writes first decides; the other changes nothing.

The wait before the next call counts from when the replica started the write that succeeded, not from when the database
confirmed it. After a write that waited almost a minute, the second call (1 minute by default) can be due at once; the
third (5 minutes) is due about a minute early.

After that minute no new attempt to write the outcome starts and the deadline rule below decides. A write that had
already started can still finish later, for example when the network to the database comes back. It is the outcome
really heard, and it changes the original only if nothing else decided it first. An answered call written after the
customer hung up still resolves the original: if the call was linked only then, its rescue conversation leaves the
queue as `Abandoned` at the queue timeout, and the supervisor gets no item. This can also happen before that minute
ends.

The deadline rule also decides when the replica stops, or when the rescue sweep moves to another replica, before the
outcome is written: the new one never heard it. A busy call then ends in `no_outcome`, with the supervisor and no
further call. The replica that sweeps is chosen through a lease in the same PostgreSQL, so a database outage can itself
move the sweep; how often it does was not measured. A replica that still holds a failed outcome after that minute does
not ask Asterisk: nobody is on that call, so it escalates the original and removes the rescue conversation.

Each failed try logs 9183 with the number of tries left. With 0 left the outcome is not always lost: until one
minute past the deadline this replica still holds it, and its sweeps apply it from the deadline on. A 9183 logged after
that minute, with any number left, means that the deadline rule decides.

### When no outcome is applied by the deadline

An attempt's deadline is 62 s after it was recorded with the defaults (2 s action timeout + 30 s ring +
`VoiceRescue:OutcomeMargin`). A rescue conversation an agent already took counts as answered. Otherwise Platform asks
Asterisk about the dialed leg by its channel id, whichever replica placed the call:

- **Asterisk reports the leg `Up`**: answered. The rescue conversation is linked to the call if it was not, and the
  original is resolved.
- **Asterisk reports the leg in any other state** (`Ringing`, `Down`): nobody answered yet, because the call left
  late. Nothing is decided, and each sweep asks again. If it is still so one minute past the deadline, the original is
  escalated `no_outcome`, and the rescue conversation is kept and named in `rescue_conversation`. Read that
  conversation before a re-arm: while its call is still alive, a re-arm can call the customer twice.
- **Asterisk knows no such channel**: `no_outcome`, even when this replica still holds a session of the call. One that
  this replica decided while it was asking is applied instead, up to one minute past the deadline. One decided later is
  not, also when it still waits for the `Hangup` that carries its cause: a busy call then goes to the supervisor with
  `no_outcome` and no further call.
- **Asterisk cannot say** (no connection, no answer in 2 s, an answer that names no state, any other error; log 9202): nothing
  counts as answered. While this replica holds a session of the call that has not ended, even a queued one, nothing is
  decided and each sweep asks again, as for a leg nobody answered yet; an agent who takes the rescue conversation still
  resolves the original. With no session, or one that ended, it is `no_outcome`, with the same exception for an outcome
  decided while it was asking, and a rescue conversation still queued and linked to no call is removed. That can happen
  while the customer waits on the line, if this replica missed the call's events: the supervisor gets the original. If 9202 appears for every call, check that the Api's AMI user may run `GetVar`: until then
  an answered call whose outcome was lost, and that no agent took, goes to the supervisor.

A call that is up but cannot be linked is tried again on each sweep. If it is still not linked one minute past the
deadline, the next sweep escalates the original with `no_outcome`, in one of two ways:

- **The call is still up and the link fails again**: the unlinked rescue conversation is kept, because the customer may
  still be waiting in the queue, and the `conversation.callback.escalated` audit names it in `rescue_conversation`. Read
  it with `GET /api/v1/conversations/{rescue_conversation}`. If an agent took it (`Active` or later), the customer was
  served: close the original. If it is `Queued` with no `voiceLinkedId`, look for the caller in the queue in Asterisk, and
  contact the customer if they are gone. A `Queued` conversation cannot be closed by hand (the supervisor close answers
  400). It leaves the queue on its own as `Abandoned`: when its call ends, if the call was linked late, or at the queue
  timeout (`Distribution:DefaultQueueTimeoutSeconds`, 300 s by default).
- **The call has ended**: the unlinked `Queued` rescue conversation is removed. When this replica had heard the answer
  and still remembers it, the audit carries `observed_outcome` = `answered`: the customer answered and hung up
  unserved. The field is absent when another replica heard the answer, or when this replica placed another rescue call
  in between, which drops the expired outcome. Its absence does not prove that nobody answered.

**A call another conversation already tracks** is not linked twice: the original is resolved, the rescue conversation is
removed and log 9199 names both. The conversation that tracks the call carries no `rescuedFrom`, so a report that
counts rescues by that key misses this one. Only a conversation created by an earlier image is expected to do this
(see [Upgrading](#upgrading-from-an-earlier-image)).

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
  close answers **409** and changes nothing, and so does a re-arm while the tenant's rescue is switched off. A re-arm
  answers **204** before anything is dialed, and it does not promise a call: the customer may be back or have a newer
  drop ([above](#when-the-customer-is-back)), or there may be no number to call;
- **closes it** with the supervisor close, or the agent closes it.

The stuck view shows neither the reason nor a number. The reason is in the original's last
`conversation.callback.escalated` audit, which only an administrator can read (the audit page, or
`GET /api/v1/admin/audit?targetId={id}`). If the store connection dropped at the moment of the write, that audit can be
missing; the item is still valid. A re-arm does not help an original escalated `no_number_or_queue` for lack of a
number: no call is placed, and the item is back in the stuck view after the grace, with a new audit of the same reason.
Contact the customer another way and close it.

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

Set `voice_callback_grace_seconds` to `0` for the tenant (first statement above). Within a minute, the rescue calls
nobody:

- **a drop the rescue has not taken** loses its mark: it is an ordinary wrap-up;
- **a drop the rescue took**, one waiting for its next call or one a supervisor re-armed, goes to the supervisor with
  reason `rescue_disabled`. A call already placed is decided first: if the customer answers it, it is queued as usual;
- **an original already escalated** stays escalated, in the stuck view;
- **a re-arm** answers **409** `Voice rescue is switched off for this tenant.`, changes nothing and is not audited. A
  re-arm accepted in the first minute, from the cached setting, comes back as `rescue_disabled`.

So the stuck view can fill up when the rescue is switched off. Those are customers whose call dropped and whom nobody
else will contact: contact them, then close each item with the supervisor close (there is no bulk close). Set the
column back to `25` to switch the rescue on; the items still stuck can then be re-armed.

## Host options (`VoiceRescue`)

One section for the whole Api, validated at start-up: an out-of-range or unparsable value stops the Api with a line
naming the key.

| Key | Default | Range | Meaning |
|-----|---------|-------|---------|
| `VoiceRescue:RetryDelays:0`, `VoiceRescue:RetryDelays:1` | `00:01:00`, `00:05:00` | 30 s to 30 min each, exactly two | The wait before call 2 and before call 3. |
| `VoiceRescue:OutcomeMargin` | `00:00:30` | 1 s to 5 min | Added to the 2 s action timeout and the 30 s ring to give an attempt's deadline. |
| `VoiceRescue:RescueWindow` | `00:10:00` | 1 min to 2 h | How long past its due time a call that cannot be sent waits before `voice_unavailable`. |
| `VoiceRescue:HangupCauseWait` | `00:00:02` | 1 s to 10 s | How long a failed dial waits for the dialed leg's hangup cause. |
| `VoiceRescue:RowSettle` | `00:00:05` | 1 s to 30 s | The delay before a failed call's rescue conversation is removed a second time. If the database takes longer than this to save the end of the call, the conversation can stay in the history as `Abandoned`. |
| `VoiceRescue:OutcomeApplyRetryDelays:0` to `:2` | `00:00:01`, `00:00:03`, `00:00:10` | 0.5 s to 30 s each, one to three | The wait before each new try to save an outcome whose write failed. Their number is the number of tries. |

**Write every duration as `hh:mm:ss`.** A bare number is read as days: `VoiceRescue__OutcomeMargin=2` means 2 days and
the Api refuses to start; 2 seconds is `00:00:02`. As environment variables:

```bash
VoiceRescue__RetryDelays__0=00:02:00
VoiceRescue__RetryDelays__1=00:10:00
VoiceRescue__RescueWindow=00:15:00
```

The two retry delays go together: setting one replaces both defaults, and a single delay is refused, so set both.
`OutcomeApplyRetryDelays` is replaced as a whole too: setting only `VoiceRescue__OutcomeApplyRetryDelays__0` leaves one
try. Half a second is written `00:00:00.5`.

## Audit

| Action | Severity | When |
|--------|----------|------|
| `conversation.callback.enqueued` | info | the customer answered and the call was queued |
| `conversation.callback.failed` | warning | one call failed: `attempt`, `outcome_class`, `reason` and, when read, `cause` (the dialed leg's Q.850 cause) |
| `conversation.callback.cancelled` | info | no call was needed: `reason` is `returned` (the customer was back) or `superseded` (a newer drop of the customer has its own rescue), and `other_conversation` is that conversation |
| `conversation.callback.escalated` | warning | the supervisor got the original: `reason` is `max_attempts`, `undialable`, `no_trunk`, `no_number_or_queue`, `no_outcome`, `voice_unavailable`, `originate_failed` or `rescue_disabled`. With `no_outcome` it can carry `rescue_conversation` (the kept rescue conversation) or `observed_outcome` (`answered`), never both |
| `conversation.callback.retry_requested` | info | a supervisor re-armed the rescue |

## Logs

The lines about the dial itself (events 9152 to 9155, 9158 and 9159) carry
`NumberLast4`, the last four digits of the number, and never the full number; it is empty for a number of four digits
or fewer.
Except for 9152, which comes before a call exists, they also carry the rescue conversation's id, which identifies the
call.

| Event | Level | Meaning |
|-------|-------|---------|
| 9183 | error | one try to save an outcome failed, or its call could not be linked; it says how many tries are left. Up to one minute past the deadline this replica still holds the outcome, even with 0 left, and its sweeps apply it from the deadline on; after that no try starts and the deadline rule decides (see [When the outcome cannot be saved](#when-the-outcome-cannot-be-saved)) |
| 9193 | warning | an answered call could not be linked to its rescue conversation |
| 9198 | warning | the rescue conversation was already linked to another call; that link is kept |
| 9199 | warning | another conversation tracks the answered call; the rescue conversation is removed |
| 9201 | warning | a re-armed original carries no readable drop instant, so the re-arm counts as the drop |
| 9202 | warning | Asterisk could not say whether the call was answered. It does not count as answered; up to one minute past the deadline the attempt stays undecided while this replica holds a session of the call that has not ended, else it is `no_outcome` |

## Upgrading from an earlier image

Three kinds of conversation left by an earlier image need care. The first two are recognised and never dialed; the third
is not recognised, and a person has to check it.

**A rescue conversation with no dialed number.** `GET /api/v1/conversations/{id}` shows `metadata.direction` =
`callback-rescue` and no `metadata.rescueDialedNumber`: an image before this one created it. If its agent's leg drops,
the original of that drop is this conversation, and it is escalated `no_number_or_queue` with no call, even when it
already carries a `callbackNumber`: that number came from the leg's caller id, not from the customer.

**A second conversation of a rescue call.** Its `voiceLinkedId` is `rescue-` followed by 32 hexadecimal digits and its
`metadata.direction` is not `callback-rescue`. Only builds of `main` made between the outcome-driven rescue (#834) and
this change could create one. A drop after the upgrade records no `callbackNumber` on it; one recorded before stays
readable but is not used. Both are escalated `no_number_or_queue`.

For both, a re-arm answers 204 and places no call, and the item returns to the stuck view after the grace. Do not call
the recorded `callbackNumber`: it is not the customer's. Contact the customer another way and close the item.

**A second conversation left by `v2.45.0` or earlier.** Its `voiceLinkedId` is an ordinary Asterisk id, so the rescue
cannot tell it from an inbound call and **dials the number it carries**, which can be the tenant's own. Before you
re-arm a stuck voice item whose conversation was created before the upgrade from `v2.45.0` or earlier:

1. Read `metadata.callbackNumber` in `GET /api/v1/conversations/{id}`; the id is in the stuck view.
2. Compare it, digits only, with the tenant's outbound caller id at the time of the call: "Outbound caller ID" in the
   tenant settings of the console, `operational.outboundCallerId` in `GET /api/v1/admin/tenant/settings`. Only the Admin
   role reads it, so an administrator gives it to the supervisor. When that setting is empty, compare with the trunk's
   own number.
3. If they match, close the item and do not re-arm it. Otherwise re-arm it as usual.

Calls that an earlier image already counted for a drop stay counted: a drop with two failed calls before the upgrade
gets the ones that are left, not a new set of three. During a rolling upgrade, a replica that still runs the earlier
image keeps that image's rules for as long as it runs the rescue sweep.
