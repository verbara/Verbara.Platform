using System.Diagnostics.Metrics;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Channels.Sms;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Core.Email;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.Postgres;
using Verbara.Platform.Surveys;
using Verbara.Platform.Switchboard;
using Verbara.Sdk.Pro.CsatRunner.Adapters.Email;
using Verbara.Sdk.Pro.CsatRunner.Adapters.Sms;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.CsatRunner.Diagnostics;
using Verbara.Sdk.Pro.CsatRunner.Engine;
using Verbara.Sdk.Pro.CsatRunner.Options;
using Verbara.Sdk.Pro.CsatRunner.Sampling;
using Verbara.Sdk.Pro.CsatRunner.Tokens;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 1.1 (#754, spec csat "CSAT queue of a conversation"): an email or SMS conversation
/// offered from a CSAT queue, accepted by an agent and closed by that agent is surveyed. The conversation moves through
/// the real <see cref="ConversationSwitchboard"/> (queue → offer → accept → wrap-up) and the store's conditional close,
/// as <c>POST /conversations/{id}/close</c> runs them, over a migrated Testcontainers PostgreSQL, with no SQL write of
/// the owner or <c>queue_id</c>. The close event reaches Platform's <see cref="CsatConversationEndSource"/>, Pro's real
/// <see cref="CsatRunnerOrchestrator"/> and channel adapter, and Platform's dispatcher, which records the
/// <c>csat_pending_dispatches</c> row. Before the fix the end source and the dispatchers read the queue only from a
/// queue Owner, so an agent-owned conversation carried no queue and was skipped as CSAT-disabled.
/// </summary>
/// <remarks>
/// Stand-ins: the agent directory and the account-status lookup (the routing checks read them), the agent capacity
/// service, the email service toward the mail service and the SMS provider (both record what they are asked to send).
/// </remarks>
public sealed class CsatAgentAcceptedConversationLiveDbTests
    : IClassFixture<Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private const string QueueName = "CSAT lab";

    private readonly Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer _postgres;

    public CsatAgentAcceptedConversationLiveDbTests(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        => _postgres = postgres;

    [Fact]
    public async Task CloseAfterAgentAccept_ShouldRecordOneEmailDispatchWithTheQueueName_WhenTheEmailCameFromACsatQueue()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var queueId = await env.SeedCsatQueueAsync(QueueName);
        var conversationId = await env.RouteAcceptAndCloseAsync(ChannelType.Email, "customer@lab.test", queueId);

        var signal = await env.NextSignalAsync();
        var dispatches = await env.WaitForDispatchesAsync("email");

        using var scope = new AssertionScope();
        signal.ConversationId.Should().Be(conversationId);
        signal.QueueName.Should().Be(QueueName, "the queue that offered the conversation is its CSAT queue");
        signal.CsatEnabled.Should().BeTrue();
        dispatches.Should().Equal([$"email|{conversationId}|{QueueName}"]);
        env.Outbox.Select(m => m.Recipients[0].Email).Should().Equal(["customer@lab.test"]);
        (await env.OwnerKindAsync(conversationId)).Should().Be(
            (int)ConversationOwnerKind.Agent, "the agent still owns the conversation it closed");
    }

    [Fact]
    public async Task CloseAfterAgentAccept_ShouldRecordOneSmsDispatchWithTheQueueName_WhenTheSmsCameFromACsatQueue()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var queueId = await env.SeedCsatQueueAsync(QueueName);
        var conversationId = await env.RouteAcceptAndCloseAsync(ChannelType.Sms, "+15550100754", queueId);

        var signal = await env.NextSignalAsync();
        var dispatches = await env.WaitForDispatchesAsync("sms");

        using var scope = new AssertionScope();
        signal.QueueName.Should().Be(QueueName);
        signal.CsatEnabled.Should().BeTrue();
        dispatches.Should().Equal([$"sms|{conversationId}|{QueueName}"]);
        env.SentSms.Should().Equal(["+15550100754"]);
    }

    [Fact]
    public async Task CloseWithoutQueue_ShouldSignalNoQueueAndRecordNothing_WhenNoQueueEverOwnedTheEmail()
    {
        await using var env = await Env.CreateAsync(_postgres);
        await env.SeedCsatQueueAsync(QueueName);
        var conversationId = await env.StartAgentOwnedAndCloseAsync(ChannelType.Email, "customer@lab.test");

        var signal = await env.NextSignalAsync();

        using var scope = new AssertionScope();
        signal.ConversationId.Should().Be(conversationId);
        signal.QueueName.Should().BeEmpty("no queue ever owned an agent-originated conversation");
        signal.CsatEnabled.Should().BeFalse();
        (await env.DispatchesAsync()).Should().BeEmpty();
        env.Outbox.Should().BeEmpty();
    }

    /// <summary>
    /// A migrated database with the Postgres stores, the real switchboard, Platform's end source and dispatchers, and
    /// Pro's orchestrator with its email and SMS adapters, started as the host starts them.
    /// </summary>
    private sealed class Env : IAsyncDisposable
    {
        private const string Tenant = "ten-754";
        private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        private static readonly EntityId AgentId = EntityId.From("agent-754");

        private readonly ServiceProvider _services;
        private readonly NpgsqlDataSource _db;
        private readonly PlatformEventBus _bus = new();
        private readonly IClock _clock = Substitute.For<IClock>();
        private readonly ConversationSwitchboard _switchboard;
        private readonly CsatConversationEndSource _endSource;
        private readonly CsatRunnerOrchestrator _orchestrator;
        private readonly CsatRunnerMetrics _metrics;
        private readonly List<CsatConversationEndedSignal> _signals = [];
        private readonly IDisposable _signalTap;

        private Env(string connectionString)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMetrics();
            services.AddDataProtection().SetApplicationName("Verbara.Platform.Api.Tests");
            services.AddPostgresStorage(connectionString);
            _services = services.BuildServiceProvider();
            _db = _services.GetRequiredService<NpgsqlDataSource>();
            _clock.UtcNow.Returns(Now);

            var agents = Substitute.For<IAgentStore>();
            agents.GetByIdAsync(Arg.Any<TenantId>(), AgentId, Arg.Any<CancellationToken>()).Returns(new Agent
            {
                AgentId = AgentId,
                TenantId = new TenantId(Tenant),
                UserId = EntityId.From("user-754"),
                DisplayName = "Ana",
                State = AgentState.Available,
                CreatedAt = Now,
            });
            var accountStatus = Substitute.For<IAgentAccountStatusLookup>();
            accountStatus.IsActiveAsync(Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<CancellationToken>()).Returns(true);
            var capacity = Substitute.For<IAgentCapacityService>();
            capacity.HasCapacityAsync(Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<ChannelType>(), Arg.Any<CancellationToken>())
                .Returns(true);
            _switchboard = new ConversationSwitchboard(Conversations, capacity, agents, _clock, _bus, accountStatus);

            _endSource = new CsatConversationEndSource(
                _bus, Conversations, _services.GetRequiredService<IQueueStore>(), _services.GetRequiredService<ISurveyStore>(),
                _services.GetRequiredService<IContactStore>(), CsatEmailReplySecrets.Usable(), NullLogger<CsatConversationEndSource>.Instance);
            _signalTap = _endSource.Ended.Subscribe(s => { lock (_signals) _signals.Add(s); });

            var time = Substitute.For<TimeProvider>();
            time.GetUtcNow().Returns(Now);
            var options = new CsatRunnerOptions();
            options.Email.ReplyToDomain = "csat.lab.test";
            options.Email.TokenSigningSecret = "csat-754-test-reply-secret";
            var signer = new HmacCsatReplyTokenSigner(options);
            var emailDispatcher = new CsatEmailDispatcherAdapter(
                new OutboxEmailService(Outbox), signer, Conversations, _services.GetRequiredService<IQueueStore>(),
                _services.GetRequiredService<ISurveyStore>(), options.Email.TokenTtl, _db, time);
            var smsDispatcher = new CsatSmsDispatcherAdapter(
                Conversations, _services.GetRequiredService<IQueueStore>(), _services.GetRequiredService<ISurveyStore>(),
                "+15550000000", new RecordingSmsProvider(SentSms), _db, time);
            _metrics = new CsatRunnerMetrics(_services.GetRequiredService<IMeterFactory>());
            _orchestrator = new CsatRunnerOrchestrator(
                _endSource,
                [
                    new EmailCsatChannelAdapter(new FixedTemplateProvider(), emailDispatcher, signer, options, _metrics, time),
                    new SmsCsatChannelAdapter(new FixedTemplateProvider(), smsDispatcher, options, _metrics),
                ],
                new RandomCsatSampler(),
                options,
                _metrics,
                NullLogger<CsatRunnerOrchestrator>.Instance);
        }

        private IConversationStore Conversations => _services.GetRequiredService<IConversationStore>();

        public List<EmailMessage> Outbox { get; } = [];

        public List<string> SentSms { get; } = [];

        public static async Task<Env> CreateAsync(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        {
            var name = $"csat754_{Guid.NewGuid():N}";
            await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
            await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
                await cmd.ExecuteNonQueryAsync();
            var connectionString = postgres.ConnectionStringFor(name);
            DatabaseMigrationService.ApplyMigrations(connectionString);
            var env = new Env(connectionString);
            await env.SeedCsatSurveyAsync();
            await env._endSource.StartAsync(CancellationToken.None);
            await env._orchestrator.StartAsync(CancellationToken.None);
            return env;
        }

        private async Task SeedCsatSurveyAsync()
        {
            await _services.GetRequiredService<ISurveyStore>().SaveAsync(new Survey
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
        }

        /// <summary>A queue with CSAT enabled at 100 % and no preferred channel.</summary>
        public async Task<EntityId> SeedCsatQueueAsync(string name)
        {
            var queue = new Queue
            {
                QueueId = EntityId.New(),
                TenantId = new TenantId(Tenant),
                Name = name,
                Csat = new CsatConfig(true, null, null, 100),
                CreatedAt = Now,
            };
            await _services.GetRequiredService<IQueueStore>().SaveAsync(queue, CancellationToken.None);
            return queue.QueueId;
        }

        private async Task<EntityId> SeedContactAsync(ChannelType channel, string address)
        {
            var contact = new Contact { ContactId = EntityId.New(), TenantId = new TenantId(Tenant), CreatedAt = Now };
            contact.AddAddress(new ChannelAddress(channel, address));
            await _services.GetRequiredService<IContactStore>().SaveAsync(contact, CancellationToken.None);
            return contact.ContactId;
        }

        /// <summary>
        /// Creates the conversation, routes it through the switchboard (queue, offer, accept) and closes it as the owning
        /// agent's <c>POST /conversations/{id}/close</c> does: the switchboard's wrap-up, the store's conditional close and
        /// the <c>WrapUp → Closed</c> event.
        /// </summary>
        public async Task<string> RouteAcceptAndCloseAsync(ChannelType channel, string address, EntityId queueId)
        {
            var tenant = new TenantId(Tenant);
            var conversation = await new DefaultConversationLifecycleService(Conversations, _clock)
                .CreateAsync(tenant, await SeedContactAsync(channel, address), channel, CancellationToken.None);
            var id = conversation.ConversationId;

            (await _switchboard.AssignToQueueAsync(id, tenant, queueId, CancellationToken.None)).Success.Should().BeTrue();
            (await _switchboard.OfferToAgentAsync(id, tenant, AgentId, CancellationToken.None)).Success.Should().BeTrue();
            (await _switchboard.AcceptAsync(id, tenant, AgentId, CancellationToken.None)).Success.Should().BeTrue();
            await CloseAsOwnerAsync(id);
            return id.Value;
        }

        /// <summary>An agent-originated conversation: created, owned by the agent and made Active, never queued.</summary>
        public async Task<string> StartAgentOwnedAndCloseAsync(ChannelType channel, string address)
        {
            var tenant = new TenantId(Tenant);
            var conversation = await new DefaultConversationLifecycleService(Conversations, _clock)
                .CreateAsync(tenant, await SeedContactAsync(channel, address), channel, CancellationToken.None);
            conversation.TransitionTo(ConversationState.Offered, Now);
            conversation.TransitionTo(ConversationState.Active, Now);
            conversation.Owner = ConversationOwner.ForAgent(AgentId);
            await Conversations.SaveAsync(conversation, CancellationToken.None);
            await CloseAsOwnerAsync(conversation.ConversationId);
            return conversation.ConversationId.Value;
        }

        private async Task CloseAsOwnerAsync(EntityId id)
        {
            var tenant = new TenantId(Tenant);
            (await _switchboard.WrapUpAsync(tenant, id, AgentId, CancellationToken.None)).Success.Should().BeTrue();
            (await Conversations.TryConditionalCloseWrapUpAsync(tenant, id, Now, CancellationToken.None)).Should().BeTrue();
            _bus.Publish(new ConversationStateChangedEvent(
                Tenant, id.Value, nameof(ConversationState.WrapUp), nameof(ConversationState.Closed)));
        }

        /// <summary>The first signal the end source pushed (it resolves the close asynchronously).</summary>
        public async Task<CsatConversationEndedSignal> NextSignalAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (_signals)
                {
                    if (_signals.Count > 0)
                        return _signals[0];
                }

                await Task.Delay(20); // fence-allow: LOOP-DRIVER — bounded poll (10 s) on the end source's fire-and-forget signal
            }

            throw new TimeoutException("The end source pushed no signal within 10 s.");
        }

        /// <summary>Waits up to 10 s for a dispatch row of that channel, then returns every dispatch row.</summary>
        public async Task<string[]> WaitForDispatchesAsync(string channel)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var rows = await DispatchesAsync();
                if (rows.Any(r => r.StartsWith(channel + "|", StringComparison.Ordinal)))
                    return rows;
                await Task.Delay(50); // fence-allow: LOOP-DRIVER — bounded poll (10 s) on the dispatch row the fire-and-forget orchestrator writes
            }

            return await DispatchesAsync();
        }

        /// <summary>Every <c>csat_pending_dispatches</c> row as <c>channel|conversation|queue</c>.</summary>
        public async Task<string[]> DispatchesAsync()
        {
            var rows = new List<string>();
            await using var cmd = _db.CreateCommand(
                "SELECT channel, conversation_id, coalesce(queue_name, '') FROM csat_pending_dispatches ORDER BY sent_at, dispatch_id");
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add($"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}");
            return [.. rows];
        }

        public async Task<int> OwnerKindAsync(string conversationId)
        {
            await using var cmd = _db.CreateCommand("SELECT owner_kind FROM conversations WHERE conversation_id = @Id");
            cmd.Parameters.Add(new NpgsqlParameter("Id", conversationId));
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public async ValueTask DisposeAsync()
        {
            await _orchestrator.StopAsync(CancellationToken.None);
            await _endSource.StopAsync(CancellationToken.None);
            _signalTap.Dispose();
            _orchestrator.Dispose();
            _endSource.Dispose();
            _metrics.Dispose();
            _bus.Dispose();
            await _services.DisposeAsync();
        }
    }

    private sealed class OutboxEmailService(List<EmailMessage> outbox) : IEmailService
    {
        public ValueTask SendAsync(EmailMessage message, CancellationToken ct)
        {
            lock (outbox) outbox.Add(message);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSmsProvider(List<string> sent) : ISmsProvider
    {
        public Task<SmsSendResult> SendAsync(string from, string recipient, string body, CancellationToken ct)
        {
            lock (sent) sent.Add(recipient);
            return Task.FromResult(new SmsSendResult(true, "SM754", null, null));
        }

        public Task<SmsDeliveryStatus> GetStatusAsync(string messageId, CancellationToken ct) =>
            Task.FromResult(SmsDeliveryStatus.Sent);
    }

    private sealed class FixedTemplateProvider : ICsatTemplateProvider
    {
        public ValueTask<CsatTemplate?> GetTemplateAsync(string tenantId, string channel, string locale, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CsatTemplate?>(new CsatTemplate
            {
                Subject = "How did we do?", Body = "Reply with a number from 1 to 5.", Locale = "en-US",
            });
    }
}
