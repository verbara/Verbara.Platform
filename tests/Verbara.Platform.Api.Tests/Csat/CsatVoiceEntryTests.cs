using System.Diagnostics.Metrics;
using System.Reactive.Subjects;
using System.Reflection;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Verbara.Platform.Api.Health;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Routing.Inbound;
using Verbara.Platform.Surveys;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Typification.Resolution;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Events;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

// CA2012: NSubstitute records ValueTask-returning calls for `.Returns(...)` matching (mock setup, not a real bug).
#pragma warning disable CA2012

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 2.3 (and the half (b) of task 2.1 it owes): a marked caller entering
/// <c>Stasis(verbara,csat,${CHANNEL(linkedid)})</c> reaches the <c>csat</c> arm of <see cref="StasisInboundConsumer"/>,
/// which finds the call's conversation, waits on the agent leg's verdict through <see cref="VoiceConversationBridge"/>,
/// runs the wrap-up and pushes the end signal through <see cref="CsatConversationEndSource"/>.
/// </summary>
public sealed class CsatVoiceEntryTests : IDisposable
{
    private const string Tenant = "ten-42";
    private const string AgentGuid = "11111111111111111111111111111111";
    private const string LinkedId = "1733400000.42";
    private const string CallerChannel = "PJSIP/t-7f3a-0000002a";
    private const string CallerChannelId = "1733400000.42";
    private const string CallerNumber = "+5215550100";
    private static readonly EntityId QueueId = EntityId.From("queue-support");
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly ICallSessionManager _sessions = Substitute.For<ICallSessionManager>();
    private readonly Subject<SessionDomainEvent> _sessionEvents = new();
    private readonly IAmiConnection _ami = Substitute.For<IAmiConnection>();
    private readonly VerbaraServerPool _serverPool =
        new(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);
    private readonly IConversationStore _conversations = Substitute.For<IConversationStore>();
    private readonly IContactStore _contacts = Substitute.For<IContactStore>();
    private readonly IAgentStore _agents = Substitute.For<IAgentStore>();
    private readonly IQueueStore _queues = Substitute.For<IQueueStore>();
    private readonly ISurveyStore _surveys = Substitute.For<ISurveyStore>();
    private readonly IAgentCapacityService _capacity = Substitute.For<IAgentCapacityService>();
    private readonly PlatformEventBus _bus = new();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly List<CsatConversationEndedSignal> _signals = [];
    private readonly List<DateTimeOffset> _signalTimes = [];
    private readonly List<PlatformEvent> _events = [];
    private readonly IDisposable _tap;
    private readonly IDisposable _eventTap;
    private readonly FakeTimeProvider _time = new(T0);
    private readonly LogRecordCapture _logs = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly ServiceProvider _metrics;
    private readonly MeterListener _listener = new();
    private long _waitExpiredCount;
    private readonly VoiceConversationBridge _bridge;
    private readonly CsatConversationEndSource _endSource;

