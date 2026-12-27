using System.Globalization;
using Verbara.Platform.Api.Services.OutboundTrunk;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Pro.Dialer.Execution;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Services;

internal interface ICallbackOriginator
{
    /// <summary>
    /// The resolve step of a rescue dial (rescue-callback-follows-the-dial-outcome, design D1): normalizes the number,
    /// loads the origin queue (the Asterisk queue name and the CSAT mark), resolves the outbound trunk and reads the
    /// tenant's caller id. Returns a dial plan, or a not-dialable reason (<c>no_number_or_queue</c> for an empty normalized
    /// number or a missing queue, <c>no_trunk</c> for no trunk or a trunk with no dialable host). It writes nothing, so the
    /// worker runs it before it persists an attempt (design D2).
    /// </summary>
    Task<RescueDialResolution> ResolveRescueDialAsync(
        TenantId tenantId, EntityId rescuedFrom, string number, EntityId originQueueId, CancellationToken ct);

    /// <summary>
    /// The send step of a rescue dial (design D1, D2, D8): saves the rescue conversation <paramref name="rescueId"/>
    /// (Queued, Voice) BEFORE the Originate (#759), builds the action from <paramref name="plan"/> with
    /// <c>ActionId = ChannelId = "rescue-" + rescueId</c>, registers the routing entry with the dial-outcome observer and
    /// then hands the action to Pro's executor. It never resolves again. Returns accepted, unsent (with Pro's skip reason;
    /// the row is removed), uncertain (the row and the entry are kept) or refused (the row is removed). The worker has
    /// already persisted the attempt at <paramref name="startedAt"/>, with <paramref name="deadline"/>. Never throws for a
    /// send failure. Caller MUST be leader-gated (the AMI single-writer contract) — the CallbackRescueWorker is.
    /// </summary>
    Task<RescueDialSendResult> SendRescueDialAsync(
        RescueDialPlan plan, EntityId rescueId, int attempt, DateTimeOffset startedAt, DateTimeOffset deadline, CancellationToken ct);
}

/// <summary>
/// W5b voice caller-rescue originator. When an agent's voice leg dies mid-call the customer is dropped;
/// rather than re-routing a dead leg, this dials a NEW outbound call DIRECTLY to the customer's number
/// (<c>PJSIP/t-{id}/sip:{number}@{host}</c> through the shared <see cref="DialableTrunkResolver"/>, unlike
/// click-to-dial which rings the agent first) and drops the
/// answered customer back into their ORIGINAL queue at the FRONT, where the next live agent answers.
///
/// <para>Reuses the inbound <c>[stasis-queue]</c> dialplan contract
/// (<see cref="StasisInboundConsumer.StasisQueueContext"/> / <see cref="StasisInboundConsumer.QueueEntryExtension"/>
/// runs <c>Queue(${QUEUE_NAME},${CSAT_QOPTS})</c>) — no new context. Front-of-queue for VOICE is the Asterisk
/// <c>QUEUE_PRIO</c> channel variable (app_queue reads it before <c>Queue()</c>), NOT the platform
/// <c>queue_priority</c> column (that orders only the DIGITAL <c>QueueDistributionWorker</c>); the column
/// is still set to <c>-1</c> for reporting parity with W5 digital.</para>
///
/// <para>The originate is correlated to a pre-created tracked Conversation by reusing the existing
/// <c>VERBARA_OUTBOUND_ID</c> channel variable: <see cref="VoiceConversationBridge"/>'s
/// <c>OnCallStarted</c>/<c>LinkOutboundCallAsync</c> already reads it on every start leg and stamps the
/// real <c>VoiceLinkedId</c> onto the matching pre-created Conversation (for a Queue/null-owned conv it
/// just links — the agent-only screen-pop branch is skipped). The Conversation row is persisted BEFORE the
/// Originate: the async Originate returns only once the customer answers or the dial fails, while CallStarted reaches
/// the bridge as soon as the leg exists, so a row saved afterwards is missed and the bridge would create a second
/// Conversation for the call (issue #759). A refused or definitely-unsent Originate deletes the row again, so it never
/// leaves an orphan; an uncertain one (a throw, <c>FailedAfterWrite</c>) keeps it, because the call may exist
/// (rescue-callback-follows-the-dial-outcome, design D2, D8).</para>
///
/// <para>The dial is split in two (design D1): <see cref="ResolveRescueDialAsync"/> reads Platform configuration and
/// writes nothing, so the worker learns that a rescue cannot be dialed before it persists an attempt;
/// <see cref="SendRescueDialAsync"/> dials the resolved plan under the rescue id the worker chose
/// (<c>ActionId = ChannelId = "rescue-" + rescueId</c>), registering the dial with the outcome observer before it sends.</para>
///
/// <para>DNC is intentionally SKIPPED — a rescue callback returns a call to someone who just called us;
/// DNC (cold-outbound compliance) does not apply. The caller (<c>CallbackRescueWorker</c>, task A6) MUST
/// hold the AMI-owner leader lease — this type does not gate.</para>
/// </summary>
internal sealed partial class CallbackOriginator : ICallbackOriginator
{
    private const string TenantVariable = "TENANT_ID";
    private const string OutboundIdVariable = "VERBARA_OUTBOUND_ID";
    private const string QueuePrioVariable = "QUEUE_PRIO";
    private const string FrontOfQueuePriority = "10";
    private const string PrimaryNode = "primary";
    // The ring timeout the dial-outcome classifier counts with (design D3's elapsed-time rule): one value for both.
    private static readonly long OriginateTimeoutMs = (long)RescueDialClassifier.RingTimeout.TotalMilliseconds;

