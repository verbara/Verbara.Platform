using System.Diagnostics.Metrics;
using System.Globalization;
using Verbara.Platform.Api.Services.SupervisorListen;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Typification;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using Microsoft.Extensions.DependencyInjection;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Projects the live AMI call-session pipeline (<see cref="ICallSessionManager"/>) onto
/// first-class voice <c>Conversation</c>s (Phase 3B.0). For an inbound queue call it:
/// <list type="number">
///   <item>resolves the owning tenant from the <c>TENANT_ID</c> channel variable via an AMI
///   <c>GetVar</c> on the inbound trunk leg (the Phase-2.4 contract) and stamps it onto the
///   live <see cref="CallSession.TenantId"/> hook — fail-closed if unresolved;</item>
///   <item>resolves/creates the calling contact and creates a tracked voice Conversation,
///   idempotent per call via the Asterisk <c>LinkedId</c> (<see cref="Conversation.VoiceLinkedId"/>);</item>
///   <item>follows the call lifecycle (Queued → Offered → Active on answer; → WrapUp / Abandoned
///   on hangup), assigns the answering agent as owner, reserves/releases voice capacity, and
///   drives the agent presence Available → Busy → ACW transitions (ACW auto-pauses the realtime
///   queue member via <see cref="RealtimeStateBridge"/>).</item>
/// </list>
///
/// <para><b>Warm-standby, leader-emit (the AMI broadcast contract):</b> every pod's
/// <see cref="ICallSessionManager"/> observes the same broadcast AMI stream, so each handler
/// short-circuits unless this pod holds the <see cref="VoiceLeaderResources.AmiOwner"/> lease.
/// Only the leader emits side-effects (and stamps the tenant), so they happen exactly once
/// cluster-wide with no cold-start gap on failover. The per-call <c>voice_linked_id</c> unique
/// index (migration 027) is the failover safety net behind this gate. On SMB single-host the
/// lease is always held by the only pod, so correctness is free.</para>
///
/// <para><b>Lease acquisition (call-records-are-written-once D5):</b> a standby stamps no tenant, so on the
/// lease's false-to-true edge (read every <see cref="LeaderPollInterval"/>) the bridge stamps each live, tenant-less
/// mirror session by its LinkedId — the Conversation the previous leader created, else the trunk leg's
/// <c>TENANT_ID</c> — once per acquisition, never per renewal.</para>
///
/// <para><b>StopHost safety:</b> the subscription's <c>OnNext</c> is synchronous and never throws
/// (fire-and-forget into a fully-guarded async handler), so an event-handling fault can never
/// bubble out and trip <c>BackgroundServiceExceptionBehavior.StopHost</c>.</para>
/// </summary>
internal sealed partial class VoiceConversationBridge : IHostedService, IDisposable
{
    private const string TenantVariable = "TENANT_ID";
    /// <summary>Channel var the dial service stamps on an outbound Originate (= the tracked Conversation id).</summary>
    private const string OutboundIdVariable = "VERBARA_OUTBOUND_ID";
    /// <summary>
    /// Channel var the Stasis consumer stamps with the inbound DID/queue reason taxonomy path
    /// (JSON array of node Codes) for Typification P1 implicit voice capture. Read here via AMI
    /// <c>GetVar</c> when the Conversation is created and persisted as <c>Metadata["reasonPath"]</c>.
    /// </summary>
    private const string ReasonVariable = "VERBARA_REASON";
    /// <summary>
    /// Channel var Pro's dialer sets on every campaign originate (the campaign's id). Read at
    /// <c>CallStarted</c> on the originated leg and stamped on the session under <see cref="CampaignIdKey"/>,
    /// so the queue path marks the campaign call's Conversation (design D10).
    /// </summary>
    private const string CampaignVariable = "DIALER_CAMPAIGN_ID";
    /// <summary>
    /// Channel var Pro's dialer sets on every campaign originate: the normalized number it dialed, i.e. the
    /// customer. The session's caller id is the campaign's own outbound number (or empty), never the customer's.
    /// </summary>
    private const string DialedNumberVariable = "DIALER_NUMBER";
    /// <summary>
    /// Session and Conversation metadata key of the campaign id. The Conversation key is the one the
    /// typification resolver reads (<c>DefaultTypificationResolver</c>).
    /// </summary>
    private const string CampaignIdKey = "campaignId";
    /// <summary>Session metadata key of a campaign call's dialed number (read from <see cref="DialedNumberVariable"/>).</summary>
    private const string DialedNumberKey = "dialedNumber";
    /// <summary>
    /// Channel var Pro's dialer sets on every campaign originate: the dialer contact the call was placed for
    /// (dialer-honours-dnc-callbacks-and-agent-dispositions, design D4).
    /// </summary>
    private const string DialerContactVariable = "DIALER_CONTACT_ID";
    /// <summary>Channel var Pro's dialer sets on every campaign originate: the originate's action id (Pro/ADR-0021).</summary>
    private const string DialerActionVariable = "DIALER_ACTION_ID";
    /// <summary>
    /// Session and Conversation metadata key of the dialer contact id; the typify endpoint hands it to the dialer with
    /// the action id (design D4, D5).
    /// </summary>
    internal const string DialerContactIdKey = "dialerContactId";
    /// <summary>Session and Conversation metadata key of the originate's action id, the key of the dialer's disposition.</summary>
    internal const string DialerActionIdKey = "dialerActionId";
    /// <summary>
    /// Session metadata key of the <see cref="OutboundIdVariable"/> value read at <c>CallStarted</c>: the Conversation the
    /// call's leg names. The queue path links that Conversation instead of creating one (#759).
    /// </summary>
    private const string OutboundConversationIdKey = "outboundConversationId";

    private readonly ICallSessionManager _sessions;
    private readonly VerbaraServerPool _serverPool;
    private readonly IConversationStore _conversations;
    private readonly IContactIdentityResolver _contacts;
    private readonly IContactStore _contactStore;
    private readonly IAgentStore _agents;
    private readonly IQueueStore _queues;
    private readonly IAgentCapacityService _capacity;
    private readonly PlatformEventBus _eventBus;
    private readonly IClusterLeader _leader;
    private readonly IClock _clock;
    private readonly ILogger<VoiceConversationBridge> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Meter _meter;
    private readonly Counter<long> _agentCauseWaitExpired;

    /// <summary>Meter carrying <c>csat.voice.agent_cause_wait_expired</c> (csat-reaches-the-customer, design D-voice-moment).</summary>
    public const string MeterName = "Verbara.Platform.Voice.Csat";

    /// <summary>
    /// The longest the survey step waits on the agent leg's verdict (csat-reaches-the-customer, ruling 2026-12-04):
    /// about 20 times the measured maximum (the cause appears at most 23.1 ms after <c>StasisStart(csat)</c>,
    /// <c>PLT-CSAT-04</c>; at most 9.93 ms under one core, <c>PLT-CSAT-09</c>).
    /// </summary>
    internal static readonly TimeSpan AgentCauseWaitBound = TimeSpan.FromMilliseconds(500);

    /// <summary>How often the survey step reads the agent leg while it waits: at most every 5 ms.</summary>
    internal static readonly TimeSpan AgentCausePollInterval = TimeSpan.FromMilliseconds(5);

    /// <summary>Conversation metadata key a blind transfer stamps (design D-overlap); the survey step refuses such a call.</summary>
    internal const string CsatTransferredKey = "csatTransferred";

    // Serializes the handling of events for the SAME call: OnNext fans out fire-and-forget async
    // handlers that interleave at await points, so without this a Connected/Ended pair for one call
    // could clobber each other's Conversation save. A FIXED stripe pool (indexed by SessionId hash)
    // — not a per-SessionId dictionary — never grows, needs no per-call cleanup, and has no
    // dispose/release race; the only cost is rare, harmless contention between unrelated calls that
    // hash to the same stripe. Disposed once with the bridge.
    private const int CallLockStripes = 64;
    private readonly SemaphoreSlim[] _callLocks =
        [.. Enumerable.Range(0, CallLockStripes).Select(_ => new SemaphoreSlim(1, 1))];
    private IDisposable? _subscription;

    /// <summary>
    /// How often the bridge reads the voice leader lease to notice its acquisition on a quiet replica (design D5); the
    /// event store reads its writer delegate at the same interval (Pro <c>EventStoreOptions.WriterPollInterval</c>).
    /// </summary>
    internal static readonly TimeSpan LeaderPollInterval = TimeSpan.FromSeconds(1);
    private ITimer? _leaderPoll;
    private int _wasLeader;
    private int _leaderPollRunning;

    private SemaphoreSlim CallLockFor(string sessionId) =>
        _callLocks[(int)((uint)sessionId.GetHashCode() % (uint)CallLockStripes)];

