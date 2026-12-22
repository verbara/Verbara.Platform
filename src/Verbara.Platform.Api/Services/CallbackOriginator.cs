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
    /// Originates a rescue callback to <paramref name="number"/>, routing the answered customer into
    /// their origin queue (<paramref name="originQueueId"/>) at the FRONT (Asterisk QUEUE_PRIO). Creates a
    /// tracked Conversation (Queued, Voice, metadata rescuedFrom + callbackAttempts + direction=callback-rescue)
    /// BEFORE the Originate is sent, so the bridge can link the call to it at CallStarted; a rejected Originate
    /// removes it again (no orphan), a thrown one keeps it. Returns true iff the Originate was accepted.
    /// Caller MUST be leader-gated (the AMI single-writer contract) — the CallbackRescueWorker is.
    /// </summary>
    Task<bool> OriginateCallbackAsync(TenantId tenantId, string number, EntityId originQueueId, EntityId rescuedFrom, int callbackAttempts, CancellationToken ct);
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
/// Conversation for the call (issue #759). A rejected Originate deletes the row again, so a refused dial never leaves
/// an orphan; a thrown Originate keeps it, because the call may exist (an unanswered row is closed by the queue-timeout
/// sweep).</para>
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
    private readonly IClock _clock;
    private readonly ILogger<CallbackOriginator> _logger;

    public CallbackOriginator(
        IConversationStore conversations,
        IQueueStore queues,
        ITenantStore tenants,
        IContactIdentityResolver contacts,
        OriginateExecutorBase originate,
        DialableTrunkResolver trunks,
        IClock clock,
        ILogger<CallbackOriginator> logger)
    {
        _conversations = conversations;
        _queues = queues;
        _tenants = tenants;
        _contacts = contacts;
        _originate = originate;
        _trunks = trunks;
        _clock = clock;
        _logger = logger;
    }

    public async Task<bool> OriginateCallbackAsync(
        TenantId tenantId, string number, EntityId originQueueId, EntityId rescuedFrom, int callbackAttempts, CancellationToken ct)
    {
        var dialNumber = DialNumber.Normalize(number);
        if (string.IsNullOrEmpty(dialNumber))
            return false;

        // Origin queue → the [stasis-queue] QUEUE_NAME convention "{tenant}-{queue.Name}" (mirrors the
        // inbound consumer + blind transfer). The same queue the customer was dropped from.
        var queue = await _queues.GetByIdAsync(tenantId, originQueueId, ct).ConfigureAwait(false);
        if (queue is null)
        {
            LogQueueNotFound(originQueueId.Value, rescuedFrom.Value);
            return false;
        }
        var asteriskQueue = $"{tenantId.Value}-{queue.Name}";

        // The tenant's outbound route trunk, else the default trunk by name. No trunk, or a trunk with no
        // dialable host → cannot dial out; the worker's not-accepted path takes over.
        var resolution = await _trunks.ResolveAsync(tenantId, dialNumber, ct).ConfigureAwait(false);
        if (resolution.Kind == DialableTrunkResolutionKind.NoTrunk)
        {
            LogNoTrunk(dialNumber, rescuedFrom.Value);
            return false;
        }

        if (resolution.Kind == DialableTrunkResolutionKind.NotDialable)
        {
            LogTrunkNotDialable(resolution.TrunkId!.Value, rescuedFrom.Value);
            return false;
        }

        // Caller ID: the tenant outbound setting (empty → the dialplan/trunk default is presented).
        var tenant = await _tenants.GetAsync(tenantId.Value, ct).ConfigureAwait(false);
        var callerId = tenant?.Options.OutboundCallerId ?? "";

        // The Conversation id IS the correlation id stamped on the Originate — the bridge links by id. The row is
        // persisted before the Originate (see the class remarks, #759) and never saved again by this method: once the
        // dial is out the bridge may already have stamped the call's linked id on it, and a second save of this copy
        // would clear that link.
        var conversationId = EntityId.New();

        // Same customer as the dropped call → reuse the original conversation's ContactId. The original
        // is in WrapUp (the dead-leg flow parks it there) so it should always load; if it is gone, resolve
        // the contact by the dialed number via the inbound identity resolver.
        var contactId = await ResolveContactIdAsync(tenantId, dialNumber, rescuedFrom, ct).ConfigureAwait(false);

        var conversation = new Conversation
        {
            ConversationId = conversationId,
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
        conversation.SetMetadata("rescuedFrom", rescuedFrom.Value);
        conversation.SetMetadata("callbackAttempts", callbackAttempts.ToString(CultureInfo.InvariantCulture));
        await _conversations.SaveAsync(conversation, ct).ConfigureAwait(false);

        var action = new OriginateAction
        {
            Channel = resolution.Target!.Channel(dialNumber),
            Context = StasisInboundConsumer.StasisQueueContext,
            Exten = StasisInboundConsumer.QueueEntryExtension,
            Priority = 1,
            IsAsync = true,
            Timeout = OriginateTimeoutMs,
        };
        if (!string.IsNullOrEmpty(callerId))
            action.CallerId = callerId;
        action.SetVariable(TenantVariable, tenantId.Value);
        action.SetVariable(StasisInboundConsumer.QueueNameVariable, asteriskQueue);
        action.SetVariable(OutboundIdVariable, conversationId.Value);
        action.SetVariable(QueuePrioVariable, FrontOfQueuePriority);
        // csat-reaches-the-customer (design D-voice-moment "Correlation"): a rescue callback on a CSAT-enabled queue is
        // marked like an inbound call, so the rescued customer is surveyed on the rescue conversation, which the bridge
        // links by the call's linked id (cell 0.3b, PLT-CSAT-10, after #760). Unmarked otherwise.
        if (CsatQueueMark.Applies(queue))
        {
            action.SetVariable(CsatQueueMark.OfferVariable, CsatQueueMark.OfferValue);
            action.SetVariable(CsatQueueMark.QueueOptionsVariable, CsatQueueMark.QueueOptionsValue);
        }

        OriginateResult result;
        try
        {
            result = await _originate.ExecuteAsync(action, PrimaryNode, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The outcome is unknown and the call may exist: keep the row so the bridge can link it. If no call
            // follows, the queue-timeout sweep closes it Abandoned.
            LogOriginateThrew(conversationId.Value, dialNumber, ex.Message);
            return false;
        }

        if (!result.Success)
        {
            LogOriginateRejected(conversationId.Value, dialNumber, result.ErrorMessage ?? "rejected");
            await RemoveRejectedAsync(tenantId, conversationId).ConfigureAwait(false);
            return false;
        }

        LogCallback(conversationId.Value, dialNumber, asteriskQueue, rescuedFrom.Value);
        return true;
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

    [LoggerMessage(EventId = 9150, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Origin queue {QueueId} not found for rescue of {RescuedFrom} — aborting callback")]
    private partial void LogQueueNotFound(string queueId, string rescuedFrom);

    [LoggerMessage(EventId = 9152, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] No trunk available to call back {Number} (rescue of {RescuedFrom}) — aborting")]
    private partial void LogNoTrunk(string number, string rescuedFrom);

    [LoggerMessage(EventId = 9153, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Originate for rescue conversation {ConversationId} ({Number}) threw: {Reason}")]
    private partial void LogOriginateThrew(string conversationId, string number, string reason);

    [LoggerMessage(EventId = 9154, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Originate for rescue conversation {ConversationId} ({Number}) rejected: {Reason}")]
    private partial void LogOriginateRejected(string conversationId, string number, string reason);

    [LoggerMessage(EventId = 9155, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] Conversation {ConversationId}: calling back {Number} into queue {Queue} at front (rescue of {RescuedFrom})")]
    private partial void LogCallback(string conversationId, string number, string queue, string rescuedFrom);

    [LoggerMessage(EventId = 9156, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] No dialable host on trunk {TrunkId} (rescue of {RescuedFrom}) — aborting callback")]
    private partial void LogTrunkNotDialable(long trunkId, string rescuedFrom);

    [LoggerMessage(EventId = 9157, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Rescue conversation {ConversationId} of a rejected callback could not be removed: {Reason}")]
    private partial void LogRejectedCleanupFailed(string conversationId, string reason);
}