    // A refused Originate never created a channel: the row can only still be Queued (design D11's removal rule).
    private static readonly ConversationState[] s_rejectedRowStates = [ConversationState.Queued];

    private readonly IConversationStore _conversations;
    private readonly IQueueStore _queues;
    private readonly ITenantStore _tenants;
    private readonly IContactIdentityResolver _contacts;
    private readonly OriginateExecutorBase _originate;
    private readonly DialableTrunkResolver _trunks;
    private readonly IRescueDialRegistry _registry;
    private readonly IClock _clock;
    private readonly ILogger<CallbackOriginator> _logger;

    public CallbackOriginator(
        IConversationStore conversations,
        IQueueStore queues,
        ITenantStore tenants,
        IContactIdentityResolver contacts,
        OriginateExecutorBase originate,
        DialableTrunkResolver trunks,
        IRescueDialRegistry registry,
        IClock clock,
        ILogger<CallbackOriginator> logger)
    {
        _conversations = conversations;
        _queues = queues;
        _tenants = tenants;
        _contacts = contacts;
        _originate = originate;
        _trunks = trunks;
        _registry = registry;
        _clock = clock;
        _logger = logger;
    }

    public async Task<RescueDialResolution> ResolveRescueDialAsync(
        TenantId tenantId, EntityId rescuedFrom, string number, EntityId originQueueId, CancellationToken ct)
    {
        var dialNumber = DialNumber.Normalize(number);
        if (string.IsNullOrEmpty(dialNumber))
        {
            LogNoNumber(rescuedFrom.Value);
            return RescueDialResolution.Refused(RescueDialNotDialable.NoNumberOrQueue);
        }

        // Origin queue → the [stasis-queue] QUEUE_NAME convention "{tenant}-{queue.Name}" (mirrors the
        // inbound consumer + blind transfer). The same queue the customer was dropped from.
        var queue = await _queues.GetByIdAsync(tenantId, originQueueId, ct).ConfigureAwait(false);
        if (queue is null)
        {
            LogQueueNotFound(originQueueId.Value, rescuedFrom.Value);
            return RescueDialResolution.Refused(RescueDialNotDialable.NoNumberOrQueue);
        }

        // The tenant's outbound route trunk, else the default trunk by name. No trunk, or a trunk with no
        // dialable host → cannot dial out: the rescue goes to the supervisor with no attempt spent (design D1, D8).
        var resolution = await _trunks.ResolveAsync(tenantId, dialNumber, ct).ConfigureAwait(false);
        if (resolution.Kind == DialableTrunkResolutionKind.NoTrunk)
        {
            LogNoTrunk(LastFourOf(dialNumber), rescuedFrom.Value);
            return RescueDialResolution.Refused(RescueDialNotDialable.NoTrunk);
        }

        if (resolution.Kind == DialableTrunkResolutionKind.NotDialable || resolution.Target is null)
        {
            LogTrunkNotDialable(resolution.TrunkId ?? 0, rescuedFrom.Value);
            return RescueDialResolution.Refused(RescueDialNotDialable.NoTrunk);
        }

        // Caller ID: the tenant outbound setting (empty → the dialplan/trunk default is presented).
        var tenant = await _tenants.GetAsync(tenantId.Value, ct).ConfigureAwait(false);

        return RescueDialResolution.Dialable(new RescueDialPlan
        {
            Tenant = tenantId,
            OriginalId = rescuedFrom,
            DialNumber = dialNumber,
            AsteriskQueue = $"{tenantId.Value}-{queue.Name}",
            Target = resolution.Target,
            CallerId = tenant?.Options.OutboundCallerId ?? "",
            // csat-reaches-the-customer (design D-voice-moment "Correlation"): a rescue callback on a CSAT-enabled queue
            // is marked like an inbound call, so the rescued customer is surveyed on the rescue conversation.
            CsatMark = CsatQueueMark.Applies(queue),
        });
    }

