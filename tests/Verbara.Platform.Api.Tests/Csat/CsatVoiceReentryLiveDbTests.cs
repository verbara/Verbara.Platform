using System.Reactive.Subjects;
using System.Reflection;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Health;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Routing.Inbound;
using Verbara.Platform.Storage.Postgres;
using Verbara.Platform.Surveys;
using Verbara.Platform.Typification.Resolution;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Responses;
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
/// A Testcontainers Postgres with the real embedded <c>Storage.Postgres</c> migrations, shared by the tests of
/// <see cref="CsatVoiceReentryLiveDbTests"/> (each test uses a tenant of its own).
/// </summary>
public sealed class CsatVoiceReentryPostgresFixture : IAsyncLifetime
{
    private IContainer? _container;
    private ServiceProvider? _services;

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    /// <summary>The real Postgres conversation store, as <c>AddPostgresStorage</c> registers it.</summary>
    internal IConversationStore Conversations => _services!.GetRequiredService<IConversationStore>();

    public async Task InitializeAsync()
    {
        _container = new ContainerBuilder("postgres:18-alpine")
            .WithEnvironment("POSTGRES_PASSWORD", "postgres")
            .WithEnvironment("POSTGRES_DB", "postgres")
            .WithPortBinding(5432, true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilCommandIsCompleted("pg_isready", "-U", "postgres", "-h", "127.0.0.1"))
            .Build();
        await _container.StartAsync();
        DataSource = NpgsqlDataSource.Create(
            $"Host={_container.Hostname};Port={_container.GetMappedPublicPort(5432)};" +
            "Database=postgres;Username=postgres;Password=postgres");

        var assembly = typeof(Verbara.Platform.Storage.Postgres.ServiceCollectionExtensions).Assembly;
        const string prefix = "Verbara.Platform.Storage.Postgres.Migrations.";
        var resources = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        resources.Should().NotBeEmpty();
        await using (var conn = await DataSource.OpenConnectionAsync())
        {
            foreach (var resourceName in resources)
            {
                await using var stream = assembly.GetManifestResourceStream(resourceName)!;
                using var reader = new StreamReader(stream);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = await reader.ReadToEndAsync();
                await cmd.ExecuteNonQueryAsync();
            }
        }

        _services = new ServiceCollection().AddPostgresStorage(DataSource).AddLogging().BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        if (_services is not null) await _services.DisposeAsync();
        if (DataSource is not null) await DataSource.DisposeAsync();
        if (_container is not null) await _container.DisposeAsync();
    }
}

/// <summary>
/// csat-reaches-the-customer task 2.3, the re-entry test it owed, and task 2.12's race between <c>StasisStart(csat)</c>
/// and the later <see cref="CallEndedEvent"/>. Each call is driven through <see cref="VoiceConversationBridge"/>'s own
/// conversation create (inbound, campaign) or link (callback rescue) on the real Postgres conversation store: no
/// conversation lookup is stubbed and no channel variable is set by hand on the conversation. The caller then enters
/// <c>Stasis(verbara,csat,${CHANNEL(linkedid)})</c> through the <c>csat</c> arm of <see cref="StasisInboundConsumer"/>,
/// which finds the conversation by the channel's <c>TENANT_ID</c> and that linked id.
/// </summary>
public sealed class CsatVoiceReentryLiveDbTests : IClassFixture<CsatVoiceReentryPostgresFixture>, IDisposable
{
    private const string AgentGuid = "11111111111111111111111111111111";
    private const string CustomerNumber = "+5215550100";
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tenant = "ten-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _linkedId = "1733400" + Random.Shared.Next(100_000, 999_999) + ".42";
    private readonly string _callerChannel;
    private readonly string _callerChannelId;
    private readonly EntityId _queueId = EntityId.From("queue-support");
    private readonly IConversationStore _store;
    private readonly ICallSessionManager _sessions = Substitute.For<ICallSessionManager>();
    private readonly Subject<SessionDomainEvent> _sessionEvents = new();
    private readonly IAmiConnection _ami = Substitute.For<IAmiConnection>();
    private readonly VerbaraServerPool _serverPool = new(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);
    private readonly IContactIdentityResolver _identities = Substitute.For<IContactIdentityResolver>();
    private readonly IContactStore _contacts = Substitute.For<IContactStore>();
    private readonly IAgentStore _agents = Substitute.For<IAgentStore>();
    private readonly IQueueStore _queues = Substitute.For<IQueueStore>();
    private readonly ISurveyStore _surveys = Substitute.For<ISurveyStore>();
    private readonly IAgentCapacityService _capacity = Substitute.For<IAgentCapacityService>();
    private readonly PlatformEventBus _bus = new();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly List<CsatConversationEndedSignal> _signals = [];
    private readonly List<PlatformEvent> _events = [];
    private readonly IDisposable _signalTap;
    private readonly IDisposable _eventTap;
    private readonly VoiceConversationBridge _bridge;
    private readonly CsatConversationEndSource _endSource;
    private readonly Contact _contact;

