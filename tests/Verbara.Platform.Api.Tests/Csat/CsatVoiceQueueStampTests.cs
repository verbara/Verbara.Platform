using System.Reactive.Subjects;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.InMemory;
using Verbara.Platform.Storage.Postgres;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using Verbara.Sdk.Ami.Connection;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 1.2 (design D-queue-link, spec csat "CSAT queue of a conversation"): the voice bridge
/// stamps <c>csatQueueId</c> once, from the first <see cref="CallConnectedEvent"/>'s own queue name, found by the
/// tenant-scoped <see cref="IQueueStore.GetByNameAsync"/> after the <c>{tenant}-</c> prefix is stripped, and the end
/// signal resolves the queue from that stamp. Run against the PostgreSQL and the in-memory queue store, each holding
/// 501 queues of which only the last by name, <c>zz-csat</c>, has CSAT enabled: a lookup through one page of
/// <c>ListAsync</c> (500 rows ordered by name) never finds it (audit round 2, F1).
/// </summary>
public sealed class CsatVoiceQueueStampTests
    : IClassFixture<Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private const string Tenant = "acme";
    private const string AgentGuid = "11111111111111111111111111111111";
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer _postgres;

    public CsatVoiceQueueStampTests(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        => _postgres = postgres;

    public static TheoryData<string> Stores => new() { "postgres", "in-memory" };

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task HandleEventAsync_ShouldStampTheQueuePastTheFirst500_WhenTheCallFirstConnectsFromIt(string store)
    {
        await using var env = await Env.CreateAsync(store, _postgres);
        var csatQueueId = await env.SeedQueuesAsync();
        var conversation = await env.SeedQueuedCallAsync("link-zz");

        await env.ConnectAsync("link-zz", $"{Tenant}-zz-csat");
        var stored = await env.ReloadAsync(conversation);
        var signal = await env.SignalAsync(stored);

        using var scope = new AssertionScope();
        stored.Metadata.Should().ContainKey(CsatQueueResolver.VoiceStampKey)
            .WhoseValue.Should().Be(csatQueueId.Value, "the first connection's queue is the call's CSAT queue");
        stored.QueueId.Should().BeNull("the bridge never writes QueueId");
        stored.Owner.Should().Be(ConversationOwner.ForAgent(EntityId.From(AgentGuid)));
        signal.QueueName.Should().Be("zz-csat");
        signal.CsatEnabled.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task HandleEventAsync_ShouldLeaveNoStampAndLogOneWarning_WhenNoQueueOfTheTenantHasThatName(string store)
    {
        await using var env = await Env.CreateAsync(store, _postgres);
        await env.SeedQueuesAsync();
        var conversation = await env.SeedQueuedCallAsync("link-unknown");

        await env.ConnectAsync("link-unknown", $"{Tenant}-no-such-queue");
        var stored = await env.ReloadAsync(conversation);
        var signal = await env.SignalAsync(stored);

        using var scope = new AssertionScope();
        stored.Metadata.Should().NotContainKey(CsatQueueResolver.VoiceStampKey);
        env.Logs.Records.Where(r => r.Level == LogLevel.Warning && r.Contains("no-such-queue")).Should().ContainSingle();
        signal.QueueName.Should().BeEmpty();
        signal.CsatEnabled.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task HandleEventAsync_ShouldKeepTheFirstStamp_WhenALaterConnectionNamesAnotherQueue(string store)
    {
        await using var env = await Env.CreateAsync(store, _postgres);
        var csatQueueId = await env.SeedQueuesAsync();
        var conversation = await env.SeedQueuedCallAsync("link-twice");

        await env.ConnectAsync("link-twice", $"{Tenant}-zz-csat");
        await env.ConnectAsync("link-twice", $"{Tenant}-q000");
        var stored = await env.ReloadAsync(conversation);

        stored.Metadata[CsatQueueResolver.VoiceStampKey].Should().Be(csatQueueId.Value, "the stamp is never overwritten");
    }

    private sealed class Env : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly ICallSessionManager _sessions = Substitute.For<ICallSessionManager>();
        private readonly Subject<SessionDomainEvent> _sessionEvents = new();
        private readonly VerbaraServerPool _serverPool = new(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);
        private readonly PlatformEventBus _bus = new();
        private readonly VoiceConversationBridge _bridge;

        private Env(Action<IServiceCollection> storage)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMetrics();
            services.AddDataProtection().SetApplicationName("Verbara.Platform.Api.Tests");
            storage(services);
            _services = services.BuildServiceProvider();

            _sessions.Events.Returns(_sessionEvents);
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(Now);
            var leader = Substitute.For<IClusterLeader>();
            leader.IsLeader.Returns(true);
            leader.Resource.Returns(VoiceLeaderResources.AmiOwner);
            var loggerFactory = LoggerFactory.Create(b => b.AddProvider(Logs));
            _bridge = new VoiceConversationBridge(
                _sessions, _serverPool, Conversations, Substitute.For<IContactIdentityResolver>(),
                _services.GetRequiredService<IContactStore>(), Substitute.For<IAgentStore>(), Queues,
                Substitute.For<IAgentCapacityService>(), _bus, leader, clock, loggerFactory.CreateLogger<VoiceConversationBridge>());
        }

        public LogRecordCapture Logs { get; } = new();

        private IConversationStore Conversations => _services.GetRequiredService<IConversationStore>();

        private IQueueStore Queues => _services.GetRequiredService<IQueueStore>();

        public static async Task<Env> CreateAsync(
            string store, Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        {
            Env env;
            if (store == "postgres")
            {
                var name = $"csatstamp_{Guid.NewGuid():N}";
                await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
                await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
                    await cmd.ExecuteNonQueryAsync();
                var connectionString = postgres.ConnectionStringFor(name);
                DatabaseMigrationService.ApplyMigrations(connectionString);
                env = new Env(s => s.AddPostgresStorage(connectionString));
            }
            else
            {
                env = new Env(s => s.AddInMemoryStorage());
            }

            await env._services.GetRequiredService<ISurveyStore>().SaveAsync(new Survey
            {
                SurveyId = EntityId.New(),
                TenantId = new TenantId(Tenant),
                Name = "CSAT",
                Type = SurveyType.Csat,
                Questions =
                [
                    new SurveyQuestion
                    {
                        QuestionId = EntityId.From(SurveyQuestionIds.CsatRating), Text = "How did we do?", Type = SurveyQuestionType.Scale,
                    },
                ],
            }, CancellationToken.None);
            return env;
        }

        /// <summary>500 queues named <c>q000</c>..<c>q499</c> without CSAT, then <c>zz-csat</c> with CSAT at 100 %.</summary>
        public async Task<EntityId> SeedQueuesAsync()
        {
            for (var i = 0; i < 500; i++)
            {
                await Queues.SaveAsync(new Queue
                {
                    QueueId = EntityId.New(),
                    TenantId = new TenantId(Tenant),
                    Name = $"q{i:D3}",
                    CreatedAt = Now,
                }, CancellationToken.None);
            }

            var csat = new Queue
            {
                QueueId = EntityId.New(),
                TenantId = new TenantId(Tenant),
                Name = "zz-csat",
                Csat = new CsatConfig(true, null, null, 100),
                CreatedAt = Now,
            };
            await Queues.SaveAsync(csat, CancellationToken.None);
            return csat.QueueId;
        }

        /// <summary>A queued voice call: its session (tenant stamped) and the conversation the bridge created for it.</summary>
        public async Task<Conversation> SeedQueuedCallAsync(string linkedId)
        {
            var session = new CallSession($"s-{linkedId}", linkedId, "primary", CallDirection.Inbound) { TenantId = Tenant };
            _sessions.GetById(session.SessionId).Returns(session);
            var contact = new Contact { ContactId = EntityId.New(), TenantId = new TenantId(Tenant), CreatedAt = Now };
            await _services.GetRequiredService<IContactStore>().SaveAsync(contact, CancellationToken.None);
            var conversation = new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = new TenantId(Tenant),
                ContactId = contact.ContactId,
                Channel = ChannelType.Voice,
                State = ConversationState.Queued,
                CreatedAt = Now,
                VoiceLinkedId = linkedId,
            };
            await Conversations.SaveAsync(conversation, CancellationToken.None);
            return conversation;
        }

        public Task ConnectAsync(string linkedId, string queueName) =>
            _bridge.HandleEventAsync(
                new CallConnectedEvent($"s-{linkedId}", "primary", Now, null, queueName, TimeSpan.FromSeconds(2))
                {
                    AgentInterface = $"PJSIP/{Tenant}-agent-{AgentGuid}",
                });

        public async Task<Conversation> ReloadAsync(Conversation conversation) =>
            (await Conversations.GetByIdAsync(conversation.TenantId, conversation.ConversationId, CancellationToken.None))!;

        /// <summary>The signal the end source pushes for the call's wrap-up.</summary>
        public async Task<CsatConversationEndedSignal> SignalAsync(Conversation conversation)
        {
            using var endSource = new CsatConversationEndSource(
                _bus, Conversations, Queues, _services.GetRequiredService<ISurveyStore>(),
                _services.GetRequiredService<IContactStore>(), CsatEmailReplySecrets.Usable(), NullLogger<CsatConversationEndSource>.Instance);
            var pushed = new List<CsatConversationEndedSignal>();
            using var tap = endSource.Ended.Subscribe(pushed.Add);
            // The survey step of the call pushes its signal (csat-reaches-the-customer task 2.3), with the caller leg
            // the bridge persisted at connect.
            await endSource.PushVoiceSignalAsync(await ReloadAsync(conversation), customerChannel: null, CancellationToken.None);
            return pushed.Should().ContainSingle().Subject;
        }

        public async ValueTask DisposeAsync()
        {
            _bridge.Dispose();
            _bus.Dispose();
            Logs.Dispose();
            await _services.DisposeAsync();
            _sessionEvents.Dispose();
        }
    }
}