    public CsatVoiceEntryTests()
    {
        _sessions.Events.Returns(_sessionEvents);
        _clock.UtcNow.Returns(T0);
        _serverPool.AddExistingServer("primary", new VerbaraServer(_ami, NullLogger<VerbaraServer>.Instance));
        _queues.GetByIdAsync(new TenantId(Tenant), QueueId, Arg.Any<CancellationToken>()).Returns(new Queue
        {
            QueueId = QueueId,
            TenantId = new TenantId(Tenant),
            Name = "support-tier1",
            Csat = new CsatConfig(Enabled: true, PreferredChannel: null, PromptTemplateId: null, SamplingRatePercent: 100),
            CreatedAt = T0,
        });
        _surveys.GetActiveAsync(new TenantId(Tenant), Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<IReadOnlyList<Survey>>([new Survey
            {
                SurveyId = EntityId.From("srv-csat-v1"),
                TenantId = new TenantId(Tenant),
                Name = "CSAT",
                Type = SurveyType.Csat,
                Questions = [],
            }]));
        _agents.GetByIdAsync(Arg.Any<TenantId>(), Arg.Is<EntityId>(id => id.Value == AgentGuid), Arg.Any<CancellationToken>())
            .Returns(new Agent
            {
                AgentId = EntityId.From(AgentGuid),
                TenantId = new TenantId(Tenant),
                UserId = EntityId.New(),
                DisplayName = "Ana",
                State = AgentState.Busy,
                CreatedAt = T0,
            });

        _loggerFactory = LoggerFactory.Create(b => b.AddProvider(_logs));
        _metrics = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = _metrics.GetRequiredService<IMeterFactory>();
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && instrument.Meter.Name == VoiceConversationBridge.MeterName
                && instrument.Name == "csat.voice.agent_cause_wait_expired")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _waitExpiredCount, value));
        _listener.Start();

        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(true);
        leader.Resource.Returns(VoiceLeaderResources.AmiOwner);
        _bridge = new VoiceConversationBridge(
            _sessions, _serverPool, _conversations, Substitute.For<IContactIdentityResolver>(), _contacts, _agents,
            _queues, _capacity, _bus, leader, _clock, _loggerFactory.CreateLogger<VoiceConversationBridge>(),
            _time, meterFactory);
        _endSource = new CsatConversationEndSource(
            _bus, _conversations, _queues, _surveys, _contacts, CsatEmailReplySecrets.Usable(), NullLogger<CsatConversationEndSource>.Instance);
        _tap = _endSource.Ended.Subscribe(signal =>
        {
            lock (_signals)
            {
                _signals.Add(signal);
                _signalTimes.Add(_time.GetUtcNow());
            }
        });
        _eventTap = _bus.Events.Subscribe(e =>
        {
            lock (_events)
                _events.Add(e);
        });
    }

    public void Dispose()
    {
        _tap.Dispose();
        _eventTap.Dispose();
        _endSource.Dispose();
        _bridge.Dispose();
        _bus.Dispose();
        _listener.Dispose();
        _metrics.Dispose();
        _loggerFactory.Dispose();
        _sessionEvents.Dispose();
    }

    // ─── Task 2.1 (b): the csat arm exists and pushes the caller's channel ───────────────────────────────

    /// <summary>
    /// Task 2.1 (b), written first against the unfixed consumer: an answered marked call whose agent hangs up with the
    /// caller up produces one signal addressed to the caller's channel, never the phone number, and no AMI
    /// <c>BlindTransfer</c> or <c>Redirect</c>. The <c>StasisStart(csat, linked id)</c> is delivered through the
    /// consumer's own ARI subscription, as Asterisk delivers it.
    /// </summary>
    [Fact]
    public async Task OnStasisStartCsat_ShouldPushASignalWithTheCallersChannelAndNoTransfer_WhenTheAgentHungUpWithTheCallerUp()
    {
        SeedAnsweredMarkedCall(agentCause: HangupCause.NormalClearing, agentLeftAt: T0);
        var (consumer, observer, channels) = await ConnectedConsumerAsync();
        using (consumer)
        {
            observer.OnNext(CsatStart());

            var signal = await SingleSignalAsync();
            signal.NativeChannel.Should().Be("voice");
            signal.CustomerChannel.Should().Be(CallerChannel, "the survey addresses the caller's parked channel");
            signal.CustomerChannel.Should().NotBe(CallerNumber);
            signal.RecipientAddress.Should().Be(CallerNumber, "the number is the recipient address, never a channel");
            _ami.ReceivedCalls().SelectMany(c => c.GetArguments())
                .Should().NotContain(a => a is BlindTransferAction || a is RedirectAction, "the survey moves no channel by AMI");
            await channels.DidNotReceive().HangupAsync(CallerChannelId, Arg.Any<CancellationToken>());
        }
    }

    // ─── Task 2.3: the agent-leg wait (spec "Voice survey waits for the agent leg's verdict") ───────────────

    /// <summary>
    /// Cell 0.2b arm (e), deferred to task 2.3: one read shows the agent leg's <c>LeftAt</c> with no cause, the next shows
    /// the cause; the verdict is abnormal (a lock-free reader saw that state 36 times in 95,377 reads, PLT-CSAT-09).
    /// </summary>
    [Fact]
    public async Task AwaitAgentLegVerdictAsync_ShouldBeAbnormal_WhenLeftAtIsSetOnePollBeforeTheCause()
    {
        SeedAnsweredMarkedCall(agentCause: null, agentLeftAt: T0);
        var session = _sessions.GetByLinkedId(LinkedId)!;

        var pending = _bridge.AwaitAgentLegVerdictAsync(Tenant, EntityId.From(AgentGuid), session, CancellationToken.None);
        pending.IsCompleted.Should().BeFalse("one read showed LeftAt with no cause, so it reads once more");
        _agentLeg.HangupCause = HangupCause.RequestedChannelNotAvailable;
        _time.Advance(VoiceConversationBridge.AgentCausePollInterval);
        var verdict = await pending;

        verdict.Should().Be(new AgentLegVerdict(Abnormal: true, Expired: false));
    }

    [Fact]
    public async Task AwaitAgentLegVerdictAsync_ShouldStopNotAbnormal_WhenLeftAtIsSetAndTheNextReadStillHasNoCause()
    {
        SeedAnsweredMarkedCall(agentCause: null, agentLeftAt: T0);
        var session = _sessions.GetByLinkedId(LinkedId)!;

        var pending = _bridge.AwaitAgentLegVerdictAsync(Tenant, EntityId.From(AgentGuid), session, CancellationToken.None);
        _time.Advance(VoiceConversationBridge.AgentCausePollInterval);
        var verdict = await pending;

        verdict.Should().Be(new AgentLegVerdict(Abnormal: false, Expired: false));
        _time.GetUtcNow().Should().Be(T0.AddMilliseconds(5), "it stops after one further read, not at the bound");
    }

    [Fact]
    public async Task AwaitAgentLegVerdictAsync_ShouldNotWait_WhenThereIsNoSessionOrNoAgentLeg()
    {
        var noSession = _bridge.AwaitAgentLegVerdictAsync(Tenant, EntityId.From(AgentGuid), session: null, CancellationToken.None);
        noSession.IsCompleted.Should().BeTrue();
        (await noSession).Should().Be(default(AgentLegVerdict));

        SeedAnsweredMarkedCall(agentCause: null, agentLeftAt: null);
        var otherAgent = _bridge.AwaitAgentLegVerdictAsync(
            Tenant, EntityId.From("22222222222222222222222222222222"), _sessions.GetByLinkedId(LinkedId), CancellationToken.None);
        otherAgent.IsCompleted.Should().BeTrue("the Owner has no leg on the call");
        (await otherAgent).Should().Be(default(AgentLegVerdict));
    }

    /// <summary>Spec scenario "The agent's cause arrives after the caller enters the survey step".</summary>
    [Fact]
    public async Task HandleCsatStartAsync_ShouldContinueWithNoArgumentsAndPushNoSignal_WhenTheAgentsAbnormalCauseArrives30MsLate()
    {
        var conversation = SeedAnsweredMarkedCall(agentCause: null, agentLeftAt: null);
        var (consumer, client, channels) = DirectConsumer();
        using (consumer)
        {
            await RunOnFakeClockAsync(
                () => consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None),
                atMs: ms =>
                {
                    if (ms == 30)
                    {
                        _agentLeg.LeftAt = T0.AddMilliseconds(30);
                        _agentLeg.HangupCause = HangupCause.RequestedChannelNotAvailable;
                    }
                });
        }

        using var scope = new AssertionScope();
        _signals.Should().BeEmpty("an abnormal agent death is not surveyed");
        conversation.State.Should().Be(ConversationState.WrapUp);
        conversation.Metadata["agentLegAbnormal"].Should().Be("true");
        await channels.Received(1).ContinueAsync(CallerChannelId, null, null, null, null, Arg.Any<CancellationToken>());
        await channels.DidNotReceive().HangupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Events.OfType<VoiceAgentHangupEvent>().Should().ContainSingle(e => e.Abnormal && e.CallerUp && e.CallerChannel == CallerChannel);
    }

    /// <summary>Spec scenario "The cause wait expires".</summary>
    [Fact]
    public async Task HandleCsatStartAsync_ShouldSurveyWarnOnceAndCountOnce_WhenTheAgentCauseWaitExpires()
    {
        var conversation = SeedAnsweredMarkedCall(agentCause: null, agentLeftAt: null);
        var (consumer, client, channels) = DirectConsumer();
        using (consumer)
            await RunOnFakeClockAsync(() => consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None));

        using var scope = new AssertionScope();
        _signals.Should().ContainSingle().Which.CustomerChannel.Should().Be(CallerChannel);
        _signalTimes.Single().Should().BeOnOrAfter(T0.AddMilliseconds(500), "the wait ran to its bound");
        conversation.Metadata["agentLegAbnormal"].Should().Be("false");
        Interlocked.Read(ref _waitExpiredCount).Should().Be(1);
        Warnings(nameof(VoiceConversationBridge)).Should().ContainSingle(r => r.Message.Contains("500", StringComparison.Ordinal));
        await channels.DidNotReceive().HangupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await channels.DidNotReceive().ContinueAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Spec scenario "A clean hangup does not wait the full bound".</summary>
    [Fact]
    public async Task HandleCsatStartAsync_ShouldPushTheSignalWithin100Ms_WhenTheCleanHangupArrives20MsLate()
    {
        var conversation = SeedAnsweredMarkedCall(agentCause: null, agentLeftAt: null);
        var (consumer, client, _) = DirectConsumer();
        using (consumer)
        {
            await RunOnFakeClockAsync(
                () => consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None),
                atMs: ms =>
                {
                    if (ms == 20)
                    {
                        _agentLeg.LeftAt = T0.AddMilliseconds(20);
                        _agentLeg.HangupCause = HangupCause.NormalClearing;
                    }
                });
        }

        using var scope = new AssertionScope();
        _signals.Should().ContainSingle();
        _signalTimes.Single().Should().BeOnOrBefore(T0.AddMilliseconds(100));
        conversation.Metadata["agentLegAbnormal"].Should().Be("false");
        Interlocked.Read(ref _waitExpiredCount).Should().Be(0);
        Events.OfType<VoiceAgentHangupEvent>().Should().ContainSingle(e => !e.Abnormal && e.CallerUp);
    }

    /// <summary>
    /// Verifier P3, the exception path: the agent leg died abnormally and the wrap-up then fails (the store throws). The
    /// call still ends with the agent leg's cause: ARI <c>continue</c> with no arguments, never an ARI hangup (which
    /// would overwrite the cause with 16).
    /// </summary>
    [Fact]
    public async Task HandleCsatStartAsync_ShouldContinueWithNoArguments_WhenTheWrapUpFailsAfterAnAbnormalVerdict()
    {
        SeedAnsweredMarkedCall(agentCause: HangupCause.RequestedChannelNotAvailable, agentLeftAt: T0);
        _conversations.SaveAsync(Arg.Any<Conversation>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("the store is unreachable")));
        var (consumer, client, channels) = DirectConsumer();
        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None);

        using var scope = new AssertionScope();
        _signals.Should().BeEmpty();
        await channels.Received(1).ContinueAsync(CallerChannelId, null, null, null, null, Arg.Any<CancellationToken>());
        await channels.DidNotReceive().HangupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The control of the test above: a clean verdict whose wrap-up fails is hung up, as before.</summary>
    [Fact]
    public async Task HandleCsatStartAsync_ShouldHangUp_WhenTheWrapUpFailsAfterACleanVerdict()
    {
        SeedAnsweredMarkedCall(agentCause: HangupCause.NormalClearing, agentLeftAt: T0);
        _conversations.SaveAsync(Arg.Any<Conversation>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("the store is unreachable")));
        var (consumer, client, channels) = DirectConsumer();
        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None);

        using var scope = new AssertionScope();
        _signals.Should().BeEmpty();
        await channels.Received(1).HangupAsync(CallerChannelId, Arg.Any<CancellationToken>());
        await channels.DidNotReceive().ContinueAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // ─── Task 2.3: wrap-up at the survey step (spec "Agent wrap-up does not wait for the voice survey") ─────

    [Fact]
    public async Task HandleCsatStartAsync_ShouldWrapUpReleaseAndEnterAcwOnce_WhenTheCallersLaterHangupEndsTheCall()
    {
        var conversation = SeedAnsweredMarkedCall(agentCause: HangupCause.NormalClearing, agentLeftAt: T0);
        var (consumer, client, _) = DirectConsumer();
        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None);

        conversation.State.Should().Be(ConversationState.WrapUp, "the wrap-up runs at the survey step, not at the call's end");
        await _capacity.Received(1).ReleaseAsync(Arg.Any<TenantId>(), EntityId.From(AgentGuid), Arg.Any<ChannelType>(), Arg.Any<CancellationToken>());
        await _agents.Received(1).SaveAsync(Arg.Is<Agent>(a => a.State == AgentState.ACW), Arg.Any<CancellationToken>());

        // The caller rates and hangs up: the bridge's CallEndedEvent is the idempotent fallback and changes nothing.
        var before = Events.OfType<ConversationStateChangedEvent>().Count();
        await _bridge.HandleEventAsync(new CallEndedEvent("s-csat", "primary", T0.AddSeconds(20), null, TimeSpan.FromSeconds(140), TimeSpan.FromSeconds(120)));

        using var scope = new AssertionScope();
        Events.OfType<ConversationStateChangedEvent>().Should().HaveCount(before, "no second state change");
        Events.OfType<VoiceAgentHangupEvent>().Should().ContainSingle("published once, at the survey step");
        await _capacity.Received(1).ReleaseAsync(Arg.Any<TenantId>(), EntityId.From(AgentGuid), Arg.Any<ChannelType>(), Arg.Any<CancellationToken>());
        await _agents.Received(1).SaveAsync(Arg.Is<Agent>(a => a.State == AgentState.ACW), Arg.Any<CancellationToken>());
    }

    // ─── Task 2.3: refusals (spec "Voice survey entry after the agent leaves", "Transferred calls are not surveyed") ─

    [Fact]
    public async Task HandleCsatStartAsync_ShouldWrapUpAndHangUpWithNoSignal_WhenTheConversationWasBlindTransferred()
    {
        var conversation = SeedAnsweredMarkedCall(agentCause: HangupCause.NormalClearing, agentLeftAt: T0);
        conversation.SetMetadata(VoiceConversationBridge.CsatTransferredKey, "true");
        var (consumer, client, channels) = DirectConsumer();
        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None);

        using var scope = new AssertionScope();
        _signals.Should().BeEmpty();
        conversation.State.Should().Be(ConversationState.WrapUp, "the refused call is still wrapped up");
        await channels.Received(1).HangupAsync(CallerChannelId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleCsatStartAsync_ShouldHangUpPushNothingAndWarnOnce_WhenNoConversationHasTheLinkedId()
    {
        var (consumer, client, channels) = DirectConsumer();
        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart("1733400000.99"), CancellationToken.None);

        using var scope = new AssertionScope();
        _signals.Should().BeEmpty();
        await channels.Received(1).HangupAsync(CallerChannelId, Arg.Any<CancellationToken>());
        Warnings(nameof(CsatVoiceEntry)).Should().ContainSingle(r => r.Message.Contains("1733400000.99", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ConversationState.Queued)]
    [InlineData(ConversationState.WrapUp)]
    public async Task HandleCsatStartAsync_ShouldHangUpWithNoSignal_WhenTheCallIsNotInProgress(ConversationState state)
    {
        SeedAnsweredMarkedCall(agentCause: HangupCause.NormalClearing, agentLeftAt: T0, state);
        var (consumer, client, channels) = DirectConsumer();
        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None);

        _signals.Should().BeEmpty();
        await channels.Received(1).HangupAsync(CallerChannelId, Arg.Any<CancellationToken>());
        await _conversations.DidNotReceive().SaveAsync(Arg.Any<Conversation>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleCsatStartAsync_ShouldHangUp_WhenTheHostHasNoVoiceAmiSide()
    {
        SeedAnsweredMarkedCall(agentCause: HangupCause.NormalClearing, agentLeftAt: T0);
        var (consumer, client, channels) = DirectConsumer(withEntry: false);
        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None);

        _signals.Should().BeEmpty();
        await channels.Received(1).HangupAsync(CallerChannelId, Arg.Any<CancellationToken>());
    }

    /// <summary>Spec scenario "No active survey releases the caller at once" (the push half; the release is Pro's).</summary>
    [Fact]
    public async Task HandleCsatStartAsync_ShouldPushTheVoiceSignalWithAnEmptySurveyId_WhenTheTenantHasNoActiveCsatSurvey()
    {
        SeedAnsweredMarkedCall(agentCause: HangupCause.NormalClearing, agentLeftAt: T0);
        _surveys.GetActiveAsync(new TenantId(Tenant), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Survey>>([]));
        var (consumer, client, channels) = DirectConsumer();
        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None);

        var signal = _signals.Should().ContainSingle().Subject;
        signal.SurveyId.Should().BeEmpty();
        signal.CustomerChannel.Should().Be(CallerChannel);
        await channels.DidNotReceive().HangupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────────────────────────────

    private SessionParticipant _agentLeg = null!;

    private Conversation SeedAnsweredMarkedCall(
        HangupCause? agentCause, DateTimeOffset? agentLeftAt, ConversationState state = ConversationState.Active)
    {
        var contact = new Contact { ContactId = EntityId.New(), TenantId = new TenantId(Tenant), PreferredLanguage = "es-419", CreatedAt = T0 };
        contact.AddAddress(new ChannelAddress(ChannelType.Voice, CallerNumber));
        _contacts.GetByIdAsync(new TenantId(Tenant), contact.ContactId, Arg.Any<CancellationToken>()).Returns(contact);

        var conversation = new Conversation
        {
            ConversationId = EntityId.From("conv-8f2a1c4e"),
            TenantId = new TenantId(Tenant),
            ContactId = contact.ContactId,
            Channel = ChannelType.Voice,
            State = state,
            Owner = ConversationOwner.ForAgent(EntityId.From(AgentGuid)),
            CreatedAt = T0.AddMinutes(-3),
            VoiceLinkedId = LinkedId,
        };
        conversation.SetMetadata(CsatQueueResolver.VoiceStampKey, QueueId.Value);
        conversation.SetMetadata("customerChannel", CallerChannel);
        _conversations.FindByVoiceLinkedIdAsync(new TenantId(Tenant), LinkedId, Arg.Any<CancellationToken>())
            .Returns(conversation);
        _conversations.GetByIdAsync(new TenantId(Tenant), conversation.ConversationId, Arg.Any<CancellationToken>())
            .Returns(conversation);

        var session = new CallSession("s-csat", LinkedId, "primary", CallDirection.Inbound)
        {
            TenantId = Tenant,
            QueueName = $"{Tenant}-support-tier1",
            ConnectedAt = T0.AddMinutes(-2),
        };
        AddLeg(session, CallerChannel, ParticipantRole.Caller, cause: null, leftAt: null);
        _agentLeg = AddLeg(session, $"PJSIP/{Tenant}-agent-{AgentGuid}-0000002b", ParticipantRole.Destination, agentCause, agentLeftAt);
        _sessions.GetByLinkedId(LinkedId).Returns(session);
        _sessions.GetById("s-csat").Returns(session);
        return conversation;
    }

    // CallSession.AddParticipant is SDK-internal (this assembly is not in its InternalsVisibleTo list).
    private static SessionParticipant AddLeg(
        CallSession session, string channel, ParticipantRole role, HangupCause? cause, DateTimeOffset? leftAt)
    {
        var participant = new SessionParticipant
        {
            UniqueId = channel,
            Channel = channel,
            Technology = "PJSIP",
            Role = role,
            HangupCause = cause,
            LeftAt = leftAt,
            JoinedAt = T0.AddMinutes(-2).AddSeconds(-5),
        };
        var add = typeof(CallSession).GetMethod("AddParticipant", BindingFlags.Instance | BindingFlags.NonPublic)
                  ?? throw new InvalidOperationException("CallSession.AddParticipant not found.");
        add.Invoke(session, [participant]);
        return participant;
    }

    private static StasisStartEvent CsatStart(string linkedId = LinkedId) => new()
    {
        Type = "StasisStart",
        Application = "verbara",
        Args = ["csat", linkedId],
        Channel = new AriChannel { Id = CallerChannelId, Name = CallerChannel },
    };

    /// <summary>A leader consumer whose one ARI connection is open; its observer and the client's channels.</summary>
    private async Task<(StasisInboundConsumer Consumer, IObserver<AriEvent> Observer, IAriChannelsResource Channels)>
        ConnectedConsumerAsync()
    {
        var channels = Substitute.For<IAriChannelsResource>();
        channels.GetVariableAsync(Arg.Any<string>(), "TENANT_ID", Arg.Any<CancellationToken>())
            .Returns(new AriVariable { Value = Tenant });
        var client = Substitute.For<IAriClient>();
        client.Channels.Returns(channels);
        IObserver<AriEvent>? observer = null;
        client.Subscribe(Arg.Any<IObserver<AriEvent>>()).Returns(ci =>
        {
            observer = ci.Arg<IObserver<AriEvent>>();
            return Substitute.For<IDisposable>();
        });
        var factory = Substitute.For<IAriClientFactory>();
        factory.Create(Arg.Any<AriClientOptions>()).Returns(client);
        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(true);
        leader.Resource.Returns(VoiceLeaderResources.Inbound);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Asterisk:Ari:BaseUrl"] = "http://asterisk:8088",
            ["Asterisk:Ari:Username"] = "verbara",
            ["Asterisk:Ari:Password"] = "secret",
            ["Asterisk:Ari:Application"] = "verbara",
        }).Build();
        var consumer = new StasisInboundConsumer(
            factory, leader, Substitute.For<IDidRouteStore>(), _queues, Substitute.For<IReasonHintResolver>(),
            Substitute.For<IServiceHeartbeat>(), config, NullLogger<StasisInboundConsumer>.Instance,
            new FakeTimeProvider(T0), meterFactory: null, campaigns: null,
            csatEntry: NewEntry());
        await consumer.EvaluateLeadershipAsync(CancellationToken.None);
        observer.Should().NotBeNull("the leader subscribes its ARI connection");
        return (consumer, observer!, channels);
    }

    private CsatVoiceEntry NewEntry() => new(_bridge, _endSource, _loggerFactory.CreateLogger<CsatVoiceEntry>());

    /// <summary>A consumer (never connected) whose csat arm is driven directly, with its client's channels.</summary>
    private (StasisInboundConsumer Consumer, IAriClient Client, IAriChannelsResource Channels) DirectConsumer(
        bool withEntry = true)
    {
        var channels = Substitute.For<IAriChannelsResource>();
        channels.GetVariableAsync(Arg.Any<string>(), "TENANT_ID", Arg.Any<CancellationToken>())
            .Returns(new AriVariable { Value = Tenant });
        var client = Substitute.For<IAriClient>();
        client.Channels.Returns(channels);
        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(true);
        var consumer = new StasisInboundConsumer(
            Substitute.For<IAriClientFactory>(), leader, Substitute.For<IDidRouteStore>(), _queues,
            Substitute.For<IReasonHintResolver>(), Substitute.For<IServiceHeartbeat>(),
            new ConfigurationBuilder().Build(), NullLogger<StasisInboundConsumer>.Instance,
            csatEntry: withEntry ? NewEntry() : null);
        return (consumer, client, channels);
    }

    /// <summary>
    /// Runs <paramref name="handler"/> on the fake clock: before each 5-ms step <paramref name="atMs"/> sees the elapsed
    /// milliseconds (to change the agent leg as the Sdk would), until the handler ends or 1 s of fake time passed.
    /// </summary>
    private async Task RunOnFakeClockAsync(Func<Task> handler, Action<int>? atMs = null)
    {
        var task = handler();
        for (var elapsed = 0; elapsed <= 1000 && !task.IsCompleted; elapsed += 5)
        {
            atMs?.Invoke(elapsed);
            _time.Advance(TimeSpan.FromMilliseconds(5));
            await Task.WhenAny(task, Task.Delay(20)); // fence-allow: LOOP-DRIVER — lets a continuation the fake clock released reach its next delay
        }

        task.IsCompleted.Should().BeTrue("the handler ends within its 500 ms bound");
        await task;
    }

    private IReadOnlyList<PlatformEvent> Events
    {
        get { lock (_events) return [.. _events]; }
    }

    private IReadOnlyList<CapturedLogRecord> Warnings(string category) =>
        [.. _logs.Records.Where(r => r.Level == LogLevel.Warning && r.Category.EndsWith(category, StringComparison.Ordinal))];

    /// <summary>The handler runs fire-and-forget off the ARI pump: wait (bounded) for its one signal.</summary>
    private async Task<CsatConversationEndedSignal> SingleSignalAsync()
    {
        for (var i = 0; i < 200 && _signals.Count == 0; i++)
            await Task.Delay(10); // fence-allow: LOOP-DRIVER — poll pacing for the consumer's fire-and-forget csat handler
        return _signals.Should().ContainSingle("the csat arm pushes one signal for the marked call").Subject;
    }
}
