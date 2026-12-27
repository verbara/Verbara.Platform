using Verbara.Platform.Api.Services.OutboundTrunk;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.Dialer.Compliance;
using Verbara.Sdk.Pro.Dialer.Execution;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Result of an agent click-to-dial — <see cref="CorrelationId"/> is the tracked outbound Conversation id;
/// <see cref="TrunkId"/> names the resolved trunk on <c>trunk-not-dialable</c>.
/// </summary>
internal sealed record VoiceDialOutcome(bool Accepted, string? CorrelationId, string? Error, long? TrunkId = null);

/// <summary>The click-to-dial refusals of a restricted contact (contacts-writes-follow-their-permissions, design D10).</summary>
internal static class AgentDialCodes
{
    /// <summary>
    /// 409: the contact the dial names, or a contact holding the dialed number, is marked do-not-contact. No leg rings.
    /// </summary>
    public const string ContactDoNotContact = "contact-do-not-contact";

    /// <summary>
    /// 409: no such contact is marked, but one records its Voice consent as <c>false</c>. No leg rings.
    /// </summary>
    public const string ContactConsentWithdrawn = "contact-consent-withdrawn";
}

internal interface IAgentOutboundDialService
{
    Task<VoiceDialOutcome> DialAsync(
        TenantId tenantId, EntityId agentId, string toNumber, EntityId? contactId, CancellationToken ct);
}

/// <summary>
/// Agent click-to-dial (3B.2d): server-side AMI Originate of an outbound call, REUSING the Pro Dialer
/// stack (DNC compliance + outbound route→trunk resolution + the circuit-breaker/trunk-health
/// <see cref="OriginateExecutorBase"/>) rather than the browser <c>SimpleUser.call</c>, which would
/// bypass caller-ID, trunk selection, DNC, and call tracking. The Originate rings the AGENT's endpoint
/// as the A-leg (so the softphone rings and the agent answers), then the <c>[outbound-agent]</c>
/// dialplan dials the customer over the resolved trunk (<c>TRUNK</c> = its endpoint id <c>t-{id}</c>,
/// <c>TRUNK_HOST</c> = its dial host, from the shared <see cref="DialableTrunkResolver"/>) with the tenant
/// outbound caller ID. A trunk with no dialable host is refused (<c>trunk-not-dialable</c>) before any leg rings.
///
/// <para>The originated call is correlated back to a tracked Conversation by stamping
/// <c>VERBARA_OUTBOUND_ID = the pre-generated Conversation id</c> as a channel variable; the
/// <see cref="VoiceConversationBridge"/> reads it on <c>CallConnected</c> and links by id (no new
/// index/migration — 3B.2d.3). The Conversation row is created only AFTER a successful Originate, so a
/// rejected dial never leaves an orphan.</para>
///
/// <para>Leader-gated through the same <c>voice:ami:owner:leader</c> lease as the bridge/transfer so the
/// AMI side-effect is funneled through a single writer; on SMB single-host the only pod always holds it.
/// The DNC checker is OPTIONAL (only registered with the full dialer Postgres storage): a voice-only tenant
/// has none, so DNC fails open.</para>
/// </summary>
internal sealed partial class AgentOutboundDialService : IAgentOutboundDialService
{
    private const string OutboundAgentContext = "outbound-agent";
    private const string TenantVariable = "TENANT_ID";
    private const string AgentVariable = "AGENT_ID";
    private const string OutboundIdVariable = "VERBARA_OUTBOUND_ID";
    private const string TrunkVariable = "TRUNK";
    private const string TrunkHostVariable = "TRUNK_HOST";
    private const string CallerIdVariable = "OUTBOUND_CALLERID";
    private const string PrimaryNode = "primary";
    private const long OriginateTimeoutMs = 30_000;

    /// <summary>
    /// The most contacts the number side reads. Restricted contacts sort first, so a shorter list never drops one that
    /// changes the answer (design D10).
    /// </summary>
    internal const int NumberMatchLimit = 50;

    private readonly IConversationStore _conversations;
    private readonly IAgentCapacityService _capacity;
    private readonly IContactIdentityResolver _contacts;
    private readonly IContactStore _contactStore;
    private readonly IAgentStore _agents;
    private readonly ITenantStore _tenants;
    private readonly OriginateExecutorBase _originate;
    private readonly DialableTrunkResolver _trunks;
    private readonly DncCheckerBase? _dnc;
    private readonly IClusterLeader _leader;
    private readonly IClock _clock;
    private readonly ILogger<AgentOutboundDialService> _logger;