    public CsatVoiceReentryLiveDbTests(CsatVoiceReentryPostgresFixture fixture)
    {
        _store = fixture.Conversations;
        _callerChannel = $"PJSIP/t-7f3a-{Random.Shared.Next(0x1000_0000, int.MaxValue):x8}";
        _callerChannelId = _linkedId;
        _sessions.Events.Returns(_sessionEvents);
        _clock.UtcNow.Returns(T0);
        _serverPool.AddExistingServer("primary", new VerbaraServer(_ami, NullLogger<VerbaraServer>.Instance));

        var queue = new Queue
        {
            QueueId = _queueId,
            TenantId = new TenantId(_tenant),
            Name = "support",
            Csat = new CsatConfig(Enabled: true, PreferredChannel: null, PromptTemplateId: null, SamplingRatePercent: 100),
            CreatedAt = T0,
        };
        _queues.GetByIdAsync(new TenantId(_tenant), _queueId, Arg.Any<CancellationToken>()).Returns(queue);
        _queues.GetByNameAsync(new TenantId(_tenant), "support", Arg.Any<CancellationToken>()).Returns(queue);
        _queues.ListAsync(Arg.Any<TenantId>(), Arg.Any<PagedQuery>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<Queue>([queue], 1, 1, 500));
        _surveys.GetActiveAsync(new TenantId(_tenant), Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<IReadOnlyList<Survey>>([new Survey
            {
                SurveyId = EntityId.From("srv-csat-v1"),
                TenantId = new TenantId(_tenant),
                Name = "CSAT",
                Type = SurveyType.Csat,
                Questions = [],
            }]));
        _contact = new Contact { ContactId = EntityId.New(), TenantId = new TenantId(_tenant), PreferredLanguage = "es-419", CreatedAt = T0 };
        _contact.AddAddress(new ChannelAddress(ChannelType.Voice, CustomerNumber));
        _identities.ResolveAsync(new TenantId(_tenant), Arg.Any<ChannelAddress>(), Arg.Any<CancellationToken>()).Returns(_contact);
        _contacts.GetByIdAsync(new TenantId(_tenant), _contact.ContactId, Arg.Any<CancellationToken>()).Returns(_contact);
        var agent = new Agent
        {
            AgentId = EntityId.From(AgentGuid),
            TenantId = new TenantId(_tenant),
            UserId = EntityId.New(),
            DisplayName = "Ana",
            State = AgentState.Available,
            CreatedAt = T0,
        };
        _agents.GetByIdAsync(new TenantId(_tenant), EntityId.From(AgentGuid), Arg.Any<CancellationToken>()).Returns(agent);

        // Every channel variable reads as unset unless a path sets it on the caller's leg below.
        _ami.SendActionAsync<GetVarResponse>(Arg.Any<ManagerAction>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<GetVarResponse>(new GetVarResponse { Response = "Error" }));
        StubChannelVar("TENANT_ID", _tenant);

        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(true);
        leader.Resource.Returns(VoiceLeaderResources.AmiOwner);
        _bridge = new VoiceConversationBridge(
            _sessions, _serverPool, _store, _identities, _contacts, _agents, _queues, _capacity, _bus, leader, _clock,
            NullLogger<VoiceConversationBridge>.Instance, TimeProvider.System);
        _endSource = new CsatConversationEndSource(
            _bus, _store, _queues, _surveys, _contacts, CsatEmailReplySecrets.Usable(), NullLogger<CsatConversationEndSource>.Instance);
        _signalTap = _endSource.Ended.Subscribe(signal =>
        {
            lock (_signals)
                _signals.Add(signal);
        });
        _eventTap = _bus.Events.Subscribe(e =>
        {
            lock (_events)
                _events.Add(e);
        });
    }