    public VoiceConversationBridge(
        ICallSessionManager sessions,
        VerbaraServerPool serverPool,
        IConversationStore conversations,
        IContactIdentityResolver contacts,
        IContactStore contactStore,
        IAgentStore agents,
        IQueueStore queues,
        IAgentCapacityService capacity,
        PlatformEventBus eventBus,
        [FromKeyedServices(VoiceLeaderResources.AmiOwner)] IClusterLeader leader,
        IClock clock,
        ILogger<VoiceConversationBridge> logger,
        TimeProvider? timeProvider = null,
        IMeterFactory? meterFactory = null)
    {
        _sessions = sessions;
        _serverPool = serverPool;
        _conversations = conversations;
        _contacts = contacts;
        _contactStore = contactStore;
        _agents = agents;
        _queues = queues;
        _capacity = capacity;
        _eventBus = eventBus;
        _leader = leader;
        _clock = clock;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _meter = meterFactory is null ? new Meter(MeterName) : meterFactory.Create(MeterName);
        _agentCauseWaitExpired = _meter.CreateCounter<long>(
            "csat.voice.agent_cause_wait_expired", unit: "{call}",
            description: "Marked calls whose survey step found neither the agent leg's hangup cause nor its departure within the 500 ms wait; surveyed as not abnormal.");
    }