    public async Task<RescueDialSendResult> SendRescueDialAsync(
        RescueDialPlan plan, EntityId rescueId, int attempt, DateTimeOffset startedAt, DateTimeOffset deadline, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var tenantId = plan.Tenant;
        var rescuedFrom = plan.OriginalId;
        var dialNumber = plan.DialNumber;
        var numberLast4 = LastFourOf(dialNumber);

        // The rescue id comes from the worker (design D1): it IS the conversation id the bridge links by
        // (VERBARA_OUTBOUND_ID), and "rescue-" + it is both the action id and the pre-assigned channel id. The row is
        // persisted before the Originate (see the class remarks, #759) and never saved again by this method: once the
        // dial is out the bridge may already have stamped the call's linked id on it, and a second save of this copy
        // would clear that link.
        var dialId = RescueDialEntry.IdFor(rescueId);

        // Same customer as the dropped call → reuse the original conversation's ContactId. The original
        // is in WrapUp (the dead-leg flow parks it there) so it should always load; if it is gone, resolve
        // the contact by the dialed number via the inbound identity resolver.
        var contactId = await ResolveContactIdAsync(tenantId, dialNumber, rescuedFrom, ct).ConfigureAwait(false);

        var conversation = new Conversation
        {
            ConversationId = rescueId,
            TenantId = tenantId,
            ContactId = contactId,
            Channel = ChannelType.Voice,
            State = ConversationState.Queued,
            Owner = null,
            CreatedAt = _clock.UtcNow,
            // Reporting parity with W5 digital; VOICE front-of-queue ordering is via QUEUE_PRIO below,
            // not this column (which only orders the digital QueueDistributionWorker).
            QueuePriority = -1,
        };
        conversation.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
        conversation.SetMetadata(CallbackRescueRow.RescuedFromKey, rescuedFrom.Value);
        conversation.SetMetadata(CallbackRescueKeys.CallbackAttempts, attempt.ToString(CultureInfo.InvariantCulture));
        // The number this call dials: its leg announces the tenant's caller id, so nothing else on the call names the
        // customer when it drops (rescue-callback-follow-ups, design D12).
        conversation.SetMetadata(CallbackRescueKeys.RescueDialedNumber, dialNumber);
        await _conversations.SaveAsync(conversation, ct).ConfigureAwait(false);

        var action = new OriginateAction
        {
            ActionId = dialId,
            ChannelId = dialId,
            Channel = plan.Target.Channel(dialNumber),
            Context = StasisInboundConsumer.StasisQueueContext,
            Exten = StasisInboundConsumer.QueueEntryExtension,
            Priority = 1,
            IsAsync = true,
            Timeout = OriginateTimeoutMs,
        };
        if (!string.IsNullOrEmpty(plan.CallerId))
            action.CallerId = plan.CallerId;
        action.SetVariable(TenantVariable, tenantId.Value);
        action.SetVariable(StasisInboundConsumer.QueueNameVariable, plan.AsteriskQueue);
        action.SetVariable(OutboundIdVariable, rescueId.Value);
        action.SetVariable(QueuePrioVariable, FrontOfQueuePriority);
        if (plan.CsatMark)
        {
            action.SetVariable(CsatQueueMark.OfferVariable, CsatQueueMark.OfferValue);
            action.SetVariable(CsatQueueMark.QueueOptionsVariable, CsatQueueMark.QueueOptionsValue);
        }

        // Registered before the send (design D1, D2): an outcome that beats the action response still finds its entry.
        var entry = new RescueDialEntry
        {
            Tenant = tenantId,
            OriginalId = rescuedFrom,
            RescueId = rescueId,
            Attempt = attempt,
            ActionId = dialId,
            ChannelId = dialId,
            StartedAt = startedAt,
            Deadline = deadline,
        };

        OriginateResult result;
        try
        {
            result = await _registry.DialAsync(
                entry, sendCt => _originate.ExecuteAsync(action, PrimaryNode, sendCt).AsTask(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The outcome is unknown and the call may exist (an action-response timeout, the caller's cancellation, any
            // other throw: design D8): keep the row so the bridge can link it, and the entry so its outcome still routes.
            // The attempt stays counted until an outcome or its deadline.
            LogOriginateThrew(rescueId.Value, numberLast4, ex.Message);
            return new RescueDialSendResult(RescueDialSendState.Uncertain, Error: ex.Message);
        }

        if (result.Success)
        {
            LogCallback(rescueId.Value, numberLast4, plan.AsteriskQueue, rescuedFrom.Value);
            return new RescueDialSendResult(RescueDialSendState.Accepted);
        }

        var error = result.ErrorMessage ?? "rejected";
        if (result.SkipReason is { } skip)
        {
            var state = RescueDialSkipReasons.StateOf(skip);
            if (state == RescueDialSendState.Unsent)
            {
                // Definitely never sent: no call can exist (design D8), so the row and the entry go and the attempt is refunded.
                LogOriginateUnsent(rescueId.Value, numberLast4, skip.ToString(), error);
                _registry.Forget(dialId);
                await RemoveRejectedAsync(tenantId, rescueId).ConfigureAwait(false);
                return new RescueDialSendResult(RescueDialSendState.Unsent, skip, error);
            }

            // FailedAfterWrite, or a reason this table does not name: the call may exist.
            LogOriginateUncertain(rescueId.Value, numberLast4, skip.ToString(), error);
            return new RescueDialSendResult(RescueDialSendState.Uncertain, skip, error);
        }

        // Asterisk refused the action (or the node is missing): no channel was created, nothing can have linked the row.
        LogOriginateRejected(rescueId.Value, numberLast4, error);
        _registry.Forget(dialId);
        await RemoveRejectedAsync(tenantId, rescueId).ConfigureAwait(false);
        return new RescueDialSendResult(RescueDialSendState.Refused, Error: error);
    }

    /// <summary>
    /// Removes the rescue Conversation of a rejected dial, so a refused callback leaves no orphan. Only an empty rescue row
    /// still <c>Queued</c> is removed (rescue-callback-follows-the-dial-outcome, design D11's removal rule: a refused
    /// action has no channel, so nothing can have linked it); a failure is logged, never thrown, and leaves the row to the
    /// queue-timeout sweep.
    /// </summary>
    private async Task RemoveRejectedAsync(TenantId tenantId, EntityId conversationId)
    {
        try
        {
            await _conversations.TryRemoveRescueRowAsync(
                tenantId, conversationId, s_rejectedRowStates, requireUnlinked: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRejectedCleanupFailed(conversationId.Value, ex.Message);
        }
    }

    private async Task<EntityId> ResolveContactIdAsync(TenantId tenantId, string number, EntityId rescuedFrom, CancellationToken ct)
    {
        var original = await _conversations.GetByIdAsync(tenantId, rescuedFrom, ct).ConfigureAwait(false);
        if (original is not null)
            return original.ContactId;

        var contact = await _contacts.ResolveAsync(tenantId, new ChannelAddress(ChannelType.Voice, number), ct).ConfigureAwait(false);
        return contact.ContactId;
    }

    /// <summary>What a rescue log says of the dialed number (rescue-callback-follow-ups design D7): its last four characters.</summary>
    private static string LastFourOf(string dialNumber) => dialNumber.Length < 4 ? string.Empty : dialNumber[^4..];

    [LoggerMessage(EventId = 9150, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Origin queue {QueueId} not found for rescue of {RescuedFrom} — aborting callback")]
    private partial void LogQueueNotFound(string queueId, string rescuedFrom);

    [LoggerMessage(EventId = 9151, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] The callback number of {RescuedFrom} normalizes to nothing — aborting callback")]
    private partial void LogNoNumber(string rescuedFrom);

    [LoggerMessage(EventId = 9152, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] No trunk available to call back {NumberLast4} (rescue of {RescuedFrom}) — aborting")]
    private partial void LogNoTrunk(string numberLast4, string rescuedFrom);

    [LoggerMessage(EventId = 9153, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Originate for rescue conversation {ConversationId} ({NumberLast4}) threw: {Reason}")]
    private partial void LogOriginateThrew(string conversationId, string numberLast4, string reason);

    [LoggerMessage(EventId = 9154, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Originate for rescue conversation {ConversationId} ({NumberLast4}) rejected: {Reason}")]
    private partial void LogOriginateRejected(string conversationId, string numberLast4, string reason);

    [LoggerMessage(EventId = 9155, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] Conversation {ConversationId}: calling back {NumberLast4} into queue {Queue} at front (rescue of {RescuedFrom})")]
    private partial void LogCallback(string conversationId, string numberLast4, string queue, string rescuedFrom);

    [LoggerMessage(EventId = 9156, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] No dialable host on trunk {TrunkId} (rescue of {RescuedFrom}) — aborting callback")]
    private partial void LogTrunkNotDialable(long trunkId, string rescuedFrom);

    [LoggerMessage(EventId = 9157, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Rescue conversation {ConversationId} of a rejected callback could not be removed: {Reason}")]
    private partial void LogRejectedCleanupFailed(string conversationId, string reason);

    [LoggerMessage(EventId = 9158, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Originate for rescue conversation {ConversationId} ({NumberLast4}) never sent ({SkipReason}): {Reason}")]
    private partial void LogOriginateUnsent(string conversationId, string numberLast4, string skipReason, string reason);

    [LoggerMessage(EventId = 9159, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Originate for rescue conversation {ConversationId} ({NumberLast4}) may have been sent ({SkipReason}): {Reason}")]
    private partial void LogOriginateUncertain(string conversationId, string numberLast4, string skipReason, string reason);
}