    public AgentOutboundDialService(
        IConversationStore conversations,
        IAgentCapacityService capacity,
        IContactIdentityResolver contacts,
        IContactStore contactStore,
        IAgentStore agents,
        ITenantStore tenants,
        OriginateExecutorBase originate,
        DialableTrunkResolver trunks,
        DncCheckerBase? dnc,
        IClusterLeader leader,
        IClock clock,
        ILogger<AgentOutboundDialService> logger)
    {
        _conversations = conversations;
        _capacity = capacity;
        _contacts = contacts;
        _contactStore = contactStore;
        _agents = agents;
        _tenants = tenants;
        _originate = originate;
        _trunks = trunks;
        _dnc = dnc;
        _leader = leader;
        _clock = clock;
        _logger = logger;
    }

    public async Task<VoiceDialOutcome> DialAsync(
        TenantId tenantId, EntityId agentId, string toNumber, EntityId? contactId, CancellationToken ct)
    {
        // Single-writer AMI gate (mirrors VoiceConversationBridge / VoiceCallControlService).
        if (!_leader.IsLeader)
            return new VoiceDialOutcome(false, null, "not-leader");

        var number = DialNumber.Normalize(toNumber);
        if (string.IsNullOrEmpty(number))
            return new VoiceDialOutcome(false, null, "invalid-number");
        var numberLast4 = LastFourOf(number);

        var agent = await _agents.GetByIdAsync(tenantId, agentId, ct).ConfigureAwait(false);
        if (agent is null)
            return new VoiceDialOutcome(false, null, "agent-not-found");

        // DNC compliance. Optional resolver (only with dialer Postgres); a store error fails OPEN so a
        // transient outage never blocks dialing — the explicit blocked==true is the only hard stop.
        if (_dnc is not null)
        {
            try
            {
                var blocked = await _dnc.IsBlockedAsync(tenantId.Value, number, dncListId: null, checkGlobal: true, ct).ConfigureAwait(false);
                if (blocked)
                    return new VoiceDialOutcome(false, null, "dnc-blocked");
            }
            catch (Exception ex)
            {
                LogDncFailed(numberLast4, ex.Message);
            }
        }

        // A contact who asked not to be contacted, or who said no to calls, is not rung: the contact the dial names and
        // every contact holding the dialed number are checked. Nothing is created, and a store error fails the dial.
        var restriction = await ContactRestrictionAsync(tenantId, number, contactId, ct).ConfigureAwait(false);
        if (restriction is not null)
            return new VoiceDialOutcome(false, null, restriction);

        // The tenant's outbound route trunk, else the default trunk by name; refused before any leg rings when
        // the trunk names no host.
        var resolution = await _trunks.ResolveAsync(tenantId, number, ct).ConfigureAwait(false);
        if (resolution.Kind == DialableTrunkResolutionKind.NoTrunk)
            return new VoiceDialOutcome(false, null, "no-trunk");
        if (resolution.Kind == DialableTrunkResolutionKind.NotDialable)
            return new VoiceDialOutcome(false, null, "trunk-not-dialable", resolution.TrunkId);
        var target = resolution.Target!;

        // Caller ID: the tenant outbound setting (3B.2d.1). Empty → the dialplan clears CALLERID and the
        // trunk's own default is presented.
        var tenant = await _tenants.GetAsync(tenantId.Value, ct).ConfigureAwait(false);
        var callerId = tenant?.Options.OutboundCallerId ?? "";

        // Resolve/create the dialed contact (reuse the inbound identity resolver) unless one was given.
        var resolvedContactId = contactId;
        if (resolvedContactId is null)
        {
            var contact = await _contacts.ResolveAsync(tenantId, new ChannelAddress(ChannelType.Voice, number), ct).ConfigureAwait(false);
            resolvedContactId = contact.ContactId;
        }

        // The Conversation id IS the correlation id stamped on the Originate — the bridge links by id
        // (3B.2d.3). Generated up front so the channel var carries it; the row is persisted only after a
        // successful Originate so a rejected dial leaves no orphan.
        var conversationId = EntityId.New();

        var action = new OriginateAction
        {
            Channel = $"PJSIP/{tenantId.Value}-agent-{agentId.Value}",
            Context = OutboundAgentContext,
            Exten = number,
            Priority = 1,
            IsAsync = true,
            Timeout = OriginateTimeoutMs,
        };
        action.SetVariable(TenantVariable, tenantId.Value);
        action.SetVariable(AgentVariable, agentId.Value);
        action.SetVariable(OutboundIdVariable, conversationId.Value);
        action.SetVariable(TrunkVariable, target.EndpointId);
        action.SetVariable(TrunkHostVariable, target.Host);
        action.SetVariable(CallerIdVariable, callerId);

        OriginateResult result;
        try
        {
            result = await _originate.ExecuteAsync(action, PrimaryNode, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogOriginateFailed(conversationId.Value, ex.Message);
            return new VoiceDialOutcome(false, null, "originate-failed");
        }

        if (!result.Success)
            return new VoiceDialOutcome(false, null, result.ErrorMessage ?? "originate-rejected");

        var conversation = new Conversation
        {
            ConversationId = conversationId,
            TenantId = tenantId,
            ContactId = resolvedContactId.Value,
            Channel = ChannelType.Voice,
            State = ConversationState.Active,
            Owner = new ConversationOwner(ConversationOwnerKind.Agent, agentId),
            CreatedAt = _clock.UtcNow,
        };
        conversation.SetMetadata("direction", "outbound");

        // The call's voice unit is reserved BEFORE the Conversation is saved Active: the persistent capacity
        // service rebuilds its load from the saved Active Conversations on its first use after a restart, so a
        // reservation made after this save would be counted twice (#360). The bridge's hangup releases it.
        var reserved = await ReserveCapacityAsync(tenantId, agentId).ConfigureAwait(false);
        try
        {
            await _conversations.SaveAsync(conversation, ct).ConfigureAwait(false);
        }
        catch
        {
            if (reserved)
                await ReleaseCapacityAsync(tenantId, agentId).ConfigureAwait(false);
            throw;
        }

        LogDial(conversationId.Value, agentId.Value, numberLast4);
        return new VoiceDialOutcome(true, conversationId.Value, null);
    }

    /// <summary>
    /// <see cref="AgentDialCodes.ContactDoNotContact"/> when any checked contact is marked do-not-contact, else
    /// <see cref="AgentDialCodes.ContactConsentWithdrawn"/> when any records its Voice consent as <c>false</c>, else
    /// <c>null</c>. An absent Voice answer or a recorded <c>true</c> refuses nothing. Store errors are not caught.
    /// </summary>
    private async Task<string?> ContactRestrictionAsync(
        TenantId tenantId, string number, EntityId? contactId, CancellationToken ct)
    {
        var named = contactId is null
            ? null
            : await _contactStore.GetByIdAsync(tenantId, contactId.Value, ct).ConfigureAwait(false);
        var holders = await _contactStore.FindAllByChannelAddressAsync(tenantId, ChannelType.Voice, number, NumberMatchLimit, ct)
            .ConfigureAwait(false);

        var consentWithdrawn = false;
        foreach (var contact in named is null ? holders : holders.Prepend(named))
        {
            if (contact.DoNotContact)
                return AgentDialCodes.ContactDoNotContact;
            if (contact.ChannelConsent.TryGetValue(ChannelType.Voice, out var consented) && !consented)
                consentWithdrawn = true;
        }

        return consentWithdrawn ? AgentDialCodes.ContactConsentWithdrawn : null;
    }

    /// <summary>Best-effort: the Originate already succeeded, so a capacity failure is logged, never thrown.</summary>
    private async Task<bool> ReserveCapacityAsync(TenantId tenantId, EntityId agentId)
    {
        try
        {
            await _capacity.ReserveAsync(tenantId, agentId, ChannelType.Voice, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCapacityFailed(agentId.Value, "reserve", ex.Message);
            return false;
        }
    }

    private async Task ReleaseCapacityAsync(TenantId tenantId, EntityId agentId)
    {
        try
        {
            await _capacity.ReleaseAsync(tenantId, agentId, ChannelType.Voice, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCapacityFailed(agentId.Value, "release", ex.Message);
        }
    }

    /// <summary>
    /// What a dial log says of the dialed number: its last four digits when it has five digits or more, otherwise nothing,
    /// because four digits or fewer would be the whole number. Only digits count, so a <c>+</c> or a separator does not.
    /// </summary>
    internal static string LastFourOf(string dialNumber)
    {
        var digits = string.Concat(dialNumber.Where(char.IsAsciiDigit));
        return digits.Length < 5 ? string.Empty : digits[^4..];
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-DIAL] Capacity {Operation} for agent {AgentId} failed: {Reason}")]
    private partial void LogCapacityFailed(string agentId, string operation, string reason);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[VOICE-DIAL] Conversation {ConversationId}: agent {AgentId} dialing {NumberLast4}")]
    private partial void LogDial(string conversationId, string agentId, string numberLast4);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-DIAL] DNC check for {NumberLast4} failed (failing open): {Reason}")]
    private partial void LogDncFailed(string numberLast4, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-DIAL] Originate for pending conversation {ConversationId} threw: {Reason}")]
    private partial void LogOriginateFailed(string conversationId, string reason);
}