    public Task StartAsync(CancellationToken ct)
    {
        _subscription = _sessions.Events.Subscribe(OnEvent);
        _leaderPoll = _timeProvider.CreateTimer(
            static state => ((VoiceConversationBridge)state!).OnLeaderPoll(), this, LeaderPollInterval, LeaderPollInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        _leaderPoll?.Dispose();
        _subscription?.Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _leaderPoll?.Dispose();
        _subscription?.Dispose();
        foreach (var stripe in _callLocks)
            stripe.Dispose();
        _meter.Dispose();
    }

    // Synchronous, never-throwing OnNext: dispatches a fully-guarded async handler.
    // This runs on the Sdk's thread with the call's lock held, and so does HandleEventAsync's synchronous prefix,
    // up to its first real suspension. That prefix must never wait for another thread on the same call, and must
    // never call back synchronously into the session engine: either one deadlocks the call. Today it is lock-free
    // reads plus `await gate.WaitAsync()`; a blocking `gate.Wait()` there is the failure this rule exists to stop.
    internal void OnEvent(SessionDomainEvent evt) => _ = HandleEventAsync(evt);

    /// <summary>
    /// Reads the voice leader lease and, on its false-to-true edge only, stamps the live mirror sessions
    /// (<see cref="StampLiveSessionsAsync"/>): once per acquisition, never per renewal. A lost lease re-arms the edge.
    /// The leader poll calls it every <see cref="LeaderPollInterval"/>; internal so a test drives an edge directly.
    /// </summary>
    internal async Task ObserveLeadershipAsync()
    {
        var isLeader = _leader.IsLeader;
        var wasLeader = Interlocked.Exchange(ref _wasLeader, isLeader ? 1 : 0) == 1;
        if (!isLeader || wasLeader)
            return;

        await StampLiveSessionsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// call-records-are-written-once design D5: the replica that just acquired the voice leader lease was a standby, so
    /// none of its mirror sessions carries a tenant (only the leader stamps one). Each live, tenant-less mirror is stamped
    /// by its LinkedId from the Conversation the previous leader created (the cross-tenant lookup the hangup path uses),
    /// else, for a call born in the lease gap, from its trunk leg's <c>TENANT_ID</c> through the same fail-closed read
    /// the queue path uses (round 12 F1). A mirror with neither stays tenant-less and is logged, never guessed. Runs
    /// under the call's stripe lock, as the event handlers do.
    /// </summary>
    private async Task StampLiveSessionsAsync()
    {
        var sessions = _sessions.ActiveSessions
            .Where(s => string.IsNullOrEmpty(s.TenantId) && VoiceCallTenant.IsLive(s))
            .ToList();
        LogAcquisitionStamp(sessions.Count);

        foreach (var session in sessions)
        {
            var gate = CallLockFor(session.SessionId);
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!string.IsNullOrEmpty(session.TenantId))
                    continue; // an event handler stamped it while this pass waited

                var conversation = await _conversations
                    .FindByVoiceLinkedIdAcrossTenantsAsync(session.LinkedId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (conversation is not null)
                {
                    session.TenantId = conversation.TenantId.Value;
                    continue;
                }

                if (await ResolveTenantAsync(session).ConfigureAwait(false) is null)
                    LogMirrorLeftTenantless(session.SessionId, session.LinkedId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogAcquisitionStampFailed(session.SessionId, session.LinkedId, ex.Message, ex);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    // The leader poll's callback: one pass at a time, never throws onto the timer thread.
    private void OnLeaderPoll()
    {
        if (Interlocked.Exchange(ref _leaderPollRunning, 1) == 1)
            return;
        _ = RunLeaderPollAsync();
    }

    private async Task RunLeaderPollAsync()
    {
        try
        {
            await ObserveLeadershipAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogLeaderPollFailed(ex.Message, ex);
        }
        finally
        {
            Volatile.Write(ref _leaderPollRunning, 0);
        }
    }

    internal async Task HandleEventAsync(SessionDomainEvent evt)
    {
        // Warm-standby leader-emit gate: only the AMI-owner pod produces side-effects.
        if (!_leader.IsLeader)
            return;

        // Lifecycle events the voice projection follows. CallStarted is the OUTBOUND hook: an agent
        // click-to-dial (3B.2d) is NOT a queue call, and its CallStarted on the originating (agent) channel
        // is the one moment that leg is live and carries the VERBARA_OUTBOUND_ID correlation var. Sdk 2.10.1
        // raises no CallConnected for a click-to-dial; from Sdk 2.11.0 it raises one that names no member,
        // a no-op here because the dial service created that Conversation already Active.
        var isLifecycle = evt is CallStartedEvent or CallQueuedEvent or CallConnectedEvent or CallEndedEvent;
        if (!isLifecycle)
            return;

        var gate = CallLockFor(evt.SessionId);
        var acquired = false;
        try
        {
            await gate.WaitAsync().ConfigureAwait(false);
            acquired = true;
            switch (evt)
            {
                case CallStartedEvent started:
                    await OnCallStartedAsync(started).ConfigureAwait(false);
                    break;
                case CallQueuedEvent queued:
                    await OnCallQueuedAsync(queued).ConfigureAwait(false);
                    break;
                case CallConnectedEvent connected:
                    await OnCallConnectedAsync(connected).ConfigureAwait(false);
                    break;
                case CallEndedEvent ended:
                    await OnCallEndedAsync(ended).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            LogHandlerError(evt.GetType().Name, evt.SessionId, ex.Message, ex);
        }
        finally
        {
            if (acquired)
                gate.Release();
        }
    }

    /// <summary>Inbound call entered the Asterisk queue — create the tracked voice Conversation.</summary>
    private async Task OnCallQueuedAsync(CallQueuedEvent evt)
    {
        var session = _sessions.GetById(evt.SessionId);
        if (session is null || session.Direction != CallDirection.Inbound)
            return;

        var tenant = await ResolveTenantAsync(session).ConfigureAwait(false);
        if (string.IsNullOrEmpty(tenant))
        {
            LogTenantUnresolved(evt.SessionId);
            return; // fail-closed: never create a Conversation without the real tenant
        }

        var tenantId = new TenantId(tenant);

        // Idempotent per call (LinkedId): a re-emission for the same physical call is a no-op. For a W5b
        // callback-rescue call this normally finds the Conversation CallbackOriginator saved before its Originate,
        // which the preceding CallStarted → LinkOutboundCallAsync stamped (CallStarted precedes CallQueued, and the
        // per-session stripe lock preserves that order).
        var existing = await _conversations.FindByVoiceLinkedIdAsync(tenantId, session.LinkedId, CancellationToken.None).ConfigureAwait(false);
        if (existing is not null)
            return;

        // A call whose leg names a Conversation in VERBARA_OUTBOUND_ID never gets a second one (#759): when CallStarted
        // found no row to link, the queue entry links the named Conversation now, or creates nothing if it is gone.
        if (OutboundConversationIdOf(session) is { } outboundId)
        {
            await LinkNamedConversationAsync(tenantId, session, outboundId).ConfigureAwait(false);
            return;
        }

        // A rescue call names its rescue row in its own linked id too, so a CallStarted read that missed never gives the call
        // a second Conversation, on the contact of the caller id its leg announces (rescue-callback-follow-ups design D12).
        if (RescueDialEntry.RescueIdOf(session.LinkedId) is { } rescueId)
        {
            await LinkNamedConversationAsync(tenantId, session, rescueId.Value).ConfigureAwait(false);
            return;
        }

        // The caller leg: the inbound trunk leg, or a campaign call's originated trunk leg. The tenant
        // resolution read TENANT_ID off it, and the reason and dialer vars ride alongside it.
        var callerChannel = session.Participants.FirstOrDefault(p => p.Role == ParticipantRole.Caller)?.Channel;

        // A campaign call (stamped at CallStarted) belongs to the customer the campaign dialed. Its caller
        // id is the campaign's own outbound number or empty (copied once at Newchannel), so the contact is
        // resolved from DIALER_NUMBER, as click-to-dial resolves its dialed number (design D10). A read that
        // yields nothing falls back to the caller-id rule below, with one Warning.
        var campaignId = CampaignIdOf(session);
        string? dialedNumber = null;
        if (campaignId is not null)
        {
            if (!string.IsNullOrEmpty(callerChannel))
                dialedNumber = await ReadChannelVarAsync(callerChannel, DialedNumberVariable).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(dialedNumber))
                session.SetMetadata(DialedNumberKey, dialedNumber);
            else
            {
                dialedNumber = null;
                LogCampaignDialedNumberUnread(evt.SessionId, campaignId, tenant);
            }
        }

        // Withheld / anonymous caller-id (CLIR) has no number to identify the caller. By design for
        // 3B.0 these calls share one per-tenant "anonymous" voice Contact (the conventional CCaaS
        // bucket) — the Conversations stay distinct (correlated by the per-call voice_linked_id), only
        // the contact identity is shared. Per-caller separation for withheld-CID is deferred to 3B.1
        // (screen-pop / contact UX). Tenant-scoped, so no cross-tenant bleed. The address is the shared sentinel of
        // SharedContactAddresses, so the read rule never opens one caller's call to another's agent (design D18). A
        // withheld number also arrives as a placeholder instead of an empty caller id (Asterisk's "<unknown>", a
        // carrier's "Restricted"/"Unavailable"/"Private"); VoiceCallerAddressOf maps those to the same sentinel, so
        // none of them becomes a second tenant-wide contact the read rule would open (review round 1).
        var callerNumber = dialedNumber ?? SharedContactAddresses.VoiceCallerAddressOf(session.CallerIdNum);
        var contact = await _contacts.ResolveAsync(tenantId, new ChannelAddress(ChannelType.Voice, callerNumber), CancellationToken.None).ConfigureAwait(false);

        var conversation = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = tenantId,
            ContactId = contact.ContactId,
            Channel = ChannelType.Voice,
            State = ConversationState.Queued,
            CreatedAt = _clock.UtcNow,
            VoiceLinkedId = session.LinkedId,
        };

        // Typification P1 implicit voice capture: read the reason taxonomy path the Stasis consumer
        // pushed onto the caller leg's VERBARA_REASON channel var and stamp it onto the fresh
        // Conversation. Best-effort — a missing var / AMI failure simply leaves reasonPath unstamped
        // (the disposition form falls back to a manual reason). Folded into the create's SaveAsync so
        // the metadata and the row commit atomically. The caller leg is the same channel the tenant
        // resolution read TENANT_ID from (the inbound trunk leg), so the reason var rides alongside it.
        if (!string.IsNullOrEmpty(callerChannel))
        {
            var reasonPath = await ResolveReasonFromChannelAsync(callerChannel, CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(reasonPath))
                conversation.SetMetadata(TypificationMetadataKeys.ReasonPath, reasonPath);
        }

        // The campaign mark rides the same create SaveAsync; it also selects the campaign's typification binding.
        // The dialer's contact id and action id ride with it, both or neither: without them a typification of this
        // Conversation cannot reach the dialer (design D4), which is logged once.
        if (campaignId is not null)
        {
            conversation.SetMetadata(CampaignIdKey, campaignId);
            var dialerContactId = MetadataOf(session, DialerContactIdKey);
            var dialerActionId = MetadataOf(session, DialerActionIdKey);
            if (dialerContactId is not null && dialerActionId is not null)
            {
                conversation.SetMetadata(DialerContactIdKey, dialerContactId);
                conversation.SetMetadata(DialerActionIdKey, dialerActionId);
            }
            else
            {
                LogCampaignDialerIdsUnread(evt.SessionId, campaignId, tenant);
            }
        }

        await _conversations.SaveAsync(conversation, CancellationToken.None).ConfigureAwait(false);

        _eventBus.Publish(new ConversationStateChangedEvent(tenant, conversation.ConversationId.Value, "", nameof(ConversationState.Queued)));
        LogConversationCreated(conversation.ConversationId.Value, tenant, session.LinkedId);
    }

    /// <summary>Agent answered — advance the Conversation to Active, assign the owner, reserve capacity, go Busy.</summary>
    private async Task OnCallConnectedAsync(CallConnectedEvent evt)
    {
        var session = _sessions.GetById(evt.SessionId);
        if (session is null || session.Direction != CallDirection.Inbound)
            return;

        var tenant = await ResolveTenantAsync(session).ConfigureAwait(false);
        if (string.IsNullOrEmpty(tenant))
            return;

        var tenantId = new TenantId(tenant);
        var agentId = ExtractAgentId(tenant, evt.AgentInterface); // the notification's member, never the session's latest

        var conversation = await _conversations.FindByVoiceLinkedIdAsync(tenantId, session.LinkedId, CancellationToken.None).ConfigureAwait(false);
        if (conversation is null)
        {
            // A connection whose notification names no member and has no tracked Conversation (an untracked inbound
            // Dial) is expected noise, so it is Debug. One that names a member, parseable or not, is still a Warning.
            if (string.IsNullOrEmpty(evt.AgentInterface))
                LogConnectionWithoutMemberUntracked(evt.SessionId);
            else
                LogConversationMissing(evt.SessionId, nameof(CallConnectedEvent));
            return;
        }

        // Since Sdk 2.7.0 (Verbara.Sdk#377) a CallConnectedEvent marks a connection, not a call, so a call can
        // raise several — a re-queued call taken again, the return of a blind transfer (no member), and
        // from Sdk 2.11.0 a member-less answer such as a click-to-dial's — and a leadership failover can
        // re-deliver any of them. The Queued→Offered→Active advance is the once-per-call signal: only the
        // delivery that makes the Conversation Active moves the state, so gating the owner-assign + persist
        // + capacity-reserve + Busy on it keeps them idempotent and makes the Owner the first connection's
        // member.
        var oldState = conversation.State;
        if (ConversationStateMachine.CanTransition(conversation.State, ConversationState.Offered))
            conversation.TransitionTo(ConversationState.Offered);
        if (ConversationStateMachine.CanTransition(conversation.State, ConversationState.Active))
            conversation.TransitionTo(ConversationState.Active);
        var becameActive = oldState != ConversationState.Active && conversation.State == ConversationState.Active;
        if (!becameActive)
            return; // re-delivered / out-of-order Connected for an already-active call → no-op

        if (agentId is { } owner)
            conversation.Owner = new ConversationOwner(ConversationOwnerKind.Agent, owner);
        // Persist the customer (trunk) leg channel so a blind transfer (3B.2c) can Redirect the right
        // leg later — survives a leadership failover because it lives on the Conversation, not the pod.
        var callerChannel = session.Participants.FirstOrDefault(p => p.Role == ParticipantRole.Caller)?.Channel;
        if (!string.IsNullOrEmpty(callerChannel))
            conversation.SetMetadata("customerChannel", callerChannel);
        // csat-reaches-the-customer (design D-queue-link): the CSAT queue of a voice call is the queue its first
        // connection answers, stamped once and never overwritten. QueueId stays the store's to write.
        if (!conversation.Metadata.ContainsKey(CsatQueueResolver.VoiceStampKey)
            && await ResolveCsatQueueStampAsync(tenantId, tenant, evt.QueueName).ConfigureAwait(false) is { } csatQueueId)
            conversation.SetMetadata(CsatQueueResolver.VoiceStampKey, csatQueueId.Value);
        conversation.UpdatedAt = _clock.UtcNow;

        // Reserve BEFORE the Active row is saved, as the switchboard does: the persistent capacity service
        // rebuilds its load from the saved Active Conversations on its first use after a restart, and a
        // reservation that runs after this save would be counted by that rebuild and again by itself (#360).
        var reserved = agentId is { } reservingAgent && await ReserveCapacityAsync(tenantId, reservingAgent).ConfigureAwait(false);
        try
        {
            await _conversations.SaveAsync(conversation, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The call never became Active in the store, so it holds no unit: undo the reservation.
            if (reserved && agentId is { } unreserved)
                await ReleaseCapacityAsync(tenantId, unreserved).ConfigureAwait(false);
            throw;
        }
        _eventBus.Publish(new ConversationStateChangedEvent(tenant, conversation.ConversationId.Value, oldState.ToString(), conversation.State.ToString()));

        if (agentId is { } activeAgent)
        {
            // Agent-targeted screen-pop (3B.1): tenant-broadcast, the client filters by AgentId
            // (isForCurrentAgent). Carries the contact id for canonical contact/history hydration +
            // display hints for instant call-card rendering — the full conversation is hydrated by id.
            var contactName = await ResolveContactDisplayNameAsync(tenantId, conversation.ContactId, session).ConfigureAwait(false);
            var (queueName, queueAutoAnswer) = await ResolveQueueAutoAnswerAsync(tenantId, tenant, session).ConfigureAwait(false);
            _eventBus.Publish(new VoiceScreenPopEvent(
                tenant,
                conversation.ConversationId.Value,
                activeAgent.Value,
                nameof(ChannelType.Voice),
                conversation.ContactId.Value,
                contactName,
                DialedNumberOf(session) ?? session.CallerIdNum ?? "",
                session.LinkedId,
                queueName,
                queueAutoAnswer));

            await TransitionAgentAsync(tenantId, activeAgent, AgentState.Busy).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resolves the caller's display name for the screen-pop: the contact's name if set, else the
    /// SIP CallerIdName/Num, else "anonymous". Best-effort — a contact-store failure must never throw
    /// out of the handler (StopHost), so it falls back to the caller number.
    /// </summary>
    private async Task<string> ResolveContactDisplayNameAsync(TenantId tenantId, EntityId contactId, CallSession session)
    {
        try
        {
            var contact = await _contactStore.GetByIdAsync(tenantId, contactId, CancellationToken.None).ConfigureAwait(false);
            var name = $"{contact?.FirstName} {contact?.LastName}".Trim();
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }
        catch (Exception ex)
        {
            LogContactLookupFailed(contactId.Value, ex.Message);
        }

        return session.CallerIdName ?? session.CallerIdNum ?? SharedContactAddresses.AnonymousVoiceCaller;
    }

    /// <summary>
    /// Resolves the call's queue display name + its auto-answer default for the screen-pop (3B.2b).
    /// <c>session.QueueName</c> is the Asterisk realtime name <c>{tenant}-{Queue.Name}</c>; the prefix
    /// is stripped to the platform queue name. IQueueStore has no by-name lookup (queues per tenant
    /// are few) so it lists + matches. Best-effort — a lookup failure or unknown queue falls open to
    /// (name, false): the client then uses the per-agent flag alone.
    /// </summary>
    private async Task<(string QueueName, bool AutoAnswerDefault)> ResolveQueueAutoAnswerAsync(
        TenantId tenantId, string tenant, CallSession session)
    {
        var raw = session.QueueName;
        if (string.IsNullOrEmpty(raw))
            return ("", false);

        var prefix = tenant + "-";
        var queueName = raw.StartsWith(prefix, StringComparison.Ordinal) ? raw[prefix.Length..] : raw;
        try
        {
            var page = await _queues.ListAsync(tenantId, new PagedQuery(1, 500), CancellationToken.None).ConfigureAwait(false);
            var queue = page.Items.FirstOrDefault(q => q.Name == queueName);
            return (queueName, queue?.AutoAnswerDefault ?? false);
        }
        catch (Exception ex)
        {
            LogQueueResolveFailed(queueName, ex.Message);
            return (queueName, false);
        }
    }

    /// <summary>Call ended — wrap up / abandon the Conversation, release capacity, go ACW.</summary>
    private async Task OnCallEndedAsync(CallEndedEvent evt)
    {
        var session = _sessions.GetById(evt.SessionId);
        if (session is null)
            return;
        // Direction-agnostic: an outbound click-to-dial (3B.2d) is misclassified Inbound (its context
        // isn't a configured outbound pattern), so we don't gate on Direction here — the
        // find-by-LinkedId below is the real filter (untracked calls return null → no-op). This wraps
        // up BOTH inbound queue calls and outbound calls once their Conversation exists.

        // Recover the tracked Conversation by the call-global LinkedId. On a leadership failover
        // mid-call this pod may never have stamped session.TenantId (it was a follower during
        // Queued/Connected) and the trunk channel is already gone (AMI re-resolution impossible),
        // so fall back to a cross-tenant lookup by LinkedId to stay lossless on failover.
        var conversation = string.IsNullOrEmpty(session.TenantId)
            ? await _conversations.FindByVoiceLinkedIdAcrossTenantsAsync(session.LinkedId, CancellationToken.None).ConfigureAwait(false)
            : await _conversations.FindByVoiceLinkedIdAsync(new TenantId(session.TenantId), session.LinkedId, CancellationToken.None).ConfigureAwait(false);
        if (conversation is null)
            return; // untracked call — nothing to wrap up

        var tenantId = conversation.TenantId;
        // The capacity unit and the after-call work belong to the Conversation's agent Owner, never the member the call
        // session names (from Sdk 2.11.0 the member of the latest connection). The Owner is the agent the connect
        // assigned (or who placed a click-to-dial), or the agent a switchboard move (takeover, reassign, transfer)
        // later made Owner; the connect (best-effort) and the move both reserve that agent's unit, so the hangup
        // releases the Owner's. No agent Owner → nothing to release.
        var agentId = conversation.Owner is { Kind: ConversationOwnerKind.Agent, OwnerId: { } owner } ? owner : (EntityId?)null;
        var wasActive = conversation.State == ConversationState.Active;

        // Answered call → WrapUp (awaiting disposition, 3B.1); never-answered → Abandoned.
        ConversationState? target = conversation.State switch
        {
            ConversationState.Active => ConversationState.WrapUp,
            ConversationState.Queued or ConversationState.Offered => ConversationState.Abandoned,
            _ => null,
        };
        if (target is { } next && ConversationStateMachine.CanTransition(conversation.State, next))
        {
            var oldState = conversation.State;
            conversation.TransitionTo(next, _clock.UtcNow);
            conversation.UpdatedAt = _clock.UtcNow;

            // W5b voice caller-rescue (A1): for an ANSWERED call only, stamp the facts the later
            // leader-gated callback worker (A6) reads to decide whether the dropped caller deserves
            // a priority callback. We persist them in the SAME SaveAsync as the WrapUp transition so
            // the eval markers and the state advance commit atomically (no half-stamped row on crash).
            bool? abnormalHangup = null;
            if (wasActive)
                abnormalHangup = await StampCallbackEvalFactsAsync(tenantId, session, conversation, agentId).ConfigureAwait(false);

            await _conversations.SaveAsync(conversation, CancellationToken.None).ConfigureAwait(false);
            _eventBus.Publish(new ConversationStateChangedEvent(tenantId.Value, conversation.ConversationId.Value, oldState.ToString(), conversation.State.ToString()));

            // csat-completion (Platform/ADR-0020): publish the agent-hangup domain event for an ANSWERED
            // call (WrapUp) so the voice-CSAT path can decide whether to solicit while the caller leg is
            // still up. Only the leader reaches here (the handler is leader-gated + per-call-stripe-locked),
            // so it fires exactly once cluster-wide. Never-answered (Abandoned) calls carry no served
            // interaction and no abnormal verdict, so they are not published.
            if (wasActive && abnormalHangup is { } abnormal)
            {
                var queueName = ResolveQueueDisplayName(tenantId.Value, session.QueueName);
                _eventBus.Publish(new VoiceAgentHangupEvent(
                    tenantId.Value,
                    conversation.ConversationId.Value,
                    queueName,
                    abnormal,
                    _clock.UtcNow,
                    CallerChannelOf(conversation, session),
                    CallerUp: false));
            }
        }

        // Release capacity + go ACW only for an answered (Active) call — symmetric with the
        // Connected handler's reserve+Busy, so a never-answered (Abandoned) call neither releases
        // capacity nor transitions an agent who never went Busy.
        if (wasActive && agentId is { } released)
        {
            await ReleaseCapacityAsync(tenantId, released).ConfigureAwait(false);
            await TransitionAgentAsync(tenantId, released, AgentState.ACW).ConfigureAwait(false);
        }
    }

    // ─── W5b voice caller-rescue: callback-eval detection + fact stamping (A1) ───

    /// <summary>
    /// Classifies whether the agent's SIP leg died ABNORMALLY (vs a deliberate hangup) on an answered
    /// call — the trigger for a possible priority callback to the dropped customer (W5b). Pure +
    /// primitive-typed (not a <see cref="CallSession"/>) because <c>CallSession.AddParticipant</c> is
    /// SDK-internal, so this stays directly unit-testable. Deliberately CONSERVATIVE (favors false
    /// negatives): a wrong "abnormal=true" would call a customer the agent intentionally hung up on,
    /// which is worse than a missed callback. Ambiguous cases the A6 worker still covers via its agent
    /// liveness backstop, so under-flagging here is safe.
    /// </summary>
    /// <param name="agentCause">The agent leg's hangup cause; <see langword="null"/> = no evidence.</param>
    /// <param name="agentLeftAt">When the agent leg left the bridge; <see langword="null"/> = unknown.</param>
    /// <param name="callerLeftAt">When the caller leg left the bridge; <see langword="null"/> = still present at end.</param>
    internal static bool IsAbnormalAgentHangup(HangupCause? agentCause, DateTimeOffset? agentLeftAt, DateTimeOffset? callerLeftAt)
    {
        if (agentCause is null)
            return false; // no evidence the agent leg ended at all → can't claim abnormal
        if (agentCause == HangupCause.NormalClearing)
            return false; // deliberate clean hangup (Q.931 cause 16) → not a leg death
        if (agentLeftAt is null)
            return false; // can't establish ordering vs the caller → stay conservative
        if (callerLeftAt is { } caller && caller < agentLeftAt)
            return false; // caller hung up first → customer-initiated end, not agent death
        return true;       // non-normal cause AND agent left first/together (or caller still present) → abnormal
    }

    /// <summary>
    /// The <see cref="IsAbnormalAgentHangup"/> verdict of <paramref name="session"/> as it reads now: the agent leg is
    /// the Owner's leg that took the call (<see cref="AgentLegResolver.FindAgentLeg"/>), the caller the first other leg
    /// that is not a Local/ helper.
    /// </summary>
    private static bool VerdictOf(string tenant, EntityId? agentId, CallSession session)
    {
        var participants = session.Participants;
        var agent = AgentLegResolver.FindAgentLeg(tenant, agentId, participants, session.ConnectedAt);
        var caller = participants.FirstOrDefault(p => !ReferenceEquals(p, agent) && p.Role != ParticipantRole.Internal);
        return IsAbnormalAgentHangup(agent?.HangupCause, agent?.LeftAt, caller?.LeftAt);
    }

    /// <summary>The caller leg's channel name: the one persisted at connect, else the session's caller leg, else empty.</summary>
    private static string CallerChannelOf(Conversation conversation, CallSession? session)
    {
        if (conversation.Metadata.TryGetValue("customerChannel", out var persisted) && !string.IsNullOrEmpty(persisted))
            return persisted;
        return session?.Participants.FirstOrDefault(p => p.Role == ParticipantRole.Caller)?.Channel ?? string.Empty;
    }

    // ─── csat-reaches-the-customer: the survey step of a marked call (design D-voice-moment) ───

    /// <summary>
    /// The caller of a marked call entered <c>Stasis(verbara,csat,${CHANNEL(linkedid)})</c> after the agent left: find
    /// the call's conversation by the channel's <c>TENANT_ID</c> and that linked id, as the bridge links calls; wait on
    /// the agent leg's verdict (<see cref="AwaitAgentLegVerdictAsync"/>); then, for an answered call, run the wrap-up the
    /// call's end would have run — <c>WrapUp</c> with the callback-eval stamp of that one verdict in the same save,
    /// <see cref="VoiceAgentHangupEvent"/> with the caller up, the Owner's capacity release and ACW. The later
    /// <see cref="CallEndedEvent"/> finds the conversation in <c>WrapUp</c> and changes nothing (spec "Agent wrap-up does
    /// not wait for the voice survey"). The caller is the <c>csat</c> arm of <see cref="StasisInboundConsumer"/>, which
    /// only the inbound Stasis leader runs; this path is not gated on the AMI-owner lease, whose holder may be another
    /// replica: the conversation's state in the shared store is what keeps the wrap-up single.
    /// </summary>
    internal async Task<CsatStepResult> EnterCsatStepAsync(
        string tenant, string linkedId, string callerChannel, CancellationToken ct)
    {
        var tenantId = new TenantId(tenant);
        var conversation = await _conversations.FindByVoiceLinkedIdAsync(tenantId, linkedId, ct).ConfigureAwait(false);
        if (conversation is null)
            return new CsatStepResult(CsatStepOutcome.NoConversation, null, WaitExpired: false);

        var session = _sessions.GetByLinkedId(linkedId);
        var agentId = conversation.Owner is { Kind: ConversationOwnerKind.Agent, OwnerId: { } owner } ? owner : (EntityId?)null;

        // The wait runs before the call's lock, so the call's own events are never held behind it; the Sdk writes the
        // agent leg's cause on its own thread whatever this pod holds.
        var verdict = conversation.State == ConversationState.Active
            ? await AwaitAgentLegVerdictAsync(tenant, agentId, session, ct).ConfigureAwait(false)
            : default;
        if (verdict.Expired)
        {
            _agentCauseWaitExpired.Add(1);
            LogAgentCauseWaitExpired(conversation.ConversationId.Value, tenant, linkedId, AgentCauseWaitBound.TotalMilliseconds);
        }

        var gate = CallLockFor(session?.SessionId ?? linkedId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-read under the lock: a CallEndedEvent handled meanwhile has already wrapped the call up.
            conversation = await _conversations.FindByVoiceLinkedIdAsync(tenantId, linkedId, ct).ConfigureAwait(false)
                ?? conversation;
            if (conversation.State != ConversationState.Active
                || !ConversationStateMachine.CanTransition(conversation.State, ConversationState.WrapUp))
            {
                return new CsatStepResult(CsatStepOutcome.NotAnswered, conversation, verdict.Expired);
            }

            var oldState = conversation.State;
            conversation.TransitionTo(ConversationState.WrapUp, _clock.UtcNow);
            conversation.UpdatedAt = _clock.UtcNow;
            await StampCallbackEvalFactsAsync(tenantId, session, conversation, agentId, verdict.Abnormal).ConfigureAwait(false);
            await _conversations.SaveAsync(conversation, CancellationToken.None).ConfigureAwait(false);
            _eventBus.Publish(new ConversationStateChangedEvent(
                tenant, conversation.ConversationId.Value, oldState.ToString(), conversation.State.ToString()));
            _eventBus.Publish(new VoiceAgentHangupEvent(
                tenant,
                conversation.ConversationId.Value,
                ResolveQueueDisplayName(tenant, session?.QueueName),
                verdict.Abnormal,
                _clock.UtcNow,
                string.IsNullOrEmpty(callerChannel) ? CallerChannelOf(conversation, session) : callerChannel,
                CallerUp: true));

            if (agentId is { } released)
            {
                await ReleaseCapacityAsync(tenantId, released).ConfigureAwait(false);
                await TransitionAgentAsync(tenantId, released, AgentState.ACW).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // The verdict is already known: a failed wrap-up of an abnormal call must still let the caller leave by ARI
            // continue, never by a hangup that overwrites the agent leg's cause with 16 (verifier P3).
            throw new CsatStepFailedException(verdict.Abnormal, ex);
        }
        finally
        {
            gate.Release();
        }

        var outcome = verdict.Abnormal
            ? CsatStepOutcome.AbnormalAgentDeath
            : conversation.Metadata.TryGetValue(CsatTransferredKey, out var transferred)
              && string.Equals(transferred, "true", StringComparison.Ordinal)
                ? CsatStepOutcome.Transferred
                : CsatStepOutcome.Surveyable;
        return new CsatStepResult(outcome, conversation, verdict.Expired);
    }

    /// <summary>
    /// Waits on the agent leg's verdict (csat-reaches-the-customer, ruling 2026-12-04, verifier C1): Asterisk publishes
    /// <c>StasisStart(csat)</c> before the agent leg's <c>Hangup</c>, so the session may not carry the cause yet. Reads
    /// the agent leg at most every <see cref="AgentCausePollInterval"/> for at most <see cref="AgentCauseWaitBound"/>,
    /// on <see cref="TimeProvider"/>, and stops when its <c>HangupCause</c> is set, or when its <c>LeftAt</c> is set and
    /// one further read still shows no cause (the Sdk writes <c>LeftAt</c> before <c>HangupCause</c>, under a lock
    /// Platform cannot take). No session, no agent Owner or no agent leg → no wait, not abnormal. Expired (neither a
    /// cause nor <c>LeftAt</c>) → not abnormal, flagged so the caller counts it.
    /// </summary>
    internal async Task<AgentLegVerdict> AwaitAgentLegVerdictAsync(
        string tenant, EntityId? agentId, CallSession? session, CancellationToken ct)
    {
        if (session is null || agentId is null)
            return default;

        var started = _timeProvider.GetTimestamp();
        var leftWithoutCause = false;
        while (true)
        {
            HangupCause? cause = null;
            DateTimeOffset? leftAt = null;
            DateTimeOffset? callerLeftAt = null;
            var read = true;
            try
            {
                var participants = session.Participants;
                var agent = AgentLegResolver.FindAgentLeg(tenant, agentId, participants, session.ConnectedAt);
                if (agent is null)
                    return default;
                // The cause first: the Sdk writes LeftAt before it, so a set cause always comes with its LeftAt.
                cause = agent.HangupCause;
                leftAt = agent.LeftAt;
                callerLeftAt = participants
                    .FirstOrDefault(p => !ReferenceEquals(p, agent) && p.Role != ParticipantRole.Internal)?.LeftAt;
            }
            catch (InvalidOperationException)
            {
                // The Sdk added a leg while this lock-free read enumerated the list: read again at the next poll.
                read = false;
            }

            var settled = read && (cause is not null || (leftAt is not null && leftWithoutCause));
            if (read && cause is null && leftAt is not null)
                leftWithoutCause = true;

            var elapsed = _timeProvider.GetElapsedTime(started);
            if (settled || elapsed >= AgentCauseWaitBound)
            {
                var expired = !settled && cause is null && leftAt is null;
                return new AgentLegVerdict(IsAbnormalAgentHangup(cause, leftAt, callerLeftAt), expired);
            }

            var remaining = AgentCauseWaitBound - elapsed;
            await Task.Delay(remaining < AgentCausePollInterval ? remaining : AgentCausePollInterval, _timeProvider, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stamps the callback-eval contract metadata the A6 leader-gated worker reads. The KEY STRINGS are
    /// a hard cross-component contract — A6 looks them up verbatim. Best-effort lookups (queue, contact)
    /// fall back to "absent": A6 escalates a callback with no number / no origin queue rather than fail.
    /// Returns the abnormal-hangup verdict so the caller can publish the csat-completion
    /// <see cref="VoiceAgentHangupEvent"/> with the same verdict it stamped.
    /// </summary>
    private async Task<bool> StampCallbackEvalFactsAsync(
        TenantId tenantId, CallSession? session, Conversation conversation, EntityId? agentId, bool? verdict = null)
    {
        // The agent's leg by channel, never by ParticipantRole.Agent: the SDK never assigns that role (#384).
        // The customer is the first leg that is neither the agent's nor a Local/ helper (Internal) — not "the
        // first leg", which on a click-to-dial or a rescued callback is the agent's own. The survey step computes the
        // verdict once, after its agent-leg wait, and passes it in so the stamp and the survey decision agree.
        var abnormal = verdict ?? (session is not null && VerdictOf(tenantId.Value, agentId, session));
        conversation.SetMetadata("pendingCallbackEval", "true");
        conversation.SetMetadata("agentLegAbnormal", abnormal ? "true" : "false");
        conversation.SetMetadata("callbackEvalSince", _clock.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        var number = await ResolveCallbackNumberAsync(tenantId, session, conversation).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(number) && !SharedContactAddresses.IsShared(new ChannelAddress(ChannelType.Voice, number)))
            conversation.SetMetadata("callbackNumber", number);
        // else: leave callbackNumber absent (empty, "anonymous" or a withheld placeholder such as "<unknown>") — A6
        // escalates a callback it can't place a number for.

        var originQueueId = await ResolveOriginQueueIdAsync(tenantId, tenantId.Value, session?.QueueName).ConfigureAwait(false);
        if (originQueueId is { } queueId)
            conversation.SetMetadata("originQueueId", queueId.Value);
        // else: leave originQueueId absent — A6 escalates "no origin queue".

        return abnormal;
    }

    /// <summary>
    /// Resolves the platform queue display name from the Asterisk realtime <c>{tenant}-{Queue.Name}</c>
    /// in <see cref="CallSession.QueueName"/> — the same prefix-strip as
    /// <see cref="ResolveQueueAutoAnswerAsync"/> but WITHOUT a store round-trip (the
    /// <see cref="VoiceAgentHangupEvent"/> only needs the display name). Returns the empty string when the
    /// raw name is blank.
    /// </summary>
    private static string ResolveQueueDisplayName(string tenant, string? rawQueueName)
    {
        if (string.IsNullOrWhiteSpace(rawQueueName))
            return string.Empty;

        var prefix = tenant + "-";
        return rawQueueName.StartsWith(prefix, StringComparison.Ordinal) ? rawQueueName[prefix.Length..] : rawQueueName;
    }

    /// <summary>
    /// Resolves the customer's callable number for a callback. On a rescue call only the number the rescue dialed counts
    /// (rescue-callback-follow-ups design D12): its leg announces the tenant's own caller id, and a contact resolved from that
    /// is not the customer. So a rescue row gives its <c>rescueDialedNumber</c>, or nothing when an earlier image saved the row,
    /// and any other conversation holding a rescue call's linked id gives nothing. That is read from the conversation, not from
    /// <paramref name="session"/>, which may be null. For every other call: a campaign call's dialed number when the queue
    /// path stamped it (the caller id there is the campaign's own outbound number), else the live SIP
    /// <see cref="CallSession.CallerIdNum"/> when it's a real number, else the contact's stored Voice
    /// <see cref="ChannelAddress"/>. Best-effort — a contact-store fault must never throw out of the handler
    /// (StopHost), so it logs + returns null.
    /// </summary>
    private async Task<string?> ResolveCallbackNumberAsync(TenantId tenantId, CallSession? session, Conversation conversation)
    {
        if (CallbackRescueRow.IsRescueRow(conversation))
            return conversation.Metadata.GetValueOrDefault(CallbackRescueKeys.RescueDialedNumber);
        if (RescueDialEntry.RescueIdOf(conversation.VoiceLinkedId) is not null)
            return null;

        if (session is not null && DialedNumberOf(session) is { } dialed)
            return dialed;

        if (!string.IsNullOrWhiteSpace(session?.CallerIdNum))
            return session.CallerIdNum;

        try
        {
            var contact = await _contactStore.GetByIdAsync(tenantId, conversation.ContactId, CancellationToken.None).ConfigureAwait(false);
            return contact?.Addresses.FirstOrDefault(a => a.Channel == ChannelType.Voice)?.Address;
        }
        catch (Exception ex)
        {
            LogContactLookupFailed(conversation.ContactId.Value, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The queue id a voice call's CSAT stamp names (csat-reaches-the-customer, design D-queue-link): the queue whose
    /// visit the connection answers, from the <c>{tenant}-{Queue.Name}</c> realtime name with the prefix stripped,
    /// found by the tenant-scoped exact-name <see cref="IQueueStore.GetByNameAsync"/>. Not
    /// <see cref="ResolveOriginQueueIdAsync"/>: that one matches inside a single 500-row page ordered by name, so a queue
    /// sorting after the 500th is never found. A blank name returns null quietly; no match or a store fault returns
    /// null and logs one warning naming the queue.
    /// </summary>
    private async Task<EntityId?> ResolveCsatQueueStampAsync(TenantId tenantId, string tenant, string? rawQueueName)
    {
        if (string.IsNullOrWhiteSpace(rawQueueName))
            return null;

        var prefix = tenant + "-";
        var queueName = rawQueueName.StartsWith(prefix, StringComparison.Ordinal) ? rawQueueName[prefix.Length..] : rawQueueName;
        try
        {
            var queue = await _queues.GetByNameAsync(tenantId, queueName, CancellationToken.None).ConfigureAwait(false);
            if (queue is null)
                LogCsatQueueStampUnresolved(queueName, "no queue of the tenant has that name");
            return queue?.QueueId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCsatQueueStampUnresolved(queueName, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Resolves the platform queue id the call came in on, from the Asterisk realtime
    /// <c>{tenant}-{Queue.Name}</c> in <see cref="CallSession.QueueName"/> — mirrors
    /// <see cref="ResolveQueueAutoAnswerAsync"/> (strip prefix, list + match by name). Best-effort:
    /// blank name, no match, or a lookup fault returns null and the fact is left unstamped.
    /// </summary>
    private async Task<EntityId?> ResolveOriginQueueIdAsync(TenantId tenantId, string tenant, string? rawQueueName)
    {
        if (string.IsNullOrWhiteSpace(rawQueueName))
            return null;

        var prefix = tenant + "-";
        var queueName = rawQueueName.StartsWith(prefix, StringComparison.Ordinal) ? rawQueueName[prefix.Length..] : rawQueueName;
        try
        {
            var page = await _queues.ListAsync(tenantId, new PagedQuery(1, 500), CancellationToken.None).ConfigureAwait(false);
            var queue = page.Items.FirstOrDefault(q => q.Name == queueName);
            return queue?.QueueId;
        }
        catch (Exception ex)
        {
            LogQueueResolveFailed(queueName, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Returns the resolved tenant, reading + stamping <see cref="CallSession.TenantId"/> on first
    /// resolution. Reads the <c>TENANT_ID</c> channel variable (set via the trunk's
    /// <c>ps_endpoints set_var</c>, Phase 2.4) off the inbound trunk leg via an AMI <c>GetVar</c>.
    /// Returns <see langword="null"/> (fail-closed) when AMI is unavailable or the variable is unset.
    /// </summary>
    private Task<string?> ResolveTenantAsync(CallSession session) =>
        VoiceCallTenant.ResolveAsync(_serverPool, session, _logger);

    /// <summary>
    /// Reads the <c>TENANT_ID</c> channel variable on <paramref name="channel"/> via an AMI GetVar
    /// and, on success, stamps it onto <see cref="CallSession.TenantId"/> (the SDK's reserved hook).
    /// Returns <see langword="null"/> (fail-closed) when AMI is unavailable, the variable is unset,
    /// or the action fails. Internal so the resolution wire (the linchpin) is unit-testable without
    /// a live SDK-internal participant.
    /// </summary>
    internal Task<string?> ResolveTenantFromChannelAsync(CallSession session, string channel) =>
        VoiceCallTenant.ReadAndStampAsync(_serverPool, session, channel, _logger);

    /// <summary>
    /// Reads the <c>VERBARA_REASON</c> channel variable on <paramref name="channel"/> (the caller /
    /// inbound trunk leg) via an AMI GetVar — the Typification P1 implicit voice-capture contract:
    /// the Stasis consumer stamped it with the DID/queue reason taxonomy path. Returns the JSON Codes
    /// string, or <see langword="null"/> when AMI is unavailable, the variable is unset, or the action
    /// fails (defensive try/catch like <see cref="ResolveTenantFromChannelAsync"/> — a missing reason
    /// must never throw out of the handler or block the call). Internal so the wire is unit-testable
    /// without a live SDK-internal participant. Unlike the tenant resolver this does NOT stamp the
    /// session — the reason is a per-Conversation fact, not a call-global hook — so it takes only the
    /// channel, not the <see cref="CallSession"/>.
    /// </summary>
    internal async Task<string?> ResolveReasonFromChannelAsync(string channel, CancellationToken ct)
    {
        var server = _serverPool.GetServer("primary");
        if (server is null)
            return null; // AMI not connected / unconfigured — no reason to capture

        try
        {
            var response = await server.Connection.SendActionAsync<GetVarResponse>(
                new GetVarAction { Channel = channel, Variable = ReasonVariable },
                ct).ConfigureAwait(false);

            var ok = string.Equals(response.Response, "Success", StringComparison.OrdinalIgnoreCase);
            return ok && !string.IsNullOrEmpty(response.Value) ? response.Value : null;
        }
        catch (Exception ex)
        {
            LogGetVarFailed(channel, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Extracts the platform agent id from the realtime member interface
    /// <c>PJSIP/{tenant}-agent-{agentId}</c>. The SDK's <c>CallSession.AgentId</c> is the raw AMI
    /// agent field (often empty for app_queue), so the interface is the reliable source.
    /// </summary>
    // Shared with AgentAssistBridge so the voice screen-pop and agent-assist events carry the SAME
    // Agent.AgentId the client filters on. A whitespace-only suffix returns null (no throw), so a
    // malformed interface never aborts the conversation lifecycle (per-step fault isolation).
    private static EntityId? ExtractAgentId(string tenant, string? agentInterface) =>
        AgentInterfaceParser.ExtractAgentId(tenant, agentInterface);

    private async Task TransitionAgentAsync(TenantId tenantId, EntityId agentId, AgentState target)
    {
        try
        {
            var agent = await _agents.GetByIdAsync(tenantId, agentId, CancellationToken.None).ConfigureAwait(false);
            if (agent is null)
            {
                LogAgentMissing(agentId.Value, tenantId.Value);
                return;
            }

            // Guarded: e.g. only Available → Busy and Busy → ACW are legal; skip otherwise
            // (an agent who manually changed state, or a second call leg).
            if (!AgentStateMachine.CanTransition(agent.State, target))
                return;

            var oldState = agent.State;
            agent.TransitionTo(target);
            agent.UpdatedAt = _clock.UtcNow;
            await _agents.SaveAsync(agent, CancellationToken.None).ConfigureAwait(false);

            // RealtimeStateBridge reacts to this: ACW (non-routable) pauses the realtime queue
            // member; Busy (routable) leaves it unpaused (Asterisk device state blocks re-dial
            // during the live call).
            _eventBus.Publish(new AgentStateChangedEvent(tenantId.Value, agent.AgentId.Value, agent.DisplayName, oldState.ToString(), target.ToString()));
        }
        catch (Exception ex)
        {
            LogAgentTransitionFailed(agentId.Value, target.ToString(), ex.Message);
        }
    }

    /// <summary>Best-effort voice reservation; returns whether a unit was reserved.</summary>
    private async Task<bool> ReserveCapacityAsync(TenantId tenantId, EntityId agentId)
    {
        try
        {
            await _capacity.ReserveAsync(tenantId, agentId, ChannelType.Voice, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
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
        catch (Exception ex)
        {
            LogCapacityFailed(agentId.Value, "release", ex.Message);
        }
    }

    /// <summary>
    /// Outbound click-to-dial linkage (3B.2d.3). An agent-initiated outbound call is NOT a queue call,
    /// so it is not linked through <c>CallConnectedEvent</c>: from Sdk 2.11.0 the SDK raises one when its
    /// leg answers, naming no member, and <see cref="OnCallConnectedAsync"/> does not act on it because the
    /// dial service created that Conversation already Active. The link happens here instead, on this
    /// <c>CallStartedEvent</c> on the originating (agent) leg, which is also the one moment that leg is
    /// live enough to read the <c>VERBARA_OUTBOUND_ID</c> channel var (it returns <c>Error</c> by
    /// <c>CallEndedEvent</c>). The dial service stamped that var = the pre-created Conversation id, so we
    /// link by id (the call's direction is misclassified Inbound because <c>outbound-agent</c> isn't a
    /// configured outbound context — we therefore key off the VAR, not the direction). Every inbound call
    /// also raises CallStarted on its trunk leg; the var is absent there, so a single GetVar cleanly
    /// self-filters.
    /// </summary>
    private async Task OnCallStartedAsync(CallStartedEvent evt)
    {
        var session = _sessions.GetById(evt.SessionId);
        // The outbound originate has exactly one participant at start: the agent (A) leg.
        var channel = session?.Participants.Count > 0 ? session.Participants[0].Channel : null;
        if (session is null || string.IsNullOrEmpty(channel))
            return;
        await LinkOutboundCallAsync(session, channel).ConfigureAwait(false);
    }

    /// <summary>
    /// The testable core of the outbound link (the channel is passed explicitly because
    /// <c>CallSession.AddParticipant</c> is SDK-internal, so unit tests can't populate participants —
    /// mirrors <see cref="ResolveTenantFromChannelAsync"/>).
    /// </summary>
    internal async Task LinkOutboundCallAsync(CallSession session, string channel)
    {
        var server = _serverPool.GetServer("primary");
        if (server is null)
            return;

        var correlationId = await GetChannelVarAsync(server, channel, OutboundIdVariable).ConfigureAwait(false);
        if (string.IsNullOrEmpty(correlationId))
        {
            // Not an outbound click-to-dial — the var is only set by the dial service. A campaign call carries
            // the campaign id the dialer set on the originate instead: stamp it so the queue path marks the
            // Conversation (design D10). A failed or empty read leaves the session unmarked.
            await StampCampaignAsync(server, session, channel).ConfigureAwait(false);
            return;
        }

        // Stash the named Conversation on the session: if the link below finds no row yet, the queue path links it
        // instead of creating a second Conversation for the call (#759).
        session.SetMetadata(OutboundConversationIdKey, correlationId);

        var tenant = await GetChannelVarAsync(server, channel, TenantVariable).ConfigureAwait(false);
        if (string.IsNullOrEmpty(tenant))
            return;
        var tenantId = new TenantId(tenant);
        session.TenantId = tenant; // stamp so the End handler resolves the same tenant for wrap-up

        var conversation = await _conversations.GetByIdAsync(tenantId, EntityId.From(correlationId), CancellationToken.None).ConfigureAwait(false);
        if (conversation is null)
        {
            LogConversationMissing(session.SessionId, nameof(CallStartedEvent));
            return;
        }

        // Idempotent: a re-emission once the LinkedId is stamped is a no-op.
        if (!string.IsNullOrEmpty(conversation.VoiceLinkedId))
            return;

        conversation.VoiceLinkedId = session.LinkedId;
        conversation.UpdatedAt = _clock.UtcNow;
        await _conversations.SaveAsync(conversation, CancellationToken.None).ConfigureAwait(false);
        LogOutboundLinked(conversation.ConversationId.Value, tenant, session.LinkedId);

        // The outbound Conversation is created Owner=agent by the dial service. The initiating client
        // already correlated via the dial response; the screen-pop carries the correlationId for other
        // consumers + consistency. session.Extension is the dialed number (Originate Exten).
        //
        // This method ALSO links W5b voice caller-rescue Conversations: CallbackOriginator saves them before
        // its Originate with Owner=null (no agent placed the call — it's a system callback to the dropped customer)
        // and the same VERBARA_OUTBOUND_ID correlation var, so the link/stamp above runs for them too (and, should
        // the row be missing here, OnCallQueuedAsync links it from the stashed id). For
        // those the Owner=null screen-pop / Busy block below is intentionally SKIPPED:
        // a rescue call has no owning agent yet — it enters the [stasis-queue] like any inbound queue call
        // and is activated normally (owner assigned, screen-pop, capacity, Busy) by OnCallConnectedAsync
        // once an agent answers. The rescuedFrom / callbackAttempts / direction metadata is untouched here.
        if (conversation.Owner is { Kind: ConversationOwnerKind.Agent, OwnerId: { } owner })
        {
            var contactName = await ResolveContactDisplayNameAsync(tenantId, conversation.ContactId, session).ConfigureAwait(false);
            _eventBus.Publish(new VoiceScreenPopEvent(
                tenant,
                conversation.ConversationId.Value,
                owner.Value,
                nameof(ChannelType.Voice),
                conversation.ContactId.Value,
                contactName,
                session.Extension ?? "",
                session.LinkedId,
                "",
                false,
                correlationId));

            // No reservation here: the dial service reserved the call's unit before it saved the Conversation
            // Active (#360), and the hangup releases it.
            await TransitionAgentAsync(tenantId, owner, AgentState.Busy).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads <c>DIALER_CAMPAIGN_ID</c> on the call's first leg at <c>CallStarted</c>, while the leg is live, and
    /// stamps a non-empty value on the session (<see cref="CallSession.SetMetadata"/>). Best-effort: a failed or
    /// empty read is ignored, never thrown.
    /// </summary>
    private async Task StampCampaignAsync(VerbaraServer server, CallSession session, string channel)
    {
        var campaignId = await GetChannelVarAsync(server, channel, CampaignVariable).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(campaignId))
            return;

        session.SetMetadata(CampaignIdKey, campaignId);
        // Read with the campaign id, while the leg is live (design D4).
        var dialerContactId = await GetChannelVarAsync(server, channel, DialerContactVariable).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(dialerContactId))
            session.SetMetadata(DialerContactIdKey, dialerContactId);
        var dialerActionId = await GetChannelVarAsync(server, channel, DialerActionVariable).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(dialerActionId))
            session.SetMetadata(DialerActionIdKey, dialerActionId);
    }

    /// <summary>
    /// Links the Conversation a call's leg named in <c>VERBARA_OUTBOUND_ID</c> at queue entry, when the <c>CallStarted</c>
    /// link found no row (#759), or the rescue row a rescue call's linked id names, when the <c>CallStarted</c> read missed:
    /// stamps the call's linked id on it if unset. A missing row is logged and nothing is
    /// created, so the call never gets a second Conversation.
    /// </summary>
    private async Task LinkNamedConversationAsync(TenantId tenantId, CallSession session, string outboundId)
    {
        var conversation = await _conversations.GetByIdAsync(tenantId, EntityId.From(outboundId), CancellationToken.None).ConfigureAwait(false);
        if (conversation is null)
        {
            LogNamedConversationMissing(session.SessionId, outboundId, tenantId.Value);
            return;
        }

        if (!string.IsNullOrEmpty(conversation.VoiceLinkedId))
            return;

        conversation.VoiceLinkedId = session.LinkedId;
        conversation.UpdatedAt = _clock.UtcNow;
        await _conversations.SaveAsync(conversation, CancellationToken.None).ConfigureAwait(false);
        LogOutboundLinked(conversation.ConversationId.Value, tenantId.Value, session.LinkedId);
    }

    /// <summary>The Conversation id the call's leg named, stashed at <c>CallStarted</c>, or <see langword="null"/>.</summary>
    private static string? OutboundConversationIdOf(CallSession session) => MetadataOf(session, OutboundConversationIdKey);

    /// <summary>A non-blank session metadata value, or <see langword="null"/>.</summary>
    private static string? MetadataOf(CallSession session, string key) =>
        session.Metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>The campaign id stamped on the session at <c>CallStarted</c>, or <see langword="null"/>.</summary>
    private static string? CampaignIdOf(CallSession session) =>
        session.Metadata.TryGetValue(CampaignIdKey, out var id) && !string.IsNullOrWhiteSpace(id) ? id : null;

    /// <summary>A campaign call's dialed number stamped by the queue path, or <see langword="null"/>.</summary>
    private static string? DialedNumberOf(CallSession session) =>
        session.Metadata.TryGetValue(DialedNumberKey, out var number) && !string.IsNullOrWhiteSpace(number) ? number : null;

    /// <summary>
    /// Reads <paramref name="variable"/> on <paramref name="channel"/> through the primary AMI server.
    /// Returns <see langword="null"/> when AMI is unavailable, the read fails or the variable is unset.
    /// </summary>
    private async Task<string?> ReadChannelVarAsync(string channel, string variable)
    {
        var server = _serverPool.GetServer(AsteriskNodeIds.Primary);
        return server is null ? null : await GetChannelVarAsync(server, channel, variable).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads <paramref name="variable"/> on <paramref name="channel"/> via an AMI GetVar. Returns the
    /// value, or <see langword="null"/> when AMI fails / the variable is unset. (Distinct from
    /// <see cref="ResolveTenantFromChannelAsync"/>, which also stamps the tenant hook.)
    /// </summary>
    private async Task<string?> GetChannelVarAsync(VerbaraServer server, string channel, string variable)
    {
        try
        {
            var response = await server.Connection.SendActionAsync<GetVarResponse>(
                new GetVarAction { Channel = channel, Variable = variable },
                CancellationToken.None).ConfigureAwait(false);
            var ok = string.Equals(response.Response, "Success", StringComparison.OrdinalIgnoreCase);
            return ok && !string.IsNullOrEmpty(response.Value) ? response.Value : null;
        }
        catch (Exception ex)
        {
            LogGetVarFailed(channel, ex.Message);
            return null;
        }
    }

    // ─── Log messages ───────────────────────────────────────────────────────────

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Session {SessionId}: tenant could not be resolved (TENANT_ID unset) — not tracking the call.")]
    private partial void LogTenantUnresolved(string sessionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[VOICE-CONV] Created voice Conversation {ConversationId} for tenant {TenantId} (call {LinkedId}).")]
    private partial void LogConversationCreated(string conversationId, string tenantId, string linkedId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Session {SessionId}: campaign {CampaignId} call of tenant {TenantId} — DIALER_NUMBER could not be read; attaching the Conversation by caller id.")]
    private partial void LogCampaignDialedNumberUnread(string sessionId, string campaignId, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Session {SessionId}: campaign {CampaignId} call of tenant {TenantId} — DIALER_CONTACT_ID or DIALER_ACTION_ID could not be read; its typification will not reach the dialer.")]
    private partial void LogCampaignDialerIdsUnread(string sessionId, string campaignId, string tenantId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[VOICE-CONV] Linked OUTBOUND Conversation {ConversationId} for tenant {TenantId} to call {LinkedId}.")]
    private partial void LogOutboundLinked(string conversationId, string tenantId, string linkedId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Session {SessionId}: no tracked Conversation found on {Event} — skipping its update.")]
    private partial void LogConversationMissing(string sessionId, string @event);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Session {SessionId}: queued call names Conversation {ConversationId} of tenant {TenantId}, which does not exist — creating none.")]
    private partial void LogNamedConversationMissing(string sessionId, string conversationId, string tenantId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[VOICE-CONV] Session {SessionId}: a connection that names no member has no tracked Conversation — nothing to update.")]
    private partial void LogConnectionWithoutMemberUntracked(string sessionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] AMI GetVar TENANT_ID failed on channel {Channel}: {Reason}")]
    private partial void LogGetVarFailed(string channel, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Contact {ContactId} lookup for screen-pop failed: {Reason}")]
    private partial void LogContactLookupFailed(string contactId, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Queue {QueueName} auto-answer resolve for screen-pop failed: {Reason}")]
    private partial void LogQueueResolveFailed(string queueName, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Queue {QueueName} of the call's first connection gives no CSAT queue stamp: {Reason}")]
    private partial void LogCsatQueueStampUnresolved(string queueName, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Agent {AgentId} not found in tenant {TenantId} — skipping presence transition.")]
    private partial void LogAgentMissing(string agentId, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Agent {AgentId} presence transition to {Target} failed: {Reason}")]
    private partial void LogAgentTransitionFailed(string agentId, string target, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Voice capacity {Operation} for agent {AgentId} failed: {Reason}")]
    private partial void LogCapacityFailed(string agentId, string operation, string reason);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[VOICE-CONV] Voice leader lease acquired: stamping {Count} live tenant-less call session(s) by LinkedId.")]
    private partial void LogAcquisitionStamp(int count);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Session {SessionId} (LinkedId {LinkedId}): no Conversation and no TENANT_ID on its trunk leg at lease acquisition — left without a tenant.")]
    private partial void LogMirrorLeftTenantless(string sessionId, string linkedId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Session {SessionId} (LinkedId {LinkedId}): the tenant stamp at lease acquisition failed: {Reason}")]
    private partial void LogAcquisitionStampFailed(string sessionId, string linkedId, string reason, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "[VOICE-CONV] The voice leader poll failed: {Reason}")]
    private partial void LogLeaderPollFailed(string reason, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "[VOICE-CONV] Error handling {Event} for session {SessionId}: {Reason}")]
    private partial void LogHandlerError(string @event, string sessionId, string reason, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[VOICE-CONV] Conversation {ConversationId} (tenant {TenantId}, call {LinkedId}): the agent leg showed neither a hangup cause nor a departure within {BoundMs} ms of the survey step; judged not abnormal and surveyed.")]
    private partial void LogAgentCauseWaitExpired(string conversationId, string tenantId, string linkedId, double boundMs);
}

/// <summary>The agent leg's verdict after the survey step's wait: the <c>IsAbnormalAgentHangup</c> value, and whether the wait expired.</summary>
internal readonly record struct AgentLegVerdict(bool Abnormal, bool Expired);

/// <summary>How the survey step of a marked call ended in the bridge (csat-reaches-the-customer, design D-voice-moment).</summary>
internal enum CsatStepOutcome
{
    /// <summary>No voice conversation of the tenant has that linked id.</summary>
    NoConversation,

    /// <summary>The conversation was not in progress (never answered, or already wrapped up): nothing was done.</summary>
    NotAnswered,

    /// <summary>Wrapped up after a normal agent hangup: the caller may be surveyed.</summary>
    Surveyable,

    /// <summary>Wrapped up after an abnormal agent leg death: no survey; the caller ends with the agent leg's cause.</summary>
    AbnormalAgentDeath,

    /// <summary>Wrapped up, but a blind transfer stamped the conversation: no survey (design D-overlap).</summary>
    Transferred,
}

/// <summary>The survey step's result: its outcome, the conversation (null when none was found) and whether the agent-leg wait expired.</summary>
internal sealed record CsatStepResult(CsatStepOutcome Outcome, Conversation? Conversation, bool WaitExpired);

/// <summary>
/// The survey step failed after the agent leg's verdict was known (csat-reaches-the-customer, verifier P3): the wrap-up
/// under the call's lock threw. <see cref="AgentLegAbnormal"/> tells the <c>csat</c> arm whether the caller must still
/// leave by ARI <c>continue</c> (abnormal) or be hung up (normal).
/// </summary>
internal sealed class CsatStepFailedException(bool agentLegAbnormal, Exception inner)
    : Exception("The CSAT survey step failed after the agent leg's verdict: " + inner.Message, inner)
{
    /// <summary>The verdict computed before the failure.</summary>
    public bool AgentLegAbnormal { get; } = agentLegAbnormal;
}