    public void Dispose()
    {
        _signalTap.Dispose();
        _eventTap.Dispose();
        _endSource.Dispose();
        _bridge.Dispose();
        _bus.Dispose();
        _sessionEvents.Dispose();
    }

    /// <summary>
    /// Task 2.3, the re-entry test: an answered call on a CSAT queue, created (inbound, campaign) or linked (callback
    /// rescue) by the bridge itself on Postgres, whose agent hangs up cleanly with the caller up. The caller's
    /// <c>StasisStart(csat, linked id)</c> finds that conversation, wraps it up and pushes one signal addressed to the
    /// caller's channel; the callback case resolves the rescue conversation, with <c>direction</c>
    /// <c>callback-rescue</c>.
    /// </summary>
    [Theory]
    [InlineData("inbound")]
    [InlineData("campaign")]
    [InlineData("callback")]
    public async Task HandleCsatStartAsync_ShouldWrapUpAndSurveyTheBridgesOwnConversation_WhenTheCallerReentersAfterTheAgentLeft(
        string path)
    {
        var rescueId = await AnswerCallAsync(path);
        AgentHangsUp(HangupCause.NormalClearing);
        var (consumer, client, channels) = Consumer();

        using (consumer)
            await consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None);

        var conversation = await _store.FindByVoiceLinkedIdAsync(new TenantId(_tenant), _linkedId, CancellationToken.None);
        var all = await _store.ListAsync(new TenantId(_tenant), new ConversationQuery { Page = 1, PageSize = 50 }, CancellationToken.None);
        using var scope = new AssertionScope();
        all.Items.Should().ContainSingle("the bridge tracks one conversation per call");
        conversation.Should().NotBeNull();
        conversation!.State.Should().Be(ConversationState.WrapUp);
        conversation.Metadata.Should().Contain("agentLegAbnormal", "false");
        conversation.Metadata.Should().Contain(CsatQueueResolver.VoiceStampKey, _queueId.Value);
        var signal = Signals.Should().ContainSingle().Subject;
        signal.ConversationId.Should().Be(conversation.ConversationId.Value);
        signal.CustomerChannel.Should().Be(_callerChannel);
        signal.NativeChannel.Should().Be("voice");
        await channels.DidNotReceive().HangupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        if (path == "campaign")
            conversation.Metadata.Should().Contain("campaignId", "camp-7");
        if (path == "callback")
        {
            conversation.ConversationId.Should().Be(rescueId);
            conversation.Metadata.Should().Contain("direction", "callback-rescue");
        }
    }

    /// <summary>
    /// Task 2.12, the race of task 2.3: the caller's <c>StasisStart(csat)</c> and the call's <see cref="CallEndedEvent"/>
    /// (the caller hung up during the survey step) reach the pod together. Whichever runs first, the call is wrapped up
    /// once: one <c>Active → WrapUp</c> change, one capacity release, one ACW. Its widened-window control injects a delay
    /// in the survey step between the agent-leg verdict and the call's lock, so the <c>CallEndedEvent</c> always wraps
    /// the call up first; the tree without the re-read under the lock wraps it up twice.
    /// </summary>
    [Fact]
    public async Task HandleCsatStartAsync_ShouldWrapTheCallUpOnce_WhenTheCallEndedEventArrivesDuringTheSurveyStep()
    {
        await AnswerCallAsync("inbound");
        AgentHangsUp(HangupCause.NormalClearing);
        var (consumer, client, _) = Consumer();

        using (consumer)
        {
            var csat = Task.Run(() => consumer.HandleCsatStartAsync(client, CsatStart(), CancellationToken.None));
            var ended = Task.Run(() => _bridge.HandleEventAsync(
                new CallEndedEvent("s-" + _linkedId, "primary", T0.AddSeconds(20), null, TimeSpan.FromSeconds(140), TimeSpan.FromSeconds(120))));
            await Task.WhenAll(csat, ended).WaitAsync(TimeSpan.FromSeconds(30));
        }

        var conversation = await _store.FindByVoiceLinkedIdAsync(new TenantId(_tenant), _linkedId, CancellationToken.None);
        using var scope = new AssertionScope();
        conversation!.State.Should().Be(ConversationState.WrapUp);
        Events.OfType<ConversationStateChangedEvent>()
            .Count(e => e.NewState == nameof(ConversationState.WrapUp))
            .Should().Be(1, "one wrap-up per call, whichever of the survey step and the call's end runs first");
        await _capacity.Received(1).ReleaseAsync(
            new TenantId(_tenant), EntityId.From(AgentGuid), Arg.Any<ChannelType>(), Arg.Any<CancellationToken>());
        Events.OfType<VoiceAgentHangupEvent>().Should().ContainSingle("one wrap-up per call publishes one agent-hangup event");
        Signals.Count.Should().BeLessThanOrEqualTo(1);
    }

    // ─── Driving a call through the bridge ──────────────────────────────────────────────────────────────

    private CallSession _session = null!;
    private SessionParticipant _agentLeg = null!;

    /// <summary>Drives one path to an answered call; returns the rescue conversation's id for the callback path.</summary>
    private async Task<EntityId?> AnswerCallAsync(string path)
    {
        var sessionId = "s-" + _linkedId;
        _session = new CallSession(sessionId, _linkedId, "primary", CallDirection.Inbound);
        AddLeg(_session, _callerChannel, ParticipantRole.Caller, T0.AddMinutes(-3));
        _sessions.GetById(sessionId).Returns(_session);
        _sessions.GetByLinkedId(_linkedId).Returns(_session);

        EntityId? rescueId = null;
        switch (path)
        {
            case "campaign":
                StubChannelVar("DIALER_CAMPAIGN_ID", "camp-7");
                StubChannelVar("DIALER_NUMBER", CustomerNumber);
                StubChannelVar("DIALER_CONTACT_ID", "dc-1");
                StubChannelVar("DIALER_ACTION_ID", "act-1");
                break;
            case "callback":
                // The rescue conversation CallbackOriginator saves before its Originate, named on the leg it dials.
                var rescue = new Conversation
                {
                    ConversationId = EntityId.New(),
                    TenantId = new TenantId(_tenant),
                    ContactId = _contact.ContactId,
                    Channel = ChannelType.Voice,
                    State = ConversationState.Queued,
                    QueuePriority = -1,
                    CreatedAt = T0.AddMinutes(-4),
                };
                rescue.SetMetadata("direction", "callback-rescue");
                rescue.SetMetadata("rescuedFrom", EntityId.New().Value);
                rescue.SetMetadata("callbackAttempts", "1");
                await _store.SaveAsync(rescue, CancellationToken.None);
                StubChannelVar("VERBARA_OUTBOUND_ID", rescue.ConversationId.Value);
                rescueId = rescue.ConversationId;
                break;
        }

        var queueName = $"{_tenant}-support";
        var agentInterface = $"PJSIP/{_tenant}-agent-{AgentGuid}";
        await _bridge.HandleEventAsync(new CallStartedEvent(sessionId, "primary", T0.AddMinutes(-3), CallDirection.Inbound, null));
        await _bridge.HandleEventAsync(new CallQueuedEvent(sessionId, "primary", T0.AddMinutes(-3), queueName, 1));
        _session.QueueName = queueName;
        _agentLeg = AddLeg(_session, $"{agentInterface}-0000002b", ParticipantRole.Destination, T0.AddMinutes(-2).AddSeconds(-1));
        _session.ConnectedAt = T0.AddMinutes(-2);
        await _bridge.HandleEventAsync(new CallConnectedEvent(sessionId, "primary", T0.AddMinutes(-2), agentInterface, queueName, TimeSpan.FromSeconds(3))
        {
            AgentInterface = agentInterface,
        });

        var answered = await _store.FindByVoiceLinkedIdAsync(new TenantId(_tenant), _linkedId, CancellationToken.None);
        answered.Should().NotBeNull("the bridge tracks the {0} call", path);
        answered!.State.Should().Be(ConversationState.Active, "the agent answered");
        return rescueId;
    }

    private void AgentHangsUp(HangupCause cause)
    {
        _agentLeg.LeftAt = T0;
        _agentLeg.HangupCause = cause;
    }

    private void StubChannelVar(string variable, string value) =>
        _ami.SendActionAsync<GetVarResponse>(
                Arg.Is<ManagerAction>(a => a is GetVarAction && ((GetVarAction)a).Variable == variable),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<GetVarResponse>(new GetVarResponse { Response = "Success", Value = value }));

    // CallSession.AddParticipant is SDK-internal (this assembly is not in its InternalsVisibleTo list).
    private static SessionParticipant AddLeg(CallSession session, string channel, ParticipantRole role, DateTimeOffset joinedAt)
    {
        var participant = new SessionParticipant
        {
            UniqueId = channel,
            Channel = channel,
            Technology = "PJSIP",
            Role = role,
            JoinedAt = joinedAt,
        };
        var add = typeof(CallSession).GetMethod("AddParticipant", BindingFlags.Instance | BindingFlags.NonPublic)
                  ?? throw new InvalidOperationException("CallSession.AddParticipant not found.");
        add.Invoke(session, [participant]);
        return participant;
    }

    private StasisStartEvent CsatStart() => new()
    {
        Type = "StasisStart",
        Application = "verbara",
        Args = ["csat", _linkedId],
        Channel = new AriChannel { Id = _callerChannelId, Name = _callerChannel },
    };

    /// <summary>A consumer (never connected) whose csat arm is driven directly, with its client's channels.</summary>
    private (StasisInboundConsumer Consumer, IAriClient Client, IAriChannelsResource Channels) Consumer()
    {
        var channels = Substitute.For<IAriChannelsResource>();
        channels.GetVariableAsync(Arg.Any<string>(), "TENANT_ID", Arg.Any<CancellationToken>())
            .Returns(new AriVariable { Value = _tenant });
        var client = Substitute.For<IAriClient>();
        client.Channels.Returns(channels);
        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(true);
        var consumer = new StasisInboundConsumer(
            Substitute.For<IAriClientFactory>(), leader, Substitute.For<IDidRouteStore>(), _queues,
            Substitute.For<IReasonHintResolver>(), Substitute.For<IServiceHeartbeat>(),
            new ConfigurationBuilder().Build(), NullLogger<StasisInboundConsumer>.Instance,
            csatEntry: new CsatVoiceEntry(_bridge, _endSource, NullLogger<CsatVoiceEntry>.Instance));
        return (consumer, client, channels);
    }

    private IReadOnlyList<CsatConversationEndedSignal> Signals
    {
        get { lock (_signals) return [.. _signals]; }
    }

    private IReadOnlyList<PlatformEvent> Events
    {
        get { lock (_events) return [.. _events]; }
    }
}
