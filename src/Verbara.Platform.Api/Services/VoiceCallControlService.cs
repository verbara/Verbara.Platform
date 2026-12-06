using Verbara.Platform.Api.Services.OutboundTrunk;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.MultiTenant;
using Microsoft.Extensions.DependencyInjection;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Where a live voice call is being blind-transferred (3B.2c queue/agent; 3B.2d external;
/// csat-completion survey-IVR handoff).
/// </summary>
internal enum VoiceTransferKind
{
    Queue,
    Agent,
    External,
    /// <summary>
    /// csat-completion (Platform/ADR-0020): hand the caller leg off to the shared survey-IVR dialplan
    /// context so the caller can rate the call by DTMF. <see cref="VoiceTransferTarget.Value"/> is the
    /// survey id and <see cref="VoiceTransferTarget.Token"/> the Platform-minted voice-leg token.
    /// </summary>
    SurveyIvr,
}

/// <summary>
/// A blind-transfer destination: <see cref="Value"/> is the queue id, agent id, external number, or —
/// for <see cref="VoiceTransferKind.SurveyIvr"/> — the survey id. <see cref="Token"/> carries the
/// Platform-minted voice-leg token for a survey-IVR handoff (null for the other kinds).
/// </summary>
internal sealed record VoiceTransferTarget(VoiceTransferKind Kind, string Value, string? Token = null);

/// <summary>
/// Result of a transfer attempt — <see cref="Error"/> is a stable machine code on failure; <see cref="TrunkId"/> names
/// the resolved trunk on <c>trunk-not-dialable</c>.
/// </summary>
internal sealed record VoiceTransferOutcome(bool Accepted, string? Error, long? TrunkId = null);

internal interface IVoiceCallControlService
{
    Task<VoiceTransferOutcome> BlindTransferAsync(
        TenantId tenantId, EntityId conversationId, VoiceTransferTarget target, CancellationToken ct);
}

/// <summary>
/// Server-orchestrated blind transfer of a live voice call (3B.2c). The browser softphone is a single
/// SIP.js session and cannot REFER, so the transfer is an AMI <c>Redirect</c> on the CUSTOMER (trunk)
/// leg — the channel the bridge persisted as <c>Metadata["customerChannel"]</c> at connect. Redirecting
/// that leg pulls the customer out of the agent bridge and re-enters the dialplan; the agent's leg then
/// hangs up (the 3B.1 wrap-up flow takes over). Leader-gated through the same <c>voice:ami:owner:leader</c>
/// lease as <see cref="VoiceConversationBridge"/> so only one pod emits the AMI command cluster-wide.
/// </summary>
internal sealed partial class VoiceCallControlService : IVoiceCallControlService
{
    /// <summary>Dialplan context that dials <c>${TRANSFER_TARGET}</c> (the resolved agent endpoint).</summary>
    private const string TransferAgentContext = "transfer-agent";
    /// <summary>Channel variable the <c>[transfer-agent]</c> context dials.</summary>
    private const string TransferTargetVariable = "TRANSFER_TARGET";
    /// <summary>
    /// Shared outbound context (3B.2d) — dials <c>PJSIP/${TRUNK}/sip:${EXTEN}@${TRUNK_HOST}</c> with
    /// <c>${OUTBOUND_CALLERID}</c> as caller-ID number and name.
    /// </summary>
    private const string OutboundAgentContext = "outbound-agent";
    private const string TrunkVariable = "TRUNK";
    private const string TrunkHostVariable = "TRUNK_HOST";
    private const string OutboundCallerIdVariable = "OUTBOUND_CALLERID";
    /// <summary>Fixed extension in both <c>[stasis-queue]</c> and <c>[transfer-agent]</c> (external uses the number).</summary>
    private const string FixedExten = "s";
    /// <summary>
    /// csat-completion: the shared survey-IVR dialplan context the caller leg is redirected into to
    /// collect a DTMF CSAT rating (static + shared across tenants like <c>[stasis-queue]</c> /
    /// <c>[transfer-agent]</c>; per-tenant survey config comes from the queue <c>CsatConfig</c> +
    /// Realtime DB, NOT a per-tenant rendered file). Mirrors the Pro voice-adapter default
    /// <c>CsatVoiceOptions.SurveyIvrContext</c>.
    /// </summary>
    private const string SurveyIvrContext = "survey-ivr";
    /// <summary>Channel variable the <c>[survey-ivr]</c> context reads to resolve the active survey.</summary>
    private const string SurveyIdVariable = "SURVEY_ID";
    /// <summary>Channel variable carrying the Platform-minted voice-leg capture token.</summary>
    private const string SurveyTokenVariable = "SURVEY_TOKEN";

    private readonly IConversationStore _conversations;
    private readonly IQueueStore _queues;
    private readonly IAgentStore _agents;
    private readonly VerbaraServerPool _serverPool;
    private readonly DialableTrunkResolver _trunks;
    private readonly ITenantStore _tenants;
    private readonly IClusterLeader _leader;
    private readonly ILogger<VoiceCallControlService> _logger;

    public VoiceCallControlService(
        IConversationStore conversations,
        IQueueStore queues,
        IAgentStore agents,
        VerbaraServerPool serverPool,
        DialableTrunkResolver trunks,
        ITenantStore tenants,
        [FromKeyedServices(VoiceLeaderResources.AmiOwner)] IClusterLeader leader,
        ILogger<VoiceCallControlService> logger)
    {
        _conversations = conversations;
        _queues = queues;
        _agents = agents;
        _serverPool = serverPool;
        _trunks = trunks;
        _tenants = tenants;
        _leader = leader;
        _logger = logger;
    }

    public async Task<VoiceTransferOutcome> BlindTransferAsync(
        TenantId tenantId, EntityId conversationId, VoiceTransferTarget target, CancellationToken ct)
    {
        // Only the AMI-owner leader emits AMI side-effects (mirrors VoiceConversationBridge).
        if (!_leader.IsLeader)
            return new VoiceTransferOutcome(false, "not-leader");

        var conversation = await _conversations.GetByIdAsync(tenantId, conversationId, ct).ConfigureAwait(false);
        if (conversation is null || conversation.Channel != ChannelType.Voice)
            return new VoiceTransferOutcome(false, "not-a-voice-conversation");

        if (!conversation.Metadata.TryGetValue("customerChannel", out var channel) || string.IsNullOrEmpty(channel))
            return new VoiceTransferOutcome(false, "channel-unknown");

        var server = _serverPool.GetServer("primary");
        if (server is null)
            return new VoiceTransferOutcome(false, "ami-unavailable");

        // Resolve the destination, set the variable(s) the target context reads, then Redirect the
        // customer leg. Queue → [stasis-queue] (the inbound contract: QUEUE_NAME + exten s, CSAT mark cleared);
        // Agent → [transfer-agent] (dials TRANSFER_TARGET); External → [outbound-agent] (TRUNK + TRUNK_HOST +
        // OUTBOUND_CALLERID, exten = the dialed number — shared with click-to-dial 3B.2d);
        // SurveyIvr → [survey-ivr] (SURVEY_ID + SURVEY_TOKEN — csat-completion voice CSAT handoff). AMI
        // sends are best-effort (mirrors RealtimeStateBridge): a stale channel just leaves the call as-is.
        string context;
        var exten = FixedExten;
        switch (target.Kind)
        {
            case VoiceTransferKind.Queue:
            {
                var queue = await _queues.GetByIdAsync(tenantId, EntityId.From(target.Value), ct).ConfigureAwait(false);
                if (queue is null)
                    return new VoiceTransferOutcome(false, "queue-not-found");
                await SendVarAsync(server, channel, StasisInboundConsumer.QueueNameVariable, $"{tenantId.Value}-{queue.Name}", ct).ConfigureAwait(false);
                // csat-reaches-the-customer (design D-overlap): the Redirect re-enters [stasis-queue], so the CSAT mark
                // of the first queue is cleared first; a transferred call is never surveyed, whatever the target
                // queue's CSAT (cell 0.4, PLT-CSAT-07: the leftover mark surveyed an unmarked target queue).
                await SendVarAsync(server, channel, CsatQueueMark.OfferVariable, string.Empty, ct).ConfigureAwait(false);
                await SendVarAsync(server, channel, CsatQueueMark.QueueOptionsVariable, string.Empty, ct).ConfigureAwait(false);
                context = StasisInboundConsumer.StasisQueueContext;
                break;
            }
            case VoiceTransferKind.Agent:
            {
                var agent = await _agents.GetByIdAsync(tenantId, EntityId.From(target.Value), ct).ConfigureAwait(false);
                if (agent is null)
                    return new VoiceTransferOutcome(false, "agent-not-found");
                await SendVarAsync(server, channel, TransferTargetVariable, $"PJSIP/{tenantId.Value}-agent-{agent.AgentId.Value}", ct).ConfigureAwait(false);
                context = TransferAgentContext;
                break;
            }
            case VoiceTransferKind.External:
            {
                var number = DialNumber.Normalize(target.Value);
                if (string.IsNullOrEmpty(number))
                    return new VoiceTransferOutcome(false, "invalid-number");

                // Same trunk + tenant caller-ID resolution as click-to-dial (3B.2d.2), through the shared
                // resolver; a trunk with no dialable host is refused before any SetVar or Redirect, so the
                // customer stays bridged with the agent. Caller ID from the tenant setting (empty → the
                // dialplan clears CALLERID → the trunk default is presented).
                var resolution = await _trunks.ResolveAsync(tenantId, number, ct).ConfigureAwait(false);
                if (resolution.Kind == DialableTrunkResolutionKind.NoTrunk)
                    return new VoiceTransferOutcome(false, "no-trunk");
                if (resolution.Kind == DialableTrunkResolutionKind.NotDialable)
                    return new VoiceTransferOutcome(false, "trunk-not-dialable", resolution.TrunkId);
                var trunk = resolution.Target!;

                var tenant = await _tenants.GetAsync(tenantId.Value, ct).ConfigureAwait(false);
                var callerId = tenant?.Options.OutboundCallerId ?? "";
                await SendVarAsync(server, channel, TrunkVariable, trunk.EndpointId, ct).ConfigureAwait(false);
                await SendVarAsync(server, channel, TrunkHostVariable, trunk.Host, ct).ConfigureAwait(false);
                await SendVarAsync(server, channel, OutboundCallerIdVariable, callerId, ct).ConfigureAwait(false);
                context = OutboundAgentContext;
                exten = number;
                break;
            }
            case VoiceTransferKind.SurveyIvr:
            {
                // csat-completion (Platform/ADR-0020): set the survey id + the Platform-minted voice-leg
                // token the IVR reads, then Redirect the customer leg into the shared [survey-ivr] context.
                // Per-tenant survey config is resolved from the queue CsatConfig + Realtime DB inside the
                // dialplan — this handoff is tenant-agnostic in the shared context.
                if (string.IsNullOrEmpty(target.Value))
                    return new VoiceTransferOutcome(false, "invalid-survey");
                await SendVarAsync(server, channel, SurveyIdVariable, target.Value, ct).ConfigureAwait(false);
                await SendVarAsync(server, channel, SurveyTokenVariable, target.Token ?? string.Empty, ct).ConfigureAwait(false);
                context = SurveyIvrContext;
                break;
            }
            default:
                return new VoiceTransferOutcome(false, "unsupported-target");
        }

        // csat-reaches-the-customer (design D-overlap; spec "Transferred calls are not surveyed"): a transferred call is
        // never surveyed. The stamp is written before the Redirect, on a fresh read so a concurrent save of the bridge
        // is not overwritten; the survey step refuses a stamped conversation whatever path brought the caller there.
        var stamped = await _conversations.GetByIdAsync(tenantId, conversationId, ct).ConfigureAwait(false) ?? conversation;
        stamped.SetMetadata(VoiceConversationBridge.CsatTransferredKey, "true");
        await _conversations.SaveAsync(stamped, ct).ConfigureAwait(false);

        await server.Connection.SendActionAsync(
            new RedirectAction { Channel = channel, Context = context, Exten = exten, Priority = 1 },
            ct).ConfigureAwait(false);

        LogTransfer(conversationId.Value, target.Kind, target.Value);
        return new VoiceTransferOutcome(true, null);
    }

    private static async Task SendVarAsync(VerbaraServer server, string channel, string variable, string value, CancellationToken ct) =>
        await server.Connection.SendActionAsync(
            new SetVarAction { Channel = channel, Variable = variable, Value = value }, ct).ConfigureAwait(false);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[VOICE-XFER] Conversation {ConversationId} blind-transferred to {Kind} {Target}")]
    private partial void LogTransfer(string conversationId, VoiceTransferKind kind, string target);

}
